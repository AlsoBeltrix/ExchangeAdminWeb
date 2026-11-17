using ExchangeAdminWeb.Services;
using Microsoft.Extensions.Configuration;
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
            "Cannot retrieve Service Health Graph app secret 42 from Secret Server. Verify this is the correct Secret ID and that the Delinea SDK client can view it.",
            refusal.Message);
        Assert.Empty(_h.Network.GraphRequests);
    }

    [Fact]
    public async Task MfaReset_WithASecretTheVaultDoesNotReturn_RefusesTheRead()
    {
        _h.SetGraphSecretId("MfaReset", "42");
        var service = new MfaResetService(NullLogger<MfaResetService>.Instance, _h.Factory);

        var refusal = await Assert.ThrowsAsync<InvalidOperationException>(() => service.GetUserMethodsAsync("someone@contoso.test"));

        Assert.Equal("MFA Reset Graph credentials not available.", refusal.Message);
        Assert.Empty(_h.Network.GraphRequests);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task EmergencyDisable_WithoutItsGraphSecret_RefusesBeforeAnyWrite(bool secretIncomplete)
    {
        // The module's AD secret is in order, so the disable reaches the Graph credential step and stops there.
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

        var result = await service.DisableAsync(account, "INC0001", "CONTOSO\\operator", "10.0.0.1", actingUser: null, confirmedCloud: CloudConfirmation.Nothing, moveToLockdownOu: false);

        // The refusal says how it leaves the on-premises account, which this run stopped before reading.
        const string refusal = "Graph API credentials unavailable from Delinea. Configure EmergencyDisable module's GraphDelineaSecretId. "
            + "Nothing was written: the on-premises account was NOT disabled by this run, and if it was enabled it still is.";
        Assert.False(result.Success);
        Assert.Equal(refusal, result.Error);
        Assert.Equal(new DisableStepResult("GetGraphCredentials", "FAILED", refusal), result.Steps[^1]);
        Assert.Equal(["TicketValidation", "ProtectedPrincipalCheck", "GetADCredentials", "GetGraphCredentials"], result.Steps.Select(step => step.Step));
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
