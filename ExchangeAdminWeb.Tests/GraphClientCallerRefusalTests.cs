using ExchangeAdminWeb.Services;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace ExchangeAdminWeb.Tests;

/// <summary>
/// The services that take their Graph client from the factory, run against a module whose secret is missing or
/// incomplete: each refuses, in its own words, and none goes on without a client.
/// </summary>
public sealed class GraphClientCallerRefusalTests : IDisposable
{
    private readonly GraphVaultHarness _h = new();

    public void Dispose() => _h.Dispose();

    [Fact]
    public async Task NamedLocations_WithAnIncompleteSecret_RefusesTheRead()
    {
        _h.SetGraphSecretId("NamedLocations", "42");
        _h.Network.Secrets[42] = GraphVaultHarness.GraphApp("tenant", "app");
        _h.Network.Secrets[42].Remove("Client Secret");
        var service = new NamedLocationsService(NullLogger<NamedLocationsService>.Instance, _h.Factory);

        var refusal = await Assert.ThrowsAsync<InvalidOperationException>(() => service.GetAllAsync());

        Assert.Equal("Graph API credentials incomplete in Secret Server.", refusal.Message);
        Assert.Empty(_h.Network.GraphRequests);
    }

    [Fact]
    public async Task ServiceHealth_WithASecretTheVaultDoesNotReturn_RefusesAndNamesTheSecretId()
    {
        _h.SetGraphSecretId("ServiceHealth", "42");
        var service = new ServiceHealthService(_h.Factory);

        var refusal = await Assert.ThrowsAsync<InvalidOperationException>(() => service.GetStatusAsync());

        Assert.Equal(
            "Cannot retrieve Service Health Graph app secret 42 from Secret Server. Verify this is the correct Secret ID and that the configured vault client can view it.",
            refusal.Message);
        Assert.Empty(_h.Network.GraphRequests);
    }

    [Fact]
    public async Task MfaReset_WithASecretTheVaultDoesNotReturn_RefusesTheRead()
    {
        _h.SetGraphSecretId("MfaReset", "42");
        var service = new MfaResetService(NullLogger<MfaResetService>.Instance, _h.Factory);

        var refusal = await Assert.ThrowsAsync<InvalidOperationException>(() => service.GetUserMethodsAsync("someone@contoso.test"));

        Assert.Equal(
            "Cannot retrieve MFA Reset Graph app secret 42 from Secret Server. Verify this is the correct Secret ID and that the configured vault client can view it.",
            refusal.Message);
        Assert.Empty(_h.Network.GraphRequests);
    }

    public static TheoryData<string, string> ModulesAndCauses()
    {
        var data = new TheoryData<string, string>();
        foreach (var module in new[] { "MfaReset", "RiskyUsers", "IntuneDevices", "ServiceHealth" })
            foreach (var cause in new[] { "no secret id", "not returned", "incomplete", "unreadable" })
                data.Add(module, cause);
        return data;
    }

    /// <summary>The factory over a module configuration whose every read fails, as a config database that cannot be read does.</summary>
    private GraphClientFactory UnreadableFactory() => new(
        new ModuleConfigService(new ExchangeAdminWeb.Modules.ModuleCatalog(), _h.Environment,
            new ExchangeAdminWeb.Services.Storage.ModuleConfigRepository(new ThrowingConfigStore()), NullLogger<ModuleConfigService>.Instance),
        _h.Delinea, _h.Http);

    private sealed class ThrowingConfigStore : ExchangeAdminWeb.Services.Storage.IConfigStore
    {
        public long GetChangeToken() => throw new InvalidOperationException("store unreadable");
        public T Read<T>(Func<Microsoft.Data.Sqlite.SqliteConnection, T> read) => throw new InvalidOperationException("store unreadable");
        public T Write<T>(Func<Microsoft.Data.Sqlite.SqliteConnection, Microsoft.Data.Sqlite.SqliteTransaction, T> write) => throw new InvalidOperationException("store unreadable");
        public void Write(Action<Microsoft.Data.Sqlite.SqliteConnection, Microsoft.Data.Sqlite.SqliteTransaction> write) => throw new InvalidOperationException("store unreadable");
    }

    private static string Unreadable(string name) =>
        $"{name} module's configuration could not be read, so nothing was sent and nothing was changed. Try again.";

    // A configuration that cannot be read is its own cause - never "not configured, set the Secret ID" - for a module of
    // the earlier set too, and nothing is asked of the vault or Graph.
    [Fact]
    public async Task NamedLocations_WhoseConfigurationCannotBeRead_SaysSo_NotThatNoSecretIdIsSet()
    {
        var service = new NamedLocationsService(NullLogger<NamedLocationsService>.Instance, UnreadableFactory());

        var refusal = await Assert.ThrowsAsync<InvalidOperationException>(() => service.GetAllAsync());

        Assert.Equal(Unreadable("Named Locations"), refusal.Message);
        Assert.Empty(_h.Network.GraphRequests);
    }

    // Each of the four says why it has no Graph client, in the words the other Graph modules use - the Secret ID that is
    // not set and where to set it, the secret the vault did not return, the secret short of a field - and nothing of the
    // secret's value. MFA Reset, whose page does not log the read's failure, logs the same sentence.
    [Theory]
    [MemberData(nameof(ModulesAndCauses))]
    public async Task EachGraphModule_WithoutAClient_NamesTheCause(string module, string cause)
    {
        if (cause != "no secret id")
            _h.SetGraphSecretId(module, "42");
        if (cause == "incomplete")
        {
            // The secret keeps its client secret and lacks its tenant: the value is in the vault's answer, and must not
            // reach the refusal or a log.
            _h.Network.Secrets[42] = GraphVaultHarness.GraphApp("tenant", "app");
            _h.Network.Secrets[42].Remove("Tenant ID");
        }
        var mfaLog = new WarningLog<MfaResetService>();
        var name = module switch
        {
            "MfaReset" => "MFA Reset",
            "RiskyUsers" => "Risky Users",
            "IntuneDevices" => "Intune Devices",
            _ => "Service Health",
        };
        var factory = cause == "unreadable" ? UnreadableFactory() : _h.Factory;
        Func<Task> read = module switch
        {
            "MfaReset" => () => new MfaResetService(mfaLog, factory).GetUserMethodsAsync("someone@contoso.test"),
            "RiskyUsers" => () => new RiskyUsersService(_h.ModuleConfig, factory).GetRiskyUsersAsync(new RiskyUserFilter(null, null, null)),
            "IntuneDevices" => () => new IntuneDeviceService(_h.ModuleConfig, factory).SearchDevicesAsync("laptop"),
            _ => () => new ServiceHealthService(factory).GetStatusAsync(),
        };

        var refusal = await Assert.ThrowsAsync<InvalidOperationException>(read);

        Assert.Equal(cause switch
        {
            "no secret id" => $"{name} module is not configured. Set Graph App Delinea Secret ID in Module Config.",
            "not returned" => $"Cannot retrieve {name} Graph app secret 42 from Secret Server. Verify this is the correct Secret ID and that the configured vault client can view it.",
            "unreadable" => Unreadable(name),
            _ => "Graph API credentials incomplete in Secret Server.",
        }, refusal.Message);
        Assert.DoesNotContain(GraphVaultHarness.ClientSecretValue, refusal.ToString(), StringComparison.Ordinal);
        Assert.All(mfaLog.Lines, line => Assert.DoesNotContain(GraphVaultHarness.ClientSecretValue, line, StringComparison.Ordinal));
        Assert.All(LogFiles(), text => Assert.DoesNotContain(GraphVaultHarness.ClientSecretValue, text, StringComparison.Ordinal));
        Assert.Empty(_h.Network.GraphRequests);
        if (module == "MfaReset")
            Assert.Equal($"MFA Reset has no Graph client: {refusal.Message}", Assert.Single(mfaLog.Warnings));
    }

    /// <summary>The text of every file the harness's logs wrote under its folder.</summary>
    private IEnumerable<string> LogFiles() =>
        Directory.EnumerateFiles(_h.Root, "*", SearchOption.AllDirectories)
            .Where(path => !path.EndsWith(".db", StringComparison.OrdinalIgnoreCase) && !path.Contains(".db-", StringComparison.OrdinalIgnoreCase))
            .Select(path =>
            {
                using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                using var reader = new StreamReader(stream);
                return reader.ReadToEnd();
            })
            .ToList();

    [Fact]
    public async Task MfaReset_TheResetWithoutAClient_SaysTheCause_AndRemovesNothing()
    {
        var result = await new MfaResetService(NullLogger<MfaResetService>.Instance, _h.Factory)
            .ResetAllMethodsAsync("someone@contoso.test", WriteAuthorityStandIn.Allowing());

        Assert.False(result.Success);
        Assert.Equal("Could not read MFA methods - nothing was reset. MFA Reset module is not configured. Set Graph App Delinea Secret ID in Module Config.",
            result.Message);
        Assert.Empty(_h.Network.GraphRequests);
    }

    // A logging provider that throws while MFA Reset reports its missing client: the lookup still refuses with the cause,
    // and the reset still says nothing was reset - never the logger's own error.
    [Fact]
    public async Task MfaReset_WhoseLoggerThrows_StillRefusesWithTheCause()
    {
        var notConfigured = "MFA Reset module is not configured. Set Graph App Delinea Secret ID in Module Config.";

        var refusal = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            new MfaResetService(new ThrowingLog<MfaResetService>(), _h.Factory).GetUserMethodsAsync("someone@contoso.test"));
        var reset = await new MfaResetService(new ThrowingLog<MfaResetService>(), _h.Factory)
            .ResetAllMethodsAsync("someone@contoso.test", WriteAuthorityStandIn.Allowing());

        Assert.Equal(notConfigured, refusal.Message);
        Assert.False(reset.Success);
        Assert.Equal($"Could not read MFA methods - nothing was reset. {notConfigured}", reset.Message);
        Assert.Empty(_h.Network.GraphRequests);
    }

    /// <summary>A logger whose every write throws, as a failing logging provider does.</summary>
    private sealed class ThrowingLog<T> : ILogger<T>
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            throw new FormatException("the stand-in logging provider failed");
    }

    /// <summary>What a service logged: the warnings, each as its rendered message, and every line of any level with its exception.</summary>
    private sealed class WarningLog<T> : ILogger<T>
    {
        public List<string> Warnings { get; } = [];

        public List<string> Lines { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            var line = formatter(state, exception);
            Lines.Add(exception is null ? line : $"{line} {exception}");
            if (logLevel == LogLevel.Warning)
                Warnings.Add(line);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task EmergencyDisable_WithoutItsGraphSecret_SendsNothingToGraph_AndGoesOnToTheDirectory(bool secretIncomplete)
    {
        // The module's AD secret is in order, so the disable reaches the Graph credential step - and, without a Graph
        // client, goes on to the directory, which this test closes off: nothing is ever sent to Graph.
        const int adSecret = 7;
        var settings = new Dictionary<string, string> { ["DelineaSecretId"] = adSecret.ToString(System.Globalization.CultureInfo.InvariantCulture) };
        if (secretIncomplete)
        {
            settings["GraphDelineaSecretId"] = "42";
            _h.Network.Secrets[42] = GraphVaultHarness.GraphApp("tenant", "app");
            _h.Network.Secrets[42].Remove("Application ID");
        }
        _h.ModuleConfig.SaveModuleConfig("EmergencyDisable", settings);
        _h.Network.Secrets[adSecret] = new Dictionary<string, string>
        {
            ["Username"] = "svc-disable",
            ["Password"] = "not-a-secret",
            ["Domain"] = "CONTOSO",
        };
        var audit = new AuditService(_h.Log, _h.Trace);
        var service = new EmergencyDisableWithNoDirectory(
            new ModuleCredentialService(_h.ModuleConfig, _h.Delinea, NullLogger<ModuleCredentialService>.Instance),
            _h.ModuleConfig,
            new NobodyProtected(_h),
            _h.Trace, audit, _h.Factory, _h.Config);
        var account = new ResolvedDirectoryPrincipal(
            "Test", "First Account", "first.account@contoso.test", "first.account", "first.account@contoso.test",
            "CN=First Account,DC=contoso,DC=test", "11111111-2222-4333-8444-555555555555", null);

        var result = await service.DisableAsync(account, "INC0001", "CONTOSO\\operator", "10.0.0.1", EmergencyDisablePermission.Granting(), confirmedCloud: CloudConfirmation.Nothing, moveToLockdownOu: false);

        // The credential step says what is missing and where it is set; the run goes on to the on-premises read, which
        // the closed-off directory refuses here.
        Assert.False(result.Success);
        Assert.Equal(
            new DisableStepResult("GetGraphCredentials", "FAILED",
                "Graph API credentials unavailable from Delinea. Configure EmergencyDisable module's GraphDelineaSecretId. "
                + "Without it the cloud account cannot be read: the on-premises steps run and nothing is written in the cloud."),
            Assert.Single(result.Steps, step => step.Step == "GetGraphCredentials"));
        Assert.Equal(
            ["TicketValidation", "ProtectedPrincipalCheck", "GetADCredentials", "GetGraphCredentials", "ReadADPreState"],
            result.Steps.Select(step => step.Step));
        Assert.Equal("Failed to read AD pre-state: The disable went on to the directory.", result.Error);
        Assert.Empty(_h.Network.GraphRequests);
    }

    /// <summary>
    /// The service with its directory session closed off: a disable that went on past the Graph credential step fails
    /// here, in the test, and never opens a session to a real directory.
    /// </summary>
    private sealed class EmergencyDisableWithNoDirectory(
        ModuleCredentialService credentials, ModuleConfigService moduleConfig, ProtectedPrincipalService protection,
        OperationTraceService trace, AuditService audit, GraphClientFactory graphClients, IConfiguration config)
        : EmergencyDisableService(credentials, moduleConfig, protection, null!, trace, audit, null!, graphClients, config,
            NullLogger<EmergencyDisableService>.Instance)
    {
        internal override System.Management.Automation.Runspaces.Runspace CreateDirectoryRunspace() =>
            throw new InvalidOperationException("The disable went on to the directory.");
    }

    /// <summary>Nobody is protected, so the disable goes on to its credential steps.</summary>
    private sealed class NobodyProtected(GraphVaultHarness h)
        : ProtectedPrincipalService(h.Environment, h.Config, h.ModuleConfig, TestConfigStore.CreateProtectedPrincipal(h.Root), h.Delinea,
            NullLogger<ProtectedPrincipalService>.Instance)
    {
        public override Task<ProtectedPrincipalResult> CheckAsync(ResolvedDirectoryPrincipal target) =>
            Task.FromResult(ProtectedPrincipalResult.NotProtected());
    }
}
