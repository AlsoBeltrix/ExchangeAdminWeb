using ExchangeAdminWeb.Modules;
using ExchangeAdminWeb.Services;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;

namespace ExchangeAdminWeb.Tests;

/// <summary>
/// PlatformCutover. On an instance that is on the Delinea Platform the secret ID a module needs is its Platform
/// counterpart, so "is this module configured" looks at the counterpart and a message that tells an administrator which
/// field to fill in names the counterpart. On an old-vault instance every answer and every message is what it was, pinned
/// here to the character. The real services over a network that refuses every request.
/// </summary>
public sealed class SecretIdFieldNameTests : IDisposable
{
    private readonly TempDir _temp = new();
    private readonly List<string> _log = [];

    public void Dispose() => _temp.Dispose();

    private IConfiguration Settings(bool platform) => new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
    {
        ["Audit:LogRoot"] = _temp.Path,
        ["Delinea:SecretServerUrl"] = "https://vault.example.test",
        ["Delinea:PlatformTokenUrl"] = platform ? "https://platform.example.test/token" : null,
    }).Build();

    private IWebHostEnvironment Environment()
    {
        var env = Substitute.For<IWebHostEnvironment>();
        env.ContentRootPath.Returns(_temp.Path);
        return env;
    }

    private ModuleConfigService ModuleConfig(bool platform) =>
        new(new ModuleCatalog(), Environment(), TestConfigStore.CreateModuleConfig(_temp.Path), NullLogger<ModuleConfigService>.Instance,
            VaultSettings.FromConfiguration(Settings(platform)));

    private static IHttpClientFactory NoNetwork()
    {
        var http = Substitute.For<IHttpClientFactory>();
        http.CreateClient(Arg.Any<string>()).Returns(_ => new HttpClient(new Refusing()));
        return http;
    }

    private DelineaService Vault(bool platform)
    {
        var settings = Settings(platform);
        var extendedLog = new ExtendedLogService(settings, Environment(), TestConfigStore.CreateAppSettings(_temp.Path), NullLogger<ExtendedLogService>.Instance);
        var trace = new OperationTraceService(settings, new JsonlLogService(settings, NullLogger<JsonlLogService>.Instance));
        return new DelineaService(NoNetwork(), settings, NullLogger<DelineaService>.Instance, extendedLog, trace, _ => (null, null));
    }

    // ---- the name a message gives a field -----------------------------------------------------------------

    [Theory]
    [InlineData(false, "DelineaSecretId", "DelineaSecretId")]
    [InlineData(false, "GraphDelineaSecretId", "GraphDelineaSecretId")]
    [InlineData(false, "Graph App Delinea Secret ID", "Graph App Delinea Secret ID")]
    [InlineData(false, "AD Delinea Secret ID", "AD Delinea Secret ID")]
    [InlineData(true, "DelineaSecretId", "PlatformDelineaSecretId")]
    [InlineData(true, "GraphDelineaSecretId", "PlatformGraphDelineaSecretId")]
    [InlineData(true, "Graph App Delinea Secret ID", "Graph App Delinea Secret ID (Delinea Platform)")]
    [InlineData(true, "AD Delinea Secret ID", "AD Delinea Secret ID (Delinea Platform)")]
    public void AMessageNamesTheFieldThisInstanceReads(bool platform, string name, string expected)
    {
        Assert.Equal(expected, ModuleConfig(platform).SecretIdFieldName(name));
    }

    // The label a message gives is the label Module Config shows for the field, on either kind of instance.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void TheLabelAMessageGives_IsTheLabelModuleConfigShows(bool platform)
    {
        var moduleConfig = ModuleConfig(platform);

        foreach (var module in new ModuleCatalog().GetAll())
        {
            foreach (var field in module.ConfigFields.Where(f => f.Key is "DelineaSecretId" or "GraphDelineaSecretId"))
            {
                var read = module.ConfigFields.Single(f => f.Key == moduleConfig.SecretIdKey(field.Key));
                Assert.Equal(read.Label, moduleConfig.SecretIdFieldName(field.Label));
                Assert.Equal(read.Key, moduleConfig.SecretIdFieldName(field.Key));
            }
        }
    }

    // ---- "required fields are not yet configured" ----------------------------------------------------------

    [Theory]
    [InlineData(false, "DelineaSecretId", true)]
    [InlineData(false, "PlatformDelineaSecretId", false)]
    [InlineData(true, "DelineaSecretId", false)]
    [InlineData(true, "PlatformDelineaSecretId", true)]
    public void AModuleIsConfigured_WhenTheSecretIdThisInstanceReadsIsSet(bool platform, string storedKey, bool configured)
    {
        var moduleConfig = ModuleConfig(platform);
        Assert.Contains(new ModuleCatalog().GetById("Comms10k")!.ConfigFields, f => f.Key == "DelineaSecretId" && f.Required);
        Assert.False(moduleConfig.IsModuleConfigured("Comms10k"));

        moduleConfig.SaveModuleConfig("Comms10k", new Dictionary<string, string> { [storedKey] = "31" });

        Assert.Equal(configured, moduleConfig.IsModuleConfigured("Comms10k"));
    }

    // A required field that is not a secret ID is read under its own key on either kind of instance.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ARequiredFieldThatIsNotASecretId_IsStillItsOwnKey(bool platform)
    {
        var moduleConfig = ModuleConfig(platform);
        var catalog = new ModuleCatalog();
        var module = catalog.GetAll().First(m => m.ConfigFields.Any(f => f.Required && !ModuleCatalog.IsSecretIdField(f)));
        var values = module.ConfigFields.Where(f => f.Required)
            .ToDictionary(f => ModuleCatalog.IsSecretIdField(f) ? moduleConfig.SecretIdKey(f.Key) : f.Key, _ => "set");

        moduleConfig.SaveModuleConfig(module.Id, values);
        Assert.True(moduleConfig.IsModuleConfigured(module.Id));

        var other = module.ConfigFields.First(f => f.Required && !ModuleCatalog.IsSecretIdField(f));
        values.Remove(other.Key);
        values[ModuleCatalog.PlatformSecretIdKey(other.Key)] = "set";
        moduleConfig.SaveModuleConfig(module.Id, values);
        Assert.False(moduleConfig.IsModuleConfigured(module.Id));
    }

    // ---- the messages, on each kind of instance ------------------------------------------------------------

    [Theory]
    [InlineData(false, "DHCP module not configured. Set DelineaSecretId in Module Config.")]
    [InlineData(true, "DHCP module not configured. Set PlatformDelineaSecretId in Module Config.")]
    public async Task Dhcp_NamesTheSettingToSet(bool platform, string expected)
    {
        var moduleConfig = ModuleConfig(platform);
        moduleConfig.SaveModuleConfig("DhcpAuthorization", new Dictionary<string, string> { [platform ? "DelineaSecretId" : "PlatformDelineaSecretId"] = "31" });
        var service = new DhcpAuthorizationService(NullLogger<DhcpAuthorizationService>.Instance,
            new ModuleCredentialService(moduleConfig, Vault(platform), NullLogger<ModuleCredentialService>.Instance), moduleConfig);

        Assert.Equal(expected, (await service.AuthorizeServerAsync("dhcp1.contoso.test", "192.0.2.10", authority: null)).Message);
        Assert.Equal(expected, (await service.DeauthorizeServerAsync("dhcp1.contoso.test", "192.0.2.10", authority: null)).Message);
    }

    [Theory]
    [InlineData(false, "DelineaSecretId")]
    [InlineData(true, "PlatformDelineaSecretId")]
    public async Task ModuleCredentials_LogAndRefusalsNameTheSettingToSet(bool platform, string field)
    {
        var credentials = new ModuleCredentialService(ModuleConfig(platform), Vault(platform), new Lines<ModuleCredentialService>(_log));

        var lookup = await credentials.LookupCredentialsAsync("GroupManagement", "a test", TestContext.Current.CancellationToken);

        Assert.Equal(ModuleCredentialFailure.SecretIdNotSet, lookup.Failure);
        Assert.Equal([$"Cannot retrieve credentials for GroupManagement: {field} is not configured. Purpose: a test"], _log);
        Assert.Equal(field, credentials.SecretIdFieldName);
        Assert.Equal($"AD credentials unavailable. Check the {field} configuration for GroupManagement.",
            GroupManagementService.CredentialUnavailableRefusal("GroupManagement", ModuleCredentialFailure.SecretIdNotSet, credentials.SecretIdFieldName));
        Assert.Equal($"AD credentials unavailable. The {field} for GroupManagement is set, but Delinea returned no credential for it (the application log has its reason).",
            GroupManagementService.CredentialUnavailableRefusal("GroupManagement", ModuleCredentialFailure.NotReturned, credentials.SecretIdFieldName));
        Assert.Equal($"AD credentials unavailable. The GroupManagement module configuration could not be read, so neither could its {field} (the application log records it).",
            GroupManagementService.CredentialUnavailableRefusal("GroupManagement", ModuleCredentialFailure.ConfigUnreadable, credentials.SecretIdFieldName));
    }

    // With no field named, the shared texts are the old vault's, to the character.
    [Fact]
    public void WithNoFieldNamed_TheSharedRefusalsAreWhatTheyWere()
    {
        Assert.Equal("AD credentials unavailable. Check the DelineaSecretId configuration for Mod.",
            GroupManagementService.CredentialUnavailableRefusal("Mod", ModuleCredentialFailure.SecretIdNotSet));
        Assert.Equal("On-prem AD credential is not configured for Conference Rooms (set the AD Delinea Secret ID in Module Config)",
            ConferenceRoomService.DirectoryCredentialRefusal(ModuleCredentialFailure.SecretIdNotSet));
        Assert.Equal("The on-prem AD credential for Conference Rooms could not be read from Delinea: the AD Delinea Secret ID is set, but Delinea returned no credential for it (the application log has its reason)",
            ConferenceRoomService.DirectoryCredentialRefusal(ModuleCredentialFailure.NotReturned));
        Assert.Equal("On-prem AD credential is not configured for Conference Rooms (set the AD Delinea Secret ID (Delinea Platform) in Module Config)",
            ConferenceRoomService.DirectoryCredentialRefusal(ModuleCredentialFailure.SecretIdNotSet, ModuleConfig(true).SecretIdFieldName("AD Delinea Secret ID")));
        Assert.Equal("Mod module is not configured. Set Graph App Delinea Secret ID in Module Config.",
            Assert.Throws<InvalidOperationException>(() => new GraphClientLookup(null, GraphClientFailure.SecretIdNotSet, 0).ClientOrThrow("Mod")).Message);
    }

    [Theory]
    [InlineData(false, "Graph App Delinea Secret ID")]
    [InlineData(true, "Graph App Delinea Secret ID (Delinea Platform)")]
    public async Task GraphModules_NameTheFieldToSet(bool platform, string field)
    {
        var moduleConfig = ModuleConfig(platform);
        var vault = Vault(platform);
        var factory = new GraphClientFactory(moduleConfig, vault, NoNetwork());

        Assert.Equal(field, factory.SecretIdFieldLabel);
        Assert.Equal($"MFA Reset module is not configured. Set {field} in Module Config.",
            Assert.Throws<InvalidOperationException>(() => factory.GetClientAsync("MfaReset").GetAwaiter().GetResult().ClientOrThrow("MFA Reset")).Message);

        var defender = new DefenderEndpointDeviceService(moduleConfig, vault, NoNetwork(), null!);
        Assert.Equal($"Defender for Endpoint Devices is not configured. Set {field} in Module Config.",
            (await Assert.ThrowsAsync<InvalidOperationException>(() => defender.ListDevicesAsync())).Message);

        var cloudSignIn = new CloudSignInService(NullLogger<CloudSignInService>.Instance, moduleConfig, vault, NoNetwork());
        Assert.Equal(field, cloudSignIn.SecretIdFieldLabel);
        Assert.Equal($"True Last Logon has no Graph credentials. Set {field} in Module Config.",
            (await Assert.ThrowsAsync<InvalidOperationException>(() => cloudSignIn.GetCloudSignInAsync("someone@contoso.test"))).Message);
    }

    // The pages and services that say "set <field>" take the field's name from the instance, none spells it out.
    [Theory]
    [InlineData("Components", "Pages", "IntuneDevices.razor", "Set @IntuneDeviceService.SecretIdFieldLabel in Module Config.")]
    [InlineData("Components", "Pages", "M365GroupManagement.razor", "Set @GroupService.SecretIdFieldLabel in Module Config.")]
    [InlineData("Components", "Pages", "NamedLocations.razor", "Set @LocationService.SecretIdFieldLabel in Module Config.")]
    [InlineData("Components", "Pages", "RiskyUsers.razor", "Set @RiskyUsersService.SecretIdFieldLabel in Module Config.")]
    [InlineData("Components", "Pages", "ServiceHealth.razor", "Set @HealthService.SecretIdFieldLabel in Module Config.")]
    [InlineData("Components", "Pages", "TrueLastLogon.razor", "Set {CloudSignIn.SecretIdFieldLabel} in Module Config.")]
    [InlineData("Services", "EmergencyDisableService.cs", "", "module's {_moduleConfig?.SecretIdFieldName(\"GraphDelineaSecretId\") ?? \"GraphDelineaSecretId\"}.")]
    [InlineData("Services", "EmergencyDisableService.cs", "", "module's {_moduleConfig?.SecretIdFieldName(\"DelineaSecretId\") ?? \"DelineaSecretId\"}.")]
    [InlineData("Services", "MessageTraceService.cs", "", "Message Analysis {_moduleCredentials?.SecretIdFieldName ?? \"DelineaSecretId\"} is not configured")]
    [InlineData("Services", "ADAttributeEditorService.cs", "", "Configure the module's {_moduleConfig?.SecretIdFieldName(\"Delinea Secret ID\") ?? \"Delinea Secret ID\"}.")]
    [InlineData("Services", "LicensingUpdatesService.cs", "", "Configure the module's {_moduleConfig?.SecretIdFieldName(\"Delinea Secret ID\") ?? \"Delinea Secret ID\"}.")]
    public void EveryOtherPlaceThatNamesTheField_TakesItFromTheInstance(string a, string b, string c, string expected)
    {
        var parts = new[] { a, b, c }.Where(p => p.Length > 0).ToArray();
        var text = File.ReadAllText(AuditCategoryFilingTests.FindRepoFile(parts));

        Assert.Contains(expected, text, StringComparison.Ordinal);
        Assert.DoesNotContain("Set Graph App Delinea Secret ID in Module Config", text, StringComparison.Ordinal);
        Assert.DoesNotContain("module's DelineaSecretId.", text, StringComparison.Ordinal);
        Assert.DoesNotContain("Message Analysis DelineaSecretId", text, StringComparison.Ordinal);
        Assert.DoesNotContain("the module's Delinea Secret ID.\"", text, StringComparison.Ordinal);
    }

    private sealed class Refusing : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            throw new InvalidOperationException("no request may be sent by this test");
    }

    private sealed class Lines<T>(List<string> lines) : ILogger<T>
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            lines.Add(formatter(state, exception));
    }
}
