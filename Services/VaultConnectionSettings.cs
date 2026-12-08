namespace ExchangeAdminWeb.Services;

/// <summary>Where this instance asks for its vault token, where it reads secrets, and which stored login it sends.</summary>
public sealed record VaultConnection(string TokenUrl, string VaultUrl, string CredentialTarget);

/// <summary>
/// One read of the vault connection: either the connection, or the one sentence that says why no secret is read.
/// Exactly one of the two is set.
/// </summary>
public sealed record VaultConnectionRead
{
    private VaultConnectionRead(VaultConnection? connection, string? refusal)
    {
        Connection = connection;
        Refusal = refusal;
    }

    public VaultConnection? Connection { get; }

    public string? Refusal { get; }

    public static VaultConnectionRead Of(VaultConnection connection) =>
        new(connection ?? throw new ArgumentNullException(nameof(connection)), null);

    public static VaultConnectionRead Refused(string refusal) =>
        new(null, string.IsNullOrWhiteSpace(refusal) ? throw new ArgumentException("A refusal needs its sentence.", nameof(refusal)) : refusal);
}

/// <summary>
/// The vault connection as entered on Admin Settings, Vault: three values in the configuration database, read afresh at
/// each secret read. There is no default for any of them and no other place they are read from: a value that is
/// missing, invalid or unreadable is a refusal, and no secret is read until it is put right.
/// </summary>
public sealed class VaultConnectionSettings
{
    /// <summary>The module key the three values are stored under.</summary>
    public const string ModuleKey = "VaultConnection";

    public const string TokenUrlKey = "TokenUrl";
    public const string VaultUrlKey = "VaultUrl";
    public const string CredentialTargetKey = "CredentialTarget";

    public const string Unreadable =
        "The vault connection could not be read from the configuration database, so no secret is read. Check the database, then Admin Settings, Vault.";

    public const string TokenUrlNotSet =
        "Admin Settings, Vault: Token address is not set. No secret is read until it is.";

    public const string TokenUrlInvalid =
        "Admin Settings, Vault: Token address must be an absolute https address with no user name, password, query or fragment in it. No secret is read until it is corrected.";

    public const string VaultUrlNotSet =
        "Admin Settings, Vault: Vault address is not set. No secret is read until it is.";

    public const string VaultUrlInvalid =
        "Admin Settings, Vault: Vault address must be an absolute https address with no user name, password, query or fragment in it. No secret is read until it is corrected.";

    public const string CredentialTargetNotSet =
        "Admin Settings, Vault: Stored credential name is not set. No secret is read until it is.";

    private readonly ModuleConfigService _moduleConfig;

    public VaultConnectionSettings(ModuleConfigService moduleConfig)
    {
        _moduleConfig = moduleConfig;
    }

    /// <summary>
    /// The connection as stored now, or the refusal that names the first value missing or invalid. A store that cannot be
    /// read is a refusal, never an empty connection.
    /// </summary>
    public VaultConnectionRead Read()
    {
        if (!_moduleConfig.TryGetModuleConfig(ModuleKey, out var values))
            return VaultConnectionRead.Refused(Unreadable);

        return Check(
            values.GetValueOrDefault(TokenUrlKey),
            values.GetValueOrDefault(VaultUrlKey),
            values.GetValueOrDefault(CredentialTargetKey));
    }

    /// <summary>The three values, trimmed, as a connection, or the refusal of the first that is missing or invalid.</summary>
    public static VaultConnectionRead Check(string? tokenUrl, string? vaultUrl, string? credentialTarget)
    {
        var refusal = TokenUrlRefusal(tokenUrl) ?? VaultUrlRefusal(vaultUrl) ?? CredentialTargetRefusal(credentialTarget);
        return refusal is null
            ? VaultConnectionRead.Of(new VaultConnection(tokenUrl!.Trim(), vaultUrl!.Trim(), credentialTarget!.Trim()))
            : VaultConnectionRead.Refused(refusal);
    }

    /// <summary>Why <paramref name="value"/> cannot be the token address, or null when it can.</summary>
    public static string? TokenUrlRefusal(string? value) => AddressRefusal(value, TokenUrlNotSet, TokenUrlInvalid);

    /// <summary>Why <paramref name="value"/> cannot be the vault address, or null when it can.</summary>
    public static string? VaultUrlRefusal(string? value) => AddressRefusal(value, VaultUrlNotSet, VaultUrlInvalid);

    /// <summary>Why <paramref name="value"/> cannot be the stored credential name, or null when it can.</summary>
    public static string? CredentialTargetRefusal(string? value) =>
        string.IsNullOrWhiteSpace(value) ? CredentialTargetNotSet : null;

    /// <summary>
    /// Writes the values in <paramref name="wanted"/> that changed, each only while its row still holds what the page
    /// loaded (<paramref name="loaded"/>); a key changed since then refuses the whole save and nothing is written.
    /// </summary>
    public ModuleConfigSaveOutcome Save(IReadOnlyDictionary<string, string> loaded, IReadOnlyDictionary<string, string> wanted) =>
        _moduleConfig.SaveChangedValues(ModuleKey, loaded, wanted);

    // An address is taken only whole: absolute https with a host, and no user name, password, query or fragment, because
    // the token address is sent the stored login and the vault address the token.
    private static string? AddressRefusal(string? value, string notSet, string invalid)
    {
        if (string.IsNullOrWhiteSpace(value))
            return notSet;

        var address = value.Trim();
        if (!address.StartsWith("https://", StringComparison.OrdinalIgnoreCase)
            || address.Contains('?') || address.Contains('#') || address.Contains('@'))
            return invalid;

        if (!Uri.TryCreate(address, UriKind.Absolute, out var uri)
            || uri.Scheme != Uri.UriSchemeHttps
            || string.IsNullOrEmpty(uri.Host)
            || !string.IsNullOrEmpty(uri.UserInfo)
            || !string.IsNullOrEmpty(uri.Query)
            || !string.IsNullOrEmpty(uri.Fragment))
        {
            return invalid;
        }

        return null;
    }
}
