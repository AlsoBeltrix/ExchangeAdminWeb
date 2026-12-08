using ExchangeAdminWeb.Services;
using Microsoft.Extensions.Logging.Abstractions;

namespace ExchangeAdminWeb.Tests;

/// <summary>
/// The one place a module secret ID is read (<see cref="ModuleConfigService.GetSecretId"/>), and each reader that was
/// moved onto it: what counts as an ID is the same everywhere, and each reader does with "no ID" what it did before.
/// The real services run over a stand-in network; no vault is reached.
/// </summary>
public sealed class ModuleSecretIdResolverTests : IDisposable
{
    private readonly GraphVaultHarness _h = new();

    public void Dispose() => _h.Dispose();

    // Stores the ID for the setting named <paramref name="key"/> where the resolver reads it: under its Platform key.
    private void Store(string moduleId, string key, string? stored)
    {
        var values = new Dictionary<string, string>();
        if (stored != null)
            values[ExchangeAdminWeb.Modules.ModuleCatalog.PlatformSecretIdKey(key)] = stored;
        _h.ModuleConfig.SaveModuleConfig(moduleId, values);
    }

    private static Dictionary<string, string> Account() => new()
    {
        ["Username"] = "svc-fixture",
        ["Password"] = "fixture-password",
        ["Domain"] = "CONTOSO",
    };

    [Theory]
    [InlineData(null, null)]
    [InlineData("", null)]
    [InlineData("   ", null)]
    [InlineData("not-a-number", null)]
    [InlineData("4.5", null)]
    [InlineData("0", null)]
    [InlineData("-3", null)]
    [InlineData("99999999999", null)]
    [InlineData("42", 42)]
    [InlineData(" 42 ", 42)]
    [InlineData("+42", 42)]
    [InlineData("0042", 42)]
    public void TheResolver_ReadsAWholeNumberAboveZero_AndNothingElse(string? stored, int? expected)
    {
        Store("GroupManagement", "DelineaSecretId", stored);

        Assert.Equal(expected, _h.ModuleConfig.GetSecretId("GroupManagement", "DelineaSecretId"));
    }

    [Fact]
    public void TheResolver_ReadsTheKeyItIsAsked_OfTheModuleItIsAsked()
    {
        _h.ModuleConfig.SaveModuleConfig("EmergencyDisable",
            new Dictionary<string, string> { [StoredKey.Secret] = "7", [StoredKey.GraphSecret] = "9" });

        Assert.Equal(7, _h.ModuleConfig.GetSecretId("EmergencyDisable", "DelineaSecretId"));
        Assert.Equal(9, _h.ModuleConfig.GetSecretId("EmergencyDisable", "GraphDelineaSecretId"));
        Assert.Null(_h.ModuleConfig.GetSecretId("MfaReset", "GraphDelineaSecretId"));
    }

    // ModuleCredentialService: the credential of the secret the module's setting names, and no other.
    [Fact]
    public async Task ModuleCredentials_AreReadFromTheSecretTheSettingNames()
    {
        Store("GroupManagement", "DelineaSecretId", "77");
        _h.Network.Secrets[77] = Account();
        var credentials = new ModuleCredentialService(_h.ModuleConfig, _h.Delinea, NullLogger<ModuleCredentialService>.Instance);

        var lookup = await credentials.LookupCredentialsAsync("GroupManagement", "a test", TestContext.Current.CancellationToken);

        Assert.Equal(ModuleCredentialFailure.None, lookup.Failure);
        Assert.Equal(("svc-fixture", "fixture-password", "CONTOSO"), lookup.Credentials);
        Assert.Equal([77], _h.Network.SecretsRead);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("abc")]
    [InlineData("0")]
    [InlineData("-1")]
    public async Task ModuleCredentials_WithNoUsableId_AnswerSecretIdNotSet_AndTheVaultIsNotAsked(string? stored)
    {
        Store("GroupManagement", "DelineaSecretId", stored);
        var credentials = new ModuleCredentialService(_h.ModuleConfig, _h.Delinea, NullLogger<ModuleCredentialService>.Instance);

        var lookup = await credentials.LookupCredentialsAsync("GroupManagement", "a test", TestContext.Current.CancellationToken);

        Assert.Equal(ModuleCredentialFailure.SecretIdNotSet, lookup.Failure);
        Assert.Empty(_h.Network.SecretsRead);
    }

    // True Last Logon's cloud sign-in: available only with a usable ID, and its two clients read that secret.
    [Theory]
    [InlineData(null, false)]
    [InlineData("", false)]
    [InlineData("abc", false)]
    [InlineData("0", false)]
    [InlineData("-1", false)]
    [InlineData("42", true)]
    public async Task CloudSignIn_IsAvailableOnlyWithAUsableId_AndReadsThatSecret(string? stored, bool usable)
    {
        Store(CloudSignInService.ModuleId, CloudSignInService.SecretIdConfigKey, stored);
        var service = new CloudSignInService(NullLogger<CloudSignInService>.Instance, _h.ModuleConfig, _h.Delinea, _h.Http);

        Assert.Equal(usable, service.IsAvailable);

        // The vault holds no secret 42, so no client is built either way; what differs is whether it was asked.
        var refusal = await Assert.ThrowsAsync<InvalidOperationException>(() => service.GetCloudSignInAsync("someone@contoso.test"));
        Assert.Equal("True Last Logon has no Graph credentials. Set Graph App Delinea Secret ID in Module Config.", refusal.Message);
        Assert.Equal(usable ? [42, 42] : [], _h.Network.SecretsRead);
    }

    // Defender for Endpoint Devices: no usable ID is "not configured"; a usable one is the secret that is read.
    [Theory]
    [InlineData(null, false)]
    [InlineData("", false)]
    [InlineData("abc", false)]
    [InlineData("0", false)]
    [InlineData("-1", false)]
    [InlineData("42", true)]
    public async Task Defender_IsAvailableOnlyWithAUsableId_AndReadsThatSecret(string? stored, bool usable)
    {
        Store(DefenderEndpointDeviceService.ModuleId, DefenderEndpointDeviceService.SecretIdConfigKey, stored);
        var service = new DefenderEndpointDeviceService(_h.ModuleConfig, _h.Delinea, _h.Http, null!);

        Assert.Equal(usable, service.IsAvailable);

        var refusal = await Assert.ThrowsAsync<InvalidOperationException>(() => service.ListDevicesAsync());
        Assert.Equal(
            usable
                ? "Cannot retrieve the Defender for Endpoint Devices app secret 42 from Secret Server. Verify this is the correct Secret ID and that the configured vault client can view it."
                : "Defender for Endpoint Devices is not configured. Set Graph App Delinea Secret ID in Module Config.",
            refusal.Message);
        Assert.Equal(usable ? [42] : [], _h.Network.SecretsRead);
    }

    // Cloud Password Reset: available only with a usable ID.
    [Theory]
    [InlineData(null, false)]
    [InlineData("", false)]
    [InlineData("abc", false)]
    [InlineData("0", false)]
    [InlineData("-1", false)]
    [InlineData("42", true)]
    public void CloudPasswordReset_IsAvailableOnlyWithAUsableId(string? stored, bool usable)
    {
        using var harness = new CloudPasswordResetHarness(new StandInForest(),
            stored is null ? null : new Dictionary<string, string> { [StoredKey.GraphSecret] = stored });

        Assert.Equal(usable, harness.Service.IsAvailable);
    }

    // Comms-10k: configured only with a usable ID.
    [Theory]
    [InlineData(null, false)]
    [InlineData("", false)]
    [InlineData("abc", false)]
    [InlineData("0", false)]
    [InlineData("-1", false)]
    [InlineData("42", true)]
    public void Comms10k_IsConfiguredOnlyWithAUsableId(string? stored, bool usable)
    {
        Store("Comms10k", "DelineaSecretId", stored);
        var service = new Comms10kService(NullLogger<Comms10kService>.Instance, _h.ModuleConfig, null!);

        Assert.Equal(usable, service.IsConfigured);
    }

    // DHCP Authorization: no usable ID is its own refusal before anything is fetched; a usable one goes on to the vault.
    [Theory]
    [InlineData(null, false)]
    [InlineData("", false)]
    [InlineData("abc", false)]
    [InlineData("0", false)]
    [InlineData("-1", false)]
    [InlineData("42", true)]
    public async Task Dhcp_RefusesWithNoUsableId_AndOtherwiseAsksTheVaultForThatSecret(string? stored, bool usable)
    {
        Store("DhcpAuthorization", "DelineaSecretId", stored);
        var credentials = new ModuleCredentialService(_h.ModuleConfig, _h.Delinea, NullLogger<ModuleCredentialService>.Instance);
        var service = new DhcpAuthorizationService(NullLogger<DhcpAuthorizationService>.Instance, credentials, _h.ModuleConfig);

        var authorize = await service.AuthorizeServerAsync("dhcp1.contoso.test", "192.0.2.10", authority: null);
        var deauthorize = await service.DeauthorizeServerAsync("dhcp1.contoso.test", "192.0.2.10", authority: null);

        // The vault holds no secret 42, so nothing is written either way.
        var expected = usable
            ? "Enterprise Admin credentials unavailable from Delinea."
            : "DHCP module not configured. Set DelineaSecretId in Module Config.";
        Assert.False(authorize.Success);
        Assert.Equal(expected, authorize.Message);
        Assert.False(deauthorize.Success);
        Assert.Equal(expected, deauthorize.Message);
        Assert.Equal(usable ? [42, 42] : [], _h.Network.SecretsRead);
    }
}
