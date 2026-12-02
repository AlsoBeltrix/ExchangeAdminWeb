namespace ExchangeAdminWeb.Models;

public class PermissionResult
{
    public bool Success { get; init; }
    public string Message { get; init; } = string.Empty;
    public string? Detail { get; init; }

    /// <summary>
    /// Targets that were deliberately excluded from an otherwise-successful operation
    /// (e.g. protected principals filtered out of a migration batch). Each entry is a
    /// human-readable "identity - reason" string. Null/empty when nothing was excluded.
    /// The UI must surface this prominently - an exclusion is never silent.
    /// </summary>
    public IReadOnlyList<string>? ExcludedTargets { get; init; }

    /// <summary>
    /// aud-a23p. The entries of <see cref="ExcludedTargets"/> whose protection check could not answer - unavailable,
    /// ambiguous, failed - in the same "identity - reason" text. They were excluded because they could not be verified as
    /// unprotected, not because they are protected, and are never to be called protected principals. Null or empty when
    /// none.
    /// </summary>
    public IReadOnlyList<string>? UnverifiedTargets { get; init; }

    /// <summary>
    /// The rights that were actually applied, whether or not the operation succeeded overall.
    /// Null or empty when nothing landed.
    /// </summary>
    /// <remarks>
    /// Audit finding A23. A partial grant - FullAccess applied, SendAs failed - returns
    /// <see cref="Success"/> false, and the page gated the affected-user notification on
    /// Success, so the person whose access had really changed was told nothing.
    ///
    /// This is a field rather than a parse of <see cref="Detail"/> because Detail is
    /// overloaded: on a partial result it holds the applied rights, but on a successful cloud
    /// grant it holds the OWA link. Reading rights out of it would put a URL in the
    /// permission-type line of a user's mail.
    /// </remarks>
    public IReadOnlyList<string>? AppliedRights { get; init; }

    /// <summary>
    /// aud-a70 (14). The rights whose command was sent to Exchange and whose session then failed before Exchange answered:
    /// whether each took is unknown, so the change is neither applied nor failed and its record is filed Undetermined. Null or
    /// empty when every right's outcome is known. A result carrying any is not a success.
    /// </summary>
    public IReadOnlyList<string>? UnconfirmedRights { get; init; }

    /// <summary>aud-a70 (14). Whether any right's outcome is unknown (<see cref="UnconfirmedRights"/>).</summary>
    public bool Unconfirmed => UnconfirmedRights is { Count: > 0 };

    /// <summary>
    /// Sweep item 21. The entries of <see cref="AppliedRights"/> Exchange answered with a warning that nothing changed - the
    /// right already in place for a grant, already absent for a removal, the folder permission already at the level set
    /// (<c>ExchangeNoChangeWarning</c>). They stay in <see cref="AppliedRights"/>, so every reader of that field is unchanged;
    /// a bulk run reads this to tell nobody of them. Null or empty when every applied right changed something, or when
    /// Exchange gave no such warning.
    /// </summary>
    public IReadOnlyList<string>? UnchangedRights { get; init; }

    /// <summary>
    /// Sweep item 21. The applied rights that changed something: <see cref="AppliedRights"/> less <see cref="UnchangedRights"/>.
    /// </summary>
    public IReadOnlyList<string> ChangedRights =>
        (AppliedRights ?? []).Where(r => UnchangedRights?.Contains(r, StringComparer.OrdinalIgnoreCase) != true).ToList();

    /// <summary>
    /// What became of each side of a Send As change on a directory-synced mailbox, in the order the sides were written:
    /// the side the mailbox lives on first - Exchange Online for a cloud mailbox, on-premises for an on-premises one -
    /// then the other. Null for every other change - a mailbox that is not synced has one side, and nothing is said
    /// of sides for it. The record and the administrator mail are written from it, one entry per side.
    /// </summary>
    public IReadOnlyList<SendAsSide>? SendAsSides { get; init; }

    /// <summary>
    /// The rights this change confirmed on one side whose other half is known not to be done - a list of its own, read
    /// from <see cref="SendAsSides"/>: such a right is not in <see cref="AppliedRights"/>, the change is still failed, and
    /// its grantee and the mailbox owner are told it works from mailboxes on the confirmed side only. Empty for every
    /// other change, for a first half that was already in place, and for a second half whose outcome is unknown.
    /// </summary>
    public IReadOnlyList<string> HalfAppliedRights =>
        SendAsSides is { } sides
        && sides.Any(side => side.State == SendAsSideState.Confirmed)
        && sides.Any(side => side.State is SendAsSideState.NotAttempted or SendAsSideState.Failed or SendAsSideState.NotConfirmed)
            ? ["SendAs"]
            : [];

    /// <summary>
    /// The identity the change's commands named its grantee by, on the side the mailbox lives on - a recipient's GUID in
    /// Exchange Online, an account's objectGUID on-premises, the SID a removal was typed as - once a command naming it
    /// was sent. Null when nothing was sent, and for every change that names no grantee. A record carries it beside the
    /// grantee as typed.
    /// </summary>
    public string? WrittenGrantee { get; init; }

    /// <summary>
    /// False when the operation succeeded without changing anything. See
    /// <see cref="NoChange"/>.
    /// </summary>
    public bool Changed { get; init; } = true;

    /// <summary>
    /// Set when the target was a protected principal and an authorised servicer overrode
    /// the refusal. Names the authorising group and the rules overridden.
    /// </summary>
    /// <remarks>
    /// Carried on the result because some modules check protection in the service but audit
    /// in the page (the duplicate page gate was removed as it produced unaudited attempts).
    /// The note must reach that audit call, and it belongs in the event's <c>extra</c> - never
    /// <c>errorDetail</c>, which is discarded on a successful action.
    /// </remarks>
    public string? ServicedNote { get; init; }

    /// <summary>
    /// The step that stopped this operation before any write was sent, when one did: nothing was attempted, and its
    /// record says so (<c>mutationAttempted</c> false, <c>refusedAt</c> this step). Null for every other result - a
    /// write was sent, or may have been. A field, so that no reader takes "nothing was sent" from the message's words.
    /// </summary>
    public string? RefusedBeforeWrite { get; init; }

    /// <summary>
    /// The authorization refusal that stopped this operation with nothing sent: the operator's permission asked again
    /// immediately before the write, or a protected target's servicer grant decided again there, or a check that could
    /// not be made. Recorded by what refused (<see cref="ExchangeAdminWeb.Services.WriteRefusal.Extra"/>), the same way
    /// wherever it was found. Null for every other result.
    /// </summary>
    public ExchangeAdminWeb.Services.WriteRefusal? RecheckRefusal { get; init; }

    /// <summary>
    /// A command of the operation was sent before its <see cref="RecheckRefusal"/> stopped the rest: the refusal still
    /// stops what a refusal stops, and the record says a mutation was attempted. False for every other result.
    /// </summary>
    public bool SentBeforeTheRefusal { get; init; }

    /// <summary>The result of an operation an authorization refusal stopped before anything was sent: failed, in the refusal's words.</summary>
    public static PermissionResult Refused(ExchangeAdminWeb.Services.WriteRefusal refusal) =>
        new() { Success = false, Message = refusal.Message, RecheckRefusal = refusal };

    public static PermissionResult Ok(string message = "Operation completed successfully.", string? servicedNote = null) =>
        new() { Success = true, Message = message, ServicedNote = servicedNote };

    /// <summary>
    /// Succeeded, but nothing actually changed - the target was already in the desired
    /// state.
    /// </summary>
    /// <remarks>
    /// Review of A25. "Already a member" and "is not a member" are successes, and the
    /// manager notification was gated on success, so adding fifty people who were already
    /// in a group mailed the manager "50 of 50 applied" after changing nothing.
    ///
    /// <see cref="Changed"/> defaults to TRUE so every existing caller keeps its meaning;
    /// only a path that knows it was a no-op says so. That default is a trap for a future
    /// no-op that forgets to use this factory, and it is the price of not auditing every
    /// Ok() in the app.
    /// </remarks>
    public static PermissionResult NoChange(string message, string? servicedNote = null) =>
        new() { Success = true, Changed = false, Message = message, ServicedNote = servicedNote };

    public static PermissionResult Fail(string message, string? detail = null) =>
        new() { Success = false, Message = message, Detail = detail };

    /// <summary>
    /// The same result carrying a serviced note (pgwt-7). After a servicer override EVERY
    /// outcome - success or failure - must reach the audit with the note, or a failed write on
    /// a protected target loses the record of who was authorised to attempt it (and a write
    /// that timed out AFTER committing at the DC audits as a noteless failure). No-op when the
    /// note is blank or unchanged. Every other field is carried as it is (kd-41: it dropped
    /// <see cref="UnverifiedTargets"/>; <c>PermissionResultCopyTests</c> holds each one).
    /// </summary>
    public PermissionResult WithServicedNote(string? servicedNote)
        => string.IsNullOrWhiteSpace(servicedNote) || ServicedNote == servicedNote
            ? this
            : new PermissionResult
            {
                Success = Success,
                Message = Message,
                Detail = Detail,
                ExcludedTargets = ExcludedTargets,
                UnverifiedTargets = UnverifiedTargets,
                AppliedRights = AppliedRights,
                UnconfirmedRights = UnconfirmedRights,
                UnchangedRights = UnchangedRights,
                Changed = Changed,
                ServicedNote = servicedNote,
                SendAsSides = SendAsSides,
                WrittenGrantee = WrittenGrantee,
                RefusedBeforeWrite = RefusedBeforeWrite,
                RecheckRefusal = RecheckRefusal,
                SentBeforeTheRefusal = SentBeforeTheRefusal,
            };

    /// <summary>
    /// aud-a70. The same result with <paramref name="message"/> in place of its message: its outcome and every other field
    /// carried as they are (<c>PermissionResultCopyTests</c> holds each one, so a field the model gains later is carried too).
    /// </summary>
    public PermissionResult WithMessage(string message) => new()
    {
        Success = Success,
        Message = message,
        Detail = Detail,
        ExcludedTargets = ExcludedTargets,
        UnverifiedTargets = UnverifiedTargets,
        AppliedRights = AppliedRights,
        UnconfirmedRights = UnconfirmedRights,
        UnchangedRights = UnchangedRights,
        Changed = Changed,
        ServicedNote = ServicedNote,
        SendAsSides = SendAsSides,
        WrittenGrantee = WrittenGrantee,
        RefusedBeforeWrite = RefusedBeforeWrite,
        RecheckRefusal = RecheckRefusal,
        SentBeforeTheRefusal = SentBeforeTheRefusal,
    };

    /// <summary>
    /// The same result carrying what became of each side of its Send As (<see cref="SendAsSides"/>) and saying
    /// <paramref name="message"/>; every other field carried as it is (<c>PermissionResultCopyTests</c>).
    /// </summary>
    public PermissionResult WithSendAsSides(IReadOnlyList<SendAsSide> sides, string message) => new()
    {
        Success = Success,
        Message = message,
        Detail = Detail,
        ExcludedTargets = ExcludedTargets,
        UnverifiedTargets = UnverifiedTargets,
        AppliedRights = AppliedRights,
        UnconfirmedRights = UnconfirmedRights,
        UnchangedRights = UnchangedRights,
        Changed = Changed,
        ServicedNote = ServicedNote,
        SendAsSides = sides,
        WrittenGrantee = WrittenGrantee,
        RefusedBeforeWrite = RefusedBeforeWrite,
        RecheckRefusal = RecheckRefusal,
        SentBeforeTheRefusal = SentBeforeTheRefusal,
    };

    /// <summary>
    /// Sweep item 21. The same result naming <paramref name="unchangedRights"/> as <see cref="UnchangedRights"/>, every other
    /// field carried as it is (<c>PermissionResultCopyTests</c>). Returns this result when there are none.
    /// </summary>
    public PermissionResult WithUnchangedRights(IReadOnlyList<string> unchangedRights) => unchangedRights.Count == 0
        ? this
        : new()
        {
            Success = Success,
            Message = Message,
            Detail = Detail,
            ExcludedTargets = ExcludedTargets,
            UnverifiedTargets = UnverifiedTargets,
            AppliedRights = AppliedRights,
            UnconfirmedRights = UnconfirmedRights,
            UnchangedRights = unchangedRights,
            Changed = Changed,
            ServicedNote = ServicedNote,
            SendAsSides = SendAsSides,
            WrittenGrantee = WrittenGrantee,
            RefusedBeforeWrite = RefusedBeforeWrite,
            RecheckRefusal = RecheckRefusal,
            SentBeforeTheRefusal = SentBeforeTheRefusal,
        };

    /// <summary>
    /// The same result naming <paramref name="identity"/> as <see cref="WrittenGrantee"/>, every other field carried as
    /// it is (<c>PermissionResultCopyTests</c>). Returns this result when there is none to name, or it is named already.
    /// </summary>
    public PermissionResult WithWrittenGrantee(string? identity) => string.IsNullOrWhiteSpace(identity) || WrittenGrantee == identity
        ? this
        : new()
        {
            Success = Success,
            Message = Message,
            Detail = Detail,
            ExcludedTargets = ExcludedTargets,
            UnverifiedTargets = UnverifiedTargets,
            AppliedRights = AppliedRights,
            UnconfirmedRights = UnconfirmedRights,
            UnchangedRights = UnchangedRights,
            Changed = Changed,
            ServicedNote = ServicedNote,
            SendAsSides = SendAsSides,
            WrittenGrantee = identity,
            RefusedBeforeWrite = RefusedBeforeWrite,
            RecheckRefusal = RecheckRefusal,
            SentBeforeTheRefusal = SentBeforeTheRefusal,
        };
}
