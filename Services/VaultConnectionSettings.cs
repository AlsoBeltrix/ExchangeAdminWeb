using System.Text.Json;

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
/// The vault connection this build ships with: three values in <see cref="FileName"/> in the application's folder,
/// read once, at the first secret read - never when the object is built. There is no default for any of them and no
/// other place they are read from: a file that is missing, unreadable or invalid is a refusal, and no secret is read.
/// </summary>
public sealed class VaultConnectionSettings
{
    /// <summary>The file the connection is read from, in the application's content root.</summary>
    public const string FileName = "vault-connection.json";

    public const string TokenUrlKey = "TokenUrl";
    public const string VaultUrlKey = "VaultUrl";
    public const string CredentialTargetKey = "CredentialTarget";

    public const string FileMissing =
        "The vault connection file vault-connection.json is not in the application's folder, so no secret is read.";

    public const string FileUnreadable =
        "The vault connection file vault-connection.json could not be read, so no secret is read.";

    public const string FileNotJson =
        "The vault connection file vault-connection.json is not a JSON object, so no secret is read.";

    public const string TokenUrlNotSet =
        "vault-connection.json: TokenUrl is not set, so no secret is read.";

    public const string TokenUrlInvalid =
        "vault-connection.json: TokenUrl must be an absolute https address with no user name, password, query or fragment in it, so no secret is read.";

    public const string VaultUrlNotSet =
        "vault-connection.json: VaultUrl is not set, so no secret is read.";

    public const string VaultUrlInvalid =
        "vault-connection.json: VaultUrl must be an absolute https address with no user name, password, query or fragment in it, so no secret is read.";

    public const string CredentialTargetNotSet =
        "vault-connection.json: CredentialTarget is not set, so no secret is read.";

    private readonly Lazy<VaultConnectionRead> _read;

    public VaultConnectionSettings(IWebHostEnvironment environment)
        : this(() => Path.Combine(environment.ContentRootPath, FileName))
    {
    }

    /// <summary>For tests: the file is the one <paramref name="filePath"/> names when the first read asks for it.</summary>
    internal VaultConnectionSettings(Func<string> filePath)
    {
        _read = new Lazy<VaultConnectionRead>(() => ReadFile(filePath), LazyThreadSafetyMode.ExecutionAndPublication);
    }

    /// <summary>
    /// The connection, or the refusal that names what is wrong with the file. The file is read at the first call and its
    /// answer kept for the life of the process; this never throws.
    /// </summary>
    public VaultConnectionRead Read() => _read.Value;

    /// <summary>
    /// What <see cref="Read"/> answered, when a secret read has already made it; null when the file has not been read yet
    /// in this process. This never reads the file.
    /// </summary>
    public VaultConnectionRead? Peek() => _read.IsValueCreated ? _read.Value : null;

    private static VaultConnectionRead ReadFile(Func<string> filePath)
    {
        string text;
        try
        {
            var path = filePath();
            if (!File.Exists(path))
                return VaultConnectionRead.Refused(FileMissing);

            text = File.ReadAllText(path);
        }
        catch (Exception)
        {
            return VaultConnectionRead.Refused(FileUnreadable);
        }

        return Parse(text);
    }

    /// <summary>The file's text as a connection, or the refusal of the first thing wrong with it.</summary>
    internal static VaultConnectionRead Parse(string text)
    {
        try
        {
            using var document = JsonDocument.Parse(text);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                return VaultConnectionRead.Refused(FileNotJson);

            var tokenUrl = Value(root, TokenUrlKey);
            var vaultUrl = Value(root, VaultUrlKey);
            var credentialTarget = Value(root, CredentialTargetKey);

            var refusal = AddressRefusal(tokenUrl, TokenUrlNotSet, TokenUrlInvalid)
                ?? AddressRefusal(vaultUrl, VaultUrlNotSet, VaultUrlInvalid)
                ?? (credentialTarget is { IsText: true, Text: { } name } && !string.IsNullOrWhiteSpace(name) ? null : CredentialTargetNotSet);

            return refusal is null
                ? VaultConnectionRead.Of(new VaultConnection(tokenUrl.Text!.Trim(), vaultUrl.Text!.Trim(), credentialTarget.Text!.Trim()))
                : VaultConnectionRead.Refused(refusal);
        }
        catch (JsonException)
        {
            return VaultConnectionRead.Refused(FileNotJson);
        }
    }

    // A value as the file holds it: absent or null is not set; anything but text is present and not text.
    private readonly record struct FileValue(bool Present, bool IsText, string? Text);

    private static FileValue Value(JsonElement root, string name)
    {
        if (!root.TryGetProperty(name, out var value) || value.ValueKind == JsonValueKind.Null)
            return new FileValue(false, false, null);

        return value.ValueKind == JsonValueKind.String
            ? new FileValue(true, true, value.GetString())
            : new FileValue(true, false, null);
    }

    // An address is taken only whole: absolute https with a host, and no user name, password, query or fragment, because
    // the token address is sent the stored login and the vault address the token.
    private static string? AddressRefusal(FileValue value, string notSet, string invalid)
    {
        if (!value.Present || (value.IsText && string.IsNullOrWhiteSpace(value.Text)))
            return notSet;

        if (!value.IsText)
            return invalid;

        var address = value.Text!.Trim();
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
