using ExchangeAdminWeb.Modules;
using System.Collections.Concurrent;
using System.Collections.Immutable;
using System.Collections.ObjectModel;
using System.Management.Automation;
using System.Management.Automation.Runspaces;
using System.Security.Claims;
using ExchangeAdminWeb.Services.SelfServiceGroups;
using ExchangeAdminWeb.Services.Storage;

namespace ExchangeAdminWeb.Services;

public class PermissionValidator
{
    private ImmutableHashSet<string> _excludedUsers = ImmutableHashSet<string>.Empty.WithComparer(StringComparer.OrdinalIgnoreCase);
    private ImmutableHashSet<string> _excludedObjectIds = ImmutableHashSet<string>.Empty.WithComparer(StringComparer.OrdinalIgnoreCase);
    private readonly ILogger<PermissionValidator> _logger;
    private readonly IConfiguration _config;
    private readonly ModuleConfigService _moduleConfig;
    private readonly ExoConnectionPool _exoPool;
    private readonly ProtectedPrincipalService _protectedPrincipalService;
    private readonly ProtectedPrincipalServicerService _servicers;
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly SemaphoreSlim _initLock = new(1, 1);
    private static readonly TimeSpan CacheLifetime = TimeSpan.FromMinutes(30);

    // A load that failed is retried this soon rather than served for CacheLifetime. Failing closed
    // is the rule; failing closed for half an hour after Exchange has recovered is not (aud-a2b).
    internal static readonly TimeSpan FailedLoadRetry = TimeSpan.FromMinutes(1);

    /// <summary>Test seam: the clock the cache lifetime is measured against.</summary>
    internal Func<DateTime> UtcNow { get; set; } = () => DateTime.UtcNow;

    /// <summary>Test seam (aud-a43): the session the self-grant check's directory reads run in.</summary>
    /// <remarks>
    /// The ADOrganizationalUnitService shape: a test hands back a runspace of stand-in cmdlets, so the reads run for real with
    /// no directory. kd-88: null in production, where the check borrows a warm session from the directory sessions the
    /// protected-principal check uses (<see cref="ProtectedPrincipalService.DirectorySessions"/>); a test's seam gets warm
    /// sessions of its own over it.
    /// </remarks>
    internal Func<Runspace>? SelfGrantDirectoryRunspace { get; set; }

    private DirectorySessionPool? _selfGrantSessions;
    private Func<Runspace>? _selfGrantSessionsFactory;
    private readonly object _selfGrantSessionsLock = new();

    /// <summary>kd-88. The warm sessions the self-grant check borrows: the shared ones, or a test's own over its seam.</summary>
    private DirectorySessionPool SelfGrantSessions()
    {
        if (SelfGrantDirectoryRunspace is not { } seam)
            return _protectedPrincipalService.DirectorySessions;

        lock (_selfGrantSessionsLock)
        {
            if (_selfGrantSessions is null || _selfGrantSessionsFactory != seam)
            {
                _selfGrantSessions?.Dispose();
                _selfGrantSessions = new DirectorySessionPool(seam);
                _selfGrantSessionsFactory = seam;
            }
            return _selfGrantSessions;
        }
    }

    /// <summary>
    /// Test seam (aud-a60): fetches the protected-principal directory-read secret for its Secret ID. Null in production, which
    /// asks the secret store as the protected-principal check does (<see cref="FetchDirectoryReadSecretAsync"/>).
    /// </summary>
    internal Func<int, Task<(string username, string password, string domain)?>>? DirectoryReadSecretFetch { get; set; }

    // aud-a43, folded in (codex perm-batch-4). The appsettings values of Security:PreventSelfGrant already named in the log.
    // A typo there is static and was named on every self-grant check - one warning per row of a bulk upload. Named once per
    // process for each value; every check still refuses on it.
    private static readonly ConcurrentDictionary<string, byte> AppsettingsValuesNamed = new(StringComparer.Ordinal);

    // aud-a50. The stored values of PreventSelfGrant already named in the log, on the same footing: a stored value that is
    // neither true nor false was named on every check while the appsettings one was named once. Once per process for each
    // value; every check still refuses on it.
    private static readonly ConcurrentDictionary<string, byte> StoredValuesNamed = new(StringComparer.Ordinal);
    private bool _initialized = false;
    private bool _initFailed = false;

    // Why the list failed to load, when the failure names something an administrator can correct; null otherwise.
    private string? _initFailure;
    private DateTime _lastRefresh = DateTime.MinValue;

    // Cross-process freshness on the shared config database (docs/SharedConfigDb-Plan.md AC4):
    // the exclusions derive from MailboxPermissions module config, which the other instance can
    // save. The token recorded as of the load is checked before the 30-minute lifetime.
    private readonly ConfigChangeWatcher _changeWatcher;
    private long _loadedToken = ConfigChangeWatcher.Unknown;

    public PermissionValidator(IConfiguration config, ModuleConfigService moduleConfig, ExoConnectionPool exoPool, ProtectedPrincipalService protectedPrincipalService, ProtectedPrincipalServicerService servicers, ILogger<PermissionValidator> logger, IServiceScopeFactory scopeFactory)
    {
        _logger = logger;
        _config = config;
        _moduleConfig = moduleConfig;
        _exoPool = exoPool;
        _protectedPrincipalService = protectedPrincipalService;
        _servicers = servicers;
        _scopeFactory = scopeFactory;
        _changeWatcher = moduleConfig.CreateChangeWatcher(logger);

        moduleConfig.ConfigSaved += moduleId =>
        {
            if (moduleId == "MailboxPermissions")
            {
                InvalidateCache();
                _protectedPrincipalService.InvalidateCache();
            }
        };
    }

    // Exclusions come only from the MailboxPermissions/ExcludedUsers module config.
    // The appsettings Security:ExcludedUsers fallback was retired 2026-07-28: it was
    // invisible to the Protected Principals admin UI, so principals could be blocked
    // with no visible cause. False when the rows cannot be read: never an empty list
    // standing in for one that was not read (aud-a28s; the central check's read of the
    // same list is ProtectedPrincipalService.TryGetLegacyExclusions, aud-a28p).
    private bool TryGetConfiguredExclusions(out string[] exclusions)
    {
        if (!_moduleConfig.TryGetModuleConfig("MailboxPermissions", out var values))
        {
            exclusions = [];
            return false;
        }

        var excluded = values.GetValueOrDefault("ExcludedUsers");
        exclusions = string.IsNullOrEmpty(excluded)
            ? []
            : excluded.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        return true;
    }

    // aud-a28t. One read of the Mailbox Permissions rows, fail-closed. Appsettings Security:PreventSelfGrant is the
    // upgrade fallback for a setting the module config does not hold (absent or blank) - the Constitution allows it only
    // then - so rows that cannot be read, and a value that is neither true nor false, refuse self-grants rather than ask
    // appsettings, whose answer may be false.
    private bool GetPreventSelfGrant()
    {
        if (!_moduleConfig.TryGetModuleConfig("MailboxPermissions", out var values))
        {
            _logger.LogError("The self-grant setting cannot be read - self-grants are refused until it can be. {Store}",
                SettingsStoreText.ServiceModuleConfig("MailboxPermissions"));
            return true;
        }

        var val = values.GetValueOrDefault("PreventSelfGrant");
        if (string.IsNullOrWhiteSpace(val))
            return PreventSelfGrantFromAppsettings();

        if (bool.TryParse(val, out var result))
            return result;

        // Named once per process for each value (StoredValuesNamed, aud-a50); refused every time.
        if (StoredValuesNamed.TryAdd(val, 0))
            _logger.LogWarning("The self-grant setting holds '{Value}', which is neither true nor false - self-grants are refused until it is corrected", val);
        return true;
    }

    // aud-a28y. The upgrade fallback for a module config that holds no value. Absent or blank is the default, on; a value that
    // is neither true nor false refuses self-grants, as a stored one does (aud-a28t), and is named - it used to throw from
    // bool.Parse on every check, sync and async.
    private bool PreventSelfGrantFromAppsettings()
    {
        var fallback = _config["Security:PreventSelfGrant"];
        if (string.IsNullOrWhiteSpace(fallback))
            return ModuleCatalog.DefaultBool("MailboxPermissions", "PreventSelfGrant");

        if (bool.TryParse(fallback, out var result))
            return result;

        // Named once per process for each value (AppsettingsValuesNamed, aud-a43); refused every time.
        if (AppsettingsValuesNamed.TryAdd(fallback, 0))
            _logger.LogWarning("The appsettings value Security:PreventSelfGrant is '{Value}', which is neither true nor false - self-grants are refused until it is corrected", fallback);
        return true;
    }

    public void InvalidateCache()
    {
        _lastRefresh = DateTime.MinValue;
    }

    /// <summary>Test seam: the watcher this validator consults before trusting its cache.</summary>
    internal ConfigChangeWatcher ChangeWatcher => _changeWatcher;

    /// <summary>
    /// True unless the legacy excluded-user list provably does not cover this identity. A list
    /// that could not be loaded, or a target Exchange could not be asked about, counts as covered:
    /// that is the fail-closed reading, and <see cref="ValidateTargetMailboxAsync"/> tells the
    /// two apart for the operator.
    /// </summary>
    public async Task<bool> IsUserExcludedAsync(string userIdentity)
        => (await CheckExclusionAsync(userIdentity)).Verdict != ExclusionVerdict.NotExcluded;

    private enum ExclusionVerdict { NotExcluded, Excluded, Unavailable }

    /// <summary>
    /// The legacy list's verdict, and the recipient it put to Exchange when it asked
    /// (<paramref name="LookedUp"/>) - null then meaning Exchange has no such recipient. aud-a2d
    /// binds the write to that recipient rather than asking Exchange a second time.
    /// </summary>
    /// <param name="Ambiguous">For an unavailable verdict, set when Exchange answered the identity with more than one recipient.</param>
    private readonly record struct ExclusionCheck(ExclusionVerdict Verdict, bool LookedUp, ResolvedRecipient? Recipient,
        AmbiguousRecipientException? Ambiguous = null);

    /// <summary>The refusal for an identity Exchange Online answers with more than one recipient: it names the identity, and none was taken.</summary>
    internal static string AmbiguousIdentityRefusal(AmbiguousRecipientException several) =>
        $"Access denied: {several.Said}, so none was taken. Use an identity that names exactly one recipient.";

    /// <remarks>
    /// aud-a2b hole 1. The string comparisons alone cannot see a SECONDARY address of an excluded
    /// mailbox, so the target is also put to Exchange, which names the recipient it belongs to.
    /// That used to be skipped whenever the load had obtained no object ids - which is exactly
    /// what a failed load produced - and a failed target lookup fell through to "not excluded".
    /// Both now refuse: an excluded entry or a target Exchange could not be asked about is a
    /// question this list cannot answer, not a negative answer.
    /// </remarks>
    private async Task<ExclusionCheck> CheckExclusionAsync(string userIdentity)
    {
        await EnsureInitializedAsync();

        if (_initFailed)
            return new(ExclusionVerdict.Unavailable, false, null);

        if (_excludedUsers.Contains(userIdentity)
            || _excludedUsers.Any(excluded => IdentitiesMatch(excluded, userIdentity)))
            return new(ExclusionVerdict.Excluded, false, null);

        // Nothing is excluded, so no address of anything can be.
        if (_excludedUsers.IsEmpty)
            return new(ExclusionVerdict.NotExcluded, false, null);

        // Throws when Exchange could not answer; null only when it affirmatively has no such
        // recipient, which leaves the string comparisons above as the whole answer.
        var lookup = await LookUpRecipientAsync(userIdentity, "the excluded-user check");
        var (answered, recipient) = lookup;
        if (!answered)
            return new(ExclusionVerdict.Unavailable, false, null, lookup.Ambiguous);

        if (recipient is null)
            return new(ExclusionVerdict.NotExcluded, true, null);

        var canonical = recipient.PrimarySmtpAddress;
        if (_excludedUsers.Contains(canonical)
            || _excludedUsers.Any(excluded => IdentitiesMatch(excluded, canonical))
            || (!string.IsNullOrWhiteSpace(recipient.ExternalDirectoryObjectId)
                && _excludedObjectIds.Contains(recipient.ExternalDirectoryObjectId)))
            return new(ExclusionVerdict.Excluded, true, recipient);

        return new(ExclusionVerdict.NotExcluded, true, recipient);
    }

    /// <summary>
    /// Puts <paramref name="identity"/> to Exchange. <c>answered</c> is false when the question
    /// could not be put - no resolver, or a lookup that threw - and the recipient is then
    /// meaningless; a null recipient with <c>answered</c> true is Exchange's "no such recipient".
    /// </summary>
    /// <remarks>
    /// An identity Exchange answered with more than one recipient is not answered either - none was taken - and the
    /// lookup carries that answer (<see cref="RecipientLookup.Ambiguous"/>), so the refusal can name the identity and
    /// say it matches several, where any other failure says Exchange could not be asked.
    /// </remarks>
    private async Task<RecipientLookup> LookUpRecipientAsync(string identity, string purpose)
    {
        try
        {
            using var scope = _scopeFactory.CreateScope();
            var resolver = scope.ServiceProvider.GetService<IIdentityResolver>();
            if (resolver == null)
            {
                _logger.LogWarning("No identity resolver - cannot put {Identity} to Exchange for {Purpose}; failing closed", identity, purpose);
                return new(false, null);
            }

            return new(true, await resolver.ResolveRecipientAsync(identity));
        }
        catch (AmbiguousRecipientException ex)
        {
            _logger.LogWarning(ex, "{Identity} matches {Count} recipients in Exchange Online for {Purpose}, so none was taken - failing closed", identity, ex.Count, purpose);
            return new(false, null, ex);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Exchange could not resolve {Identity} for {Purpose} - failing closed", identity, purpose);
            return new(false, null);
        }
    }

    /// <summary>One lookup of an identity in Exchange Online, as <see cref="LookUpRecipientAsync"/> answers it.</summary>
    private readonly record struct RecipientLookup(bool Answered, ResolvedRecipient? Recipient, AmbiguousRecipientException? Ambiguous = null)
    {
        public void Deconstruct(out bool answered, out ResolvedRecipient? recipient) => (answered, recipient) = (Answered, Recipient);

        /// <summary>Why the lookup was not answered: the identity matches several recipients, or <paramref name="notAsked"/>.</summary>
        public string Problem(string notAsked) => Ambiguous?.Said ?? notAsked;
    }

    /// <summary>
    /// The on-premises account of a grantee, for a right on-premises Exchange must hold as well as Exchange Online: asked
    /// of Exchange Online first, and a directory-synced grantee - a person or a group - is bound to the one on-premises
    /// object holding the on-premises SID Microsoft Graph reports for it
    /// (<see cref="ProtectedPrincipalService.BindOnPremObjectBySidAsync"/>). No protection rule is read here. Never throws:
    /// a lookup that could not be made is <see cref="OnPremGrantee.Unbound"/>, never "no on-premises account".
    /// </summary>
    public virtual async Task<OnPremGrantee> BindGranteeOnPremAsync(string grantee)
    {
        var (settled, recipient) = await LookUpGranteeForOnPremAsync(grantee);
        return settled ?? await BindSyncedRecipientOnPremAsync(grantee, recipient!);
    }

    /// <summary>
    /// The first half of <see cref="BindGranteeOnPremAsync"/>: Exchange Online asked who <paramref name="grantee"/> is, and
    /// nothing else - no Microsoft Graph, no directory. Settled when that answers it (<see cref="OnPremGrantee.Unbound"/>,
    /// or <see cref="OnPremGrantee.NoOnPremAccount"/> for a recipient Exchange Online reports as not directory-synced);
    /// otherwise the directory-synced recipient, for <see cref="BindSyncedRecipientOnPremAsync"/>. Never throws.
    /// </summary>
    internal async Task<(OnPremGrantee? Settled, ResolvedRecipient? Recipient)> LookUpGranteeForOnPremAsync(string grantee)
    {
        if (MalformedName(grantee) is { } malformed)
            return (OnPremGrantee.Unbound(malformed), null);

        var lookup = await LookUpRecipientAsync(grantee, "binding the grantee to its on-premises account");
        var (answered, recipient) = lookup;
        if (!answered)
            return (OnPremGrantee.Unbound(lookup.Problem($"Exchange Online could not be asked who '{grantee}' is")), null);
        if (recipient is null)
            return (OnPremGrantee.Unbound($"Exchange Online holds no recipient for '{grantee}'"), null);
        if (recipient.RecipientGuid is not { } exchangeRecipient)
            return (OnPremGrantee.Unbound($"Exchange Online gave no object GUID for '{grantee}' to write the right for"), null);
        if (!recipient.ExistsOnPrem)
            return (OnPremGrantee.NoOnPremAccount with { ExchangeRecipient = exchangeRecipient }, null);

        return (null, recipient);
    }

    /// <summary>
    /// The second half of <see cref="BindGranteeOnPremAsync"/>: a directory-synced recipient that
    /// <see cref="LookUpGranteeForOnPremAsync"/> answered bound to the one on-premises object holding the on-premises SID
    /// Microsoft Graph reports for it, under the directory-read credentials. Never throws.
    /// </summary>
    internal async Task<OnPremGrantee> BindSyncedRecipientOnPremAsync(string grantee, ResolvedRecipient recipient) =>
        await BindBySidAsync(grantee, recipient, recipient.IsGroup ? "group" : "account") with { ExchangeRecipient = recipient.RecipientGuid };

    /// <summary>
    /// The grantee of a right on a mailbox that lives on-premises, bound on both sides: as
    /// <see cref="BindGranteeOnPremAsync"/> binds it when Exchange Online holds a recipient under the name given, and
    /// otherwise from the on-premises directory - the one object in the forest a right can name under it, a user or a
    /// group in whichever domain (<see cref="ProtectedPrincipalService.ResolveSecurityPrincipalInForestAsync"/>), which
    /// Exchange Online is then asked for under that object's own names, and then by the object itself. One that Exchange
    /// Online holds no recipient for exists on-premises only (<see cref="OnPremGrantee.NotInExchangeOnline"/>): nothing in
    /// Exchange Online could name it, and an on-premises entry is all its right needs. Never throws.
    /// </summary>
    /// <remarks>
    /// "Not in Exchange Online" is never a guess, and never rests on a name. The names - the one given, and the
    /// account's user principal name, mail address and sAMAccountName - are a first try only: Exchange Online may hold
    /// the account under others. The answer is taken from the account's own objectSid, the identifier
    /// <see cref="BindGranteeOnPremAsync"/> binds by, read from the other side: Microsoft Graph is asked for the
    /// directory object synced from that SID (<see cref="ProtectedPrincipalService.FindSyncedObjectsBySidAsync"/>), and
    /// Exchange Online for the recipient of that directory object, by its object id
    /// (<see cref="IIdentityResolver.ResolveRecipientByDirectoryObjectIdAsync"/>). Only Graph answering in full that it
    /// holds no such object, or Exchange Online answering that the object has no recipient, is "not there"; a search
    /// that could not be made, more than one object, or an account read without its SID binds nothing and says the
    /// question could not be determined. A recipient found either way is the grantee only when the on-premises SID
    /// Microsoft Graph reports for it is held by that same account; anything else binds nothing and says why.
    /// </remarks>
    public virtual async Task<OnPremGrantee> BindGranteeOnBothSidesAsync(string grantee)
    {
        if (MalformedName(grantee) is { } malformed)
            return OnPremGrantee.Unbound(malformed);

        var (answered, recipient) = await LookUpRecipientAsync(grantee, "binding the grantee on both sides");
        if (!answered || recipient is not null)
            return await BindGranteeOnPremAsync(grantee);

        // Exchange Online holds nothing under the name given. Whether that is a grantee it does not hold, or one it
        // holds under another name, is the on-premises directory's to say: the one object in the forest a right can
        // name under it - a user or a group, in whichever domain it is.
        var (account, status) = await FindGranteeInForestAsync(grantee);
        if (status != ProtectedPrincipalService.ResolutionStatus.Resolved || string.IsNullOrWhiteSpace(account?.ObjectGuid))
        {
            return OnPremGrantee.Unbound(status switch
            {
                ProtectedPrincipalService.ResolutionStatus.NotFound => $"neither Exchange Online nor the on-premises directory holds '{grantee}'",
                ProtectedPrincipalService.ResolutionStatus.Ambiguous => $"Exchange Online holds no recipient for '{grantee}', and the name matches more than one on-premises object",
                _ => $"Exchange Online holds no recipient for '{grantee}', and its on-premises account could not be read",
            });
        }
        if (ExchangeServiceBase.WindowsPrincipalSelectedBy(grantee, account.ObjectSid) is { } windowsPrincipal)
            return OnPremGrantee.WindowsPrincipalSelected(windowsPrincipal);

        var names = new[] { account.UserPrincipalName, account.PrimarySmtpAddress, account.SamAccountName }
            .Where(name => !string.IsNullOrWhiteSpace(name) && !string.Equals(name, grantee, StringComparison.OrdinalIgnoreCase))
            .Select(name => name!)
            .Distinct(StringComparer.OrdinalIgnoreCase);
        foreach (var name in names)
        {
            var byName = await LookUpRecipientAsync(name, "asking Exchange Online for the grantee's on-premises account");
            var (asked, held) = byName;
            if (!asked)
                return OnPremGrantee.Unbound(byName.Problem($"Exchange Online could not be asked whether it holds '{grantee}' as '{name}'"));
            if (held is not null)
                return await BindHeldRecipientAsync(held, $"'{name}', the on-premises account of '{grantee}'", name);
        }

        // No name found it. That settles nothing: Exchange Online may hold the account under names the directory does
        // not carry. Whether it holds it is asked by what belongs to the object - the account's own SID, which Microsoft
        // Graph reports for the directory object synced from it - and only a whole answer to that is "not there".
        var undetermined = $"whether Exchange Online holds '{grantee}' under another name could not be determined";
        if (string.IsNullOrWhiteSpace(account.ObjectSid))
            return OnPremGrantee.Unbound($"{undetermined}: its on-premises SID was not read");

        var synced = await _protectedPrincipalService.FindSyncedObjectsBySidAsync(account.ObjectSid, account.ObjectClass);
        if (!synced.Answered)
            return OnPremGrantee.Unbound($"{undetermined}: Microsoft Graph could not be asked for the directory object synced from it ({synced.Reason ?? "no reason given"})");
        if (synced.Objects.Count == 0)
            return OnPremGrantee.OnPremOnly(account.ObjectGuid);
        if (synced.Objects.Count > 1)
            return OnPremGrantee.Unbound($"{undetermined}: Microsoft Graph holds {synced.Objects.Count} directory objects synced from it");

        var objectId = synced.Objects[0].ObjectId;
        ResolvedRecipient? anchored;
        try
        {
            using var scope = _scopeFactory.CreateScope();
            var resolver = scope.ServiceProvider.GetService<IIdentityResolver>()
                ?? throw new InvalidOperationException("No identity resolver.");
            anchored = await resolver.ResolveRecipientByDirectoryObjectIdAsync(objectId);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Exchange Online could not be asked for the recipient of directory object {ObjectId}, synced from {Grantee} - failing closed", objectId, grantee);
            return OnPremGrantee.Unbound($"{undetermined}: Exchange Online could not be asked for the recipient of the directory object synced from it");
        }

        return anchored is null
            ? OnPremGrantee.OnPremOnly(account.ObjectGuid)
            : await BindHeldRecipientAsync(anchored, $"the directory object synced from '{grantee}'", grantee);

        // Exchange Online holds a recipient for the account: it is the grantee only if it is synced from this very account.
        async Task<OnPremGrantee> BindHeldRecipientAsync(ResolvedRecipient held, string heldFor, string named)
        {
            if (held.RecipientGuid is not { } exchangeRecipient)
                return OnPremGrantee.Unbound($"Exchange Online gave no object GUID for '{named}' to write the right for");
            var bound = held.ExistsOnPrem ? await BindBySidAsync(named, held, held.IsGroup ? "group" : "account") : null;
            return bound?.DirectoryObjectGuid is { } boundAccount && string.Equals(boundAccount, account.ObjectGuid, StringComparison.OrdinalIgnoreCase)
                ? bound with { ExchangeRecipient = exchangeRecipient }
                : OnPremGrantee.Unbound($"Exchange Online holds a recipient for {heldFor}, "
                    + $"and it could not be shown to be that account{(bound?.Problem is { } why ? $" ({why})" : "")}");
        }
    }

    /// <summary>
    /// The on-premises account of the grantee of a change that is written on-premises and nowhere else - on a mailbox
    /// that lives there, Full Access, Send As when the mailbox is not synced, and a calendar permission: the one object
    /// in the forest a right can name under the name given, by the forest lookup <see cref="BindGranteeOnBothSidesAsync"/> makes
    /// (<see cref="ProtectedPrincipalService.ResolveSecurityPrincipalInForestAsync"/>) and by nothing else. Neither
    /// Exchange Online nor Microsoft Graph is asked: nothing of such a change is written in Exchange Online, so it does
    /// not wait on, or fail for, an answer it has no use for. No protection rule is read. Never throws.
    /// </summary>
    /// <remarks>
    /// Bound, or not: no object under the name, more than one, and a lookup that could not be made - the directory-read
    /// credential not to be had, the catalog not answering, an object read without its objectGUID - each bind nothing
    /// and say which it was. A lookup that could not be made is never "no such account".
    /// </remarks>
    public virtual async Task<OnPremGrantee> BindGranteeInForestAsync(string grantee)
    {
        if (MalformedName(grantee) is { } malformed)
            return OnPremGrantee.Unbound(malformed);

        var (account, status) = await FindGranteeInForestAsync(grantee);
        if (status == ProtectedPrincipalService.ResolutionStatus.Resolved && !string.IsNullOrWhiteSpace(account?.ObjectGuid))
        {
            return ExchangeServiceBase.WindowsPrincipalSelectedBy(grantee, account.ObjectSid) is { } windowsPrincipal
                ? OnPremGrantee.WindowsPrincipalSelected(windowsPrincipal)
                : OnPremGrantee.Bound(account.ObjectGuid);
        }

        return OnPremGrantee.Unbound(status switch
        {
            ProtectedPrincipalService.ResolutionStatus.NotFound => $"no account or group of this forest is named '{grantee}'",
            ProtectedPrincipalService.ResolutionStatus.Ambiguous => $"'{grantee}' names more than one object in the on-premises directory",
            _ => $"the on-premises account of '{grantee}' could not be read{(DirectoryReadCredentialMissing() is { } missing ? $": {missing}" : "")}",
        });
    }

    /// <summary>
    /// Why a forest lookup could not be made, when it is the directory-read credential's setting - unreadable, or no Secret
    /// ID configured - so the refusal says where to set it; null otherwise, and when the setting cannot be asked. Never throws.
    /// </summary>
    private string? DirectoryReadCredentialMissing()
    {
        try
        {
            return !_protectedPrincipalService.TryGetDirectoryReadSecret(out _) ? DirectoryReadCredentialUnreadable
                : _protectedPrincipalService.GetDirectoryReadSecretId() is null ? DirectoryReadCredentialNotConfigured
                : null;
        }
        catch (Exception)
        {
            return null;
        }
    }

    /// <summary>
    /// Why no binding is made for a grantee whose backslash separates no well-formed domain and name
    /// (<see cref="SelfGrantDirectory.ReadName"/>), in the words a refusal carries; null for every other grantee.
    /// Nothing is asked about such a string: no reader takes it for a nearby name.
    /// </summary>
    private static string? MalformedName(string grantee) =>
        SelfGrantDirectory.ReadName(grantee).Kind == GranteeNameKind.Malformed
            ? $"'{Shown(grantee)}' is not a well-formed DOMAIN\\name (a domain and a name, with no white space beside the backslash and no control characters)"
            : null;

    /// <summary>
    /// The one object in the forest a right can name under <paramref name="grantee"/>, as
    /// <see cref="ProtectedPrincipalService.ResolveSecurityPrincipalInForestAsync"/> answers; a lookup that throws is
    /// one that could not be made. Never throws.
    /// </summary>
    private async Task<(ResolvedDirectoryPrincipal? account, ProtectedPrincipalService.ResolutionStatus status)> FindGranteeInForestAsync(string grantee)
    {
        try
        {
            return await _protectedPrincipalService.ResolveSecurityPrincipalInForestAsync(grantee);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "The on-premises account of {Grantee} could not be read", grantee);
            return (null, ProtectedPrincipalService.ResolutionStatus.Unavailable);
        }
    }

    /// <summary>
    /// The on-premises account of a directory-synced mailbox a Send As is written to, for a check that bound none: the
    /// account the target check bound when it bound one, otherwise the one object holding the on-premises SID Microsoft
    /// Graph reports for the mailbox Exchange Online resolves <paramref name="target"/> to - which must still be the
    /// mailbox that was checked. No protection rule is read or skipped here: the target check has already run, and this
    /// adds the identity an on-premises write is bound to. Never throws.
    /// </summary>
    public virtual async Task<OnPremGrantee> BindMailboxOnPremAsync(string target, ValidatedMailbox? mailbox)
    {
        if (mailbox is null)
            return OnPremGrantee.Unbound($"no mailbox was validated for '{target}'");
        if (!string.IsNullOrWhiteSpace(mailbox.DirectoryObjectGuid))
            return OnPremGrantee.Bound(mailbox.DirectoryObjectGuid);
        if (mailbox.Synced != true)
            return OnPremGrantee.NoOnPremAccount;

        var (recipient, problem) = await LookUpCheckedMailboxAsync(target, mailbox, "binding the mailbox to its on-premises account");
        return recipient is null ? OnPremGrantee.Unbound(problem!) : await BindBySidAsync(target, recipient, "account");
    }

    /// <summary>
    /// Both objects of a directory-synced mailbox that lives on-premises, for a Send As written on each side: its
    /// on-premises account, as <see cref="BindMailboxOnPremAsync"/> binds it, and Exchange Online's own GUID for the
    /// recipient that stands for the mailbox there (<see cref="OnPremGrantee.ExchangeRecipient"/>) - the recipient
    /// Exchange Online resolves <paramref name="target"/> to, which must still be the mailbox that was checked. No
    /// protection rule is read or skipped here: the target check has already run. Never throws.
    /// </summary>
    public virtual async Task<OnPremGrantee> BindMailboxOnBothSidesAsync(string target, ValidatedMailbox? mailbox)
    {
        if (mailbox is null)
            return OnPremGrantee.Unbound($"no mailbox was validated for '{target}'");
        if (mailbox.Synced != true)
            return OnPremGrantee.NoOnPremAccount;

        var (recipient, problem) = await LookUpCheckedMailboxAsync(target, mailbox, "binding the mailbox to the recipient that stands for it in Exchange Online");
        if (recipient is null)
            return OnPremGrantee.Unbound(problem!);
        if (recipient.RecipientGuid is not { } cloudObject)
            return OnPremGrantee.Unbound($"Exchange Online gave no object GUID for '{target}' to write the right on");

        var account = string.IsNullOrWhiteSpace(mailbox.DirectoryObjectGuid)
            ? await BindBySidAsync(target, recipient, "account")
            : OnPremGrantee.Bound(mailbox.DirectoryObjectGuid);
        return account with { ExchangeRecipient = cloudObject };
    }

    /// <summary>
    /// The recipient Exchange Online resolves <paramref name="target"/> to now, when it is still the mailbox that was
    /// checked; otherwise why it is not to be had.
    /// </summary>
    private async Task<(ResolvedRecipient? recipient, string? problem)> LookUpCheckedMailboxAsync(string target, ValidatedMailbox mailbox, string purpose)
    {
        var lookup = await LookUpRecipientAsync(target, purpose);
        var (answered, recipient) = lookup;
        if (!answered)
            return (null, lookup.Problem($"Exchange Online could not be asked which mailbox '{target}' is"));
        if (recipient?.ExchangeGuid != mailbox.ExchangeGuid)
            return (null, $"Exchange Online no longer resolves '{target}' to the mailbox that was checked");

        return (recipient, null);
    }

    private async Task<OnPremGrantee> BindBySidAsync(string identity, ResolvedRecipient recipient, string kind)
    {
        try
        {
            var (objectGuid, problem) = await _protectedPrincipalService.BindOnPremObjectBySidAsync(recipient);
            if (objectGuid is not null)
                return OnPremGrantee.Bound(objectGuid);

            _logger.LogWarning("The on-premises {Kind} of {Identity} could not be bound: {Problem}", kind, identity, problem);
            return OnPremGrantee.Unbound($"the on-premises {kind} of '{identity}' could not be identified: {problem}");
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "The on-premises {Kind} of {Identity} could not be bound", kind, identity);
            return OnPremGrantee.Unbound($"the on-premises {kind} of '{identity}' could not be identified");
        }
    }

    /// <summary>
    /// The protected-principal verdict for a target: an error message to refuse with, or the
    /// mailbox the write must be bound to - plus the servicer note when an authorised operator
    /// overrode a refusal.
    /// </summary>
    /// <remarks>
    /// A record rather than a bare string so a caller cannot take the allow and drop the reason.
    /// <see cref="ServicedNote"/> is non-null only when the target WAS protected and this operator
    /// is an authorised servicer, and it must reach the audit event's <c>extra</c> - the action
    /// succeeds, so the error channel would discard it.
    ///
    /// aud-a2d. <see cref="Mailbox"/> is the identity the check validated, and the only identity a
    /// write may use: the typed string is the operator's question, this is the answer. There is no
    /// public constructor, so an allow cannot be built without a mailbox - every allow carries one
    /// and every refusal carries none.
    /// </remarks>
    public sealed record TargetValidation
    {
        private TargetValidation(string? error, string? servicedNote, ValidatedMailbox? mailbox,
            IReadOnlyList<string>? matchedRules = null, bool servicerUnreadable = false)
        {
            Error = error;
            ServicedNote = servicedNote;
            Mailbox = mailbox;
            MatchedRules = matchedRules;
            ServicerUnreadable = servicerUnreadable;
        }

        /// <summary>The refusal to show the operator and audit, or null to proceed.</summary>
        public string? Error { get; }

        /// <summary>Set only when an authorised servicer overrode a protected-principal refusal.</summary>
        public string? ServicedNote { get; }

        /// <summary>The mailbox the write is bound to. Non-null exactly when <see cref="Error"/> is null.</summary>
        public ValidatedMailbox? Mailbox { get; }

        /// <summary>The protection rules a serviced target matched; null for a target that is not protected.</summary>
        public IReadOnlyList<string>? MatchedRules { get; }

        /// <summary>
        /// The target is protected and the servicer entry could not be read: nothing is known of the operator's grant.
        /// <see cref="Error"/> is then the refusal of a check that could not be made
        /// (<see cref="ProtectedPrincipalServicing.ServicerUnreadableRefusal"/>), never the protected target's refusal.
        /// </summary>
        public bool ServicerUnreadable { get; }

        public static TargetValidation Allow(ValidatedMailbox mailbox) =>
            new(null, null, mailbox ?? throw new ArgumentNullException(nameof(mailbox)));

        public static TargetValidation Deny(string error) => new(error, null, null);

        public static TargetValidation Serviced(string note, IReadOnlyList<string> matchedRules, ValidatedMailbox mailbox) =>
            new(null, note, mailbox ?? throw new ArgumentNullException(nameof(mailbox)), matchedRules);

        internal static TargetValidation ServicerEntryUnreadable() =>
            new(ProtectedPrincipalServicing.ServicerUnreadableRefusal.Message, null, null, servicerUnreadable: true);

        /// <summary>
        /// What this validation found of the target, for the write's re-check: not protected, or protected and written
        /// only while the operator may service it in <paramref name="moduleId"/> - decided again at every ask.
        /// </summary>
        /// <param name="notServiced">The refusal of an operator who may not service the target, in the caller's words.</param>
        public TargetProtection ForRecheck(ProtectedPrincipalServicerService servicers, string moduleId, WriteRefusal notServiced)
        {
            if (Error is not null)
                throw new InvalidOperationException("A target validation that refused the write cannot be stated as a write's target.");

            if (ServicedNote is null)
                return TargetProtection.NotProtected;

            return MatchedRules is { Count: > 0 } rules
                ? TargetProtection.Protected(servicers, moduleId, rules, qualifier: null, notServiced)
                : throw new InvalidOperationException("A serviced target validation names no rule the target matched.");
        }
    }

    /// <summary>
    /// Back-compat overload for callers with no servicer concept. Never services: it passes no
    /// principal, and a null principal refuses.
    /// </summary>
    public async Task<string?> ValidateTargetMailboxAsync(string targetMailbox)
        => (await ValidateTargetMailboxAsync(targetMailbox, actingUser: null, moduleId: null)).Error;

    /// <param name="actingUser">The operator, for the servicer decision. Null refuses.</param>
    /// <param name="moduleId">
    /// The MODULE the caller is acting as. Required alongside a principal and never defaulted:
    /// this one method serves Mailbox Permissions, Calendar and Out of Office, and a shared or
    /// borrowed id would let a grant in one authorise the others - collapsing the per-module
    /// boundary the whole design rests on.
    /// </param>
    public async Task<TargetValidation> ValidateTargetMailboxAsync(
        string targetMailbox,
        System.Security.Claims.ClaimsPrincipal? actingUser,
        string? moduleId)
    {
        // kd-88. The resolution, the check and the check of the typed string are one protected-principal check: one
        // directory-read credential fetch - joined to the caller's operation when it began one (a single change's page
        // handler, a bulk file) - and one timing line for the whole validation.
        using var check = _protectedPrincipalService.BeginCheck(targetMailbox);

        // aud-a2d. The mailbox the central check resolved, when it resolved one: the write is bound
        // to it, so it is kept rather than re-derived from the string at the end.
        var centralResolved = false;
        ValidatedMailbox? centralMailbox = null;

        if (_protectedPrincipalService.HasCentralConfig)
        {
            var (cfg, _, loadError) = _protectedPrincipalService.LoadEffectiveConfig();

            if (loadError != null)
            {
                _logger.LogWarning("Blocking operation on {Target} - protected-principal config load failed: {Reason}", targetMailbox, loadError);
                return TargetValidation.Deny($"Access denied: {loadError}");
            }

            // Audit finding A2. This used to skip resolution whenever the configuration held
            // only address-form users, on the reasoning that an address can be compared as a
            // string. It cannot: a mailbox has more than one address. With `vip@x.com`
            // protected, an operator targeting a SECONDARY alias of that same mailbox built a
            // principal straight from the alias, compared alias against vip, found no match,
            // and modified the protected mailbox through its other name. Mailbox Permissions,
            // Calendar Permissions and Out of Office all reach this method.
            //
            // The only way to know which mailbox an address belongs to is to ask the directory,
            // so the directory is always asked. The check and the thing being checked must name
            // one object.
            //
            // THE COST IS DELIBERATE AND IT IS A BEHAVIOUR CHANGE: with an address-only
            // configuration and the directory unreachable, this now denies where it previously
            // proceeded. That is the same rule A3 applies to the group check - an unanswerable
            // question is not a negative answer - and the alternative is a protection control
            // that quietly stops protecting during an outage.
            bool requiresFullResolution = cfg != null;

            ResolvedDirectoryPrincipal principal;

            if (requiresFullResolution)
            {
                // aud-a2b hole 2. The write hands targetMailbox to EXCHANGE, so the object checked
                // must be the one Exchange will resolve it to - asked of Exchange first, with AD
                // required to agree. The AD-first resolution stopped at an AD match, which could be
                // an unrelated account sharing the string with the mailbox the write then hit.
                var (resolved, status) = await _protectedPrincipalService.ResolveExchangeTargetAsync(targetMailbox);

                if (status == ProtectedPrincipalService.ResolutionStatus.Ambiguous)
                {
                    _logger.LogWarning(
                        "Blocking operation on {Target} - identity is ambiguous in Active Directory",
                        targetMailbox);
                    return TargetValidation.Deny("Access denied: This identity is ambiguous - it matches multiple directory objects. Contact your administrator.");
                }

                if (status == ProtectedPrincipalService.ResolutionStatus.Unavailable)
                {
                    // aud-a2b diagnostics: since aud-a2 every configuration shape resolves, so the
                    // old wording - that Group/OU/Pattern rules were configured - was false for an
                    // address-only configuration and sent support to the wrong place.
                    _logger.LogWarning(
                        "Blocking operation on {Target} - the directories could not establish which object it is "
                        + "(unreachable, or Active Directory and Exchange disagree)",
                        targetMailbox);
                    return TargetValidation.Deny("Access denied: Protected-principal identity resolution is unavailable. Contact your administrator.");
                }

                if (status == ProtectedPrincipalService.ResolutionStatus.NotFound)
                {
                    // Both directories answered and neither has this recipient. Naming that is the
                    // point of the change: the old blanket message read like an outage and sent
                    // support chasing the wrong problem when the real cause was a bad address.
                    _logger.LogWarning(
                        "Blocking operation on {Target} - not found in Active Directory or Exchange Online",
                        targetMailbox);
                    return TargetValidation.Deny($"Access denied: '{targetMailbox}' was not found in Active Directory or Exchange Online. Check the address.");
                }

                principal = resolved!;
                centralResolved = true;
                centralMailbox = ValidatedMailbox.From(resolved);
            }
            else
            {
                principal = new ResolvedDirectoryPrincipal(
                    Source: "PermissionValidator",
                    DisplayName: targetMailbox,
                    UserPrincipalName: targetMailbox,
                    SamAccountName: null,
                    PrimarySmtpAddress: targetMailbox.Contains('@') ? targetMailbox : null,
                    DistinguishedName: null,
                    ObjectGuid: null,
                    EntraObjectId: null);
            }

            var result = await _protectedPrincipalService.CheckAsync(principal);
            if (result.CheckFailed)
            {
                _logger.LogWarning("Blocking operation on {Target} - protected-principal check failed: {Reason}", targetMailbox, result.Reason);
                return TargetValidation.Deny($"Access denied: {result.Reason}");
            }
            if (result.IsProtected)
            {
                // An authorised servicer for THIS module may proceed. moduleId is passed by the
                // caller and never defaulted, so a Mailbox grant cannot authorise Calendar or
                // Out of Office.
                var (note, couldNotBeRead) = ServicerNote(actingUser, moduleId, result.MatchedRules);
                if (note is not null)
                    return await BindWriteTargetAsync(targetMailbox, note, result.MatchedRules, centralResolved, centralMailbox, legacy: default);
                if (couldNotBeRead)
                    return ServicerEntryUnreadable(targetMailbox);

                _logger.LogWarning("Attempted operation on protected principal: {Target} (rules: {Rules})", targetMailbox, string.Join(", ", result.MatchedRules));
                return TargetValidation.Deny($"Access denied: {targetMailbox} is protected and cannot be modified through this interface.");
            }

            // Regression caught reviewing aud-a2, and it is the mirror image of the bug that
            // slice fixed. MatchesIdentity compares a configured value against the RESOLVED
            // principal's six fields - UPN, primary SMTP, sAMAccountName, DN, objectGUID,
            // Entra id - and a mailbox's SECONDARY addresses are not among them. Before always
            // resolving, a protected entry that was itself a secondary alias matched because
            // the principal was built from the typed string. After, it matches nothing.
            //
            // So the typed identity stays a candidate. Resolution ADDS the identity the
            // operator may be hiding behind; it must not REMOVE the one they typed. Only runs
            // when the resolved check came back clean, so the common path still costs one
            // check, and only when the typed value is not already one of the resolved fields.
            if (!TypedValueIsRedundant(targetMailbox, principal))
            {
                var literal = new ResolvedDirectoryPrincipal(
                    Source: "PermissionValidator:typed",
                    DisplayName: targetMailbox,
                    UserPrincipalName: targetMailbox,
                    SamAccountName: null,
                    PrimarySmtpAddress: targetMailbox.Contains('@') ? targetMailbox : null,
                    DistinguishedName: null,
                    ObjectGuid: null,
                    EntraObjectId: null);

                var typedResult = await _protectedPrincipalService.CheckAsync(literal);
                if (typedResult.CheckFailed)
                {
                    _logger.LogWarning(
                        "Blocking operation on {Target} - protected-principal check failed for the typed identity: {Reason}",
                        targetMailbox, typedResult.Reason);
                    return TargetValidation.Deny($"Access denied: {typedResult.Reason}");
                }
                if (typedResult.IsProtected)
                {
                    var (typedNote, typedCouldNotBeRead) = ServicerNote(actingUser, moduleId, typedResult.MatchedRules);
                    if (typedNote is not null)
                        return await BindWriteTargetAsync(targetMailbox, typedNote, typedResult.MatchedRules, centralResolved, centralMailbox, legacy: default);
                    if (typedCouldNotBeRead)
                        return ServicerEntryUnreadable(targetMailbox);

                    _logger.LogWarning(
                        "Attempted operation on protected principal by the address typed: {Target} (rules: {Rules})",
                        targetMailbox, string.Join(", ", typedResult.MatchedRules));
                    return TargetValidation.Deny($"Access denied: {targetMailbox} is protected and cannot be modified through this interface.");
                }
            }
        }

        await EnsureInitializedAsync();

        if (_initFailed)
        {
            _logger.LogWarning("Blocking operation on {Target} - protected-user list failed to load", targetMailbox);
            return TargetValidation.Deny(_initFailure is { } why
                ? $"Access denied: Protected-user list is unavailable: {why}. Contact your administrator."
                : "Access denied: Protected-user list is unavailable. Contact your administrator.");
        }

        var exclusion = await CheckExclusionAsync(targetMailbox);
        if (exclusion.Verdict == ExclusionVerdict.Unavailable)
        {
            _logger.LogWarning("Blocking operation on {Target} - could not establish whether the excluded-user list covers it", targetMailbox);
            return TargetValidation.Deny(exclusion.Ambiguous is { } several
                ? AmbiguousIdentityRefusal(several)
                : "Access denied: The protected-user list could not be checked for this mailbox. Contact your administrator.");
        }

        if (exclusion.Verdict == ExclusionVerdict.Excluded)
        {
            // The legacy excluded-user list. It protects the same principals by a different
            // mechanism, so a servicer grant must apply here too - otherwise whether an operator
            // can service a VIP would depend on WHICH list happens to name them, which is
            // invisible from the UI and impossible to reason about.
            string[] listed = [$"excluded-user list: {targetMailbox}"];
            var (note, couldNotBeRead) = ServicerNote(actingUser, moduleId, listed);
            if (note is not null)
                return await BindWriteTargetAsync(targetMailbox, note, listed, centralResolved, centralMailbox, exclusion);
            if (couldNotBeRead)
                return ServicerEntryUnreadable(targetMailbox);

            _logger.LogWarning("Attempted operation on excluded user: {Target}", targetMailbox);
            return TargetValidation.Deny($"Access denied: {targetMailbox} is protected and cannot be modified through this interface.");
        }

        return await BindWriteTargetAsync(targetMailbox, servicedNote: null, matchedRules: null, centralResolved, centralMailbox, exclusion);
    }

    /// <summary>
    /// What <paramref name="validation"/>, this validator's answer for <paramref name="targetMailbox"/>, found of the
    /// target, for the write's re-check: who may service a protected target is decided again at every ask, from the same
    /// servicer entries this validator read, and an operator who may no longer is refused in this validator's own words.
    /// </summary>
    public TargetProtection ProtectionForRecheck(TargetValidation validation, string targetMailbox, string moduleId) =>
        validation.ForRecheck(_servicers, moduleId,
            new WriteRefusal($"Access denied: {targetMailbox} is protected and cannot be modified through this interface.",
                WriteRefusal.ProtectedPrincipalStep));

    // A protected target whose servicer entry could not be read: refused as a check that could not be made, never as
    // the protected target's refusal.
    private TargetValidation ServicerEntryUnreadable(string targetMailbox)
    {
        _logger.LogWarning("Blocking operation on protected principal {Target} - the servicer entry could not be read", targetMailbox);
        return TargetValidation.ServicerEntryUnreadable();
    }

    /// <summary>
    /// Turns a verdict that allows into an allow bound to the mailbox the check validated, or a
    /// refusal when there is no such mailbox (aud-a2d).
    /// </summary>
    /// <remarks>
    /// Every write used to hand the operator's string back to Exchange to be resolved again, so
    /// the object checked and the object written could differ. The write now takes the identity
    /// returned here, and there is no allow without one:
    /// - central check ran: the mailbox it resolved. When the legacy list also asked Exchange and
    ///   was answered with a different mailbox, the check looked at two objects - refused.
    /// - no central check: the recipient the legacy list put to Exchange, or - when the list did
    ///   not ask (nothing configured, or a match by string) - one Exchange lookup now.
    /// - no mailbox GUID on what was found (no recipient; a contact, group or mail user without a
    ///   mailbox), or Exchange not answering: refused. The write would have handed the string to
    ///   Exchange and let it decide; that is what this removes.
    /// Protected and failed verdicts never reach here, so they keep their own messages.
    /// </remarks>
    private async Task<TargetValidation> BindWriteTargetAsync(
        string targetMailbox,
        string? servicedNote,
        IReadOnlyList<string>? matchedRules,
        bool centralResolved,
        ValidatedMailbox? centralMailbox,
        ExclusionCheck legacy)
    {
        ValidatedMailbox? mailbox;
        if (centralResolved)
        {
            mailbox = centralMailbox;
            if (mailbox is not null && legacy.LookedUp
                && ValidatedMailbox.From(legacy.Recipient)?.ExchangeGuid != mailbox.ExchangeGuid)
            {
                _logger.LogWarning(
                    "Blocking operation on {Target} - the protected-principal check resolved mailbox {Mailbox} and the "
                    + "excluded-user list was answered with a different one; failing closed",
                    targetMailbox, mailbox.Identity);
                return TargetValidation.Deny(
                    $"Access denied: '{targetMailbox}' resolved to two different mailboxes while it was being checked. "
                    + "Try again, and contact your administrator if this persists.");
            }
        }
        else
        {
            var recipient = legacy.Recipient;
            if (!legacy.LookedUp)
            {
                var lookup = await LookUpRecipientAsync(targetMailbox, "binding the write to a mailbox");
                var (answered, found) = lookup;
                if (!answered)
                {
                    _logger.LogWarning("Blocking operation on {Target} - Exchange could not say which mailbox it is", targetMailbox);
                    return TargetValidation.Deny(lookup.Ambiguous is { } several
                        ? AmbiguousIdentityRefusal(several)
                        : "Access denied: The target mailbox could not be identified in Exchange Online. Contact your administrator.");
                }
                recipient = found;
            }
            mailbox = ValidatedMailbox.From(recipient);
        }

        if (mailbox is null)
        {
            _logger.LogWarning(
                "Blocking operation on {Target} - Exchange reports no mailbox for it, so the write has nothing to be bound to",
                targetMailbox);
            return TargetValidation.Deny(NoMailboxMessage(targetMailbox));
        }

        return servicedNote is null
            ? TargetValidation.Allow(mailbox)
            : TargetValidation.Serviced(servicedNote, matchedRules!, mailbox);
    }

    /// <summary>The refusal for a target with no mailbox the write could be bound to.</summary>
    internal static string NoMailboxMessage(string targetMailbox) =>
        $"Access denied: Exchange Online reports no mailbox for '{targetMailbox}', so the change cannot be bound to one. Check the address.";

    /// <summary>
    /// True when the operator's typed value is already one of the resolved principal's
    /// identifiers, so checking it a second time would ask the same question twice.
    /// </summary>
    private static bool TypedValueIsRedundant(string typed, ResolvedDirectoryPrincipal principal)
    {
        if (string.IsNullOrWhiteSpace(typed))
            return true;

        foreach (var candidate in new[]
                 {
                     principal.UserPrincipalName,
                     principal.PrimarySmtpAddress,
                     principal.SamAccountName,
                     principal.DistinguishedName,
                     principal.ObjectGuid,
                     principal.EntraObjectId
                 })
        {
            if (!string.IsNullOrEmpty(candidate) &&
                string.Equals(typed, candidate, StringComparison.OrdinalIgnoreCase))
                return true;
        }

        return false;
    }

    /// <summary>
    /// The servicer note for this operator in this module, or null to refuse - with <c>CouldNotBeRead</c> true when the
    /// servicer entry could not be read.
    /// </summary>
    /// <remarks>
    /// Refuses outright when <paramref name="moduleId"/> is absent. That is what makes the
    /// back-compat overload safe: it supplies neither principal nor module, so it can never
    /// service - and a future caller that forgets the module id gets the refusing behaviour rather
    /// than a borrowed grant.
    /// </remarks>
    private (string? Note, bool CouldNotBeRead) ServicerNote(
        System.Security.Claims.ClaimsPrincipal? actingUser,
        string? moduleId,
        IEnumerable<string> matchedRules)
    {
        if (actingUser is null || string.IsNullOrWhiteSpace(moduleId))
            return (null, false);

        return ProtectedPrincipalServicing.Servicing(_servicers, actingUser, moduleId, matchedRules);
    }

    /// <summary>The self-grant check's name in the timing line (kd-88).</summary>
    internal const string SelfGrantCheckName = "Self-grant check";

    /// <summary>The refusal of a grant to the operator themselves.</summary>
    internal const string SelfGrantRefusal = "Access denied: You cannot grant permissions to yourself.";

    /// <summary>
    /// sweep-c item 18. The refusal of a grant to a group the operator is in: a permission granted to the group is granted to
    /// them, so it still refuses (fail closed), but it names the group and how they are in it, where
    /// <see cref="SelfGrantRefusal"/> read as if they had named themselves.
    /// </summary>
    /// <param name="group">The group granted, as the operator will recognise it.</param>
    /// <param name="through">The groups between the operator and <paramref name="group"/>, innermost first; empty for a direct
    /// member; null when the path could not be read (the membership itself was read - the refusal stands).</param>
    /// <param name="throughPrimaryGroup">The first of <paramref name="through"/> - or, when it is empty, the group itself - is
    /// the operator's primary group.</param>
    internal static string SelfGrantGroupRefusal(string group, IReadOnlyList<string>? through, bool throughPrimaryGroup)
    {
        const string consequence = ", so a permission granted to that group is granted to you.";
        if (through is null)
            return $"Access denied: You are a member of the group '{group}' (the groups that membership runs through could not be read){consequence}";

        if (through.Count == 0)
        {
            return throughPrimaryGroup
                ? $"Access denied: The group '{group}' is your primary group{consequence}"
                : $"Access denied: You are a member of the group '{group}'{consequence}";
        }

        var path = string.Join(", which is in ", through.Select(name => $"'{name}'"));
        return $"Access denied: You are a member of the group '{group}' through {(throughPrimaryGroup ? "your primary group " : "")}{path}{consequence}";
    }

    /// <summary>
    /// Null when the grant is to someone other than <paramref name="actingUser"/>; otherwise the refusal - a self-grant, or
    /// a check that could not be completed.
    /// </summary>
    /// <remarks>
    /// aud-a43. The pages used to hand over the Windows logon name, and the check put it to Exchange, which need not
    /// resolve DOMAIN\user: when it reported no such recipient, the comparison never ran for any operator and the string
    /// match was the whole check. The check now takes the signed-in principal, establishes who it is in the directory and
    /// asks Exchange about that account's UPN. The page asks before it knows whether Exchange Online or on-premises
    /// Exchange will write the grant, so the directory is read every time as well: the grantee is resolved to directory
    /// objects, and one that is the operator, or a group holding them, is refused. A read that cannot be made refuses - a
    /// check that could not be completed is never a cleared grant (aud-a28y). aud-a52: a group holds the operator by any
    /// nesting the protected-group evaluator reads, or through their primary group; a group only Exchange Online holds is
    /// asked of Exchange. aud-a50: the on-premises write runs this again right before it writes. aud-a61: each call is its
    /// own run of the check (<see cref="SelfGrantRun"/>), so it reads afresh. aud-a69: the grantee is looked up under the
    /// protected-principal directory-read credential, and one neither Exchange nor the directory holds is refused. aud-a70
    /// (6), owner ruling 2026-10-26: while that credential cannot be had, every grant is refused, not only one to a group.
    /// </remarks>
    /// <param name="actingUser">The principal the click's check read: its SID, UPN claim and groups decide the check.</param>
    /// <param name="accountRead">
    /// The name of the account the click's check read (<see cref="OperatorRecheck.AccountRead"/>), null when it read none.
    /// It is the only name the check uses - for the string match and for its wording - and no name is read from
    /// <paramref name="actingUser"/>. With none, the string match is skipped and the directory check decides.
    /// </param>
    /// <param name="affectedUser">The grantee.</param>
    public Task<string?> ValidateSelfGrantAsync(ClaimsPrincipal? actingUser, string? accountRead, string affectedUser) =>
        ValidateSelfGrantAsync(actingUser, accountRead, affectedUser, new SelfGrantRun());

    /// <summary>
    /// <see cref="ValidateSelfGrantAsync(ClaimsPrincipal, string, string)"/> for a calendar permission. A calendar has two
    /// built-in entries, Default and Anonymous (<see cref="CalendarPermissionService.BuiltInEntry"/>), which are no
    /// accounts: a grant to one is not put to the self-grant check, whatever the setting, and nothing is looked up for
    /// it (owner ruling 2026-12-01). Every other grantee is checked as a mailbox right's is.
    /// </summary>
    public Task<string?> ValidateCalendarSelfGrantAsync(ClaimsPrincipal? actingUser, string? accountRead, string affectedUser) =>
        ValidateCalendarSelfGrantAsync(actingUser, accountRead, affectedUser, new SelfGrantRun());

    /// <summary><see cref="ValidateCalendarSelfGrantAsync(ClaimsPrincipal, string, string)"/> within <paramref name="run"/>, as a bulk file's rows share one.</summary>
    internal Task<string?> ValidateCalendarSelfGrantAsync(ClaimsPrincipal? actingUser, string? accountRead, string affectedUser, SelfGrantRun run) =>
        CalendarPermissionService.BuiltInEntry(affectedUser) is null
            ? ValidateSelfGrantAsync(actingUser, accountRead, affectedUser, run)
            : Task.FromResult<string?>(null);

    /// <summary>
    /// <see cref="ValidateSelfGrantAsync(ClaimsPrincipal, string, string)"/> within <paramref name="run"/> (aud-a61): a bulk
    /// file's rows share one run, so a group several of them name is read once - and a read that failed is that failure for
    /// each.
    /// </summary>
    internal async Task<string?> ValidateSelfGrantAsync(ClaimsPrincipal? actingUser, string? accountRead, string affectedUser, SelfGrantRun run)
    {
        ArgumentNullException.ThrowIfNull(run);

        if (!GetPreventSelfGrant())
            return null;

        // A well-known principal stands for many accounts, or for the mailbox's own: a right granted to it is granted to
        // the operator through it. Refused by what it is, before anything is asked.
        if (ExchangeServiceBase.WellKnown(affectedUser) is { } wellKnown)
        {
            _logger.LogWarning("A grant to the well-known principal {Principal} was refused by Prevent Self-Grant", wellKnown.Name);
            return WellKnownSelfGrantRefusal(wellKnown);
        }

        // kd-88: timed and logged; inside the change's operation it shares that operation's credential fetch.
        using var check = DirectoryReadOperation.BeginCheck(_logger, SelfGrantCheckName, affectedUser);

        if (actingUser?.Identity?.IsAuthenticated != true)
        {
            _logger.LogWarning("The self-grant check for {Affected} has no signed-in operator - failing closed", affectedUser);
            return SelfGrantCheckIncompleteBecause("the signed-in operator could not be identified");
        }

        // The grantee is read as a name once, here, and every step below works from that reading. A backslash that
        // separates no well-formed domain and name is refused before anything is asked: no reader may take it for
        // some nearby name another reader would not.
        var typed = SelfGrantDirectory.ReadName(affectedUser);
        if (typed.Kind == GranteeNameKind.Malformed)
        {
            _logger.LogWarning("The self-grant check was handed a grantee that is not a well-formed DOMAIN\\name ({Affected}) - refused", Shown(affectedUser));
            return MalformedGrantee(affectedUser);
        }

        // Refusal-only and before any read: a grantee the logon name the click's check read matches as a string is refused
        // outright. No name is read from the principal here.
        var logonName = accountRead;
        if (!string.IsNullOrWhiteSpace(logonName) && LogonNameIsTheGrantee(logonName, affectedUser))
        {
            _logger.LogWarning("User {User} attempted to grant permissions to themselves ({Affected})", logonName, affectedUser);
            return SelfGrantRefusal;
        }

        // One directory session for the check - since kd-88 a warm one, lent with the ActiveDirectory module already
        // imported - and the forest's global catalog, opened and read off the caller's thread: the directory calls block.
        SelfGrantDirectory directory;
        try
        {
            directory = await Task.Run(() => SelfGrantDirectory.Open(SelfGrantSessions()));
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "The self-grant check for {Affected} could not open the on-premises directory - failing closed", affectedUser);
            return SelfGrantCheckIncompleteBecause("the on-premises directory could not be read");
        }

        using (directory)
        {
            // aud-a70 (7). A sign-in that carries a UPN claim and no SID is looked up by that UPN, and its empty answer means no
            // on-premises account - then no on-premises group is asked about - so the lookup runs under the directory-read
            // credential, as the grantee's does (aud-a69): had here, once per run, for such a sign-in only.
            var upnLookup = ClaimValue(actingUser, ClaimTypes.PrimarySid) is null && UpnClaim(actingUser) is not null
                ? await run.DirectoryReadCredentialAsync(DirectoryReadCredentialAsync)
                : default;
            var (account, exchangeIdentity, problem) = await Task.Run(() => EstablishOperator(directory, actingUser, accountRead, upnLookup));
            if (problem is not null)
                return SelfGrantCheckIncompleteBecause(problem);

            // Every grantee typed DOMAIN\name: its domain half is read against the forest's own domains before anything
            // is compared, because a half the forest does not resolve is what makes the directory drop the very
            // accounts the check has to examine.
            if (typed.Kind == GranteeNameKind.DomainQualified
                && await DomainHalfRefusalAsync(directory, account, affectedUser, typed, run) is { } byItsDomain)
            {
                return byItsDomain;
            }

            // aud-a28y. Exchange is asked who each side is - about the operator's UPN, never the logon name. A lookup that
            // could not run refuses, naming who could not be resolved; Exchange's own "no such recipient" is an answer,
            // and leaves the directory below to compare.
            var actorLookup = await LookUpRecipientAsync(exchangeIdentity!, "the self-grant check");
            var (actorAnswered, actor) = actorLookup;
            if (!actorAnswered)
                return actorLookup.Ambiguous is { } severalActors ? SelfGrantCheckIncompleteBecause(severalActors.Said) : SelfGrantCheckIncomplete(exchangeIdentity!);

            var granteeLookup = await LookUpRecipientAsync(affectedUser, "the self-grant check");
            var (granteeAnswered, grantee) = granteeLookup;
            if (!granteeAnswered)
                return granteeLookup.Ambiguous is { } severalGrantees ? SelfGrantCheckIncompleteBecause(severalGrantees.Said) : SelfGrantCheckIncomplete(affectedUser);

            if (actor is not null && grantee is not null && SameRecipient(actor, grantee))
            {
                _logger.LogWarning("User {User} attempted to grant permissions to themselves ({Affected}) - Exchange Online names both {Recipient}", exchangeIdentity, affectedUser, actor.PrimarySmtpAddress);
                return SelfGrantRefusal;
            }

            // The directory, on every path: on-premises Exchange resolves the grantee against it, and Exchange Online's
            // comparison cannot see a grantee it holds no recipient for.
            return await CompareInDirectoryAsync(directory, account, actor, exchangeIdentity!, affectedUser, grantee, run);
        }
    }

    /// <summary>
    /// The operator's directory account (null for a UPN-claim sign-in the forest holds none for), the identity Exchange is
    /// asked about, or why they could not be established.
    /// </summary>
    /// <remarks>
    /// The SID is the key: immutable and domain-qualified, never a name (OperatorEmailResolver's reasoning), searched across
    /// the forest through its catalog so an operator from any of its domains is found. Exactly one object is the operator;
    /// none or several is a question the check cannot answer, and refuses. The UPN claim, when a sign-in carries one, is the
    /// identity put to Exchange; otherwise the account's userPrincipalName - a Negotiate token carries no UPN claim, so today
    /// it is always the account's. A read that throws refuses. aud-a70 (7): a sign-in with a UPN claim and no SID is looked up
    /// by that UPN under the directory-read credential (<paramref name="upnLookup"/>), since none found there means no
    /// on-premises group is asked about; without the credential it refuses, naming why.
    /// </remarks>
    private (SelfGrantDirectoryObject? account, string? exchangeIdentity, string? problem) EstablishOperator(
        SelfGrantDirectory directory, ClaimsPrincipal actingUser, string? accountRead, (PSCredential? Credential, string? Problem) upnLookup)
    {
        // The name the click's check read, for the wording only; none is read from the principal.
        var name = accountRead;
        var who = string.IsNullOrWhiteSpace(name) ? "the signed-in operator" : $"the signed-in operator '{name}'";
        var upnClaim = UpnClaim(actingUser);
        var sid = ClaimValue(actingUser, ClaimTypes.PrimarySid);

        try
        {
            if (sid is not null)
            {
                if (!SelfServiceGroupService.IsSecurityIdentifier(sid))
                    return (null, null, $"{who} carries a malformed security identifier");

                var bySid = directory.FindBySid(sid);
                if (bySid.Count != 1)
                {
                    _logger.LogWarning("The self-grant check found {Count} directory objects for {Operator}'s security identifier - failing closed", bySid.Count, name);
                    return (null, null, $"the on-premises directory holds {Accounts(bySid.Count)} for {who}");
                }

                var exchangeIdentity = upnClaim ?? bySid[0].UserPrincipalName;
                return string.IsNullOrWhiteSpace(exchangeIdentity)
                    ? (null, null, $"{who} has no user principal name in the on-premises directory")
                    : (bySid[0], exchangeIdentity.Trim(), null);
            }

            if (upnClaim is not null)
            {
                // aud-a70 (7). An account the session's identity cannot see reads as none, and none clears every group.
                if (upnLookup.Credential is null)
                {
                    _logger.LogWarning("The self-grant check cannot look {Operator} up by their user principal name: {Problem} - failing closed", name, upnLookup.Problem);
                    return (null, null, $"{who} could not be looked up in the on-premises directory by their user principal name: {upnLookup.Problem}");
                }

                var byUpn = directory.FindByUserPrincipalName(upnClaim, upnLookup.Credential);
                if (byUpn.Count > 1)
                    return (null, null, $"the on-premises directory holds {Accounts(byUpn.Count)} for {who}");

                return (byUpn.Count == 1 ? byUpn[0] : null, upnClaim, null);
            }

            return (null, null, $"{who} carries neither a user principal name nor a security identifier");
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "The self-grant check could not read {Operator} from the on-premises directory - failing closed", name);
            return (null, null, "the on-premises directory could not be read");
        }
    }

    /// <summary>
    /// The refusal a grantee typed <c>DOMAIN\name</c> meets before anything is compared, whoever it names: null only when
    /// the forest's own domains, read at run time, hold the domain named - and the name is not the operator's own account
    /// there. The directory then compares the account of that domain.
    /// </summary>
    /// <remarks>
    /// The domain half is read by the one reading of it (<see cref="SelfGrantDirectory.DomainDnsRoot"/>), which the
    /// grantee lookup is handed again. A domain the forest does not hold - a spelling it does not match, an alias, a
    /// domain of another forest - refuses the grant (<see cref="GranteeDomainNotInTheForest"/>): the lookup would drop
    /// every account matched by the name half, the operator's own and a group holding them included, and nothing would
    /// be left to compare. A domain half that could not be read - no credential, a failed read, a name that answers as
    /// several domains - refuses the check as one that could not be completed. A domain that is the operator's own,
    /// under either of its names, with their account's own sAMAccountName as the name half, is a self-grant - told
    /// from their established account, not from the logon string.
    /// </remarks>
    private async Task<string?> DomainHalfRefusalAsync(SelfGrantDirectory directory, SelfGrantDirectoryObject? account,
        string affectedUser, GranteeName typed, SelfGrantRun run)
    {
        var (credential, credentialProblem) = await run.DirectoryReadCredentialAsync(DirectoryReadCredentialAsync);
        if (credential is null)
        {
            _logger.LogWarning("The self-grant check cannot read the domain of {Affected}: {Problem} - failing closed", affectedUser, credentialProblem);
            return SelfGrantCheckIncompleteBecause($"the on-premises directory could not resolve '{affectedUser}': {credentialProblem}");
        }

        string? dnsRoot;
        try
        {
            dnsRoot = await Task.Run(() => directory.DomainDnsRoot(typed.Domain, credential));
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "The self-grant check could not read the domain of {Affected} - failing closed", affectedUser);
            return SelfGrantCheckIncompleteBecause($"the on-premises directory could not resolve '{affectedUser}'");
        }

        if (dnsRoot is null)
        {
            _logger.LogWarning("The self-grant check refused {Affected}: the forest holds no domain named {Domain}", affectedUser, typed.Domain);
            return GranteeDomainNotInTheForest(affectedUser, typed.Domain);
        }

        var theirs = account is not null
            && string.Equals(typed.Name, account.SamAccountName, StringComparison.OrdinalIgnoreCase)
            && string.Equals(ProtectedPrincipalService.DomainDn(dnsRoot), ProtectedPrincipalService.DomainOf(account.DistinguishedName), StringComparison.OrdinalIgnoreCase);
        if (!theirs)
            return null;

        _logger.LogWarning("The operator attempted to grant permissions to themselves ({Affected}) - their own account, by its domain and account name", affectedUser);
        return SelfGrantRefusal;
    }

    /// <summary>
    /// The directory's half of the check, and Exchange's for a group only Exchange Online holds: null when nothing the
    /// grantee names is the operator or a group holding them; otherwise the refusal.
    /// </summary>
    /// <remarks>
    /// The grantee is searched under the identities Exchange accepts for one and under Exchange's canonical address for it,
    /// so what the typed string and Exchange's answer each name is compared. An object is the operator by objectGUID, or by
    /// primary address: the object that address belongs to is the mailbox the grant would land on. aud-a69: searched under
    /// the protected-principal directory-read credential, the one the membership is read under; a grantee Exchange does not
    /// name refuses when the directory holds nothing it names. aud-a70 (6): without that credential every grant refuses
    /// before any lookup - a person Exchange names as well as a group (owner ruling 2026-10-26).
    ///
    /// aud-a52. Whether a group holds the operator is the protected-group evaluator's question
    /// (<see cref="ProtectedGroupMembership.Evaluate"/>), asked once over every group concerned and read in this session
    /// under the protected-principal directory-read credential (<see cref="SelfGrantDirectory.GroupsUnder"/>, aud-a60) - once
    /// per run (<see cref="SelfGrantRun"/>, aud-a61): the operator's token - their own domain's groups, universal groups across
    /// the forest and their primary group, which no member link records - and, for what a token cannot carry (a domain-local
    /// group of another domain, a distribution group), the links themselves, read by name (kd-88). It reads
    /// nesting where aud-a43 read a direct member link only, and an answer it could not complete refuses. A group Exchange
    /// names that the directory does not hold is the directory's to answer when Exchange calls it synced - it was not found,
    /// so the check refuses - and Exchange's when it is cloud-only (<see cref="CompareInExchangeGroupAsync"/>), where aud-a43
    /// refused every such grant. An operator with no directory account cannot be a member of an on-premises group
    /// (Constitution, Protected Principals).
    /// </remarks>
    private async Task<string?> CompareInDirectoryAsync(SelfGrantDirectory directory, SelfGrantDirectoryObject? account, ResolvedRecipient? actor,
        string exchangeIdentity, string affectedUser, ResolvedRecipient? grantee, SelfGrantRun run)
    {
        // aud-a69. The grantee is looked up under the protected-principal directory-read credential, once per run, as the
        // membership below is read (aud-a60): an object the session's identity cannot see reads as no row, and no row lets
        // the grantee through. aud-a70 (6), owner ruling 2026-10-26: without the credential every grant is refused here,
        // before any lookup - a person Exchange names as well, whose lookup ran as the session's identity, so an object the
        // name also reaches in the directory and that identity cannot see went uncompared. A group Exchange names is refused
        // in the group refusal's words (aud-a60), every other grantee in the lookup's (aud-a69); each names the problem.
        var (credential, credentialProblem) = await run.DirectoryReadCredentialAsync(DirectoryReadCredentialAsync);
        if (credential is null)
        {
            if (grantee is not null && IsGroupRecipient(grantee))
            {
                _logger.LogWarning("The self-grant check cannot read whether {User} is a member of {Affected}, a group Exchange Online names: {Problem} - failing closed", exchangeIdentity, affectedUser, credentialProblem);
                return SelfGrantCheckIncompleteBecause($"whether you are a member of the group '{affectedUser}' could not be read: {credentialProblem}");
            }

            _logger.LogWarning("The self-grant check cannot look {Affected} up in the on-premises directory: {Problem} - failing closed", affectedUser, credentialProblem);
            return SelfGrantCheckIncompleteBecause($"the on-premises directory could not resolve '{affectedUser}': {credentialProblem}");
        }

        IReadOnlyList<SelfGrantDirectoryObject> named;
        try
        {
            named = await Task.Run(() => directory.FindNamedBy(affectedUser, grantee?.PrimarySmtpAddress, credential));
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "The self-grant check could not look {Affected} up in the on-premises directory - failing closed", affectedUser);
            return SelfGrantCheckIncompleteBecause($"the on-premises directory could not resolve '{affectedUser}'");
        }

        // aud-a69. Nothing anywhere: Exchange holds no recipient for the grantee and the directory, read under the credential,
        // nothing it names. That is not "not the operator" - a grantee that exists nowhere cannot be granted anyway, and one
        // the check cannot see must not pass.
        if (grantee is null && named.Count == 0)
        {
            _logger.LogWarning("The self-grant check found {Affected} neither in Exchange Online nor in the on-premises directory - failing closed", affectedUser);
            return SelfGrantCheckIncompleteBecause($"neither Exchange Online nor the on-premises directory holds '{affectedUser}', so whether it is you could not be checked")
                + ExchangeServiceBase.WellKnownSpellingHint(affectedUser, onPremises: null);
        }

        foreach (var candidate in named)
        {
            // An object the grantee resolved to that is a listed Windows principal - by its SID, however it was typed - is
            // refused whatever its membership answers: as the binding refuses it, saying what the name resolved to and how
            // to type the principal (whose grant this check then refuses by what it is).
            if (ExchangeServiceBase.WellKnownBySid(candidate.Sid) is { } resolvedPrincipal)
            {
                _logger.LogWarning("A grant to {Affected}, which resolved to the well-known principal {Principal}, was refused by Prevent Self-Grant", affectedUser, resolvedPrincipal.Name);
                return ExchangeServiceBase.WindowsPrincipalSelectedBy(affectedUser, candidate.Sid) is { } selected
                    ? $"Refused: {selected}. {ExchangeServiceBase.NothingWritten}"
                    : WellKnownSelfGrantRefusal(resolvedPrincipal);
            }

            if (IsTheOperator(candidate, account, actor))
            {
                _logger.LogWarning("User {User} attempted to grant permissions to themselves ({Affected}) - the on-premises directory names {Object}", exchangeIdentity, affectedUser, candidate.DistinguishedName);
                return SelfGrantRefusal;
            }
        }

        var groups = named.Where(candidate => candidate.IsGroup).Select(candidate => candidate.DistinguishedName).ToList();

        // sweep-c item 18: a synced group found inside a cloud-only grantee, by its DN, and the Exchange member it was found as -
        // so a refusal for it names the cloud group the operator granted and the groups between.
        var syncedInCloud = new Dictionary<string, ExchangeGroupMember>(StringComparer.OrdinalIgnoreCase);

        if (grantee is not null && IsGroupRecipient(grantee)
            && !named.Any(candidate => candidate.IsGroup && candidate.CarriesAddress(grantee.PrimarySmtpAddress)))
        {
            // Synced: its whole membership is the directory's, and the directory did not find it - nothing else can answer.
            if (grantee.ExistsOnPrem)
            {
                _logger.LogWarning("The self-grant check found no on-premises group for {Affected}, which Exchange Online names as a synced group - failing closed", affectedUser);
                return SelfGrantCheckIncompleteBecause($"'{affectedUser}' is a group the on-premises directory does not hold, so whether you are a member could not be checked");
            }

            // Cloud-only (aud-a52): Exchange holds its membership; the synced groups nested in it are the directory's to read.
            var (refusal, synced) = await CompareInExchangeGroupAsync(directory, account, actor, exchangeIdentity, affectedUser, grantee, run,
                credential);
            if (refusal is not null)
                return refusal;
            foreach (var (dn, member) in synced)
            {
                groups.Add(dn);
                syncedInCloud.TryAdd(dn, member);
            }
        }

        if (account is null || groups.Count == 0)
            return null;

        // aud-a60. Read under the protected-principal directory-read credential, never the session's identity: a link that
        // identity cannot see reads as no row, and no row is the evaluator's evidence. aud-a70 (6): had above - no grant gets
        // this far without it.

        // One evaluation for every group concerned: the operator and their primary group are read once, and an answer the
        // evaluator could not complete refuses unless a group already matched (aud-a52). Once per run for this operator and
        // these groups (aud-a61): later rows of a bulk file take its answer, or its failure.
        ProtectedGroupMembership.Result membership;
        try
        {
            var entries = groups.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            membership = await run.DirectoryMembershipAsync(account.DistinguishedName, entries,
                () => Task.Run(() => ProtectedGroupMembership.Evaluate(entries, account.DistinguishedName, directory.GroupsUnder(credential), _logger)));
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "The self-grant check could not read whether {User} is a member of a group {Affected} names - failing closed", exchangeIdentity, affectedUser);
            return SelfGrantCheckIncompleteBecause($"whether you are a member of the group '{affectedUser}' could not be read");
        }

        if (membership.Matches.Count > 0)
        {
            var refusal = await GroupMembershipRefusalAsync(directory, credential, account, affectedUser, membership.MatchedEntries[0],
                syncedInCloud, run);
            _logger.LogWarning("User {User} attempted to grant permissions to a group they are a member of ({Affected}, {Groups}): {Refusal}",
                exchangeIdentity, affectedUser, string.Join("; ", membership.MatchedEntries), refusal);
            return refusal;
        }

        if (membership.Incomplete)
        {
            directory.Fail(); // kd-88: a session whose answer was incomplete is not lent again
            _logger.LogWarning("The self-grant check could not read whether {User} is a member of every group {Affected} names - failing closed", exchangeIdentity, affectedUser);
            return SelfGrantCheckIncompleteBecause($"whether you are a member of the group '{affectedUser}' could not be read");
        }

        return null;
    }

    /// <summary>
    /// sweep-c item 18. The refusal for a grant to a group the operator was found in: the group by the name the operator will
    /// know, and the groups between - read from the membership links once per run (<see cref="SelfGrantRun.MembershipPathAsync"/>).
    /// </summary>
    /// <remarks>
    /// Explanation only: the evaluator has already found the match, so the grant is refused whatever this reads. A trace that
    /// throws or finds no path (a domain-local group of another domain holds the only link) still names the group, and says
    /// the path could not be read. A synced group found inside a cloud-only grantee (<paramref name="syncedInCloud"/>) is
    /// named as the cloud group the operator granted, the synced group and the cloud groups between them.
    /// </remarks>
    private async Task<string> GroupMembershipRefusalAsync(SelfGrantDirectory directory, PSCredential credential,
        SelfGrantDirectoryObject account, string affectedUser, string matchedDn, IReadOnlyDictionary<string, ExchangeGroupMember> syncedInCloud,
        SelfGrantRun run)
    {
        ProtectedGroupMembership.MembershipPath? path;
        try
        {
            path = await run.MembershipPathAsync(account.DistinguishedName, matchedDn,
                () => Task.Run(() => ProtectedGroupMembership.TracePath(account.DistinguishedName, matchedDn, directory.GroupsUnder(credential))));
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "The self-grant check could not read how {Account} is in {Group}; the refusal names the group without the path",
                account.DistinguishedName, matchedDn);
            path = null;
        }

        var through = path?.Through.Select(GroupManagementService.DisplayNameFromDn).ToList();
        if (syncedInCloud.TryGetValue(matchedDn, out var member))
        {
            // The synced group is one of the groups between: inside it the directory's path, outside it the cloud groups Exchange
            // read through, innermost first.
            through = through is null
                ? null
                : [.. through, GroupManagementService.DisplayNameFromDn(matchedDn), .. member.Via.Reverse()];
            return SelfGrantGroupRefusal(affectedUser, through, path?.ThroughPrimaryGroup == true);
        }

        return SelfGrantGroupRefusal(GroupManagementService.DisplayNameFromDn(matchedDn), through, path?.ThroughPrimaryGroup == true);
    }

    /// <summary>
    /// aud-a52. A group only Exchange Online holds, its members compared with the operator: a refusal; or none, with the DNs
    /// of the synced groups nested in it, which the directory answers for.
    /// </summary>
    /// <remarks>
    /// Its membership is Exchange's, so Exchange is asked - for the group's canonical address, through the identity resolver
    /// and the pool (<see cref="ExchangeGroupMembers"/> reads through the cloud groups nested in it, up to its bound, which
    /// refuses naming itself - aud-a61), once per run (<see cref="SelfGrantRun"/>). Its members are
    /// recipients, so the operator's own recipient is what is looked for: with none there is nothing to compare, and the
    /// check refuses. A read that cannot be made, or answers nothing, refuses; so does a member that cannot be told apart
    /// from the operator. A synced group among the members is not Exchange's to expand - the directory holds its whole
    /// membership, groups Exchange does not list included - so it is found there by its address and joins the evaluation;
    /// one the directory does not hold refuses. aud-a69: it is found under the directory-read credential the evaluation
    /// reads under (<paramref name="credential"/>) - which the caller has before it asks: without it every grant is refused
    /// there, before any lookup (aud-a70 (6)). aud-a72: a dynamic distribution group's members are the ones Exchange
    /// calculated. A check that could not be completed is never a cleared grant (aud-a28y).
    /// </remarks>
    private async Task<(string? Refusal, IReadOnlyList<(string Dn, ExchangeGroupMember Member)> SyncedGroups)> CompareInExchangeGroupAsync(SelfGrantDirectory directory,
        SelfGrantDirectoryObject? account, ResolvedRecipient? actor, string exchangeIdentity, string affectedUser, ResolvedRecipient group,
        SelfGrantRun run, PSCredential credential)
    {
        var unread = SelfGrantCheckIncompleteBecause($"whether you are a member of the group '{affectedUser}' could not be read");
        if (actor is null)
        {
            _logger.LogWarning("The self-grant check cannot compare {User} with the members of {Affected}, a group only Exchange Online holds: it holds no recipient for them - failing closed", exchangeIdentity, affectedUser);
            return (SelfGrantCheckIncompleteBecause($"Exchange Online holds no recipient for you, so whether you are a member of the group '{affectedUser}' could not be checked"), []);
        }

        // Once per run for this operator and this group (aud-a61): later rows of a bulk file take the members read, or the
        // failure, the first row got.
        IReadOnlyList<ExchangeGroupMember>? members;
        try
        {
            members = await run.ExchangeMembersAsync(exchangeIdentity, group.PrimarySmtpAddress, async () =>
            {
                using var scope = _scopeFactory.CreateScope();
                var resolver = scope.ServiceProvider.GetService<IIdentityResolver>()
                    ?? throw new InvalidOperationException("no identity resolver is registered");
                return await resolver.ReadGroupMembersAsync(group.PrimarySmtpAddress);
            });
        }
        catch (ExchangeGroupNestingBoundException ex)
        {
            // A read cut off at the bound is no answer; the refusal names the bound, so it is not read as an outage (aud-a61).
            _logger.LogWarning(ex, "The self-grant check stopped reading the members of {Affected}: more than {Bound} nested groups - failing closed", affectedUser, ex.Bound);
            return (SelfGrantCheckIncompleteBecause($"the group '{affectedUser}' holds more than {ex.Bound} nested groups, more than the check reads"), []);
        }
        catch (ExchangeDynamicGroupEmptyException ex)
        {
            // aud-a70 (11). No member is no answer for a dynamic group (aud-a72); the refusal says which group and why, so the
            // operator can tell it from an outage - and it is still a refusal, never "not a member".
            _logger.LogWarning(ex, "The self-grant check found no calculated member of the dynamic distribution group {Group} in {Affected} - failing closed", ex.Group, affectedUser);
            return (SelfGrantCheckIncompleteBecause(DynamicGroupReadEmpty(ex.Group, affectedUser)), []);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "The self-grant check could not read the members of {Affected} from Exchange Online - failing closed", affectedUser);
            return (unread, []);
        }

        if (members is null)
        {
            _logger.LogWarning("Exchange Online gave no answer for the members of {Affected} - failing closed", affectedUser);
            return (unread, []);
        }

        // A group among the members is not the operator: a cloud one's own members are already in the list, a synced one is
        // read in the directory below. A match anywhere refuses as a self-grant before a member that cannot be compared
        // refuses as incomplete - both refuse, and the self-grant is the more exact answer.
        var people = members.Where(member => !member.IsGroup).ToList();
        if (people.FirstOrDefault(member => IsTheOperatorsRecipient(member, account, actor)) is { } self)
        {
            // sweep-c item 18: named as the group granted and the cloud groups Exchange read through to reach them, innermost first.
            var refusal = SelfGrantGroupRefusal(affectedUser, [.. self.Via.Reverse()], throughPrimaryGroup: false);
            _logger.LogWarning("User {User} attempted to grant permissions to a group they are a member of ({Affected}) - Exchange Online names them among its members: {Refusal}", exchangeIdentity, affectedUser, refusal);
            return (refusal, []);
        }

        if (people.Any(member => !CanBeCompared(member, actor)))
        {
            _logger.LogWarning("Exchange Online names a member of {Affected} that cannot be compared with {User} - failing closed", affectedUser, exchangeIdentity);
            return (unread, []);
        }

        // No directory account: no on-premises group can hold the operator, so there is nothing to look up.
        if (account is null)
            return (null, []);

        var synced = new List<(string Dn, ExchangeGroupMember Member)>();
        foreach (var nested in members.Where(member => member.IsGroup && member.IsDirSynced == true))
        {
            // aud-a69. Found under the credential the evaluation reads under, so what it reads is what was found - never looked
            // up as the session.

            var address = nested.PrimarySmtpAddress;
            IReadOnlyList<SelfGrantDirectoryObject> held;
            try
            {
                held = address is null
                    ? []
                    : (await Task.Run(() => directory.FindNamedBy(address, address, credential)))
                        .Where(candidate => candidate.IsGroup && candidate.CarriesAddress(address))
                        .ToList();
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "The self-grant check could not look up {Nested}, a synced group in {Affected}, in the on-premises directory - failing closed", address, affectedUser);
                return (unread, []);
            }

            if (held.Count == 0)
            {
                _logger.LogWarning("The self-grant check found no on-premises group for {Nested}, a synced group in {Affected} - failing closed", address ?? "(no address)", affectedUser);
                return (unread, []);
            }

            synced.AddRange(held.Select(candidate => (candidate.DistinguishedName, nested)));
        }

        return (null, synced);
    }

    /// <summary>
    /// The operator's recipient among a group's members: a shared non-blank object id, or the primary address of their
    /// Exchange recipient or of their directory account - <see cref="SameRecipient"/>'s rule and <see cref="IsTheOperator"/>'s.
    /// </summary>
    private static bool IsTheOperatorsRecipient(ExchangeGroupMember member, SelfGrantDirectoryObject? account, ResolvedRecipient actor)
    {
        if (!string.IsNullOrWhiteSpace(member.ExternalDirectoryObjectId) && !string.IsNullOrWhiteSpace(actor.ExternalDirectoryObjectId)
            && string.Equals(member.ExternalDirectoryObjectId, actor.ExternalDirectoryObjectId, StringComparison.OrdinalIgnoreCase))
            return true;

        var address = member.PrimarySmtpAddress;
        if (string.IsNullOrWhiteSpace(address))
            return false;

        return string.Equals(address, actor.PrimarySmtpAddress, StringComparison.OrdinalIgnoreCase)
            || (account?.PrimarySmtpAddress is { } own && string.Equals(address, own, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>
    /// Whether a member can be told apart from the operator: it has an address, which every recipient's primary address is
    /// compared by, or an object id with one on the operator's recipient to compare it with.
    /// </summary>
    private static bool CanBeCompared(ExchangeGroupMember member, ResolvedRecipient actor) =>
        !string.IsNullOrWhiteSpace(member.PrimarySmtpAddress)
        || (!string.IsNullOrWhiteSpace(member.ExternalDirectoryObjectId) && !string.IsNullOrWhiteSpace(actor.ExternalDirectoryObjectId));

    /// <summary>
    /// The operator's own account, or an object carrying the primary address of their account or of their Exchange recipient.
    /// </summary>
    private static bool IsTheOperator(SelfGrantDirectoryObject candidate, SelfGrantDirectoryObject? account, ResolvedRecipient? actor)
    {
        if (account is not null && candidate.ObjectGuid == account.ObjectGuid)
            return true;

        var address = candidate.PrimarySmtpAddress;
        if (string.IsNullOrWhiteSpace(address))
            return false;

        return (account?.PrimarySmtpAddress is { } own && string.Equals(address, own, StringComparison.OrdinalIgnoreCase))
            || (actor is not null && string.Equals(address, actor.PrimarySmtpAddress, StringComparison.OrdinalIgnoreCase));
    }

    // aud-a60. By either kind Exchange gave: a Microsoft 365 group's RecipientType is UserMailbox, and only its
    // RecipientTypeDetails (GroupMailbox) says it is a group.
    private static bool IsGroupRecipient(ResolvedRecipient recipient) =>
        recipient.IsGroup;

    /// <summary>
    /// aud-a70 (11). Why a grant to <paramref name="affectedUser"/> could not be checked when Exchange Online reports no member of
    /// the dynamic distribution group <paramref name="group"/> - the grantee itself or a group nested in it.
    /// </summary>
    internal static string DynamicGroupReadEmpty(string group, string affectedUser) =>
        $"Exchange Online reports no member of the dynamic distribution group '{group}', and an empty membership cannot be told from one it has not calculated yet, so whether you are a member of '{affectedUser}' could not be checked";

    /// <summary>The credential's problem when its setting cannot be read (aud-a60).</summary>
    internal const string DirectoryReadCredentialUnreadable =
        "the protected-principal directory-read credential's setting could not be read";

    /// <summary>The credential's problem when no Secret ID is configured for it (aud-a60).</summary>
    internal const string DirectoryReadCredentialNotConfigured =
        "the protected-principal directory-read credential is not configured (Admin Settings, Protected principals)";

    /// <summary>The credential's problem when the secret store gave no usable secret for it (aud-a60).</summary>
    internal const string DirectoryReadCredentialNotRetrieved =
        "the protected-principal directory-read credential could not be retrieved";

    /// <summary>
    /// The credential the self-grant check reads group membership under, or why it cannot be had (aud-a60): the
    /// protected-principal directory-read credential, by the Secret ID the protected-principal check reads it by. aud-a69:
    /// the grantee is looked up under it too, and aud-a70 (6): without it every grant is refused.
    /// </summary>
    /// <remarks>
    /// The setting is probed first: a store that cannot be read refuses rather than letting the Secret ID's read fall back to
    /// appsettings in its place. No Secret ID, a secret the store does not give, a blank account or a fetch that throws each
    /// refuse - a fetch that answers with a cancellation too: no operator's cancel reaches this fetch, which is handed no
    /// token, so it is a fetch that failed. ModuleCredentialService is not asked: it reads a module's DelineaSecretId, which
    /// for the permission modules is the on-premises Exchange write credential.
    /// </remarks>
    private async Task<(PSCredential? Credential, string? Problem)> DirectoryReadCredentialAsync()
    {
        if (!_protectedPrincipalService.TryGetDirectoryReadSecret(out _))
        {
            _logger.LogError("The self-grant check cannot read the protected-principal directory-read credential's setting - every grant is refused until it can be. {Store}",
                SettingsStoreText.ServiceModuleConfig(ProtectedPrincipalService.ProtectedPrincipalsModuleKey));
            return (null, DirectoryReadCredentialUnreadable);
        }

        var secretId = _protectedPrincipalService.GetDirectoryReadSecretId();
        if (secretId is null)
            return (null, DirectoryReadCredentialNotConfigured);

        (string username, string password, string domain)? secret;
        try
        {
            // kd-88: the operation's one fetch - in a single change the protected-principal check's reads share it.
            secret = await DirectoryReadOperation.DirectoryReadSecretAsync(secretId.Value, DirectoryReadSecretFetch ?? FetchDirectoryReadSecretAsync);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "The protected-principal directory-read credential could not be retrieved for the self-grant check");
            return (null, DirectoryReadCredentialNotRetrieved);
        }

        if (secret is not { } found || string.IsNullOrWhiteSpace(found.username) || string.IsNullOrEmpty(found.password))
            return (null, DirectoryReadCredentialNotRetrieved);

        return (VaultCredential.ToPSCredential(found.username, found.password, found.domain), null);
    }

    /// <summary>The directory-read secret for <paramref name="secretId"/>, from the secret store (aud-a60).</summary>
    private async Task<(string username, string password, string domain)?> FetchDirectoryReadSecretAsync(int secretId)
    {
        using var scope = _scopeFactory.CreateScope();
        var store = scope.ServiceProvider.GetService<DelineaService>()
            ?? throw new InvalidOperationException("no secret store is registered");
        return await store.GetCredentialsBySecretIdAsync(secretId);
    }

    // The sign-in's UPN claim, as EstablishOperator reads it: the UPN claim type, else preferred_username.
    private static string? UpnClaim(ClaimsPrincipal principal) =>
        ClaimValue(principal, ClaimTypes.Upn) ?? ClaimValue(principal, "preferred_username");

    // A claim's value, trimmed; null when the principal carries none or a blank one.
    private static string? ClaimValue(ClaimsPrincipal principal, string type)
    {
        var value = principal.FindFirst(type)?.Value?.Trim();
        return string.IsNullOrEmpty(value) ? null : value;
    }

    // "no account", or how many, for a refusal's reason.
    private static string Accounts(int count) => count == 0 ? "no account" : $"{count} accounts";

    /// <summary>The refusal when the self-grant check could not put <paramref name="identity"/> to Exchange (aud-a28y).</summary>
    internal static string SelfGrantCheckIncomplete(string identity) =>
        SelfGrantCheckIncompleteBecause($"Exchange Online could not resolve '{identity}'");

    /// <summary>The refusal of a grant to a well-known principal while Prevent Self-Grant is on: it says why.</summary>
    internal static string WellKnownSelfGrantRefusal(ExchangeServiceBase.WellKnownPrincipal principal) =>
        $"Access denied: '{principal.Name}' is a well-known principal that stands for {principal.StandsFor}, so a right granted "
        + "to it can be granted to you through it, and Prevent Self-Grant refuses it; nothing was written.";

    /// <summary>The refusal when the self-grant check could not be completed, for <paramref name="reason"/> (aud-a43).</summary>
    internal static string SelfGrantCheckIncompleteBecause(string reason) =>
        $"Access denied: The self-grant check could not be completed: {reason}; nothing was written. Contact your administrator.";

    /// <summary>
    /// One recipient: a shared directory object id, or the same primary SMTP address - Exchange's own name for the
    /// recipient, unique in the tenant, which answers when an object id is missing. Two blank ids are no id, not a shared one.
    /// </summary>
    private static bool SameRecipient(ResolvedRecipient a, ResolvedRecipient b) =>
        (!string.IsNullOrWhiteSpace(a.ExternalDirectoryObjectId)
            && string.Equals(a.ExternalDirectoryObjectId, b.ExternalDirectoryObjectId, StringComparison.OrdinalIgnoreCase))
        || string.Equals(a.PrimarySmtpAddress, b.PrimarySmtpAddress, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Whether the logon name and the grantee are one identity as strings, for the refusal made before any read:
    /// <see cref="IdentitiesMatch"/>, except for a grantee typed <c>DOMAIN\name</c>. That match compares the name half
    /// alone, and an account of the same name in another domain is not the operator - so such a grantee is the logon
    /// name's only when the logon name carries the same domain. Every other <c>DOMAIN\name</c>, whatever its name half,
    /// has its domain half read against the forest's own domains before anything else is compared
    /// (<see cref="DomainHalfRefusalAsync"/>), and only a domain the forest holds goes on to the directory, which takes
    /// the account of that domain alone (<see cref="SelfGrantDirectory.FindNamedBy"/>) - the object a write is bound to.
    /// Both strings are read by the one reading of a name (<see cref="SelfGrantDirectory.ReadName"/>).
    /// </summary>
    internal static bool LogonNameIsTheGrantee(string logonName, string grantee)
    {
        if (!IdentitiesMatch(logonName, grantee))
            return false;
        if (SelfGrantDirectory.DomainQualified(grantee) is not { } typed)
            return true;

        return SelfGrantDirectory.DomainQualified(logonName) is { } own
            && string.Equals(own.Domain, typed.Domain, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// The refusal of a grant to a grantee typed <c>DOMAIN\name</c> under a domain the forest does not hold: a spelling
    /// it does not match, an alias, a domain of another forest. The checks can examine only an account or a group of
    /// this forest, so nothing under that name can be shown not to be the operator, or a group that holds them.
    /// </summary>
    internal static string GranteeDomainNotInTheForest(string grantee, string domain) =>
        $"Access denied: '{Shown(grantee)}' is not an account of this forest: the forest holds no domain named '{Shown(domain)}', "
        + "and a grant can be made only to an account or group the checks can examine. Nothing was written. "
        + "Name the grantee by an address, or by a domain of this forest.";

    /// <summary>
    /// The refusal of a grantee whose backslash separates no well-formed domain and name
    /// (<see cref="GranteeNameKind.Malformed"/>): nothing is asked about it and nothing is written.
    /// </summary>
    internal static string MalformedGrantee(string grantee) =>
        $"Access denied: '{Shown(grantee)}' is not a well-formed DOMAIN\\name: a domain and a name, with no white space beside the backslash "
        + "and no control characters. Nothing was written.";

    /// <summary>A typed string as a message shows it: trimmed, a control character as a question mark.</summary>
    internal static string Shown(string? typed) =>
        new((typed ?? "").Trim().Select(c => char.IsControl(c) ? '?' : c).ToArray());

    public static bool IdentitiesMatch(string identity1, string identity2)
    {
        var names1 = GetNormalizedNames(identity1);
        var names2 = GetNormalizedNames(identity2);
        return names1.Overlaps(names2);
    }

    private static HashSet<string> GetNormalizedNames(string identity)
    {
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var username = ExtractUsername(identity);
        names.Add(username);
        names.Add(username.Replace(".", ""));
        if (identity.Contains('@'))
            names.Add(identity.Trim().ToLowerInvariant());
        return names;
    }

    private bool CacheIsFresh()
        => _initialized
            && !_changeWatcher.HasChangedSince(_loadedToken)
            && UtcNow() - _lastRefresh < (_initFailed ? FailedLoadRetry : CacheLifetime);

    private async Task EnsureInitializedAsync()
    {
        if (CacheIsFresh()) return;

        await _initLock.WaitAsync();
        // Token BEFORE the load (scd-2): a write racing the reads below moves the stored token
        // past this value and is caught on the next check. Recorded on every exit path that
        // stamps _lastRefresh, including the fail-closed ones, so a fix saved by the other
        // instance is picked up without a recycle.
        var token = ConfigChangeWatcher.Unknown;
        try
        {
            if (CacheIsFresh()) return;

            token = _changeWatcher.CurrentToken();

            // aud-a28s. One read is both the corruption probe and the list. A presence read and a
            // probe followed by a second, fail-open read of the list let a failure after the probe
            // read as "no protected users", and every listed mailbox could be written for the cache
            // lifetime. No presence read either: a module never configured has no rows and reads as
            // an empty list, and rows that cannot be read are refused whether or not the module was
            // ever configured.
            if (!TryGetConfiguredExclusions(out var exclusions))
            {
                _excludedUsers = ImmutableHashSet<string>.Empty.WithComparer(StringComparer.OrdinalIgnoreCase);
                _excludedObjectIds = ImmutableHashSet<string>.Empty.WithComparer(StringComparer.OrdinalIgnoreCase);
                _initFailed = true;
                _initFailure = null;
                _initialized = true;
                _lastRefresh = UtcNow();
                _loadedToken = token;
                // There is no file to fix: the rows and their fix, in the admin pages' words without their reload clause - no
                // page is involved in a service's log line (aud-a26q, aud-a26t).
                _logger.LogError("The protected-user list cannot be loaded - every protected-target operation is refused; the load is retried after {Retry}. {Store}",
                    FailedLoadRetry, SettingsStoreText.ServiceModuleConfig("MailboxPermissions"));
                return;
            }

            var configuredExclusions = exclusions
                .Select(e => e.Trim())
                .Where(e => !string.IsNullOrWhiteSpace(e))
                .ToList();
            _logger.LogInformation("Initializing permission validator with {Count} configured exclusions", configuredExclusions.Count);

            var newExcluded = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            foreach (var entry in configuredExclusions)
            {
                newExcluded.Add(entry);

                var members = await TryExpandGroupAsync(entry);
                foreach (var member in members)
                {
                    newExcluded.Add(member);
                    _logger.LogDebug("Excluded (from group {Group}): {Member}", entry, member);
                }
            }

            // aud-a2b hole 1. Each configured entry is resolved through Exchange so a SECONDARY
            // address of an excluded mailbox can be recognised later by its canonical address and
            // object id. This used to run through a lookup that swallowed every failure, and a
            // load that obtained nothing was accepted as complete - the target check then fell
            // back to comparing strings, and an alias passed for up to the cache lifetime.
            //
            // ResolveRecipientAsync throws when Exchange could not answer, and that throw is NOT
            // caught here: it reaches the catch below, which fails the whole load closed. Null is
            // Exchange affirmatively having no such recipient, which leaves the entry a literal.
            // Group members are not each sent to Exchange: the expansion already returned their
            // primary addresses, which is what the target check compares.
            var newObjectIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (configuredExclusions.Count > 0)
            {
                using var scope = _scopeFactory.CreateScope();
                var resolver = scope.ServiceProvider.GetService<IIdentityResolver>()
                    ?? throw new InvalidOperationException(
                        "No identity resolver is registered, so excluded users cannot be resolved.");

                foreach (var entry in configuredExclusions)
                {
                    var recipient = await resolver.ResolveRecipientAsync(entry);
                    if (recipient is null)
                        continue;

                    newExcluded.Add(recipient.PrimarySmtpAddress);
                    if (!string.IsNullOrWhiteSpace(recipient.ExternalDirectoryObjectId))
                        newObjectIds.Add(recipient.ExternalDirectoryObjectId);
                }
            }

            _excludedUsers = newExcluded.ToImmutableHashSet(StringComparer.OrdinalIgnoreCase);
            _excludedObjectIds = newObjectIds.ToImmutableHashSet(StringComparer.OrdinalIgnoreCase);
            _initFailed = false;
            _initFailure = null;
            _initialized = true;
            _lastRefresh = UtcNow();
            _loadedToken = token;
            _logger.LogInformation("Permission validator initialized with {Total} total excluded identities", _excludedUsers.Count);
        }
        catch (Exception ex)
        {
            _excludedUsers = ImmutableHashSet<string>.Empty.WithComparer(StringComparer.OrdinalIgnoreCase);
            _excludedObjectIds = ImmutableHashSet<string>.Empty.WithComparer(StringComparer.OrdinalIgnoreCase);
            _initFailed = true;
            _initialized = true;
            _lastRefresh = UtcNow();
            _loadedToken = token;

            // One entry that names more than one recipient still fails the whole list closed - taking either would be a
            // guess - but it is said as that, naming the entry, so it can be corrected.
            if (ex is AmbiguousRecipientException several)
            {
                _initFailure = $"the protected-user entry {several.Said}, and an entry has to name exactly one";
                _logger.LogError(ex, "The protected-user entry '{Entry}' matches {Count} recipients in Exchange Online, and an entry has to name exactly one - "
                    + "the protected-user list cannot be loaded, so operations on protected targets are blocked until the entry is corrected or removed; the load is retried after {Retry}.",
                    several.Identity, several.Count, FailedLoadRetry);
            }
            else
            {
                _initFailure = null;
                _logger.LogError(ex, "Failed to initialize permission validator - operations on protected targets are blocked; the load is retried after {Retry}.", FailedLoadRetry);
            }
        }
        finally
        {
            _initLock.Release();
        }
    }

    private async Task<List<string>> TryExpandGroupAsync(string identity)
    {
        var members = new List<string>();

        // aud-a28t. A config that cannot be read is not one that says "not configured": taking it for that kept a
        // protected group as a bare name, every member unprotected for the cache lifetime, while the resolver's later
        // read of the same config answered. The throw fails the whole load closed instead (EnsureInitializedAsync's
        // catch), retried after FailedLoadRetry. Exchange Online read as not configured still keeps the entry a literal.
        if (!_exoPool.TryGetIsConfigured(out var exchangeConfigured))
            throw new InvalidOperationException(
                $"Exchange Online's module enablement or its module_config rows could not be read, so the excluded entry '{identity}' cannot be expanded into its members.");

        if (!exchangeConfigured)
        {
            _logger.LogWarning("Exchange Online not configured - group '{Identity}' kept as literal match only; group members are not individually protected", identity);
            return members;
        }

        // Read-only (Get-Recipient + Get-DistributionGroupMember): retry-eligible. The pool helper
        // owns borrow/return/discard and the one-shot retry on a dead session; on a NON-connection
        // throw it discards (this delegate uses raw ps.Invoke() and can't guarantee a clean
        // pipeline, matching the prior manual Discard). The "couldn't be found = keep as literal
        // match" rule stays here as a normal (non-connection) success.
        return await _exoPool.RunWithRetryAsync(pooled => Task.Run(() =>
        {
            var found = new List<string>();
            var ps = pooled.PowerShell;

            ps.AddCommand("Get-Recipient")
              .AddParameter("Identity", identity)
              .AddParameter("ErrorAction", "Stop");

            Collection<PSObject> recipients;
            try
            {
                recipients = ps.Invoke();
                if (ps.HadErrors)
                {
                    var errMsg = ps.Streams.Error.FirstOrDefault()?.Exception?.Message ?? "Unknown EXO error";
                    ps.Streams.Error.Clear();
                    ps.Commands.Clear();
                    throw new InvalidOperationException($"EXO error resolving '{identity}': {errMsg}");
                }
                ps.Commands.Clear();
            }
            catch (Exception ex) when (ex.Message.Contains("couldn't be found"))
            {
                ps.Commands.Clear();
                _logger.LogInformation("Excluded entry '{Identity}' not found in EXO - kept as literal match", identity);
                return new PooledOutcome<List<string>>(found, false);
            }

            if (recipients.Count == 0)
                return new PooledOutcome<List<string>>(found, false);

            var recipient = recipients[0];
            var recipientType = recipient.Properties["RecipientTypeDetails"]?.Value?.ToString();

            if (recipientType?.Contains("Group", StringComparison.OrdinalIgnoreCase) == true)
            {
                _logger.LogInformation("Expanding group: {Group} (type: {Type})", identity, recipientType);

                ps.AddCommand("Get-DistributionGroupMember")
                  .AddParameter("Identity", identity)
                  .AddParameter("ResultSize", "Unlimited")
                  .AddParameter("ErrorAction", "Stop");

                var groupMembers = ps.Invoke();
                if (ps.HadErrors)
                {
                    var errMsg = ps.Streams.Error.FirstOrDefault()?.Exception?.Message ?? "Unknown EXO error";
                    ps.Streams.Error.Clear();
                    ps.Commands.Clear();
                    throw new InvalidOperationException($"EXO error expanding group '{identity}': {errMsg}");
                }
                ps.Commands.Clear();

                foreach (var member in groupMembers)
                {
                    var email = member.Properties["PrimarySmtpAddress"]?.Value?.ToString();
                    var upn = member.Properties["UserPrincipalName"]?.Value?.ToString();
                    var sam = member.Properties["SamAccountName"]?.Value?.ToString();

                    if (!string.IsNullOrWhiteSpace(email)) found.Add(email);
                    if (!string.IsNullOrWhiteSpace(upn) && upn != email) found.Add(upn);
                    if (!string.IsNullOrWhiteSpace(sam)) found.Add(sam);
                }

                _logger.LogInformation("Expanded group {Group} to {Count} members", identity, found.Count);
            }

            return new PooledOutcome<List<string>>(found, false);
        }), allowRetry: true, PoolFailurePolicy.Discard);
    }

    // The name an identity is compared by as a string: the name half of DOMAIN\name - read by the one reading of a
    // name, so this comparison and the directory's take the same halves - or what stands before the '@' of an address.
    private static string ExtractUsername(string identity)
    {
        var read = SelfGrantDirectory.ReadName(identity);
        if (read.Kind != GranteeNameKind.Plain)
            return read.Name.Trim();
        return read.Name.Contains('@') ? read.Name.Split('@')[0] : read.Name;
    }
}
