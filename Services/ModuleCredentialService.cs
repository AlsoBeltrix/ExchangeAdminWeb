using System.Management.Automation;
using System.Security;

namespace ExchangeAdminWeb.Services;

/// <summary>Why <see cref="ModuleCredentialService.LookupCredentialsAsync"/> returned no credential (aud-a2x).</summary>
public enum ModuleCredentialFailure
{
    /// <summary>A credential was returned.</summary>
    None,

    /// <summary>The module's configuration could not be read, so neither could its secret ID.</summary>
    ConfigUnreadable,

    /// <summary>No valid DelineaSecretId is configured for the module.</summary>
    SecretIdNotSet,

    /// <summary>A secret ID is configured and the PAM provider returned no credential for it.</summary>
    NotReturned,
}

/// <summary>A module credential lookup's answer: the credential, or why there is none (aud-a2x).</summary>
public readonly record struct ModuleCredentialLookup(
    (string username, string password, string domain)? Credentials,
    ModuleCredentialFailure Failure);

public class ModuleCredentialService
{
    private readonly ModuleConfigService _moduleConfig;
    private readonly DelineaService _delineaService;
    private readonly ILogger<ModuleCredentialService> _logger;

    public ModuleCredentialService(
        ModuleConfigService moduleConfig,
        DelineaService delineaService,
        ILogger<ModuleCredentialService> logger)
    {
        _moduleConfig = moduleConfig;
        _delineaService = delineaService;
        _logger = logger;
    }

    /// <summary>
    /// PlatformCutover: the key the module credential's secret ID is read from on this instance, for a message that tells
    /// an administrator which setting to fill in: DelineaSecretId, or PlatformDelineaSecretId on the Delinea Platform.
    /// </summary>
    public string SecretIdFieldName => _moduleConfig?.SecretIdFieldName("DelineaSecretId") ?? "DelineaSecretId";

    // aud-a2x. The lookup every caller has used, unchanged for them: the same credential or null, the same lines. kd-37: and the
    // caller's token, which goes on to the vault request; none, the default, is every caller's but Recipient Lookup's.
    public async Task<(string username, string password, string domain)?> GetCredentialsAsync(string moduleId, string purpose, CancellationToken cancellationToken = default) =>
        (await LookupCredentialsAsync(moduleId, purpose, cancellationToken)).Credentials;

    // aud-a2x. The same lookup, saying why it returned none. GetCredentialsAsync returned null alike for an unreadable
    // module config, for no secret ID, and for a configured ID the PAM provider answered with nothing, so a caller could
    // tell its operator only one of them - and Conference Rooms told every one to set the secret ID. The reason is the
    // lookup's own, from the reads it made, not a second read of the config that an edit in between could contradict.
    // Delinea's finer reasons - no bootstrap credential, an HTTP status, a secret missing a field, an exception - stay in
    // DelineaService's log lines, one for each null it returns: carrying them out would change a service every module uses.
    public async Task<ModuleCredentialLookup> LookupCredentialsAsync(string moduleId, string purpose, CancellationToken cancellationToken = default)
    {
        // kd-61. Before any answer of its own. The two configuration paths below return a failure the caller reports as a read
        // that could not be made, so a lookup whose operator had already cancelled finished, completed its activity as
        // succeeded and wrote a success audit row. The vault call throws on a cancelled token (kd-37); these return before it.
        cancellationToken.ThrowIfCancellationRequested();

        var (failure, configured) = ReadSecretId(moduleId);
        if (failure == ModuleCredentialFailure.ConfigUnreadable)
        {
            // kd-69. The read above is synchronous and takes as long as the store does, so a cancel that arrives while it runs
            // is first seen here: without this the failure it found was returned, the caller read it as a read it could not
            // make, and the run finished, succeeded and was audited after the cancel - kd-61's defect through a narrower
            // window. Above the log line, so the lookup either tells its caller why it refused or ends as a cancel, never both.
            cancellationToken.ThrowIfCancellationRequested();
            _logger.LogError("Cannot retrieve credentials for {Module}: module config is corrupt", moduleId);
            return new ModuleCredentialLookup(null, ModuleCredentialFailure.ConfigUnreadable);
        }

        if (configured is not { } secretId)
        {
            cancellationToken.ThrowIfCancellationRequested(); // kd-69: the same, for the read above
            _logger.LogError("Cannot retrieve credentials for {Module}: {SecretIdField} is not configured. Purpose: {Purpose}", moduleId, SecretIdFieldName, purpose);
            return new ModuleCredentialLookup(null, ModuleCredentialFailure.SecretIdNotSet);
        }

        var credentials = await _delineaService.GetCredentialsBySecretIdAsync(secretId, cancellationToken); // kd-37: a cancelled token throws there
        return new ModuleCredentialLookup(
            credentials, credentials is null ? ModuleCredentialFailure.NotReturned : ModuleCredentialFailure.None);
    }

    /// <summary>
    /// The module's credential secret ID as one read of its configuration answers it, asking the vault nothing: the ID
    /// (<see cref="ModuleCredentialFailure.None"/>), <see cref="ModuleCredentialFailure.SecretIdNotSet"/>, or
    /// <see cref="ModuleCredentialFailure.ConfigUnreadable"/> - from the same read, so a store that fails between two reads
    /// cannot make an unreadable configuration look like an unset one.
    /// </summary>
    public (ModuleCredentialFailure Failure, int? SecretId) ReadSecretId(string moduleId)
    {
        if (!_moduleConfig.TryGetModuleConfig(moduleId, out var values))
            return (ModuleCredentialFailure.ConfigUnreadable, null);

        return _moduleConfig.GetSecretId(values, "DelineaSecretId") is { } secretId
            ? (ModuleCredentialFailure.None, secretId)
            : (ModuleCredentialFailure.SecretIdNotSet, null);
    }
}

/// <summary>The PowerShell credential for the account a vault secret names.</summary>
public static class VaultCredential
{
    /// <summary>
    /// The account in the form PowerShell takes: the name as given when it is already qualified (it holds a backslash
    /// or an at sign) or when the secret carries no domain, otherwise domain\name. The password is read-only.
    /// </summary>
    public static PSCredential ToPSCredential(string username, string password, string domain)
    {
        var qualifiedName = string.IsNullOrWhiteSpace(domain) || username.Contains('\\') || username.Contains('@')
            ? username
            : $"{domain}\\{username}";

        var securePassword = new SecureString();
        foreach (var c in password)
            securePassword.AppendChar(c);
        securePassword.MakeReadOnly();

        return new PSCredential(qualifiedName, securePassword);
    }
}
