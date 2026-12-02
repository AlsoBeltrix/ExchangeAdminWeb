using ExchangeAdminWeb.Models;

namespace ExchangeAdminWeb.Services;

/// <summary>
/// One access right's fate in a multi-right permission operation.
/// </summary>
/// <param name="Right">"FullAccess" or "SendAs".</param>
/// <param name="Error">null when the right was applied; the failure text otherwise.</param>
/// <param name="Unconfirmed">
/// aud-a70 (14). The right's command was sent and its session failed before Exchange answered: whether it took is unknown.
/// False for a right Exchange refused - it answered - and for one that never reached Exchange.
/// </param>
/// <param name="Unchanged">
/// Sweep item 21. The right succeeded and Exchange warned that it changed nothing: already in place for a grant, already
/// absent for a removal (<see cref="ExchangeNoChangeWarning"/>). Still a success, still in the applied rights; a bulk run
/// tells nobody of it.
/// </param>
public sealed record RightOutcome(string Right, string? Error, bool Unconfirmed = false, bool Unchanged = false)
{
    public bool Succeeded => Error is null;

    /// <summary>
    /// A failed right whose error names no refusal by Exchange and shows no lost answer, on a session that still answers.
    /// Set only for a right that is read back before it is reported - Send As in Exchange Online - and settled by that
    /// read: the requested state showing settles it, anything else leaves it <see cref="Unconfirmed"/>.
    /// </summary>
    public bool Undecided { get; init; }

    /// <summary>
    /// What a right that succeeded still has to say: a Send As found as asked after its write returned an error, with
    /// that error. Said beside the result; it does not change it.
    /// </summary>
    public string? Note { get; init; }

    /// <summary>
    /// A failed right whose write Exchange accepted and whose read-back does not bear it out - not shown, or shown
    /// beside something that leaves it in doubt. Nothing refused it: the entry was written, and whether it is in
    /// effect is what is not confirmed. Set only for a right that is read back - Send As in Exchange Online.
    /// </summary>
    public bool AcceptedNotConfirmed { get; init; }

    /// <summary>
    /// A failed right whose write the app withheld: its command was never sent, so nothing of Exchange's is in its error.
    /// Its side, where it has one, is not attempted - never a side Exchange refused.
    /// </summary>
    public bool NotAttempted { get; init; }

    public static RightOutcome Ok(string right, bool unchanged = false) => new(right, null, Unchanged: unchanged);
    public static RightOutcome Failed(string right, string error) => new(right, error);

    /// <summary>aud-a70 (14). Sent, and its session failed before Exchange answered (<see cref="Unconfirmed"/>).</summary>
    public static RightOutcome Unanswered(string right, string error) => new(right, error, Unconfirmed: true);
}

/// <summary>
/// Composes the <see cref="PermissionResult"/> for a mailbox permission operation from the
/// per-right outcomes.
/// </summary>
/// <remarks>
/// Extracted from <see cref="MailboxPermissionService"/>, where this aggregation was written out
/// four times (EXO add/remove, on-prem add/remove) with only the wording differing. It is the
/// repo's Known Failure Class #2 - "loops over N items must aggregate per-item failures, never
/// report blanket success" - and it was the least testable code in the app: every copy sat inside
/// a closure that needed a live Exchange connection to reach.
///
/// This class is the seam. The service keeps the PowerShell calls and hands the results here; the
/// decision about what the operator is told becomes provable without a tenant.
///
/// The partial case is the one that matters. Granting FullAccess and then failing SendAs leaves
/// real access in place, so reporting a flat failure would send an operator to retry an operation
/// that half-applied - and the audit row would understate what was granted.
/// </remarks>
public static class MailboxPermissionOutcome
{
    /// <summary>
    /// Builds the result of a grant.
    /// </summary>
    /// <param name="targetMailbox">The mailbox acted on, named in every message.</param>
    /// <param name="user">The trustee.</param>
    /// <param name="outcomes">One entry per right attempted.</param>
    /// <param name="onPrem">Selects the on-premises wording and drops the OWA link.</param>
    /// <param name="writtenOnPrem">
    /// Whether anything of the change was sent to on-premises Exchange. False drops the "(on-premises)" tag from the
    /// on-premises wording: a change whose on-premises side was not needed is not said to have been made there.
    /// </param>
    public static PermissionResult ForGrant(
        string targetMailbox, string user, IReadOnlyList<RightOutcome> outcomes, bool onPrem = false, bool writtenOnPrem = true)
        => SayingWhatWasFound(targetMailbox, user, outcomes, rights => WithUnchanged(BuildGrant(targetMailbox, user, rights, onPrem, writtenOnPrem), rights));

    /// <summary>
    /// A right found as asked after its write returned an error (<see cref="RightOutcome.Note"/>) is its own outcome:
    /// the result of <paramref name="build"/> over every right - so the record still holds it as applied and unchanged -
    /// with a message that says granted or removed only of the other rights, and of this one what is known: the state,
    /// Exchange's error, and that nothing shows whether this change made it so.
    /// </summary>
    private static PermissionResult SayingWhatWasFound(string targetMailbox, string user, IReadOnlyList<RightOutcome> outcomes,
        Func<IReadOnlyList<RightOutcome>, PermissionResult> build)
    {
        var result = build(outcomes);
        var found = outcomes.Where(outcome => outcome.Succeeded && outcome.Note is not null).ToList();
        if (found.Count == 0)
            return result;

        var said = string.Join(" ", found.Select(outcome => FoundAfterError(outcome.Right, user, targetMailbox, outcome.Note!)));
        var others = outcomes.Where(outcome => !found.Contains(outcome)).ToList();
        return result.WithMessage(others.Count == 0 ? said : $"{build(others).Message.Trim().TrimEnd('.')}. {said}");
    }

    /// <summary>What is said of a right found as asked after an error: which, whose, where, and the note that keeps the error.</summary>
    internal static string FoundAfterError(string right, string user, string targetMailbox, string note) =>
        $"{right} for {user} on {targetMailbox}: {note}.";

    private static PermissionResult BuildGrant(
        string targetMailbox, string user, IReadOnlyList<RightOutcome> outcomes, bool onPrem, bool writtenOnPrem)
    {
        var (granted, failed, unconfirmed) = Split(outcomes);
        var where = onPrem && writtenOnPrem ? " (on-premises)" : "";

        if (unconfirmed.Count > 0)
            return NotConfirmed(targetMailbox, where, "granted", granted, failed, unconfirmed, outcomes);

        if (failed.Count > 0 && granted.Count > 0)
        {
            return new PermissionResult
            {
                Success = false,
                Message = $"{Partial("granted", "already in place", granted, outcomes, targetMailbox, where)} "
                          + $"Failed: {string.Join("; ", failed)}",
                // The applied rights, so the caller's audit row records what actually landed
                // rather than only that something went wrong.
                Detail = string.Join(", ", granted),
                AppliedRights = granted
            };
        }

        if (failed.Count > 0)
            return PermissionResult.Fail($"Failed on {targetMailbox}{where}: {string.Join("; ", failed)}");

        // No rights attempted at all is a caller bug, not a success. Reporting "granted  rights"
        // would tell an operator an empty operation worked.
        if (granted.Count == 0)
            return PermissionResult.Fail($"No permissions were specified for {targetMailbox}.");

        var rights = string.Join(" and ", granted);

        // As in ForRevoke: the two paths worded success differently before extraction and that is
        // preserved verbatim. The on-prem path also has no OWA link to offer.
        if (onPrem)
            return new PermissionResult { Success = true, Message = $"{user} has been granted {rights} on {targetMailbox}{where}.", AppliedRights = granted };

        return new PermissionResult
        {
            Success = true,
            Message = $"{user} has been granted {rights} rights to {targetMailbox}",
            Detail = "Users can access this mailbox in Outlook or at the following link:\n"
                     + $"https://outlook.office.com/mail/{targetMailbox}/",
            AppliedRights = granted
        };
    }

    /// <summary>
    /// Builds the result of a revoke. Same aggregation rules as <see cref="ForGrant"/>; only the
    /// wording differs, and there is no access link to offer.
    /// </summary>
    public static PermissionResult ForRevoke(
        string targetMailbox, string user, IReadOnlyList<RightOutcome> outcomes, bool onPrem = false, bool writtenOnPrem = true)
        => SayingWhatWasFound(targetMailbox, user, outcomes, rights => WithUnchanged(BuildRevoke(targetMailbox, user, rights, onPrem, writtenOnPrem), rights));

    /// <summary>
    /// Sweep item 21. The rights Exchange answered as changing nothing, named on the result as
    /// <see cref="PermissionResult.UnchangedRights"/>. The message and every other field are as they were.
    /// </summary>
    private static PermissionResult WithUnchanged(PermissionResult result, IReadOnlyList<RightOutcome> outcomes) =>
        result.WithUnchangedRights(outcomes.Where(o => o.Succeeded && o.Unchanged).Select(o => o.Right).ToList());

    private static PermissionResult BuildRevoke(
        string targetMailbox, string user, IReadOnlyList<RightOutcome> outcomes, bool onPrem, bool writtenOnPrem)
    {
        var (removed, failed, unconfirmed) = Split(outcomes);
        var where = onPrem && writtenOnPrem ? " (on-premises)" : "";

        if (unconfirmed.Count > 0)
            return NotConfirmed(targetMailbox, where, "removed", removed, failed, unconfirmed, outcomes);

        if (failed.Count > 0 && removed.Count > 0)
        {
            return new PermissionResult
            {
                Success = false,
                Message = $"{Partial("removed", "already absent", removed, outcomes, targetMailbox, where)} "
                          + $"Failed: {string.Join("; ", failed)}",
                Detail = string.Join(", ", removed),
                AppliedRights = removed
            };
        }

        if (failed.Count > 0)
            return PermissionResult.Fail($"Failed on {targetMailbox}{where}: {string.Join("; ", failed)}");

        if (removed.Count == 0)
            return PermissionResult.Fail($"No permissions were specified for {targetMailbox}.");

        // Wording preserved exactly as each path phrased it before extraction: the on-prem message
        // omits the word "rights" and ends with a period, the EXO one does neither. Pointless
        // divergence, but this refactor must be behavior-neutral - operators and the audit log
        // both read these strings, so normalizing them is a separate, visible change.
        var rights = string.Join(" and ", removed);
        return onPrem
            ? new PermissionResult { Success = true, Message = $"{rights} removed for {user} on {targetMailbox}{where}.", AppliedRights = removed }
            : new PermissionResult { Success = true, Message = $"{rights} rights removed for {user} on {targetMailbox}", AppliedRights = removed };
    }

    /// <summary>
    /// aud-a70 (14). A grant or revoke with a right whose outcome is unknown: not a success, and not a failure either - what
    /// took and what Exchange refused are said as such, and the rest is said not confirmed, with the session's own words and
    /// what to do. <see cref="PermissionResult.UnconfirmedRights"/> names those rights, so the record is filed Undetermined.
    /// </summary>
    /// <summary>
    /// What a result that went part-way says of the rights that took: those that changed as <paramref name="verb"/>, those
    /// Exchange answered as changing nothing as <paramref name="alreadySo"/> - never one as the other.
    /// </summary>
    private static string Partial(string verb, string alreadySo, List<string> done, IReadOnlyList<RightOutcome> outcomes, string targetMailbox,
        string where, string lead = "Partial: ")
    {
        var unchanged = done.Where(right => outcomes.Any(o => o.Right == right && o.Succeeded && o.Unchanged && o.Note is null)).ToList();
        var changed = done.Except(unchanged).ToList();
        var said = changed.Count > 0 ? $"{lead}{verb} {string.Join(", ", changed)} on {targetMailbox}{where}." : $"{lead}nothing was {verb} on {targetMailbox}{where}.";
        if (lead.Length == 0)
            said = $"{char.ToUpperInvariant(said[0])}{said[1..]}";
        return unchanged.Count == 0
            ? said
            : $"{said} {string.Join(", ", unchanged)} {(unchanged.Count == 1 ? "was" : "were")} {alreadySo} (Exchange reported nothing to change).";
    }

    private static PermissionResult NotConfirmed(string targetMailbox, string where, string verb, List<string> done,
        List<string> failed, List<RightOutcome> unconfirmed, IReadOnlyList<RightOutcome> outcomes)
    {
        var said = new List<string>();
        if (done.Count > 0)
            said.Add(Partial(verb, verb == "granted" ? "already in place" : "already absent", done, outcomes, targetMailbox, where, lead: ""));
        if (failed.Count > 0)
            said.Add($"Failed: {string.Join("; ", failed.Select(f => f.Trim().TrimEnd('.')))}.");
        var rights = unconfirmed.Select(o => o.Right).ToList();
        var causes = unconfirmed.Count == 1
            ? unconfirmed[0].Error!.Trim().TrimEnd('.')
            : string.Join("; ", unconfirmed.Select(o => $"{o.Right}: {o.Error!.Trim().TrimEnd('.')}"));
        said.Add($"Whether {string.Join(" and ", rights)} {(rights.Count == 1 ? "was" : "were")} {verb} on {targetMailbox}{where} could not be confirmed: {causes}. Check the permissions before trying again.");

        return new PermissionResult
        {
            Success = false,
            Message = string.Join(" ", said),
            Detail = done.Count > 0 ? string.Join(", ", done) : null,
            AppliedRights = done,
            UnconfirmedRights = rights,
        };
    }

    private static (List<string> Succeeded, List<string> Failed, List<RightOutcome> Unconfirmed) Split(IReadOnlyList<RightOutcome> outcomes)
    {
        var succeeded = new List<string>();
        var failed = new List<string>();
        var unconfirmed = new List<RightOutcome>();

        foreach (var o in outcomes)
        {
            if (o.Succeeded)
                succeeded.Add(o.Right);
            else if (o.Unconfirmed)
                unconfirmed.Add(o);
            else
                failed.Add($"{o.Right}: {o.Error}");
        }

        return (succeeded, failed, unconfirmed);
    }
}
