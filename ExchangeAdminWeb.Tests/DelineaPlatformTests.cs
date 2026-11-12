using System.Net;
using System.Text;
using ExchangeAdminWeb.Modules;
using ExchangeAdminWeb.Services;
using ExchangeAdminWeb.Services.Storage;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;

namespace ExchangeAdminWeb.Tests;

/// <summary>
/// docs/DelineaPlatform-Plan.md A1 to A7. The vault login is chosen once from an instance's settings: with
/// Delinea:PlatformTokenUrl unset every request is what it was; with it set the token comes from the Platform, the
/// secret from the v2 call, and a secret ID from the setting's Platform counterpart only.
/// PlatformCutover: the old-vault cases and the counterpart cases go with the old login after the cutover.
/// </summary>
/// <remarks>
/// The real services over a handler that records every request whole and answers from this fixture. No vault, token
/// endpoint, directory or Graph is reached; the addresses are example.test.
/// </remarks>
public sealed class DelineaPlatformTests : IDisposable
{
    private const string VaultUrl = "https://vault.example.test/SecretServer";
    private const string PlatformTokenUrl = "https://platform.example.test/identity/api/oauth2/token/xpmplatform";
    private const string Token = "fixture-token-not-for-any-log";
    private const string SecretValue = "fixture-secret-value-not-for-any-log";
    private const string BodyMarker = "fixture-body-marker-not-for-any-log";

    private readonly TempDir _temp = new();
    private readonly Recorder _net = new();
    private readonly CapturingLogger _logger = new();
    private readonly List<IDisposable> _disposables = [];

    public void Dispose()
    {
        foreach (var disposable in _disposables)
            disposable.Dispose();
        _net.Dispose();
        _temp.Dispose();
    }

    private IConfiguration Settings(bool platform, string? vaultUrl = VaultUrl, string? tokenUrl = PlatformTokenUrl,
        Dictionary<string, string?>? more = null)
    {
        var values = new Dictionary<string, string?>
        {
            ["Audit:LogRoot"] = _temp.Path,
            ["Audit:RotationPeriod"] = "daily",
        };
        if (vaultUrl != null)
            values["Delinea:SecretServerUrl"] = vaultUrl;
        if (platform)
            values["Delinea:PlatformTokenUrl"] = tokenUrl;
        foreach (var pair in more ?? [])
            values[pair.Key] = pair.Value;
        return new ConfigurationBuilder().AddInMemoryCollection(values).Build();
    }

    private IWebHostEnvironment Environment()
    {
        var env = Substitute.For<IWebHostEnvironment>();
        env.ContentRootPath.Returns(_temp.Path);
        return env;
    }

    private IHttpClientFactory Http()
    {
        var http = Substitute.For<IHttpClientFactory>();
        http.CreateClient(Arg.Any<string>()).Returns(_ => new HttpClient(_net, disposeHandler: false));
        return http;
    }

    private DelineaService Vault(IConfiguration settings, Func<string, (string?, string?)>? bootstrap = null)
    {
        var extendedLog = new ExtendedLogService(settings, Environment(), new AppSettingRepository(TestConfigStore.Create(_temp.Path)),
            NullLogger<ExtendedLogService>.Instance);
        extendedLog.SetLevel("Debug");
        _disposables.Add(extendedLog);
        var trace = new OperationTraceService(settings, new JsonlLogService(settings, NullLogger<JsonlLogService>.Instance));
        return new DelineaService(Http(), settings, _logger, extendedLog, trace, bootstrap ?? (_ => ("fixture-client", "fixture-key")))
        {
            CredentialWindow = TimeSpan.Zero,
        };
    }

    private ModuleConfigService ModuleConfig(IConfiguration? settings) =>
        new(new ModuleCatalog(), Environment(), TestConfigStore.CreateModuleConfig(_temp.Path), NullLogger<ModuleConfigService>.Instance,
            settings is null ? null : VaultSettings.FromConfiguration(settings));

    private static string V1Account => Items(("fieldName", "Username", "svc-fixture"), ("fieldName", "Password", SecretValue), ("fieldName", "Domain", "CONTOSO"));

    private static string V2SlugAccount => Items(("slug", "username", "svc-fixture"), ("slug", "password", SecretValue), ("slug", "domain", "CONTOSO"));

    private static string Items(params (string NameProperty, string Name, string Value)[] items) =>
        "{\"id\":31,\"name\":\"" + BodyMarker + "\",\"items\":["
        + string.Join(",", items.Select(i => $"{{\"{i.NameProperty}\":\"{i.Name}\",\"itemValue\":\"{i.Value}\"}}"))
        + "]}";

    // ---- A1: with the setting unset, every request is what it was ---------------------------------------

    [Fact]
    public async Task OldVault_TheTokenRequestAndTheSecretRequest_AreWhatTheyWere()
    {
        _net.SecretBody = V1Account;
        var vault = Vault(Settings(platform: false));

        var credential = await vault.GetCredentialsBySecretIdAsync(31, TestContext.Current.CancellationToken);
        var fields = await vault.GetSecretFieldsAsync(31, TestContext.Current.CancellationToken);

        Assert.Equal(("svc-fixture", SecretValue, "CONTOSO"), credential);
        Assert.Equal(SecretValue, fields!["password"]);
        Assert.Equal(
        [
            "POST https://vault.example.test/SecretServer/oauth2/token\n"
            + "Content-Type: application/x-www-form-urlencoded\n"
            + "\n"
            + "grant_type=client_credentials&client_id=sdk-client-fixture-client&client_secret=fixture-key",
            "GET https://vault.example.test/SecretServer/api/v1/secrets/31\n"
            + "Authorization: Bearer " + Token + "\n"
            + "\n",
            "GET https://vault.example.test/SecretServer/api/v1/secrets/31\n"
            + "Authorization: Bearer " + Token + "\n"
            + "\n",
        ], _net.Requests);
    }

    [Fact]
    public async Task OldVault_AStoredNameThatAlreadyCarriesThePrefix_IsSentAsItIs()
    {
        _net.SecretBody = V1Account;
        var vault = Vault(Settings(platform: false), _ => ("SDK-Client-already", "fixture-key"));

        await vault.GetCredentialsBySecretIdAsync(31, TestContext.Current.CancellationToken);

        Assert.EndsWith("\ngrant_type=client_credentials&client_id=SDK-Client-already&client_secret=fixture-key", _net.Requests[0], StringComparison.Ordinal);
    }

    // The old vault's parser is the old parser: an item with no display name fails the read, slug or no slug.
    [Fact]
    public async Task OldVault_AResponseWithSlugsOnly_FailsTheRead_AsBefore()
    {
        _net.SecretBody = V2SlugAccount;
        var vault = Vault(Settings(platform: false));

        Assert.Null(await vault.GetCredentialsBySecretIdAsync(31, TestContext.Current.CancellationToken));
        Assert.Null(await vault.GetSecretFieldsAsync(31, TestContext.Current.CancellationToken));
    }

    // ---- A2: with the setting set, the Platform login and the v2 read ------------------------------------

    [Fact]
    public async Task Platform_TheTokenIsAskedOfThePlatform_WithTheStoredNameAsItIs_AndTheSecretOfTheV2Call()
    {
        _net.SecretBody = V2SlugAccount;
        var vault = Vault(Settings(platform: true));

        var credential = await vault.GetCredentialsBySecretIdAsync(31, TestContext.Current.CancellationToken);
        var fields = await vault.GetSecretFieldsAsync(31, TestContext.Current.CancellationToken);

        Assert.Equal(("svc-fixture", SecretValue, "CONTOSO"), credential);
        Assert.Equal(SecretValue, fields!["Password"]);
        Assert.Equal(
        [
            "POST https://platform.example.test/identity/api/oauth2/token/xpmplatform\n"
            + "Content-Type: application/x-www-form-urlencoded\n"
            + "\n"
            + "grant_type=client_credentials&scope=xpmheadless&client_id=fixture-client&client_secret=fixture-key",
            "GET https://vault.example.test/SecretServer/api/v2/secrets/31\n"
            + "Accept: application/json\n"
            + "Authorization: Bearer " + Token + "\n"
            + "\n",
            "GET https://vault.example.test/SecretServer/api/v2/secrets/31\n"
            + "Accept: application/json\n"
            + "Authorization: Bearer " + Token + "\n"
            + "\n",
        ], _net.Requests);
    }

    [Fact]
    public async Task Platform_NoRequestCarriesThePrefix_OrGoesToTheOldLoginOrTheV1Call()
    {
        _net.SecretBody = V2SlugAccount;
        var vault = Vault(Settings(platform: true, vaultUrl: "https://vault.example.test/"));

        await vault.GetCredentialsBySecretIdAsync(31, TestContext.Current.CancellationToken);

        Assert.Equal(2, _net.Requests.Count);
        Assert.All(_net.Requests, request =>
        {
            Assert.DoesNotContain("sdk-client-", request, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("/oauth2/token\n", request, StringComparison.Ordinal);
            Assert.DoesNotContain("/api/v1/", request, StringComparison.Ordinal);
        });
        Assert.StartsWith("GET https://vault.example.test/api/v2/secrets/31\n", _net.Requests[1], StringComparison.Ordinal);
    }

    // No fallback: a Platform login that is refused is a failed read. The old login is never tried.
    [Fact]
    public async Task Platform_ARefusedLogin_FailsTheRead_AndTheOldLoginIsNeverTried()
    {
        _net.TokenStatus = _ => HttpStatusCode.Unauthorized;
        var vault = Vault(Settings(platform: true));

        Assert.Null(await vault.GetCredentialsBySecretIdAsync(31, TestContext.Current.CancellationToken));

        Assert.NotEmpty(_net.Requests);
        Assert.All(_net.Requests, request => Assert.StartsWith("POST " + PlatformTokenUrl + "\n", request, StringComparison.Ordinal));
    }

    // ---- A3: the token is kept and renewed, and a failed login reloads the stored credential once --------

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task TheTokenIsKept_AndAskedForAgainInsideFiveMinutesOfItsExpiry(bool platform)
    {
        _net.SecretBody = platform ? V2SlugAccount : V1Account;
        var vault = Vault(Settings(platform));

        await vault.GetCredentialsBySecretIdAsync(31, TestContext.Current.CancellationToken);
        await vault.GetCredentialsBySecretIdAsync(31, TestContext.Current.CancellationToken);
        Assert.Equal(1, _net.TokenRequests);

        _net.ExpiresIn = 200; // inside the five minutes at once
        var shortLived = Vault(Settings(platform));
        _net.Requests.Clear();
        await shortLived.GetCredentialsBySecretIdAsync(31, TestContext.Current.CancellationToken);
        await shortLived.GetCredentialsBySecretIdAsync(31, TestContext.Current.CancellationToken);
        Assert.Equal(2, _net.TokenRequests);
    }

    [Theory]
    [InlineData(true, "client_id=second-client&client_secret=second-key")]
    [InlineData(false, "client_id=sdk-client-second-client&client_secret=second-key")]
    public async Task AFailedLogin_ReloadsTheStoredCredential_AndTriesOnceMore(bool platform, string retried)
    {
        _net.SecretBody = platform ? V2SlugAccount : V1Account;
        _net.TokenStatus = body => body.Contains("first-client", StringComparison.Ordinal) ? HttpStatusCode.BadRequest : HttpStatusCode.OK;
        var reads = 0;
        var vault = Vault(Settings(platform), _ => ++reads == 1 ? ("first-client", "first-key") : ("second-client", "second-key"));

        var credential = await vault.GetCredentialsBySecretIdAsync(31, TestContext.Current.CancellationToken);

        Assert.Equal(("svc-fixture", SecretValue, "CONTOSO"), credential);
        Assert.Equal(2, _net.TokenRequests);
        Assert.EndsWith(retried, _net.Requests[1], StringComparison.Ordinal);
        Assert.StartsWith(_net.Requests[0][.._net.Requests[0].IndexOf('\n')], _net.Requests[1], StringComparison.Ordinal);
    }

    [Fact]
    public async Task Platform_ASecretReadTheVaultRefusesAsUnauthorised_TakesANewTokenAndReadsOnceMore()
    {
        _net.SecretBody = V2SlugAccount;
        _net.SecretStatus = attempt => attempt == 1 ? HttpStatusCode.Unauthorized : HttpStatusCode.OK;
        var vault = Vault(Settings(platform: true));

        var credential = await vault.GetCredentialsBySecretIdAsync(31, TestContext.Current.CancellationToken);

        Assert.NotNull(credential);
        Assert.Equal(2, _net.TokenRequests);
        Assert.Equal(2, _net.Requests.Count(r => r.StartsWith("GET https://vault.example.test/SecretServer/api/v2/secrets/31\n", StringComparison.Ordinal)));
    }

    // ---- A4: a field is found by its display name, or on the Platform by its slug -------------------------

    [Theory]
    [InlineData("Username", "username")]
    [InlineData("Username", "user-name")]
    [InlineData("Password", "password")]
    [InlineData("Domain", "domain")]
    [InlineData("Tenant ID", "tenant-id")]
    [InlineData("Tenant ID", "tenant_id")]
    [InlineData("Tenant ID", "TenantId")]
    [InlineData("Application ID", "application-id")]
    [InlineData("Application ID", "application id")]
    [InlineData("Client Secret", "client-secret")]
    [InlineData("Client Secret", "CLIENT_SECRET")]
    public async Task Platform_AFieldWithNoDisplayName_IsFoundByItsSlug(string asked, string slug)
    {
        _net.SecretBody = Items(("slug", "something-else", "other"), ("slug", slug, "the-value"));
        var vault = Vault(Settings(platform: true));

        var fields = await vault.GetSecretFieldsAsync(31, TestContext.Current.CancellationToken);
        Assert.NotNull(fields);

        Assert.Equal("the-value", fields.GetValueOrDefault(asked));
        Assert.Null(fields.GetValueOrDefault("Not " + asked));
    }

    [Theory]
    [InlineData("Username")]
    [InlineData("Password")]
    [InlineData("Domain")]
    public async Task Platform_AnAccountSecretWithSlugsOnly_IsRead_AndOneShortOfAFieldIsNoCredentialAtAll(string missing)
    {
        var all = new[] { ("slug", "username", "svc-fixture"), ("slug", "password", SecretValue), ("slug", "domain", "CONTOSO") };
        var vault = Vault(Settings(platform: true));

        _net.SecretBody = Items(all);
        Assert.Equal(("svc-fixture", SecretValue, "CONTOSO"), await vault.GetCredentialsBySecretIdAsync(31, TestContext.Current.CancellationToken));

        _net.SecretBody = Items(all.Where(i => !string.Equals(i.Item2, missing, StringComparison.OrdinalIgnoreCase)).ToArray());
        Assert.Null(await vault.GetCredentialsBySecretIdAsync(31, TestContext.Current.CancellationToken));
        Assert.Contains(_logger.Lines, line => line.Contains("missing", StringComparison.Ordinal) && line.Contains("31", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Platform_ADisplayName_IsUsedWhenTheResponseCarriesOne_AsToday()
    {
        _net.SecretBody = "{\"items\":[{\"fieldName\":\"Tenant ID\",\"slug\":\"something-unrelated\",\"itemValue\":\"by-name\"},"
            + "{\"fieldName\":\"\",\"slug\":\"application-id\",\"itemValue\":\"by-slug\"},"
            + "{\"fieldName\":null,\"slug\":\"client-secret\",\"itemValue\":\"by-slug-too\"}]}";
        var vault = Vault(Settings(platform: true));

        var fields = await vault.GetSecretFieldsAsync(31, TestContext.Current.CancellationToken);
        Assert.NotNull(fields);

        Assert.Equal("by-name", fields.GetValueOrDefault("Tenant ID"));
        Assert.Equal("by-slug", fields.GetValueOrDefault("Application ID"));
        Assert.Equal("by-slug-too", fields.GetValueOrDefault("Client Secret"));
        Assert.Null(fields.GetValueOrDefault("something-unrelated"));
    }

    // A Graph app secret short of a field builds no client: never one over a partial credential.
    [Theory]
    [InlineData("tenant-id")]
    [InlineData("application-id")]
    [InlineData("client-secret")]
    public async Task Platform_AGraphSecretShortOfAField_BuildsNoClient(string missing)
    {
        var settings = Settings(platform: true);
        var moduleConfig = ModuleConfig(settings);
        moduleConfig.SaveModuleConfig("MfaReset", new Dictionary<string, string> { ["PlatformGraphDelineaSecretId"] = "31" });
        var all = new[] { ("slug", "tenant-id", "t"), ("slug", "application-id", "a"), ("slug", "client-secret", SecretValue) };
        var factory = new GraphClientFactory(moduleConfig, Vault(settings), Http());

        _net.SecretBody = Items(all);
        Assert.Equal(GraphClientFailure.None, (await factory.GetClientAsync("MfaReset")).Failure);

        _net.SecretBody = Items(all.Where(i => i.Item2 != missing).ToArray());
        var lookup = await factory.GetClientAsync("MfaReset");
        Assert.Null(lookup.Client);
        Assert.Equal(GraphClientFailure.SecretIncomplete, lookup.Failure);
        Assert.Equal("Graph API credentials incomplete in Secret Server.",
            Assert.Throws<InvalidOperationException>(() => lookup.ClientOrThrow("MFA Reset")).Message);
    }

    // ---- A5: settings that name the Platform but cannot work stop start-up, naming the setting ------------

    [Theory]
    [InlineData("http://platform.example.test/token")]
    [InlineData("platform.example.test/token")]
    [InlineData("/identity/api/oauth2/token")]
    [InlineData("ftp://platform.example.test/token")]
    public void APlatformTokenAddressThatIsNotAbsoluteHttps_StopsStartUp_NamingTheSetting(string tokenUrl)
    {
        var settings = Settings(platform: true, tokenUrl: tokenUrl);

        var refusal = Assert.Throws<InvalidOperationException>(() => VaultSettings.FromConfiguration(settings));

        Assert.Equal("Delinea:PlatformTokenUrl must be an absolute https address. Correct it in appsettings.json, or remove it to use the Secret Server login.", refusal.Message);
        Assert.DoesNotContain(tokenUrl, refusal.Message, StringComparison.Ordinal);
        Assert.Equal(refusal.Message, Assert.Throws<InvalidOperationException>(() => Vault(settings)).Message);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("  ")]
    public void APlatformTokenAddressWithNoVaultAddress_StopsStartUp_NamingTheSetting(string? vaultUrl)
    {
        var settings = Settings(platform: true, vaultUrl: vaultUrl);

        var refusal = Assert.Throws<InvalidOperationException>(() => VaultSettings.FromConfiguration(settings));

        Assert.Equal("Delinea:SecretServerUrl is not set, and Delinea:PlatformTokenUrl is: the Delinea Platform login needs both. Set Delinea:SecretServerUrl in appsettings.json to the address secrets are read from.", refusal.Message);
    }

    // An instance that works today is not looked at: no Platform setting, no new refusal - whatever else it holds.
    [Theory]
    [InlineData(null, VaultUrl)]
    [InlineData("", VaultUrl)]
    [InlineData("   ", VaultUrl)]
    [InlineData(null, null)]
    [InlineData(null, "not-an-address")]
    public void SettingsThatDoNotNameThePlatform_AreNotLookedAt(string? tokenUrl, string? vaultUrl)
    {
        var settings = Settings(platform: tokenUrl != null, vaultUrl: vaultUrl, tokenUrl: tokenUrl);

        var read = VaultSettings.FromConfiguration(settings);

        Assert.False(read.UsesPlatform);
        Assert.Null(read.PlatformTokenUrl);
        Assert.Equal(vaultUrl, read.SecretServerUrl);
    }

    // Start-up reads the settings once, before the app is built, inside a block that logs the refusal as fatal and
    // rethrows; the one object it reads is what the container hands out; and nothing reads them a second time.
    [Fact]
    public void StartUp_ReadsTheVaultSettingsOnce_BeforeTheAppIsBuilt_AndRegistersThatOneObject()
    {
        var program = File.ReadAllText(AuditCategoryFilingTests.FindRepoFile("Program.cs"));

        var read = program.IndexOf("vaultSettings = VaultSettings.FromConfiguration(builder.Configuration);", StringComparison.Ordinal);
        var fatal = program.IndexOf("catch (InvalidOperationException ex)", read, StringComparison.Ordinal);
        var registered = program.IndexOf("builder.Services.AddSingleton(vaultSettings);", StringComparison.Ordinal);
        var built = program.IndexOf("builder.Build()", StringComparison.Ordinal);
        Assert.True(read > 0 && read < fatal && fatal < registered && registered < built,
            "Program.cs must read the vault settings, refuse fatally, and register the one object, before builder.Build().");
        Assert.Contains("Log.Fatal(ex.Message);", program.Substring(fatal, 120), StringComparison.Ordinal);
        Assert.Contains("throw;", program.Substring(fatal, 160), StringComparison.Ordinal);

        foreach (var file in Directory.GetFiles(Path.GetDirectoryName(AuditCategoryFilingTests.FindRepoFile("Program.cs"))!, "*.*", SearchOption.AllDirectories)
                     .Where(f => (f.EndsWith(".cs", StringComparison.Ordinal) || f.EndsWith(".razor", StringComparison.Ordinal))
                         && !f.Contains("ExchangeAdminWeb.Tests", StringComparison.Ordinal)
                         && !f.Contains(Path.DirectorySeparatorChar + "obj" + Path.DirectorySeparatorChar, StringComparison.Ordinal)
                         && !f.Contains(Path.DirectorySeparatorChar + "bin" + Path.DirectorySeparatorChar, StringComparison.Ordinal)))
        {
            var text = File.ReadAllText(file);
            var name = Path.GetFileName(file);
            if (name == "VaultSettings.cs")
                continue;

            Assert.False(text.Contains("[\"Delinea:", StringComparison.Ordinal), $"{name} reads a Delinea setting itself; it must be handed VaultSettings.");
            Assert.False(text.Contains("PlatformTokenUrlSetting", StringComparison.Ordinal), $"{name} reads the Platform setting itself; it must be handed VaultSettings.");

            // DelineaService.cs holds the two internal constructors tests use; the container cannot reach them.
            if (name is not ("Program.cs" or "DelineaService.cs"))
                Assert.False(text.Contains("VaultSettings.FromConfiguration(", StringComparison.Ordinal), $"{name} reads the vault settings a second time.");
        }

        Assert.Single(System.Text.RegularExpressions.Regex.Matches(program, "VaultSettings[.]FromConfiguration[(]"));
    }

    // The container can build the vault client and the resolver only from the settings start-up read: neither has a
    // public constructor that takes the configuration.
    [Fact]
    public void NeitherTheVaultClientNorTheResolver_CanBeBuiltByTheContainerFromTheConfiguration()
    {
        foreach (var type in new[] { typeof(DelineaService), typeof(ModuleConfigService) })
        {
            foreach (var constructor in type.GetConstructors())
            {
                Assert.DoesNotContain(constructor.GetParameters(), p => p.ParameterType == typeof(IConfiguration));
                Assert.Contains(constructor.GetParameters(), p => p.ParameterType == typeof(VaultSettings));
            }
        }
    }

    // The finding: appsettings.json reloads on change, the resolver was built at start-up and the vault client when first
    // used, so an edit in between left one on each vault. Built as Program.cs builds them, with the resolver resolved at
    // start-up and the vault client only after the settings changed.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task SettingsChangedAfterStartUp_ChangeNeitherServicesModeNorAnyAddress_AndTheTwoAgree(bool startedOnPlatform)
    {
        var target = "eaw-test-no-such-entry-" + Guid.NewGuid().ToString("N");
        var settings = Settings(startedOnPlatform, more: new() { ["Delinea:CredentialTarget"] = target });
        var services = new ServiceCollection();
        services.AddSingleton(settings);
        services.AddSingleton(VaultSettings.FromConfiguration(settings));
        services.AddSingleton(new ModuleCatalog());
        services.AddSingleton(Environment());
        services.AddSingleton(TestConfigStore.CreateModuleConfig(_temp.Path));
        services.AddSingleton(Http());
        services.AddLogging();
        services.AddSingleton(sp => new ExtendedLogService(settings, sp.GetRequiredService<IWebHostEnvironment>(),
            new AppSettingRepository(TestConfigStore.Create(_temp.Path)), NullLogger<ExtendedLogService>.Instance));
        services.AddSingleton(new JsonlLogService(settings, NullLogger<JsonlLogService>.Instance));
        services.AddSingleton<OperationTraceService>();
        services.AddSingleton<ModuleConfigService>();
        services.AddSingleton<DelineaService>();
        using var provider = services.BuildServiceProvider();
        var resolver = provider.GetRequiredService<ModuleConfigService>(); // start-up resolves it; the vault client is lazy

        // The settings file is edited while the app runs: the other login, another vault, another stored credential.
        settings["Delinea:PlatformTokenUrl"] = startedOnPlatform ? null : "https://other-platform.example.test/token";
        settings["Delinea:SecretServerUrl"] = "https://other-vault.example.test";
        settings["Delinea:CredentialTarget"] = "another-entry";
        Assert.Equal(!startedOnPlatform, VaultSettings.FromConfiguration(settings).UsesPlatform); // the edit is real

        var vault = provider.GetRequiredService<DelineaService>();
        Assert.Equal(
            startedOnPlatform
                ? (true, PlatformTokenUrl, VaultUrl + "/api/v2/secrets/", target)
                : (false, VaultUrl + "/oauth2/token", VaultUrl + "/api/v1/secrets/", target),
            vault.Endpoints);
        Assert.Equal(startedOnPlatform, resolver.UsesPlatformVault);
        Assert.Equal(vault.Endpoints.Platform, resolver.UsesPlatformVault);
        Assert.Equal(startedOnPlatform ? "PlatformDelineaSecretId" : "DelineaSecretId", resolver.SecretIdKey("DelineaSecretId"));

        // And in the requests themselves: a vault client built after the edit from the settings start-up read.
        _net.SecretBody = startedOnPlatform ? V2SlugAccount : V1Account;
        var late = new DelineaService(Http(), provider.GetRequiredService<VaultSettings>(), _logger,
            provider.GetRequiredService<ExtendedLogService>(), provider.GetRequiredService<OperationTraceService>(), _ => ("fixture-client", "fixture-key"));
        Assert.NotNull(await late.GetCredentialsBySecretIdAsync(31, TestContext.Current.CancellationToken));
        Assert.Equal(2, _net.Requests.Count);
        Assert.StartsWith(startedOnPlatform ? "POST " + PlatformTokenUrl + "\n" : "POST " + VaultUrl + "/oauth2/token\n", _net.Requests[0], StringComparison.Ordinal);
        Assert.StartsWith("GET " + VaultUrl + (startedOnPlatform ? "/api/v2/secrets/31\n" : "/api/v1/secrets/31\n"), _net.Requests[1], StringComparison.Ordinal);
        Assert.All(_net.Requests, request => Assert.DoesNotContain("other-", request, StringComparison.Ordinal));
    }

    // ---- A6: no secret, token or response body in any log, trace or message -------------------------------

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task NoSecret_Token_OrResponseBody_IsInAnyLogLine(bool platform)
    {
        var settings = Settings(platform);
        var vault = Vault(settings, _ => ("fixture-client", "fixture-key-not-for-any-log"));

        _net.SecretBody = platform ? V2SlugAccount : V1Account;
        await vault.GetCredentialsBySecretIdAsync(31, TestContext.Current.CancellationToken);
        await vault.GetSecretFieldsAsync(31, TestContext.Current.CancellationToken);
        _net.SecretBody = "{\"items\":[{\"itemValue\":\"" + SecretValue + "\",\"" + BodyMarker + "\":1}]}"; // a field with no name at all
        await vault.GetCredentialsBySecretIdAsync(31, TestContext.Current.CancellationToken);
        _net.SecretBody = "not json " + BodyMarker;
        await vault.GetCredentialsBySecretIdAsync(31, TestContext.Current.CancellationToken);
        await vault.GetSecretFieldsAsync(31, TestContext.Current.CancellationToken);
        _net.SecretStatus = _ => HttpStatusCode.Forbidden;
        await vault.GetCredentialsBySecretIdAsync(31, TestContext.Current.CancellationToken);

        var refused = Vault(settings, _ => ("fixture-client", "fixture-key-not-for-any-log"));
        _net.TokenStatus = _ => HttpStatusCode.BadRequest;
        await refused.GetCredentialsBySecretIdAsync(31, TestContext.Current.CancellationToken);
        await refused.GetSecretFieldsAsync(31, TestContext.Current.CancellationToken);

        foreach (var disposable in _disposables)
            disposable.Dispose();
        _disposables.Clear();
        var written = Directory.GetFiles(_temp.Path, "*.jsonl", SearchOption.AllDirectories).Select(File.ReadAllText).ToList();
        Assert.NotEmpty(written);
        Assert.NotEmpty(_logger.Lines);
        foreach (var line in written.Concat(_logger.Lines))
        {
            Assert.DoesNotContain(Token, line, StringComparison.Ordinal);
            Assert.DoesNotContain(SecretValue, line, StringComparison.Ordinal);
            Assert.DoesNotContain(BodyMarker, line, StringComparison.Ordinal);
            Assert.DoesNotContain("fixture-key-not-for-any-log", line, StringComparison.Ordinal);
        }
    }

    // A token address that answers with something that is not a token - a page, JSON with no token in it - is reported
    // as the token response, not as a secret that could not be read; and nothing of the response is logged.
    [Theory]
    [InlineData(true, "<html>" + BodyMarker + "</html>")]
    [InlineData(false, "<html>" + BodyMarker + "</html>")]
    [InlineData(true, "{\"error\":\"" + BodyMarker + "\"}")]
    [InlineData(true, "{\"access_token\":17,\"expires_in\":\"" + BodyMarker + "\"}")]
    [InlineData(true, "{\"access_token\":\"\",\"expires_in\":3600}")]
    public async Task ATokenResponseThatIsNotAToken_IsReportedAsTheTokenResponse_NotAsAnUnreadableSecret(bool platform, string tokenBody)
    {
        _net.TokenBody = tokenBody;
        var vault = Vault(Settings(platform));

        Assert.Null(await vault.GetCredentialsBySecretIdAsync(31, TestContext.Current.CancellationToken));
        Assert.Null(await vault.GetSecretFieldsAsync(31, TestContext.Current.CancellationToken));

        Assert.Equal(2, _net.Requests.Count); // one token request for each read; no secret was asked for
        Assert.All(_net.Requests, request => Assert.StartsWith("POST ", request, StringComparison.Ordinal));
        Assert.Equal(2, _logger.Lines.Count(line => line.StartsWith("Delinea token response could not be read: it was not the JSON expected", StringComparison.Ordinal)));
        Assert.Contains(_logger.Lines, line => line.Contains(DelineaService.TokenResponseNotReadable, StringComparison.Ordinal));
        Assert.DoesNotContain(_logger.Lines, line => line.Contains("could not be read: the vault's response was not the JSON expected", StringComparison.Ordinal));
        Assert.All(_logger.Lines, line => Assert.DoesNotContain(BodyMarker, line, StringComparison.Ordinal));
    }

    // And the other way: a good token and a secret body that is not JSON is the secret's own message, with no token message.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ASecretBodyThatIsNotJson_IsReportedAsTheSecret_NotAsTheToken(bool platform)
    {
        _net.SecretBody = "<html>" + BodyMarker + "</html>";
        var vault = Vault(Settings(platform));

        Assert.Null(await vault.GetCredentialsBySecretIdAsync(31, TestContext.Current.CancellationToken));
        Assert.Null(await vault.GetSecretFieldsAsync(31, TestContext.Current.CancellationToken));

        Assert.Contains("Secret 31 could not be read: the vault's response was not the JSON expected", _logger.Lines);
        Assert.Contains("Secret fields for secret 31 could not be read: the vault's response was not the JSON expected", _logger.Lines);
        Assert.DoesNotContain(_logger.Lines, line => line.Contains("token response", StringComparison.Ordinal));
        Assert.All(_logger.Lines, line => Assert.DoesNotContain(BodyMarker, line, StringComparison.Ordinal));
    }

    // ---- A7: on the Platform a secret ID comes from the Platform counterpart only -------------------------

    [Theory]
    [InlineData("DelineaSecretId", "PlatformDelineaSecretId")]
    [InlineData("GraphDelineaSecretId", "PlatformGraphDelineaSecretId")]
    [InlineData("DirectoryReadSecretId", "PlatformDirectoryReadSecretId")]
    [InlineData("GraphDirectoryReadSecretId", "PlatformGraphDirectoryReadSecretId")]
    public void TheResolver_ReadsThePlatformCounterpartOnThePlatform_AndTheSettingItselfOtherwise(string key, string platformKey)
    {
        Assert.Equal(platformKey, ModuleCatalog.PlatformSecretIdKey(key));
        var onPlatform = ModuleConfig(Settings(platform: true));
        var onOldVault = ModuleConfig(Settings(platform: false));
        var noSettings = ModuleConfig(null);

        onOldVault.SaveModuleConfig("AnyModule", new Dictionary<string, string> { [key] = "31" });
        Assert.Null(onPlatform.GetSecretId("AnyModule", key)); // never the old vault's ID
        Assert.Equal(31, onOldVault.GetSecretId("AnyModule", key));
        Assert.Equal(31, noSettings.GetSecretId("AnyModule", key));

        onOldVault.SaveModuleConfig("AnyModule", new Dictionary<string, string> { [key] = "31", [platformKey] = "7001" });
        Assert.Equal(7001, onPlatform.GetSecretId("AnyModule", key));
        Assert.Equal(31, onOldVault.GetSecretId("AnyModule", key));
        Assert.Equal(31, noSettings.GetSecretId("AnyModule", key));

        onOldVault.SaveModuleConfig("AnyModule", new Dictionary<string, string> { [platformKey] = "7001" });
        Assert.Equal(7001, onPlatform.GetSecretId("AnyModule", key));
        Assert.Null(onOldVault.GetSecretId("AnyModule", key)); // nor the Platform's on the old vault

        onOldVault.SaveModuleConfig("AnyModule", new Dictionary<string, string> { [key] = "31", [platformKey] = "not-a-number" });
        Assert.Null(onPlatform.GetSecretId("AnyModule", key));
    }

    // The container hands the resolver this instance's settings: registered as Program.cs registers it, with no factory.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void TheContainer_BuildsTheResolverOverTheInstancesSettings(bool platform)
    {
        var services = new ServiceCollection();
        services.AddSingleton(VaultSettings.FromConfiguration(Settings(platform)));
        services.AddSingleton(new ModuleCatalog());
        services.AddSingleton(Environment());
        services.AddSingleton(TestConfigStore.CreateModuleConfig(_temp.Path));
        services.AddSingleton<ILogger<ModuleConfigService>>(NullLogger<ModuleConfigService>.Instance);
        services.AddSingleton<ModuleConfigService>();
        using var provider = services.BuildServiceProvider();

        Assert.Equal(platform, provider.GetRequiredService<ModuleConfigService>().UsesPlatformVault);
        Assert.Contains("builder.Services.AddSingleton<ModuleConfigService>();",
            File.ReadAllText(AuditCategoryFilingTests.FindRepoFile("Program.cs")), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Platform_AModuleWithOnlyItsOldId_IsNotConfigured_AndTheVaultIsNotAsked()
    {
        var settings = Settings(platform: true);
        var moduleConfig = ModuleConfig(settings);
        moduleConfig.SaveModuleConfig("GroupManagement", new Dictionary<string, string> { ["DelineaSecretId"] = "31" });
        moduleConfig.SaveModuleConfig("MfaReset", new Dictionary<string, string> { ["GraphDelineaSecretId"] = "31" });
        moduleConfig.SaveModuleConfig("Comms10k", new Dictionary<string, string> { ["DelineaSecretId"] = "31" });
        var vault = Vault(settings);
        var credentials = new ModuleCredentialService(moduleConfig, vault, NullLogger<ModuleCredentialService>.Instance);
        var graph = new GraphClientFactory(moduleConfig, vault, Http());

        Assert.Equal(ModuleCredentialFailure.SecretIdNotSet,
            (await credentials.LookupCredentialsAsync("GroupManagement", "a test", TestContext.Current.CancellationToken)).Failure);
        Assert.Equal(GraphClientFailure.SecretIdNotSet, (await graph.GetClientAsync("MfaReset")).Failure);
        Assert.False(graph.IsConfigured("MfaReset"));
        Assert.False(new Comms10kService(NullLogger<Comms10kService>.Instance, moduleConfig, credentials).IsConfigured);
        Assert.Empty(_net.Requests);
    }

    [Fact]
    public async Task Platform_AModuleWithItsPlatformId_ReadsThatSecret_NotTheOldOne()
    {
        var settings = Settings(platform: true);
        var moduleConfig = ModuleConfig(settings);
        moduleConfig.SaveModuleConfig("GroupManagement",
            new Dictionary<string, string> { ["DelineaSecretId"] = "31", ["PlatformDelineaSecretId"] = "7001" });
        _net.SecretBody = V2SlugAccount;
        var credentials = new ModuleCredentialService(moduleConfig, Vault(settings), NullLogger<ModuleCredentialService>.Instance);

        var lookup = await credentials.LookupCredentialsAsync("GroupManagement", "a test", TestContext.Current.CancellationToken);

        Assert.Equal(ModuleCredentialFailure.None, lookup.Failure);
        Assert.StartsWith("GET https://vault.example.test/SecretServer/api/v2/secrets/7001\n", _net.Requests[^1], StringComparison.Ordinal);
        Assert.DoesNotContain(_net.Requests, request => request.Contains("/secrets/31", StringComparison.Ordinal));
    }

    // The two shared directory-read credentials follow the same rule; the appsettings fallback is an old-vault ID.
    [Fact]
    public async Task Platform_TheDirectoryReadCredentials_ComeFromTheirPlatformCounterparts_AndTheFallbackIsNotUsed()
    {
        var settings = Settings(platform: true, more: new() { ["Security:ProtectedPrincipalDirectoryReadSecretId"] = "77" });
        var moduleConfig = ModuleConfig(settings);
        var service = new ProtectedPrincipalService(Environment(), settings, moduleConfig, TestConfigStore.CreateProtectedPrincipal(_temp.Path),
            Vault(settings), NullLogger<ProtectedPrincipalService>.Instance);
        moduleConfig.UpdateModuleValues(ProtectedPrincipalService.ProtectedPrincipalsModuleKey,
            new Dictionary<string, string> { ["DirectoryReadSecretId"] = "31", ["GraphDirectoryReadSecretId"] = "32" });
        var fetched = new List<int>();
        var sidSource = new GraphOnPremisesSidSource(moduleConfig, id =>
        {
            fetched.Add(id);
            return Task.FromResult<Dictionary<string, string>?>(null);
        }, () => new HttpClient(_net, disposeHandler: false), NullLogger<GraphOnPremisesSidSource>.Instance);

        Assert.Null(service.GetDirectoryReadSecretId());
        Assert.True(service.TryGetDirectoryReadSecret(out var shown));
        Assert.Equal("", shown.Stored);
        Assert.Null(shown.FallbackInEffect);
        Assert.Equal(OnPremisesSidOutcome.NotAnswered, (await sidSource.ReadAsync(Guid.NewGuid().ToString())).Outcome);
        Assert.Empty(fetched);

        // What the admin page saves on this instance is the Platform counterpart; the old vault's IDs stay as they were.
        Assert.Equal(ModuleConfigSaveStatus.Saved, service.SaveDirectoryReadSecretId("", "7001").Status);
        Assert.Equal(ModuleConfigSaveStatus.Saved, service.SaveGraphDirectoryReadSecretId("", "7002").Status);
        Assert.Equal(7001, service.GetDirectoryReadSecretId());
        Assert.True(service.TryGetGraphDirectoryReadSecret(out var graphShown));
        Assert.Equal("7002", graphShown);
        await sidSource.ReadAsync(Guid.NewGuid().ToString());
        Assert.Equal([7002], fetched);
        Assert.Equal(
            new Dictionary<string, string>
            {
                ["DirectoryReadSecretId"] = "31",
                ["GraphDirectoryReadSecretId"] = "32",
                ["PlatformDirectoryReadSecretId"] = "7001",
                ["PlatformGraphDirectoryReadSecretId"] = "7002",
            },
            moduleConfig.GetModuleConfig(ProtectedPrincipalService.ProtectedPrincipalsModuleKey).OrderBy(p => p.Key).ToDictionary());
    }

    // ---- the second ID field, and the start-up key repair ------------------------------------------------

    [Fact]
    public void EverySecretIdField_HasItsOptionalPlatformCounterpartRightAfterIt()
    {
        var modules = new ModuleCatalog().GetAll();
        var seen = 0;

        foreach (var module in modules)
        {
            for (var i = 0; i < module.ConfigFields.Count; i++)
            {
                var field = module.ConfigFields[i];
                if (field.Key is not ("DelineaSecretId" or "GraphDelineaSecretId"))
                    continue;

                seen++;
                var twin = module.ConfigFields[i + 1];
                Assert.Equal("Platform" + field.Key, twin.Key);
                Assert.Equal(field.Label + " (Delinea Platform)", twin.Label);
                Assert.False(twin.Required);
                Assert.False(twin.IsSecret);
                Assert.Equal("Used in place of the ID above only while this instance is on the Delinea Platform; this field will be removed after the cutover.", twin.Description);
            }

            Assert.Equal(
                module.ConfigFields.Count(f => f.Key is "DelineaSecretId" or "GraphDelineaSecretId"),
                module.ConfigFields.Count(f => f.Key.StartsWith("Platform", StringComparison.Ordinal)));
        }

        Assert.True(seen >= 20, $"only {seen} secret-ID fields were found in the catalog");
    }

    [Fact]
    public void TheGraphKeyRepairAtStartUp_LeavesThePlatformIdsAlone()
    {
        var moduleConfig = ModuleConfig(null);
        moduleConfig.SaveModuleConfig("MfaReset", new Dictionary<string, string>
        {
            ["DelineaSecretId"] = "31",
            ["PlatformDelineaSecretId"] = "9",
            ["PlatformGraphDelineaSecretId"] = "7001",
        });

        Assert.Equal(["MfaReset"], moduleConfig.MigrateGraphSecretKeys());

        Assert.Equal(
            new Dictionary<string, string>
            {
                ["GraphDelineaSecretId"] = "31",
                ["PlatformDelineaSecretId"] = "9",
                ["PlatformGraphDelineaSecretId"] = "7001",
            },
            moduleConfig.GetModuleConfig("MfaReset").OrderBy(p => p.Key).ToDictionary());
    }

    // ---- the stand-ins ------------------------------------------------------------------------------------

    /// <summary>Records each request whole - method, address, headers in name order, body - and answers from the fixture.</summary>
    private sealed class Recorder : HttpMessageHandler
    {
        private int _secretAttempts;

        public List<string> Requests { get; } = [];

        public int TokenRequests => Requests.Count(r => r.StartsWith("POST ", StringComparison.Ordinal));

        public string SecretBody { get; set; } = "{\"items\":[]}";

        public int ExpiresIn { get; set; } = 3600;

        /// <summary>What the token endpoint answers a successful request with, in place of a token.</summary>
        public string? TokenBody { get; set; }

        public Func<string, HttpStatusCode> TokenStatus { get; set; } = _ => HttpStatusCode.OK;

        public Func<int, HttpStatusCode> SecretStatus { get; set; } = _ => HttpStatusCode.OK;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var body = request.Content is null ? "" : await request.Content.ReadAsStringAsync(cancellationToken);
            var text = new StringBuilder().Append(request.Method).Append(' ').Append(request.RequestUri!.OriginalString).Append('\n');
            var headers = request.Headers.Concat(request.Content?.Headers ?? Enumerable.Empty<KeyValuePair<string, IEnumerable<string>>>())
                .Where(h => h.Key != "Content-Length")
                .OrderBy(h => h.Key, StringComparer.Ordinal);
            foreach (var header in headers)
                text.Append(header.Key).Append(": ").Append(string.Join(", ", header.Value)).Append('\n');
            text.Append('\n').Append(body);
            Requests.Add(text.ToString());

            if (request.Method == HttpMethod.Post)
            {
                var status = TokenStatus(body);
                return Answer(status, status == HttpStatusCode.OK
                    ? TokenBody ?? "{\"access_token\":\"" + Token + "\",\"expires_in\":" + ExpiresIn + "}"
                    : "{\"error\":\"invalid_client\",\"error_description\":\"" + BodyMarker + "\"}");
            }

            var secretStatus = SecretStatus(++_secretAttempts);
            return Answer(secretStatus, secretStatus == HttpStatusCode.OK ? SecretBody : "{\"message\":\"" + BodyMarker + "\"}");
        }

        private static HttpResponseMessage Answer(HttpStatusCode status, string body) =>
            new(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
    }

    private sealed class CapturingLogger : ILogger<DelineaService>
    {
        public System.Collections.Concurrent.ConcurrentQueue<string> Lines { get; } = new();

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            Lines.Enqueue(formatter(state, exception) + (exception is null ? "" : " " + exception));
    }
}
