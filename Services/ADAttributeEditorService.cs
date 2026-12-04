using System.Management.Automation;
using System.Management.Automation.Runspaces;
using System.Text.Json;
using System.Text.RegularExpressions;
using ExchangeAdminWeb.Services.Storage;

namespace ExchangeAdminWeb.Services;

public sealed record EditableAttribute(
    string Name,
    string Label,
    string Type,
    string[]? Choices,
    bool Required,
    bool AllowClear,
    int? MaxLength,
    string? Pattern,
    int Level = 1);

// ReadOnlyAttributes (aud-a26u): each allowlisted attribute the editor will not write for this object - it holds several
// values, or a binary value - by name, with the reason the page shows in place of its input. The save refuses such an
// attribute as well; this is what lets the page say so before anyone types. Null from every lookup that failed.
public sealed record AttributeLookupResult(
    bool Success,
    string? Error,
    ResolvedDirectoryPrincipal? Principal,
    string? SourceOfAuthority,
    bool IsReadOnly,
    string? ReadOnlyReason,
    Dictionary<string, string?>? CurrentValues,
    IReadOnlyDictionary<string, string>? ReadOnlyAttributes = null);

public sealed record AttributeChange(string Name, string Label, string? OldValue, string? NewValue);

public sealed record AttributeLegendEntry(string Description, string? Note = null, string? Source = null);

/// <param name="RecheckRefusal">
/// Set when the save was refused by the authorization re-check asked immediately before the write: the object had
/// been re-read and nothing was sent.
/// </param>
/// <param name="ServicedNote">
/// Who was authorised to service a protected account, for a save that went on under that grant: the note of the
/// ask that let its write go - whatever became of the write - or, where it found nothing to change, of its first
/// check. Null for an account that is not protected, and for a save that was refused or ended before it wrote.
/// </param>
/// <param name="RefusedAt">
/// The step a save was refused at on the directory side before anything was sent - no controller to pin, or no usable
/// re-read on it - for a caller that records the refusal again (the undo); null otherwise.
/// </param>
/// <param name="OutcomeUnknown">
/// The write was sent, reported an error, and could not be read back: whether it landed is not known.
/// </param>
/// <param name="ConfirmedAfterError">
/// For a save that succeeded although its write reported an error: the sentence saying the read-back confirmed it.
/// </param>
public sealed record AttributeSaveResult(
    bool Success,
    string? Error,
    List<AttributeChange>? AppliedChanges,
    WriteRefusal? RecheckRefusal = null,
    string? ServicedNote = null,
    IReadOnlyList<string>? ConfirmedNames = null,
    string? RefusedAt = null,
    bool OutcomeUnknown = false,
    string? ConfirmedAfterError = null)
{
    /// <summary>The save was refused by the authorization re-check asked immediately before the write.</summary>
    public bool ReauthorizationRefused => RecheckRefusal is not null;
}

/// <summary>
/// How one allowlist save from the Module Configuration page ended (aud-a28f). Whatever it says, the
/// attempt has already been audited.
/// </summary>
/// <param name="Success">The allowlist was written.</param>
/// <param name="Error">What to show the admin when it was not.</param>
/// <param name="StoreCorrupt">
/// The refusal was a corrupt store. The page needs to know, not just to say so: it shows the corrupt
/// banner and disables the table, because any save from it would replace what the store holds.
/// </param>
/// <param name="Version">After a save that went through, the version the allowlist now has (aud-a28i).</param>
public sealed record AllowlistSaveResult(bool Success, string? Error, bool StoreCorrupt = false, string? Version = null);

/// <summary>
/// The allowlist as the Module Configuration page loads it for editing (aud-a28i).
/// </summary>
/// <param name="Attributes">The validated list; null when the store is corrupt.</param>
/// <param name="Version">What a save from this load is checked against: the stored rows' own content.</param>
public sealed record AllowlistForEditing(List<EditableAttribute>? Attributes, string Version);

/// <summary>
/// One field of a kept allowlist row that a save changed, as the settings-change record lists it
/// (aud-a28f). Values are text - a flag as true/false, a number in invariant digits - and null for
/// none, so every field reads the same way in the Admin Event Log.
/// </summary>
internal sealed record AllowlistFieldChange(string Attribute, string Field, string? Old, string? New);

/// <summary>
/// Marks a save as the reversal of an earlier attribute edit (aud-a26, aud-a26b).
/// </summary>
/// <remarks>
/// Passed to <see cref="ADAttributeEditorService.SaveAsync"/>, it makes the save announce itself
/// as <see cref="NoticeAction"/> - naming what was reverted and the operation it reverses -
/// instead of as another <c>ADAttributeEditor_Update</c>, so a change and its retraction can be
/// paired by eye in the mailbox. <see cref="NoticeDetails"/> is the one place that notice's rows
/// are built: SaveAsync uses it for every result it returns, and the undo service for an
/// exception SaveAsync never returns.
/// </remarks>
/// <param name="Target">The target as the original audit record names it.</param>
/// <param name="RevertedAttributes">The attributes being put back.</param>
/// <param name="OriginalOperationId">The operation being reversed, when the record carries it.</param>
public sealed record AttributeEditReversal(string Target, string[] RevertedAttributes, string? OriginalOperationId)
{
    public const string NoticeAction = "ADAttributeEditor_Undo";

    /// <param name="success">Whether the reversal was written and confirmed.</param>
    /// <param name="error">Why it was not, when it was not.</param>
    /// <param name="confirmedReverted">
    /// The attributes read back as put back. Not given, a successful reversal put back every attribute it was asked to,
    /// and one that was not successful put back none.
    /// </param>
    public Dictionary<string, string> NoticeDetails(bool success, string? error, IReadOnlyCollection<string>? confirmedReverted = null)
    {
        // "Reverted" names only what was confirmed put back: an undo refused before its write, or one whose write
        // failed, reverted nothing that anyone knows of, and the attributes it was asked to put back are "Requested".
        var reverted = confirmedReverted ?? (success ? RevertedAttributes : []);
        var details = new Dictionary<string, string> { ["Target"] = Target };
        if (!success)
            details["Requested"] = string.Join(", ", RevertedAttributes);
        details["Reverted"] = reverted.Count > 0 ? string.Join(", ", reverted) : "None - no attribute was confirmed put back";
        // A failed undo whose read-back confirmed some of what it put back names the rest, which is what needs attention.
        if (!success && reverted.Count > 0)
        {
            details["Not confirmed"] = string.Join(", ",
                RevertedAttributes.Where(name => !reverted.Contains(name, StringComparer.OrdinalIgnoreCase)));
        }
        details["Original operation"] = OriginalOperationId ?? "(unknown)";

        if (!success)
            details["Error"] = error ?? "Unknown";

        return details;
    }
}

public class ADAttributeEditorService
{
    private readonly ModuleCredentialService _moduleCredentials;
    private readonly ProtectedPrincipalService _protectedPrincipalService;
    private readonly ProtectedPrincipalServicerService _servicers;

    /// <summary>Module id for the servicer grant. Must match the catalog descriptor.</summary>
    private const string ServicerModuleId = "ADAttributeEditor";
    private readonly OperationTraceService _operationTrace;
    private readonly AuditService _audit;
    private readonly EmailService _email;
    private readonly ModuleConfigService _moduleConfig;
    private readonly IWebHostEnvironment _env;
    private readonly ILogger<ADAttributeEditorService> _logger;
    private readonly object _allowlistLock = new();

    private List<EditableAttribute>? _cachedAllowlist;
    private DateTime _allowlistLoadedAt = DateTime.MinValue;
    private Dictionary<string, Dictionary<string, AttributeLegendEntry>>? _cachedLegend;
    private DateTime _legendLoadedAt = DateTime.MinValue;
    private bool _legendUnreadable;
    private static readonly TimeSpan AllowlistCacheTtl = TimeSpan.FromSeconds(30);

    // Cross-process freshness on the shared config database (docs/SharedConfigDb-Plan.md AC4):
    // one watcher, a token per cache recorded as of that cache's load. A cache hit first asks
    // whether the store moved past it; the TTL still bounds staleness when the token is unreadable.
    private readonly ConfigChangeWatcher _changeWatcher;
    private long _allowlistLoadedToken = ConfigChangeWatcher.Unknown;
    private long _legendLoadedToken = ConfigChangeWatcher.Unknown;
    private static readonly SemaphoreSlim _adThrottle = new(2, 2);
    private static readonly TimeSpan RegexTimeout = TimeSpan.FromSeconds(2);

    private static readonly HashSet<string> HardDenylistExact = new(StringComparer.OrdinalIgnoreCase)
    {
        "userAccountControl", "pwdLastSet", "unicodePwd", "userPassword",
        "lockoutTime", "accountExpires", "memberOf", "primaryGroupID",
        "adminCount", "badPwdCount", "objectSid", "objectGUID",
        "distinguishedName", "servicePrincipalName", "altSecurityIdentities",
        "nTSecurityDescriptor"
    };

    private static readonly string[] HardDenylistPrefixes = ["lastLogon", "msDS-"];

    private readonly AttributeEditorRepository _repository;

    // Set when a legacy ad-editable-attributes.json exists, the DB allowlist is not yet configured,
    // and the import refused the file - unparseable, no Attributes section, a row that fails
    // validation, a pattern that does not compile (aud-a26e), or a store that would not take it. The
    // allowlist's fail-closed signal is NULL (distinct from the valid empty []), so during the
    // upgrade window a refused file must make the load return null until it is repaired/removed -
    // never silently degrade to an empty allowlist. The file stays on disk, so this re-trips on every
    // construction.
    private readonly bool _legacyAllowlistCorrupt;

    // Why the import refused the file, in words an administrator can act on (aud-a26f). The log was
    // the only place that named the attribute; the Module Configuration page now shows this.
    private readonly string? _legacyImportRefusal;

    public ADAttributeEditorService(
        ModuleCredentialService moduleCredentials,
        ProtectedPrincipalService protectedPrincipalService,
        ProtectedPrincipalServicerService servicers,
        OperationTraceService operationTrace,
        AuditService audit,
        EmailService email,
        ModuleConfigService moduleConfig,
        AttributeEditorRepository repository,
        IWebHostEnvironment env,
        ILogger<ADAttributeEditorService> logger)
    {
        _moduleCredentials = moduleCredentials;
        _protectedPrincipalService = protectedPrincipalService;
        _servicers = servicers;
        _operationTrace = operationTrace;
        _audit = audit;
        _email = email;
        _moduleConfig = moduleConfig;
        _repository = repository;
        _env = env;
        _logger = logger;
        _changeWatcher = repository.CreateChangeWatcher(logger);

        _legacyImportRefusal = ImportLegacyIfPresent();
        _legacyAllowlistCorrupt = _legacyImportRefusal is not null;
    }

    /// <summary>
    /// Why the legacy <c>config/ad-editable-attributes.json</c> was not imported, when that is why the
    /// allowlist reads as corrupt (aud-a26f); null otherwise.
    /// </summary>
    public string? LegacyAllowlistImportRefusal => _legacyImportRefusal;

    public void InvalidateAllowlistCache()
    {
        lock (_allowlistLock)
        {
            _cachedAllowlist = null;
            _allowlistLoadedAt = DateTime.MinValue;
        }
    }

    /// <summary>Test seam: the watcher this service consults on every cache hit.</summary>
    internal ConfigChangeWatcher ChangeWatcher => _changeWatcher;

    public List<EditableAttribute>? GetAllowlist()
    {
        lock (_allowlistLock)
        {
            if (_cachedAllowlist != null
                && !_changeWatcher.HasChangedSince(_allowlistLoadedToken)
                && DateTime.UtcNow - _allowlistLoadedAt < AllowlistCacheTtl)
                return _cachedAllowlist;
        }

        // Token BEFORE the load (scd-2) so a racing write is caught on the next check.
        var token = _changeWatcher.CurrentToken();
        var loaded = LoadAllowlistFromDisk();

        // Only cache a successful load. A corrupt store (null) is never cached, so a
        // file that became corrupt is re-read on every call rather than masked by a
        // stale entry - but a valid load that is later followed by on-disk corruption
        // is still served from cache for the TTL, which is why the save
        // judges the rows its own write reads, not GetAllowlist (cached).
        if (loaded != null)
        {
            lock (_allowlistLock)
            {
                _cachedAllowlist = loaded;
                _allowlistLoadedAt = DateTime.UtcNow;
                _allowlistLoadedToken = token;
            }
        }
        return loaded;
    }

    /// <summary>
    /// Reads and validates the allowlist from the store with no caching. Returns an empty list
    /// when nothing is configured (a valid "nothing allowlisted" state) and null when the store
    /// is unreadable or its rows fail validation (the fail-closed/corrupt state).
    /// </summary>
    private List<EditableAttribute>? LoadAllowlistFromDisk()
    {
        // Fail closed (null) if a corrupt legacy file is still on disk during the upgrade window.
        if (_legacyAllowlistCorrupt)
            return null;

        return Evaluate(_repository.ReadAllowlistSnapshot());
    }

    /// <summary>
    /// The allowlist a read of the store describes: empty when nothing is configured, null when the
    /// store is unreadable or its rows fail to project or validate - the fail-closed signal.
    /// </summary>
    /// <remarks>
    /// One judgement for every reader - the cached load, the editing load and the save, which calls it
    /// on the rows its own write read (aud-a28i) - so the save can never call corrupt a store the page
    /// was shown as valid, or the reverse.
    /// </remarks>
    private List<EditableAttribute>? Evaluate(AllowlistSnapshot snapshot)
    {
        if (_legacyAllowlistCorrupt)
            return null;

        if (!snapshot.Readable)
        {
            _logger.LogError("ad-editable-attributes store unreadable - failing closed");
            return null;
        }

        if (!snapshot.Configured)
            return []; // nothing configured - valid empty allowlist

        // Projecting rows can throw if a stored choices_json is malformed (operator/promote edit
        // or partial corruption). That is a corrupt-store condition -> return null (the documented
        // fail-closed signal), never let it throw through callers as a 500.
        List<AttributeAllowlistEntry> entries;
        try
        {
            entries = snapshot.Rows.Select(ToAllowlistEntry).ToList();
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "ad-editable-attributes store has a malformed row (choices_json) - failing closed");
            return null;
        }

        return ValidateRows(entries);
    }

    /// <summary>
    /// The allowlist as the Module Configuration page edits it, read fresh, with the version a save
    /// from that page is checked against (aud-a28i).
    /// </summary>
    /// <remarks>
    /// The list and the version come from the same single read. Two reads could straddle another
    /// admin's save, and the page would show the old rows with the new version - which is exactly
    /// the save the version exists to refuse. Not the cache, for the same reason.
    /// </remarks>
    public AllowlistForEditing LoadAllowlistForEditing()
    {
        var snapshot = _repository.ReadAllowlistSnapshot();
        return new(Evaluate(snapshot), AllowlistVersion(snapshot));
    }

    /// <summary>The allowlist's own content as a version: every stored row in name order, and the presence marker.</summary>
    /// <remarks>
    /// Not the store's change token. The token moves on every config write by either instance on the
    /// shared database - a section-access save would make every open allowlist page refuse - and it
    /// misses a writer that bypasses the store (aud-a33b's reasons). The rows themselves are exact: a
    /// save is refused only when the allowlist itself changed. The marker is in it so that an empty
    /// allowlist someone configured is not the same version as one never configured.
    /// </remarks>
    internal static string AllowlistVersion(AllowlistSnapshot snapshot)
    {
        if (!snapshot.Readable)
            return "unreadable";

        var canonical = JsonSerializer.Serialize(new
        {
            snapshot.Configured,
            Rows = snapshot.Rows
                .OrderBy(r => r.Name, StringComparer.OrdinalIgnoreCase)
                .ThenBy(r => r.Name, StringComparer.Ordinal)
                .ToList(),
        });
        return Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(canonical)));
    }

    // Validation (denylist removal, contradictory flags, empty Choice list) - unchanged from the
    // file world; returns null to fail closed, matching LoadAllowlistFromDisk's contract.
    private List<EditableAttribute>? ValidateRows(IEnumerable<AttributeAllowlistEntry> entries) =>
        ValidateRows(entries, out _);

    private List<EditableAttribute>? ValidateRows(IEnumerable<AttributeAllowlistEntry> entries, out string? problem)
    {
        problem = null;
        var validated = new List<EditableAttribute>();
        foreach (var attr in entries)
        {
            if (IsDenylisted(attr.Name))
            {
                _logger.LogWarning("Attribute {Name} is on the hard denylist and was removed from the allowlist", attr.Name);
                continue;
            }

            if (attr.Required && attr.AllowClear)
            {
                _logger.LogError("Contradictory config for attribute {Name}: Required=true with AllowClear=true - failing closed", attr.Name);
                problem = $"Attribute '{attr.Label}' ({attr.Name}) is both Required and AllowClear.";
                return null;
            }

            if (attr.Type == "Choice" && (attr.Choices == null || attr.Choices.Length == 0))
            {
                _logger.LogError("Attribute {Name} is type Choice but has no Choices defined - failing closed", attr.Name);
                problem = $"Attribute '{attr.Label}' ({attr.Name}) is type Choice but has no choices.";
                return null;
            }

            validated.Add(new EditableAttribute(
                attr.Name, attr.Label, attr.Type,
                attr.Choices, attr.Required, attr.AllowClear,
                attr.MaxLength, attr.Pattern, attr.Level > 0 ? attr.Level : 1));
        }

        return validated;
    }

    private static AttributeAllowlistEntry ToAllowlistEntry(AttributeRow row) => new()
    {
        Name = row.Name,
        Label = row.Label,
        Type = row.Type,
        Choices = string.IsNullOrEmpty(row.ChoicesJson)
            ? null
            : JsonSerializer.Deserialize<string[]>(row.ChoicesJson),
        Required = row.Required,
        AllowClear = row.AllowClear,
        MaxLength = row.MaxLength,
        Pattern = row.Pattern,
        Level = row.Level
    };

    private static AttributeRow ToAllowlistRow(EditableAttribute a) => new(
        a.Name, a.Label, a.Type,
        a.Choices == null ? null : JsonSerializer.Serialize(a.Choices),
        a.Required, a.AllowClear, a.MaxLength, a.Pattern, a.Level > 0 ? a.Level : 1);

    public List<EditableAttribute>? GetAllowlistForLevel(int maxLevel)
    {
        var all = GetAllowlist();
        return all?.Where(a => a.Level <= maxLevel).ToList();
    }

    /// <summary>
    /// The section every allowlist save record is filed under, whether the save succeeded or not, so
    /// an admin looking for the allowlist's changes finds the refused and failed attempts beside them.
    /// </summary>
    internal const string AllowlistAuditSection = "ADAttributeEditor:Allowlist";

    /// <summary>
    /// The Module Configuration page's allowlist save, after the page's own authorisation re-check:
    /// re-checks the store, refuses what must not be written, writes, and leaves exactly one audit
    /// record however it ends (aud-a28f).
    /// </summary>
    /// <param name="loadedVersion">The version the page's load returned (<see cref="LoadAllowlistForEditing"/>).</param>
    /// <param name="cancellationToken">kd-58 B3. The Module Configuration page's token for this save, cancelled only when the route change stops waiting for it: handed to the store's write, so a cancel before the commit leaves nothing written and is this method's PageMoved refusal. None, the default, saves as before.</param>
    /// <remarks>
    /// The save used to run in the page. Its refusals and its catch wrote no record, and its one
    /// record - on success - passed an empty list as the previous allowlist, so every save read as
    /// adding every attribute and removing none. It lives here so every one of those paths can be
    /// driven by a test; the page keeps only the re-check, which needs the principal and the policies.
    ///
    /// Every decision is made inside one write (aud-a28i). It used to read the store, decide, and
    /// replace the table in a later transaction, so a save landing in between - another admin's, or
    /// the other instance's on the shared database - was overwritten, and the success record's
    /// before-state was the stale read. Now the rows are read under the write lock the replace holds,
    /// and a page whose load is older than those rows is refused rather than allowed to replace them:
    /// the admin reloads and re-applies, and nothing is merged or guessed. The lock alone would still
    /// let a stale page overwrite; a compare made outside the write would leave the window open.
    ///
    /// It does not throw. Every outcome is recorded here and returned, which is what lets the page's
    /// catch write the one record for an attempt that failed before reaching this method without
    /// risking a second. The records are written after the transaction, which a refusal rolls back.
    ///
    /// It is the service's only allowlist writer (aud-a28l). A public SaveAllowlist stood beside it with
    /// no caller left, writing with neither the version check nor a record, so any later caller would
    /// have gone round both; it was removed rather than kept as a backstop. AllowlistConcurrentSaveTests
    /// holds the line, here and at the repository.
    /// </remarks>
    public AllowlistSaveResult SaveAllowlistAndAudit(
        List<EditableAttribute> attributes, string loadedVersion, string performedBy, string ip,
        CancellationToken cancellationToken = default)
    {
        AllowlistRefusal? refusal = null;
        List<AttributeRow> written = [];
        List<AllowlistFieldChange> changed = [];
        AllowlistReplaceOutcome outcome;
        try
        {
            outcome = _repository.ReplaceAllowlist(stored =>
            {
                refusal = Refuse(stored, attributes, loadedVersion);
                if (refusal is not null)
                    return null;

                // Everything the success record says is worked out before the write, so a throw here is
                // a failure with nothing written, never a completed write reported as failed.
                written = RowsAsWritten(attributes);
                changed = DescribeChangedRows(stored.Rows.ToList(), written);
                return attributes.Select(ToAllowlistRow).ToList();
            }, cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // kd-58 B3 (docs/CancellationDepth-Plan.md 4.6). The Module Configuration page gave up on this save - its route
            // change stopped waiting and cancelled the page's token - and the store rolled the write back whole before its
            // commit (B1): nothing was written. The refusal the page records for the same move before the write (aud-a66), in
            // its words; recorded here, as every outcome of this save is (aud-a28l), so the page writes nothing for it.
            LogAllowlistSaveRefused(performedBy, ip, "PageMoved", SettingsSaveAudit.PageMovedRefusal);
            return new(false, SettingsSaveAudit.PageMovedRefusal);
        }
        catch (Exception ex)
        {
            // aud-a67 (the aud-a40 class, inside this service). A store another writer holds past the wait is a refusal,
            // not a failure: nothing was written - every decision above is made inside the one write a throw rolls back -
            // so it is recorded with refusedAt StoreBusy and mutationAttempted false, and the admin is told the store was
            // busy and to try again, where they used to be shown "Failed to save: SQLite Error 5: 'database is locked'."
            if (ConfigStoreBusy.IsBusy(ex))
            {
                var busy = SettingsSaveAudit.StoreBusyMessage();
                _logger.LogWarning(ex, "Allowlist save not made: the settings store was busy");
                LogAllowlistSaveRefused(performedBy, ip, SettingsSaveAudit.StoreBusy, busy);
                return new(false, busy);
            }

            // No refusedAt and no mutationAttempted: the write may have been tried, and a failure
            // record must not claim otherwise.
            var failed = $"Failed to save: {ex.Message}";
            _logger.LogError(ex, "Allowlist save failed");
            LogAllowlistSaveFailed(performedBy, ip, failed);
            return new(false, failed);
        }

        if (refusal is not null)
        {
            LogAllowlistSaveRefused(performedBy, ip, refusal.Step, refusal.Reason);
            return new(false, refusal.Reason, refusal.StoreCorrupt);
        }

        InvalidateAllowlistCache();

        // Outside the try that covers the write, and in its own: the allowlist has been saved, and an
        // audit failure must not make a completed save look failed (Constitution, Auditing). Written
        // even when nothing differs, so every attempt leaves a record.
        try
        {
            _audit.LogSettingsChange(
                performedBy,
                ip,
                AllowlistAuditSection,
                outcome.Before.Rows.Select(r => r.Name).ToArray(),
                written.Select(r => r.Name).ToArray(),
                changed.Count > 0 ? new Dictionary<string, object?> { ["changed"] = changed } : null);
        }
        catch (Exception auditEx)
        {
            _logger.LogError(auditEx, "Audit failed for allowlist save");
        }

        return new(true, null, Version: AllowlistVersion(outcome.After!));
    }

    private sealed record AllowlistRefusal(string Step, string Reason, bool StoreCorrupt = false);

    internal const string ConcurrentChangeRefusal =
        "The attribute allowlist was changed after this page loaded it, so nothing was saved. Reload the page and re-apply your changes.";

    /// <summary>
    /// Why a save of <paramref name="attributes"/> over <paramref name="stored"/> must not be written,
    /// or null when it may be. Called inside the save's write, so the store it judges is the one the
    /// write replaces.
    /// </summary>
    /// <remarks>
    /// The store comes first: whether a save can be made at all - it is not corrupt, and it is still
    /// what the page loaded - and then what this admin's rows hold. A corrupt store is reported even
    /// when the rows are also wrong, because that refusal is the one that tells the page to show its
    /// corrupt banner and stop offering a save; and a row problem found on a stale page would only be
    /// found again after the reload the conflict asks for.
    /// </remarks>
    private AllowlistRefusal? Refuse(AllowlistSnapshot stored, List<EditableAttribute> attributes, string loadedVersion)
    {
        // The store's own judgement on the rows read under the lock: the authoritative gate. Saving
        // over a corrupt store would discard whatever it holds, so it fails closed.
        if (Evaluate(stored) is null)
            return new("AllowlistConfig", DescribeCorruptStore(), StoreCorrupt: true);

        if (!string.Equals(loadedVersion, AllowlistVersion(stored), StringComparison.Ordinal))
            return new("ConcurrentChange", ConcurrentChangeRefusal);

        if (DescribeBlankRows(attributes) is { } blank)
            return new("BlankRow", blank);

        if (DescribeRepeatedNames(attributes) is { } repeated)
            return new("DuplicateName", repeated);

        var denied = attributes.Where(a => IsDenylisted(a.Name)).ToList();
        if (denied.Count > 0)
            return new("Denylist", $"Cannot save: {string.Join(", ", denied.Select(d => d.Name))} are on the hard denylist.");

        // Checked here, before the write, so an uncompilable pattern is recorded as what it is - a
        // refusal, nothing tried - rather than as a failed write.
        if (attributes.Select(DescribeUncompilablePattern).FirstOrDefault(p => p is not null) is { } uncompilable)
            return new("PatternCheck", uncompilable);

        return null;
    }

    /// <summary>
    /// Records an allowlist save refused before anything was written (aud-a28f): aud-a28's
    /// <c>refusedAt</c> names the step, and <c>mutationAttempted</c> false is what tells it apart
    /// from a failed write.
    /// </summary>
    /// <remarks>
    /// Public because the Module Configuration page writes one of these itself, for its
    /// authorisation re-check. Never throws: an audit sink that fails is logged, and must not turn
    /// a refusal into an exception or put a second record behind it.
    /// </remarks>
    public void LogAllowlistSaveRefused(string performedBy, string ip, string refusedAt, string reason) =>
        WriteAllowlistSaveFailure(performedBy, ip, reason,
            SelfGrantRefusalRecord.RefusalExtra(refusedAt));

    /// <summary>
    /// Records an allowlist save refused at an authorization ask, as every write's refusal is recorded: what refused
    /// (<see cref="WriteRefusal.Extra"/> - its step, <c>mutationAttempted</c> false, and <c>foundAtRecheck</c> for one found
    /// at a re-check) and the refusal's own words. Never throws, as the overload above.
    /// </summary>
    public void LogAllowlistSaveRefused(string performedBy, string ip, WriteRefusal refusal) =>
        WriteAllowlistSaveFailure(performedBy, ip, refusal.Recorded, refusal.Extra());

    /// <summary>
    /// Records an allowlist save that failed with an exception (aud-a28f). Public and non-throwing
    /// for the same reasons as <see cref="LogAllowlistSaveRefused"/>: the page's catch writes one.
    /// </summary>
    public void LogAllowlistSaveFailed(string performedBy, string ip, string reason) =>
        WriteAllowlistSaveFailure(performedBy, ip, reason, null);

    private void WriteAllowlistSaveFailure(string performedBy, string ip, string reason, Dictionary<string, object?>? extra)
    {
        try
        {
            _audit.LogSettingsChangeFailed(performedBy, ip, AllowlistAuditSection, reason, extra);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Audit failed for an allowlist save that did not complete");
        }
    }

    /// <summary>The corrupt-store refusal, naming the store that holds the problem and its fix (aud-a26f).</summary>
    /// <remarks>
    /// It used to send every administrator to <c>config/ad-editable-attributes.json</c>, which nothing
    /// has read since the legacy import: an admin following it edited a file to no effect. The file is
    /// named only where it is the thing to fix - the import refused it - and then with the import's
    /// reason. Otherwise the problem is in the database, and the page's table is disabled in this
    /// state, so the fix named is the documented database repair, with both pools stopped because
    /// they share the file.
    /// </remarks>
    private string DescribeCorruptStore() =>
        _legacyImportRefusal is { } import
            ? "Allowlist store is corrupt; refusing to save over it. The legacy file config/ad-editable-attributes.json "
              + $"was not imported: {import} The allowlist fails closed until the file imports: correct it, then reload this page."
            : "Allowlist store is corrupt; refusing to save over it. The editable_attribute table in the config database "
              + "cannot be read or fails validation: an administrator must correct it as docs/ConfigDbOperations.md "
              + "describes, with both application pools stopped, then reload this page.";

    /// <summary>
    /// Every row without an LDAP name or a label, by its position in the table (aud-a26f); null when
    /// there is none.
    /// </summary>
    /// <remarks>
    /// The page used to filter such a row out before the save, so it vanished from the allowlist
    /// without a word - an attribute the admin had half entered, or one whose label was cleared. It is
    /// refused instead, and the admin fills it in or removes it: nothing is dropped, and nothing is
    /// guessed for them. The position is the table's, counted from 1, because a blank row has nothing
    /// else to be known by.
    /// </remarks>
    private static string? DescribeBlankRows(List<EditableAttribute> attributes)
    {
        var blank = new List<string>();
        for (var i = 0; i < attributes.Count; i++)
        {
            var noName = string.IsNullOrWhiteSpace(attributes[i].Name);
            var noLabel = string.IsNullOrWhiteSpace(attributes[i].Label);
            if (noName && noLabel)
                blank.Add($"row {i + 1} has no LDAP name or label");
            else if (noName)
                blank.Add($"row {i + 1} ('{attributes[i].Label}') has no LDAP name");
            else if (noLabel)
                blank.Add($"row {i + 1} ({attributes[i].Name}) has no label");
        }

        return blank.Count == 0
            ? null
            : $"The allowlist was not saved: {string.Join("; ", blank)}. Every row needs an LDAP name and a label: fill in or remove each row named.";
    }

    /// <summary>
    /// Every LDAP name on more than one row, compared as the store compares them, ignoring case
    /// (aud-a26f); null when there is none.
    /// </summary>
    /// <remarks>
    /// The store keeps one row per name (its key is NOCASE), so the save used to merge the second row
    /// into the first - its values winning - without saying so. Which of two rows the admin meant is
    /// not the save's to decide; it refuses and names both.
    /// </remarks>
    private static string? DescribeRepeatedNames(List<EditableAttribute> attributes)
    {
        var repeated = attributes
            .Select((attribute, index) => (Name: attribute.Name.Trim(), Row: index + 1))
            .GroupBy(entry => entry.Name, StringComparer.OrdinalIgnoreCase)
            .Where(group => group.Count() > 1)
            .Select(group => $"the LDAP name '{group.First().Name}' is on rows {string.Join(", ", group.Select(entry => entry.Row))}")
            .ToList();

        return repeated.Count == 0
            ? null
            : $"The allowlist was not saved: {string.Join("; ", repeated)}. An attribute can be listed once: remove or correct each repeated row.";
    }

    /// <summary>
    /// The rows a save of <paramref name="attributes"/> leaves in the store, so the record describes
    /// the store rather than the request. The repository's insert skips a blank name and upserts a
    /// repeated one (names compare case-insensitively): the first spelling stays, the later row's
    /// values win. The allowlist save refuses both before it gets here (aud-a26f); this stays exact
    /// for what the repository does.
    /// </summary>
    private static List<AttributeRow> RowsAsWritten(List<EditableAttribute> attributes) =>
        attributes
            .Where(a => !string.IsNullOrWhiteSpace(a.Name))
            .Select(ToAllowlistRow)
            .GroupBy(r => r.Name, StringComparer.OrdinalIgnoreCase)
            .Select(g => g.Last() with { Name = g.First().Name })
            .ToList();

    /// <summary>
    /// Every field that differs on a row present both before and after. Rows only on one side are
    /// not here: the settings-change record already names them under <c>added</c> and
    /// <c>removed</c>.
    /// </summary>
    private static List<AllowlistFieldChange> DescribeChangedRows(List<AttributeRow> before, List<AttributeRow> after)
    {
        var changed = new List<AllowlistFieldChange>();
        foreach (var now in after)
        {
            var was = before.FirstOrDefault(b => string.Equals(b.Name, now.Name, StringComparison.OrdinalIgnoreCase));
            if (was is null)
                continue;

            AddIfChanged(changed, now.Name, "Name", was.Name, now.Name);
            AddIfChanged(changed, now.Name, "Label", was.Label, now.Label);
            AddIfChanged(changed, now.Name, "Type", was.Type, now.Type);
            AddIfChanged(changed, now.Name, "Choices", was.ChoicesJson, now.ChoicesJson);
            AddIfChanged(changed, now.Name, "Required", Flag(was.Required), Flag(now.Required));
            AddIfChanged(changed, now.Name, "AllowClear", Flag(was.AllowClear), Flag(now.AllowClear));
            AddIfChanged(changed, now.Name, "MaxLength", Number(was.MaxLength), Number(now.MaxLength));
            AddIfChanged(changed, now.Name, "Pattern", was.Pattern, now.Pattern);
            AddIfChanged(changed, now.Name, "Level", Number(was.Level), Number(now.Level));
        }

        return changed;
    }

    private static void AddIfChanged(List<AllowlistFieldChange> changed, string attribute, string field, string? old, string? now)
    {
        // Empty and absent are one value, "none": the store can hold an unset value as empty text,
        // and reads some NULL columns back that way, while the page sends null - the same nothing,
        // which must not be recorded as a change.
        old = string.IsNullOrEmpty(old) ? null : old;
        now = string.IsNullOrEmpty(now) ? null : now;
        if (!string.Equals(old, now, StringComparison.Ordinal))
            changed.Add(new AllowlistFieldChange(attribute, field, old, now));
    }

    private static string Flag(bool value) => value ? "true" : "false";

    private static string? Number(int? value) => value?.ToString(System.Globalization.CultureInfo.InvariantCulture);

    /// <summary>
    /// Why <paramref name="attribute"/>'s pattern does not compile, naming the attribute; null when
    /// it has no pattern or the pattern compiles.
    /// </summary>
    /// <remarks>
    /// The wording of the allowlist save's PatternCheck refusal. It names the attribute and says an
    /// administrator must correct the pattern: the page shows the pattern as typed and never guesses
    /// at or repairs one (aud-a26e), so the fix is the admin's to make.
    /// </remarks>
    private static string? DescribeUncompilablePattern(EditableAttribute attribute) =>
        DescribeUncompilablePattern(attribute.Name, attribute.Label, attribute.Pattern) is { } problem
            ? $"{problem} The allowlist was not saved: an administrator must correct the pattern."
            : null;

    /// <summary>
    /// The core of the check, for a row that is not yet an <see cref="EditableAttribute"/> - the
    /// legacy import's (aud-a26e) - and for the save wording above. Compiled with the options and
    /// timeout the validation-time match uses, so what passes here is what that match will use.
    /// </summary>
    private static string? DescribeUncompilablePattern(string name, string label, string? pattern)
    {
        if (string.IsNullOrEmpty(pattern))
            return null;

        try
        {
            _ = new Regex(pattern, RegexOptions.None, RegexTimeout);
            return null;
        }
        catch (ArgumentException ex)
        {
            return $"The pattern for attribute '{label}' ({name}) is not a valid regular expression: {ex.Message}";
        }
    }

    public Dictionary<string, Dictionary<string, AttributeLegendEntry>> GetLegend()
    {
        lock (_allowlistLock)
        {
            if (_cachedLegend != null
                && !_changeWatcher.HasChangedSince(_legendLoadedToken)
                && DateTime.UtcNow - _legendLoadedAt < AllowlistCacheTtl)
                return _cachedLegend;
        }

        // Token BEFORE the load, so a write that lands during it is seen by the next check. The legend is
        // fail-open: one that cannot be read is an empty legend, logged, and reported by IsLegendUnreadable.
        var token = _changeWatcher.CurrentToken();
        Dictionary<string, Dictionary<string, AttributeLegendEntry>> parsed;
        var unreadable = false;
        try
        {
            parsed = _repository.ReadLegend().ToDictionary(
                outer => outer.Key,
                outer => outer.Value.ToDictionary(
                    inner => inner.Key,
                    inner => new AttributeLegendEntry(inner.Value.Description, inner.Value.Note, inner.Value.Source),
                    StringComparer.OrdinalIgnoreCase),
                StringComparer.OrdinalIgnoreCase);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "The attribute legend could not be read; the choices and descriptions it supplies are missing from the editor");
            parsed = new Dictionary<string, Dictionary<string, AttributeLegendEntry>>(StringComparer.OrdinalIgnoreCase);
            unreadable = true;
        }

        lock (_allowlistLock)
        {
            _cachedLegend = parsed;
            _legendUnreadable = unreadable;
            _legendLoadedAt = DateTime.UtcNow;
            _legendLoadedToken = token;
        }
        return parsed;
    }

    /// <summary>
    /// True when the legend could not be read, as opposed to there being none: the choices and descriptions
    /// it supplies are then missing, and the editor says so.
    /// </summary>
    public bool IsLegendUnreadable()
    {
        GetLegend();
        lock (_allowlistLock)
            return _legendUnreadable;
    }

    // One-time import of legacy ad-editable-attributes(.legend).json into the store, then archive
    // each file (SqliteConfigStore-Plan Section 4). DB wins (only imports if not already configured).
    // Allowlist: an unparseable/invalid file is left in place and NOT marked configured, so the
    // store stays at the empty/null-on-load fail-closed state until repaired - we do not import
    // partial/garbage rows. Legend is fail-open: an unparseable legend is skipped (left in place).
    // Returns why the allowlist file was refused, or null: each refusal says what an administrator
    // must correct, because the page that shows it has nothing else to go on (aud-a26f).
    private string? ImportLegacyIfPresent()
    {
        var configDir = Path.Combine(_env.ContentRootPath, "config");
        string? allowlistRefusal = null;

        // Allowlist
        try
        {
            var allowlistPath = Path.Combine(configDir, "ad-editable-attributes.json");
            if (File.Exists(allowlistPath) && !_repository.TryReadAllowlistConfigured())
            {
                AttributeAllowlistFile? wrapper = null;
                var parseOk = true;
                try
                {
                    wrapper = JsonSerializer.Deserialize<AttributeAllowlistFile>(
                        File.ReadAllText(allowlistPath),
                        new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex, "Legacy ad-editable-attributes.json is unparseable - left in place, failing closed until repaired");
                    parseOk = false;
                    allowlistRefusal = $"It could not be parsed: {ex.Message}";
                }

                if (parseOk)
                {
                    if (wrapper?.Attributes == null)
                    {
                        _logger.LogError("Legacy ad-editable-attributes.json missing Attributes section - left in place, failing closed until repaired");
                        allowlistRefusal = "It has no Attributes section.";
                    }
                    else if (ValidateRows(wrapper.Attributes, out var invalid) == null)
                    {
                        // Parseable but fails validation (denylist/contradictory/empty-Choice) - the
                        // file world returned null here too. Leave the file, fail closed.
                        _logger.LogError("Legacy ad-editable-attributes.json fails validation - left in place, failing closed until repaired");
                        allowlistRefusal = invalid ?? "It fails validation.";
                    }
                    else if (wrapper.Attributes
                        .Select(a => DescribeUncompilablePattern(a.Name, a.Label, a.Pattern))
                        .FirstOrDefault(p => p is not null) is { } uncompilable)
                    {
                        // aud-a26e. The import stores rows straight through the repository, so it
                        // used to skip the compile check the allowlist save makes (aud-a28e), and a
                        // bad pattern was found only by the first operator to save that attribute.
                        // Refused like the file's other validation failures: the whole file or none
                        // of it, the file left for an administrator to correct, the allowlist failing
                        // closed meanwhile. Every row is checked, not just the ones ValidateRows
                        // keeps, because the import stores them all. The import runs as the service
                        // is constructed, with no page to tell, and repeats on each construction until
                        // the file is fixed, so the reason is both logged and returned: the Module
                        // Configuration page shows it in its corrupt banner (aud-a26f).
                        _logger.LogError(
                            "Legacy ad-editable-attributes.json was not imported: {Problem} It is left in place, and the allowlist fails closed until an administrator corrects the pattern.",
                            uncompilable);
                        allowlistRefusal = uncompilable;
                    }
                    else
                    {
                        var rows = wrapper.Attributes
                            .Select(a => new AttributeRow(
                                a.Name, a.Label, a.Type,
                                a.Choices == null ? null : JsonSerializer.Serialize(a.Choices),
                                a.Required, a.AllowClear, a.MaxLength, a.Pattern, a.Level > 0 ? a.Level : 1))
                            .ToList();
                        try
                        {
                            _repository.ImportAllowlistIfMissing(rows);
                            LegacyConfigImport.ArchiveFile(allowlistPath, _logger);
                        }
                        catch (Exception ex)
                        {
                            // Valid file but the DB import could not be committed (e.g. SQLite
                            // busy). Do NOT archive and do NOT leave the store looking
                            // unconfigured - that would silently drop the existing allowlist
                            // rules. Fail closed; the file stays for the next startup to retry.
                            _logger.LogError(ex, "Failed to import legacy ad-editable-attributes.json into the store - failing closed until import succeeds");
                            allowlistRefusal = $"It could not be written to the config database: {ex.Message}";
                        }
                    }
                }
            }
        }
        catch (Exception ex)
        {
            // A valid file we could not even read must also fail closed (parse errors are handled
            // above and already set allowlistRefusal).
            _logger.LogError(ex, "Failed to process legacy ad-editable-attributes.json - failing closed");
            allowlistRefusal = $"It could not be read: {ex.Message}";
        }

        // Legend (fail-open)
        try
        {
            var legendPath = Path.Combine(configDir, "ad-editable-attributes-legend.json");
            if (File.Exists(legendPath) && !_repository.IsLegendConfigured())
            {
                try
                {
                    var parsed = JsonSerializer.Deserialize<Dictionary<string, Dictionary<string, AttributeLegendEntry>>>(
                        File.ReadAllText(legendPath),
                        new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
                    if (parsed != null)
                    {
                        var rows = parsed.ToDictionary(
                            o => o.Key,
                            o => o.Value.ToDictionary(
                                i => i.Key,
                                i => new AttributeLegendRow(i.Value.Description, i.Value.Note, i.Value.Source)));
                        _repository.ImportLegendIfMissing(rows);
                    }
                    LegacyConfigImport.ArchiveFile(legendPath, _logger);
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "Legacy ad-editable-attributes-legend.json unparseable - left in place");
                }
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to import legacy ad-editable-attributes-legend.json");
        }

        return allowlistRefusal;
    }

    public string[] GetEffectiveChoices(EditableAttribute attr)
    {
        var legend = GetLegend();
        if (legend.TryGetValue(attr.Name, out var attrLegend) && attrLegend.Count > 0)
        {
            var legendKeys = attrLegend.Keys.ToHashSet(StringComparer.OrdinalIgnoreCase);
            if (attr.Choices != null)
            {
                foreach (var c in attr.Choices)
                    legendKeys.Add(c);
            }

            return legendKeys
                .Select(k => (key: k, numVal: long.TryParse(k, out var n) ? n : long.MaxValue))
                .OrderBy(x => x.numVal < 0 ? 1 : 0)
                .ThenBy(x => Math.Abs(x.numVal))
                .Select(x => x.key)
                .ToArray();
        }

        return attr.Choices ?? [];
    }

    public string GetChoiceDisplayText(string attributeName, string value)
    {
        var legend = GetLegend();
        if (legend.TryGetValue(attributeName, out var attrLegend) &&
            attrLegend.TryGetValue(value, out var entry))
        {
            return $"{value} - {entry.Description}";
        }
        return value;
    }

    /// <summary>
    /// The runspace the lookup and save paths open (PerformLookup, PrepareSave).
    /// </summary>
    /// <remarks>
    /// Internal virtual as a TEST SEAM, the shape of <c>Comms10kService.CreateReplaceRunspace</c>:
    /// a test hands back a session whose Import-Module, Get-ADUser and Set-ADUser are local
    /// functions, so those paths run for real with no directory. Production builds exactly the
    /// session it always did.
    /// </remarks>
    internal virtual Runspace CreateDirectoryRunspace()
    {
        return DirectorySessionPool.DefaultRunspace();
    }

    /// <summary>
    /// This module's AD credential, for the lookup and save paths.
    /// </summary>
    /// <remarks>
    /// Internal virtual as a TEST SEAM, like <c>GroupManagementService.GetCredentialsAsync</c>:
    /// the save path fetches credentials before it opens a session, so without this no test can
    /// drive a save past the credential step.
    /// </remarks>
    internal virtual Task<(string username, string password, string domain)?> GetCredentialsAsync(string purpose) =>
        _moduleCredentials.GetCredentialsAsync("ADAttributeEditor", purpose);

    public async Task<AttributeLookupResult> LookupAsync(string identity)
    {
        var creds = await GetCredentialsAsync("attribute lookup");
        if (creds == null)
            return new(false, $"AD credentials unavailable. Configure the module's {_moduleConfig?.SecretIdFieldName("Delinea Secret ID") ?? "Delinea Secret ID"}.", null, null, false, null, null);

        var allowlist = GetAllowlist();
        if (allowlist == null)
            return new(false, "Attribute allowlist configuration is corrupt. Contact your administrator.", null, null, false, null, null);

        if (allowlist.Count == 0)
            return new(false, "No editable attributes configured. An administrator must configure the attribute allowlist.", null, null, false, null, null);

        if (!await _adThrottle.WaitAsync(TimeSpan.FromMinutes(2)))
            return new(false, "AD service is busy. Please try again.", null, null, false, null, null);

        try
        {
            return await Task.Run(() => PerformLookup(identity, creds.Value, allowlist));
        }
        finally
        {
            _adThrottle.Release();
        }
    }

    /// <summary>
    /// Writes the proposed values, audits the outcome and tells administrators about it.
    /// </summary>
    /// <remarks>
    /// aud-a26b. Every result returned here - an applied write, a no-op, a refusal, a failed
    /// write - has been audited by <see cref="SaveAndAuditAsync"/> and is announced here, once.
    /// Dispatch used to live in the page, so each caller had to remember it and the undo path
    /// did not (aud-a26); a caller now gets the notice by calling this and cannot forget it. An
    /// exception that escapes is not announced here; both callers' catches announce it.
    ///
    /// One result is not announced: a save its caller's permission refused at the authorization re-check
    /// asked immediately before the write (<see cref="AttributeSaveResult.RecheckRefusal"/>) - a policy no
    /// longer held, or a check that could not be made. It is recorded as the refusal a page's own
    /// authorization check records, and that refusal mails nobody. What the save refuses itself at that
    /// re-check - an attribute above the operator's level, a protected account - is announced, as the same
    /// refusal is when the save's first check finds it.
    /// </remarks>
    public async Task<AttributeSaveResult> SaveAsync(
        ResolvedDirectoryPrincipal target,
        Dictionary<string, string?> proposedValues,
        string performedBy,
        string ip,
        string ticket,
        // REQUIRED and not defaulted: the servicer decision needs a real principal, and a default
        // would silently make every caller that forgot it unable to service - or invite an ambient
        // lookup, which attributes a bypass to whoever is on the thread. Null refuses.
        System.Security.Claims.ClaimsPrincipal? actingUser,
        // REQUIRED and not defaulted: what the caller's write needs of its operator - the caller's own policies
        // and whatever else it allowed the write on. This save adds its own to it - the level its changes need,
        // the servicer grant a protected account needs - and asks all of it, afresh and as one call, once the
        // object has been re-read and verified, as the last thing awaited before the write is sent. Null, or an
        // ask that throws or does not answer, refuses.
        WritePermission? permission,
        int? maxLevel = null,
        // Set by the undo path only, so the notice reads as a reversal rather than another update.
        AttributeEditReversal? reversal = null,
        // Set by the undo path: the value each attribute must still hold, on the controller the save is pinned to, for
        // the save to go on - the values the change being undone left. Null: no such check.
        IReadOnlyDictionary<string, string?>? expectedValues = null)
    {
        var result = await SaveAndAuditAsync(target, proposedValues, performedBy, ip, ticket, actingUser, permission, maxLevel,
            isReversal: reversal is not null, expectedValues);
        if (result.RecheckRefusal is not { } refusal || IsTheSavesOwn(refusal))
            await NotifyAdministratorsAsync(target, performedBy, ip, ticket, result, reversal);
        return result;
    }

    /// <summary>
    /// The highest attribute level an operator may edit now: the highest of the module's level permissions they hold,
    /// or zero. The one place a level is read from permissions, for the editor, the event log's undo and both of
    /// their re-checks.
    /// </summary>
    /// <param name="holdsPolicy">Whether the operator holds the policy named, asked of them as they are now.</param>
    public static async Task<int> MaxLevelAsync(Func<string, Task<bool>> holdsPolicy)
    {
        for (var level = 3; level >= 1; level--)
        {
            if (await holdsPolicy($"ADAttributeEditorLevel{level}"))
                return level;
        }

        return 0;
    }

    private const string ProtectedTargetRefusal = "Target is a protected principal and cannot be modified.";

    // The attributes among names that the allowlist holds, and holds only above the level given. A name the allowlist
    // does not hold at all is not a level question.
    private static List<string> AboveLevel(IEnumerable<string> names, List<EditableAttribute> allowlist, int maxLevel) =>
        names
            .Where(name => allowlist.Any(a => string.Equals(a.Name, name, StringComparison.OrdinalIgnoreCase))
                           && !allowlist.Any(a => a.Level <= maxLevel && string.Equals(a.Name, name, StringComparison.OrdinalIgnoreCase)))
            .ToList();

    private static string LevelRefusal(IEnumerable<string> aboveLevel) =>
        $"Access denied: you do not have permission to edit {string.Join(", ", aboveLevel)}.";

    /// <summary>The step of an attribute above the operator's level, wherever it is found.</summary>
    private const string LevelStep = "LevelCheck";

    /// <summary>The step of an allowlist that cannot be read, wherever it is found.</summary>
    private const string AllowlistStep = "AllowlistConfig";

    /// <summary>The step of a change the allowlist does not permit, wherever it is found.</summary>
    private const string ValidationStep = "Validation";

    private const string AllowlistCorrupt = "Attribute allowlist configuration is corrupt.";

    private static string NotInTheAllowlist(string attribute) => $"Attribute '{attribute}' is not in the allowlist.";

    // The allowlist's question, asked at the re-check of the operator as read for that ask, of the changes the write
    // is about to make - the names and the values it will write - by the rows the store gives those attributes then:
    // read afresh, past the cache, and not the ones this save read when it began. Where the save is held to a level,
    // the level the operator holds then, against those rows' levels; then every rule the save's first check applies
    // (a value that may not be cleared, its length, its pattern, its choices), by the same rows, of the rows the
    // operator may edit. An allowlist that can no longer be read, or that no longer holds an attribute, refuses as it
    // would have when the save began. Allowed, the rows are handed to decided: the write is made by them.
    private async Task<WriteRefusal?> AllowlistRefusalAsync(
        WriteAsk ask, IReadOnlyCollection<AttributeChange> changing, bool levelled, Action<List<EditableAttribute>> decided)
    {
        var rowsNow = LoadAllowlistFromDisk();
        if (rowsNow is null)
            return new WriteRefusal(AllowlistCorrupt, AllowlistStep);

        var names = changing.Select(change => change.Name).ToList();
        var gone = names.FirstOrDefault(name => !rowsNow.Any(a => string.Equals(a.Name, name, StringComparison.OrdinalIgnoreCase)));
        if (gone is not null)
            return new WriteRefusal(NotInTheAllowlist(gone), ValidationStep);

        if (levelled)
        {
            var levelNow = await MaxLevelAsync(ask.Holds);
            var aboveLevelNow = AboveLevel(names, rowsNow, levelNow);
            if (aboveLevelNow.Count > 0)
                return new WriteRefusal(LevelRefusal(aboveLevelNow), LevelStep);

            rowsNow = rowsNow.Where(a => a.Level <= levelNow).ToList();
        }

        var written = changing.ToDictionary(change => change.Name, change => change.NewValue, StringComparer.OrdinalIgnoreCase);
        if (ValidateProposedValues(written, rowsNow) is { } invalid)
            return new WriteRefusal(invalid, ValidationStep);

        decided(rowsNow);
        return null;
    }

    // What this save refuses itself - an attribute above the operator's level or no longer editable, a protected
    // account - as against what its caller's permission refuses. It is recorded and announced by the save, the same
    // way whether the save's first check found it or its re-check did.
    private static bool IsTheSavesOwn(WriteRefusal refusal) =>
        refusal.RefusedAt is LevelStep or AllowlistStep or ValidationStep || refusal.OfTheTarget;

    private async Task<AttributeSaveResult> SaveAndAuditAsync(
        ResolvedDirectoryPrincipal target,
        Dictionary<string, string?> proposedValues,
        string performedBy,
        string ip,
        string ticket,
        System.Security.Claims.ClaimsPrincipal? actingUser,
        WritePermission? permission,
        int? maxLevel,
        bool isReversal,
        IReadOnlyDictionary<string, string?>? expectedValues)
    {
        var allowlist = GetAllowlist();
        if (allowlist == null)
        {
            LogRefusal(target, performedBy, ip, ticket, AllowlistStep, AllowlistCorrupt);
            return new(false, AllowlistCorrupt, null);
        }

        // If a maxLevel is provided, filter the allowlist to enforce server-side level restrictions
        if (maxLevel.HasValue)
        {
            // aud-a28g. The editor page used to refuse an attribute above the operator's level itself,
            // before calling here, with no record. It is refused here, recorded and announced like any
            // other result, in the page's words: the attribute IS allowlisted, just not at this level.
            // A name the allowlist does not hold at all is not a level question, and stays the
            // Validation refusal below ("not in the allowlist").
            var aboveLevel = AboveLevel(proposedValues.Keys, allowlist, maxLevel.Value);
            if (aboveLevel.Count > 0)
            {
                var levelDenied = LevelRefusal(aboveLevel);
                LogRefusal(target, performedBy, ip, ticket, LevelStep, levelDenied);
                return new(false, levelDenied, null);
            }

            allowlist = allowlist.Where(a => a.Level <= maxLevel.Value).ToList();
        }

        var validationError = ValidateProposedValues(proposedValues, allowlist);
        if (validationError != null)
        {
            LogRefusal(target, performedBy, ip, ticket, ValidationStep, validationError);
            return new(false, validationError, null);
        }

        foreach (var key in proposedValues.Keys)
        {
            if (IsDenylisted(key))
            {
                var denied = $"Attribute '{key}' is on the hard denylist and cannot be modified.";
                LogRefusal(target, performedBy, ip, ticket, "Denylist", denied);
                return new(false, denied, null);
            }
        }

        var protectionResult = await _protectedPrincipalService.CheckAsync(target);
        if (protectionResult.CheckFailed)
        {
            LogRefusal(target, performedBy, ip, ticket, "ProtectedPrincipalCheck", protectionResult.Reason);
            return new(false, protectionResult.Reason, null);
        }

        // An authorised servicer may proceed. Protection is evaluated first and never weakened -
        // this only decides whether THIS operator may act on a target already known to be
        // protected. A null actingUser refuses, so any caller that does not supply one is safe.
        string? servicedNote = null;
        if (protectionResult.IsProtected)
        {
            (servicedNote, var servicerUnreadable) = ProtectedPrincipalServicing.Servicing(
                _servicers, actingUser, ServicerModuleId, protectionResult.MatchedRules);

            // A servicer entry that could not be read says nothing of the operator's grant: a check that could not be
            // made, recorded as every such check is and announced to nobody - an undo's is its own record to write.
            if (servicerUnreadable)
            {
                var notMade = ProtectedPrincipalServicing.ServicerUnreadableRefusal;
                if (!isReversal)
                {
                    LogRefusal(target, performedBy, ip, ticket, notMade);
                }

                return new(false, notMade.Message, null, RecheckRefusal: notMade);
            }

            if (servicedNote is null)
            {
                LogRefusal(target, performedBy, ip, ticket, "ProtectedPrincipalCheck", ProtectedTargetRefusal);
                return new(false, ProtectedTargetRefusal, null);
            }
        }

        var creds = await GetCredentialsAsync("attribute save");
        if (creds == null)
        {
            const string msg = "AD credentials unavailable.";
            LogRefusal(target, performedBy, ip, ticket, "GetADCredentials", msg);
            return new(false, msg, null);
        }

        if (!await _adThrottle.WaitAsync(TimeSpan.FromMinutes(2)))
        {
            const string msg = "AD service is busy.";
            LogRefusal(target, performedBy, ip, ticket, "AcquireThrottle", msg);
            return new(false, msg, null);
        }

        try
        {
            // Two halves on the pool, both blocking on the directory, with the throttle held across them. The first
            // prepares: it opens the session, re-reads and verifies the object and works out the changes. Between
            // them the operator's authorization is asked once more - after everything that takes time or can change
            // the outcome, as the last thing awaited before the write is sent.
            var (ended, prepared) = await Task.Run(() =>
                PrepareSave(target, proposedValues, creds.Value, allowlist, performedBy, ip, ticket, servicedNote, expectedValues));
            if (prepared is null)
                return ended ?? throw new InvalidOperationException("The save's preparation ended with neither a result nor a write to make.");

            using (prepared)
            {
                // Everything this write was allowed on, asked again of the operator as they are now, as one call:
                // what the caller needs of them, the changes actually being made - by the rows the allowlist gives
                // those attributes now, their levels and their rules - and, for a protected account, the servicer
                // grant, from the servicer entry as it stands now. The rows that allowed the write are the ones it is
                // made by.
                var rowsForTheWrite = allowlist;
                var needed = permission?.Also(ask => AllowlistRefusalAsync(ask, prepared.Changes, maxLevel.HasValue,
                    rows => rowsForTheWrite = rows));
                var authority = needed?.ForTarget(protectionResult.IsProtected
                    ? TargetProtection.Protected(_servicers, ServicerModuleId, protectionResult.MatchedRules, qualifier: null,
                        new WriteRefusal(ProtectedTargetRefusal, WriteRefusal.ProtectedPrincipalStep))
                    : TargetProtection.NotProtected);

                // The command is built before the ask; the write is issued on the pool, by the same thread that claims it
                // is being issued, with nothing built between the claim and the command.
                BuildTheWrite(prepared);
                var sent = await AuthorizationRecheck.SendOnPoolAsync(authority, _logger, "an attribute write",
                    () => WritePrepared(prepared, target, rowsForTheWrite, performedBy, ip, ticket, authority?.ServicedNote));
                if (sent.Refusal is { } refusal)
                {
                    // Recorded by what refused, as the same refusal is wherever it is found. What this save refuses
                    // itself is its own record, as its first check's is - for a reversal too. What the caller's
                    // permission refuses is one record for one refusal: a forward save's is the editor's own,
                    // written here; an undo's is the undo's refused record, which its caller writes from this result.
                    if (!isReversal || IsTheSavesOwn(refusal))
                    {
                        LogRefusal(target, performedBy, ip, ticket, refusal);
                    }

                    return new(false, refusal.Message, null, RecheckRefusal: refusal);
                }

                // The note of the ask that let the write go: who may service a protected account now.
                return sent.Result! with { ServicedNote = authority?.ServicedNote };
            }
        }
        finally
        {
            _adThrottle.Release();
        }
    }

    internal static bool IsDenylisted(string attributeName)
    {
        if (HardDenylistExact.Contains(attributeName))
            return true;

        foreach (var prefix in HardDenylistPrefixes)
        {
            if (attributeName.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                return true;
        }

        return false;
    }

    private AttributeLookupResult PerformLookup(string identity, (string username, string password, string domain) creds, List<EditableAttribute> allowlist)
    {
        using var runspace = CreateDirectoryRunspace();
        runspace.Open();
        using var ps = PowerShell.Create();
        ps.Runspace = runspace;

        ActiveDirectoryModuleImport.Import(ps);

        var credential = VaultCredential.ToPSCredential(creds.username, creds.password, creds.domain);
        var searchBases = GetConfiguredSearchBases();

        var escaped = ProtectedPrincipalService.EscapeLdapFilter(identity);
        var filter = $"(|(userPrincipalName={escaped})(mail={escaped})(sAMAccountName={escaped})(employeeID={escaped}))";
        var properties = GetPropertiesToLoad(allowlist);

        var allUsers = new List<PSObject>();
        var failedBases = new List<(string SearchBase, string Reason)>();

        if (searchBases.Length == 0)
        {
            ps.AddCommand("Get-ADUser")
              .AddParameter("LDAPFilter", filter)
              .AddParameter("Properties", properties)
              .AddParameter("Credential", credential)
              .AddParameter("ErrorAction", "Stop");
            allUsers.AddRange(ps.Invoke());
            ps.Commands.Clear();

            // psl-7: a record here is this read's own. The import clears the stream behind it, so a record it left
            // past -ErrorAction Stop can no longer fail the lookup in the read's name, as it did.
            if (ps.HadErrors)
            {
                var errMsg = ps.Streams.Error.FirstOrDefault()?.Exception?.Message ?? "AD query failed.";
                ps.Streams.Error.Clear();
                return new(false, errMsg, null, null, false, null, null);
            }
        }
        else
        {
            // psl-6: each base is judged on its own invocation, here, before the next one runs.
            // HadErrors describes only the most recent invocation and survives
            // Streams.Error.Clear(), so the one check that used to follow this loop saw the LAST
            // base alone: a failure there failed a lookup that had already found the user, and a
            // failure on any earlier base was lost.
            foreach (var sb in searchBases)
            {
                ps.AddCommand("Get-ADUser")
                  .AddParameter("LDAPFilter", filter)
                  .AddParameter("SearchBase", sb)
                  .AddParameter("Properties", properties)
                  .AddParameter("Credential", credential)
                  .AddParameter("ErrorAction", "SilentlyContinue");
                try
                {
                    allUsers.AddRange(ps.Invoke());

                    // Under SilentlyContinue a cmdlet's error writes no record but still sets the
                    // flag, so the flag is the evidence and a record, when there is one, the detail.
                    if (ps.HadErrors)
                        failedBases.Add((sb, ps.Streams.Error.FirstOrDefault()?.Exception?.Message ?? "the query reported an error without detail"));
                }
                catch (Exception ex)
                {
                    // A terminating error throws whatever the ErrorAction: an unreachable server,
                    // a search base that does not exist.
                    failedBases.Add((sb, ex.InnerException?.Message ?? ex.Message));
                }
                finally
                {
                    ps.Streams.Error.Clear();
                    ps.Commands.Clear();
                }
            }
        }

        var users = allUsers
            .GroupBy(u => u.Properties["ObjectGUID"]?.Value?.ToString(), StringComparer.OrdinalIgnoreCase)
            .Select(g => g.First())
            .ToList();

        if (users.Count == 0)
        {
            // Nobody found while a base did not answer: the user may be in that base, so this is a
            // lookup that could not be completed, and it says where - not "not found".
            if (failedBases.Count > 0)
                return new(false, $"AD lookup for '{identity}' could not be completed: {DescribeFailedBases(failedBases)}.", null, null, false, null, null);

            return new(false, $"User '{identity}' not found.", null, null, false, null, null);
        }

        // Found, while another base did not answer: the lookup stands and the failure is logged
        // against its base (owner's rule for psl-6). The ambiguity check below sees only the bases
        // that answered.
        if (failedBases.Count > 0)
        {
            _logger.LogWarning(
                "AD attribute lookup for {Identity} found a match, but {Count} search base(s) could not be searched: {FailedBases}",
                identity, failedBases.Count, DescribeFailedBases(failedBases));
        }

        if (users.Count > 1)
            return new(false, $"Ambiguous: '{identity}' matches {users.Count} AD users. Use a more specific identifier.", null, null, false, null, null);

        var adUser = users[0];
        var dn = adUser.Properties["DistinguishedName"]?.Value?.ToString();

        if (!IsWithinSearchBases(dn, searchBases))
        {
            return new(false, "User is outside the configured search base boundaries.", null, null, true, "Outside allowed OU scope.", null);
        }

        var principal = new ResolvedDirectoryPrincipal(
            Source: "OnPremAD",
            DisplayName: adUser.Properties["DisplayName"]?.Value?.ToString() ?? adUser.Properties["Name"]?.Value?.ToString() ?? identity,
            UserPrincipalName: adUser.Properties["UserPrincipalName"]?.Value?.ToString() ?? "",
            SamAccountName: adUser.Properties["SamAccountName"]?.Value?.ToString(),
            PrimarySmtpAddress: adUser.Properties["mail"]?.Value?.ToString(),
            DistinguishedName: dn,
            ObjectGuid: adUser.Properties["ObjectGUID"]?.Value?.ToString(),
            EntraObjectId: null,
            ObjectSid: ProtectedPrincipalService.ObjectSidOf(adUser));

        // Each value is read as the save and the read-back read it (ReadDirectoryValue). By ToString
        // a one-element collection was its type's name, in the form and in both undo conflict checks, which compare the
        // lookup's reading with the element the save's record holds - so an edit of such an attribute could never be
        // undone. Several values read as their join, a binary value as "binary (N bytes)".
        // aud-a26u. And each attribute that is not one text value is named read-only, with the reason, by the same
        // reading the save's refusal uses (NotSingleText): the page offered "a; b" and "binary (16 bytes)" as editable
        // text, and the operator learned only at save time that the editor writes neither.
        var currentValues = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        var readOnlyAttributes = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var attr in allowlist)
        {
            currentValues[attr.Name] = ReadDirectoryValue(adUser, attr.Name)?.ToString();
            if (NotSingleText(adUser, attr.Name) is { } notText)
                readOnlyAttributes[attr.Name] = $"This attribute {notText.Holds}; {RuleFor(notText)}";
        }

        return new(true, null, principal, "OnPremAD", false, null, currentValues, readOnlyAttributes);
    }

    /// <summary>Each failed search base with its reason, for the operator's message and the log (psl-6).</summary>
    private static string DescribeFailedBases(IEnumerable<(string SearchBase, string Reason)> failedBases) =>
        string.Join("; ", failedBases.Select(f => $"search base '{f.SearchBase}' failed ({f.Reason})"));

    /// <summary>
    /// The directory session of one save: its runspace and its pipeline. Closed when the half that opened it ends,
    /// unless that half hands it on to the write half, which then closes it.
    /// </summary>
    private sealed class SaveSession(Runspace runspace) : IDisposable
    {
        private bool _handedOn;

        public Runspace Runspace { get; } = runspace;
        public PowerShell Shell { get; } = PowerShell.Create();

        /// <summary>Leaves the session open past the scope that opened it; whoever holds it then closes it.</summary>
        public SaveSession HandOn()
        {
            _handedOn = true;
            return this;
        }

        public void Close()
        {
            Shell.Dispose();
            Runspace.Dispose();
        }

        /// <summary>Closes the session unless it was handed on.</summary>
        public void Dispose()
        {
            if (!_handedOn)
                Close();
        }
    }

    /// <summary>
    /// What the prepare half of a save hands its write half: the open directory session, the domain controller the
    /// save is pinned to, the object as re-read and the changes the write will make. Disposing it closes the session.
    /// </summary>
    private sealed class PreparedSave(
        SaveSession session,
        PSCredential credential,
        string server,
        string? objectGuid,
        List<AttributeChange> changes,
        IReadOnlyDictionary<string, ReadBackSyntax> syntaxes) : IDisposable
    {
        public PowerShell Shell => session.Shell;
        public PSCredential Credential { get; } = credential;
        public string Server { get; } = server;
        public string? ObjectGuid { get; } = objectGuid;
        public List<AttributeChange> Changes { get; } = changes;
        public IReadOnlyDictionary<string, ReadBackSyntax> Syntaxes { get; } = syntaxes;

        public void Dispose() => session.Close();
    }

    /// <summary>
    /// The prepare half of a save: opens the session, pins a domain controller, re-reads the object and verifies it
    /// is the one looked up, reads the schema and works out the changes. Sends no write. Answers with the save's
    /// result when it ends here - a refusal, a failed re-read, nothing to change - and the session closed; otherwise
    /// with the write to make, the session left open for <see cref="WritePrepared"/>.
    /// </summary>
    private (AttributeSaveResult? Ended, PreparedSave? Prepared) PrepareSave(
        ResolvedDirectoryPrincipal target,
        Dictionary<string, string?> proposedValues,
        (string username, string password, string domain) creds,
        List<EditableAttribute> allowlist,
        string performedBy,
        string ip,
        string ticket,
        string? servicedNote,
        IReadOnlyDictionary<string, string?>? expectedValues)
    {
        // The re-read before the write, the write, the schema read and the read-back all go to one writable domain
        // controller of the account's own domain, located for this save (PinDomainController), so each is answered by
        // the controller that took the others. When none can be located the save is refused with nothing read again and
        // nothing written: a domain name in its place would let each call reach a different controller.
        string? server = null;
        string? schemaContext = null;
        string? notPinned = null;
        string? reReadError = null;

        // Closed on every way out of this half but the last, which hands it on to the write half.
        using var session = new SaveSession(CreateDirectoryRunspace());
        var ps = session.Shell;
        PSCredential credential;
        System.Collections.ObjectModel.Collection<PSObject> reReadResult = [];

        (AttributeSaveResult? Ended, PreparedSave? Prepared) Ended(AttributeSaveResult result) => (result, null);

        // Under -ErrorAction Stop everything before the write fails by THROWING - the module missing, a domain
        // controller unreachable, access denied, and an object moved or deleted since the lookup, which Get-ADUser
        // -Identity reports by throwing rather than by returning nothing. Caught here, it gets the failed record the
        // checks below write, and a failed result SaveAsync announces.
        try
        {
            session.Runspace.Open();
            ps.Runspace = session.Runspace;

            ActiveDirectoryModuleImport.Import(ps);

            credential = VaultCredential.ToPSCredential(creds.username, creds.password, creds.domain);

            (server, schemaContext, notPinned) = PinDomainController(ps, target.DistinguishedName, credential, target.UserPrincipalName);

            if (server is not null)
            {
                ps.AddCommand("Get-ADUser")
                  .AddParameter("Identity", target.DistinguishedName)
                  .AddParameter("Properties", GetPropertiesToLoad(allowlist))
                  .AddParameter("Credential", credential)
                  .AddParameter("ErrorAction", "Stop")
                  .AddParameter("Server", server);
                reReadResult = ps.Invoke();
                // A read that reported an error has proved nothing about what the account holds, whatever row came
                // with it: a value it left out would read as empty.
                if (ps.HadErrors)
                    reReadError = ps.Streams.Error.FirstOrDefault()?.Exception?.Message ?? "Get-ADUser reported an error";
                ps.Commands.Clear();
                ps.Streams.Error.Clear();
            }
        }
        catch (Exception ex)
        {
            var reReadMsg = $"Target object could not be re-read before the write: {ex.InnerException?.Message ?? ex.Message}";
            LogAudit(target, [], performedBy, ip, ticket, false, reReadMsg);
            return Ended(new(false, reReadMsg, null));
        }

        if (server is null)
        {
            var refused = notPinned ?? NoWritableController(null);
            LogRefusal(target, performedBy, ip, ticket, ControllerLocationStep, refused);
            return Ended(new(false, refused, null, RefusedAt: ControllerLocationStep));
        }

        // Exactly one object, read without an error, decides what the write changes; anything else ends the save here.
        var unusable = reReadError
            ?? (reReadResult.Count == 1 && reReadResult[0] is not null ? null
                : reReadResult.Count == 0 ? "no object answered" : $"{reReadResult.Count} objects answered");
        if (unusable is not null)
        {
            var notRead = ReReadUnusable(server, unusable);
            LogRefusal(target, performedBy, ip, ticket, ReReadStep, notRead);
            return Ended(new(false, notRead, null, RefusedAt: ReReadStep));
        }

        var reReadUser = reReadResult[0];
        var reReadGuid = reReadUser.Properties["ObjectGUID"]?.Value?.ToString();
        // The write is sent by this objectGUID, so an object that answers with none cannot be written.
        if (string.IsNullOrEmpty(reReadGuid))
        {
            const string noGuidMsg = "The account read before the write carried no objectGUID, so the account to write cannot be established. Nothing was written.";
            LogAudit(target, [], performedBy, ip, ticket, false, noGuidMsg);
            return Ended(new(false, noGuidMsg, null));
        }

        if (!string.IsNullOrEmpty(target.ObjectGuid) && !string.Equals(reReadGuid, target.ObjectGuid, StringComparison.OrdinalIgnoreCase))
        {
            const string mismatchMsg = "Bound-object mismatch: the resolved object no longer matches the lookup snapshot.";
            LogAudit(target, [], performedBy, ip, ticket, false, mismatchMsg);
            return Ended(new(false, mismatchMsg, null));
        }

        var reReadDn = reReadUser.Properties["DistinguishedName"]?.Value?.ToString();
        if (!IsWithinSearchBases(reReadDn, GetConfiguredSearchBases()))
        {
            const string boundaryMsg = "Target is outside the configured search base boundaries. The account may have been moved since lookup.";
            LogAudit(target, [], performedBy, ip, ticket, false, boundaryMsg);
            return Ended(new(false, boundaryMsg, null));
        }

        // Each attribute is read as the read-back reads it (ReadDirectoryValue): a one-element collection is its
        // element. An attribute the save would write that holds several values is refused before the write: written
        // as one, the others would be lost, and the editor edits single-valued attributes only. Refused here rather
        // than by the allowlist's save, which cannot tell a multi-valued attribute without reading the schema - and
        // one holding a single value is safely written as one. A binary value is refused here too, as binary: the
        // editor writes text attributes only.
        var notSingleText = NotSingleTextRefusal(reReadUser, proposedValues, allowlist);
        if (notSingleText != null)
        {
            LogAudit(target, [], performedBy, ip, ticket, false, notSingleText);
            return Ended(new(false, notSingleText, null));
        }

        // Every value the caller expects, read on the controller the write goes to, before anything is decided from it:
        // one read anywhere else could be a controller the change being undone has not reached, or one that has
        // since taken a newer value.
        if (NotAsExpected(reReadUser, expectedValues, server) is { } differs)
        {
            LogRefusal(target, performedBy, ip, ticket, ExpectedValueStep, differs);
            return Ended(new(false, differs, null, RefusedAt: ExpectedValueStep));
        }

        // Each proposed attribute's syntax, from the schema the pinned DC holds, so a value is judged by
        // what the attribute is rather than by the CLR type the module hands back or a list of names.
        var syntaxes = ReadSchemaSyntaxes(ps, schemaContext, proposedValues.Keys, server, credential, target.UserPrincipalName);

        var changes = ComputeChanges(proposedValues, CurrentValues(reReadUser, allowlist), allowlist, syntaxes);
        if (changes.Count == 0)
        {
            // SaveAsync announces this result too, so it needs a record to answer to.
            LogNoChangeAudit(target, performedBy, ip, ticket, servicedNote);
            return Ended(new(true, "No changes to apply.", changes, ServicedNote: servicedNote));
        }

        return (null, new PreparedSave(session.HandOn(), credential, server, reReadGuid, changes, syntaxes));
    }

    /// <summary>
    /// The write half of a save: sends the one write <see cref="BuildTheWrite"/> built from what <see cref="PrepareSave"/>
    /// worked out, reads it back and records the outcome. Run only once the caller's authorization re-check has passed;
    /// nothing is read or built between that check and the write this sends.
    /// </summary>
    private AttributeSaveResult WritePrepared(
        PreparedSave prepared,
        ResolvedDirectoryPrincipal target,
        List<EditableAttribute> allowlist,
        string performedBy,
        string ip,
        string ticket,
        string? servicedNote)
    {
        var ps = prepared.Shell;
        var changes = prepared.Changes;

        // -ErrorAction Stop makes real Set-ADUser failures (access denied,
        // constraint violation, unreachable DC) THROW from Invoke(). Catch, audit,
        // and return a failed result; a failed mutation with no audit record
        // violates the Constitution's audit invariant.
        //
        // aud-a26g: the throw is the write's whole verdict, with no HadErrors check after it. An error
        // a command writes under -ErrorAction Stop is thrown and leaves no record in the stream, so such
        // a check could never see the write's own error - only a record something else left, an earlier
        // command's or one written past the preference, and then a write the directory had taken was
        // reported and recorded as failed, with nothing to undo. So -ErrorAction Stop is load-bearing
        // here: a non-terminating refusal is caught only because it is thrown.
        // A write that ended in an error may still have been applied - a reply lost after the change landed - so it is
        // read back on the same controller, never sent again, before it is called failed.
        string? writeError = null;
        try
        {
            ps.Invoke();
        }
        catch (Exception ex)
        {
            writeError = ex.InnerException?.Message ?? ex.Message;
        }
        finally
        {
            // The read-back below runs on this pipeline (aud-a26j): the write must not stay queued in
            // front of it, where it would run again, nor leave a record the read's error check would
            // take for its own - HadErrors stays true while one remains (psl-2). Without the clear, an
            // error written past -ErrorAction Stop turns an applied write into an unconfirmed one.
            ps.Commands.Clear();
            ps.Streams.Error.Clear();
        }

        return ConfirmedOrNot(prepared, target, allowlist, performedBy, ip, ticket, servicedNote, writeError);
    }

    /// <summary>
    /// Builds the one write <see cref="PrepareSave"/> worked out, on the save's shell, without sending it: done before
    /// the caller's last check, so all that follows that check is handing the command over (<see cref="WritePrepared"/>).
    /// </summary>
    private static void BuildTheWrite(PreparedSave prepared)
    {
        var ps = prepared.Shell;
        var credential = prepared.Credential;
        var server = prepared.Server;
        var changes = prepared.Changes;

        var replace = new Dictionary<string, object?>();
        var clear = new List<string>();

        foreach (var change in changes)
        {
            if (string.IsNullOrEmpty(change.NewValue))
                clear.Add(change.Name);
            else
                replace[change.Name] = change.NewValue;
        }

        // Single Set-ADUser call with both -Replace and -Clear to avoid partial-write risk. It names the account by the
        // objectGUID the re-read verified, as the read-back does: the DN the re-read was sent can name another account by
        // the time this is sent (the account renamed and another given its old name), the objectGUID cannot. The search
        // base was checked on the re-read; an account moved out of it after that is still written - what remains.
        ps.AddCommand("Set-ADUser")
          .AddParameter("Identity", prepared.ObjectGuid)
          .AddParameter("Credential", credential)
          .AddParameter("ErrorAction", "Stop")
          .AddParameter("Server", server);
        if (replace.Count > 0) ps.AddParameter("Replace", replace);
        if (clear.Count > 0) ps.AddParameter("Clear", clear.ToArray());
    }

    /// <summary>The read-back half of <see cref="WritePrepared"/>, once the write has been sent and raised nothing.</summary>
    private AttributeSaveResult ConfirmedOrNot(
        PreparedSave prepared,
        ResolvedDirectoryPrincipal target,
        List<EditableAttribute> allowlist,
        string performedBy,
        string ip,
        string ticket,
        string? servicedNote,
        string? writeError)
    {
        var ps = prepared.Shell;
        var credential = prepared.Credential;
        var server = prepared.Server;
        var changes = prepared.Changes;

        // Done is the attributes reading back as written, not the write raising no error: a directory that takes a
        // modify and applies nothing, or stores another value, raises none. "As written" is in the attribute's own
        // syntax: a DN in the directory's case and spacing, or a Boolean read back as True, is the value written. A
        // save not confirmed is recorded failed with no old/new pair - the event log offers no Undo of a change its
        // record cannot vouch for - and a confirmed one is recorded with the values read: what the directory holds,
        // not what was proposed.
        var (confirmError, asRead, confirmed, readFailed) = ConfirmWrite(ps, target, prepared.ObjectGuid, changes, allowlist, server, credential, prepared.Syntaxes);
        if (writeError is not null && confirmError is not null)
        {
            // The write reported an error. Not read back at all, whether it landed is not known: filed Undetermined with
            // what it tried, mailed NOT CONFIRMED, never Failed. Read back unlike what was sent, it failed, and is
            // recorded as a failed write always was.
            if (readFailed)
            {
                var notKnown = WriteOutcomeNotKnown(target.UserPrincipalName, writeError, confirmError);
                LogAudit(target, [], performedBy, ip, ticket, false, notKnown, attempted: changes, filedAs: AuditResult.Undetermined);
                return new(false, notKnown, null, ConfirmedNames: confirmed, OutcomeUnknown: true);
            }

            var failed = $"{writeError} {confirmError}";
            LogAudit(target, changes, performedBy, ip, ticket, false, failed);
            return new(false, failed, null, ConfirmedNames: confirmed);
        }

        if (writeError is not null)
        {
            var note = ConfirmedAfterWriteError(writeError);
            LogAudit(target, asRead, performedBy, ip, ticket, true, null, servicedNote, confirmedAfterError: note);
            return new(true, null, asRead, ConfirmedAfterError: note);
        }

        if (confirmError != null)
        {
            // What it tried is recorded as attempted_<name>, old and proposed, not as old_/new_ pairs:
            // a pair is what the event log offers to undo, and this change is not known to have been made. Without
            // the values a reviewer could see neither what the editor tried to set nor what the attribute held
            // before the write. The names the read-back did confirm go back with the failure, for the notice to name.
            LogAudit(target, [], performedBy, ip, ticket, false, confirmError, attempted: changes);
            return new(false, confirmError, null, ConfirmedNames: confirmed);
        }

        LogAudit(target, asRead, performedBy, ip, ticket, true, null, servicedNote);

        return new(true, null, asRead);
    }

    // The read-back and its verdict: the failure message, or the changes as read. A throw is the read's error. Both
    // failures name the object, what was sent and the domain controller asked, because the record they become has no
    // old/new pair to say it. The read is answered by the controller the write was sent to, so a value read that is
    // not the one written is not a replication delay.
    private (string? Error, List<AttributeChange> AsRead, List<string> Confirmed, bool ReadFailed) ConfirmWrite(
        PowerShell ps,
        ResolvedDirectoryPrincipal target,
        string? objectGuid,
        List<AttributeChange> written,
        List<EditableAttribute> allowlist,
        string server,
        PSCredential credential,
        IReadOnlyDictionary<string, ReadBackSyntax> syntaxes)
    {
        var asked = server;
        string? readError;
        PSObject? read = null;
        try
        {
            (readError, read) = ReadBackWrittenAttributes(ps, objectGuid, written, server, credential);
        }
        catch (Exception ex)
        {
            readError = ex.InnerException?.Message ?? ex.Message;
        }

        if (readError != null || read is null)
        {
            var failed = readError ?? "nothing was read";
            _logger.LogWarning("Set-ADUser on {Target} could not be confirmed by reading it back by objectGUID {ObjectGuid} from {Server}: {Error}", target.UserPrincipalName, objectGuid, asked, failed);
            return ($"Set-ADUser on {target.UserPrincipalName} was sent but could not be confirmed: reading {string.Join(", ", written.Select(c => c.Name))} back by objectGUID {objectGuid ?? "(none)"} from {asked} failed: {failed}", written, [], true);
        }

        // Each row's Type, by name, the first row for a name as everywhere else the allowlist is searched.
        var types = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var attribute in allowlist)
            types.TryAdd(attribute.Name, attribute.Type);

        var (unconfirmed, asRead, confirmed) = UnconfirmedWrites(written, read, types, syntaxes);
        if (unconfirmed.Count > 0)
        {
            var detail = string.Join("; ", unconfirmed);
            _logger.LogWarning("Set-ADUser on {Target} was not confirmed by reading it back by objectGUID {ObjectGuid} from {Server}: {Detail}", target.UserPrincipalName, objectGuid, asked, detail);
            var why = $"The read-back was answered by {server}, the domain controller the write was sent to.";
            return ($"Set-ADUser on {target.UserPrincipalName} was not confirmed: read back by objectGUID {objectGuid} from {asked}, {detail}. {why}", written, confirmed, false);
        }

        return (null, asRead, confirmed, false);
    }

    // aud-a26j. The written attributes, read back by the objectGUID the re-read returned for the DN the
    // write named, so the read sees that object and no other - and, since aud-a26l, sent to the server the
    // write was sent to, so it asks where the write went (the save's DC-affinity assumption); with no
    // server, unrouted as the write was. In the shape of aud-a2p's read: an error record fails it - after a
    // read, whatever left one, the answer is not known good - and exactly one object, the one written, must
    // answer.
    private static (string? Error, PSObject? Read) ReadBackWrittenAttributes(
        PowerShell ps, string? objectGuid, List<AttributeChange> written, string? server, PSCredential credential)
    {
        if (string.IsNullOrEmpty(objectGuid))
            return ("the object read before the write carried no objectGUID", null);

        ps.AddCommand("Get-ADUser")
          .AddParameter("Identity", objectGuid)
          .AddParameter("Properties", written.Select(c => c.Name).ToArray())
          .AddParameter("Credential", credential)
          .AddParameter("ErrorAction", "Stop");
        if (server is not null)
            ps.AddParameter("Server", server);
        var found = ps.Invoke();
        if (ps.HadErrors)
            return (ps.Streams.Error.FirstOrDefault()?.Exception?.Message ?? $"Get-ADUser reported an error reading {objectGuid}.", null);
        ps.Commands.Clear();

        var answered = found.Count == 1 ? found[0]?.Properties["ObjectGUID"]?.Value?.ToString() : null;
        if (answered is null || !string.Equals(answered, objectGuid, StringComparison.OrdinalIgnoreCase))
            return ($"{found.Count} object(s) answered, ObjectGUID {answered ?? "none"}", null);

        return (null, found[0]);
    }

    // aud-a26j, aud-a26l. What the write sent that the object read back does not hold, one description each,
    // and the changes as read. Each value sent is judged against the value read in the attribute's own syntax
    // (SyntaxOf): the directory hands a value back in its own form - a DN in its canonical case and spacing, a
    // Boolean as True - and the ordinal comparison this replaced failed every such save although the write had
    // landed, with no Undo and a failure notice. Never looser than the syntax: a difference of content still
    // fails. An empty value and an absent attribute are the same, the directory keeping no empty value, so a
    // clear is confirmed by an attribute that is gone. Whatever the verdict the change takes the value read -
    // what the directory holds - so the undo's conflict check, which compares the lookup's reading with it,
    // meets the same form. The allowlist arrives as each row's Type, not as the rows:
    // AllowlistConcurrentSaveTests takes a non-private method handed rows for a writer, and this reads one
    // field. Pure, for unit testing.
    internal static (List<string> Unconfirmed, List<AttributeChange> AsRead, List<string> Confirmed) UnconfirmedWrites(
        IReadOnlyList<AttributeChange> written, PSObject read, IReadOnlyDictionary<string, string> allowlistTypes,
        IReadOnlyDictionary<string, ReadBackSyntax>? schemaSyntaxes = null)
    {
        var unconfirmed = new List<string>();
        var asRead = new List<AttributeChange>();
        var confirmed = new List<string>();
        foreach (var change in written)
        {
            var value = ReadDirectoryValue(read, change.Name);
            var expected = EmptyAsAbsent(change.NewValue);
            var actual = EmptyAsAbsent(value?.ToString());
            allowlistTypes.TryGetValue(change.Name, out var type);
            if (!ReadsAsWritten(SyntaxOf(type, change.Name, value, SchemaSyntax(schemaSyntaxes, change.Name)), expected, actual, value))
            {
                unconfirmed.Add($"{change.Name} ({change.Label}) {(actual is null ? "is not set" : $"is '{actual}'")}, "
                    + $"not {(expected is null ? "cleared" : $"'{expected}'")} as written");
            }
            else
            {
                confirmed.Add(change.Name);
            }

            asRead.Add(change with { NewValue = actual });
        }

        return (unconfirmed, asRead, confirmed);
    }

    /// <summary>The syntax a value read back is judged in (aud-a26l); see <see cref="SyntaxOf"/>.</summary>
    internal enum ReadBackSyntax
    {
        Ordinal,
        PlainString,
        DistinguishedName,
        Boolean,
        Integer,
    }

    // aud-a26l. The base-schema user attributes of DN syntax an allowlist can hold. A DN is read back as a
    // string, so only the name can say one is. *Assumption, not probed*: they are DN syntax in every forest's
    // schema, being base schema. A DN-syntax attribute outside the list compares as a plain string: a loud
    // false failure on a difference of case, never a false success.
    private static readonly HashSet<string> DnValuedAttributes = new(StringComparer.OrdinalIgnoreCase)
    {
        "manager", "assistant", "secretary", "seeAlso",
    };

    // aud-a26l. The syntax, first match wins. The allowlist's Type is the editor's input kind - String or
    // Choice, all the configuration page offers - so it never names the directory's syntax; the value read and
    // the attribute's name do:
    // - a System.Boolean read is a Boolean. *Assumption, not probed*: the module returns a Boolean-syntax
    //   attribute as System.Boolean, as the editor already shows one (its ToString, True/False);
    // - an integer read is an Integer. *Assumption, not probed*: the Integer and Large Integer syntaxes come
    //   back as Int32 and Int64;
    // - a DN-valued attribute by name is a distinguished name;
    // - a String or Choice row is a plain string;
    // - any other Type, a row the configuration page cannot write, is compared ordinal and untrimmed.
    // A string is never parsed because it looks like a Boolean or a number: "007" in a string attribute is not
    // 7, and "True" in one is not true.
    //
    // Sweep-f item 27: the schema's word first. When the save read the attribute's attributeSyntax from the schema of
    // the domain controller it is pinned to (ReadSchemaSyntaxes), Boolean, Integer / Large Integer and DN syntax are
    // that, whatever CLR type the value comes back as - a string included - and every other syntax is the row's
    // string kind; only without it do the rules above decide.
    internal static ReadBackSyntax SyntaxOf(string? type, string name, object? read, ReadBackSyntax? schema = null)
    {
        if (schema is { } fromSchema)
            return fromSchema is ReadBackSyntax.Boolean or ReadBackSyntax.Integer or ReadBackSyntax.DistinguishedName
                ? fromSchema
                : type is "String" or "Choice" ? ReadBackSyntax.PlainString : ReadBackSyntax.Ordinal;
        if (read is bool)
            return ReadBackSyntax.Boolean;
        if (IntegerOf(read) is not null)
            return ReadBackSyntax.Integer;
        if (DnValuedAttributes.Contains(name))
            return ReadBackSyntax.DistinguishedName;
        if (type is "String" or "Choice")
            return ReadBackSyntax.PlainString;
        return ReadBackSyntax.Ordinal;
    }

    // aud-a26l. Whether the value read is the value written, in that syntax. Both empty is a match and one empty
    // is not. A Boolean or an integer is parsed on the side written (invariant) and compared with the typed value
    // read. A plain string is compared ordinal after trimming leading and trailing whitespace on both sides and
    // nothing else - case and inner spacing still count. *Assumption, not probed*: the directory may store a
    // string without its leading and trailing whitespace.
    internal static bool ReadsAsWritten(ReadBackSyntax syntax, string? expected, string? actual, object? read)
    {
        if (expected is null || actual is null)
            return expected is null && actual is null;

        return syntax switch
        {
            // Sweep-f item 27: by value, from whatever CLR type the module returned - System.Boolean, or its text
            // ("TRUE", "True"); an integral type of any width, or its invariant text. Never looser: a value that parses
            // to another flag or number, or does not parse, fails.
            ReadBackSyntax.Boolean => bool.TryParse(expected.Trim(), out var flag) && BooleanOf(read) == flag,
            ReadBackSyntax.Integer => long.TryParse(expected.Trim(), System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out var number)
                && (IntegerOf(read) ?? IntegerText(read)) == number,
            ReadBackSyntax.DistinguishedName => SameDistinguishedName(expected, actual),
            ReadBackSyntax.PlainString => string.Equals(expected.Trim(), actual.Trim(), StringComparison.Ordinal),
            _ => string.Equals(expected, actual, StringComparison.Ordinal),
        };
    }

    // aud-a26l. Two DNs are the same when their RDNs are, in number and in order: split at unescaped commas
    // (ServerFromDn's split, so an escaped comma stays inside its CN), each RDN trimmed and trimmed around its
    // first '=', compared OrdinalIgnoreCase - the repo's DN comparison (GroupManagementService.IsSelfNest,
    // aud-a2i's membership read). No prefix and no "contains": a DN naming a parent or a child of the object is
    // another DN. Escapes are compared as written (a hex escape is not equated with its character) and spaces
    // around a multi-valued RDN's '+' still count; either difference fails loud.
    internal static bool SameDistinguishedName(string written, string read)
    {
        var left = RelativeNames(written);
        var right = RelativeNames(read);
        return left.Length == right.Length
            && left.Zip(right).All(pair => string.Equals(pair.First, pair.Second, StringComparison.OrdinalIgnoreCase));
    }

    private static string[] RelativeNames(string dn) =>
        Regex.Split(dn, @"(?<=(?<!\\)(?:\\\\)*),")
            .Select(rdn =>
            {
                var equals = rdn.IndexOf('=');
                return equals < 0 ? rdn.Trim() : $"{rdn[..equals].Trim()}={rdn[(equals + 1)..].Trim()}";
            })
            .ToArray();

    // The integral types a value can be read back as, widened to long; null for anything else, a string included.
    private static long? IntegerOf(object? value) => value switch
    {
        sbyte v => v,
        byte v => v,
        short v => v,
        ushort v => v,
        int v => v,
        uint v => v,
        long v => v,
        ulong v when v <= long.MaxValue => (long)v,
        _ => null,
    };

    // Sweep-f item 27. A Boolean read back as System.Boolean or as its text; null for anything else.
    private static bool? BooleanOf(object? value) => value switch
    {
        bool flag => flag,
        string text when bool.TryParse(text.Trim(), out var parsed) => parsed,
        _ => null,
    };

    // Sweep-f item 27. An integer read back as invariant text; null for anything else. Reached only for an attribute the
    // schema, or an integral read, says is an integer: a string attribute's "007" is never parsed.
    private static long? IntegerText(object? value) =>
        value is string text && long.TryParse(text.Trim(), System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out var parsed)
            ? parsed
            : null;

    private static ReadBackSyntax? SchemaSyntax(IReadOnlyDictionary<string, ReadBackSyntax>? syntaxes, string name) =>
        syntaxes is not null && syntaxes.TryGetValue(name, out var syntax) ? syntax : null;

    /// <summary>
    /// The domain controller a save is pinned to: one writable controller of the domain <paramref name="distinguishedName"/>
    /// names, located on the save's session through the shared locator
    /// (<see cref="GroupManagementService.LocateWritableControllerOf"/>), the <c>-Server</c> of the re-read, the write, the
    /// schema read and the read-back. Its own RootDSE, read with the save's credential, gives the schema's naming context
    /// for the syntax read. Never throws. No server, with the refusal to give, when none is located or the one located
    /// reports itself read-only (<see cref="ReadOnlyDcCapability"/>); a RootDSE that cannot be read leaves the save on the
    /// located controller with no schema context, logged.
    /// </summary>
    private (string? Server, string? SchemaContext, string? NotPinned) PinDomainController(PowerShell ps, string? distinguishedName, PSCredential credential, string targetName)
    {
        var (controller, notLocated) = GroupManagementService.LocateWritableControllerOf(ps, distinguishedName);
        if (controller is null)
        {
            AuthorizationRecheck.Report(() => _logger.LogWarning(
                "AD attribute save for {Target}: no writable domain controller of its domain was located ({Reason}), so nothing is read again or written",
                targetName, notLocated));
            return (null, null, NoWritableController(notLocated));
        }

        // Only the directory read is inside the try: what it found is decided after it, and no log line can turn that
        // decision into "the RootDSE could not be read".
        PSObject? root = null;
        try
        {
            ps.AddCommand("Get-ADRootDSE")
              .AddParameter("Credential", credential)
              .AddParameter("ErrorAction", "Stop")
              .AddParameter("Server", controller);
            var answered = ps.Invoke();
            if (!ps.HadErrors && answered.Count == 1)
            {
                root = answered[0];
            }
            else
            {
                var why = ps.HadErrors
                    ? ps.Streams.Error.FirstOrDefault()?.Exception?.Message ?? "Get-ADRootDSE reported an error"
                    : $"{answered.Count} objects answered";
                AuthorizationRecheck.Report(() => _logger.LogWarning(
                    "AD attribute save for {Target}: the RootDSE of the domain controller {Server} could not be read ({Error}); the save stays pinned to it and the schema comparison is skipped",
                    targetName, controller, why));
            }
        }
        catch (Exception ex)
        {
            AuthorizationRecheck.Report(() => _logger.LogWarning(ex,
                "AD attribute save for {Target}: the RootDSE of the domain controller {Server} could not be read; the save stays pinned to it and the schema is not read",
                targetName, controller));
        }
        finally
        {
            ps.Commands.Clear();
            ps.Streams.Error.Clear();
        }

        if (root is not null && IsReadOnlyDomainController(root))
        {
            AuthorizationRecheck.Report(() => _logger.LogWarning(
                "AD attribute save for {Target}: the domain controller {Server} located as writable reports itself read-only, so nothing is read again or written",
                targetName, controller));
            return (null, null, ReadOnlyController(controller));
        }

        // A RootDSE that names its host names the controller that answered it: one positively not the located one means
        // the located name reaches another controller, and the write and its read-back could reach different ones.
        if (root is not null && TextOf(root.Properties["dnsHostName"]?.Value) is { } answeredBy && !SameHost(answeredBy, controller))
        {
            AuthorizationRecheck.Report(() => _logger.LogWarning(
                "AD attribute save for {Target}: the domain controller located as {Server} was answered for by {Answered}, so nothing is read again or written",
                targetName, controller, answeredBy));
            return (null, null, AnsweredByAnother(controller, answeredBy));
        }

        var schema = root is null ? null : TextOf(root.Properties["schemaNamingContext"]?.Value);
        AuthorizationRecheck.Report(() => _logger.LogInformation("AD attribute save for {Target}: pinned to domain controller {Server}", targetName, controller));
        return (controller, schema, null);
    }

    /// <summary>The step a save is refused at when no writable domain controller could be pinned: nothing was sent.</summary>
    internal const string ControllerLocationStep = GroupManagementService.ControllerLocationStep;

    /// <summary>The refusal of a save for which no writable domain controller of the account's domain was located.</summary>
    internal static string NoWritableController(string? notLocated) =>
        $"No writable domain controller of the account's domain could be located ({notLocated ?? "the locator named none"}): the save stopped before its own read of the account on the controller for the write, and nothing was written.";

    /// <summary>The account of a write that reported an error and could not then be read back.</summary>
    internal static string WriteOutcomeNotKnown(string target, string writeError, string readBack) =>
        $"Whether the change to {target} was made is NOT CONFIRMED: Set-ADUser reported an error ({writeError}) and the change "
        + $"could not be read back. {readBack} Check the account before saving again.";

    /// <summary>The sentence a save carries whose write reported an error and whose read-back shows every value written.</summary>
    internal static string ConfirmedAfterWriteError(string writeError) =>
        $"Set-ADUser reported an error ({writeError}); the change was confirmed by reading it back from the same domain controller.";

    /// <summary>The step a save is refused at when an attribute does not hold the value its caller expects: nothing was sent.</summary>
    internal const string ExpectedValueStep = "ConflictCheck";

    // The refusal for the first expected value the account, as read on the controller, does not hold - compared as the
    // event log's conflict check compares them: the text read, an empty value and an absent one alike - or null.
    private static string? NotAsExpected(PSObject read, IReadOnlyDictionary<string, string?>? expectedValues, string controller)
    {
        foreach (var (name, value) in expectedValues ?? new Dictionary<string, string?>())
        {
            var expected = EmptyAsAbsent(value);
            var held = EmptyAsAbsent(ReadDirectoryValue(read, name)?.ToString());
            if (!string.Equals(expected, held, StringComparison.Ordinal))
                return NotAsExpectedOn(controller, name, expected, held);
        }

        return null;
    }

    /// <summary>The refusal of a save whose account, read on the controller for the write, does not hold a value the caller expects.</summary>
    internal static string NotAsExpectedOn(string controller, string name, string? expected, string? held) =>
        $"Conflict on attribute '{name}': the domain controller {controller}, where the change would be written, holds "
        + $"'{held ?? "(empty)"}', not '{expected ?? "(empty)"}' as expected. Nothing was written.";

    /// <summary>The step a save is refused at when its re-read before the write gave no one usable object: nothing was sent.</summary>
    internal const string ReReadStep = "ReReadBeforeWrite";

    /// <summary>The refusal of a save whose re-read before the write reported an error or did not answer with exactly one object.</summary>
    internal static string ReReadUnusable(string controller, string why) =>
        $"The account could not be read on {controller} before the write ({why}), so what to change cannot be established. Nothing was written.";

    /// <summary>The refusal of a save whose located domain controller's RootDSE names another host.</summary>
    internal static string AnsweredByAnother(string controller, string answeredBy) =>
        $"The domain controller located as {controller} was answered for by {answeredBy}, so the write and its read-back cannot be held to one controller. Nothing was written.";

    /// <summary>
    /// Whether two host names name the same host, as DNS names: case aside, a trailing dot aside, and a name of one label
    /// the same as a longer one whose first label it is.
    /// </summary>
    internal static bool SameHost(string a, string b)
    {
        static string Plain(string name) => name.Trim().TrimEnd('.');
        var (x, y) = (Plain(a), Plain(b));
        if (string.Equals(x, y, StringComparison.OrdinalIgnoreCase))
            return true;

        static bool FirstLabelOf(string shortName, string longName) =>
            !shortName.Contains('.') && longName.StartsWith(shortName + ".", StringComparison.OrdinalIgnoreCase);
        return FirstLabelOf(x, y) || FirstLabelOf(y, x);
    }

    /// <summary>The refusal of a save whose located domain controller reports itself read-only.</summary>
    internal static string ReadOnlyController(string controller) =>
        $"The domain controller {controller} located for the account's domain reports itself read-only: the save stopped before its own read of the account on it, and nothing was written.";

    /// <summary>
    /// rev-d1. LDAP_CAP_ACTIVE_DIRECTORY_PARTIAL_SECRETS_OID: a RootDSE whose <c>supportedCapabilities</c> carries it is a
    /// read-only domain controller's (MS-ADTS 3.1.1.3.4.3.6).
    /// </summary>
    internal const string ReadOnlyDcCapability = "1.2.840.113556.1.4.1920";

    private static bool IsReadOnlyDomainController(PSObject rootDse)
    {
        var value = rootDse.Properties["supportedCapabilities"]?.Value;
        if (value is PSObject wrapped)
            value = wrapped.BaseObject;
        var capabilities = value is string single
            ? [single]
            : value is System.Collections.IEnumerable many
                ? many.Cast<object?>().Select(TextOf).Where(c => c is not null).Cast<string>()
                : Enumerable.Empty<string>();
        return capabilities.Any(c => string.Equals(c.Trim(), ReadOnlyDcCapability, StringComparison.Ordinal));
    }

    /// <summary>
    /// Sweep-f item 27. The syntax of each named attribute, from its <c>attributeSyntax</c> in the schema at
    /// <paramref name="schemaContext"/>, read on <paramref name="server"/>: 2.5.5.8 Boolean, 2.5.5.9 and 2.5.5.16
    /// Integer, 2.5.5.1 DN; any other syntax is recorded as Ordinal, meaning "none of those" (the row's string kind then
    /// decides). Never throws: an attribute missing from the answer, or a read that fails, is absent, and
    /// <see cref="SyntaxOf"/> falls back to its rules - which can only fail loud, never confirm falsely.
    /// </summary>
    private Dictionary<string, ReadBackSyntax> ReadSchemaSyntaxes(
        PowerShell ps, string? schemaContext, IEnumerable<string> names, string? server, PSCredential credential, string targetName)
    {
        var syntaxes = new Dictionary<string, ReadBackSyntax>(StringComparer.OrdinalIgnoreCase);
        var wanted = names.Where(n => !string.IsNullOrWhiteSpace(n)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        if (schemaContext is null || wanted.Count == 0)
            return syntaxes;

        try
        {
            var filter = "(|" + string.Concat(wanted.Select(n => $"(lDAPDisplayName={ProtectedPrincipalService.EscapeLdapFilter(n)})")) + ")";
            ps.AddCommand("Get-ADObject")
              .AddParameter("SearchBase", schemaContext)
              .AddParameter("LDAPFilter", filter)
              .AddParameter("Properties", new[] { "lDAPDisplayName", "attributeSyntax" })
              .AddParameter("Credential", credential)
              .AddParameter("ErrorAction", "Stop");
            if (server is not null)
                ps.AddParameter("Server", server);
            var found = ps.Invoke();
            var reported = ps.HadErrors ? ps.Streams.Error.FirstOrDefault()?.Exception?.Message ?? "Get-ADObject reported an error" : null;
            ps.Commands.Clear();
            ps.Streams.Error.Clear();
            if (reported is not null)
            {
                AuthorizationRecheck.Report(() => _logger.LogWarning(
                    "AD attribute save for {Target}: the schema syntax of {Attributes} could not be read on {Server} ({Error}); the schema comparison is skipped and the read-back judges by the values' own types",
                    targetName, string.Join(", ", wanted), server, reported));
                return syntaxes;
            }

            foreach (var entry in found)
            {
                var name = TextOf(entry?.Properties["lDAPDisplayName"]?.Value);
                var oid = TextOf(entry?.Properties["attributeSyntax"]?.Value);
                if (name is null || oid is null)
                    continue;
                syntaxes[name] = oid switch
                {
                    "2.5.5.8" => ReadBackSyntax.Boolean,
                    "2.5.5.9" or "2.5.5.16" => ReadBackSyntax.Integer,
                    "2.5.5.1" => ReadBackSyntax.DistinguishedName,
                    _ => ReadBackSyntax.Ordinal,
                };
            }
        }
        catch (Exception ex)
        {
            ps.Commands.Clear();
            ps.Streams.Error.Clear();
            _logger.LogWarning(ex, "AD attribute save for {Target}: the schema syntax of {Attributes} could not be read; the read-back judges by the values' own types", targetName, string.Join(", ", wanted));
        }

        return syntaxes;
    }

    private static string? TextOf(object? value) =>
        (value is PSObject wrapped ? wrapped.BaseObject : value)?.ToString() is { Length: > 0 } text ? text : null;

    private static string? EmptyAsAbsent(string? value) => string.IsNullOrEmpty(value) ? null : value;

    // A single-valued attribute as read, null when absent: aud-a2p's, a sibling because Conference Rooms'
    // is private - since aud-a26l the value itself rather than its text, so its type can say its syntax.
    // *Assumption, not probed*: the module answers one with its value, as this service's own reads take it
    // (Properties[..].Value). A collection is taken as its one element, so a collection-shaped answer is not
    // told as a difference; several values, joined, are not the one written. The re-read before
    // a save reads through it too, so a value is compared before the write as after it; since
    // aud-a26r the lookup does, and a binary value is named "binary (N bytes)" rather than returned - nothing compares
    // one, the refusal stopping a save of a binary attribute first, and its ToString is its type's name.
    private static object? ReadDirectoryValue(PSObject read, string name)
    {
        var items = DirectoryValues(read, name);
        return items.Count switch
        {
            0 => null,
            1 => Named(items[0]),
            _ => string.Join("; ", items.Select(v => Named(v)?.ToString())),
        };
    }

    // A binary value as the editor shows and refuses it (aud-a26r): by its length, never its bytes nor its type's name.
    private static object? Named(object? value) => value is byte[] bytes ? Binary(bytes) : value;

    private static string Binary(byte[] bytes) => $"binary ({bytes.Length} bytes)";

    // An attribute's values as read (aud-a26o): none, one, or a collection's elements, a string being one value and,
    // since aud-a26r, a byte array too - it was its bytes, each counted as a value. ReadDirectoryValue takes one value
    // from them; NotSingleTextRefusal counts them.
    private static List<object?> DirectoryValues(PSObject read, string name)
    {
        var value = Unwrapped(read.Properties[name]?.Value);
        if (value is null)
            return [];
        if (value is string or byte[])
            return [value];
        if (value is System.Collections.IEnumerable values)
            return values.Cast<object?>().Select(Unwrapped).ToList();

        return [value];
    }

    // The object's values as read (aud-a26o), by attribute: what ComputeChanges compares, each in its own syntax.
    private static Dictionary<string, object?> CurrentValues(PSObject read, List<EditableAttribute> allowlist)
    {
        var current = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);
        foreach (var attr in allowlist)
            current[attr.Name] = ReadDirectoryValue(read, attr.Name);
        return current;
    }

    // The refusal of a save that would write an attribute that is not one text value,
    // naming each under its own rule - several values (the editor writes single-valued attributes only) or a binary
    // value (it writes text attributes only) - or null. Only the attributes proposed count: one the save does not write
    // may hold what it holds. *Assumption, not probed*: the module answers an attribute holding several values with a
    // collection, one holding a single value with that value or a one-element collection, and a binary attribute with a
    // byte array. A byte array was a collection to DirectoryValues, so a binary attribute was refused as holding one
    // value per byte: safe, but the count named values it does not have. Since aud-a26u several binary values are binary
    // too - they were refused under the single-valued rule - and the lookup marks the page by the same reading.
    private static string? NotSingleTextRefusal(PSObject read, Dictionary<string, string?> proposedValues, List<EditableAttribute> allowlist)
    {
        var several = new List<string>();
        var binary = new List<string>();
        foreach (var name in proposedValues.Keys)
        {
            var attr = allowlist.FirstOrDefault(a => string.Equals(a.Name, name, StringComparison.OrdinalIgnoreCase));
            if (attr == null)
                continue;

            if (NotSingleText(read, attr.Name) is not { } notText)
                continue;

            (notText.Binary ? binary : several).Add($"'{attr.Label}' ({attr.Name}) {notText.Holds}");
        }

        var refusals = new List<string>();
        if (several.Count > 0)
            refusals.Add($"{string.Join("; ", several)}; {SingleValuedRule}");
        if (binary.Count > 0)
            refusals.Add($"{string.Join("; ", binary)}; {TextOnlyRule}");

        return refusals.Count == 0 ? null : $"{string.Join(" ", refusals)} Nothing was written.";
    }

    // The two rules a refusal and a read-only mark close with (aud-a26u, the words unchanged since aud-a26r).
    private const string SingleValuedRule = "the attribute editor writes single-valued attributes only.";

    private const string TextOnlyRule = "the attribute editor writes text attributes only.";

    // Why an attribute is not one text value: binary (the text-only rule) or several values (the single-valued rule),
    // and what it holds, in the words the refusal and the read-only mark both use.
    private readonly record struct NotText(bool Binary, string Holds);

    // One reading for the save's refusal and the lookup's read-only mark. Binary is checked
    // first, and several values that are all byte arrays are binary: counted as several before their elements were
    // looked at, they were refused under the single-valued rule, while the editor writes binary values in no number.
    private static NotText? NotSingleText(PSObject read, string name)
    {
        var values = DirectoryValues(read, name);
        if (values is [byte[] bytes])
            return new NotText(true, $"is {Binary(bytes)} in the directory");
        if (values.Count > 1 && values.All(value => value is byte[]))
            return new NotText(true, $"holds {values.Count} binary values in the directory");
        if (values.Count > 1)
            return new NotText(false, $"holds {values.Count} values in the directory");

        return null;
    }

    private static string RuleFor(NotText notText) => notText.Binary ? TextOnlyRule : SingleValuedRule;

    private static object? Unwrapped(object? value) => value is PSObject wrapped ? wrapped.BaseObject : value;

    // aud-a26o. A proposed value is a change only when the read-back would not confirm it as written: compared in the
    // attribute's own syntax (aud-a26l's SyntaxOf and ReadsAsWritten), on the value as read. Compared ordinal, an edit
    // that differed from the directory only in form - "TRUE" against a Boolean True, a DN in another case and
    // spacing, a string with spaces round it - was written, and recorded as a change whose old and new values read
    // the same. Private: the aud-a28l tripwire takes any non-private method handed allowlist rows for a writer.
    private static List<AttributeChange> ComputeChanges(
        Dictionary<string, string?> proposed,
        IReadOnlyDictionary<string, object?> current,
        List<EditableAttribute> allowlist,
        IReadOnlyDictionary<string, ReadBackSyntax>? schemaSyntaxes = null)
    {
        var changes = new List<AttributeChange>();
        foreach (var kv in proposed)
        {
            var attr = allowlist.FirstOrDefault(a => string.Equals(a.Name, kv.Key, StringComparison.OrdinalIgnoreCase));
            if (attr == null) continue;

            current.TryGetValue(kv.Key, out var read);
            var newValue = EmptyAsAbsent(kv.Value);
            var oldValue = EmptyAsAbsent(read?.ToString());

            if (!ReadsAsWritten(SyntaxOf(attr.Type, attr.Name, read, SchemaSyntax(schemaSyntaxes, attr.Name)), newValue, oldValue, read))
                changes.Add(new AttributeChange(attr.Name, attr.Label, oldValue, newValue));
        }
        return changes;
    }

    private string? ValidateProposedValues(Dictionary<string, string?> proposedValues, List<EditableAttribute> allowlist)
    {
        foreach (var kv in proposedValues)
        {
            if (IsDenylisted(kv.Key))
                return $"Attribute '{kv.Key}' is on the hard denylist and cannot be modified.";

            var attr = allowlist.FirstOrDefault(a => string.Equals(a.Name, kv.Key, StringComparison.OrdinalIgnoreCase));
            if (attr == null)
                return NotInTheAllowlist(kv.Key);

            var value = kv.Value;

            if (string.IsNullOrEmpty(value))
            {
                if (attr.Required)
                    return $"Attribute '{attr.Label}' is required and cannot be blank.";
                if (!attr.AllowClear)
                    return $"Attribute '{attr.Label}' cannot be cleared.";
                continue;
            }

            if (attr.MaxLength.HasValue && value.Length > attr.MaxLength.Value)
                return $"Attribute '{attr.Label}' exceeds maximum length of {attr.MaxLength.Value}.";

            // aud-a28e. The pattern is the allowlist's, set by an administrator, not the operator's.
            // One that does not compile (ArgumentException), or that runs past RegexTimeout on this
            // value (RegexMatchTimeoutException), used to throw out of SaveAsync ahead of LogRefusal
            // and the notice, so the attempt left no audit record. Returned as a validation error
            // HERE - the one place that knows which attribute it was - it becomes the audited
            // Validation refusal SaveAsync announces. The message blames the allowlist because the
            // operator cannot fix it and must not be left guessing at a value that was never checked.
            // It refuses: an unusable pattern is never counted as a match.
            if (!string.IsNullOrEmpty(attr.Pattern))
            {
                bool matches;
                try
                {
                    matches = Regex.IsMatch(value, attr.Pattern, RegexOptions.None, RegexTimeout);
                }
                catch (Exception ex) when (ex is ArgumentException or RegexMatchTimeoutException)
                {
                    return $"The allowlist pattern for attribute '{attr.Label}' "
                        + (ex is RegexMatchTimeoutException ? "took too long to evaluate" : "is not a valid regular expression")
                        + ", so the value could not be checked. An administrator must correct the attribute allowlist.";
                }

                if (!matches)
                    return $"Attribute '{attr.Label}' does not match the required pattern.";
            }

            if (attr.Type == "Choice")
            {
                var effective = GetEffectiveChoices(attr);
                if (effective.Length > 0 && !effective.Contains(value, StringComparer.OrdinalIgnoreCase))
                    return $"Attribute '{attr.Label}' must be one of the configured values.";
            }
        }

        return null;
    }

    /// <summary>
    /// Records an attempt that was refused before any write was tried.
    /// </summary>
    /// <remarks>
    /// Audit finding A28. Every refusal in <c>SaveAsync</c> - corrupt allowlist, an attribute above
    /// the caller's level (aud-a28g), failed validation, a denylisted attribute, a failed or blocking
    /// protected-principal check, missing credentials, a busy throttle - returned before
    /// <see cref="LogAudit"/> and so left nothing in the audit log. The operation trace saw them; the trace is diagnostic,
    /// with different retention and different readers. "Who tried to edit this protected
    /// account and was stopped?" is asked of the audit log, which did not know.
    ///
    /// <c>mutationAttempted</c> is false because that is the material difference between this
    /// row and a failed write: nothing was sent to the directory.
    /// </remarks>
    private void LogRefusal(
        ResolvedDirectoryPrincipal target,
        string performedBy,
        string ip,
        string ticket,
        string step,
        string reason) =>
        RecordRefusal(target.UserPrincipalName, performedBy, ip, ticket, step, reason);

    // A refusal of the authorization check, recorded by what refused: its step and that nothing was attempted, as
    // every refusal's row says, and - for one found at the re-check - that it was.
    private void LogRefusal(ResolvedDirectoryPrincipal target, string performedBy, string ip, string ticket, WriteRefusal refusal) =>
        _audit.LogModuleAction(
            performedBy, ip, "ADAttributeEdit_Refused", "ADAttributeEditor", target.UserPrincipalName, false, ticket,
            refusal.Recorded, refusal.Extra());

    private void RecordRefusal(string target, string performedBy, string ip, string ticket, string step, string reason)
    {
        _audit.LogModuleAction(
            performedBy,
            ip,
            "ADAttributeEdit_Refused",
            "ADAttributeEditor",
            target,
            false,
            ticket,
            reason,
            SelfGrantRefusalRecord.RefusalExtra(step));
    }

    /// <summary>
    /// Records a save the editor page refused before it called <see cref="SaveAsync"/> (aud-a28g).
    /// </summary>
    /// <remarks>
    /// The record <see cref="LogRefusal"/> writes, so a page refusal and a service refusal read the same
    /// in the Admin Event Log. Public because the page writes it: its authorization re-check and its
    /// no-looked-up-user check stay on the page, which holds the principal and the panel, and SaveAsync
    /// - which records everything it returns - is never reached. A null target is recorded as
    /// <c>(none)</c>. Never throws: an audit sink that fails is logged, and must not turn a refusal into
    /// an exception the page's catch would then record a second time.
    /// </remarks>
    public void LogSaveRefused(
        ResolvedDirectoryPrincipal? target, string performedBy, string ip, string ticket, string refusedAt, string reason)
    {
        try
        {
            RecordRefusal(target?.UserPrincipalName ?? "(none)", performedBy, ip, ticket, refusedAt, reason);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Audit failed for an attribute save the editor page refused");
        }
    }

    /// <summary>
    /// Records a save that ended in an exception <see cref="SaveAsync"/> did not return (aud-a28g).
    /// </summary>
    /// <remarks>
    /// The failed <c>ADAttributeEditor_Update</c> the aud-a28c catch writes, with no changes and the
    /// target's GUID when known, but not its write-completed trace step: the page cannot know how far
    /// the save got. For the same reason it carries neither refusal field - the write may have been
    /// reached - so it can never be read as "nothing was tried". Never throws, like
    /// <see cref="LogSaveRefused"/>.
    /// </remarks>
    public void LogSaveFailed(ResolvedDirectoryPrincipal target, string performedBy, string ip, string ticket, string reason)
    {
        try
        {
            var extra = string.IsNullOrWhiteSpace(target.ObjectGuid)
                ? null
                : new Dictionary<string, object?> { ["targetObjectGuid"] = target.ObjectGuid };
            _audit.LogADAttributeEdit(performedBy, ip, target.UserPrincipalName, [], false, ticket, reason, extra);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Audit failed for an attribute save that threw");
        }
    }

    private void LogAudit(ResolvedDirectoryPrincipal target, List<AttributeChange> changes, string performedBy, string ip, string ticket, bool success, string? errorDetail, string? servicedNote = null, List<AttributeChange>? attempted = null,
        AuditResult? filedAs = null, string? confirmedAfterError = null)
    {
        var changedAttrs = changes.Select(c => c.Name).ToArray();
        var details = new Dictionary<string, object?>
        {
            ["target"] = target.UserPrincipalName,
            ["changedAttributes"] = changedAttrs,
            ["changes"] = changes.Select(c => new { c.Name, c.OldValue, c.NewValue }).ToArray()
        };
        // aud-a28o. An unconfirmed save hands its changes here as attempted, beside an empty list of changes
        // made: listed on its trace step, and recorded below as attempted_<name>.
        if (attempted is not null)
            details["attemptedChanges"] = attempted.Select(c => new { c.Name, c.OldValue, ProposedValue = c.NewValue }).ToArray();

        _operationTrace.Step("AttributeWriteCompleted", success ? "Success" : filedAs == AuditResult.Undetermined ? "Undetermined" : "Failed", details: details);

        // Audit finding A9. The UPN is a label and can be reassigned to a different person;
        // the GUID cannot. Undo resolves this record back to an object, so without the GUID
        // there is nothing for it to prove it reached the same one. Recorded here so the undo
        // path has an immutable id to check - and so that a record WITHOUT one is detectable
        // as older rather than indistinguishable from a verified match.
        var extra = ProtectedPrincipalServicing.Extra(servicedNote) ?? new Dictionary<string, object?>();
        if (!string.IsNullOrWhiteSpace(target.ObjectGuid))
            extra["targetObjectGuid"] = target.ObjectGuid;
        // A nested object rather than two fields: the JSONL writer drops a null field at the top level and keeps
        // one inside an object, so a clear's proposed value reads as null instead of vanishing.
        foreach (var change in attempted ?? [])
            extra[$"attempted_{change.Name}"] = new Dictionary<string, object?> { ["old"] = change.OldValue, ["proposed"] = change.NewValue };
        if (confirmedAfterError is not null)
            extra["confirmedAfterError"] = confirmedAfterError;

        _audit.LogADAttributeEdit(performedBy, ip, target.UserPrincipalName, changes, success, ticket, errorDetail, extra: extra, filedAs: filedAs);
    }

    private const string NoChangeNeeded =
        "No change was needed: the directory already held the requested values, so nothing was written.";

    /// <summary>
    /// Records a save that found nothing to change (aud-a26d).
    /// </summary>
    /// <remarks>
    /// SaveAsync announces every result it returns (aud-a26b), this one included, so without this
    /// administrators were sent an <c>ADAttributeEditor_Update</c> notice that nothing in the audit
    /// log answered to. The record is that action, successful, with no changes, and
    /// <c>mutationAttempted</c> false because nothing was sent to the directory - the session only
    /// re-read the target. With no old_/new_ pair it offers no undo. Not <see cref="LogAudit"/>,
    /// whose trace step says a write completed.
    /// </remarks>
    private void LogNoChangeAudit(ResolvedDirectoryPrincipal target, string performedBy, string ip, string ticket, string? servicedNote)
    {
        var extra = ProtectedPrincipalServicing.Extra(servicedNote) ?? new Dictionary<string, object?>();
        if (!string.IsNullOrWhiteSpace(target.ObjectGuid))
            extra["targetObjectGuid"] = target.ObjectGuid;
        extra["mutationAttempted"] = false;
        extra["detail"] = NoChangeNeeded;

        _audit.LogADAttributeEdit(performedBy, ip, target.UserPrincipalName, [], true, ticket, extra: extra);
    }

    /// <summary>The forward notice's <c>Changed</c> row when the save found nothing to change.</summary>
    internal const string NothingNeededChanging = "(none - the directory already held the requested values)";

    /// <summary>
    /// Tells administrators how one save ended (aud-a26b). SaveAsync calls this once for every
    /// result it returns.
    /// </summary>
    /// <remarks>
    /// The forward notice keeps the action and rows the page used to send. <c>Changed</c> names
    /// what was actually applied, which only this service knows; the page could only name what it
    /// asked for. A reversal is announced with the undo's content instead
    /// (<see cref="AttributeEditReversal"/>).
    ///
    /// A failed send is logged and swallowed. The directory has been written, or deliberately not,
    /// and the audit record exists either way; a mail server being down must not change the result
    /// the caller is given.
    /// </remarks>
    private async Task NotifyAdministratorsAsync(
        ResolvedDirectoryPrincipal target,
        string performedBy,
        string ip,
        string ticket,
        AttributeSaveResult result,
        AttributeEditReversal? reversal)
    {
        var error = result.Success ? null : result.Error;
        try
        {
            if (reversal is not null)
            {
                await _email.SendAdminNotificationAsync(
                    performedBy, ip, AttributeEditReversal.NoticeAction, result.Success, ticket,
                    reversal.NoticeDetails(result.Success, error,
                        result.Success ? (result.AppliedChanges ?? []).Select(change => change.Name).ToList() : result.ConfirmedNames), error,
                    outcomeUnknown: result.OutcomeUnknown);
                return;
            }

            var details = new Dictionary<string, string> { ["Target"] = target.UserPrincipalName };
            if (result.Success)
            {
                details["Changed"] = result.AppliedChanges is { Count: > 0 } applied
                    ? string.Join(", ", applied.Select(c => c.Name))
                    : NothingNeededChanging;
            }
            else
            {
                details["Error"] = error ?? "Unknown";
            }

            if (result.ConfirmedAfterError is { } confirmedAfterError)
                details["Note"] = confirmedAfterError;

            await _email.SendAdminNotificationAsync(
                performedBy, ip, "ADAttributeEditor_Update", result.Success, ticket, details, error,
                outcomeUnknown: result.OutcomeUnknown);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Email notification failed for AD attribute edit of {Target}", target.UserPrincipalName);
        }
    }

    private string[] GetConfiguredSearchBases()
    {
        var config = _moduleConfig.GetValue("ADAttributeEditor", "DefaultSearchBase");
        if (string.IsNullOrWhiteSpace(config))
            return [];
        return config.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
    }

    private static bool IsWithinSearchBases(string? dn, string[] searchBases)
    {
        if (searchBases.Length == 0 || string.IsNullOrEmpty(dn))
            return true;
        return searchBases.Any(sb =>
            dn.EndsWith("," + sb, StringComparison.OrdinalIgnoreCase) ||
            string.Equals(dn, sb, StringComparison.OrdinalIgnoreCase));
    }

    private static string[] GetPropertiesToLoad(List<EditableAttribute> allowlist)
    {
        var props = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "DisplayName", "UserPrincipalName", "SamAccountName",
            "mail", "DistinguishedName", "ObjectGUID", "Name",
            "objectSid", // rev-b2: the protection check compares protected user rows by SID
        };
        foreach (var attr in allowlist)
            props.Add(attr.Name);
        return props.ToArray();
    }

    private sealed class AttributeAllowlistFile
    {
        public AttributeAllowlistEntry[]? Attributes { get; set; }
    }

    private sealed class AttributeAllowlistEntry
    {
        public string Name { get; set; } = "";
        public string Label { get; set; } = "";
        public string Type { get; set; } = "String";
        public string[]? Choices { get; set; }
        public bool Required { get; set; }
        public bool AllowClear { get; set; }
        public int? MaxLength { get; set; }
        public string? Pattern { get; set; }
        public int Level { get; set; } = 1;
    }
}
