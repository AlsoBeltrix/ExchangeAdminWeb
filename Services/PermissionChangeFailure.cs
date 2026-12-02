using System.Text.RegularExpressions;
using ExchangeAdminWeb.Models;

namespace ExchangeAdminWeb.Services;

/// <summary>
/// aud-a53. What the Mailbox Permissions and Calendar Permissions single-change handlers say when a step of the change throws:
/// the step, whether anything could have been written, and the cause in the failing command's own words.
/// </summary>
/// <remarks>
/// The handlers' catch said "Operation may have succeeded but audit logging failed: {ex.Message}" whatever had thrown - a
/// step before the write as well as one after it - with the raw exception text. Since aud-a28q the audit writers do not
/// throw, and since aud-a53 the record and each notification sit in their own guard, so a throw that reaches the catch is
/// one of the change's own steps. The handler names the step it is at in a local (<see cref="BeforeTheWrite"/>, then
/// <see cref="TheWrite"/>, then <see cref="AfterTheWrite"/>); the cause is <see cref="ExchangeServiceBase.ResolveFailure"/>'s
/// (aud-a23i) - a cmdlet's error as it wrote it, never the "running command stopped" wrapper. aud-a76: a throw at the write
/// that the service marks as never sent - a <see cref="PermissionWriteNotSubmittedException"/> - is
/// <see cref="TheConnection"/> instead (<see cref="StageOf"/>): nothing was written.
/// </remarks>
internal static class PermissionChangeFailure
{
    /// <summary>Before the write is made: nothing can have been written.</summary>
    internal const string BeforeTheWrite = "a step before the write";

    /// <summary>The write itself: it may or may not have taken.</summary>
    internal const string TheWrite = "the write";

    /// <summary>
    /// aud-a76. The connection the write needed, refused or failed before the write's command was sent: nothing can have been
    /// written. The services say so with a <see cref="PermissionWriteNotSubmittedException"/>.
    /// </summary>
    internal const string TheConnection = "the connection to Exchange";

    /// <summary>After the write returned: its result is known, and it was made, refused or failed as it reported.</summary>
    internal const string AfterTheWrite = "a step after the write";

    /// <summary>The banner, and the record's detail, for a throw at <paramref name="step"/>.</summary>
    internal static string Banner(string step, Exception ex)
    {
        var cause = Cause(ex);
        return step switch
        {
            BeforeTheWrite => $"The change was not made: {step} failed: {cause}. Nothing was written.",
            TheConnection => $"Nothing was written: {step} failed: {cause}.",
            TheWrite => $"Whether the change was made could not be confirmed: {step} failed: {cause}. Check the permissions before trying again.",
            _ => $"The change was written, but {step} failed: {cause}. Check the permissions to confirm the result.",
        };
    }

    // ---- once the write has returned ---------------------------------------------------------------------------------
    //
    // A write that returned has a result, and a throw from a step after it changes nothing of that result: the change
    // was made, refused or failed as the write reported, and is shown and recorded so - by a single change and by a
    // CSV row alike. What the throw adds is the step that failed and the notices that were therefore not sent. The
    // handlers name the step they are at, in the order below; AfterTheWrite is the first, the change's own record.

    /// <summary>The change's ordinary notification to the administrators.</summary>
    internal const string TellingTheAdministrators = "the notification to the administrators";

    /// <summary>The notice to the grantee - for a CSV row, its place in the run's one mail to them.</summary>
    internal const string TellingTheGrantee = "the notice to the grantee";

    /// <summary>The notice to the mailbox owner - for a CSV row, its place in the run's one mail to them.</summary>
    internal const string TellingTheOwner = "the notice to the mailbox owner";

    /// <summary>The mails owed for a Send As that one side of a synced mailbox has and the other does not.</summary>
    internal const string TheFollowUp = "the follow-up for a Send As written on one side only";

    /// <summary>What is left once every notice has been dealt with: nothing is unsent when it throws.</summary>
    internal const string Finishing = "the last step (every notice had been dealt with)";

    private static readonly string[] NoticesInOrder = [TellingTheAdministrators, TellingTheGrantee, TellingTheOwner, TheFollowUp];

    /// <summary>The record a later step's failure is written as, beside the change's own: the change's action with this.</summary>
    internal const string LaterStepRecordSuffix = "_Error";

    /// <summary>
    /// The field, true, on a calendar CSV row's later-step record, whose name a cloud row shares with the record of a row that
    /// threw before its write: it tells the audit the row's write had returned before the step failed.
    /// </summary>
    internal const string AfterTheWriteAuditKey = "failedAfterTheWrite";

    /// <summary>What that record is called in the log line written when it cannot be written.</summary>
    internal const string LaterStepRecord = "the record of a step that failed after the write";

    /// <summary>What a result says when the later step's own record could not be written - not the change's record.</summary>
    internal const string LaterStepRecordNotWritten = "The record of the step that failed could not be written.";

    /// <summary>
    /// The notices a change owed that had not been dealt with when a throw came at <paramref name="step"/>: the one in
    /// hand and those after it, less the ones the change never owed.
    /// </summary>
    /// <param name="administrators">Whether the change has a notification of its own for the administrators - a CSV row has none: its run has one.</param>
    /// <param name="people">Whether the grantee and the owner are told of this result.</param>
    /// <param name="followUp">Whether a Send As of this result is owed on one side.</param>
    /// <param name="grantee">Whether the grantee's own notice is owed, when it is not as <paramref name="people"/> says - a grantee that is no person to tell; null: as <paramref name="people"/>.</param>
    internal static IReadOnlyList<string> NotSent(string step, bool administrators, bool people, bool followUp, bool? grantee = null)
    {
        var reached = step == Finishing ? NoticesInOrder.Length : Math.Max(0, Array.IndexOf(NoticesInOrder, step));
        return NoticesInOrder.Skip(reached).Where(notice => notice switch
        {
            TellingTheAdministrators => administrators,
            TheFollowUp => followUp,
            TellingTheGrantee => people && (grantee ?? true),
            _ => people,
        }).ToList();
    }

    /// <summary>What a change whose write returned is said, filed and flagged as when a step after the write threw.</summary>
    /// <param name="Said">The write's result in its own words - "The change was written" only for one that was - the step that failed, and the notices not sent.</param>
    /// <param name="FiledAs">What the later step's record is filed under: Undetermined when the write left its outcome unknown, else Failed.</param>
    /// <param name="NotSent">The notices of <see cref="NotSent(string, bool, bool, bool)"/> that <see cref="Said"/> names.</param>
    internal readonly record struct LaterStepFailure(string Said, AuditResult FiledAs, IReadOnlyList<string> NotSent);

    /// <summary>
    /// What is said of a change whose write had returned <paramref name="written"/> when a step after it threw at
    /// <paramref name="step"/>. The result in hand stands: a change that was made is said as written, one that was
    /// refused or failed, or whose outcome the write left unknown, in its own words with nothing claimed as written.
    /// </summary>
    /// <param name="notSent">The notices left unsent (<see cref="NotSent(string, bool, bool, bool)"/>).</param>
    internal static LaterStepFailure LaterStep(string step, Exception ex, PermissionResult written, IReadOnlyList<string> notSent)
    {
        var said = written.Success
            ? $"{OwnWords(written.Message)}The change was written, but {step} failed: {Cause(ex)}."
            : $"{written.Message.Trim().TrimEnd('.')}. A later step also failed, {step}: {Cause(ex)}.";
        if (notSent.Count > 0)
            said += $" Not sent: {string.Join("; ", notSent)}.";
        return new(said, written.Unconfirmed ? AuditResult.Undetermined : AuditResult.Failed, notSent);
    }

    // A written change's own message - a warning it carries included - stands first, the later step after it.
    private static string OwnWords(string? message) =>
        string.IsNullOrWhiteSpace(message) ? "" : $"{message.Trim().TrimEnd('.')}. ";

    /// <summary>
    /// <paramref name="written"/> in the words its change shows it with when nothing after the write fails
    /// (<paramref name="worded"/>: a CSV row's own message, a banner's no-change wording), for the later step to be added to;
    /// the result as the write returned it when those words cannot be made. Asked from a catch, so it never throws.
    /// </summary>
    internal static PermissionResult InItsOwnWords(PermissionResult written, Func<PermissionResult, PermissionResult> worded)
    {
        try
        {
            return worded(written);
        }
        catch (Exception)
        {
            return written;
        }
    }

    /// <summary>
    /// What a result adds for the records of a change whose later step failed, each named for what it is: the change's
    /// own record (<paramref name="ownRecordWritten"/>), and the later step's (<paramref name="laterRecordWritten"/>).
    /// </summary>
    internal static string RecordNotes(bool ownRecordWritten, bool laterRecordWritten) =>
        (ownRecordWritten ? "" : " " + SelfGrantRefusalRecord.AuditRowNotWritten) + (laterRecordWritten ? "" : " " + LaterStepRecordNotWritten);

    /// <summary>
    /// A single change whose write returned <paramref name="written"/> and one of whose later steps then threw: the
    /// result to show - the write's own, success or not, saying the step that failed and what was not sent - once the
    /// later step is recorded (<paramref name="record"/>, given what to say and what to file it under) and, for a change
    /// whose outcome is unknown and whose administrators had not been told, they are told it is unconfirmed
    /// (<paramref name="tellAdministratorsUnconfirmed"/>). Never throws: a logger or a record that fails is not let out.
    /// </summary>
    internal static async Task<PermissionResult> LaterStepFailedAsync(string step, Exception ex, PermissionResult written, bool ownRecordWritten,
        bool people, bool followUp, Func<string, AuditResult, JsonlWriteOutcome> record, Func<string, Task> tellAdministratorsUnconfirmed,
        ILogger logger, string target, bool? grantee = null)
    {
        var notSent = NotSent(step, administrators: true, people, followUp, grantee);

        // An unconfirmed change's administrators are told here, as unconfirmed, so their notice is not left unsent.
        var unconfirmedOwed = written.Unconfirmed && notSent.Contains(TellingTheAdministrators);
        if (unconfirmedOwed)
            notSent = notSent.Where(notice => notice != TellingTheAdministrators).ToList();

        var later = LaterStep(step, ex, written, notSent);
        try
        {
            logger.LogWarning(ex, "A step after the permission change on {Target} failed ({Step}); the write's own result stands", target, step);
        }
        catch (Exception)
        {
            // The log is not what the operator is shown: the result below says it.
        }

        var laterRecorded = SelfGrantRefusalRecord.Recorded(() => record(later.Said, later.FiledAs), logger, target, LaterStepRecord);
        if (unconfirmedOwed)
        {
            try
            {
                await tellAdministratorsUnconfirmed(later.Said);
            }
            catch (Exception)
            {
                // Told or not, the result and the record say the change is unconfirmed.
            }
        }

        return written.WithMessage(later.Said + RecordNotes(ownRecordWritten, laterRecorded));
    }

    /// <summary>
    /// Whether a notice was owed, as <paramref name="asked"/> answers - whether the grantee and the owner are mailed at
    /// all, whether the result has anything to tell them. Asked from a catch, so it never throws: a question that
    /// cannot be answered counts as owed, and a notice is never left out of what a result says was not sent.
    /// </summary>
    internal static bool Owed(Func<bool> asked)
    {
        try
        {
            return asked();
        }
        catch (Exception)
        {
            return true;
        }
    }

    // A write never sent is told in its cause's words - the exception the service wrapped, not the wrapper.
    private static string Cause(Exception ex) =>
        OneLine(ExchangeServiceBase.ResolveFailure(ex is PermissionWriteNotSubmittedException { InnerException: { } wrapped } ? wrapped : ex).primary).TrimEnd('.');

    /// <summary>
    /// aud-a76. The stage a throw at <paramref name="step"/> came from, as the exception tells it: at <see cref="TheWrite"/>, a
    /// <see cref="PermissionWriteNotSubmittedException"/> - the service's word that the write's command was never sent - is
    /// <see cref="TheConnection"/>, where nothing can have been written; any other throw, and a throw at any other step, is
    /// the step's.
    /// </summary>
    internal static string StageOf(string step, Exception ex) =>
        step == TheWrite && ex is PermissionWriteNotSubmittedException ? TheConnection : step;

    /// <summary>
    /// kd-59. What an on-premises change says, banner and record, when the operator's cancel stopped it before its command was
    /// sent: the app's phrase for a cancel (kd-57), and that nothing was written. kd-81: a single Exchange Online change's too.
    /// </summary>
    internal const string CancelledBeforeTheWrite = AuditService.CancelledByTheOperator + " before the change was sent. Nothing was written.";

    /// <summary>kd-59. The record <see cref="CancelledBeforeTheWrite"/> is written as, for the log line if that write throws.</summary>
    internal const string CancelledChangeRecord = "the cancelled on-premises change";

    /// <summary>
    /// kd-81. The record of a single change (<c>SubmitSingle</c>) the operator's cancel stopped before anything was sent. Not
    /// <see cref="CancelledChangeRecord"/>, whose words would misname a change Exchange Online was to write.
    /// </summary>
    internal const string CancelledSingleChangeRecord = "the cancelled permission change";

    /// <summary>
    /// kd-59. Whether <paramref name="ex"/> is the operator's cancel of an on-premises change: a write the service says was
    /// never sent (aud-a76), stopped by a cancellation - at the credential fetch, and, since kd-58 A6 and A7, at the server's
    /// queue, the session's open, the connect or the last look before the mark - with the activity's token,
    /// <paramref name="activity"/>, cancelled. Any other throw, a cancellation the operator did not ask for included, is a
    /// failure in its own words. kd-81: a single Exchange Online change's own looks at the token - as it starts, by its wait
    /// for a pool connection (kd-58 A6, A7) and inside its pooled call before its first write command - leave the same way.
    /// </summary>
    internal static bool CancelledBeforeItWasSent(Exception ex, CancellationToken activity) =>
        ex is PermissionWriteNotSubmittedException { InnerException: OperationCanceledException } && activity.IsCancellationRequested;

    /// <summary>
    /// kd-81. <see cref="CancelledBeforeItWasSent(Exception, CancellationToken)"/> for a single change thrown at
    /// <paramref name="step"/>: also a cancellation at <see cref="BeforeTheWrite"/> - the location read's, which takes the
    /// activity's token at its on-premises credential fetch (kd-37's seam) and, since kd-58 A2 and A3, at its Exchange Online
    /// read and the rest of its on-premises read - with that token cancelled. Nothing can have been written at that step,
    /// so it is the operator's cancel before anything was sent. Any other throw is a failure in its own words.
    /// </summary>
    internal static bool CancelledBeforeItWasSent(Exception ex, string step, CancellationToken activity) =>
        CancelledBeforeItWasSent(ex, activity) || (step == BeforeTheWrite && ex is OperationCanceledException && activity.IsCancellationRequested);

    /// <summary>
    /// aud-a73. The result the record of a throw at <paramref name="step"/> is filed under: Undetermined at
    /// <see cref="TheWrite"/>, which may or may not have taken, as its banner says; Failed before the write and at
    /// <see cref="TheConnection"/> (aud-a76), when nothing was written, and after it, when the written change has its own row
    /// and this one says a later step failed.
    /// </summary>
    internal static AuditResult AuditResultOf(string step) => step == TheWrite ? AuditResult.Undetermined : AuditResult.Failed;

    /// <summary>
    /// aud-a70 (14). What a change's own record is filed under when its result says more than its success: Undetermined when a
    /// right's outcome is unknown (<see cref="PermissionResult.UnconfirmedRights"/>) - <paramref name="right"/>'s when one is
    /// named, any right's otherwise. Else null: Success or Failed from the success the record is given, as always.
    /// </summary>
    internal static AuditResult? FiledAs(PermissionResult result, string? right = null) =>
        (right is null ? result.Unconfirmed : result.UnconfirmedRights?.Contains(right) == true) ? AuditResult.Undetermined : null;

    /// <summary>
    /// What a CSV row is said and filed as when a step of it threw at <paramref name="step"/>, read as the single change
    /// reads a throw (<see cref="StageOf"/>). Before the write, and for a write the service says was never sent, nothing
    /// was written: the row failed, in the throw's own words. A throw during the write - sent, and not returned - leaves
    /// the row's outcome unknown: said with <see cref="Banner(string, Exception)"/>, filed Undetermined and flagged
    /// unconfirmed for the run's administrator mail.
    /// </summary>
    /// <remarks>A row whose write has returned is <see cref="BulkRowLaterStep"/>'s: its result stands.</remarks>
    internal static (string Said, AuditResult? FiledAs, bool Unconfirmed, string Status) BulkRowThrow(string step, Exception ex)
    {
        var stage = StageOf(step, ex);
        return stage is BeforeTheWrite or TheConnection
            ? (ex.Message, null, false, "ERROR")
            : (Banner(stage, ex), AuditResult.Undetermined, true, "ERROR");
    }

    /// <summary>
    /// A CSV row whose write returned <paramref name="written"/> and one of whose later steps then threw, as the single
    /// change is said (<see cref="LaterStep"/>): the row stays what its write returned - a success, or the refusal or
    /// failure it was, unconfirmed only when the write left it so - and says the step that failed and whose notices it
    /// left out of the run's mails. The later step is recorded beside the row's own record (<paramref name="record"/>,
    /// given what to say and what to file it under); a record that could not be written is named for which it was, and
    /// a row is "not recorded" for the run's administrator mail when the one missing is its own.
    /// </summary>
    internal static (string Said, string Status, bool Unconfirmed, bool AuditRowNotWritten) BulkRowLaterStep(string step, Exception ex,
        PermissionResult written, bool ownRecordWritten, bool people, bool followUp, Func<string, AuditResult, JsonlWriteOutcome> record,
        ILogger logger, string target, bool? grantee = null)
    {
        var later = LaterStep(step, ex, written, NotSent(step, administrators: false, people, followUp, grantee));
        var laterRecorded = SelfGrantRefusalRecord.Recorded(() => record(later.Said, later.FiledAs), logger, target, LaterStepRecord);
        return (later.Said + RecordNotes(ownRecordWritten, laterRecorded), written.Success ? "SUCCESS" : "FAILED", written.Unconfirmed,
            written.Success && !ownRecordWritten);
    }

    // aud-a70 (17). The banner is one line, and so is the record's error it becomes: a cause's line breaks and runs of white
    // space read as one space. The pool's "stopped" refusal is an ObjectDisposedException, whose message puts the object's
    // name on a line of its own.
    private static string OneLine(string text) => WhiteSpace.Replace(text, " ").Trim();

    private static readonly Regex WhiteSpace = new(@"\s+", RegexOptions.CultureInvariant);
}
