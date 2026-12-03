using System.Management.Automation;
using System.Security.Claims;
using ExchangeAdminWeb.Models;

namespace ExchangeAdminWeb.Services;

public class CalendarPermissionService : ExchangeServiceBase
{
    /// <summary>
    /// Module id for the servicer grant. Must match the catalog descriptor AND the page's own
    /// constant: PermissionValidator serves three modules, so a borrowed id would let a grant in
    /// one authorise the others.
    /// </summary>
    private const string ServicerModuleId = "CalendarPermissions";

    public CalendarPermissionService(ExoConnectionPool exoPool, DelineaService delineaService, ILogger<CalendarPermissionService> logger, IConfiguration config, ModuleCredentialService moduleCredentials, OperationTraceService operationTrace)
        : base(exoPool, delineaService, logger, config["OnPremExchange:ServerUri"] ?? "", moduleCredentials, "CalendarPermissions", operationTrace) { }

    /// <summary>
    /// Test seam: run in a CSV row once its write has returned, so a test can make a step after the write fail and drive
    /// the loop's own handling of it. Null in production.
    /// </summary>
    internal Action? AfterACsvRowsWrite { get; set; }

    /// <param name="targetMailbox">The operator's input, for the message only.</param>
    /// <param name="mailbox">
    /// The mailbox the protected-principal check validated (aud-a2d). Its GUID is the mailbox part
    /// of the folder identity written; null refuses before a connection is borrowed.
    /// </param>
    /// <param name="cancellationToken">
    /// kd-81. The page's activity token, the one the navigation guard cancels - looked at as Mailbox Permissions' change looks
    /// at its own, only before anything is sent: as the change starts - a token already cancelled asks the pool for nothing
    /// (kd-76's shape); by the pool's wait for a free connection and as that wait returns (kd-58 A7, E4) - a cancel during the
    /// wait ends the change at once, no connection used; and inside the pooled call, the connection held and the reads done,
    /// immediately before the Set is built. <c>RunAsync</c> takes a throw in its call for a failed write, so there the look
    /// marks the cancel and the call returns before its command; the cancel is thrown once <c>RunAsync</c> has returned,
    /// inside the mark (kd-75's shape): a <see cref="PermissionWriteNotSubmittedException"/>, nothing sent, which the page
    /// files Cancelled (kd-57, kd-59). Nothing after the Set looks at it - the Add it falls back to included. The CSV loop
    /// passes none, so its rows run as before.
    /// </param>
    /// <param name="authority">
    /// Everything the change was allowed on, asked once more immediately before the Set - the connection held and the
    /// reads done - and again before the Add that follows a Set answered "no entry": a refusal there sends nothing more
    /// and is the change's refusal (<see cref="PermissionResult.RecheckRefusal"/>). None handed over refuses.
    /// </param>
    public async Task<PermissionResult> SetCalendarPermissionAsync(string targetMailbox, ValidatedMailbox? mailbox, string user, CalendarAccessRight accessRight,
        CancellationToken cancellationToken = default, WriteAuthority? authority = null)
    {
        if (mailbox is null)
            return PermissionResult.Fail(ValidatedMailbox.Refusal(targetMailbox));
        var recheck = new CommandRecheck(authority, _logger, "a calendar permission write");
        string? refusedAtTheCommand = null; // the permission asked immediately before the Set refused: nothing was sent
        string? setNote = null; // the servicer note of the grant that held at the Set's ask
        var builtIn = BuiltInEntry(user); // an entry of the folder, named as it is: nothing is looked up for it

        string? calendarPath = null;
        string? resolvedMailbox = null;
        var unanswered = false; // the write command's own failure left its outcome unknown (OutcomeUnknown)
        var cancelledBeforeTheSet = false; // kd-81: the look inside the call saw the operator's cancel
        var setChangedNothing = false; // sweep item 21: Exchange warned the Set changed nothing
        var addFoundAnEntry = false; // the Add after the Set's "no entry" was answered that an entry exists
        (string? Rights, string? Unread) shown = default; // the entry as read back once the Set (or its Add) returned
        string? named = null; // who the Set was sent for, once it was sent: the result carries it for the record
        var refusedAtBinding = false; // the mailbox or the grantee could not be bound: nothing was sent

        // aud-a76. RunAsync makes every failure of the operation a result, so the one throw that leaves is the pool's - its
        // borrow, before the mark below - and it leaves as a PermissionWriteNotSubmittedException: nothing was sent. kd-81: and
        // the operator's cancel, thrown before the mark too.
        var submission = new PermissionWriteSubmission();
        var result = await submission.TrackAsync(async () =>
        {
            // kd-81 (kd-76's shape). A token already cancelled starts nothing: no connection is asked for.
            cancellationToken.ThrowIfCancellationRequested();
            var setResult = await RunAsync((ps, tracker) =>
            {
                // The one recipient Exchange Online answers the name with, by its own GUID: what the Set and the Add
                // name, so neither resolves the typed string again for itself. A built-in entry is named by Exchange's own
                // spelling of it, as on-premises. A binding that fails sends nothing: the change is refused there.
                string grantee;
                refusedAtBinding = true;
                resolvedMailbox = BindValidatedMailbox(ps, tracker, mailbox);
                grantee = builtIn ?? BindGranteeByName(ps, tracker, user, removal: false);
                refusedAtBinding = false;

                // aud-a2d. The folder identity was built from the primary address the TYPED string
                // resolved to, and Exchange resolved that address again on write. It is built from the
                // validated mailbox's GUID now, and the folder name is read from that mailbox too - a
                // localized name ("Kalender") belongs to one mailbox, not to whatever a string names.
                calendarPath = GetCalendarFolderName(ps, mailbox.Identity);
                var level = accessRight.ToString();

                // kd-81. A cancel made since the pool's wait returned - during the reads above - is looked at here, the
                // connection held and the reads done, before the Set is built (kd-58 A7: one made during the wait ended the
                // change there). Marked rather than thrown: RunAsync takes a throw in its call for a failed Set. The Set is
                // not retried, so no earlier attempt can have sent anything.
                if (cancellationToken.IsCancellationRequested)
                {
                    cancelledBeforeTheSet = true;
                    return;
                }
                if (RefusalAtTheCommand(recheck) is { } withdrawn)
                {
                    refusedAtTheCommand = withdrawn; // nothing was sent
                    return;
                }
                if (cancellationToken.IsCancellationRequested)
                {
                    cancelledBeforeTheSet = true; // a cancel made while the ask above was answered: still nothing sent
                    return;
                }

                ps.AddCommand("Set-MailboxFolderPermission")
                  .AddParameter("Identity", calendarPath)
                  .AddParameter("User", grantee)
                  .AddParameter("AccessRights", level)
                  .AddParameter("ErrorAction", "Stop");
                setNote = authority?.ServicedNote;
                submission.Submitting(); // aud-a76: the write command is invoked next
                named = builtIn is null ? grantee : null; // a built-in entry is no recipient bound for the change
                // The Set and its Add fallback each read their own failure, on a tracker of their own: carried to the attempt's
                // tracker, which the pool reads to discard the connection, and asked whether the command's outcome is unknown,
                // which Unanswered reads.
                var set = new ConnectionErrorTracker();
                try
                {
                    // Sweep item 21: a Set at the level the entry already holds is answered with Exchange's "no settings
                    // ... have been modified" warning and no error. Read from a warning stream cleared for this Set alone;
                    // an Add after a refused Set is a change, so only the Set's own answer is read.
                    ps.Streams.Warning.Clear();
                    Invoke(ps, set);
                    setChangedNothing = ExchangeNoChangeWarning.SaysNothingChanged(ps);
                }
                catch (Exception setFailure) when (AnsweredNoPermissionEntry(setFailure, set))
                {
                    // Exchange answered that the user holds no entry on the folder to set: add one. The one refusal an Add
                    // follows - any other is the write's own answer. The Add is a write of its own, so everything the change
                    // was allowed on is asked again before it; the Set changed nothing, so a refusal here leaves nothing written.
                    ps.Commands.Clear();
                    ps.Streams.Error.Clear();
                    if (RefusalAtTheCommand(recheck) is { } withdrawnBeforeTheAdd)
                    {
                        refusedAtTheCommand = withdrawnBeforeTheAdd;
                        return;
                    }
                    ps.AddCommand("Add-MailboxFolderPermission")
                      .AddParameter("Identity", calendarPath)
                      .AddParameter("User", grantee)
                      .AddParameter("AccessRights", level)
                      .AddParameter("ErrorAction", "Stop");
                    var add = new ConnectionErrorTracker();
                    try
                    {
                        Invoke(ps, add);
                    }
                    catch (Exception addFailure) when (AnsweredExistingPermissionEntry(addFailure, add))
                    {
                        // Exchange answered the Add that the user holds an entry after all: what it holds is read back below.
                        addFoundAnEntry = true;
                    }
                    catch (Exception addFailure) when (!(unanswered = OutcomeUnknown(addFailure, add)))
                    {
                        // Sweep-f item 25: Exchange's refusal of the Add, said as the Add's, after the Set's "no entry".
                        throw new InvalidOperationException(
                            $"Add-MailboxFolderPermission failed for {user} on {calendarPath}, after Set-MailboxFolderPermission answered that the user holds no entry there: {ResolveFailure(addFailure).primary.Trim().TrimEnd('.')}.", addFailure);
                    }
                    finally
                    {
                        Carry(add, tracker);
                    }
                }
                catch (Exception setFailure) when (!(unanswered = OutcomeUnknown(setFailure, set)))
                {
                    // Sweep-f item 25. Any other refusal of the Set is its own answer, reported as the Set's, in Exchange's words:
                    // no Add is sent (it would meet the same refusal, or hide it). It read as the bare error text, nothing saying
                    // which command refused or that no entry was added.
                    throw new InvalidOperationException(
                        $"Set-MailboxFolderPermission failed for {user} on {calendarPath}: {ResolveFailure(setFailure).primary.Trim().TrimEnd('.')}. No entry was added: Exchange did not answer that the user holds none.", setFailure);
                }
                finally
                {
                    // A Set whose session failed once it was sent is not followed by anything on that session: it may have
                    // taken, and an Add sent there met the pre-flight error, which read as "nothing ran" (kd-43).
                    Carry(set, tracker);
                }

                // A command that returned is no proof the level is there: the entry is read back on the same folder, for
                // the same grantee, before the change is called done.
                shown = ReadBackEntry(ps, () => ps.AddCommand("Get-MailboxFolderPermission")
                    .AddParameter("Identity", calendarPath)
                    .AddParameter("User", grantee)
                    .AddParameter("ErrorAction", "Stop"));
            }, () => ($"{user} granted {accessRight} permission on the calendar of {resolvedMailbox} ({calendarPath})", null),
                cancellationToken: cancellationToken); // kd-58 A7 (E4): the wait for a connection takes the token, the call does not

            // kd-81. Thrown here, once the pool has the connection back, inside the mark: nothing was sent, so it leaves as not
            // sent - not as the failed Set RunAsync would have made of a throw in its call.
            if (cancelledBeforeTheSet)
                throw new OperationCanceledException(cancellationToken);
            if (refusedAtTheCommand is not null)
                return submission.Submitted
                    ? SetSentAddRefused(recheck.Refusal!, user, $"the calendar of {resolvedMailbox} ({calendarPath})", setNote)
                    : RefusedAtTheRecheck(recheck.Refusal!);
            return ReadBackDecides(setResult, shown, accessRight.ToString(), setChangedNothing, user, $"the calendar of {resolvedMailbox} ({calendarPath})", addFoundAnEntry);
        });
        return RefusedAtBindingIf(refusedAtBinding, Unanswered(result, submission, unanswered, $"Whether {user} was granted {accessRight} on the calendar of {resolvedMailbox ?? targetMailbox} could not be confirmed"))
            .WithWrittenGrantee(named);
    }

    /// <param name="mailbox">As on <see cref="SetCalendarPermissionAsync"/>: null refuses.</param>
    /// <param name="cancellationToken">
    /// kd-81. As on <see cref="SetCalendarPermissionAsync"/>, and the look inside the call only while nothing has been sent: the
    /// pool runs this removal again when its session answers with the pre-flight error, and a run after one that reached its
    /// command comes after the first write command, which nothing looks past (kd-59; the mark is never cleared, aud-a76).
    /// kd-58 A7: the pool's wait for a connection takes it on the same terms - until the removal claims its send.
    /// </param>
    /// <param name="authority">As on <see cref="SetCalendarPermissionAsync"/>: asked once more immediately before the removal, on every attempt.</param>
    public async Task<PermissionResult> RemoveCalendarPermissionAsync(string targetMailbox, ValidatedMailbox? mailbox, string user,
        CancellationToken cancellationToken = default, WriteAuthority? authority = null)
    {
        if (mailbox is null)
            return PermissionResult.Fail(ValidatedMailbox.Refusal(targetMailbox));
        var recheck = new CommandRecheck(authority, _logger, "a calendar permission write");
        string? refusedAtTheCommand = null; // as the Set's
        var builtIn = BuiltInEntry(user); // as the Set's

        string? calendarPath = null;
        string? resolvedMailbox = null;
        var unanswered = false; // as the Set's: the removal command's own failure left its outcome unknown
        var noEntry = false; // Exchange answered the removal that the user holds no entry on the folder
        var cancelledBeforeTheRemoval = false; // kd-81: as the Set's
        string? named = null; // as the Set's: who the removal was sent for, once it was sent
        var refusedAtBinding = false; // as the Set's

        // kd-58 A7 (E4). The token the removal's borrow takes: the caller's, until the removal claims its send - then none. The
        // pool runs this removal again when its session answers with the pre-flight error, and that retry's borrow comes after
        // the first write command, which nothing looks past (kd-59). So the claim and the cancel are settled once, under one
        // lock: a cancel before the claim ends the wait for a connection - at once - and one after it reaches nothing, so a
        // retry still runs.
        var claim = new object();
        var claimed = false;
        using var beforeTheClaim = new CancellationTokenSource();
        using var endsTheWait = cancellationToken.Register(() =>
        {
            lock (claim)
            {
                if (claimed)
                    return;
            }
            beforeTheClaim.Cancel();
        });

        // Single-write (Remove-MailboxFolderPermission): safe to retry on a dead pooled session.
        // The preceding Get-* validations are reads. SetCalendarPermissionAsync is deliberately
        // NOT opted in: it is a Set-then-fallback-Add (two writes) per the retry-safety audit.
        // aud-a76: marked as SetCalendarPermissionAsync is. The mark outlives a retry: once a first
        // attempt reached its command, a retry whose borrow then fails is still a submitted write.
        var submission = new PermissionWriteSubmission();
        var result = await submission.TrackAsync(async () =>
        {
            cancellationToken.ThrowIfCancellationRequested(); // kd-81 (kd-76's shape): a token already cancelled starts nothing
            var removal = await RunAsync((ps, tracker) =>
            {
                // As the Set names its grantee: the one recipient the name answers as, by its GUID - or, for a removal
                // typed as a SID - alone, or as the folder shows it - that entry as typed, with nothing resolved for it; a
                // built-in entry as the Set names it. As the Set's, a binding that fails sends nothing.
                refusedAtBinding = true;
                resolvedMailbox = BindValidatedMailbox(ps, tracker, mailbox);
                var folderSid = builtIn is null ? TypedFolderSid(user) : null;
                var grantee = builtIn ?? folderSid?.Named ?? BindGranteeByName(ps, tracker, user, removal: true);
                refusedAtBinding = false;

                // The validated mailbox's folder, by its GUID - see SetCalendarPermissionAsync.
                calendarPath = GetCalendarFolderName(ps, mailbox.Identity);

                // kd-81. As the Set's look, and only while nothing has been sent: an attempt after one that reached its
                // command - the pool's retry on the pre-flight error - comes after the first write command (see the parameter).
                // kd-58 A7: settled with the cancel under the claim's lock, so the borrow's token stops where this look stops.
                // Everything the removal was allowed on, asked once more immediately before its command on every attempt: the
                // pool runs it again only after the pre-flight error, which shows the earlier attempt's command never ran.
                if (RefusalAtTheCommand(recheck) is { } withdrawn)
                {
                    refusedAtTheCommand = withdrawn;
                    return;
                }
                lock (claim)
                {
                    if (!claimed)
                    {
                        if (cancellationToken.IsCancellationRequested)
                        {
                            cancelledBeforeTheRemoval = true;
                            return;
                        }
                        claimed = true;
                    }
                }

                ps.AddCommand("Remove-MailboxFolderPermission")
                  .AddParameter("Identity", calendarPath)
                  .AddParameter("User", grantee)
                  .AddParameter("Confirm", false);
                submission.Submitting(); // aud-a76: the write command is invoked next
                named = builtIn is null ? folderSid?.Sid ?? grantee : null; // as the Set's; an entry typed by its SID is recorded by the SID
                try
                {
                    Invoke(ps, tracker);
                }
                catch (Exception removalFailure)
                {
                    // Whether this attempt's command left its outcome unknown, for Unanswered: a retry's attempt replaces
                    // the first's, which the pool retries only on the pre-flight error. The failure goes on as it is.
                    // Exchange's answer that the user holds no entry is known whatever its shape: there is nothing of
                    // theirs on the folder, and the removal is the plain failure that says so - except of an entry typed
                    // by its SID, as the folder showed it: the Exchange Online module sends a request again by itself on
                    // some server errors, so that answer can follow this removal's own first send, whose answer was lost.
                    // Whether this removal took it away is then unknown.
                    noEntry = AnsweredNoPermissionEntry(removalFailure, tracker);
                    unanswered = noEntry ? folderSid is not null : OutcomeUnknown(removalFailure, tracker);
                    throw;
                }
            }, () => ($"Calendar permission removed for {user} on the calendar of {resolvedMailbox} ({calendarPath})", null), allowRetry: true,
                cancellationToken: beforeTheClaim.Token); // kd-58 A7 (E4): the wait for a connection takes the token until the claim

            if (cancelledBeforeTheRemoval)
                throw new OperationCanceledException(cancellationToken); // kd-81: as the Set's, inside the mark: nothing was sent
            if (refusedAtTheCommand is not null)
                return RefusedAtTheRecheck(recheck.Refusal!); // as the Set's
            return removal;
        });
        if (noEntry && !result.Success)
            result = result.WithMessage($"{result.Message.Trim().TrimEnd('.')}.{NoEntryNow(user)}");
        // A binding that failed on the pool's retry, after an earlier attempt sent the removal, is no refusal before the
        // write: the change was sent, and says the retry could not bind it again.
        var sentBeforeTheBinding = refusedAtBinding && submission.Submitted;
        if (sentBeforeTheBinding && !result.Success)
            result = result.WithMessage($"{result.Message.Trim().TrimEnd('.')}. {RetryNotBound}");
        return RefusedAtBindingIf(refusedAtBinding && !sentBeforeTheBinding, Unanswered(result, submission, unanswered, $"Whether the calendar permission of {user} on the calendar of {resolvedMailbox ?? targetMailbox} was removed could not be confirmed"))
            .WithWrittenGrantee(named);
    }

    /// <summary>
    /// A Set that was sent and answered "no entry", whose Add the re-check then refused: failed, carrying the refusal -
    /// which stops a CSV run as any refusal of the operator does - with no step refused before a write, since the Set was
    /// sent (<see cref="SentBeforeTheRefusal"/>), and the note of the grant that held at the Set's ask.
    /// </summary>
    internal static PermissionResult SetSentAddRefused(WriteRefusal refusal, string user, string where, string? setNote) => new()
    {
        Success = false,
        Message = $"Set-MailboxFolderPermission was sent for {user} on {where}, and Exchange answered that they hold no entry there; "
            + $"the Add-MailboxFolderPermission that follows was not sent: {MailboxPermissionService.RefusedBefore(refusal, "the Add")}. "
            + "No permission on the calendar was changed.",
        RecheckRefusal = refusal,
        ServicedNote = setNote,
    };

    /// <summary>
    /// Whether a calendar change's re-check refused once a command of it had been sent (<see cref="SetSentAddRefused"/>):
    /// a refusal with no step refused before a write. Every refusal that sent nothing names that step.
    /// </summary>
    internal static bool SentBeforeTheRefusal(PermissionResult result) => result.RecheckRefusal is not null && result.RefusedBeforeWrite is null;

    /// <summary>
    /// The servicer note a change's record carries: the grant that held at the last ask that let a write go; for a Set
    /// sent before its Add was refused, the grant that held at the Set's ask; none for a refusal that sent nothing.
    /// </summary>
    internal static string? NoteOfTheWritten(PermissionResult result, WriteAuthority? authority) =>
        result.RecheckRefusal is null ? authority?.ServicedNote : SentBeforeTheRefusal(result) ? result.ServicedNote : null;

    /// <summary>
    /// What a removal Exchange answered "no existing permission entry" says beside Exchange's words, on either side: the
    /// state Exchange reports, and nothing of how it came about. The user may never have held an entry, or an earlier
    /// send of this very command - the Exchange Online module sends a request again by itself - may have removed it.
    /// </summary>
    internal static string NoEntryNow(string user) => $" Exchange reports no permission entry for {user} on this calendar now.";

    /// <summary>What a removal says whose retry could not bind the change again after an earlier attempt sent it.</summary>
    internal const string RetryNotBound =
        "The removal was sent once, on a connection that answered with the error Exchange gives before it runs a command, and the retry on a fresh connection could not bind the change again.";

    /// <summary>kd-43. What <paramref name="from"/> - one command's tracker - flagged, carried to <paramref name="to"/>, the attempt's.</summary>
    internal static void Carry(ConnectionErrorTracker from, ConnectionErrorTracker to)
    {
        to.HasConnectionError |= from.HasConnectionError;
        to.HasRetriablePrecheckError |= from.HasRetriablePrecheckError;
    }

    /// <summary>
    /// kd-43. Whether a failed <c>Set-MailboxFolderPermission</c> is Exchange's answer that the user holds no entry on the
    /// folder to set - the one refusal an <c>Add-MailboxFolderPermission</c> follows. Read from the error's words or its
    /// identifier anywhere in the chain (labelled assumption, not probed: Exchange Online says "There is no existing
    /// permission entry found for user" and names <c>UserNotFoundInPermissionEntryException</c>).
    /// </summary>
    /// <remarks>
    /// Sweep-f item 25. Matched on the error class, not on one sentence: the exception type's name
    /// (<c>UserNotFoundInPermissionEntryException</c>) wherever it appears - the exception itself or one it wraps, the error
    /// record's exception and its fully qualified error id, and the "|type|message" prefix the EXO V3 module puts on a REST
    /// error's text - and the wordings "no existing permission entry" and "no permission entry" (Exchange's sentence, and a
    /// rewording that drops "existing"), in the message, the error record's text (its details when it carries any) and
    /// every captured error. Case-insensitive. Never matched: Add's own "An existing permission entry was found for user" (the
    /// opposite answer), or any other refusal - that is the Set's own answer, and an Add would meet it too.
    /// </remarks>
    internal static bool NamesNoPermissionEntry(Exception ex) => Names(ex, NoEntry);

    // Whether a failure names the answer of `sentence` - by its words or its error type - anywhere in its chain.
    private static bool Names(Exception ex, AnswerSentence sentence)
    {
        for (var (e, depth) = (ex, 0); e is not null && depth < 16; e = e.InnerException, depth++)
        {
            if (sentence.Says(e.Message) || sentence.Says(e.GetType().Name) || (e.Data[PsErrorsDataKey] is string[] errors && errors.Any(sentence.Says)))
                return true;
            if ((e as IContainsErrorRecord)?.ErrorRecord is { } record
                && (sentence.Says(record.ToString())
                    || sentence.Says(record.FullyQualifiedErrorId)
                    || sentence.Says(record.Exception?.GetType().Name)
                    || (record.Exception is { } inner && !ReferenceEquals(inner, e) && Names(inner, sentence))))
                return true;
        }

        return false;
    }

    /// <summary>
    /// Whether a failed Set is Exchange's answer that the user holds no entry, so an Add may follow. It names that
    /// refusal (<see cref="NamesNoPermissionEntry"/>), which only an Exchange that processed the Set says; nothing in the
    /// failure's structure shows its answer was lost; and either its structure shows a refusal by the cmdlet, or - when
    /// only its words say so - nothing says the Set's session failed: no word of a dead session, no broken transport, not
    /// the pre-flight error. Words may hold the Add back; they never send it past a session that failed.
    /// </summary>
    /// <remarks>
    /// A Set that names no entry beside a session that failed is followed by nothing: whether it took is unknown, and an
    /// Add would go out on that session.
    /// </remarks>
    internal static bool AnsweredNoPermissionEntry(Exception setFailure, ConnectionErrorTracker set) =>
        AnsweredNoPermissionEntry(setFailure, set, []);

    /// <summary>
    /// <see cref="AnsweredNoPermissionEntry(Exception, ConnectionErrorTracker)"/> for a caller that holds other names
    /// Exchange may quote the user by than the value the command sent - the display name of a group the command named
    /// by its address. Each is left out of the failure's words exactly, as what the command sent is, so that a full
    /// stop or a dead session's word inside the name is not read as the failure's own.
    /// </summary>
    /// <param name="echoedAs">Those names; none changes nothing.</param>
    internal static bool AnsweredNoPermissionEntry(Exception setFailure, ConnectionErrorTracker set, IReadOnlyCollection<string> echoedAs) =>
        Answered(setFailure, set, echoedAs, NoEntry);

    /// <summary>
    /// Whether a failed Add is Exchange's answer that the user already holds an entry on the folder - "An existing
    /// permission entry was found for user: ..." - read as narrowly as <see cref="AnsweredNoPermissionEntry(Exception,
    /// ConnectionErrorTracker, IReadOnlyCollection{string})"/> reads the opposite answer: that one sentence or its error
    /// type (labelled assumption, not probed: <c>UserAlreadyExistsInPermissionEntryException</c>), nothing in the failure's
    /// structure showing its answer was lost, and - when only its words say so - nothing saying its session failed.
    /// What the folder then holds is not known from it: the caller reads the entry back.
    /// </summary>
    /// <param name="echoedAs">As on <see cref="AnsweredNoPermissionEntry(Exception, ConnectionErrorTracker, IReadOnlyCollection{string})"/>.</param>
    internal static bool AnsweredExistingPermissionEntry(Exception addFailure, ConnectionErrorTracker add, IReadOnlyCollection<string>? echoedAs = null) =>
        Answered(addFailure, add, echoedAs ?? [], ExistingEntry);

    private static bool Answered(Exception failure, ConnectionErrorTracker tracker, IReadOnlyCollection<string> echoedAs, AnswerSentence sentence)
    {
        if (!Names(failure, sentence))
            return false;

        var reading = ReadFailure(failure, tracker);
        return reading != FailureReading.AnswerLost
            && (reading == FailureReading.Answered || !SaysItsSessionFailed(failure, echoedAs.Count == 0 ? tracker.Sent : [.. tracker.Sent, .. echoedAs], sentence));
    }

    // Whether the failure's own words say its session failed - a dead session's words, the pre-flight error's - in every
    // text the failure carries: its messages, its records, the errors its invoke captured. Read outside the user the
    // answer's sentence names: "... found for user: <name>" ends with a name, and a grantee called Session Host, or one
    // at connection.example, is no dead session.
    private static bool SaysItsSessionFailed(Exception failure, IReadOnlyCollection<string> sent, AnswerSentence sentence)
    {
        for (var (e, depth) = (failure, 0); e is not null && depth < 16; e = e.InnerException, depth++)
        {
            var texts = (e.Data[PsErrorsDataKey] as string[] ?? [])
                .Append(e.Message)
                .Append((e as IContainsErrorRecord)?.ErrorRecord?.ToString());
            if (texts.Any(text => text is not null && IsConnectionError(new InvalidOperationException(sentence.WithoutTheUserNamed(text, sent)))))
                return true;
        }

        return false;
    }

    /// <summary>
    /// One of Exchange's two answers about a folder entry, as a failure carries it: <paramref name="Marks"/>, the words and
    /// type names it is recognised by, and <paramref name="Lead"/>, its sentence up to the colon after which it names the user.
    /// </summary>
    private sealed record AnswerSentence(string[] Marks, string Lead)
    {
        // Where a name the sentence gives ends: the full stop that ends the sentence, a comma, a semicolon or a closing
        // bracket, or the end of the line or of one captured error.
        private const string NameEnds = @"(?=\.(?:\s|$)|[|\r\n,;)]|$)";

        private const System.Text.RegularExpressions.RegexOptions Options =
            System.Text.RegularExpressions.RegexOptions.CultureInvariant | System.Text.RegularExpressions.RegexOptions.IgnoreCase;

        // The fallback, for a name Exchange echoes in another form than any handed over: the name after the colon left
        // out, to where a name can end. What follows is still read.
        private readonly System.Text.RegularExpressions.Regex _userNamed = new($@"({Lead}[^:|\r\n]*:)[^|\r\n,;)]*?{NameEnds}", Options);

        public bool Says(string? text) => text is not null && Marks.Any(mark => text.Contains(mark, StringComparison.OrdinalIgnoreCase));

        // A failure's text without the user its sentence names. First, exactly, a value the command itself was given or a
        // name the caller handed over - whatever punctuation it holds, the longest first - and only where the sentence names
        // the user: after its colon, as the one whole name there. Anywhere else such a value is the failure's own words, so
        // a short name ("Session") never blanks a dead session's words. Then the fallback's cut.
        public string WithoutTheUserNamed(string text, IReadOnlyCollection<string> names)
        {
            var whole = names.Where(name => name.Length > 1).OrderByDescending(name => name.Length).Select(name => System.Text.RegularExpressions.Regex.Escape(name)).ToList();
            if (whole.Count > 0)
                text = System.Text.RegularExpressions.Regex.Replace(text, $@"({Lead}[^:|\r\n]*:)\s*(?:{string.Join("|", whole)}){NameEnds}", "$1", Options);
            return _userNamed.Replace(text, "$1");
        }
    }

    private static readonly AnswerSentence NoEntry =
        new(["UserNotFoundInPermissionEntry", "no existing permission entry", "no permission entry"], "no (?:existing )?permission entry");

    private static readonly AnswerSentence ExistingEntry =
        new(["UserAlreadyExistsInPermissionEntry", "an existing permission entry was found"], "an existing permission entry was found");

    /// <summary>aud-a70 (14). The right a calendar write's <see cref="PermissionResult.UnconfirmedRights"/> names: its one folder permission.</summary>
    internal const string CalendarRight = "Calendar";

    /// <summary>aud-a70 (14). A calendar write whose outcome is unknown: not a success, its one folder permission unconfirmed.</summary>
    private static PermissionResult NotConfirmed(string message, string? detail = null) =>
        new() { Success = false, Message = message, Detail = detail, UnconfirmedRights = [CalendarRight] };

    /// <summary>
    /// The entry a calendar Set left, read with the one command <paramref name="addRead"/> puts on <paramref name="ps"/>:
    /// its access rights as one text, or why there are none to compare - never a throw, since the write is already done.
    /// ASSUMPTION, unverified: Exchange answers a level set by its name with that name alone in <c>AccessRights</c>.
    /// </summary>
    private (string? Rights, string? Unread) ReadBackEntry(PowerShell ps, Action addRead)
    {
        try
        {
            ps.Commands.Clear();
            ps.Streams.Error.Clear();
            addRead();
            var entry = Invoke(ps).FirstOrDefault();
            if (entry is null)
                return (null, "found no entry for them");
            var rights = string.Join(",", AccessRightsOf(entry));
            return rights.Length == 0 ? (null, "showed no access rights on their entry") : (rights, null);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "The read-back of a calendar permission entry failed");
            return (null, $"failed: {ResolveFailure(ex).primary.Trim().TrimEnd('.')}");
        }
        finally
        {
            ps.Commands.Clear();
        }
    }

    /// <summary>
    /// The access rights a folder permission row holds, each by its own text, trimmed, empty ones dropped, a comma-joined
    /// text taken as its parts. A right of a row deserialized through remoting is a deserialized object: its text is what
    /// the <see cref="PSObject"/> itself gives, never its base object's, which is empty.
    /// </summary>
    internal static List<string> AccessRightsOf(PSObject entry)
    {
        var value = entry.Properties["AccessRights"]?.Value;
        IEnumerable<object?> rights = value switch
        {
            null => [],
            string or PSObject { BaseObject: string } => [value],
            PSObject { BaseObject: System.Collections.IEnumerable many } => many.Cast<object?>(),
            System.Collections.IEnumerable many => many.Cast<object?>(),
            _ => [value],
        };
        return [.. rights.SelectMany(right => (right?.ToString() ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))];
    }

    /// <summary>
    /// A calendar Set's result once its entry is read back (<see cref="ReadBackEntry"/>). The entry at
    /// <paramref name="level"/> confirms it - a no change where Exchange answered that nothing changed; anything else, or
    /// a read that failed, leaves it not confirmed: the command was accepted, and what the read-back showed. Any other
    /// result stands as it is.
    /// </summary>
    /// <param name="addFoundAnEntry">
    /// The Add that followed the Set's "no entry" was answered that an entry exists (<see cref="AnsweredExistingPermissionEntry"/>):
    /// nothing was written, so the entry at <paramref name="level"/> is a no change, and any other reading is not confirmed.
    /// </param>
    internal static PermissionResult ReadBackDecides(PermissionResult accepted, (string? Rights, string? Unread) shown, string level, bool changedNothing,
        string user, string where, bool addFoundAnEntry = false)
    {
        if (!accepted.Success)
            return accepted;
        var read = shown.Rights is { } held ? $"the entry read back holds {held}" : $"the read-back {shown.Unread}";
        if (addFoundAnEntry)
        {
            return shown.Rights is { } inPlace && string.Equals(inPlace, level, StringComparison.OrdinalIgnoreCase)
                ? accepted.WithMessage($"No change: {user} already had {level} on {where} (Exchange answered the Add that an entry exists, and it reads back at {level}).")
                    .WithUnchangedRights([CalendarRight])
                : NotConfirmed($"Exchange answered that {user} holds no entry on {where}, then answered the Add that one exists, and {read}. " +
                    "The change is not confirmed. Check the permissions before trying again.", accepted.Detail);
        }
        if (shown.Rights is { } rights && string.Equals(rights, level, StringComparison.OrdinalIgnoreCase))
            return changedNothing
                ? accepted.WithMessage($"No change: {user} already had {level} on {where} (Exchange reported nothing to set).").WithUnchangedRights([CalendarRight])
                : accepted;
        return NotConfirmed($"Exchange accepted the change of {user} to {level} on {where}{(changedNothing ? ", answering that nothing changed" : "")}, " +
            $"but {read}. The change is not confirmed. Check the permissions before trying again.", accepted.Detail);
    }

    /// <summary>A calendar change that succeeded and that Exchange answered as changing nothing: no one is told of a change.</summary>
    internal static bool ChangedNothing(PermissionResult result) => result.Success && result.UnchangedRights is { Count: > 0 };

    /// <summary>What a CSV row says whose Set of <paramref name="level"/> Exchange answered as changing nothing.</summary>
    internal static string NoChangeRow(string user, string level, string target) =>
        $"No change: {user} already had {level} on the calendar of {target} (Exchange reported nothing to set).";

    /// <summary>
    /// A calendar change's record, marked as changing nothing (<see cref="MailboxPermissionService.NothingChangedAuditKey"/>)
    /// where it did, and - where its re-check refused once a command had been sent - as a change that attempted a mutation.
    /// </summary>
    internal static Dictionary<string, object?>? WithNothingChanged(Dictionary<string, object?>? extra, PermissionResult result)
    {
        if (SentBeforeTheRefusal(result))
            extra = new Dictionary<string, object?>(extra ?? new Dictionary<string, object?>()) { ["mutationAttempted"] = true };
        return ChangedNothing(result)
            ? new Dictionary<string, object?>(extra ?? new Dictionary<string, object?>()) { [MailboxPermissionService.NothingChangedAuditKey] = true }
            : extra;
    }

    /// <summary>
    /// A cloud write's result as its outcome reads. Once its command was sent (the mark), a failure of that command whose
    /// outcome is unknown (<paramref name="unanswered"/>, from <see cref="ExchangeServiceBase.OutcomeUnknown"/>: no answer
    /// came back, or nothing says Exchange answered - never the pre-flight error that proves nothing ran) leaves the folder
    /// permission unconfirmed: <paramref name="whether"/>, the error's words, and what to do. Exchange's own refusal -
    /// whatever its words - and every other result stand as they are.
    /// </summary>
    private static PermissionResult Unanswered(PermissionResult result, PermissionWriteSubmission submission, bool unanswered, string whether) =>
        !result.Success && submission.Submitted && unanswered
            ? NotConfirmed($"{whether}: {result.Message.Trim().TrimEnd('.')}. Check the permissions before trying again.", result.Detail)
            : result;

    /// <param name="actingUser">
    /// REQUIRED and not defaulted: the protected-principal servicer decision needs a real
    /// principal. Bulk is where a servicer grant is MOST useful and it was the path that could not
    /// use it - the single-target form serviced a protected mailbox while the same mailbox in a CSV
    /// was refused (pps-1). Null refuses, so any caller without a principal is safe.
    /// aud-a43: the self-grant check is handed it too, and finds the operator in the directory by it;
    /// null refuses every set row there as a check that could not be completed.
    /// </param>
    /// <param name="permission">
    /// What a row's write needs of the operator. For each row it is joined to what the protected-principal check found of
    /// that row's mailbox, and asked before the row's location is read and again immediately before its command, wherever
    /// its mailbox lives. A run given none refuses every row before anything is written. A refusal of the operator
    /// refuses that row and every later one; a protected mailbox the operator may no longer service refuses its own row.
    /// </param>
    /// <param name="accountRead">
    /// The name of the account the click's check read, null when it read none: the self-grant check's string match and
    /// wording use it, and read no name from <paramref name="actingUser"/>. With none, the directory check decides alone.
    /// </param>
    public async Task<BulkOperationResult> ProcessCalendarPermissionsCsvAsync(Stream csvStream, bool isSet, PermissionValidator validator, string currentUser, AuditService audit, EmailService email, string ipAddress, string ticketNumber, ClaimsPrincipal? actingUser,
        WritePermission? permission = null, string? accountRead = null)
    {
        var records = await BulkCsvRowLimit.ReadRowsAsync<CalendarPermissionCsvRow>(csvStream);
        if (BulkCsvRowLimit.Exceeds(records.Count))
            return BulkCsvRowLimit.Rejected(records.Count);
        var errors = new List<string>();
        var entries = new List<BulkOperationEntry>();
        var successCount = 0;

        // aud-a61. One run of the self-grant check for the whole file, as the Mailbox Permissions loop has.
        var selfGrantRun = new SelfGrantRun();

        // A refusal of the operator's permission, held for the rest of the run once a row met it.
        WriteRefusal? runRefusal = null;

        // kd-88. One operation for the whole file, as the Mailbox Permissions loop has: one directory-read credential fetch.
        using var directoryRead = DirectoryReadOperation.Begin();

        // Sweep item 21. One mail per affected person, sent after the loop (owner ruling 2026-11-03).
        var digest = new PermissionChangeDigest();

        foreach (var row in records)
        {
            // As the Mailbox Permissions loop: every record of a row in a guard of its own, and the row's step named so a
            // throw before the write is told from one after it was sent.
            string Unrecorded(Func<JsonlWriteOutcome> write) => SelfGrantRefusalRecord.NotRecordedSuffix(write, _logger, row.Target, MailboxPermissionService.BulkRowRecord);
            var step = PermissionChangeFailure.BeforeTheWrite;

            // As the Mailbox Permissions loop: the row's result once its write has returned, the level it asked for and
            // whether its own record was written, for the catch below.
            PermissionResult? written = null;
            var writtenLevel = "Calendar";
            var writtenAction = $"Bulk{(isSet ? "Set" : "Remove")}Calendar"; // the row's own action, which its later step's record is named after
            var recorded = false;
            try
            {
                // aud-a59. A row that names no target is an invalid row too, refused first - the Mailbox Permissions loop's
                // rule and detail.
                if (string.IsNullOrWhiteSpace(row.Target))
                {
                    var unrecorded = Unrecorded(() => audit.LogCalendarPermission(
                        currentUser, ipAddress, $"Bulk{(isSet ? "Set" : "Remove")}Calendar_NoTarget",
                        row.Target, row.User, null, false, ticketNumber,
                        errorDetail: MailboxPermissionService.BulkRowNamesNoTarget));
                    errors.Add($"{row.Target}/{row.User}: {MailboxPermissionService.BulkRowNamesNoTarget}{unrecorded}");
                    entries.Add(new BulkOperationEntry
                    {
                        Target = row.Target,
                        User = row.User,
                        Permission = "Calendar",
                        Status = "FAILED",
                        Message = "No target specified" + unrecorded
                    });
                    continue;
                }

                // aud-a50. A row that names no user is an invalid row, refused before any check and recorded as one - the
                // Mailbox Permissions loop's rule and detail.
                if (string.IsNullOrWhiteSpace(row.User))
                {
                    var unrecorded = Unrecorded(() => audit.LogCalendarPermission(
                        currentUser, ipAddress, $"Bulk{(isSet ? "Set" : "Remove")}Calendar_NoUser",
                        row.Target, row.User, null, false, ticketNumber,
                        errorDetail: MailboxPermissionService.BulkRowNamesNoUser));
                    errors.Add($"{row.Target}/{row.User}: {MailboxPermissionService.BulkRowNamesNoUser}{unrecorded}");
                    entries.Add(new BulkOperationEntry
                    {
                        Target = row.Target,
                        User = row.User,
                        Permission = "Calendar",
                        Status = "FAILED",
                        Message = "No user specified" + unrecorded
                    });
                    continue;
                }

                // A run that already holds a refusal refuses this row at its entry, in the run's words, before its target
                // is validated or anything is looked up for it.
                if (runRefusal is { } runRefused)
                {
                    var unrecorded = Unrecorded(() => audit.LogCalendarPermission(
                        currentUser, ipAddress, $"Bulk{(isSet ? "Set" : "Remove")}Calendar", row.Target, row.User,
                        isSet ? row.AccessRight : null, false, ticketNumber,
                        extra: runRefused.Extra(),
                        errorDetail: runRefused.Recorded));
                    errors.Add($"{row.Target}/{row.User}: {runRefused.Message}{unrecorded}");
                    entries.Add(new BulkOperationEntry
                    {
                        Target = row.Target,
                        User = row.User,
                        Permission = isSet ? row.AccessRight ?? "" : "Remove",
                        Status = "FAILED",
                        Message = runRefused.Message + unrecorded
                    });
                    continue;
                }

                // The servicing overload with an explicit module id: the back-compat overload
                // cannot service by construction, and a borrowed id would let a Mailbox grant
                // authorise Calendar - the validator serves three modules (pps-1).
                var targetValidation = await validator.ValidateTargetMailboxAsync(
                    row.Target, actingUser, ServicerModuleId);
                var servicedNote = targetValidation.ServicedNote;
                var validationError = targetValidation.Error;
                if (validationError is not null)
                {
                    var unrecorded = Unrecorded(() => audit.LogCalendarPermission(
                        currentUser, ipAddress, $"Bulk{(isSet ? "Set" : "Remove")}Calendar_ExcludedTarget",
                        row.Target, row.User, null, false, ticketNumber,
                        errorDetail: validationError));
                    errors.Add($"{row.Target}/{row.User}: {validationError}{unrecorded}");
                    entries.Add(new BulkOperationEntry
                    {
                        Target = row.Target,
                        User = row.User,
                        Permission = "Calendar",
                        Status = "FAILED",
                        Message = validationError + unrecorded
                    });
                    continue;
                }

                if (isSet)
                {
                    // aud-a43: the signed-in principal, never currentUser - the logon name is the record's actor only.
                    var selfGrantError = await validator.ValidateCalendarSelfGrantAsync(actingUser, accountRead, row.User, selfGrantRun);
                    if (selfGrantError is not null)
                    {
                        // The record carries the validator's own refusal: a check that could not be completed is not a self-grant (aud-a28y).
                        var unrecorded = Unrecorded(() => audit.LogCalendarPermission(
                            currentUser, ipAddress, "BulkSetCalendar_SelfGrantAttempt",
                            row.Target, row.User, row.AccessRight, false, ticketNumber,
                            errorDetail: selfGrantError));

                        errors.Add($"{row.Target}/{row.User}: {selfGrantError}{unrecorded}");
                        entries.Add(new BulkOperationEntry
                        {
                            Target = row.Target,
                            User = row.User,
                            Permission = "Calendar",
                            Status = "FAILED",
                            Message = selfGrantError + unrecorded
                        });
                        continue;
                    }
                }

                var action = $"Bulk{(isSet ? "Set" : "Remove")}Calendar";

                // A level that is not one of the level names is the row's own refusal, before anything is asked of Exchange
                // for it: a number or a list would be written as a level the row does not say, or sent on as it is.
                var access = default(CalendarAccessRight);
                if (isSet && !TryParseLevel(row.AccessRight, out access))
                {
                    var notALevel = NotACalendarLevel(row.AccessRight);
                    var unrecorded = Unrecorded(() => audit.LogCalendarPermission(
                        currentUser, ipAddress, "BulkSetCalendar_InvalidAccessRight",
                        row.Target, row.User, row.AccessRight, false, ticketNumber,
                        errorDetail: notALevel));
                    errors.Add($"{row.Target}/{row.User}: {notALevel}{unrecorded}");
                    entries.Add(new BulkOperationEntry
                    {
                        Target = row.Target,
                        User = row.User,
                        Permission = "Calendar",
                        Status = "FAILED",
                        Message = notALevel + unrecorded
                    });
                    continue;
                }

                // The level as it is written, which is what the row's record, entry and mail name - not the text typed.
                var level = access.ToString();
                var permType = isSet ? level : "Remove";

                // The module's permission is asked for this row, and where its mailbox lives decides which side it is
                // written on, as it does for a single change. A location that could not be read refuses the row with
                // nothing written and the next row still runs; a permission refused refuses this row and every later one.
                // What is asked is everything this row's write is allowed on: the operator's permission, and - for a
                // protected mailbox - whether the operator may still service it, decided from the servicer entry as it
                // stands at each ask.
                var authority = permission?.ForTarget(validator.ProtectionForRecheck(targetValidation, row.Target, ServicerModuleId));
                // One bounded ask, its typed answer kept: a check that timed out refuses the operator, and so the run.
                var rowPermission = new CsvRunPermission(authority, _logger);
                var route = await RouteCsvRowAsync(row.Target, targetValidation.Mailbox, rowPermission);
                var rowRefusal = rowPermission.Typed;
                if (rowRefusal is { OfTheTarget: false })
                    runRefusal = rowRefusal;
                if (route.Refusal is { } notRouted)
                {
                    var unrecorded = Unrecorded(() => audit.LogCalendarPermission(
                        currentUser, ipAddress, action, row.Target, row.User,
                        isSet ? level : null, false, ticketNumber,
                        extra: rowRefusal is { } refused
                            ? WithRefusal(ValidatedMailbox.WithWrittenIdentity(null, targetValidation.Mailbox), RefusedAtTheRecheck(refused))
                            : CsvRowRefusalExtra(ValidatedMailbox.WithWrittenIdentity(ProtectedPrincipalServicing.Extra(servicedNote), targetValidation.Mailbox), route.RefusedAt!),
                        errorDetail: rowRefusal?.Recorded ?? notRouted));
                    errors.Add($"{row.Target}/{row.User}: {notRouted}{unrecorded}");
                    entries.Add(new BulkOperationEntry
                    {
                        Target = row.Target,
                        User = row.User,
                        Permission = permType,
                        Status = "FAILED",
                        Message = notRouted + unrecorded
                    });
                    continue;
                }

                // aud-a2d: this ROW's validated mailbox, never row.Target. A mailbox that lives on-premises is written by
                // the single on-premises change's own write, and recorded as an on-premises row.
                PermissionResult result;

                // A row for a mailbox that lives on-premises is written for the grantee's on-premises account, bound here
                // from the forest: the name in the row is never handed to on-premises Exchange to resolve. A calendar's
                // built-in entry is no account, and neither is a removal typed as an entry's SID: nothing is bound or looked
                // up for either.
                var onPremGrantee = route.OnPrem && !NamesNoAccount(row.User, removal: !isSet) ? await validator.BindGranteeInForestAsync(row.User) : null;
                step = PermissionChangeFailure.TheWrite;
                if (route.OnPrem)
                {
                    action += "_OnPrem";
                    result = isSet
                        ? await SetCalendarPermissionOnPremAsync(row.Target, targetValidation.Mailbox, row.User, level, onPremGrantee: onPremGrantee, authority: authority)
                        : await RemoveCalendarPermissionOnPremAsync(row.Target, targetValidation.Mailbox, row.User, onPremGrantee: onPremGrantee, authority: authority);
                }
                else
                {
                    result = isSet
                        ? await SetCalendarPermissionAsync(row.Target, targetValidation.Mailbox, row.User, access, authority: authority)
                        : await RemoveCalendarPermissionAsync(row.Target, targetValidation.Mailbox, row.User, authority: authority);
                }
                (written, writtenLevel, writtenAction, step) = (result, permType, action, PermissionChangeFailure.AfterTheWrite);

                // A refusal of the operator at the row's command refuses every later row; one of this row's protected
                // mailbox refuses this row alone. A row its re-check refused carries no servicer note; a row written
                // carries the note of the grant that held at its last ask.
                if (result.RecheckRefusal is { OfTheTarget: false } refusedAtTheCommand)
                    runRefusal = refusedAtTheCommand;
                servicedNote = NoteOfTheWritten(result, authority);

                // Per row, because servicing is decided per row: a batch can mix serviced and
                // ordinary targets. The note rides extra - a serviced row SUCCEEDS, and errorDetail
                // is written as null on success, so the record of who permitted it would vanish.
                // The identity written rides beside it; `target` stays the row as typed.
                // In its own guard, as the single change's and the Mailbox Permissions loop's are: the row's write is done,
                // so a record the writer drops or that throws leaves the row's result standing and is said in its entry.
                recorded = SelfGrantRefusalRecord.Recorded(() => audit.LogCalendarPermission(
                    currentUser, ipAddress, action, row.Target, row.User,
                    isSet ? level : null, result.Success, ticketNumber,
                    extra: WithNothingChanged(WithRefusal(MailboxPermissionService.WithWrittenGrantee(
                        ValidatedMailbox.WithWrittenIdentity(ProtectedPrincipalServicing.Extra(servicedNote), targetValidation.Mailbox), result, route.OnPrem), result), result),
                    errorDetail: result.Success ? null : result.Message,
                    filedAs: PermissionChangeFailure.FiledAs(result)), // a write whose outcome is unknown files the row Undetermined
                    _logger, row.Target, MailboxPermissionService.BulkRowRecord);
                AfterACsvRowsWrite?.Invoke(); // a test's way into the catch for a step that fails once the write has returned
                var notRecorded = recorded ? "" : " " + SelfGrantRefusalRecord.AuditRowNotWritten;

                // Audit finding A24, and the trustee label matches the single-target path: a
                // calendar notice names the target as "<address> (Calendar)". A calendar row
                // sets one right, so success IS the applied set - there is no partial here.
                //
                // Review of A24: permType is the OPERATOR's word, and it feeds the audit row
                // and the bulk outcome table - "Reviewer", or "Remove" for a revoke. Sending
                // that to the affected person told them 'Permission: Remove', naming an
                // action rather than the access that changed. The single-target paths say
                // "Calendar <level>" and "Calendar Access"; this now says the same, and
                // permType is left alone so the audit and the table are unchanged.
                // Sweep item 21: recorded here and sent once per person after the loop, and nothing for a Set Exchange
                // answered as changing nothing (the entry already at that level).
                var notifyPermType = isSet ? $"Calendar {level}" : "Calendar Access";
                var changedNothing = result.UnchangedRights is { Count: > 0 };
                step = PermissionChangeFailure.TellingTheGrantee;
                var noGrantee = NoGranteeNotified(row.User, removal: !isSet); // no person to tell: only the owner is told
                digest.Record(result.Success && !changedNothing ? [notifyPermType] : [], $"{row.Target} (Calendar)",
                    row.Target, row.User, trusteeNotified: noGrantee is null);
                step = PermissionChangeFailure.Finishing;

                // As the Mailbox Permissions loop: the row is counted once its entry is in the report.
                if (result.Success)
                {
                    entries.Add(new BulkOperationEntry
                    {
                        Target = row.Target,
                        User = row.User,
                        Permission = permType,
                        Status = "SUCCESS",
                        Message = (changedNothing ? NoChangeRow(row.User, level, row.Target) : result.Message) + notRecorded,
                        AuditRowNotWritten = !recorded, // named in the run's administrator mail, apart from the failed rows
                        NoGranteeNotified = changedNothing ? null : noGrantee, // and so is a row for a built-in entry, which has no grantee to tell
                    });
                    successCount++;
                }
                else
                {
                    entries.Add(new BulkOperationEntry
                    {
                        Target = row.Target,
                        User = row.User,
                        Permission = permType,
                        Status = "FAILED",
                        Message = result.Message + notRecorded,
                        Unconfirmed = result.Unconfirmed, // for the run's administrator mail: a row whose outcome is unknown
                    });
                    errors.Add($"{row.Target}/{row.User}: {result.Message}{notRecorded}");
                }
            }
            catch (Exception ex) when (written is not null)
            {
                // As the Mailbox Permissions loop: the write has returned, so its result is the row's, and a throw after
                // it changes nothing of what the row says about the write; the entry adds the step that failed.
                var later = PermissionChangeFailure.BulkRowLaterStep(step, ex, PermissionChangeFailure.InItsOwnWords(written, returned => // the row's own words come first
                        ChangedNothing(returned) ? returned.WithMessage(NoChangeRow(row.User, writtenLevel, row.Target)) : returned), recorded,
                    people: PermissionChangeFailure.Owed(() => email.UserNotificationsEnabled && written.Success && written.UnchangedRights is not { Count: > 0 }),
                    followUp: false,
                    (said, filedAs) => audit.LogCalendarPermission(currentUser, ipAddress, writtenAction + PermissionChangeFailure.LaterStepRecordSuffix,
                        row.Target, row.User, null, false, ticketNumber, errorDetail: said, filedAs: filedAs,
                        extra: new Dictionary<string, object?> { [PermissionChangeFailure.AfterTheWriteAuditKey] = true }), // not the record of a row that threw before its write
                    _logger, row.Target, grantee: NoGranteeNotified(row.User, removal: !isSet) is null); // no person to tell is owed nothing
                entries.Add(new BulkOperationEntry
                {
                    Target = row.Target,
                    User = row.User,
                    Permission = writtenLevel,
                    Status = later.Status,
                    Message = later.Said,
                    Unconfirmed = later.Unconfirmed,
                    AuditRowNotWritten = later.AuditRowNotWritten, // a row that was written, whose own record is not in the audit log
                    LaterStepFailed = true, // named in the run's administrator mail when it was written
                });
                if (written.Success)
                    successCount++;
                else
                    errors.Add($"{row.Target}/{row.User}: {later.Said}");
            }
            catch (Exception ex)
            {
                // Nothing came back from the write: a throw before it, or for a write never sent, wrote nothing, and one
                // during the write leaves the row unconfirmed.
                var thrown = PermissionChangeFailure.BulkRowThrow(step, ex);
                var unrecorded = Unrecorded(() => audit.LogCalendarPermission(
                    currentUser, ipAddress, $"Bulk{(isSet ? "Set" : "Remove")}Calendar_Error",
                    row.Target, row.User, null, false, ticketNumber,
                    errorDetail: thrown.Said, filedAs: thrown.FiledAs));
                entries.Add(new BulkOperationEntry
                {
                    Target = row.Target,
                    User = row.User,
                    Permission = "Calendar",
                    Status = thrown.Status,
                    Message = thrown.Said + unrecorded,
                    Unconfirmed = thrown.Unconfirmed,
                });
                errors.Add($"{row.Target}/{row.User}: {thrown.Said}{unrecorded}");
            }
        }

        // Sweep item 21: after every row, one mail per trustee and one per owner. Never throws for a failed send.
        await digest.SendAsync(email, currentUser, isSet, _logger);

        return new BulkOperationResult
        {
            TotalRows = records.Count,
            SuccessCount = successCount,
            FailedCount = errors.Count,
            Errors = errors,
            Entries = entries
        };
    }

    /// <summary>
    /// The calendar level a CSV row names: exactly one of the level names, in any letter case - never a number, which
    /// would be read as whichever level holds that position (or sent on as it is when none does), and never a list.
    /// </summary>
    internal static bool TryParseLevel(string? typed, out CalendarAccessRight level)
    {
        level = default;
        var name = typed?.Trim();
        return !string.IsNullOrEmpty(name)
            && Enum.GetNames<CalendarAccessRight>().FirstOrDefault(known => string.Equals(known, name, StringComparison.OrdinalIgnoreCase)) is { } match
            && Enum.TryParse(match, out level);
    }

    /// <summary>What a CSV row whose AccessRight is not a level name is refused with. Nothing is written for it.</summary>
    internal static string NotACalendarLevel(string? typed) =>
        $"'{typed}' is not a calendar permission level. Use one of: {string.Join(", ", Enum.GetNames<CalendarAccessRight>())}. Nothing was written.";

    /// <summary>
    /// The on-premises grant, on the validated mailbox's calendar (aud-a2d): the remote script
    /// builds <c>&lt;GUID&gt;:\Calendar</c> from the argument it is sent. Null refuses before a
    /// credential is requested.
    /// </summary>
    /// <param name="cancellationToken">
    /// kd-59. The page's activity token, for every step before the first command is sent: the credential fetch (kd-37's seam)
    /// and, since kd-58 A7 (E7), the wait for one of the on-premises server's two slots, a look before the session's runspace
    /// opens and once it has, each connect attempt and the pause between attempts, and a last look immediately before the
    /// mark. A cancel at any of them leaves, as every throw before the mark does, as a
    /// <see cref="PermissionWriteNotSubmittedException"/> - nothing was sent - with the cancellation as its cause; a session
    /// already opened is still removed. Nothing after the mark takes it: once the command is sent the write runs on.
    /// </param>
    /// <param name="onPremGrantee">
    /// The grantee's on-premises account as <see cref="PermissionValidator.BindGranteeInForestAsync"/> bound it: what the
    /// Set and the Add name, never the name typed. A change given none, or one that bound nothing, is refused before a
    /// credential is asked for.
    /// </param>
    /// <param name="authority">
    /// Everything the change was allowed on, asked once more on the session's thread once the folder is read, immediately
    /// before the command, and again before the Add that follows a Set answered "no entry": a refusal there sends nothing
    /// more and is the change's refusal (<see cref="PermissionResult.RecheckRefusal"/>). None handed over refuses.
    /// </param>
    public async Task<PermissionResult> SetCalendarPermissionOnPremAsync(string targetMailbox, ValidatedMailbox? mailbox, string user, string accessRight,
        CancellationToken cancellationToken = default, OnPremGrantee? onPremGrantee = null, WriteAuthority? authority = null)
    {
        if (mailbox is null)
            return PermissionResult.Fail(ValidatedMailbox.Refusal(targetMailbox));
        var recheck = new CommandRecheck(authority, _logger, "an on-premises calendar permission write");
        var builtIn = BuiltInEntry(user); // an entry of the folder, named as it is: no account is bound for it
        var (grantee, unbound) = builtIn is null
            ? OnPremGranteeIdentity(targetMailbox, user, CalendarPermissionSaid, onPremGrantee, removal: false)
            : ((string?)builtIn, (string?)null);
        if (grantee is null)
            return RefusedAt(IdentityBindingRefusalStep, unbound!);

        // aud-a76: the credentials, the throttle, the runspace, the connect and the session read come before the mark, so a
        // throw from any of them leaves as a PermissionWriteNotSubmittedException: nothing was sent. A throw from the
        // Invoke-Command itself, once sent, goes out as it is - a write whose outcome is unknown. kd-58 A7 (E7): and each of
        // the steps before the mark takes the operator's cancel.
        var submission = new PermissionWriteSubmission();
        var creds = await submission.TrackAsync(() => GetModuleCredentialsAsync("on-prem calendar permission operation", cancellationToken)); // kd-59
        if (creds is null)
            return OnPremWriteCredentialRefused();

        var sent = false; // once the Set is sent, the result names who it was sent for
        var result = await submission.TrackAsync(() => ThrottledAsync(async () => await Task.Run(() =>
        {
            using var runspace = OpenOnPremRunspace(cancellationToken); // kd-58 E7: a look before the open and once it has opened
            using var ps = PowerShell.Create();
            ps.Runspace = runspace;

            try
            {
                ConnectOnPrem(ps, creds.Value.username, creds.Value.password, creds.Value.domain, cancellationToken: cancellationToken); // kd-58 E7: before each attempt and through each pause
                var session = ps.Runspace.SessionStateProxy.GetVariable("onpremSession");

                // Sweep item 23. The folder identity is read from this mailbox on-premises, as the cloud path reads it: a
                // localized calendar ("Kalender") is not "\Calendar". A read that fails writes nothing.
                cancellationToken.ThrowIfCancellationRequested(); // kd-58 E7: connected, before the read
                var folder = OnPremCalendarFolder(ps, session, mailbox.Identity, targetMailbox, out var unreadable);
                if (folder is null)
                    return PermissionResult.Fail(unreadable!);

                // Sweep item 23. One command per Invoke-Command. The Microsoft.Exchange endpoint runs in no-language mode:
                // Invoke-Command sends a script block as a command only when it converts to one pipeline, and sent the old
                // try { Set } catch { Add } as script text, which the endpoint refuses - nothing ran, and the refusal's words
                // ("... not supported by this runspace ...") read as a dead session, so the grant was filed unconfirmed. Set
                // first; Add only on Exchange's answer that the user holds no entry, as the cloud path does (kd-43).
                AddOnPremWrite(ps, session, OnPremSetScript, folder, grantee, accessRight);
                cancellationToken.ThrowIfCancellationRequested(); // kd-58 E7: the last look, immediately before the mark
                if (RefusalAtTheCommand(recheck) is not null)
                {
                    ps.Commands.Clear();
                    return RefusedAtTheRecheck(recheck.Refusal!); // the session open, nothing sent on it
                }
                cancellationToken.ThrowIfCancellationRequested(); // a cancel made while the ask above was answered: still nothing sent
                var setNote = authority?.ServicedNote; // the servicer note of the grant that held at the Set's ask
                submission.Submitting(); // aud-a76: the Invoke-Command is sent next
                sent = true;
                var set = new ConnectionErrorTracker();
                var changedNothing = false; // on-premises Exchange warned the Set changed nothing, as Exchange Online does
                var addFoundAnEntry = false; // the Add after the Set's "no entry" was answered that an entry exists
                try
                {
                    ps.Streams.Warning.Clear();
                    Invoke(ps, set);
                    changedNothing = ExchangeNoChangeWarning.SaysNothingChanged(ps);
                }
                catch (Exception setFailure) when (AnsweredNoPermissionEntry(setFailure, set))
                {
                    // The one refusal an Add follows; a Set whose session failed once sent is followed by nothing. As in
                    // Exchange Online, everything the change was allowed on is asked again before the Add.
                    ps.Commands.Clear();
                    ps.Streams.Error.Clear();
                    if (RefusalAtTheCommand(recheck) is not null)
                        return SetSentAddRefused(recheck.Refusal!, user, $"{targetMailbox} calendar (on-premises)", setNote); // the Set changed nothing, and the Add was not sent
                    AddOnPremWrite(ps, session, OnPremAddScript, folder, grantee, accessRight);
                    var added = new ConnectionErrorTracker();
                    try
                    {
                        Invoke(ps, added);
                    }
                    catch (Exception addFailure) when (AnsweredExistingPermissionEntry(addFailure, added))
                    {
                        addFoundAnEntry = true; // as in Exchange Online: what the user holds is read back below
                    }
                    catch (Exception addFailure)
                    {
                        return OnPremSetFailed(addFailure, added, targetMailbox, user, accessRight);
                    }
                }
                catch (Exception ex)
                {
                    return OnPremSetFailed(ex, set, targetMailbox, user, accessRight);
                }

                // As in Exchange Online: the entry is read back on the same folder, for the same grantee, before the change
                // is called done.
                var shown = ReadBackEntry(ps, () => AddOnPremRead(ps, session,
                    "param($Folder, $User) Get-MailboxFolderPermission -Identity $Folder -User $User -ErrorAction Stop", [folder, grantee]));
                return ReadBackDecides(new PermissionResult { Success = true, Message = $"{user} granted {accessRight} on {targetMailbox} calendar (on-premises)." },
                    shown, accessRight, changedNothing, user, $"{targetMailbox} calendar (on-premises)", addFoundAnEntry);
            }
            finally
            {
                try
                {
                    ps.Commands.Clear();
                    var s = ps.Runspace.SessionStateProxy.GetVariable("onpremSession");
                    if (s != null) { ps.AddCommand("Remove-PSSession").AddParameter("Session", s); ps.Invoke(); }
                }
                catch { }
            }
        }), _onPremThrottle, cancellationToken)); // kd-58 E7: the wait for one of the server's two slots takes the token
        return sent && builtIn is null && WellKnown(user) is null ? result.WithWrittenGrantee(grantee) : result; // a built-in entry or a well-known principal is no identity bound for the change
    }

    // Sweep item 23. The on-premises writes, each one pipeline with the folder identity passed in whole (built here from
    // the mailbox's own folder path), so each converts to a single command for the no-language endpoint.
    /// <summary>What an on-premises calendar change writes, as a refusal for an unbound grantee names it.</summary>
    private const string CalendarPermissionSaid = "a calendar permission";

    private static readonly string[] BuiltInEntries = ["Default", "Anonymous"];

    /// <summary>
    /// The built-in entry of a calendar that <paramref name="user"/> names - Default or Anonymous - in Exchange's own
    /// spelling, or null. Exactly those two names, in any letter case, white space round them aside: they are entries of
    /// the folder that stand for everyone, not accounts, so no directory answers to them and nothing is bound or looked
    /// up for them. On either side the write names the entry as it is, a grant to one is not put to the self-grant
    /// check (owner ruling 2026-12-01), and no grantee is notified (<see cref="NoGranteeNotified"/>).
    /// </summary>
    internal static string? BuiltInEntry(string? user) =>
        user?.Trim() is { Length: > 0 } name
            ? BuiltInEntries.FirstOrDefault(entry => string.Equals(entry, name, StringComparison.OrdinalIgnoreCase))
            : null;

    /// <summary>
    /// The prefixes a calendar folder may show an entry whose holder cannot be found behind, before its SID.
    /// ASSUMPTION, unverified: Microsoft's documentation of <c>Get-MailboxFolderPermission</c> lists the forms its
    /// <c>-User</c> takes (UPN, DOMAIN\SamAccountName, name, alias, DN, canonical DN, address, GUID) and says nothing of
    /// how an orphaned entry is shown, so these two are taken as reported, not as documented.
    /// </summary>
    private static readonly string[] FolderSidPrefixes = ["NT User:", "NT:"];

    /// <summary>
    /// A calendar removal's user typed as an entry that carries an account's SID - the SID alone, or behind a prefix a
    /// folder shows such an entry with (<see cref="FolderSidPrefixes"/>) - or null. <c>Named</c> is the entry as typed,
    /// white space round it aside: the folder's own name for it, which the removal sends as it is; <c>Sid</c> is the SID
    /// (<see cref="ExchangeServiceBase.TypedSid"/>), which the record keeps. Nothing is looked up for it.
    /// </summary>
    internal static (string Named, string Sid)? TypedFolderSid(string? user)
    {
        var typed = user?.Trim();
        if (string.IsNullOrEmpty(typed))
            return null;
        var prefix = FolderSidPrefixes.FirstOrDefault(prefix => typed.StartsWith(prefix, StringComparison.OrdinalIgnoreCase));
        return TypedSid(prefix is null ? typed : typed[prefix.Length..].Trim()) is { } sid ? (typed, sid) : null;
    }

    /// <summary>
    /// Whether a calendar change names an entry that no account is bound for: a built-in entry, or a removal typed as
    /// an entry's SID (<see cref="TypedFolderSid"/>), or a well-known principal (<see cref="ExchangeServiceBase.WellKnown"/>).
    /// The page and the CSV loop ask the forest nothing for it.
    /// </summary>
    internal static bool NamesNoAccount(string? user, bool removal) =>
        BuiltInEntry(user) is not null || WellKnown(user) is not null || (removal && TypedFolderSid(user) is not null);

    /// <summary>
    /// What the administrators' mail says of a change that has no grantee to notify - a built-in entry, a well-known
    /// principal, or a removal typed as an entry's SID (<see cref="TypedFolderSid"/>), whose holder cannot be found; null
    /// for every other user, who is notified as ever.
    /// </summary>
    internal static string? NoGranteeNotified(string? user, bool removal = false) =>
        BuiltInEntry(user) is { } entry
            ? $"No grantee was notified: '{entry}' is a built-in entry of the calendar, not a person."
            : WellKnown(user) is { } principal
                ? $"No grantee was notified: '{principal.Name}' is a well-known principal, not a person."
                : removal && TypedFolderSid(user) is { } orphaned
                    ? $"No grantee was notified: '{orphaned.Named}' is an entry of the calendar whose account cannot be found, not a person to mail."
                    : null;

    /// <summary>The permission line of the administrators' mail for a change that succeeded: with <see cref="NoGranteeNotified"/> beside it for a change with no grantee to notify.</summary>
    internal static string AdminMailPermission(string permission, string? user, bool success, bool removal = false) =>
        success && NoGranteeNotified(user, removal) is { } note ? $"{permission} ({note})" : permission;

    internal const string OnPremSetScript = "param($Folder, $User, $AccessRights) Set-MailboxFolderPermission -Identity $Folder -User $User -AccessRights $AccessRights -ErrorAction Stop";
    internal const string OnPremAddScript = "param($Folder, $User, $AccessRights) Add-MailboxFolderPermission -Identity $Folder -User $User -AccessRights $AccessRights -ErrorAction Stop";
    internal const string OnPremRemoveScript = "param($Folder, $User) Remove-MailboxFolderPermission -Identity $Folder -User $User -Confirm:$false -ErrorAction Stop";

    /// <summary>
    /// Sweep item 23. The calendar folder identity of <paramref name="identity"/> on-premises, from its own
    /// <c>Get-MailboxFolderStatistics -FolderScope Calendar</c> (one pipeline, as every on-premises read is), or null with
    /// <paramref name="unreadable"/> saying why - nothing was written. A cancel passes through.
    /// </summary>
    private string? OnPremCalendarFolder(PowerShell ps, object? session, string identity, string targetMailbox, out string? unreadable)
    {
        unreadable = null;
        string? path;
        try
        {
            if (session is null)
                throw new InvalidOperationException("there is no on-premises Exchange session to run it in");
            AddOnPremRead(ps, session, "Get-MailboxFolderStatistics -Identity $Identity -FolderScope Calendar -ErrorAction Stop | Select-Object -First 1 FolderPath", identity);
            var folder = Invoke(ps).FirstOrDefault();
            if (folder is null)
            {
                unreadable = $"Failed on {targetMailbox} calendar (on-premises): no calendar folder was found for the mailbox. Nothing was written.";
                return null;
            }
            path = folder.Properties["FolderPath"]?.Value?.ToString();
        }
        catch (Exception ex) when (!IsCancellation(ex))
        {
            _logger.LogWarning(ex, "The on-premises calendar folder read on {Target} failed", targetMailbox);
            unreadable = $"Failed on {targetMailbox} calendar (on-premises): the calendar folder could not be read: {ResolveFailure(ex).primary.Trim().TrimEnd('.')}. Nothing was written.";
            return null;
        }

        var built = CalendarFolderIdentity.Build(identity, path);
        _logger.LogInformation("On-premises calendar identity for {Target}: '{FullPath}' (raw FolderPath '{RawPath}')", targetMailbox, built, path ?? "<null>");
        return built;
    }

    /// <summary>aud-a70 (12), (14), unchanged by sweep item 23: Exchange's refusal is a failed result; a session that broke once the command was sent leaves it unknown.</summary>
    private PermissionResult OnPremSetFailed(Exception ex, ConnectionErrorTracker sent, string targetMailbox, string user, string accessRight)
    {
        _logger.LogWarning(ex, "The on-premises calendar permission write on {Target} failed", targetMailbox);
        var cause = ResolveFailure(ex).primary.Trim().TrimEnd('.');
        return OutcomeUnknown(ex, sent)
            ? NotConfirmed($"Whether {user} was granted {accessRight} on {targetMailbox} calendar (on-premises) could not be confirmed: {cause}. Check the permissions before trying again.")
            : PermissionResult.Fail($"Failed on {targetMailbox} calendar (on-premises): {cause}.");
    }

    /// <summary>The on-premises revoke; bound exactly as <see cref="SetCalendarPermissionOnPremAsync"/>, its token too (kd-59, kd-58 A7).</summary>
    /// <param name="onPremGrantee">
    /// As on <see cref="SetCalendarPermissionOnPremAsync"/>: the account the removal names. A removal typed as a SID needs
    /// none: it names that entry exactly (<see cref="ExchangeServiceBase.TypedSid"/>).
    /// </param>
    /// <param name="authority">As on <see cref="SetCalendarPermissionOnPremAsync"/>: asked once more immediately before the command.</param>
    public async Task<PermissionResult> RemoveCalendarPermissionOnPremAsync(string targetMailbox, ValidatedMailbox? mailbox, string user,
        CancellationToken cancellationToken = default, OnPremGrantee? onPremGrantee = null, WriteAuthority? authority = null)
    {
        if (mailbox is null)
            return PermissionResult.Fail(ValidatedMailbox.Refusal(targetMailbox));
        var recheck = new CommandRecheck(authority, _logger, "an on-premises calendar permission write");
        var builtIn = BuiltInEntry(user); // as the Set's: an entry of the folder, named as it is
        var folderSid = builtIn is null ? TypedFolderSid(user) : null; // an entry typed as the folder shows it, by its SID
        var (grantee, unbound) = builtIn is not null ? ((string?)builtIn, (string?)null)
            : folderSid is { } entry ? (entry.Named, null)
            : OnPremGranteeIdentity(targetMailbox, user, CalendarPermissionSaid, onPremGrantee, removal: true);
        if (grantee is null)
            return RefusedAt(IdentityBindingRefusalStep, unbound!);

        // aud-a76: marked as SetCalendarPermissionOnPremAsync is; kd-58 A7 (E7): and takes the cancel as it does.
        var submission = new PermissionWriteSubmission();
        var creds = await submission.TrackAsync(() => GetModuleCredentialsAsync("on-prem calendar permission operation", cancellationToken)); // kd-59
        if (creds is null)
            return OnPremWriteCredentialRefused();

        var sent = false; // as the Set's: once the removal is sent, the result names who it was sent for
        var result = await submission.TrackAsync(() => ThrottledAsync(async () => await Task.Run(() =>
        {
            using var runspace = OpenOnPremRunspace(cancellationToken); // kd-58 E7: a look before the open and once it has opened
            using var ps = PowerShell.Create();
            ps.Runspace = runspace;

            try
            {
                ConnectOnPrem(ps, creds.Value.username, creds.Value.password, creds.Value.domain, cancellationToken: cancellationToken); // kd-58 E7: before each attempt and through each pause
                var session = ps.Runspace.SessionStateProxy.GetVariable("onpremSession");

                // Sweep item 23. The mailbox's own calendar folder, read as the grant reads it: the removal named "\Calendar",
                // which is not the folder of a mailbox whose calendar has a localized name.
                cancellationToken.ThrowIfCancellationRequested(); // kd-58 E7: connected, before the read
                var folder = OnPremCalendarFolder(ps, session, mailbox.Identity, targetMailbox, out var unreadable);
                if (folder is null)
                    return PermissionResult.Fail(unreadable!);

                AddOnPremWrite(ps, session, OnPremRemoveScript, folder, grantee);
                cancellationToken.ThrowIfCancellationRequested(); // kd-58 E7: the last look, immediately before the mark
                if (RefusalAtTheCommand(recheck) is not null)
                {
                    ps.Commands.Clear();
                    return RefusedAtTheRecheck(recheck.Refusal!); // as the Set's: nothing sent
                }
                cancellationToken.ThrowIfCancellationRequested(); // as the Set's: a cancel made during the ask
                submission.Submitting(); // aud-a76: the Invoke-Command is sent next
                sent = true;
                var removal = new ConnectionErrorTracker();
                try
                {
                    Invoke(ps, removal);
                }
                catch (Exception ex)
                {
                    // aud-a70 (12), (14): as SetCalendarPermissionOnPremAsync's.
                    _logger.LogWarning(ex, "The on-premises calendar permission removal on {Target} failed", targetMailbox);
                    var cause = ResolveFailure(ex).primary.Trim().TrimEnd('.');
                    var noEntry = AnsweredNoPermissionEntry(ex, removal); // no entry of theirs to remove is known, whatever its shape
                    return OutcomeUnknown(ex, removal) && !noEntry
                        ? NotConfirmed($"Whether the calendar permissions of {user} on {targetMailbox} (on-premises) were removed could not be confirmed: {cause}. Check the permissions before trying again.")
                        : PermissionResult.Fail($"Failed on {targetMailbox} calendar (on-premises): {cause}.{(noEntry ? NoEntryNow(user) : "")}");
                }

                return new PermissionResult { Success = true, Message = $"Calendar permissions removed for {user} on {targetMailbox} (on-premises)." };
            }
            finally
            {
                try
                {
                    ps.Commands.Clear();
                    var s = ps.Runspace.SessionStateProxy.GetVariable("onpremSession");
                    if (s != null) { ps.AddCommand("Remove-PSSession").AddParameter("Session", s); ps.Invoke(); }
                }
                catch { }
            }
        }), _onPremThrottle, cancellationToken)); // kd-58 E7: the wait for one of the server's two slots takes the token
        return sent && builtIn is null && WellKnown(user) is null ? result.WithWrittenGrantee(folderSid?.Sid ?? grantee) : result; // as the Set's; an entry typed by its SID is recorded by the SID
    }
}
