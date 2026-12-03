using System.Globalization;
using System.Text.Json;
using ExchangeAdminWeb.Services.Storage;

namespace ExchangeAdminWeb.Services;

/// <summary>What one Verify action did: whether it landed, what the admin is told, and the write's outcome when one ran.</summary>
internal sealed record VerifyActionResult(bool Succeeded, string Message, VerifyWriteOutcome? Outcome = null);

/// <summary>
/// What became of a Verify press's record: refused, with nothing written; or written, with whether its summary - the pane's
/// last-verified line - was saved. Its audit row is written either way once the press is allowed.
/// </summary>
internal readonly record struct VerifyPressRecord(WriteRefusal? Refusal, bool SummarySaved);

/// <summary>
/// docs/DirectoryObjectVerify-Plan.md C.2. The Fix, Remove and Ignore actions of the Admin Settings Protected Principals
/// pane's Verify results (A1/A2), each a direct primitive - none goes through the pane's whole-store save.
/// </summary>
/// <remarks>
/// <para><b>Authorization, fresh at every click (R3), and asked again as the last step before each write.</b> The page states
/// what a click is allowed on - the <c>AdminSettings</c> policy - as a <see cref="WritePermission"/>, asks it first, and hands
/// this service the <see cref="WriteAuthority"/> made from it; the service asks nothing on its own. Every write - each
/// attempt of an action, the retry after the ignore list changed included, and a press's record - is issued through
/// <see cref="AuthorizationRecheck.SendOnPoolAsync{T}"/>, which asks that authority immediately before it. A refusal there is
/// recorded as one (<see cref="SettingsSaveAudit.LogSettingsSaveRefused(AuditService, ILogger, string, string, string, WriteRefusal, string?, IReadOnlyCollection{string}?)"/>),
/// and nothing is written.</para>
/// <para><b>The action must be one the finding offers</b> (<see cref="IVerifyStoreAdapter.ActionsFor"/>): an Ignore of a
/// not-converted or unreadable row is refused here as well as never offered.</para>
/// <para><b>Snapshot version.</b> Every write checks, under the write lock, that the rules are still the version the item was
/// read with, and refuses otherwise ("the entry has changed since Verify ran; run Verify again"). Remove, Replace and Ignore
/// also compare-and-swap the ignore list against the value read beside the item; a list changed since is read again and the
/// write tried once more, and a second mismatch is refused (B.3).</para>
/// <para><b>Audit, success and refusal separately.</b> A landed action writes <see cref="AuditService.LogSettingsChange"/> under
/// <see cref="Section"/> with the rows it changed and <c>{finding, observed, action}</c>; a refusal writes
/// <see cref="SettingsSaveAudit.LogSettingsSaveRefused"/>, a failure <see cref="SettingsSaveAudit.LogSettingsSaveException"/>.
/// A Verify press writes one <see cref="AuditService.LogSettingsChange"/> row with its counts, and whether its last-verified
/// line was saved.</para>
/// </remarks>
internal sealed class ProtectedPrincipalVerifyActions
{
    /// <summary>The audit section of every Verify record of this store.</summary>
    public const string Section = "Verify:" + VerifyIgnoreList.ProtectedPrincipalsStore;

    /// <summary>What a refused write whose item is stale says.</summary>
    public const string ChangedSinceVerify = "The entry has changed since Verify ran; run Verify again. Nothing was changed.";

    /// <summary>What a refused Verify press adds to the refusal when nothing was read: nothing was verified.</summary>
    public const string NothingVerified = " Nothing was verified.";

    /// <summary>What a press refused at its record says after the refusal: what it read is not shown, and it is not recorded.</summary>
    public const string PressNotRecorded = " Verify's findings are not shown, and this press was not recorded.";

    /// <summary>What a press whose findings are shown says when its summary, the pane's last-verified line, could not be saved.</summary>
    public const string SummaryNotSaved =
        "Verify ran and its findings are shown, but its summary could not be saved: the last-verified line stored before this press still stands.";

    /// <summary>The field of a press's audit row that says whether its summary, the last-verified line, was saved.</summary>
    public const string SummarySavedKey = "summarySaved";

    private readonly ProtectedPrincipalService _service;
    private readonly AuditService _audit;
    private readonly ILogger _logger;
    private readonly IVerifyStoreAdapter _adapter = new ProtectedPrincipalVerifyAdapter();

    public ProtectedPrincipalVerifyActions(ProtectedPrincipalService service, AuditService audit, ILogger logger)
    {
        _service = service;
        _audit = audit;
        _logger = logger;
    }

    /// <summary>
    /// What a Verify press refused at its first ask, before anything was read, says: the refusal, and that nothing was
    /// verified - except a check that could not be made, whose shared words already say nothing was written.
    /// </summary>
    public static string PressRefused(WriteRefusal refusal) =>
        refusal.CouldNotBeMade ? refusal.Message : refusal.Message + NothingVerified;

    /// <summary>
    /// A refusal at the ask of an action's second attempt, made after the first came back <see cref="VerifyWriteStatus.IgnoresChanged"/>:
    /// that status is thrown inside the first attempt's own write transaction, which is rolled back whole, so the first
    /// attempt wrote nothing and the refusal says nothing was written - also where the shared words for a check that could
    /// not be made, once a write had been claimed, would not say it.
    /// </summary>
    internal static WriteRefusal AtTheRetry(WriteRefusal refusal) =>
        refusal.Message == AuthorizationRecheck.UnreadableAfterAWrite ? refusal with { Message = AuthorizationRecheck.UnreadableNothingWritten } : refusal;

    /// <summary>Rename (LabelDrift): the row's label and its companion become the object's current name (B.5).</summary>
    public Task<VerifyActionResult> RenameAsync(WriteAuthority authority, string performedBy, string ip, VerifyItem item, VerifyFinding finding) =>
        RunAsync(authority, performedBy, ip, item, finding, VerifyAction.Rename, ignoresRaw: null, (repository, _) =>
            item.Identifier is { } identifier && !string.IsNullOrWhiteSpace(finding.Detail)
                ? repository.RewriteLabel(item.RowKey, identifier, finding.Detail, item.SnapshotVersion)
                : new VerifyWriteOutcome(VerifyWriteStatus.RowChanged, null, null, null, null));

    /// <summary>Convert (NotConverted, convertible): the row stored by name gets the identifier row its resolution found.</summary>
    public Task<VerifyActionResult> ConvertAsync(WriteAuthority authority, string performedBy, string ip, VerifyItem item, VerifyFinding finding) =>
        RunAsync(authority, performedBy, ip, item, finding, VerifyAction.Convert, ignoresRaw: null, (repository, _) =>
            finding.Resolution is { Kind: VerifyResolutionKind.Convertible, IdKind: { } idKind, Identifier: { } identifier }
                ? repository.ConvertRow(new ProtectedPrincipalIdConversion(item.RowKey, item.StoredValue, idKind, identifier), item.SnapshotVersion)
                : new VerifyWriteOutcome(VerifyWriteStatus.RowChanged, null, null, null, null));

    /// <summary>Remove: the row, its companion and its ignore entries, in one transaction.</summary>
    public Task<VerifyActionResult> RemoveAsync(
        WriteAuthority authority, string performedBy, string ip, VerifyItem item, VerifyFinding finding, string? ignoresRaw) =>
        RunAsync(authority, performedBy, ip, item, finding, VerifyAction.Remove, ignoresRaw, (repository, ignores) =>
            repository.RemoveWithCompanionAndIgnores(new VerifyRowRef(item.RowKey, item.StoredValue), item.SnapshotVersion, ignores));

    /// <summary>
    /// Replace: the row gives way, in place, to <paramref name="newRow"/> - the picked object, validated by the caller as an
    /// Add is - with <paramref name="newCompanion"/>; the old row's ignore entries go in the same transaction.
    /// </summary>
    public Task<VerifyActionResult> ReplaceAsync(
        WriteAuthority authority, string performedBy, string ip, VerifyItem item, VerifyFinding finding,
        string newRow, string? newCompanion, string? ignoresRaw) =>
        RunAsync(authority, performedBy, ip, item, finding, VerifyAction.Replace, ignoresRaw, (repository, ignores) =>
            repository.ReplaceWithCompanionAndIgnores(new VerifyRowRef(item.RowKey, item.StoredValue), newRow, newCompanion, item.SnapshotVersion, ignores),
            replacement: newRow);

    /// <summary>Ignore: records the finding in the ignore list after checking the row under the write lock; changes no rule.</summary>
    public Task<VerifyActionResult> IgnoreAsync(
        WriteAuthority authority, string performedBy, string ip, VerifyItem item, VerifyFinding finding, string? ignoresRaw)
    {
        var entry = new VerifyIgnoreEntry(item.Store, item.RowKey, item.IdentifierOrText, finding.Kind.ToString(), finding.Observed,
            performedBy, DateTime.UtcNow.ToString("O"));
        return RunAsync(authority, performedBy, ip, item, finding, VerifyAction.Ignore, ignoresRaw, (repository, ignores) =>
            repository.AddVerifyIgnore(new VerifyRowRef(item.RowKey, item.StoredValue), entry, item.SnapshotVersion, ignores));
    }

    /// <summary>
    /// Records a completed press - one success audit row with the counts, and the store's <c>verify_last</c> (plain set,
    /// display-only) - once <paramref name="authority"/> allows it, asked as the last step before the record is written: the line
    /// first, then the row, which says whether the line was saved. Refused, the refusal is recorded as one and nothing else is
    /// written.
    /// </summary>
    public async Task<VerifyPressRecord> RecordPressAsync(WriteAuthority authority, string performedBy, string ip, VerifyReport report)
    {
        var sent = await AuthorizationRecheck.SendOnPoolAsync(authority, _logger, "a Verify press record",
            () => RecordPress(performedBy, ip, report));
        if (sent.Refusal is not { } refused)
            return new VerifyPressRecord(null, sent.Result);

        _audit.LogSettingsSaveRefused(_logger, performedBy, ip, Section, refused);
        return new VerifyPressRecord(refused, SummarySaved: false);
    }

    // The store's last-verified line, then one success audit row with the counts that says whether that line was saved.
    // True when the line was saved. Never throws.
    private bool RecordPress(string performedBy, string ip, VerifyReport report)
    {
        var summarySaved = false;
        try
        {
            _service.WriteVerifyLast(VerifyIgnoreList.ProtectedPrincipalsStore, new VerifyLastEntry(
                report.At.UtcDateTime.ToString("O"), performedBy, report.Total, report.Findings, report.Ignored, report.Unreadable));
            summarySaved = true;
        }
        catch (Exception ex)
        {
            // The press still verified; the line stored before it stands, and the row and the page say so.
            _logger.LogWarning(ex, "The last-verified line of the protected principals could not be stored");
        }

        try
        {
            _audit.LogSettingsChange(performedBy, ip, Section, [], [], new Dictionary<string, object?>
            {
                ["action"] = "Verify",
                ["total"] = report.Total,
                ["verified"] = report.Verified,
                ["findings"] = report.Findings,
                ["ignored"] = report.Ignored,
                ["unreadable"] = report.Unreadable,
                [SummarySavedKey] = summarySaved,
            });
        }
        catch (Exception ex) { _logger.LogError(ex, "Audit failed for a Verify press of the protected principals"); }

        return summarySaved;
    }

    // The page asked the click's permission first; this is its write. Each attempt is asked again as its last step.
    private async Task<VerifyActionResult> RunAsync(
        WriteAuthority authority, string performedBy, string ip, VerifyItem item, VerifyFinding finding, VerifyAction action,
        string? ignoresRaw, Func<ProtectedPrincipalRepository, string?, VerifyWriteOutcome> write, string? replacement = null)
    {
        if (!string.Equals(item.Store, _adapter.Store, StringComparison.Ordinal) || !_adapter.ActionsFor(item, finding).Contains(action))
        {
            var message = $"Not done: {action} is not offered for an entry that is {finding.Kind}. Nothing was changed.";
            _audit.LogSettingsSaveRefused(_logger, performedBy, ip, Section, "NotOffered", message);
            return new VerifyActionResult(false, message);
        }

        var described = $"a protected principals Verify {action}";
        SentWrite<VerifyWriteOutcome> sent;
        try
        {
            sent = await AuthorizationRecheck.SendOnPoolAsync(authority, _logger, described,
                () => _service.ApplyVerifyWrite(repository => write(repository, ignoresRaw)));
            if (sent.Result is { Status: VerifyWriteStatus.IgnoresChanged })
            {
                // B.3: the list changed since it was read beside the item - by another admin, or the other instance - and the
                // first attempt wrote nothing. The list is read again and the write rebuilt with it first; then the permission
                // is asked again, as the retry's last step; the write re-checks the rules' version and the row itself.
                var fresh = _service.ReadForVerify()?.IgnoresRaw;
                sent = await AuthorizationRecheck.SendOnPoolAsync(authority, _logger, described,
                    () => _service.ApplyVerifyWrite(repository => write(repository, fresh)));
                if (sent.Refusal is { } atTheRetry)
                    sent = new SentWrite<VerifyWriteOutcome>(AtTheRetry(atTheRetry), null);
            }
        }
        catch (Exception ex)
        {
            var failure = _audit.LogSettingsSaveException(_logger, performedBy, ip, Section, ex, $"Not done: {ex.Message}");
            return new VerifyActionResult(false, failure);
        }

        if (sent.Refusal is { } refused)
        {
            _audit.LogSettingsSaveRefused(_logger, performedBy, ip, Section, refused);
            return new VerifyActionResult(false, refused.Message);
        }

        var outcome = sent.Result!;
        if (outcome.Status != VerifyWriteStatus.Written)
        {
            var message = outcome.Status switch
            {
                VerifyWriteStatus.StoreUnreadable => "Not done: the protection rules could not be read under the lock. Nothing was changed.",
                VerifyWriteStatus.IgnoresChanged => "Not done: the ignore list changed again while this was being written - by another administrator, or on the other instance. Nothing was changed. Run Verify again.",
                VerifyWriteStatus.IgnoresUnreadable => "Not done: the stored ignore list cannot be read, so nothing can be added to it. Nothing was changed.",
                _ => ChangedSinceVerify,
            };
            _audit.LogSettingsSaveRefused(_logger, performedBy, ip, Section, outcome.Status.ToString(), message);
            return new VerifyActionResult(false, message, outcome);
        }

        try
        {
            var extra = new Dictionary<string, object?>
            {
                ["action"] = action.ToString(),
                ["finding"] = finding.Kind.ToString(),
                ["observed"] = finding.Observed,
                ["row"] = $"{item.RowKey}:{item.StoredValue}",
            };
            if (replacement is not null)
                extra["replacement"] = replacement;

            if (action == VerifyAction.Ignore)
                _audit.LogSettingsChange(performedBy, ip, Section, [], [$"Ignored {item.RowKey}:{item.IdentifierOrText} {finding.Kind} ({finding.Observed})"], extra);
            else
                _audit.LogSettingsChange(performedBy, ip, Section, RuleEntries(outcome.Before), RuleEntries(outcome.After), extra);
        }
        catch (Exception ex) { _logger.LogError(ex, "Audit failed for a Verify {Action} of the protected principals", action); }

        return new VerifyActionResult(true, SuccessText(action, item, finding), outcome);
    }

    /// <summary>
    /// The report after one landed action (<paramref name="acted"/>, <paramref name="outcome"/>): the acted row leaves it - its row
    /// changed - unless it was ignored, when it stays as ignored; every other row the write left stored exactly as read keeps its
    /// finding at the write's new version - the write read those rows back under its own lock, so they are what the store now
    /// holds - and any row the write did not leave leaves the report. A refused outcome changes nothing.
    /// </summary>
    internal static VerifyReport Rebase(VerifyReport report, VerifyItemResult acted, VerifyWriteOutcome outcome)
    {
        if (outcome.Status != VerifyWriteStatus.Written || outcome.After is not { } after || outcome.AfterVersion is not { } version)
            return report;

        var stored = ProtectedPrincipalVerifyAdapter.ItemsFrom(after, version)
            .Select(i => (i.RowKey, i.StoredValue))
            .ToHashSet();
        VerifyIgnoreList.TryParse(outcome.AfterIgnores, out var ignores);

        var results = new List<VerifyItemResult>(report.Results.Count);
        foreach (var r in report.Results)
        {
            if (!stored.Contains((r.Item.RowKey, r.Item.StoredValue)))
                continue;

            var item = r.Item with { SnapshotVersion = version };
            if (ReferenceEquals(r, acted))
            {
                var entry = ignores.FirstOrDefault(e => VerifyIgnoreList.Matches(
                    e, item.Store, item.RowKey, item.IdentifierOrText, r.Finding.Kind.ToString(), r.Finding.Observed));
                if (entry is not null)
                    results.Add(new VerifyItemResult(item, VerifyFinding.Ignored(r.Finding, entry)));
                continue;
            }

            results.Add(r with { Item = item });
        }

        return report with { Results = results };
    }

    private static string SuccessText(VerifyAction action, VerifyItem item, VerifyFinding finding) => action switch
    {
        VerifyAction.Rename => $"Renamed '{item.Label}' to '{finding.Detail}'. In effect now.",
        VerifyAction.Convert => $"Converted '{item.Label}' to its identifier. In effect now.",
        VerifyAction.Remove => $"Removed '{(item.Label.Length > 0 ? item.Label : item.StoredValue)}'. In effect now.",
        VerifyAction.Replace => $"Replaced '{(item.Label.Length > 0 ? item.Label : item.StoredValue)}'. In effect now.",
        VerifyAction.Ignore => $"Ignored '{finding.Kind}' for '{(item.Label.Length > 0 ? item.Label : item.StoredValue)}'.",
        _ => "Done.",
    };

    /// <summary>Every row as <c>kind:value</c>, so the record lists what the action added and removed.</summary>
    internal static string[] RuleEntries(ProtectedPrincipalData? rules) =>
        rules is null
            ? []
            : rules.Users.Select(v => "user:" + v)
                .Concat(rules.Groups.Select(v => "group:" + v))
                .Concat(rules.OrganizationalUnits.Select(v => "ou:" + v))
                .Concat(rules.SamAccountNamePatterns.Select(v => "sam_pattern:" + v))
                .Concat(rules.GroupTargets.Select(v => "group_target:" + v))
                .Concat(rules.UserIds.Select(v => "user_sid:" + v))
                .Concat(rules.GroupIds.Select(v => "group_sid:" + v))
                .Concat(rules.OuIds.Select(v => "ou_guid:" + v))
                .ToArray();
}

/// <summary>The last Verify of one store (plan C.1): when, by whom, and its counts. Display-only.</summary>
internal sealed record VerifyLastEntry(string At, string By, int Total, int Findings, int Ignored, int Unreadable)
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    /// <summary>The line a pane shows for it: the time on this server's clock to the minute, or as stored when it cannot be read.</summary>
    public string Summary() =>
        $"Last verified {(DateTimeOffset.TryParse(At, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var at) ? at.ToLocalTime().ToString("yyyy-MM-dd HH:mm") : At)} "
        + $"by {By}: {Total} entries, {Findings} findings, {Ignored} ignored, {Unreadable} could not be verified.";

    /// <summary>The stored <c>verify_last</c> map, store to entry; an empty map when unset or unreadable (display-only).</summary>
    public static Dictionary<string, VerifyLastEntry> ParseMap(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return new(StringComparer.Ordinal);
        try
        {
            var map = JsonSerializer.Deserialize<Dictionary<string, VerifyLastEntry>>(raw, Json);
            return map is null ? new(StringComparer.Ordinal) : new(map.Where(kv => kv.Value is not null), StringComparer.Ordinal);
        }
        catch (JsonException)
        {
            return new(StringComparer.Ordinal);
        }
    }

    public static string SerializeMap(Dictionary<string, VerifyLastEntry> map) => JsonSerializer.Serialize(map, Json);
}
