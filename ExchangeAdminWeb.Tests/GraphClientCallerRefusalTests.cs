using ExchangeAdminWeb.Services;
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
    public async Task MfaReset_WithASecretTheVaultDoesNotReturn_RefusesTheRead()
    {
        _h.SetGraphSecretId("MfaReset", "42");
        var service = new MfaResetService(NullLogger<MfaResetService>.Instance, _h.Factory);

        var refusal = await Assert.ThrowsAsync<InvalidOperationException>(() => service.GetUserMethodsAsync("someone@contoso.test"));

        Assert.Equal("MFA Reset Graph credentials not available.", refusal.Message);
        Assert.Empty(_h.Network.GraphRequests);
    }

}
