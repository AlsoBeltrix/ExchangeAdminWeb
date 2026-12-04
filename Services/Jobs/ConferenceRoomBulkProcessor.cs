using System.Text.Json;
using ExchangeAdminWeb.Models;

namespace ExchangeAdminWeb.Services.Jobs;

/// <summary>
/// The ConferenceRooms per-row work behind the bulk job runner (docs/BulkJobRunner-Plan.md, Slice 4).
/// The runner owns lifecycle/queue/persistence; this owns "what one row does" - off the browser
/// circuit, using ONLY the submission context captured on the job (submitter, ip, ticket), never any
/// ambient circuit which no longer exists. The runner re-checks the module's enablement and the
/// submitter's captured authorization snapshot before every row, and a row it refuses comes to
/// <see cref="RefuseRow"/>, never here.
///
/// Per row it: (1) binds the row's room on BOTH Finder and Type paths via the
/// shared <see cref="ConferenceRoomBinder"/> (one binding point for the whole module) - the write runs
/// only inside its onBound delegate, so a row with no room to bind never reaches a side effect;
/// (2) opens a CLEAN ROOT trace scope so the row is not nested
/// under leaked async-local context; (3) calls the SAME ConferenceRoomService methods the live page
/// uses (per-row Exchange/AD logic is unchanged); (4) audits per row with the captured
/// actor/ip/ticket. The completion admin notification fires from the job at terminal state.
///
/// Registered scoped so ConferenceRoomService (scoped) can be a dependency; the runner resolves this
/// from a fresh scope per job.
/// </summary>
public sealed class ConferenceRoomBulkProcessor : IBulkJobProcessor
{
    private readonly IConferenceRoomBulkOperations _rooms;
    private readonly ConferenceRoomBinder _roomBinder;
    private readonly OperationTraceService _trace;
    private readonly AuditService _audit;
    private readonly EmailService _email;
    private readonly ILogger<ConferenceRoomBulkProcessor> _logger;
    private readonly IBulkJobCancelRequests _cancelRequests;
    private readonly IBulkJobRows _jobRows;

    /// <summary>kd-58 A9 (docs/CancellationDepth-Plan.md 3.9). A Room Finder row the operator's cancel stopped before its first write.</summary>
    internal const string CancelledRow = AuditService.CancelledByTheOperator + ". Nothing was written.";

    /// <summary>kd-58 A9 (3.9). A Room Finder row the host stopping stopped there: not the operator's cancel, so Failed.</summary>
    internal const string HostStoppedRow = "The service stopped before this row was written. Nothing was written.";

    /// <summary>
    /// How the message of a row whose outcome is not known opens. A job keeps three counts - succeeded, partial, failed -
    /// and has none for such a row, so it is counted with the partial rows and says in words that it is not one.
    /// </summary>
    internal const string OutcomeUnknownRow = "Outcome unknown (counted as partial).";

    /// <summary>Whether a recorded row is one whose outcome is not known (<see cref="OutcomeUnknownRow"/>).</summary>
    public static bool IsOutcomeUnknown(BulkJobRow row) =>
        row.Status == BulkJobRowStatus.Partial && row.Message?.StartsWith(OutcomeUnknownRow, StringComparison.Ordinal) == true;

    /// <summary>
    /// What a job's summary says beside its partial count: how many of its recorded rows are rows whose outcome is not
    /// known, or nothing when none is. Counted from the rows as recorded, so the page's summary and the completion notice
    /// say the same of a job - one that ended in another process than the one that ran its rows included.
    /// </summary>
    public static string OutcomeUnknownNote(IEnumerable<BulkJobRow> rows)
    {
        var unknown = rows.Count(IsOutcomeUnknown);
        return unknown > 0 ? $" ({unknown} with outcome unknown)" : "";
    }

    /// <summary>
    /// What one room of a job came to, each kind apart: something its own command was answered as having written,
    /// something failed, refused or not attempted, a write whose outcome is not known, something already in place, and
    /// something read back in place after a lost reply or an error. A room can hold several.
    /// </summary>
    [Flags]
    public enum RoomFacts
    {
        None = 0,
        Written = 1,
        NotDone = 2,
        NotConfirmed = 4,
        AlreadyInPlace = 8,
        InPlaceAfterLostReply = 16,
    }

    /// <summary>
    /// How a stored row's message opens the room's facts, after <see cref="OutcomeUnknownRow"/> when that is there: the
    /// words of <see cref="FactWords"/>, separated by "; ", ending with a full stop. A row says them only where its status
    /// alone does not (<see cref="FactsOfStatus"/>).
    /// </summary>
    internal const string RoomFactsLead = "In this room:";

    private static readonly (RoomFacts Fact, string Word)[] FactWords =
    [
        (RoomFacts.Written, "written"),
        (RoomFacts.NotDone, "failed, refused or not attempted"),
        (RoomFacts.NotConfirmed, "not confirmed"),
        (RoomFacts.AlreadyInPlace, "already in place"),
        (RoomFacts.InPlaceAfterLostReply, "in place after a lost reply or error"),
    ];

    /// <summary>What a room's apply came to, from its result.</summary>
    public static RoomFacts FactsOf(RoomOperationResult r)
    {
        var facts = RoomFacts.None;
        if (r.KnownWritten)
            facts |= RoomFacts.Written;
        if (r.Undetermined)
            facts |= RoomFacts.NotConfirmed;
        if (r.AlreadyInPlaceKinds.Count > 0)
            facts |= RoomFacts.AlreadyInPlace;
        if (r.InPlaceAfterLostReplyItems.Count > 0 || r.DirectoryAttributesConfirmed is not null || r.DirectoryMembershipConfirmed is not null)
            facts |= RoomFacts.InPlaceAfterLostReply;
        // A Room Type apply's tally says what is known not done; a Room Finder apply stops at the first step it does not
        // complete, so one that is not a success and whose outcome is known left something not done.
        var notDone = r.Tally is { } tally
            ? tally.FailedOrRefused.Count > 0 || tally.NotAttempted.Count > 0 || r.RecheckRefusal is not null
            : !r.Success && (!r.Undetermined || r.RecheckRefusal is not null);
        if (notDone)
            facts |= RoomFacts.NotDone;
        // A success that found nothing in place wrote what it set out to.
        if (r.Success && (facts & (RoomFacts.AlreadyInPlace | RoomFacts.InPlaceAfterLostReply)) == 0)
            facts |= RoomFacts.Written;
        return facts;
    }

    /// <summary>
    /// What a stored row's status says of its room by itself - the reading of a row whose message states no facts, as a
    /// row stored by an earlier build does not: a success wrote what it set out to; a partial row wrote part and left part
    /// not done, or, opening with <see cref="OutcomeUnknownRow"/>, has an outcome not known; a failed row left it not done.
    /// </summary>
    public static RoomFacts FactsOfStatus(BulkJobRowStatus status, bool outcomeUnknown) => status switch
    {
        BulkJobRowStatus.Success => RoomFacts.Written,
        BulkJobRowStatus.Partial => outcomeUnknown ? RoomFacts.NotConfirmed : RoomFacts.Written | RoomFacts.NotDone,
        _ => RoomFacts.NotDone,
    };

    /// <summary>What a stored row says of its room: the facts its message states, or what its status says by itself.</summary>
    public static RoomFacts FactsOf(BulkJobRow row) =>
        StatedFacts(row.Message) ?? FactsOfStatus(row.Status, IsOutcomeUnknown(row));

    // The facts a row's message states, or null when it states none.
    private static RoomFacts? StatedFacts(string? message)
    {
        var text = message ?? "";
        if (text.StartsWith(OutcomeUnknownRow, StringComparison.Ordinal))
            text = text[OutcomeUnknownRow.Length..].TrimStart();
        if (!text.StartsWith(RoomFactsLead, StringComparison.Ordinal))
            return null;
        var end = text.IndexOf('.', RoomFactsLead.Length);
        if (end < 0)
            return null;
        var facts = RoomFacts.None;
        foreach (var word in text[RoomFactsLead.Length..end].Split(';', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
        {
            var known = FactWords.FirstOrDefault(f => f.Word == word);
            if (known.Word is null)
                return null;
            facts |= known.Fact;
        }
        return facts;
    }

    /// <summary>The sentence a row's message states its room's facts in; null where its status says them by itself.</summary>
    internal static string? FactsSentence(RoomFacts facts, BulkJobRowStatus status, bool outcomeUnknown) =>
        facts == FactsOfStatus(status, outcomeUnknown)
            ? null
            : $"{RoomFactsLead} {string.Join("; ", FactWords.Where(f => facts.HasFlag(f.Fact)).Select(f => f.Word))}.";

    /// <summary>What the completion notice says in the note's place when the job's rows could not be read to count them.</summary>
    internal const string OutcomeUnknownNotCounted = " (how many with outcome unknown could not be read)";

    public const string ModuleName = "ConferenceRooms";

    public string ModuleId => ModuleName;

    public ConferenceRoomBulkProcessor(
        IConferenceRoomBulkOperations rooms,
        ConferenceRoomBinder roomBinder,
        OperationTraceService trace,
        AuditService audit,
        EmailService email,
        ILogger<ConferenceRoomBulkProcessor> logger,
        IBulkJobCancelRequests cancelRequests,
        IBulkJobRows jobRows)
    {
        _rooms = rooms;
        _roomBinder = roomBinder;
        _trace = trace;
        _audit = audit;
        _email = email;
        _logger = logger;
        _cancelRequests = cancelRequests;
        _jobRows = jobRows;
    }

    public int CountRows(BulkJob job) => RoomsIn(Deserialize(job));

    /// <summary>
    /// How many rooms a job was submitted with: its stored total, which is set when it starts and, by this module, when it
    /// is queued; for a job that never started and holds none - one queued by an earlier build - the rooms its payload
    /// holds, or none when the payload cannot be read.
    /// </summary>
    public static int RoomsSubmitted(BulkJob job)
    {
        if (job.TotalRows > 0 || job.StartedAtUtc is not null)
            return job.TotalRows;
        try
        {
            return RoomsIn(Deserialize(job));
        }
        catch (Exception)
        {
            return 0;
        }
    }

    /// <summary>
    /// The rooms of a job with no recorded row, told apart: the one in progress when a started job was interrupted - the
    /// host stopped, or recording its row failed, after its writes may have been sent - whose outcome is not known; and
    /// those the job never reached, not attempted. A job cancelled between rooms, or one that never started, reached
    /// none of its unrecorded rooms.
    /// </summary>
    public static (int InProgress, int NotAttempted) Unrecorded(BulkJob job, int total)
    {
        var unrecorded = Math.Max(0, total - job.SuccessCount - job.PartialCount - job.FailedCount);
        var inProgress = job.Status == BulkJobStatus.Interrupted && job.StartedAtUtc is not null && unrecorded > 0 ? 1 : 0;
        return (inProgress, unrecorded - inProgress);
    }

    /// <summary>
    /// A job's summary, as its completion notice and the page's result card say it: each kind of room apart, with
    /// <paramref name="unknownNote"/> beside the partial count (<see cref="OutcomeUnknownNote"/>). A job that has ended
    /// says its rooms with no recorded row too - the one in progress when it was interrupted, and those not attempted; a
    /// job still queued or running has those still to come.
    /// </summary>
    public static string JobSummary(BulkJob job, string unknownNote)
    {
        var total = RoomsSubmitted(job);
        var ended = job.Status is not (BulkJobStatus.Queued or BulkJobStatus.Running);
        var (inProgress, notAttempted) = ended ? Unrecorded(job, total) : (0, 0);
        return $"{job.SuccessCount} succeeded, {job.PartialCount} partial{unknownNote}, {job.FailedCount} failed" +
            (inProgress > 0 ? $", {inProgress} {InProgressWhenInterrupted}" : "") +
            (notAttempted > 0 ? $", {notAttempted} not attempted" : "") +
            $" of {total} ({job.Status}).";
    }

    /// <summary>How a job's summary says the room in progress when it was interrupted.</summary>
    internal const string InProgressWhenInterrupted = "not confirmed (in progress when the job was interrupted)";

    /// <summary>How many rooms a job's payload holds.</summary>
    public static int RoomsIn(ConferenceRoomJobPayload payload) =>
        payload.Kind == ConferenceRoomJobPayload.FinderJobType
            ? payload.FinderRows?.Count ?? 0
            : payload.TypeRows?.Count ?? 0;

    public async Task<BulkJobRowOutcome> ProcessRowAsync(BulkJob job, int rowIndex, CancellationToken cancellationToken)
    {
        var payload = Deserialize(job);
        var isFinder = payload.Kind == ConferenceRoomJobPayload.FinderJobType;
        var (target, actionAudit) = RowIdentity(payload, rowIndex);
        var ticket = job.Ticket ?? "";

        // A job with no ticket is refused, row by row, before the room binding and any write. The
        // page refuses a blank ticket itself, but a job is checked again here because this is the
        // writer that runs it.
        if (RefuseWithoutTicket(job, actionAudit, target) is { } noTicket)
            return noTicket;

        // 1) Room binding - on BOTH Finder AND Type paths, through the SHARED ConferenceRoomBinder so
        // the room is bound exactly once per row and no path can write without it. The write (steps
        // 2-4) lives inside onBound, so a row with no room to bind never reaches the trace scope or any
        // side effect (Known Failure Class #1). A refusal is audited here under the _Bulk action with
        // the captured job actor/ip/ticket. No protection check and no operator: protected principals
        // do not apply to Conference Rooms (owner ruling 2026-11-03), so a bulk row needs no principal.
        return await _roomBinder.BindThenRunAsync(target,
            onRefused: refusal =>
            {
                Audit(job, actionAudit, target, success: false, ticket, refusal.AuditDetail);
                return Failed(target, refusal.Message);
            },
            onBound: async room =>
            {
                // 2) Clean-root trace scope + 3) same ConferenceRoomService methods the live page uses,
                // bound to the room the binder bound for THIS row, never the row's string.
                var traceAction = isFinder ? "SetMetadata_Bulk" : "SetType_Bulk";
                using var op = _trace.BeginRootOperation(ModuleName, traceAction, job.SubmittedBy, job.SubmittedIp, target, ticket);
                try
                {
                    RoomOperationResult r = isFinder
                        ? await ApplyFinderRowAsync(payload.FinderRows![rowIndex], room, cancellationToken) // the job's token, as the page's
                        : await ApplyTypeRowAsync(payload.TypeRows![rowIndex], room);

                    // Completed as the row's audit row below is filed: one whose outcome is not known is Undetermined.
                    op.Complete(ConferenceRoomService.FiledAs(r.Success, r.Undetermined), r.Message);

                    // 4) Per-row audit with captured actor/ip/ticket (same as the live page), plus
                    // the identity written and - only when the service reports one written - the
                    // Active Directory object; `target` stays the row as typed.
                    // A mail tip a Room Type row replaced or cleared in Exchange Online is the row's old value, the type's its
                    // new one, as on the page.
                    var (tipOld, newValues) = isFinder
                        ? (null, FinderNewValues(payload.FinderRows![rowIndex]))
                        : ConferenceRoomService.WithMailTipChange(r, onPremises: false, TypeNewValues(payload.TypeRows![rowIndex]));
                    Audit(job, actionAudit, target, r.Success, ticket, r.Success ? null : r.Message,
                        oldValues: tipOld, newValues: newValues,
                        room: room, writtenDirectoryObject: r.WrittenDirectoryObject, membershipConfirmed: r.DirectoryMembershipConfirmed,
                        attributesConfirmed: r.DirectoryAttributesConfirmed, refusedAt: r.RefusedBeforeWrite, undetermined: r.Undetermined,
                        applied: isFinder ? null : r, outcome: r);
                    // A synced room's on-premises side of a Room Type row has a row of its own, as on the page.
                    if (!isFinder)
                    {
                        try
                        {
                            ConferenceRoomService.LogOnPremRoomType(_audit, job.SubmittedBy, job.SubmittedIp, actionAudit, target, ticket, room, r,
                                TypeNewValues(payload.TypeRows![rowIndex]));
                        }
                        catch (Exception ex)
                        {
                            _logger.LogError(ex, "Audit failed for bulk job {Job} target {Target}", job.Id, target);
                        }
                    }

                    // A row whose outcome is not known has no status of its own: it is counted as partial, and its message
                    // opens by saying it is not known. Then, where the status does not say them, the room's facts, so
                    // that the completion notice adds them up from the stored rows.
                    var status = r.Partial || r.Undetermined ? BulkJobRowStatus.Partial : (r.Success ? BulkJobRowStatus.Success : BulkJobRowStatus.Failed);
                    var facts = FactsSentence(FactsOf(r), status, r.Undetermined);
                    return new BulkJobRowOutcome
                    {
                        Target = target,
                        Status = status,
                        // A job shows each row's message and not its steps, so a room-list membership the
                        // on-prem read-back confirmed - not one this row is known to have written - is told
                        // in the message too, in the words the page's step and the audit use; without it the row
                        // reads as any applied add. City/State/Country the read-back found in place after
                        // Set-ADUser reported an error are told the same way, first - the order the steps ran in.
                        Message = string.Join(" ", new[] { r.Undetermined ? OutcomeUnknownRow : null, facts, r.Message, r.DirectoryAttributesConfirmed, r.DirectoryMembershipConfirmed }.OfType<string>())
                    };
                }
                catch (OperationCanceledException ex) when (isFinder && cancellationToken.IsCancellationRequested)
                {
                    // The job's token stopped the row before its first write - it reaches only the service's
                    // steps before Set-Place (SetRoomMetadataAndListAsync) - so nothing was written, and it is not a row that
                    // failed. The operator's cancel request (the persisted flag, set before the token is signalled) is filed
                    // Cancelled in the app's phrase, under the job's captured actor, address and ticket; the host stopping is
                    // filed Failed in its own words. Either way the cancel goes on to the runner, which stops the batch without
                    // recording the row - as it does for a row the cancel stopped before it started.
                    var byTheOperator = _cancelRequests.IsCancelRequested(job.Id);
                    var said = byTheOperator ? CancelledRow : HostStoppedRow;
                    // Completed as the row is filed: Cancelled for the operator's cancel, Failed for the host stopping.
                    if (byTheOperator)
                        op.CompleteCancelled(said, ex);
                    else
                        op.Complete(false, said, ex);
                    Audit(job, actionAudit, target, success: false, ticket, said, room: room, cancelled: byTheOperator);
                    throw;
                }
                catch (Exception ex)
                {
                    op.Complete(false, ex.Message, ex);
                    // No result, so no Active Directory object reported written.
                    Audit(job, actionAudit, target, success: false, ticket, ex.Message, room: room);
                    return Failed(target, ex.Message);
                }
            });
    }

    public BulkJobRowOutcome RefuseRow(BulkJob job, int rowIndex, JobRefusal refusal)
    {
        var (target, actionAudit) = RowIdentity(Deserialize(job), rowIndex);

        // "The module is off" is true regardless of who submitted the job, and saying so is a
        // better audit record than "authorization denied".
        if (refusal == JobRefusal.ModuleDisabled)
        {
            Audit(job, actionAudit, target, success: false, job.Ticket ?? "", "Conference Rooms is currently disabled.");
            return Failed(target, "Conference Rooms is currently disabled.");
        }

        // A job with no ticket says so before it says its access is gone - the page's order.
        if (RefuseWithoutTicket(job, actionAudit, target) is { } noTicket)
            return noTicket;

        Audit(job, actionAudit, target, success: false, job.Ticket ?? "", "Authorization denied (captured snapshot lacks access).");
        return Failed(target, "Authorization denied.");
    }

    public async Task OnJobCompletedAsync(BulkJob job, JobRefusal? refusal)
    {
        // Completion admin notification fires from the job (moves the email off the closed circuit).
        // Fail-safe: the runner has already persisted the terminal state and swallows any throw here.
        var action = job.JobType == ConferenceRoomJobPayload.FinderJobType
            ? "ConferenceRooms_SetMetadata_Bulk"
            : "ConferenceRooms_SetType_Bulk";
        // Success only when the job ran to completion AND every row fully succeeded - a partial row
        // is not a success (matches the live page, which reports bulk success only when all rows
        // succeed). A cancelled/interrupted job, or any failed/partial row, notifies as not-success. A job the runner ended
        // Completed without starting it - its payload could not be read - processed no room: it failed, for its reason.
        var couldNotStart = job.Status == BulkJobStatus.Completed && job.StartedAtUtc is null && job.ProcessedRows == 0
            && job.SuccessCount + job.PartialCount + job.FailedCount == 0;
        var success = job.Status == BulkJobStatus.Completed && job.FailedCount == 0 && job.PartialCount == 0 && !couldNotStart;
        // The partial count holds the rows whose outcome is not known; the summary says how many of them there are,
        // counted from the job's recorded rows - never from this processor's own run, which a job the next start
        // completes after a restart did not make. Rows that cannot be read are said as that, not as none.
        string unknown;
        // Each recorded room's facts; null when the rows could not be read.
        List<(BulkJobRow Row, RoomFacts Facts)>? rooms;
        try
        {
            var rows = _jobRows.GetRows(job.Id);
            // Rows that do not add up to the job's own counts - a job removed between the two reads, say - prove nothing.
            if (rows.Count(row => row.Status == BulkJobRowStatus.Success) != job.SuccessCount
                || rows.Count(row => row.Status == BulkJobRowStatus.Partial) != job.PartialCount
                || rows.Count(row => row.Status == BulkJobRowStatus.Failed) != job.FailedCount)
            {
                _logger.LogError("The rows of bulk job {Job} do not add up to its counts; its completion notice says no breakdown", job.Id);
                unknown = job.PartialCount > 0 ? OutcomeUnknownNotCounted : "";
                rooms = null;
            }
            else
            {
                unknown = OutcomeUnknownNote(rows);
                rooms = rows.Select(row => (row, FactsOf(row))).ToList();
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "The rows of bulk job {Job} could not be read for its completion notice", job.Id);
            unknown = job.PartialCount > 0 ? OutcomeUnknownNotCounted : "";
            rooms = null;
        }
        int Rooms(Func<BulkJobRow, RoomFacts, bool> which) => rooms?.Count(room => which(room.Row, room.Facts)) ?? 0;
        // How many recorded rooms have a write whose outcome is not known; null when the rows could not be read.
        int? unknownRows = rooms is null ? null : Rooms((_, facts) => facts.HasFlag(RoomFacts.NotConfirmed));
        // A partial room whose outcome is known wrote something.
        var knownPartial = Rooms((row, facts) => row.Status == BulkJobRowStatus.Partial && !facts.HasFlag(RoomFacts.NotConfirmed));
        // Without the rows, a partial room may be one whose outcome is not known.
        var notKnown = unknownRows is null ? job.PartialCount > 0 : unknownRows > 0;
        var total = RoomsSubmitted(job);
        var (inProgress, notAttempted) = Unrecorded(job, total);
        notKnown |= inProgress > 0;
        // Each room's facts added up: what was written, and what is known not done, in any room. Without the rows, only
        // what the job's own counts hold: its rooms that succeeded wrote, its failed rooms and the rooms it never reached
        // were not done - a partial room proves neither.
        var written = job.SuccessCount > 0
            || Rooms((_, facts) => (facts & (RoomFacts.Written | RoomFacts.InPlaceAfterLostReply)) != 0) > 0;
        var knownNotDone = job.FailedCount > 0 || notAttempted > 0 || Rooms((_, facts) => facts.HasFlag(RoomFacts.NotDone)) > 0;
        // A job whose only parts not done are writes whose outcome is not known is mailed NOT CONFIRMED, not FAILED.
        var onlyNotKnown = !success && notKnown && !knownNotDone;
        var summary = JobSummary(job, unknown);
        var details = new Dictionary<string, string>
        {
            ["Rows"] = $"{total}",
            ["Result"] = summary,
            ["JobId"] = job.Id,
        };
        if (!success)
        {
            // Each kind of row apart: written in full, written in part, not confirmed, failed or refused, not attempted.
            details[ConferenceRoomService.WrittenNotificationRow] = $"{job.SuccessCount}";
            details[PartlyWrittenNotificationRow] = unknownRows is null ? "could not be read" : $"{knownPartial}";
            details[ConferenceRoomService.NotConfirmedNotificationRow] = (unknownRows is null ? "could not be read" : $"{unknownRows + inProgress}")
                + (inProgress > 0 ? $" ({inProgress} {InProgressWhenInterrupted})" : "");
            details[ConferenceRoomService.FailedOrRefusedNotificationRow] = $"{job.FailedCount}";
            details[ConferenceRoomService.NotAttemptedNotificationRow] = $"{notAttempted}";
            // What the rooms not confirmed hold besides, each counted once on each row it belongs to.
            var unknownWritten = Rooms((_, facts) => facts.HasFlag(RoomFacts.NotConfirmed) && facts.HasFlag(RoomFacts.Written));
            var unknownNotDone = Rooms((_, facts) => facts.HasFlag(RoomFacts.NotConfirmed) && facts.HasFlag(RoomFacts.NotDone));
            if (unknownWritten > 0 || unknownNotDone > 0)
                details[NotConfirmedBesidesNotificationRow] = $"{unknownWritten} with something written, {unknownNotDone} with something failed, refused or not attempted";
        }
        // Rooms that found something already in place, or read back in place after a lost reply or an error, are said so -
        // a successful one too; each is still counted once above.
        var alreadyRooms = Rooms((_, facts) => facts.HasFlag(RoomFacts.AlreadyInPlace));
        if (alreadyRooms > 0)
            details[ConferenceRoomService.AlreadyInPlaceNotificationRow] = $"{alreadyRooms} room(s)";
        var afterLostRooms = Rooms((_, facts) => facts.HasFlag(RoomFacts.InPlaceAfterLostReply));
        if (afterLostRooms > 0)
            details[ConferenceRoomService.InPlaceAfterLostReplyNotificationRow] = $"{afterLostRooms} room(s)";

        // A job that wrote some rows and not all is mailed as that, never as FAILED.
        if (ConferenceRoomService.NoticeState(success, written, knownNotDone, notKnown) is { } state)
        {
            await _email.SendModuleNotificationAsync(string.Join(", ", _email.AdminRecipients),
                job.SubmittedBy, job.SubmittedIp, action, state, job.Ticket ?? "", details, summary);
            return;
        }

        await _email.SendAdminNotificationAsync(
            job.SubmittedBy, job.SubmittedIp, action, success, job.Ticket ?? "",
            details,
            success ? null : couldNotStart && !string.IsNullOrWhiteSpace(job.Message) ? $"{job.Message} {summary}" : summary,
            outcomeUnknown: onlyNotKnown);
    }

    /// <summary>The completion notice's row counting the rows written in part, apart from those whose outcome is not known.</summary>
    internal const string PartlyWrittenNotificationRow = "Written in part";

    /// <summary>The completion notice's row saying what the rooms whose outcome is not known hold besides that.</summary>
    internal const string NotConfirmedBesidesNotificationRow = "Rooms not confirmed, besides that";

    // -------------------------------------------------------------------------
    // Per-row application - delegates to the unchanged ConferenceRoomService methods.
    // -------------------------------------------------------------------------

    private async Task<RoomOperationResult> ApplyFinderRowAsync(FinderCsvRow row, ValidatedMailbox room, CancellationToken cancellationToken) =>
        await _rooms.SetRoomMetadataAndListAsync(
            row.Email, room, row.City, row.Building, row.Capacity,
            row.Floor, row.FloorLabel, row.DisplayDeviceName, row.VideoDeviceName,
            row.CountryOrRegion, row.State, row.TimeZone, cancellationToken);

    private async Task<RoomOperationResult> ApplyTypeRowAsync(TypeCsvRow row, ValidatedMailbox room)
    {
        // aud-a2y. Refused before the service is called, so it says nothing was written, as every refusal the service
        // decides before a write does (aud-a2w). kd-28: by the type's name only - Enum.TryParse took "4" for CEO.
        if (!RoomTypeNames.TryParse(row.Type, ignoreCase: true, out var roomType))
            return new RoomOperationResult { Email = row.Email, Success = false, Message = $"Invalid type: {row.Type}. Nothing was written." };

        return await _rooms.SetRoomTypeAsync(
            row.Email, room, roomType, row.TimeZone,
            row.Site, string.IsNullOrWhiteSpace(row.Arbiter) ? null : row.Arbiter,
            row.RemoveExistingPermissions);
    }

    // -------------------------------------------------------------------------
    // Helpers
    // -------------------------------------------------------------------------

    private static (string Target, string AuditAction) RowIdentity(ConferenceRoomJobPayload payload, int rowIndex) =>
        payload.Kind == ConferenceRoomJobPayload.FinderJobType
            ? (payload.FinderRows![rowIndex].Email, "ConferenceRooms_SetMetadata_Bulk")
            : (payload.TypeRows![rowIndex].Email, "ConferenceRooms_SetType_Bulk");

    // A job with no ticket is refused row by row, by the presence rule alone, and its audit row says
    // nothing was attempted. Null when the job carries a ticket.
    private BulkJobRowOutcome? RefuseWithoutTicket(BulkJob job, string actionAudit, string target)
    {
        if (TicketGate.Problem(job.Ticket) is not { } missingTicket)
            return null;

        var refusal = $"{missingTicket}. Nothing was written.";
        try
        {
            _audit.LogConferenceRoomAction(job.SubmittedBy, job.SubmittedIp, actionAudit, target, false, job.Ticket ?? "",
                errorDetail: refusal, extra: ConferenceRoomService.WithApplyFacts(
                    ConferenceRoomService.WithRefusal(null, ConferenceRoomService.TicketRefusalStep), null));
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Audit failed for bulk job {Job} target {Target}", job.Id, target);
        }

        return Failed(target, refusal);
    }

    private void Audit(BulkJob job, string action, string target, bool success, string ticket,
        string? error = null, Dictionary<string, object?>? newValues = null, ValidatedMailbox? room = null,
        string? writtenDirectoryObject = null, string? membershipConfirmed = null, string? attributesConfirmed = null,
        bool cancelled = false, string? refusedAt = null, bool undetermined = false, Dictionary<string, object?>? oldValues = null,
        RoomOperationResult? applied = null, RoomOperationResult? outcome = null)
    {
        try
        {
            // The identity the row's writes were bound to (aud-a2d), and the Active Directory
            // object the service reports it wrote, when it wrote one (aud-a2g). That used to be
            // recorded on every Finder row, whether or not Active Directory was written. And a
            // room-list membership confirmed without this row's write, in that object's place
            // (aud-a2n) - added as the page adds it, through the same helper - and City/State/Country
            // confirmed in place after a write error, likewise (aud-a2q).
            _audit.LogConferenceRoomAction(job.SubmittedBy, job.SubmittedIp, action, target, success, ticket,
                errorDetail: error, oldValues: oldValues, newValues: newValues,
                extra: Filed(ConferenceRoomService.WithApplyFacts(WithMailTip(ConferenceRoomService.WithUndetermined(ConferenceRoomService.WithRefusal(ConferenceRoomService.WithAttributesConfirmed(
                    ConferenceRoomService.WithMembershipConfirmed(ValidatedMailbox.WithWrittenIdentity(null, room, writtenDirectoryObject), membershipConfirmed),
                    attributesConfirmed), refusedAt), undetermined), applied), outcome), cancelled));
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Audit failed for bulk job {Job} target {Target}", job.Id, target);
        }
    }

    // A Room Type row's extra with what its own audit row records of the mail tip beside its values - whether the change
    // was made, and the object a synced room's mail tip was written on - as the page's row records it.
    private static Dictionary<string, object?>? WithMailTip(Dictionary<string, object?>? extra, RoomOperationResult? applied) =>
        applied is null ? extra : ConferenceRoomService.WithMailTipOutcome(extra, applied, onPremises: false);

    // kd-58 A9. A row's extra, filed Cancelled when the operator's cancel stopped it (kd-57's FiledCancelled).
    private static Dictionary<string, object?>? Filed(Dictionary<string, object?>? extra, bool cancelled) =>
        cancelled ? AuditService.FiledCancelled(extra) : extra;

    private static BulkJobRowOutcome Failed(string target, string message) =>
        new() { Target = target, Status = BulkJobRowStatus.Failed, Message = message };

    private static Dictionary<string, object?> FinderNewValues(FinderCsvRow row) => new()
    {
        ["city"] = row.City,
        ["building"] = row.Building,
        ["capacity"] = row.Capacity,
        ["floor"] = row.Floor,
        ["floorLabel"] = row.FloorLabel,
        ["timezone"] = row.TimeZone,
        ["countryOrRegion"] = row.CountryOrRegion,
        ["state"] = row.State
    };

    private static Dictionary<string, object?> TypeNewValues(TypeCsvRow row) => new()
    {
        ["roomType"] = row.Type,
        ["timezone"] = row.TimeZone,
        ["site"] = row.Site
    };

    private static ConferenceRoomJobPayload Deserialize(BulkJob job)
    {
        var payload = JsonSerializer.Deserialize<ConferenceRoomJobPayload>(job.PayloadJson)
            ?? throw new InvalidOperationException("ConferenceRooms job payload is empty or invalid.");
        return payload;
    }
}
