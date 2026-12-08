using System.Text.Json;
using ExchangeAdminWeb.Modules;
using ExchangeAdminWeb.Services;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using NSubstitute;

namespace ExchangeAdminWeb.Tests;

public class ADAttributeEditorServiceTests : IDisposable
{
    private readonly string _tempDir;
    private readonly string _configDir;
    private readonly IWebHostEnvironment _env;
    private readonly ILogger<ADAttributeEditorService> _logger;

    public ADAttributeEditorServiceTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"adattr_test_{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
        _configDir = Path.Combine(_tempDir, "config");
        Directory.CreateDirectory(_configDir);

        _env = Substitute.For<IWebHostEnvironment>();
        _env.ContentRootPath.Returns(_tempDir);

        _logger = Substitute.For<ILogger<ADAttributeEditorService>>();
    }

    public void Dispose()
    {
        try { Directory.Delete(_tempDir, true); }
        catch { }
    }

    // Seeds the allowlist into the shared store the service reads (DB analogue of writing the
    // file). Requires CreateService() to have been called first (which sets _attrStore).
    private void SeedAllowlist(params ExchangeAdminWeb.Services.Storage.AttributeRow[] rows)
        => new ExchangeAdminWeb.Services.Storage.AttributeEditorRepository(_attrStore!).SaveAllowlist(rows);

    private ADAttributeEditorService CreateService()
    {
        // Lazily create one shared store for the whole test so seeds/corruption made after
        // construction are visible to the service (and survive InvalidateAllowlistCache).
        _attrStore ??= TestConfigStore.Create(_tempDir);
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Delinea:SecretServerUrl"] = "https://fake.local",
                ["Audit:LogRoot"] = _tempDir,
                ["Audit:RotationPeriod"] = "daily",
                ["Email:SmtpHost"] = "localhost",
                ["Email:SmtpPort"] = "25",
                ["Email:SmtpUseSsl"] = "false"
            })
            .Build();

        var catalog = new ModuleCatalog();
        var moduleConfigLogger = Substitute.For<ILogger<ModuleConfigService>>();
        var moduleConfig = new ModuleConfigService(catalog, _env, TestConfigStore.CreateModuleConfig(_tempDir), moduleConfigLogger);

        var httpClientFactory = Substitute.For<IHttpClientFactory>();
        httpClientFactory.CreateClient(Arg.Any<string>()).Returns(new HttpClient());
        var extLog = new ExtendedLogService(config, _env, TestConfigStore.CreateAppSettings(_tempDir), Substitute.For<ILogger<ExtendedLogService>>());
        var jsonlLog = new JsonlLogService(config, Substitute.For<ILogger<JsonlLogService>>());
        var operationTrace = new OperationTraceService(config, jsonlLog);
        var delineaService = new DelineaService(httpClientFactory, TestVault.From(config), Substitute.For<ILogger<DelineaService>>(), extLog, operationTrace);
        var moduleCredentials = new ModuleCredentialService(moduleConfig, delineaService, Substitute.For<ILogger<ModuleCredentialService>>());
        var protectedPrincipalService = new ProtectedPrincipalService(_env, config, moduleConfig, TestConfigStore.CreateProtectedPrincipal(_tempDir), delineaService, Substitute.For<ILogger<ProtectedPrincipalService>>());
        var audit = new AuditService(jsonlLog, operationTrace);
        var email = new EmailService(config, Substitute.For<ILogger<EmailService>>());

        // Shared store so the importer (writes at construction) and reads use the same DB.
        var attrRepo = _attrStore != null
            ? new ExchangeAdminWeb.Services.Storage.AttributeEditorRepository(_attrStore)
            : TestConfigStore.CreateAttributeEditor(_tempDir);
        // Real servicer service over a store with no ProtectedServicer row, so it denies. These
        // existing assertions are about the PROTECTION decision and must keep passing unchanged.
        var sectionAccess = new SectionAccessService(
            config, Substitute.For<ILogger<SectionAccessService>>(), _env, new Modules.ModuleCatalog(),
            new ExchangeAdminWeb.Services.Storage.SectionAccessRepository(TestConfigStore.Create(_tempDir)));
        var servicers = new ProtectedPrincipalServicerService(
            sectionAccess, Substitute.For<ILogger<ProtectedPrincipalServicerService>>());

        return new ADAttributeEditorService(moduleCredentials, protectedPrincipalService, servicers, operationTrace, audit, email, moduleConfig, attrRepo, _env, _logger);
    }

    private ExchangeAdminWeb.Services.Storage.IConfigStore? _attrStore;

    // --- Shared config database: cross-process cache freshness (SharedConfigDb-Plan AC4) ---

    private static ExchangeAdminWeb.Services.Storage.AttributeRow Row(string name)
        => new(name, name, "String", null, false, true, null, null, 1);

    [Fact]
    public void AttributeEditor_ReloadsWhenTokenMoves()
    {
        var service = CreateService();
        SeedAllowlist(Row("department"));
        var now = DateTime.UtcNow;
        service.ChangeWatcher.UtcNow = () => now;

        var first = service.GetAllowlist();
        Assert.NotNull(first);
        Assert.Single(first!);
        Assert.Same(first, service.GetAllowlist());

        // "The other instance" saves through its own repository on the same database.
        SeedAllowlist(Row("department"), Row("title"));

        // Inside the 2 s throttle the cache still serves (the 30 s TTL is nowhere near).
        Assert.Same(first, service.GetAllowlist());

        now = now.Add(ExchangeAdminWeb.Services.Storage.ConfigChangeWatcher.Throttle);
        var reloaded = service.GetAllowlist();
        Assert.NotSame(first, reloaded);
        Assert.Equal(2, reloaded!.Count);
    }

    // scd-2: a write that lands between the load and the FIRST check must be seen by that check.
    [Fact]
    public void AttributeEditor_DetectsAChangeMadeBeforeItsFirstPoll()
    {
        var service = CreateService();
        SeedAllowlist(Row("department"));

        Assert.Single(service.GetAllowlist()!);

        SeedAllowlist(Row("department"), Row("title"));

        Assert.Equal(2, service.GetAllowlist()!.Count);
    }

    [Fact]
    public void AttributeEditor_LegendDetectsAChangeMadeBeforeItsFirstPoll()
    {
        var service = CreateService();

        Assert.Empty(service.GetLegend());

        new ExchangeAdminWeb.Services.Storage.AttributeEditorRepository(_attrStore!).ImportLegendIfMissing(
            new Dictionary<string, Dictionary<string, ExchangeAdminWeb.Services.Storage.AttributeLegendRow>>
            {
                ["department"] = new() { ["IT"] = new("Information Technology", null, null) },
            });

        Assert.True(service.GetLegend().ContainsKey("department"));
    }

    private static readonly EditableAttribute DepartmentChoice =
        new("department", "Department", "Choice", ["HR"], false, true, null, null, 1);

    private void SeedLegend()
        => new ExchangeAdminWeb.Services.Storage.AttributeEditorRepository(_attrStore!).ImportLegendIfMissing(
            new Dictionary<string, Dictionary<string, ExchangeAdminWeb.Services.Storage.AttributeLegendRow>>
            {
                ["department"] = new() { ["IT"] = new("Information Technology", null, null) },
            });

    private int LegendErrorsLogged()
        => _logger.ReceivedCalls().Count(c =>
            c.GetMethodInfo().Name == nameof(ILogger.Log)
            && c.GetArguments()[0] is LogLevel.Error
            && (c.GetArguments()[2]?.ToString() ?? "").Contains("legend could not be read", StringComparison.OrdinalIgnoreCase));

    [Fact]
    public void Legend_ThatCannotBeRead_IsLoggedAndReported_AndTheAttributesOwnChoicesAreStillOffered()
    {
        var service = CreateService();
        var now = DateTime.UtcNow;
        service.ChangeWatcher.UtcNow = () => now;
        SeedLegend();
        Assert.Equal(["HR", "IT"], service.GetEffectiveChoices(DepartmentChoice).Order());
        Assert.False(service.IsLegendUnreadable());

        _attrStore!.Write((connection, transaction) =>
        {
            using var drop = connection.CreateCommand();
            drop.Transaction = transaction;
            drop.CommandText = "DROP TABLE attribute_legend;";
            drop.ExecuteNonQuery();
        }, TestContext.Current.CancellationToken);

        now = now.Add(ExchangeAdminWeb.Services.Storage.ConfigChangeWatcher.Throttle);

        Assert.True(service.IsLegendUnreadable());
        Assert.Empty(service.GetLegend());
        Assert.Equal(["HR"], service.GetEffectiveChoices(DepartmentChoice));
        Assert.Equal("IT", service.GetChoiceDisplayText("department", "IT"));
        // One failed load, logged once: the readers after it are answered from that load.
        Assert.Equal(1, LegendErrorsLogged());
    }

    [Fact]
    public void Legend_ThatIsEmptyOrPresent_IsNotReportedUnreadable_AndLogsNothing()
    {
        var service = CreateService();
        var now = DateTime.UtcNow;
        service.ChangeWatcher.UtcNow = () => now;

        Assert.Empty(service.GetLegend());
        Assert.False(service.IsLegendUnreadable());

        SeedLegend();
        now = now.Add(ExchangeAdminWeb.Services.Storage.ConfigChangeWatcher.Throttle);

        Assert.True(service.GetLegend().ContainsKey("department"));
        Assert.False(service.IsLegendUnreadable());
        Assert.Equal("IT - Information Technology", service.GetChoiceDisplayText("department", "IT"));
        Assert.Equal(0, LegendErrorsLogged());
    }

    private void WriteAllowlistConfig(object config)
    {
        var json = JsonSerializer.Serialize(config, new JsonSerializerOptions { WriteIndented = true });
        File.WriteAllText(Path.Combine(_configDir, "ad-editable-attributes.json"), json);
    }

    private void WriteRawAllowlistConfig(string content)
    {
        File.WriteAllText(Path.Combine(_configDir, "ad-editable-attributes.json"), content);
    }

    // --- Hard Denylist: Exact Match ---

    [Theory]
    [InlineData("userAccountControl")]
    [InlineData("pwdLastSet")]
    [InlineData("unicodePwd")]
    [InlineData("userPassword")]
    [InlineData("lockoutTime")]
    [InlineData("accountExpires")]
    [InlineData("memberOf")]
    [InlineData("primaryGroupID")]
    [InlineData("adminCount")]
    [InlineData("badPwdCount")]
    [InlineData("objectSid")]
    [InlineData("objectGUID")]
    [InlineData("distinguishedName")]
    [InlineData("servicePrincipalName")]
    [InlineData("altSecurityIdentities")]
    [InlineData("nTSecurityDescriptor")]
    public void IsDenylisted_ExactMatch_ReturnsTrue(string attributeName)
    {
        Assert.True(ADAttributeEditorService.IsDenylisted(attributeName));
    }

    // --- Hard Denylist: Case-Insensitive ---

    [Theory]
    [InlineData("UserAccountControl")]
    [InlineData("USERACCOUNTCONTROL")]
    [InlineData("useraccountcontrol")]
    [InlineData("PwdLastSet")]
    [InlineData("MEMBEROF")]
    [InlineData("ObjectSID")]
    [InlineData("NTSECURITYDESCRIPTOR")]
    public void IsDenylisted_CaseInsensitive_ReturnsTrue(string attributeName)
    {
        Assert.True(ADAttributeEditorService.IsDenylisted(attributeName));
    }

    // --- Hard Denylist: Prefix Match ---

    [Theory]
    [InlineData("lastLogonTimestamp")]
    [InlineData("lastLogon")]
    [InlineData("lastLogonDate")]
    [InlineData("LASTLOGONTIMESTAMP")]
    [InlineData("msDS-KeyCredentialLink")]
    [InlineData("msDS-AllowedToActOnBehalfOfOtherIdentity")]
    [InlineData("msDS-SupportedEncryptionTypes")]
    [InlineData("MSDS-KEYCREDENTIALLINK")]
    public void IsDenylisted_PrefixMatch_ReturnsTrue(string attributeName)
    {
        Assert.True(ADAttributeEditorService.IsDenylisted(attributeName));
    }

    // --- Non-Denylisted Attribute Is Allowed ---

    [Theory]
    [InlineData("extensionAttribute1")]
    [InlineData("extensionAttribute15")]
    [InlineData("department")]
    [InlineData("title")]
    [InlineData("telephoneNumber")]
    [InlineData("displayName")]
    [InlineData("givenName")]
    [InlineData("sn")]
    [InlineData("streetAddress")]
    [InlineData("company")]
    public void IsDenylisted_NonDenylisted_ReturnsFalse(string attributeName)
    {
        Assert.False(ADAttributeEditorService.IsDenylisted(attributeName));
    }

    // --- Denylist Enforced at Allowlist Load Time ---

    [Fact]
    public void GetAllowlist_DenylistedAttribute_IsStrippedFromResult()
    {
        WriteAllowlistConfig(new
        {
            Attributes = new[]
            {
                new { Name = "extensionAttribute1", Label = "Extension 1", Type = "String", Required = false, AllowClear = true },
                new { Name = "userAccountControl", Label = "UAC", Type = "String", Required = false, AllowClear = true },
                new { Name = "department", Label = "Department", Type = "String", Required = false, AllowClear = true },
                new { Name = "lastLogonTimestamp", Label = "Last Logon", Type = "String", Required = false, AllowClear = true },
                new { Name = "msDS-KeyCredentialLink", Label = "Key Cred", Type = "String", Required = false, AllowClear = true }
            }
        });

        var service = CreateService();
        var allowlist = service.GetAllowlist();

        Assert.NotNull(allowlist);
        Assert.Equal(2, allowlist!.Count);
        Assert.Contains(allowlist, a => a.Name == "extensionAttribute1");
        Assert.Contains(allowlist, a => a.Name == "department");
        Assert.DoesNotContain(allowlist, a => a.Name == "userAccountControl");
        Assert.DoesNotContain(allowlist, a => a.Name == "lastLogonTimestamp");
        Assert.DoesNotContain(allowlist, a => a.Name == "msDS-KeyCredentialLink");
    }

    // --- Contradictory Config: Required=true + AllowClear=true ---

    [Fact]
    public void GetAllowlist_ContradictoryRequiredAndAllowClear_ReturnsNull()
    {
        WriteAllowlistConfig(new
        {
            Attributes = new[]
            {
                new { Name = "extensionAttribute1", Label = "Extension 1", Type = "String", Required = true, AllowClear = true }
            }
        });

        var service = CreateService();
        var allowlist = service.GetAllowlist();

        Assert.Null(allowlist);
    }

    // --- Choice Type With No Choices ---

    [Fact]
    public void GetAllowlist_ChoiceTypeWithNoChoices_ReturnsNull()
    {
        WriteAllowlistConfig(new
        {
            Attributes = new[]
            {
                new { Name = "department", Label = "Department", Type = "Choice", Required = false, AllowClear = true }
            }
        });

        var service = CreateService();
        var allowlist = service.GetAllowlist();

        Assert.Null(allowlist);
    }

    [Fact]
    public void GetAllowlist_ChoiceTypeWithEmptyChoicesArray_ReturnsNull()
    {
        WriteAllowlistConfig(new
        {
            Attributes = new[]
            {
                new { Name = "department", Label = "Department", Type = "Choice", Choices = Array.Empty<string>(), Required = false, AllowClear = true }
            }
        });

        var service = CreateService();
        var allowlist = service.GetAllowlist();

        Assert.Null(allowlist);
    }

    // --- Missing Attributes Section ---

    [Fact]
    public void GetAllowlist_MissingAttributesSection_ReturnsNull()
    {
        WriteRawAllowlistConfig("{ \"SomethingElse\": [] }");

        var service = CreateService();
        var allowlist = service.GetAllowlist();

        Assert.Null(allowlist);
    }

    [Fact]
    public void GetAllowlist_EmptyObject_ReturnsNull()
    {
        WriteRawAllowlistConfig("{}");

        var service = CreateService();
        var allowlist = service.GetAllowlist();

        Assert.Null(allowlist);
    }

    // --- Corrupt JSON ---

    [Fact]
    public void GetAllowlist_CorruptJson_ReturnsNull()
    {
        WriteRawAllowlistConfig("NOT VALID JSON {{{");

        var service = CreateService();
        var allowlist = service.GetAllowlist();

        Assert.Null(allowlist);
    }

    [Fact]
    public void GetAllowlist_TruncatedJson_ReturnsNull()
    {
        WriteRawAllowlistConfig("{ \"Attributes\": [ { \"Name\": \"extensionAttribute1\"");

        var service = CreateService();
        var allowlist = service.GetAllowlist();

        Assert.Null(allowlist);
    }

    // --- Valid Allowlist Loads Correctly ---

    [Fact]
    public void GetAllowlist_ValidConfig_LoadsAllAttributes()
    {
        WriteAllowlistConfig(new
        {
            Attributes = new object[]
            {
                new { Name = "extensionAttribute1", Label = "Extension 1", Type = "String", Required = false, AllowClear = true, MaxLength = 256 },
                new { Name = "department", Label = "Department", Type = "Choice", Choices = new[] { "IT", "HR", "Finance" }, Required = true, AllowClear = false },
                new { Name = "telephoneNumber", Label = "Phone", Type = "String", Required = false, AllowClear = true, Pattern = @"^\+?[\d\s\-()]+$" }
            }
        });

        var service = CreateService();
        var allowlist = service.GetAllowlist();

        Assert.NotNull(allowlist);
        Assert.Equal(3, allowlist!.Count);

        var ext1 = allowlist.Single(a => a.Name == "extensionAttribute1");
        Assert.Equal("Extension 1", ext1.Label);
        Assert.Equal("String", ext1.Type);
        Assert.False(ext1.Required);
        Assert.True(ext1.AllowClear);
        Assert.Equal(256, ext1.MaxLength);

        var dept = allowlist.Single(a => a.Name == "department");
        Assert.Equal("Choice", dept.Type);
        Assert.True(dept.Required);
        Assert.False(dept.AllowClear);
        Assert.NotNull(dept.Choices);
        Assert.Equal(3, dept.Choices!.Length);
        Assert.Contains("IT", dept.Choices);
        Assert.Contains("HR", dept.Choices);
        Assert.Contains("Finance", dept.Choices);

        var phone = allowlist.Single(a => a.Name == "telephoneNumber");
        Assert.Equal(@"^\+?[\d\s\-()]+$", phone.Pattern);
    }

    [Fact]
    public void GetAllowlist_NoConfigFile_ReturnsEmptyList()
    {
        // Delete the config file if it exists (we created the dir but not the file)
        var configPath = Path.Combine(_configDir, "ad-editable-attributes.json");
        if (File.Exists(configPath))
            File.Delete(configPath);

        var service = CreateService();
        var allowlist = service.GetAllowlist();

        Assert.NotNull(allowlist);
        Assert.Empty(allowlist!);
    }

    // --- Allowlist Cache Invalidation ---

    [Fact]
    public void SaveAllowlistAndAudit_InvalidatesCache_SubsequentGetReturnsUpdated()
    {
        WriteAllowlistConfig(new
        {
            Attributes = new[]
            {
                new { Name = "extensionAttribute1", Label = "Extension 1", Type = "String", Required = false, AllowClear = true }
            }
        });

        var service = CreateService();

        // First load caches the result
        var first = service.GetAllowlist();
        Assert.NotNull(first);
        Assert.Single(first!);
        Assert.Equal("extensionAttribute1", first[0].Name);

        // Save a new allowlist (this should invalidate the cache)
        var newAttrs = new List<EditableAttribute>
        {
            new("department", "Department", "Choice", new[] { "IT", "HR" }, true, false, null, null),
            new("title", "Job Title", "String", null, false, true, 100, null)
        };
        var saved = service.SaveAllowlistAndAudit(newAttrs, service.LoadAllowlistForEditing().Version, "EXAMPLE\\admin", "10.0.0.9", TestContext.Current.CancellationToken);
        Assert.True(saved.Success, saved.Error);

        // Subsequent get should reflect the new data
        var second = service.GetAllowlist();
        Assert.NotNull(second);
        Assert.Equal(2, second!.Count);
        Assert.Contains(second, a => a.Name == "department");
        Assert.Contains(second, a => a.Name == "title");
        Assert.DoesNotContain(second, a => a.Name == "extensionAttribute1");
    }

    [Fact]
    public void InvalidateAllowlistCache_ForcesReload()
    {
        var service = CreateService();
        SeedAllowlist(new ExchangeAdminWeb.Services.Storage.AttributeRow(
            "extensionAttribute1", "Extension 1", "String", null, false, true, null, null, 1));

        // Load initial, then one cache hit so the change watcher's 2 s throttle is armed.
        var now = DateTime.UtcNow;
        service.ChangeWatcher.UtcNow = () => now;
        var first = service.GetAllowlist();
        Assert.NotNull(first);
        Assert.Single(first!);
        Assert.Same(first, service.GetAllowlist());

        // Out-of-band write directly to the store (bypassing the service), adding a second row.
        new ExchangeAdminWeb.Services.Storage.AttributeEditorRepository(_attrStore!).SaveAllowlist(new[]
        {
            new ExchangeAdminWeb.Services.Storage.AttributeRow("extensionAttribute1", "Extension 1", "String", null, false, true, null, null, 1),
            new ExchangeAdminWeb.Services.Storage.AttributeRow("title", "Title", "String", null, false, true, null, null, 1),
        });

        // Without invalidation, and inside the watcher's throttle, the cache still returns the
        // old result (once the throttle passes the shared-DB watcher would reload it - see
        // AttributeEditor_ReloadsWhenTokenMoves).
        var cached = service.GetAllowlist();
        Assert.Single(cached!);

        // Invalidate and verify the new result is loaded.
        service.InvalidateAllowlistCache();
        var reloaded = service.GetAllowlist();
        Assert.NotNull(reloaded);
        Assert.Equal(2, reloaded!.Count);
    }

    // --- aud-a26e: the legacy-file import compiles every pattern before it stores anything ---

    [Fact]
    public void Construction_LegacyFileWithAnUncompilablePattern_ImportsNothing_AndFailsClosed()
    {
        // The import used to store the file's rows straight through the repository, so a pattern
        // the allowlist save would refuse (aud-a28e) arrived anyway and was found only by the first
        // operator to save that attribute. It is refused here as a whole, as the import's other
        // validation failures are: the good row beside it is not imported either.
        WriteAllowlistConfig(new
        {
            Attributes = new object[]
            {
                new { Name = "department", Label = "Department", Type = "String", Required = false, AllowClear = true },
                new { Name = "title", Label = "Job Title", Type = "String", Required = false, AllowClear = true, Pattern = "[" }
            }
        });

        var service = CreateService();

        Assert.Null(service.GetAllowlist());
        Assert.Null(service.LoadAllowlistForEditing().Attributes);
        var stored = new ExchangeAdminWeb.Services.Storage.AttributeEditorRepository(_attrStore!).ReadAllowlistSnapshot();
        Assert.True(stored.Readable);
        Assert.Empty(stored.Rows);
        Assert.False(stored.Configured);
        // Left in place for an administrator to correct, and the log says which attribute.
        Assert.True(File.Exists(Path.Combine(_configDir, "ad-editable-attributes.json")));
        Assert.Contains(LoggedErrors(), e => e.Contains("Job Title", StringComparison.Ordinal));
    }

    [Fact]
    public void Construction_LegacyFileWithAValidPattern_ImportsIt()
    {
        // The control: only a pattern that does not compile stops the import.
        WriteAllowlistConfig(new
        {
            Attributes = new[]
            {
                new { Name = "title", Label = "Job Title", Type = "String", Required = false, AllowClear = true, Pattern = "^[A-Z]" }
            }
        });

        var service = CreateService();

        Assert.Equal("^[A-Z]", Assert.Single(service.GetAllowlist()!).Pattern);
        Assert.NotNull(service.LoadAllowlistForEditing().Attributes);
        Assert.False(File.Exists(Path.Combine(_configDir, "ad-editable-attributes.json")), "an imported file is archived");
        Assert.Null(service.LegacyAllowlistImportRefusal);
    }

    // ---- aud-a26f: a refused import says why, where an administrator will see it ---------------

    [Fact]
    public void ARefusedLegacyImport_KeepsItsReason_AndTheSaveRefusalNamesTheFileAndTheAttribute()
    {
        // The log used to be the only place that named the attribute. The reason is kept beside the
        // corrupt flag, and the save's refusal - the one place the legacy file is the thing to fix -
        // names the file and carries it.
        WriteAllowlistConfig(new
        {
            Attributes = new[]
            {
                new { Name = "title", Label = "Job Title", Type = "String", Required = false, AllowClear = true, Pattern = "[" }
            }
        });

        var service = CreateService();

        Assert.Contains("Job Title", service.LegacyAllowlistImportRefusal, StringComparison.Ordinal);
        var result = service.SaveAllowlistAndAudit(
            [new EditableAttribute("department", "Department", "String", null, false, true, null, null)],
            service.LoadAllowlistForEditing().Version, "EXAMPLE\\admin", "10.0.0.9", TestContext.Current.CancellationToken);
        Assert.False(result.Success);
        Assert.True(result.StoreCorrupt);
        Assert.Contains("config/ad-editable-attributes.json", result.Error, StringComparison.Ordinal);
        Assert.Contains("Job Title", result.Error, StringComparison.Ordinal);
        // Still failing closed, and the file is still where the administrator will correct it.
        Assert.Null(service.GetAllowlist());
        Assert.True(File.Exists(Path.Combine(_configDir, "ad-editable-attributes.json")));
    }

    [Theory]
    [InlineData("{ not json", "parsed")]
    [InlineData("{ \"Other\": [] }", "Attributes")]
    [InlineData("{ \"Attributes\": [ { \"Name\": \"title\", \"Label\": \"Job Title\", \"Type\": \"String\", \"Required\": true, \"AllowClear\": true } ] }", "Job Title")]
    public void EveryLegacyImportRefusal_SaysWhy(string file, string named)
    {
        File.WriteAllText(Path.Combine(_configDir, "ad-editable-attributes.json"), file);

        var service = CreateService();

        Assert.Null(service.GetAllowlist());
        Assert.Contains(named, service.LegacyAllowlistImportRefusal, StringComparison.Ordinal);
    }

    /// <summary>Every error the service logged, as formatted text.</summary>
    private List<string> LoggedErrors() =>
        _logger.ReceivedCalls()
            .Where(c => c.GetMethodInfo().Name == nameof(ILogger.Log) && c.GetArguments()[0] is LogLevel.Error)
            .Select(c => c.GetArguments()[2]?.ToString() ?? "")
            .ToList();

    [Fact]
    public void Construction_ValidLegacyFileButImportFails_FailsClosed()
    {
        // P2 (codex): a valid legacy allowlist file that cannot be committed to the DB (e.g.
        // SQLite busy) must fail closed (null), NOT silently read as an empty allowlist.
        _attrStore = new WriteFailsStore();
        WriteAllowlistConfig(new
        {
            Attributes = new[]
            {
                new { Name = "extensionAttribute1", Label = "Extension 1", Type = "String", Required = false, AllowClear = true }
            }
        });

        var service = CreateService();

        Assert.Null(service.GetAllowlist());
        Assert.Null(service.LoadAllowlistForEditing().Attributes);
        // File left in place for next-startup retry.
        Assert.True(File.Exists(Path.Combine(_configDir, "ad-editable-attributes.json")));
    }

    [Fact]
    public void GetAllowlist_MalformedStoredChoicesJson_ReturnsNull_DoesNotThrow()
    {
        // P2 (codex): a malformed choices_json row (operator/promote edit, partial corruption)
        // must surface as the null corrupt signal, not throw through callers as a 500.
        var service = CreateService(); // sets _attrStore
        _attrStore!.Write((connection, tx) =>
        {
            using var insert = connection.CreateCommand();
            insert.Transaction = tx;
            insert.CommandText =
                "INSERT INTO editable_attribute (name, label, type, choices_json, required, allow_clear, level) " +
                "VALUES ('department', 'Department', 'Choice', '{not valid json', 0, 0, 1);";
            insert.ExecuteNonQuery();
            using var mark = connection.CreateCommand();
            mark.Transaction = tx;
            mark.CommandText = "INSERT INTO editable_attribute_present (marker) VALUES (1) ON CONFLICT(marker) DO NOTHING;";
            mark.ExecuteNonQuery();
        }, TestContext.Current.CancellationToken);
        service.InvalidateAllowlistCache();

        Assert.Null(service.GetAllowlist());
        Assert.Null(service.LoadAllowlistForEditing().Attributes);
    }

    // Reads succeed but writes throw - simulates SQLite busy during the one-time import.
    private sealed class WriteFailsStore : ExchangeAdminWeb.Services.Storage.IConfigStore
    {
        private readonly ExchangeAdminWeb.Services.Storage.SqliteConfigStore _inner;
        public WriteFailsStore() => _inner = TestConfigStore.Create(Path.Combine(Path.GetTempPath(), $"adwfs_{Guid.NewGuid():N}"));
        public long GetChangeToken() => _inner.GetChangeToken();
        public T Read<T>(Func<Microsoft.Data.Sqlite.SqliteConnection, T> read) => _inner.Read(read);
        public T Write<T>(Func<Microsoft.Data.Sqlite.SqliteConnection, Microsoft.Data.Sqlite.SqliteTransaction, T> write) => throw new InvalidOperationException("store busy");
        public void Write(Action<Microsoft.Data.Sqlite.SqliteConnection, Microsoft.Data.Sqlite.SqliteTransaction> write) => throw new InvalidOperationException("store busy");
    }

    // --- Disk-fresh corruption read (LoadAllowlistForEditing) ---

    [Fact]
    public void LoadAllowlistForEditing_ValidThenCorruptedWithinTtl_DetectsCorruptionWhileCacheStaysValid()
    {
        // The pre-save gate bug (GPT finding 1): GetAllowlist serves a valid list from the 30s
        // cache, so if the store became corrupt after a valid load, a cache-based gate would pass
        // and let SaveAllowlist overwrite the corrupt store. LoadAllowlistForEditing must read fresh
        // and catch it. This test fails if the gate ever consults the cache instead of the store.
        var service = CreateService();
        SeedAllowlist(new ExchangeAdminWeb.Services.Storage.AttributeRow(
            "extensionAttribute1", "Extension 1", "String", null, false, true, null, null, 1));

        // Prime the cache with a valid load, then one cache hit so the change watcher's 2 s
        // throttle is armed (the window in which the cache can still mask a change).
        var now = DateTime.UtcNow;
        service.ChangeWatcher.UtcNow = () => now;
        var first = service.GetAllowlist();
        Assert.NotNull(first);
        Assert.Single(first!);
        Assert.Same(first, service.GetAllowlist());

        // Corrupt the store directly within the TTL (drop the table - partial schema damage),
        // simulating an operator/promote clobber.
        _attrStore!.Write((connection, tx) =>
        {
            using var cmd = connection.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = "DROP TABLE editable_attribute;";
            cmd.ExecuteNonQuery();
        }, TestContext.Current.CancellationToken);

        // Inside the throttle the cache still hands back the stale-but-valid list...
        var stillCached = service.GetAllowlist();
        Assert.NotNull(stillCached);
        Assert.Single(stillCached!);

        // ...but the fresh gate must see the corruption and report it.
        Assert.True(service.LoadAllowlistForEditing().Attributes is null,
            "LoadAllowlistForEditing must read fresh and detect corruption the cache masks");

        // Once the throttle passes, the shared-DB watcher sees the write, drops the cache and
        // the reload fails closed (null) instead of serving the stale list.
        now = now.Add(ExchangeAdminWeb.Services.Storage.ConfigChangeWatcher.Throttle);
        Assert.Null(service.GetAllowlist());
    }

    [Fact]
    public void SaveAllowlistAndAudit_StoreCorruptedBehindAValidCache_IsRefusedAndNotOverwritten()
    {
        // aud-a28f moved the Module Configuration page's pre-save corruption re-check into
        // SaveAllowlistAndAudit, and this is the property the page's old tripwire stood for: the
        // re-check must read the store fresh. GetAllowlist would hand back the stale-but-valid list
        // cached below, the gate would pass, and the save would replace the corrupt store - discarding
        // whatever it holds.
        var service = CreateService();
        SeedAllowlist(new ExchangeAdminWeb.Services.Storage.AttributeRow(
            "extensionAttribute1", "Extension 1", "String", null, false, true, null, null, 1));

        var now = DateTime.UtcNow;
        service.ChangeWatcher.UtcNow = () => now;
        var cached = service.GetAllowlist();
        Assert.NotNull(cached);
        Assert.Same(cached, service.GetAllowlist());
        // The page loaded the valid store; the save below is made from that view.
        var loaded = service.LoadAllowlistForEditing();

        // A row whose choices cannot be parsed - the store's corrupt state - written behind the cache.
        _attrStore!.Write((connection, tx) =>
        {
            using var insert = connection.CreateCommand();
            insert.Transaction = tx;
            insert.CommandText =
                "INSERT INTO editable_attribute (name, label, type, choices_json, required, allow_clear, level) " +
                "VALUES ('department', 'Department', 'Choice', '{not valid json', 0, 0, 1);";
            insert.ExecuteNonQuery();
        }, TestContext.Current.CancellationToken);
        Assert.Same(cached, service.GetAllowlist());

        var result = service.SaveAllowlistAndAudit(
            [new EditableAttribute("title", "Title", "String", null, false, true, null, null)],
            loaded.Version, "EXAMPLE\\admin", "10.0.0.9", TestContext.Current.CancellationToken);

        Assert.False(result.Success);
        Assert.True(result.StoreCorrupt);
        Assert.True(service.LoadAllowlistForEditing().Attributes is null, "the save replaced the corrupt store");
    }

    [Fact]
    public void LoadAllowlistForEditing_ValidFile_IsNotCorrupt()
    {
        WriteAllowlistConfig(new
        {
            Attributes = new[]
            {
                new { Name = "extensionAttribute1", Label = "Extension 1", Type = "String", Required = false, AllowClear = true }
            }
        });

        var service = CreateService();
        Assert.NotNull(service.LoadAllowlistForEditing().Attributes);
    }

    [Fact]
    public void LoadAllowlistForEditing_NoFile_IsNotCorrupt()
    {
        // No config file is a valid "nothing allowlisted" state, not corruption.
        var configPath = Path.Combine(_configDir, "ad-editable-attributes.json");
        if (File.Exists(configPath)) File.Delete(configPath);

        var service = CreateService();
        Assert.NotNull(service.LoadAllowlistForEditing().Attributes);
    }

    // --- DefaultSearchBase Enforcement (Conceptual) ---

    [Fact]
    public void GetAllowlist_ValidChoiceWithChoicesProvided_Succeeds()
    {
        // Verify that a Choice attribute with valid choices passes validation
        WriteAllowlistConfig(new
        {
            Attributes = new[]
            {
                new { Name = "department", Label = "Department", Type = "Choice", Choices = new[] { "IT", "HR", "Finance" }, Required = true, AllowClear = false }
            }
        });

        var service = CreateService();
        var allowlist = service.GetAllowlist();

        Assert.NotNull(allowlist);
        Assert.Single(allowlist!);
        Assert.Equal("department", allowlist[0].Name);
    }

    // --- SaveAllowlistAndAudit Atomic Write ---

    [Fact]
    public void SaveAllowlistAndAudit_PersistsAndReadsBack()
    {
        var service = CreateService();
        var attrs = new List<EditableAttribute>
        {
            new("extensionAttribute1", "Extension 1", "String", null, false, true, 256, null),
            new("department", "Department", "Choice", new[] { "IT", "HR" }, true, false, null, null)
        };

        var saved = service.SaveAllowlistAndAudit(attrs, service.LoadAllowlistForEditing().Version, "EXAMPLE\\admin", "10.0.0.9", TestContext.Current.CancellationToken);
        Assert.True(saved.Success, saved.Error);
        service.InvalidateAllowlistCache();

        var loaded = service.GetAllowlist();
        Assert.NotNull(loaded);
        Assert.Equal(2, loaded!.Count);
        var dept = loaded.Single(a => a.Name == "department");
        Assert.Equal("Choice", dept.Type);
        Assert.Equal(new[] { "IT", "HR" }, dept.Choices);
        Assert.True(dept.Required);
        var ext = loaded.Single(a => a.Name == "extensionAttribute1");
        Assert.Equal(256, ext.MaxLength);
    }

    // --- A Denylisted Row in the Store Is Stripped on Re-read ---

    [Fact]
    public void ADenylistedRowInTheStore_IsNotReturnedByGetAllowlist()
    {
        var service = CreateService();

        // The audited save refuses a denylisted name (AllowlistSaveAuditTests), so only a write that
        // goes round it - a database edit - can store one; GetAllowlist strips it on load.
        SeedAllowlist(
            new ExchangeAdminWeb.Services.Storage.AttributeRow("extensionAttribute1", "Extension 1", "String", null, false, true, null, null, 1),
            new ExchangeAdminWeb.Services.Storage.AttributeRow("memberOf", "Member Of", "String", null, false, true, null, null, 1));

        var loaded = service.GetAllowlist();
        Assert.NotNull(loaded);
        Assert.Single(loaded!);
        Assert.Equal("extensionAttribute1", loaded[0].Name);
    }

    // --- Edge Cases for IsDenylisted ---

    [Theory]
    [InlineData("")]
    [InlineData("a")]
    [InlineData("last")]
    [InlineData("msD")]
    [InlineData("msd-something")]
    public void IsDenylisted_NearMissPrefixes_ReturnsFalse(string attributeName)
    {
        // These should NOT match the prefixes "lastLogon" or "msDS-"
        Assert.False(ADAttributeEditorService.IsDenylisted(attributeName));
    }

    [Theory]
    [InlineData("lastLogon")]
    [InlineData("msDS-")]
    public void IsDenylisted_ExactPrefixString_ReturnsTrue(string attributeName)
    {
        // The prefix itself should be denied (starts with the prefix)
        Assert.True(ADAttributeEditorService.IsDenylisted(attributeName));
    }

    // --- Failure-path auditing (source-level guard) ---

    [Fact]
    public void WritePrepared_ThrownSetAdUserFailure_IsAudited()
    {
        // Set-ADUser runs with -ErrorAction Stop, so real failures THROW from
        // ps.Invoke() and bypass the HadErrors branch. This source-level guard
        // (same approach as PageAuthorizationRecheckTests) fails if the
        // catch-and-audit around the Set-ADUser invoke, in the save's write half,
        // is ever removed, which would recreate the unaudited-failure dead branch.
        // The command is built by BuildTheWrite before the last check; WritePrepared issues it.
        var source = ReadServiceSource("ADAttributeEditorService.cs");
        Assert.Contains("AddCommand(\"Set-ADUser\")", source[source.IndexOf("private static void BuildTheWrite", StringComparison.Ordinal)..], StringComparison.Ordinal);
        var start = source.IndexOf("private AttributeSaveResult WritePrepared", StringComparison.Ordinal);
        Assert.True(start >= 0, "WritePrepared not found");
        var setAdUser = source.IndexOf("ps.Invoke();", start, StringComparison.Ordinal);
        Assert.True(setAdUser >= 0, "the Set-ADUser invoke not found in WritePrepared");

        // The thrown failure is kept and handed to the read-back, which records the outcome - confirmed, failed or not
        // known - on every path (the executed tests in ADAttributeEditorPinAndSyntaxTests hold each).
        var afterSetAdUser = source[setAdUser..];
        var catchIdx = afterSetAdUser.IndexOf("catch (Exception ex)", StringComparison.Ordinal);
        Assert.True(catchIdx >= 0, "Set-ADUser invoke is no longer wrapped in try/catch");
        Assert.Contains("writeError = ",
            afterSetAdUser[catchIdx..afterSetAdUser.IndexOf("ps.Commands.Clear()", catchIdx, StringComparison.Ordinal)]);
        Assert.Contains("ConfirmedOrNot(prepared, target, allowlist, performedBy, ip, ticket, servicedNote, writeError)", afterSetAdUser, StringComparison.Ordinal);
    }

    private static string ReadServiceSource(string fileName)
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null)
        {
            var path = Path.Combine(dir.FullName, "Services", fileName);
            if (File.Exists(path))
                return File.ReadAllText(path);
            dir = dir.Parent;
        }

        throw new FileNotFoundException($"Could not locate Services/{fileName} from test base directory.");
    }
}
