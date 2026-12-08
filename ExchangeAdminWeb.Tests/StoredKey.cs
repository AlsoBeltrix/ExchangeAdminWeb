namespace ExchangeAdminWeb.Tests;

/// <summary>
/// The keys a secret ID is stored under, for a test that seeds or reads one in the configuration database: each is the
/// declared setting's Platform key (ModuleCatalog.PlatformSecretIdKey). A test that passes a setting's name to the
/// resolver, or expects it in a message, uses the declared name instead.
/// </summary>
internal static class StoredKey
{
    public const string Secret = "PlatformDelineaSecretId";
    public const string GraphSecret = "PlatformGraphDelineaSecretId";
    public const string DirectoryRead = "PlatformDirectoryReadSecretId";
    public const string GraphDirectoryRead = "PlatformGraphDirectoryReadSecretId";
}
