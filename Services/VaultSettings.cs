namespace ExchangeAdminWeb.Services;

/// <summary>
/// The vault settings this instance started with, read from configuration once at start-up and never again: which
/// login it uses, where the token is asked for, where secrets are read from, and the name of its stored credential.
/// Everything that needs to know - the vault client, the secret-ID resolver, the pages - is handed this one object, so
/// they cannot disagree and a settings file edited while the app runs changes nothing until the app is restarted.
/// </summary>
public sealed class VaultSettings
{
    /// <summary>The setting that puts an instance on the Delinea Platform: the full address its token is asked for at.</summary>
    internal const string PlatformTokenUrlSetting = "Delinea:PlatformTokenUrl"; // PlatformCutover

    private VaultSettings(string? secretServerUrl, string? platformTokenUrl, string credentialTarget)
    {
        SecretServerUrl = secretServerUrl;
        PlatformTokenUrl = platformTokenUrl;
        CredentialTarget = credentialTarget;
    }

    /// <summary>The vault's address as configured; null when the instance has none yet.</summary>
    public string? SecretServerUrl { get; }

    /// <summary>PlatformCutover: the Delinea Platform token address, trimmed; null on an instance that is not on the Platform.</summary>
    public string? PlatformTokenUrl { get; }

    /// <summary>The Windows Credential Manager entry the vault login is read from.</summary>
    public string CredentialTarget { get; }

    /// <summary>PlatformCutover: whether this instance logs in through the Delinea Platform.</summary>
    public bool UsesPlatform => PlatformTokenUrl is not null;

    /// <summary>
    /// Reads the settings, refusing ones that name the Delinea Platform but cannot work, with a message naming the
    /// setting. Settings that do not name the Platform are taken as they are: an instance with no vault address yet
    /// still starts, and the vault client refuses when it is first asked, as before.
    /// </summary>
    public static VaultSettings FromConfiguration(IConfiguration config)
    {
        var secretServerUrl = config["Delinea:SecretServerUrl"];
        var credentialTarget = config["Delinea:CredentialTarget"] ?? "Delinea_Client";
        var platformTokenUrl = config[PlatformTokenUrlSetting];
        if (string.IsNullOrWhiteSpace(platformTokenUrl))
            return new VaultSettings(secretServerUrl, null, credentialTarget);

        platformTokenUrl = platformTokenUrl.Trim();
        if (!Uri.TryCreate(platformTokenUrl, UriKind.Absolute, out var tokenUrl) || tokenUrl.Scheme != Uri.UriSchemeHttps)
            throw new InvalidOperationException($"{PlatformTokenUrlSetting} must be an absolute https address. Correct it in appsettings.json, or remove it to use the Secret Server login.");

        if (string.IsNullOrWhiteSpace(secretServerUrl))
            throw new InvalidOperationException($"Delinea:SecretServerUrl is not set, and {PlatformTokenUrlSetting} is: the Delinea Platform login needs both. Set Delinea:SecretServerUrl in appsettings.json to the address secrets are read from.");

        return new VaultSettings(secretServerUrl, platformTokenUrl, credentialTarget);
    }
}
