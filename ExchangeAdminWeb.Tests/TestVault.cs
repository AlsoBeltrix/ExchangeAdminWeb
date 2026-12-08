using ExchangeAdminWeb.Services;
using Microsoft.Extensions.Configuration;

namespace ExchangeAdminWeb.Tests;

/// <summary>
/// A fixed vault connection for building the vault client in a test, from the made-up values a test's own settings
/// already hold. The application reads no such setting; these keys are test data only.
/// </summary>
internal static class TestVault
{
    public const string DefaultTokenUrl = "https://platform.example.test/identity/api/oauth2/token";
    public const string DefaultVaultUrl = "https://vault.example.test";
    public const string DefaultCredentialTarget = "Example_Test_Client";
    /// <summary>
    /// The connection the test's settings describe: <c>Delinea:SecretServerUrl</c> as the vault address,
    /// <c>Delinea:PlatformTokenUrl</c> as the token address and <c>Delinea:CredentialTarget</c> as the stored name, each
    /// made up when the test gives none.
    /// </summary>
    public static Func<VaultConnectionRead> From(IConfiguration config)
    {
        var connection = new VaultConnection(
            NonBlank(config["Delinea:PlatformTokenUrl"]) ?? DefaultTokenUrl,
            NonBlank(config["Delinea:SecretServerUrl"]) ?? DefaultVaultUrl,
            NonBlank(config["Delinea:CredentialTarget"]) ?? DefaultCredentialTarget);
        return () => VaultConnectionRead.Of(connection);
    }

    /// <summary>A connection given whole.</summary>
    public static Func<VaultConnectionRead> Of(string tokenUrl, string vaultUrl, string credentialTarget)
    {
        var connection = new VaultConnection(tokenUrl, vaultUrl, credentialTarget);
        return () => VaultConnectionRead.Of(connection);
    }

    /// <summary>No connection: every secret read refuses with the missing file's sentence.</summary>
    public static Func<VaultConnectionRead> NotConfigured { get; } =
        () => VaultConnectionRead.Refused(VaultConnectionSettings.FileMissing);

    private static string? NonBlank(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();
}
