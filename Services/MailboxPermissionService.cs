using System.Management.Automation;
using System.Security.Claims;
using ExchangeAdminWeb.Models;

namespace ExchangeAdminWeb.Services;

public class MailboxPermissionService : ExchangeServiceBase
{
    /// <summary>
    /// Module id for the servicer grant. Must match the catalog descriptor AND the page's own
    /// constant: PermissionValidator serves three modules, so a borrowed id would let a grant in
    /// one authorise the others.
    /// </summary>
    private const string ServicerModuleId = "MailboxPermissions";

    /// <summary>
    /// The detail recorded for a bulk row whose User is empty or blank (aud-a50); the Calendar Permissions loop records the
    /// same.
    /// </summary>
    internal const string BulkRowNamesNoUser = "No user specified (the User column is empty)";

    /// <summary>aud-a59. The error a bulk row that names no target is refused with, in both permission loops.</summary>
    /// <summary>What a failed write of a CSV row's own audit rows is logged as, in both permission loops.</summary>
    internal const string BulkRowRecord = "the record of a CSV row's change";

    internal const string BulkRowNamesNoTarget = "No target specified (the Target column is empty)";

    public MailboxPermissionService(ExoConnectionPool exoPool, DelineaService delineaService, ILogger<MailboxPermissionService> logger, IConfiguration config, ModuleCredentialService moduleCredentials, OperationTraceService operationTrace)
        : base(exoPool, delineaService, logger, config["OnPremExchange:ServerUri"] ?? "", moduleCredentials, "MailboxPermissions", operationTrace) { }

    /// <param name="targetMailbox">The operator's input, for messages and the result only.</param>
    /// <param name="mailbox">
    /// The mailbox the protected-principal check validated (aud-a2d) - the only identity written.
    /// Null refuses before a connection is borrowed; the typed string is never written.
    /// </param>
    /// <param name="cancellationToken">
    /// kd-81. The page's activity token, the one the navigation guard cancels. Looked at only before anything is sent: as the
    /// change starts - a token already cancelled asks the pool for nothing (kd-76's shape); by the pool's wait for a free
    /// connection and as that wait returns (kd-58 A6, E4) - a cancel during the wait ends the change at once, no connection
    /// used; and inside the pooled call, the connection held and the reads done, immediately before the first write command.
    /// A cancel at any of them leaves as every throw before the mark does: a <see cref="PermissionWriteNotSubmittedException"/>,
    /// nothing sent, the cancellation its cause - which the page files Cancelled (kd-57, kd-59). Nothing after the first write
    /// command looks at it: once a right is sent the change runs on. The CSV loop passes none, so its rows run as before.
    /// </param>
    /// <param name="onPrem">
    /// What a Send As on a directory-synced mailbox needs for its on-premises half (<see cref="SendAsOnPrem"/>). Read only
    /// when <paramref name="sendAs"/> is asked for a mailbox Exchange Online reports as synced; such a change given none is
    /// refused before anything is written.
    /// </param>
    /// <param name="authority">
    /// Everything the change was allowed on, asked once more immediately before each write command, the connection held
    /// and the reads done - Full Access, Send As, and each side of a Send As on a synced mailbox. A refusal before the
    /// first sends nothing and is the change's refusal (<see cref="PermissionResult.RecheckRefusal"/>); one before a later
    /// write leaves what was written standing, said, and sends nothing more. None handed over refuses.
    /// </param>
    public Task<PermissionResult> AddMailboxPermissionsAsync(string targetMailbox, ValidatedMailbox? mailbox, string user, bool fullAccess, bool sendAs, bool autoMapping,
        CancellationToken cancellationToken = default, SendAsOnPrem? onPrem = null, WriteAuthority? authority = null) =>
        AddMailboxPermissionsAsync(targetMailbox, mailbox, user, fullAccess, sendAs, autoMapping, cancellationToken, onPrem,
            new CommandRecheck(authority, _logger, "a mailbox permission write"));

    /// <summary>The grant, asking <paramref name="recheck"/> before each write: a CSV row hands its own, which says what refused the row.</summary>
    private async Task<PermissionResult> AddMailboxPermissionsAsync(string targetMailbox, ValidatedMailbox? mailbox, string user, bool fullAccess, bool sendAs, bool autoMapping,
        CancellationToken cancellationToken, SendAsOnPrem? onPrem, CommandRecheck recheck)
    {
        if (mailbox is null)
            return PermissionResult.Fail(ValidatedMailbox.Refusal(targetMailbox));
        if (sendAs && SendAsRefusal(targetMailbox, mailbox, user, onPrem) is { } refusal)
            return RefusedAt(IdentityBindingRefusalStep, refusal);

        // Directory sync does not carry Send As: on a synced mailbox the right is written in Exchange Online, below, and
        // then on the mailbox's on-premises account, and counts as granted only when both are confirmed. Everything the
        // on-premises half needs that can be known beforehand is settled first, so nothing is written to Exchange Online
        // for a change whose on-premises half could not be.
        var bothSides = sendAs && mailbox.Synced == true;
        OnPremHalf? onPremHalf = null;
        if (bothSides)
        {
            (onPremHalf, var notReady, var notReadyAt) = await PrepareOnPremHalfAsync(targetMailbox, mailbox, onPrem!, cancellationToken);
            if (notReady is not null)
                return RefusedAt(notReadyAt, notReady);
        }
        List<RightOutcome>? written = null;
        var notes = new List<string>(); // what a settled Exchange Online side still has to say: an inherited entry a removal leaves

        // Who Exchange Online is told the right is for: one recipient, by Exchange's own GUID for it, in every command of
        // the change - never the typed string, which a command would resolve again by rules of its own. On a synced
        // mailbox it is the recipient the on-premises half was bound from, read back by that GUID below; otherwise the
        // one recipient Exchange Online answers the name with, read below on the write's own connection.
        var trustee = user;

        // Each right is granted in its own try/catch and the successes/failures are
        // aggregated, mirroring the on-prem methods below. The previous RunAsync shape
        // reported the whole operation as a single Fail if SendAs threw after FullAccess
        // had already been granted, hiding the applied grant from the bulk audit row and
        // CSV report (and inviting a "retry" that re-runs both). Invoke(ps, tracker) still
        // flags connection errors before throwing, so RunPooledQueryAsync discards a
        // poisoned pooled connection even though the per-right catch swallows the error.
        // aud-a76: so the one throw that leaves is the pool's - its borrow, before the mark below - and it leaves as a
        // PermissionWriteNotSubmittedException: nothing was sent. kd-81: and the operator's cancel, before the mark too.
        var submission = new PermissionWriteSubmission();
        var cloud = await submission.TrackAsync(() =>
        {
            // kd-81 (kd-76's shape). A token already cancelled starts nothing: no connection is asked for.
            cancellationToken.ThrowIfCancellationRequested();
            return RunPooledQueryAsync((ps, tracker) =>
            {
                try
                {
                    BindValidatedMailbox(ps, tracker, mailbox);
                    trustee = bothSides
                        ? BindGrantee(ps, tracker, user, onPrem!.Grantee.ExchangeRecipient!.Value)
                        : BindGranteeByName(ps, tracker, user, removal: false);
                }
                catch (Exception ex)
                {
                    return RefusedAt(IdentityBindingRefusalStep, ex.Message); // nothing was sent
                }

                var outcomes = new List<RightOutcome>();

                // kd-81. A cancel made since the pool's wait returned - during the reads above - is looked at here, the
                // connection held and the reads done, immediately before the first write command (kd-58 A6: one made during
                // the wait ended the change there). Thrown: RunPooledQueryAsync lets a throw out to its caller, and the pool
                // takes its connection back as for any other throw - before the mark, so nothing was sent. The pool runs this
                // call once (no retry), so no earlier attempt can have sent anything.
                cancellationToken.ThrowIfCancellationRequested();
                if (RefusalAtTheCommand(recheck) is not null)
                    return RefusedAtTheRecheck(recheck.Refusal!); // nothing was sent
                cancellationToken.ThrowIfCancellationRequested(); // a cancel made while the ask above was answered: still nothing sent
                submission.Submitting(); // aud-a76: the first write command is invoked below

                if (fullAccess)
                {
                    outcomes.Add(TryRight(ps, tracker, "FullAccess", own =>
                    {
                        ps.AddCommand("Add-MailboxPermission")
                          .AddParameter("Identity", mailbox.Identity)
                          .AddParameter("User", trustee)
                          .AddParameter("AccessRights", "FullAccess")
                          .AddParameter("AutoMapping", autoMapping)
                          .AddParameter("Confirm", false);
                        Invoke(ps, own);
                    }));
                }

                // Send As is a write of its own: after Full Access, everything the change was allowed on is asked again before
                // it, and a refusal leaves Full Access standing and sends nothing more.
                if (sendAs && fullAccess && RefusalAtTheCommand(recheck) is not null)
                {
                    outcomes.Add(RefusedBeforeItsWrite("SendAs", recheck.Refusal!));
                }
                else if (sendAs)
                {
                    outcomes.Add(ConfirmSendAsInExchangeOnline(ps, tracker, mailbox.Identity, trustee, ReadBackPause, notes, bothSides && onPremHalf!.GranteeAccount is not null ? NothingWrittenOnPremises : "", granted: true, TryRight(ps, tracker, "SendAs", own =>
                    {
                        ps.AddCommand("Add-RecipientPermission")
                          .AddParameter("Identity", mailbox.Identity)
                          .AddParameter("Trustee", trustee)
                          .AddParameter("AccessRights", "SendAs")
                          .AddParameter("Confirm", false);
                        Invoke(ps, own);
                    }, readBackDecides: true)));
                }

                written = outcomes;
                return MailboxPermissionOutcome.ForGrant(targetMailbox, user, outcomes);
            }, cancellationToken: cancellationToken); // kd-58 A6 (E4): the wait for a connection takes the token, the call does not
        });

        var result = bothSides && written is not null
            ? await WithOnPremSendAsAsync(grant: true, targetMailbox, user, written, onPrem!, onPremHalf!, notes.FirstOrDefault(), recheck)
            : WithFoundSide(cloud, written);
        return NamingTheGranteeWritten(result, written, trustee);
    }

    /// <summary>
    /// <paramref name="result"/> naming who the change's commands were written for (<see cref="PermissionResult.WrittenGrantee"/>),
    /// once one naming them was sent: <paramref name="written"/> is what the commands answered, null or empty while none
    /// was sent. A refusal names nobody.
    /// </summary>
    private static PermissionResult NamingTheGranteeWritten(PermissionResult result, List<RightOutcome>? written, string grantee) =>
        NamingTheGranteeWritten(result, written is { Count: > 0 }, grantee);

    /// <summary><paramref name="result"/> naming <paramref name="grantee"/> as written for when <paramref name="sent"/>.</summary>
    private static PermissionResult NamingTheGranteeWritten(PermissionResult result, bool sent, string grantee) =>
        sent ? result.WithWrittenGrantee(grantee) : result;

    /// <summary>
    /// Whether an on-premises change sent a command naming its grantee's account there: a right of <paramref name="written"/>,
    /// or the on-premises Send As side of a change bound on both sides whose write was sent - a side only read, or not
    /// attempted, named nobody. Asked before the Exchange Online side adds its own outcome.
    /// </summary>
    private static bool NamedOnPremises(List<RightOutcome>? written, SendAsSide? side) =>
        written is { Count: > 0 } || side?.WriteSent == true;

    /// <param name="mailbox">As on <see cref="AddMailboxPermissionsAsync"/>: null refuses.</param>
    /// <param name="cancellationToken">kd-81. As on <see cref="AddMailboxPermissionsAsync"/>: looked at as the change starts, by the pool's wait for a connection (kd-58 A6) and immediately before its first write command, nothing after.</param>
    /// <param name="onPrem">As on <see cref="AddMailboxPermissionsAsync"/>: the on-premises half of a Send As on a synced mailbox.</param>
    /// <param name="authority">As on <see cref="AddMailboxPermissionsAsync(string, ValidatedMailbox?, string, bool, bool, bool, CancellationToken, SendAsOnPrem?, WriteAuthority?)"/>: asked once more immediately before each write command.</param>
    public Task<PermissionResult> RemoveMailboxPermissionsAsync(string targetMailbox, ValidatedMailbox? mailbox, string user, bool fullAccess, bool sendAs,
        CancellationToken cancellationToken = default, SendAsOnPrem? onPrem = null, WriteAuthority? authority = null) =>
        RemoveMailboxPermissionsAsync(targetMailbox, mailbox, user, fullAccess, sendAs, cancellationToken, onPrem,
            new CommandRecheck(authority, _logger, "a mailbox permission write"));

    /// <summary>The removal, asking <paramref name="recheck"/> before each write, as the grant's.</summary>
    private async Task<PermissionResult> RemoveMailboxPermissionsAsync(string targetMailbox, ValidatedMailbox? mailbox, string user, bool fullAccess, bool sendAs,
        CancellationToken cancellationToken, SendAsOnPrem? onPrem, CommandRecheck recheck)
    {
        if (mailbox is null)
            return PermissionResult.Fail(ValidatedMailbox.Refusal(targetMailbox));

        // A removal typed as a SID names one entry exactly, on the side the mailbox lives on: nothing is resolved or
        // bound for it, and it is made there alone - the entry of a holder no directory finds has no other side.
        var entry = TypedSid(user);
        if (entry is null && sendAs && SendAsRefusal(targetMailbox, mailbox, user, onPrem) is { } refusal)
            return RefusedAt(IdentityBindingRefusalStep, refusal);

        // As the grant: on a synced mailbox the removal is made on both sides, counts only when both are confirmed, and
        // is not started when its on-premises half could not be.
        var bothSides = entry is null && sendAs && mailbox.Synced == true;
        OnPremHalf? onPremHalf = null;
        if (bothSides)
        {
            (onPremHalf, var notReady, var notReadyAt) = await PrepareOnPremHalfAsync(targetMailbox, mailbox, onPrem!, cancellationToken);
            if (notReady is not null)
                return RefusedAt(notReadyAt, notReady);
        }
        List<RightOutcome>? written = null;
        var notes = new List<string>(); // what a settled Exchange Online side still has to say: an inherited entry a removal leaves

        // Who Exchange Online is told the right is taken from, as the grant names its grantee: one recipient by its own
        // GUID in every command - or the SID typed for the entry. Never a name a command would resolve for itself.
        var trustee = entry ?? user;

        // Per-right try/catch with aggregation - see AddMailboxPermissionsAsync for why
        // the previous single-Fail RunAsync shape lost partial-success information, and for
        // the mark (aud-a76) and the two looks at the operator's cancel (kd-81).
        var submission = new PermissionWriteSubmission();
        var cloud = await submission.TrackAsync(() =>
        {
            cancellationToken.ThrowIfCancellationRequested(); // kd-81 (kd-76's shape): a token already cancelled starts nothing
            return RunPooledQueryAsync((ps, tracker) =>
            {
                try
                {
                    BindValidatedMailbox(ps, tracker, mailbox);
                    if (bothSides)
                        trustee = BindGrantee(ps, tracker, user, onPrem!.Grantee.ExchangeRecipient!.Value);
                    else if (entry is null)
                        trustee = BindGranteeByName(ps, tracker, user, removal: true);
                }
                catch (Exception ex)
                {
                    return RefusedAt(IdentityBindingRefusalStep, ex.Message); // nothing was sent
                }

                var outcomes = new List<RightOutcome>();
                cancellationToken.ThrowIfCancellationRequested(); // kd-81: a cancel made during the reads above (kd-58 A6: one during the wait ended it there)
                if (RefusalAtTheCommand(recheck) is not null)
                    return RefusedAtTheRecheck(recheck.Refusal!); // as the grant's: nothing was sent
                cancellationToken.ThrowIfCancellationRequested(); // as the grant's: a cancel made during the ask
                submission.Submitting(); // aud-a76: the first write command is invoked below

                if (fullAccess)
                {
                    outcomes.Add(TryRight(ps, tracker, "FullAccess", own =>
                    {
                        ps.AddCommand("Remove-MailboxPermission")
                          .AddParameter("Identity", mailbox.Identity)
                          .AddParameter("User", trustee)
                          .AddParameter("AccessRights", "FullAccess")
                          .AddParameter("Confirm", false);
                        Invoke(ps, own);
                    }));
                }

                if (sendAs && fullAccess && RefusalAtTheCommand(recheck) is not null)
                {
                    outcomes.Add(RefusedBeforeItsWrite("SendAs", recheck.Refusal!)); // as the grant's
                }
                else if (sendAs)
                {
                    outcomes.Add(ConfirmSendAsInExchangeOnline(ps, tracker, mailbox.Identity, trustee, ReadBackPause, notes, bothSides && onPremHalf!.GranteeAccount is not null ? NothingWrittenOnPremises : "", granted: false, TryRight(ps, tracker, "SendAs", own =>
                    {
                        ps.AddCommand("Remove-RecipientPermission")
                          .AddParameter("Identity", mailbox.Identity)
                          .AddParameter("Trustee", trustee)
                          .AddParameter("AccessRights", "SendAs")
                          .AddParameter("Confirm", false);
                        Invoke(ps, own);
                    }, readBackDecides: true)));
                }

                written = outcomes;
                return MailboxPermissionOutcome.ForRevoke(targetMailbox, user, outcomes);
            }, cancellationToken: cancellationToken); // kd-58 A6 (E4): the wait for a connection takes the token, the call does not
        });

        if (bothSides && written is not null)
            return NamingTheGranteeWritten(await WithOnPremSendAsAsync(grant: false, targetMailbox, user, written, onPrem!, onPremHalf!, notes.FirstOrDefault(), recheck), written, trustee);

        // A cloud-only mailbox has the one side: a removal that leaves an inherited entry says so in its message, and
        // carries that side, so its row, the administrators' mail and what the people are told say it too.
        cloud = WithFoundSide(cloud, written, notes.FirstOrDefault());
        return NamingTheGranteeWritten(cloud.Success && notes.Count > 0
            ? cloud.WithMessage($"{cloud.Message.TrimEnd('.')}. Note: {notes[0]} in Exchange Online, so {user} "
                + $"{(InheritedSaidBy(notes[0]) == SendAsInherited.StillGrants ? "can still" : "may still be able to")} send as this mailbox.")
            : cloud, written, trustee);
    }

    // ---- Send As on a directory-synced mailbox: both sides ---------------------------------------------------------
    //
    // A synced mailbox has two sides, wherever it lives, and directory sync carries Send As to neither. The side the
    // mailbox lives on is written first and the other only once the first is settled; each is read back; the right is
    // applied only when both are settled. The pieces below serve both directions: a cloud mailbox (Exchange Online, then
    // its on-premises account) and a mailbox that lives on-premises (on-premises, then the recipient that stands for it
    // in Exchange Online). <c>livesOnPrem</c> says which.

    /// <summary>The side a Send As on a synced mailbox is written on second: the one the mailbox does not live on.</summary>
    private static string OtherSide(bool livesOnPrem) => livesOnPrem ? SendAsSide.ExchangeOnline : SendAsSide.OnPremises;

    /// <summary>How every refusal for a missing other side opens: the mailbox is synced, so the right is owed there too.</summary>
    private static string OwedOnTheOtherSide(string target, bool livesOnPrem) =>
        $"Refused: '{target}' is directory-synced, so Send As has to be written {SendAsSide.In(OtherSide(livesOnPrem))} as well, and";

    /// <summary>The refusal for a Send As on a mailbox whose sync state the check did not carry. Nothing is written.</summary>
    internal static string SendAsSyncStateUnknown(string target, bool livesOnPrem = false) => livesOnPrem
        ? $"Refused: whether '{target}' is directory-synced could not be read, and Send As has to be written in Exchange Online "
          + "as well when it is. Nothing was written."
        : $"Refused: whether '{target}' has an on-premises account could not be read, and Send As has to be written on-premises "
          + "as well when it has one. Nothing was written.";

    /// <summary>The refusal for a Send As on a synced mailbox whose on-premises account could not be bound. Nothing is written.</summary>
    /// <remarks>
    /// For a mailbox that lives on-premises one binding finds both its account and the recipient that stands for it in
    /// Exchange Online, so its problem is said as it is: it may be about either.
    /// </remarks>
    internal static string SendAsNoDirectoryObject(string target, string? problem = null, bool livesOnPrem = false)
    {
        if (livesOnPrem)
            return $"{OwedOnTheOtherSide(target, livesOnPrem)} {(problem ?? "its on-premises account could not be identified").Trim().TrimEnd('.')}. Nothing was written.";

        var why = string.IsNullOrWhiteSpace(problem) ? "" : $" ({problem.Trim().TrimEnd('.')})";
        return $"Refused: '{target}' is directory-synced, so Send As has to be written on its on-premises account as well, and that "
            + $"account could not be identified{why}. Nothing was written.";
    }

    /// <summary>
    /// The refusal for a Send As on a synced mailbox that lives on-premises when the recipient that stands for it in
    /// Exchange Online could not be bound. Nothing is written on either side.
    /// </summary>
    internal static string SendAsNoCloudObject(string target, string? problem = null) =>
        $"{OwedOnTheOtherSide(target, livesOnPrem: true)} "
        + $"{(problem ?? "the recipient that stands for it there could not be identified").Trim().TrimEnd('.')}. Nothing was written.";

    /// <summary>
    /// The refusal for a Send As whose grantee is directory-synced, or could not be read, and was not bound to exactly one
    /// on-premises user or group and one Exchange Online recipient. Nothing is written on either side.
    /// </summary>
    internal static string SendAsGranteeNotBound(string target, string? problem, bool livesOnPrem = false) =>
        $"{OwedOnTheOtherSide(target, livesOnPrem)} "
        + $"{(problem ?? "the grantee's on-premises account could not be identified").Trim().TrimEnd('.')}. Nothing was written.";

    /// <summary>
    /// The refusal for a Send As whose on-premises half cannot be started: no on-premises server set, or the module's
    /// on-premises credential not to be had. Nothing is written on either side.
    /// </summary>
    internal static string SendAsOnPremNotReady(string target, string reason) =>
        $"{OwedOnTheOtherSide(target, livesOnPrem: false)} {reason}. Nothing was written.";

    /// <summary>
    /// The refusal for a Send As on a synced mailbox that lives on-premises when Exchange Online could not be asked for
    /// the two recipients before the first write. Nothing is written on either side.
    /// </summary>
    internal static string SendAsExchangeOnlineNotReady(string target, string reason) =>
        $"{OwedOnTheOtherSide(target, livesOnPrem: true)} Exchange Online could not be asked for the recipients the right is written for: "
        + $"{reason.Trim().TrimEnd('.')}. Nothing was written.";

    /// <summary>The refusal for a Send As on a synced mailbox handed nothing for its other side. Nothing is written.</summary>
    internal static string SendAsOnPremHalfNotPrepared(string target, bool livesOnPrem = false) =>
        $"{OwedOnTheOtherSide(target, livesOnPrem)} this change was not "
        + "prepared for that. Nothing was written.";

    /// <summary>
    /// Why a Send As may not start, or null when it may: the mailbox's sync state must be known, and a synced mailbox must
    /// carry the objectGUID of its on-premises account and be handed what its other side needs - for a mailbox that lives
    /// on-premises, the recipient that stands for it in Exchange Online as well. Never a guess, and asked before anything
    /// is written. A mailbox Exchange Online reports as not synced needs none of it. Nor does a mailbox that lives
    /// on-premises need anything of Exchange Online for a grantee Exchange Online answered it does not hold
    /// (<see cref="OnPremGrantee.NotInExchangeOnline"/>): no entry there could name them, so only on-premises is written.
    /// </summary>
    internal static string? SendAsRefusal(string target, ValidatedMailbox mailbox, string user, SendAsOnPrem? onPrem, bool livesOnPrem = false) => mailbox.Synced switch
    {
        null => SendAsSyncStateUnknown(target, livesOnPrem),
        false => null,
        true when onPrem is null => SendAsOnPremHalfNotPrepared(target, livesOnPrem),
        true when MailboxAccount(mailbox, onPrem) is null => SendAsNoDirectoryObject(target, onPrem.MailboxAccount?.Problem, livesOnPrem),
        true when livesOnPrem && GranteeOnPremOnly(onPrem) => null,
        true when livesOnPrem && onPrem.MailboxAccount?.ExchangeRecipient is null => SendAsNoCloudObject(target, onPrem.MailboxAccount?.Problem),
        true when !onPrem.Grantee.CloudOnly && string.IsNullOrWhiteSpace(onPrem.Grantee.DirectoryObjectGuid) =>
            SendAsGranteeNotBound(target, onPrem.Grantee.Problem ?? $"the on-premises account of '{user}' could not be identified", livesOnPrem),
        true when onPrem.Grantee.ExchangeRecipient is null =>
            SendAsGranteeNotBound(target, $"Exchange Online gave no object GUID for '{user}' to write the right for", livesOnPrem),
        true => null,
    };

    /// <summary>
    /// What a binding read in Exchange Online refuses with: the recipient the change was checked for is no longer the one
    /// Exchange answers with. Its message is the refusal before anything is written; <see cref="Problem"/> is the same
    /// said without that, for a side that is not attempted after the other was written.
    /// </summary>
    internal sealed class RecipientNoLongerBound(string problem) : InvalidOperationException($"Refused: {problem}. Nothing was written.")
    {
        public string Problem { get; } = problem;
    }

    /// <summary>
    /// Reads the grantee back in Exchange Online by the GUID its on-premises account was bound from, immediately before
    /// the write, and refuses unless Exchange returns exactly that recipient. Returns the identity every Exchange Online
    /// Send As command of the change names the grantee by: that GUID.
    /// </summary>
    internal static string BindGrantee(PowerShell ps, ConnectionErrorTracker tracker, string user, Guid bound) =>
        BindRecipient(ps, tracker, bound, $"'{user}', the grantee this change was checked for ({bound:D})");

    /// <summary>
    /// Reads the recipient that stands for an on-premises mailbox in Exchange Online back by its own GUID, immediately
    /// before the write, and refuses unless Exchange returns exactly that recipient, still carrying the validated
    /// mailbox's GUID. Returns the identity every Exchange Online Send As command of the change names the mailbox by:
    /// the recipient's GUID - never the typed string, and never through <c>Get-Mailbox</c>, which holds no such object.
    /// </summary>
    internal static string BindCloudObject(PowerShell ps, ConnectionErrorTracker tracker, string target, Guid bound, ValidatedMailbox mailbox) =>
        BindRecipient(ps, tracker, bound, $"'{target}', the mailbox this change was checked for ({bound:D})",
            found => ExchangeIdentityResolver.ReadExchangeGuid(found) == mailbox.ExchangeGuid);

    /// <summary>
    /// One recipient read back by Exchange Online's own GUID for it: exactly one answer, under that GUID, and - when
    /// <paramref name="alsoHolds"/> is given - still what the change was checked for. Anything else refuses.
    /// </summary>
    private static string BindRecipient(PowerShell ps, ConnectionErrorTracker tracker, Guid bound, string who, Func<PSObject, bool>? alsoHolds = null)
    {
        var identity = bound.ToString("D");
        ps.AddCommand("Get-Recipient")
          .AddParameter("Identity", identity)
          .AddParameter("ErrorAction", "Stop");

        // Exchange's own "no such recipient" is an answer about the recipient, said as one; any other failure is the read's.
        var found = ReadUnlessNotFound(ps, tracker);

        if (found.Count == 0)
            throw new RecipientNoLongerBound($"Exchange Online no longer holds {who}");
        if (found.Count > 1)
            throw new RecipientNoLongerBound($"Exchange Online answered with {found.Count} recipients for {who}");
        if (ExchangeIdentityResolver.ReadGuid(found[0], "Guid") != bound || alsoHolds?.Invoke(found[0]) == false)
            throw new RecipientNoLongerBound($"Exchange Online now answers for {who}, with a different recipient");

        return identity;
    }

    /// <summary>
    /// The objectGUID of the mailbox's on-premises account: the one the target check bound, or - where that check binds
    /// none - the one the caller bound for this change. Null when neither did.
    /// </summary>
    private static string? MailboxAccount(ValidatedMailbox mailbox, SendAsOnPrem onPrem) =>
        !string.IsNullOrWhiteSpace(mailbox.DirectoryObjectGuid) ? mailbox.DirectoryObjectGuid
        : !string.IsNullOrWhiteSpace(onPrem.MailboxAccount?.DirectoryObjectGuid) ? onPrem.MailboxAccount.DirectoryObjectGuid
        : null;

    /// <summary>
    /// What the on-premises half of a Send As runs with, settled before anything is written: the two accounts, and - when
    /// the grantee has an on-premises account, so the half is needed - the module's on-premises credential.
    /// </summary>
    private sealed record OnPremHalf(string MailboxAccount, string? GranteeAccount, (string username, string password, string domain)? Credentials);

    /// <summary>
    /// Settles what can be known before the first write: the on-premises server is set and the module's own on-premises
    /// credential is in hand. Either missing refuses, with nothing written on either side. A grantee with no on-premises
    /// account needs neither. The operator's cancel during the credential fetch leaves as a write never submitted. A
    /// refusal comes with the step its record names: the credential's own for a credential not to be had.
    /// </summary>
    private async Task<(OnPremHalf? half, string? refusal, string step)> PrepareOnPremHalfAsync(string target, ValidatedMailbox mailbox, SendAsOnPrem onPrem,
        CancellationToken cancellationToken)
    {
        var mailboxAccount = MailboxAccount(mailbox, onPrem)!;
        if (onPrem.Grantee.CloudOnly)
            return (new OnPremHalf(mailboxAccount, null, null), null, IdentityBindingRefusalStep);

        if (string.IsNullOrWhiteSpace(_onPremServerUri))
            return (null, SendAsOnPremNotReady(target, OnPremNotConfigured), IdentityBindingRefusalStep);

        var creds = await new PermissionWriteSubmission().TrackAsync(
            () => GetModuleCredentialsAsync("on-premises Send As for a directory-synced cloud mailbox", cancellationToken));
        return creds is null
            ? (null, SendAsOnPremNotReady(target, $"{OnPremCredentialsUnavailable} (check that the module's on-premises secret is set)"), OnPremCredentialRefusalStep)
            : (new OnPremHalf(mailboxAccount, onPrem.Grantee.DirectoryObjectGuid!, creds), null, IdentityBindingRefusalStep);
    }

    /// <summary>How many times a side is read back before a write it accepted is reported as not confirmed.</summary>
    internal const int ReadBackAttempts = 3;

    /// <summary>The wait between two read-backs: a read made the moment after a write can be answered before the write shows.</summary>
    internal static readonly TimeSpan ReadBackInterval = TimeSpan.FromSeconds(2);

    /// <summary>Test seam: the wait between two read-backs. Production sleeps <see cref="ReadBackInterval"/>.</summary>
    internal Action<TimeSpan> ReadBackPause { get; set; } = Thread.Sleep;

    /// <summary>
    /// Test seam: run in a CSV row once its write has returned, so a test can make a step after the write fail and drive
    /// the loop's own handling of it. Null in production.
    /// </summary>
    internal Action? AfterACsvRowsWrite { get; set; }

    /// <summary>
    /// Reads a side back until it shows what the write should have left - <paramref name="wanted"/> - or
    /// <see cref="ReadBackAttempts"/> reads have not: a pause between reads, never another write. A read that throws ends it.
    /// </summary>
    internal static bool ReadBackShows(bool wanted, Func<bool> read, Action<TimeSpan> pause, Func<bool>? hopeless = null)
    {
        for (var attempt = 1; ; attempt++)
        {
            if (read() == wanted)
                return true;
            if (attempt == ReadBackAttempts || hopeless?.Invoke() == true)
                return false;
            pause(ReadBackInterval);
        }
    }

    /// <summary>
    /// Reads a Send As that Exchange Online accepted back, and fails the right when the read does not bear it out: a grant
    /// must show, a removal must no longer show. A write that returned an error is read back as patiently, whatever the
    /// error: the requested state showing is the side in place - said as found, with the error kept, never as granted
    /// by this change; not showing, it is unknown for an error that names no refusal and the failed right it was for a
    /// refusal. A write whose answer was lost is handed back as it is.
    /// </summary>
    /// <remarks>
    /// A removal looks at the trustee's own entries only: an inherited one is not this change's to remove. A read that
    /// fails leaves the right not confirmed, which is a failed right - said as such, with what Exchange accepted.
    /// </remarks>
    /// <param name="identity">
    /// What Exchange Online knows the mailbox by: the validated mailbox's GUID for a cloud mailbox, the GUID of the
    /// recipient that stands for it for a mailbox that lives on-premises.
    /// </param>
    /// <param name="otherSide">
    /// What an outcome left unknown says of the side not yet written, when there is one: a sentence with its leading
    /// space, or nothing.
    /// </param>
    internal static RightOutcome ConfirmSendAsInExchangeOnline(PowerShell ps, ConnectionErrorTracker operation, string identity,
        string user, Action<TimeSpan> pause, List<string> notes, string otherSide, bool granted, RightOutcome written)
    {
        // A write whose session failed before Exchange answered is already unknown, and is handed back as it is.
        if (written.Unconfirmed)
            return written;

        var accepted = granted ? "grant" : "removal";
        var own = new ConnectionErrorTracker();
        var last = default(SendAsReading);

        // A removal typed as an entry's SID reads the mailbox's entries and looks for that SID among them: the SID of a
        // holder that is gone may not be taken as -Trustee. ASSUMPTION, unverified (no live call): Exchange Online lists
        // such an entry with that SID as its Trustee.
        var bySid = granted ? null : TypedSid(user);
        bool Shown()
        {
            ps.AddCommand("Get-RecipientPermission").AddParameter("Identity", identity);
            if (bySid is null)
                ps.AddParameter("Trustee", user);
            ps.AddParameter("AccessRights", "SendAs")
              .AddParameter("ErrorAction", "Stop");
            var rows = Invoke(ps, own);
            last = SendAsReading.Of(bySid is null ? rows : rows.Where(row => string.Equals(
                ProtectedPrincipalIdEntry.CanonicalSid(row.Properties["Trustee"]?.Value?.ToString()), bySid, StringComparison.OrdinalIgnoreCase)), IsDeny, _ => true);
            return granted ? last.Grants : last.Allows;
        }

        var error = (written.Error ?? "the write failed").Trim().TrimEnd('.');

        // A write that returned an error - Exchange's refusal, or one that names none - is judged by the mailbox, read as
        // patiently as an accepted write is: an error can come back after the write was committed (a request the module
        // sent again, a cmdlet that made its change and failed at a later step), and one immediate read can miss it.
        var undecided = $"Exchange Online returned an error for the {accepted} that does not show whether it took ({error})";
        try
        {

            // A Deny entry does not go away by waiting: it ends the read-back at once.
            if (ReadBackShows(granted, Shown, pause, hopeless: () => granted && last.Denies))
            {
                // The read that settled a removal also shows what the removal cannot take away - an inherited entry
                // that still grants the right, or one that may.
                if (!granted && InheritedLeftNote(last) is { } left)
                    notes.Add(left);

                // After an error the side is as asked, and nothing says this change made it so: it is said as it was
                // found - in place, not granted - with Exchange's error kept, as a side that had nothing to change is.
                return written.Succeeded
                    ? written
                    : RightOutcome.Ok("SendAs", unchanged: true) with { Note = InPlaceAfterError(granted, error) };
            }

            if (written.Undecided)
            {
                return RightOutcome.Unanswered("SendAs", !granted
                    ? $"{undecided}, and reading it back still shows the entry.{otherSide}"
                    : last.Doubt is { } inDoubt
                        ? $"{undecided}, and reading it back leaves Send As in doubt: {inDoubt}.{otherSide}"
                    : last.Denies
                        ? $"{undecided}, and reading it back shows a Deny entry for the grantee, which overrides a grant.{otherSide}"
                        : $"{undecided}, and reading it back does not show Send As in place.{otherSide}");
            }

            // Exchange's refusal, and the mailbox bears it out: the failed right it was.
            if (!written.Succeeded)
                return written;

            // Accepted, and the read-back does not bear it out. Exchange refused nothing: what is said is what Exchange
            // established - it accepted the command, or answered that it changed nothing - and what the read-back
            // showed, with what to look at. Never a refusal, and never that an entry was written.
            var answered = written.Unchanged ? $"Exchange Online answered that the {accepted} changed nothing" : $"Exchange Online accepted the {accepted}";
            var established = written.Unchanged ? "Exchange answered that nothing changed" : "The command was accepted";
            return RightOutcome.Failed("SendAs", (!granted
                ? $"{answered}, but reading it back still shows the entry, so Send As is NOT confirmed removed in Exchange Online. "
                  + $"{established} and the entry still shows: check the mailbox's Send As entries in Exchange Online, where the entry may yet go."
                : last.Doubt is { } doubt
                    ? $"{answered}, but reading it back leaves it in doubt ({doubt}), so Send As is NOT confirmed in Exchange Online. "
                      + $"{established} and the read-back leaves it in doubt: check the Deny entry that puts it in doubt."
                : last.Denies
                    ? $"{answered}, but a Deny entry for the grantee is on the mailbox and overrides it, so Send As is NOT confirmed in Exchange Online. "
                      + $"{established} and the read-back shows the Deny: Send As is in effect only once that Deny entry is removed."
                    : $"{answered}, but reading it back does not show it, so Send As is NOT confirmed in Exchange Online. "
                      + $"{established} and the entry does not show: check the mailbox's Send As entries in Exchange Online, where it may yet show.")
                + otherSide) with
            { AcceptedNotConfirmed = true };
        }
        catch (Exception ex)
        {
            // Its state not read: unknown, as a write whose answer never came back is - not a failed right.
            return RightOutcome.Unanswered("SendAs", written.Undecided
                ? $"{undecided}, and it could not be read back: {Reason(ex)}.{otherSide}"
                : written.Succeeded
                    ? $"Exchange Online accepted the {accepted}, but it could not be read back: {Reason(ex)}.{otherSide}"
                    : $"Exchange Online reported an error for the {accepted} ({error}), and whether it took could not be read back: {Reason(ex)}.{otherSide}");
        }
        finally
        {
            operation.HasConnectionError |= own.HasConnectionError;
            operation.HasRetriablePrecheckError |= own.HasRetriablePrecheckError;
        }
    }

    /// <summary>
    /// What a Send As found as asked after its write returned an error has to say: Exchange's error, kept, and that the
    /// read-back shows the state without showing who made it so.
    /// </summary>
    internal static string InPlaceAfterError(bool granted, string error) =>
        $"Exchange Online returned an error for the {(granted ? "grant" : "removal")} ({error}); read back, Send As is "
        + $"{(granted ? "in place" : "not there")} in Exchange Online, and whether this change made it so is not known";

    /// <summary>
    /// A cloud-only mailbox whose Send As was found as asked after an error, or was accepted and is not confirmed,
    /// carries that one side, so its record, its mails and its bulk row tell it by the one shape a synced mailbox's
    /// side is told by. The message already says it (<see cref="MailboxPermissionOutcome.FoundAfterError"/>, or the
    /// right's own words).
    /// </summary>
    /// <param name="note">What a settled removal still has to say of an inherited entry it leaves; such a side is carried too.</param>
    private static PermissionResult WithFoundSide(PermissionResult result, List<RightOutcome>? outcomes, string? note = null) =>
        outcomes?.FirstOrDefault(outcome => outcome.Right == "SendAs") is { } sendAs
            && (sendAs.Note is not null || sendAs.AcceptedNotConfirmed || (sendAs.Succeeded && note is not null))
            ? result.WithSendAsSides([ExchangeOnlineSide(sendAs, sendAs.Succeeded ? note : null)], result.Message)
            : result;

    /// <summary>What an unknown Exchange Online outcome says of the on-premises side of a synced cloud mailbox.</summary>
    private const string NothingWrittenOnPremises = " Nothing was written on-premises.";

    /// <summary>
    /// What one read of a side's Send As entries for the grantee shows, weighed as every trustee's entries are
    /// (<see cref="SendAsWeighing"/>): a grant is in effect when an
    /// allowing entry names the grantee, no Deny written on the object does, and nothing puts it in doubt.
    /// </summary>
    /// <param name="Wider">
    /// The same rows weighed with every allow that lets the grantee send - one through full control or every extended
    /// right as well as one that names Send As - for what a removal leaves; the default where a side has no wider right.
    /// </param>
    internal readonly record struct SendAsReading(SendAsWeighing Weighed, SendAsWeighing Wider = default)
    {
        /// <summary>An allowing entry of the grantee's own: written on the object, or one whose row does not say it is inherited.</summary>
        public bool Allows => Weighed.OwnAllow || Weighed.UnplacedAllow;

        /// <summary>An allowing entry the object inherits.</summary>
        public bool InheritedAllows => Weighed.InheritedAllow;

        /// <summary>
        /// A Deny for the grantee that no allow is known to beat: written on the object itself, or one whose row does
        /// not say it is inherited. Neither goes away by waiting. An inherited Deny is not one: an allow written on
        /// the object comes before it.
        /// </summary>
        public bool Denies => Weighed.OwnDeny || Weighed.UnplacedDeny;

        /// <summary>Whether the grantee can send as the mailbox on this side (<see cref="SendAsWeighing.Holds"/>).</summary>
        public bool Grants => Weighed.Holds;

        /// <summary>Why a grant the entries allow is not known to be in effect (<see cref="SendAsWeighing.Doubt"/>), or null.</summary>
        public string? Doubt => Weighed.Doubt;

        /// <summary>The reading of the rows that count for the grantee's Send As (<paramref name="counts"/>), each weighed as an allow or a Deny and by where it is written.</summary>
        public static SendAsReading Of(IEnumerable<PSObject> rows, Func<PSObject, bool> isDeny, Func<PSObject, bool> counts, Func<PSObject, bool>? widerCounts = null)
        {
            SendAsWeighing Weigh(Func<PSObject, bool> by) =>
                rows.Where(by).Aggregate(default(SendAsWeighing), (weighed, row) => weighed.With(isDeny(row), InheritanceOf(row)));
            return new(Weigh(counts), widerCounts is null ? default : Weigh(widerCounts));
        }
    }

    /// <summary>
    /// Where one entry, an allow or a Deny, is written, as the row's own <c>IsInherited</c> says: true - inherited from a
    /// container above; false - on the object itself; null - the row carries no such value, or one that says neither.
    /// An entry whose inheritance is not reported is not taken for either.
    /// </summary>
    private static bool? InheritanceOf(PSObject row) => Unwrap(row.Properties["IsInherited"]?.Value) switch
    {
        bool reported => reported,
        string text when bool.TryParse(text, out var parsed) => parsed,
        _ => null,
    };

    /// <summary>
    /// What the entries one side reports for one trustee come to, weighed in the order Windows weighs an object's
    /// entries: a Deny written on the object, then an allow written on it, then an inherited Deny, then an inherited
    /// allow. Each entry is added by what it is and where it is written (<see cref="With"/>); an entry whose
    /// inheritance is not reported is kept apart, and weighed so that nobody who may hold the right is said not to,
    /// and no doubt is left unsaid.
    /// </summary>
    internal readonly record struct SendAsWeighing(bool OwnAllow, bool InheritedAllow, bool UnplacedAllow, bool OwnDeny, bool InheritedDeny, bool UnplacedDeny)
    {
        /// <summary>This weighing with one more entry: a Deny or an allow, inherited, written on the object, or of unreported inheritance (null).</summary>
        public SendAsWeighing With(bool deny, bool? inherited) => (deny, inherited) switch
        {
            (true, false) => this with { OwnDeny = true },
            (true, true) => this with { InheritedDeny = true },
            (true, null) => this with { UnplacedDeny = true },
            (false, false) => this with { OwnAllow = true },
            (false, true) => this with { InheritedAllow = true },
            _ => this with { UnplacedAllow = true },
        };

        /// <summary>Whether any allowing entry names the trustee.</summary>
        public bool Allowed => OwnAllow || InheritedAllow || UnplacedAllow;

        /// <summary>
        /// Why a trustee an allow names may still not be able to send, or null when nothing puts it in doubt. A Deny
        /// whose inheritance is not reported may be written on the object, where it beats every allow. An inherited
        /// Deny beats inherited allows from a nearer container - the rows do not say which is nearer - and loses to
        /// an allow written on the object, which an allow of unreported inheritance is not known to be.
        /// </summary>
        public string? Doubt =>
            !Allowed || OwnDeny ? null
            : UnplacedDeny ? DenyOfUnreportedInheritance
            : InheritedDeny && !OwnAllow ? InheritedDenyMayOverride
            : null;

        /// <summary>The trustee can send: an allow names them, no Deny written on the object does, and nothing puts it in doubt.</summary>
        public bool Holds => Allowed && !OwnDeny && Doubt is null;
    }

    /// <summary>The doubt an inherited Deny leaves over a trustee with no allow known to be written on the object.</summary>
    internal const string InheritedDenyMayOverride = "an inherited Deny may override it";

    /// <summary>The doubt a Deny leaves when its row does not say whether it is inherited.</summary>
    internal const string DenyOfUnreportedInheritance = "a Deny whose inheritance was not reported may override it";

    /// <summary>
    /// How an allowing entry lets its trustee send as a mailbox, the most particular first: it names Send As; it gives
    /// full control of the account; it gives every extended right on the account, naming none.
    /// </summary>
    internal enum SendAsRoute { ByName, FullControl, AllExtendedRights }

    /// <summary>
    /// What a side says when a removal is settled - removed, or was not there - and an inherited allowing entry is left:
    /// the grantee can still send as the mailbox from that side. It does not fail the change; it is said.
    /// </summary>
    internal const string InheritedEntryStillGrants = "an inherited entry still grants Send As";

    /// <summary>
    /// What a side says when a removal is settled and an inherited allowing entry is left beside a Deny that may
    /// override it: whether the grantee can still send from that side is not known, and the doubt is said.
    /// </summary>
    internal static string InheritedEntryMayStillGrant(string doubt) => $"{InheritedEntryMayStillGrantOpening} ({doubt})";

    private const string InheritedEntryMayStillGrantOpening = "an inherited entry may still grant Send As";

    /// <summary>
    /// What a side says when a removal is settled and an allowing entry for a wider right - full control of the
    /// account, or every extended right on it - is left: no removal of Send As takes it, and it lets the grantee send.
    /// </summary>
    internal const string WiderRightStillGrants = "an entry giving full control or every extended right still grants Send As";

    /// <summary>As <see cref="WiderRightStillGrants"/>, beside a Deny that may override it: the doubt is said.</summary>
    internal static string WiderRightMayStillGrant(string doubt) => $"an entry giving full control or every extended right may still grant Send As ({doubt})";

    /// <summary>The words every note of an entry that may still grant the right carries, and no other note does.</summary>
    private const string MayStillGrantWords = "may still grant Send As";

    /// <summary>
    /// What the read that settled a removal has to say of an allowing entry left behind, or null when there is none
    /// that counts: an inherited one that names Send As, or one for a wider right (<see cref="SendAsReading.Wider"/>),
    /// still grants the right, or - beside an inherited Deny, or one whose inheritance is not reported - it may. One
    /// beside a Deny written on the object grants nothing, and nothing is said.
    /// </summary>
    private static string? InheritedLeftNote(SendAsReading read) =>
        read.Grants ? InheritedEntryStillGrants
        : read.InheritedAllows && read.Doubt is { } doubt ? InheritedEntryMayStillGrant(doubt)
        : read.Wider.Holds ? WiderRightStillGrants
        : read.Wider.Allowed && read.Wider.Doubt is { } widerDoubt ? WiderRightMayStillGrant(widerDoubt)
        : null;

    /// <summary>What a settled removal's note says an entry left behind still does: nothing when there is no note.</summary>
    private static SendAsInherited InheritedSaidBy(string? note) =>
        note is null ? SendAsInherited.None
        : note.Contains(MayStillGrantWords, StringComparison.Ordinal) ? SendAsInherited.MayStillGrant
        : SendAsInherited.StillGrants;

    /// <summary>
    /// What a settled side's note says of the entry a removal left behind, without what the write's own outcome said
    /// before it (<see cref="ExchangeOnlineSide"/> puts that first): null when the side leaves none.
    /// </summary>
    internal static string? LeftBehind(SendAsSide side) =>
        side.Inherited == SendAsInherited.None || side.Note is not { } note ? null
        : note.LastIndexOf("; ", StringComparison.Ordinal) is var at and >= 0 ? note[(at + 2)..]
        : note;

    /// <summary>A removal's settled on-premises side, with what the read that settled it shows of an inherited entry left behind.</summary>
    private static SendAsSide WithInheritedLeft(SendAsSide side, SendAsReading read)
    {
        var note = InheritedLeftNote(read);
        return side with { Note = note, Inherited = InheritedSaidBy(note) };
    }

    /// <summary>
    /// What the grantee and the mailbox owner are told beside a removal that leaves an allowing entry: the entry on
    /// the mailbox was removed, and they can, or may, still send as it - said once when every side says the same, and
    /// side by side, each with its own words, when the sides differ or one side has no such entry. Null when no side
    /// has one.
    /// </summary>
    internal static string? InheritedLeftSaidToPeople(IReadOnlyList<SendAsSide> sides)
    {
        var left = sides.Where(side => side.Settled && side.Inherited != SendAsInherited.None).ToList();
        if (left.Count == 0)
            return null;

        static string Said(SendAsSide side) =>
            $"{(LeftBehind(side)?.StartsWith("an inherited", StringComparison.Ordinal) == false ? "an entry giving wider rights" : "an inherited entry")} "
            + $"{(side.Inherited == SendAsInherited.StillGrants ? "still allows" : "may still allow")} sending as this mailbox";
        var said = left.Select(Said).ToList();
        if (left.Count == sides.Count && said.Distinct(StringComparer.Ordinal).Count() == 1)
            return $"the entry on the mailbox was removed, but {said[0]}";
        return $"the entry on the mailbox was removed, but {string.Join(", and ", left.Select((side, i) => $"{said[i]} ({SendAsSide.In(side.Side)})"))}";
    }

    // AccessControlType by its name or, where only the number arrives, by its number: Allow is 0, Deny is 1.
    private static bool IsDeny(PSObject row) =>
        Text(row.Properties["AccessControlType"]?.Value) is { } type
            && (string.Equals(type, "Deny", StringComparison.OrdinalIgnoreCase) || type == "1")
        || IsTrue(row.Properties["Deny"]?.Value);

    private static object? Unwrap(object? value) => value is PSObject wrapped ? wrapped.BaseObject : value;

    /// <summary>
    /// A row's value as text, read as a remoted row's is: the PSObject's own string form, trimmed. A value that crossed
    /// a remoting boundary is a property bag, or a number, that carries the original's text as its own - an object's
    /// base is then an empty bag and an enum's base its number - so the base object's text is not the value's.
    /// </summary>
    private static string? Text(object? value) => (value is PSObject wrapped ? wrapped.ToString() : value?.ToString())?.Trim();

    private static bool IsTrue(object? value) => Unwrap(value) switch
    {
        bool b => b,
        string s => bool.TryParse(s, out var parsed) && parsed,
        _ => false,
    };

    private static string Reason(Exception ex) => ResolveFailure(ex).primary.Trim().TrimEnd('.');

    /// <summary>
    /// Why a write that came after another write of the same change was not sent: the authorization asked again
    /// immediately before it refused it, or could not be made. Never the refusal's "Nothing was written": what was
    /// written before it stands.
    /// </summary>
    /// <param name="write">The write not sent, as the sentence names it: "the on-premises write".</param>
    internal static string RefusedBefore(WriteRefusal refusal, string write) => refusal.CouldNotBeMade
        ? $"authorization could not be re-checked before {write}"
        : $"authorization was refused before {write} ({WithoutNothingWritten(refusal.Message)})";

    // The refusal's own words, less the "Nothing was written" they close with when said alone.
    private static string WithoutNothingWritten(string message)
    {
        const string nothingWritten = "Nothing was written.";
        var said = message.Trim();
        if (said.EndsWith(nothingWritten, StringComparison.Ordinal))
            said = said[..^nothingWritten.Length].Trim();
        return said.TrimEnd('.');
    }

    /// <summary>A right of the change not sent, because the authorization asked again immediately before its write refused it.</summary>
    private static RightOutcome RefusedBeforeItsWrite(string right, WriteRefusal refusal) =>
        RightOutcome.Failed(right, $"not sent: {RefusedBefore(refusal, "its write")}") with { NotAttempted = true };

    /// <summary>
    /// <paramref name="recheck"/> asked immediately before a write that follows another write of the change: null when
    /// the write may go, otherwise why it was not sent (<see cref="RefusedBefore"/>).
    /// </summary>
    private static string? RefusedAtTheWrite(CommandRecheck recheck, string write) =>
        RefusalAtTheCommand(recheck) is null ? null : RefusedBefore(recheck.Refusal!, write);

    /// <summary>
    /// <paramref name="recheck"/> asked before the reads a Send As write makes first, on the thread that will issue it:
    /// the module's permission and the circuit's revocation as the ask reads them, and no claim that a write is being
    /// issued - only reads follow. Null when they may be made, otherwise the refusal's message.
    /// </summary>
    private static string? CheckBeforeTheReads(CommandRecheck recheck) => recheck.AskAsync().GetAwaiter().GetResult();

    /// <summary>
    /// <paramref name="recheck"/> asked immediately before an on-premises Send As write whose entries were read first:
    /// the ask, then the operator's cancel looked at again, then the claim that the write is being issued - the last
    /// thing before the command. Null when the write may go, otherwise why it was not sent. A change can be cancelled
    /// only up to its first write: a cancel made while nothing of the change has been sent (<paramref name="submission"/>
    /// not yet marked) is thrown as the change's cancel; once an earlier write went out, the cancel is not looked at and
    /// this write is carried through, still behind its own ask.
    /// </summary>
    private static string? RefusedAtTheReadFirstWrite(CommandRecheck recheck, string write,
        PermissionWriteSubmission submission, CancellationToken cancellationToken)
    {
        if (recheck.AskAsync().GetAwaiter().GetResult() is not null)
            return RefusedBefore(recheck.Refusal!, write);
        if (!submission.Submitted)
            cancellationToken.ThrowIfCancellationRequested(); // nothing sent: the change's own cancel
        if (recheck.AtTheCommand() is not null)
            return RefusedBefore(recheck.Refusal!, write);
        if (!submission.Submitted)
            submission.Submitting(); // the change's first write command is sent next
        return null;
    }

    /// <summary>
    /// <paramref name="result"/>, or - when <paramref name="recheck"/> refused before the change's first write was sent -
    /// the change's refusal, recorded as every refusal before a write is (<see cref="ExchangeServiceBase.RefusedAtTheRecheck"/>).
    /// </summary>
    private static PermissionResult RefusedFirstIf(PermissionResult result, CommandRecheck recheck, PermissionWriteSubmission submission) =>
        !submission.Submitted && recheck.Refusal is { } refusal ? RefusedAtTheRecheck(refusal) : result;

    /// <summary>
    /// What a CSV row's writes leave for the run: a refusal of the operator at any of the row's asks - before its first
    /// write or a later one - refuses every later row, and one of this row's protected mailbox this row alone. The row's
    /// servicer note is the grant that held at its last ask that let a write go; none for a row refused before anything
    /// was sent.
    /// </summary>
    private static (WriteRefusal? RunRefusal, string? ServicedNote) AfterTheRowsWrites(WriteRefusal? runRefusal, CommandRecheck recheck,
        WriteAuthority? authority, PermissionResult result) =>
        (recheck.Refusal is { OfTheTarget: false } refused ? refused : runRefusal,
            result.RecheckRefusal is null ? authority?.ServicedNote : null);

    /// <summary>The <c>extra</c> keys a Send As side is recorded under: which side the row is for, and what became of it.</summary>
    internal const string SendAsSideAuditKey = "sendAsSide";
    internal const string SendAsSideStateAuditKey = "sendAsSideState";
    internal const string SendAsSideNoteAuditKey = "sendAsSideNote";

    /// <summary>
    /// <paramref name="extra"/> naming the change's own row as the Exchange Online side of a Send As on a synced mailbox,
    /// with what became of that side; created when absent. Unchanged for every other change.
    /// </summary>
    internal static Dictionary<string, object?>? WithExchangeOnlineSendAsSide(Dictionary<string, object?>? extra, PermissionResult result)
    {
        if (result.SendAsSides?.FirstOrDefault(side => side.Side == SendAsSide.ExchangeOnline) is not { } side)
            return extra;

        extra ??= new Dictionary<string, object?>();
        extra[SendAsSideAuditKey] = side.Side;
        extra[SendAsSideStateAuditKey] = side.State.ToString();
        if (side.Grantee is not null)
            extra[GranteeAuditKey] = side.Grantee;
        if (side.Note is not null)
            extra[SendAsSideNoteAuditKey] = side.Note;
        return extra;
    }

    /// <summary>
    /// The <c>extra</c> key under which a row records the grantee the Exchange Online commands were bound to - Exchange's
    /// own GUID for the recipient - beside the mailbox's written identity. The row's <c>affectedUser</c> stays as typed.
    /// </summary>
    internal const string GranteeAuditKey = "writtenGrantee";

    /// <summary>The <c>extra</c> key for the grantee's on-premises account an on-premises write named, when one was sent.</summary>
    internal const string GranteeDirectoryAuditKey = "writtenGranteeDirectoryObject";

    /// <summary>The <c>extra</c> key an on-premises right's row carries, true, when Exchange answered that the right changed nothing.</summary>
    internal const string NothingChangedAuditKey = "nothingChanged";

    /// <summary>
    /// <paramref name="extra"/> carrying who the change's commands were written for
    /// (<see cref="PermissionResult.WrittenGrantee"/>), under the key of the side the row is for; created when absent.
    /// Unchanged for a change that sent nothing: its row names nobody as written. Calendar Permissions' rows carry it
    /// the same way.
    /// </summary>
    internal static Dictionary<string, object?>? WithWrittenGrantee(Dictionary<string, object?>? extra, PermissionResult result, bool onPrem)
    {
        if (string.IsNullOrWhiteSpace(result.WrittenGrantee))
            return extra;

        extra ??= new Dictionary<string, object?>();
        extra[onPrem ? GranteeDirectoryAuditKey : GranteeAuditKey] = result.WrittenGrantee;
        return extra;
    }

    /// <summary>
    /// The <c>extra</c> key for the Exchange Online recipient a write was bound to when it is not the mailbox itself: the
    /// recipient that stands for a mailbox that lives on-premises.
    /// </summary>
    internal const string RecipientAuditKey = "writtenRecipient";

    /// <summary>
    /// The on-premises side's own row for a Send As on a synced mailbox, in the shape of the on-premises mailbox path's
    /// per-right rows: its own result, the reason when it is not as the change wants it, the mailbox's on-premises account
    /// when a write was sent to it, and <c>mutationAttempted</c> false when nothing was sent. Writes nothing, and answers
    /// Written, for a change that has no on-premises side.
    /// </summary>
    internal static JsonlWriteOutcome LogOnPremSendAsSide(AuditService audit, string performedBy, string ipAddress, string action,
        string target, string user, string ticket, PermissionResult result, ValidatedMailbox? mailbox, Dictionary<string, object?>? extra) =>
        LogSendAsSide(SendAsSide.OnPremises, audit, performedBy, ipAddress, action, target, user, ticket, result, mailbox, extra);

    /// <summary>
    /// The Exchange Online side's own row for a Send As on a synced mailbox that lives on-premises, in the same shape as
    /// <see cref="LogOnPremSendAsSide"/>'s: the recipient that stands for the mailbox and the grantee's recipient when a
    /// write was sent. Writes nothing, and answers Written, for a change that has no Exchange Online side.
    /// </summary>
    internal static JsonlWriteOutcome LogExchangeOnlineSendAsSide(AuditService audit, string performedBy, string ipAddress, string action,
        string target, string user, string ticket, PermissionResult result, ValidatedMailbox? mailbox, Dictionary<string, object?>? extra) =>
        LogSendAsSide(SendAsSide.ExchangeOnline, audit, performedBy, ipAddress, action, target, user, ticket, result, mailbox, extra);

    private static JsonlWriteOutcome LogSendAsSide(string sideName, AuditService audit, string performedBy, string ipAddress, string action,
        string target, string user, string ticket, PermissionResult result, ValidatedMailbox? mailbox, Dictionary<string, object?>? extra)
    {
        if (result.SendAsSides?.FirstOrDefault(side => side.Side == sideName) is not { } side)
            return JsonlWriteOutcome.Written;

        var onPrem = sideName == SendAsSide.OnPremises;
        extra = ValidatedMailbox.WithWrittenIdentity(extra, mailbox, onPrem && side.Attempted ? side.DirectoryObject : null)
            ?? new Dictionary<string, object?>();
        extra[SendAsSideAuditKey] = side.Side;
        extra[SendAsSideStateAuditKey] = side.State.ToString();
        if (side.Settled && (side.Reason ?? side.Note) is { } said)
            extra[SendAsSideNoteAuditKey] = said;
        if (side.Attempted && side.Grantee is not null)
            extra[onPrem ? GranteeDirectoryAuditKey : GranteeAuditKey] = side.Grantee;
        if (!onPrem && side.Attempted && side.DirectoryObject is not null)
        {
            // This side's write named the recipient that stands for the mailbox, not the mailbox's own GUID - Exchange
            // Online holds no mailbox under that - so the recipient is the identity written.
            extra[ValidatedMailbox.AuditKey] = side.DirectoryObject;
            extra[RecipientAuditKey] = side.DirectoryObject;
        }
        if (!side.Attempted)
            extra["mutationAttempted"] = false;

        return audit.LogMailboxPermission(performedBy, ipAddress, action, target, user, "SendAs", side.Settled, ticket,
            errorDetail: side.Settled ? null : side.Reason, extra: extra,
            filedAs: side.State == SendAsSideState.Unknown ? AuditResult.Undetermined : null);
    }

    /// <summary>Why the grantee and the mailbox owner were not mailed, as the administrators' follow-up says it.</summary>
    internal const string PeopleNotToldOutcomeUnknown = "the on-premises outcome is not yet known";
    internal const string PeopleNotToldAlreadyInPlace = "the Exchange Online half was already in place, so nothing changed for them";
    internal const string PeopleNotToldExchangeOnlineOutcomeUnknown = "the Exchange Online outcome is not yet known";
    internal const string PeopleNotToldOnPremAlreadyInPlace = "the on-premises half was already in place, so nothing changed for them";
    internal const string PeopleNotToldAlreadyAbsent = "the Exchange Online half was already absent, so nothing changed for them";
    internal const string PeopleNotToldOnPremAlreadyAbsent = "the on-premises half was already absent, so nothing changed for them";
    internal const string PeopleNotToldNotificationsOff = "user notifications are switched off";

    /// <summary>
    /// Why the people are not told when the half that is in order was found so after its write returned an error: said
    /// as that, never as a half that was already there and never as one this change made.
    /// </summary>
    internal const string PeopleNotToldFoundAfterError =
        "the half that is in order was found so after Exchange returned an error, and whether this change made it so is not known";

    /// <summary>
    /// Why the people are not mailed when the settled side changed nothing: it was already as the change wants it - in
    /// place for a grant, absent for a removal - on the side that is not owed.
    /// </summary>
    internal static string PeopleNotToldNothingChanged(bool grant, bool exchangeOnlineOwed) => (grant, exchangeOnlineOwed) switch
    {
        (true, true) => PeopleNotToldOnPremAlreadyInPlace,
        (true, false) => PeopleNotToldAlreadyInPlace,
        (false, true) => PeopleNotToldOnPremAlreadyAbsent,
        (false, false) => PeopleNotToldAlreadyAbsent,
    };

    /// <summary>
    /// The side of a Send As on a synced mailbox that is still owed when the other side has it - confirmed by this
    /// change, or already in place: the side <see cref="NotifyHalfOwedAsync"/> sends its mails for. Null for every
    /// other result.
    /// </summary>
    internal static SendAsSide? HalfOwed(PermissionResult result) =>
        result.SendAsSides is { } sides && sides.Any(side => side.State is SendAsSideState.Confirmed or SendAsSideState.Unchanged)
            ? sides.FirstOrDefault(side => !side.Settled)
            : null;

    /// <summary>
    /// The mails owed for a Send As that one side of a synced mailbox has and the other does not (owner ruling
    /// 2026-11-12): the change stays failed, and beside its ordinary notification the administrators get a follow-up of
    /// its own with the mailbox, the grantee and the reason, and - when the right was confirmed on the first side by this
    /// change and the other half is known not to be done - the grantee and the mailbox owner are told which senders it
    /// works for and which not yet. Sends nothing for any other result. Never throws for a failed send.
    /// </summary>
    /// <remarks>
    /// The other half is said as what is known of it (<see cref="SendAsOwed"/>), in every mail: not written, to be
    /// completed; outcome not known, to be checked before anything else, and never called failed; written and not
    /// confirmed, to be checked for being in effect, and told to the people as written and being checked.
    /// A second half whose outcome is unknown tells the administrators only: the people are told when it is known (the
    /// rule for every unconfirmed change). A first half that was already in place - already absent, for a removal -
    /// changed nothing for the people, so they are not mailed again, and the follow-up says which it was; the administrators still are, because the other half is still owed. A first side that was
    /// not needed put nothing in place, so nothing is half-applied and the change's ordinary failure says it all.
    /// </remarks>
    internal static async Task NotifyHalfOwedAsync(EmailService email, PermissionResult result, string performedBy, string ipAddress,
        string target, string user, bool grant, string ticket, ILogger logger)
    {
        if (HalfOwed(result) is not { } owed)
            return;
        var sides = result.SendAsSides!;

        // Whether the grantee and the owner are mailed is decided first, so the follow-up can say what is true of them.
        var exchangeOnlineOwed = owed.Side == SendAsSide.ExchangeOnline;
        var foundAfterError = sides.Any(side => side.FoundAfterError); // the side in order: in place, not known whether this change made it so

        // A removal whose settled side leaves an allowing entry took the entry there, not the right: every mail says so.
        var stillAllows = grant ? SendAsInherited.None
            : sides.FirstOrDefault(side => side.State is SendAsSideState.Confirmed or SendAsSideState.Unchanged)?.Inherited ?? SendAsInherited.None;
        var peopleNotTold = owed.State == SendAsSideState.Unknown ? (exchangeOnlineOwed ? PeopleNotToldExchangeOnlineOutcomeUnknown : PeopleNotToldOutcomeUnknown)
            : result.HalfAppliedRights.Count == 0 ? (foundAfterError ? PeopleNotToldFoundAfterError : PeopleNotToldNothingChanged(grant, exchangeOnlineOwed))
            : !email.UserNotificationsEnabled ? PeopleNotToldNotificationsOff
            : null;

        try
        {
            await email.SendHalfOwedAdminNotificationAsync(performedBy, ipAddress, target, user, grant,
                owed.Describe(grant), ticket, peopleNotTold, exchangeOnlineOwed,
                settledSideUnchanged: !sides.Any(side => side.State == SendAsSideState.Confirmed),
                settledSideFoundAfterError: foundAfterError,
                owed: owed.Owed, // not written, outcome not known, or written and not confirmed: each said as it is
                settledSideStillAllows: stillAllows);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "The administrators' follow-up for the {Side} half owed on {Target} could not be sent; the change's result stands", owed.Side, target);
        }

        if (peopleNotTold is not null)
            return;

        // A half that was written and is not confirmed is told as that: written, and being checked - not still to be done.
        var writtenNotConfirmed = owed.Owed == SendAsOwed.WrittenNotConfirmed;
        try
        {
            await email.SendHalfAppliedUserNotificationAsync(user, target, performedBy, grant, exchangeOnlineOwed, writtenNotConfirmed, stillAllows);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "The notification to {User} of the half-applied change on {Target} could not be sent; the change's result stands", user, target);
        }

        try
        {
            await email.SendHalfAppliedOwnerNotificationAsync(target, user, performedBy, grant, exchangeOnlineOwed, writtenNotConfirmed, stillAllows);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "The notification to the owner of {Target} of the half-applied change could not be sent; the change's result stands", target);
        }
    }

    /// <summary>
    /// What a single on-premises change's grantee and the mailbox owner are told of, as their mail's permission line: the
    /// rights it applied that changed something - not those Exchange answered as changing nothing - (or
    /// <paramref name="permType"/> for a change that succeeded applying none it names), through
    /// <see cref="RightsToTellPeopleOf"/>; empty when they are owed no notice. The one answer the notices sent and the
    /// list of notices not sent both read.
    /// </summary>
    internal static string PeopleToTellOf(PermissionResult result, string permType, bool grant)
    {
        var applied = result.AppliedRights ?? [];
        if (!result.Success && applied.Count == 0)
            return "";
        var changed = result.ChangedRights;
        if (applied.Count > 0 && changed.Count == 0)
            return "";
        var rights = string.Join("+", applied.Count > 0 ? changed : new[] { permType }).Split('+');
        return string.Join("+", RightsToTellPeopleOf(rights, result, grant));
    }

    /// <summary>
    /// A single change's result as its banner says it: a success where Exchange answered a right as changing nothing is
    /// said as no change for that right (<see cref="BulkRowMessage"/>), never as granted or removed; every other result as it is.
    /// </summary>
    internal static PermissionResult SaidAsChanged(PermissionResult result, string user, string target, bool grant) =>
        result.Success && result.UnchangedRights is { Count: > 0 } ? result.WithMessage(BulkRowMessage(result, user, target, grant)) : result;

    /// <summary>
    /// The rights of a change its grantee and the mailbox owner are told of, as their mail names them:
    /// <paramref name="rights"/>, with a Send As on a synced mailbox told by what this run changed. A side that was
    /// already as asked is not news to them, so a Send As this run changed on no side is left out, and one it completed
    /// on one side - a run after a half-applied change - says which side, and that the other was already so.
    /// </summary>
    internal static IReadOnlyList<string> RightsToTellPeopleOf(IReadOnlyList<string> rights, PermissionResult result, bool grant)
    {
        if (result.SendAsSides is not { } sides)
            return rights;

        var changed = sides.FirstOrDefault(side => side.State == SendAsSideState.Confirmed);
        var already = sides.FirstOrDefault(side => side.State == SendAsSideState.Unchanged);

        // A removal that leaves an inherited entry took the mailbox's own entry away and not the right: the people are
        // told both, never only "removed".
        var inheritedLeft = grant ? null : InheritedLeftSaidToPeople(sides);
        var told = new List<string>();
        foreach (var right in rights)
        {
            var said = right != "SendAs" || (changed is not null && already is null) ? right
                : changed is null ? null
                : already!.FoundAfterError
                    ? $"SendAs ({(grant ? "completed" : "removed")} {SendAsSide.In(changed.Side)}; {(grant ? "in place" : "absent")} {SendAsSide.In(already.Side)})" // found so: not said to have been so before
                    : $"SendAs ({(grant ? "completed" : "removed")} {SendAsSide.In(changed.Side)}; already {(grant ? "in place" : "absent")} {SendAsSide.In(already.Side)})";
            if (said is not null)
                told.Add(right == "SendAs" && inheritedLeft is not null ? $"{said} - {inheritedLeft}" : said);
        }
        return told;
    }

    /// <summary>
    /// The rights line of the administrator mail: <paramref name="rights"/>, and for a Send As on a synced mailbox what
    /// became of each side; or, for a Send As removal written on one side by a SID, <paramref name="oneSide"/>
    /// (<see cref="WrittenOnOneSideBySid"/>).
    /// </summary>
    internal static string RightsWithSendAsSides(string rights, PermissionResult result, bool grant, string? oneSide = null) =>
        result.SendAsSides is { Count: > 0 } sides
            ? $"{rights} ({SendAsSide.Summary(sides, grant)}{(sides.Any(side => side.FoundAfterError) ? $" {PeopleNotToldOfAFoundSide}" : "")})"
            : oneSide is not null && result.RefusedBeforeWrite is null ? $"{rights} ({oneSide})"
            : rights;

    /// <summary>
    /// What a single change's administrator mail says, in its Changes row, when Exchange answered a right of a change that
    /// succeeded as already as asked: that no change was made when that is every right, otherwise which rights were
    /// changed and which were already so. Null for every other result - the mail's status and rights say it all.
    /// </summary>
    internal static string? AdminMailChanges(PermissionResult result, bool grant)
    {
        if (!result.Success || result.UnchangedRights is not { Count: > 0 } unchanged)
            return null;
        var already = grant ? "already in place" : "already absent";
        var changed = result.ChangedRights;
        return changed.Count == 0
            ? $"No change was made: {string.Join(", ", unchanged)} {(unchanged.Count == 1 ? "was" : "were")} {already}."
            : $"Changed: {string.Join(", ", changed)}. Not changed, {already}: {string.Join(", ", unchanged)}.";
    }

    /// <summary>
    /// What the administrators' mail says of a side found as asked after an error: the grantee and the owner are told
    /// nothing of it, and why.
    /// </summary>
    internal const string PeopleNotToldOfAFoundSide =
        "The grantee and the mailbox owner were not told of the side found so after an error: whether this change made it so is not known.";

    /// <summary>
    /// The on-premises half of a Send As on a synced mailbox, once Exchange Online has answered, and the change's result
    /// over both sides: the right is applied only when Exchange Online confirmed it and the on-premises side is confirmed,
    /// had nothing to change, or is not needed. Anything else fails the right, naming the side written and the side not.
    /// </summary>
    /// <remarks>
    /// The Exchange Online half is never rolled back: it is left in place and the message says so. When it did not
    /// succeed the on-premises half is not attempted. The operator's cancel is not looked at here - a change whose first
    /// write was sent runs on.
    /// </remarks>
    private async Task<PermissionResult> WithOnPremSendAsAsync(bool grant, string targetMailbox, string user,
        List<RightOutcome> outcomes, SendAsOnPrem onPrem, OnPremHalf half, string? cloudNote, CommandRecheck recheck)
    {
        var index = outcomes.FindIndex(o => o.Right == "SendAs");
        var cloud = outcomes[index];
        var cloudSide = ExchangeOnlineSide(cloud, cloudNote);

        // A grantee with no on-premises account needs no on-premises entry whatever became of Exchange Online: that
        // side is not needed, never one that was owed and not attempted.
        SendAsSide onPremSide;
        if (half.GranteeAccount is null)
        {
            onPremSide = OnPremNotNeeded(user);
        }
        else if (!cloud.Succeeded)
        {
            onPremSide = NotAttemptedAfter(cloudSide, SendAsSide.OnPremises);
        }
        else
        {
            onPremSide = await OnPremSendAsAsync(grant, half, recheck) with { DirectoryObject = half.MailboxAccount, Grantee = half.GranteeAccount };
        }

        // Who each side's commands named: Exchange's GUID for the recipient, and that recipient's on-premises account.
        cloudSide = cloudSide with { Grantee = onPrem.Grantee.ExchangeRecipient?.ToString("D") };

        _operationTrace?.Step(grant ? "SendAsGrantOnPrem" : "SendAsRevokeOnPrem", onPremSide.Settled ? "Success" : "Warning",
            backend: "OnPremExchange", command: grant ? "Add-ADPermission" : "Remove-ADPermission", target: half.MailboxAccount,
            details: new Dictionary<string, object?> { ["state"] = onPremSide.State.ToString() });

        if (cloud.Succeeded)
        {
            outcomes[index] = SecondSideOutcome(grant, user, cloudSide, onPremSide);
        }
        else if (onPremSide.State == SendAsSideState.NotNeeded)
        {
            // Exchange Online is the only side this right has: said as that, with what is true of the side not needed.
            var said = OtherHalfMissing(grant, user, onPremSide, cloudSide);
            outcomes[index] = cloud.Unconfirmed ? RightOutcome.Unanswered("SendAs", said) : RightOutcome.Failed("SendAs", said);
        }

        return OverBothSides(grant, targetMailbox, user, outcomes, [cloudSide, onPremSide], onPrem: false);
    }

    /// <summary>
    /// The Exchange Online side as its right came out: confirmed or unchanged with what it still has to say; else
    /// unknown, accepted and not confirmed, or refused, with why.
    /// </summary>
    /// <remarks>Exchange Online says "nothing to change" in answer to the write, so a side unchanged here was sent its command.</remarks>
    private static SendAsSide ExchangeOnlineSide(RightOutcome cloud, string? note) => cloud.Succeeded
        ? new SendAsSide(SendAsSide.ExchangeOnline, cloud.Unchanged ? SendAsSideState.Unchanged : SendAsSideState.Confirmed)
        {
            // What the write's own outcome has to say - a side found in place after an error - before any other note.
            Note = cloud.Note is null ? note : note is null ? cloud.Note : $"{cloud.Note}; {note}",
            Inherited = InheritedSaidBy(note),
            AnsweredByTheWrite = cloud.Unchanged,
            FoundAfterError = cloud.Note is not null,
        }
        : new SendAsSide(SendAsSide.ExchangeOnline,
            cloud.Unconfirmed ? SendAsSideState.Unknown : cloud.AcceptedNotConfirmed ? SendAsSideState.NotConfirmed
                : cloud.NotAttempted ? SendAsSideState.NotAttempted : SendAsSideState.Failed, cloud.Error);

    /// <summary>The on-premises side of a grantee with no on-premises account: no entry there could name them.</summary>
    private static SendAsSide OnPremNotNeeded(string user) => new(SendAsSide.OnPremises, SendAsSideState.NotNeeded,
        $"{user} has no on-premises account, so no on-premises entry can name them");

    /// <summary>
    /// The second side when the first is not settled: never attempted, and why. One rule for both directions: a first
    /// side whose write was accepted and is not confirmed is not settled, whichever side it is, and the second is not
    /// written on top of it.
    /// </summary>
    private static SendAsSide NotAttemptedAfter(SendAsSide first, string second) => new(second, SendAsSideState.NotAttempted,
        first.State == SendAsSideState.Unknown
            ? $"whether the {first.Side} half took is unknown, so the {second} half was not attempted"
            : first.State == SendAsSideState.NotConfirmed
                ? $"the {first.Side} half was accepted and is not confirmed, so the {second} half was not attempted"
                : $"the {first.Side} half did not succeed, so the {second} half was not attempted");

    /// <summary>
    /// The right over both sides once the first is settled: applied only when the second is confirmed, had nothing to
    /// change, or is not needed - unchanged when neither side changed anything. Anything else fails the right, or leaves
    /// it unknown, naming the side written and the side not.
    /// </summary>
    private static RightOutcome SecondSideOutcome(bool grant, string user, SendAsSide first, SendAsSide second) => second.State switch
    {
        SendAsSideState.Confirmed => RightOutcome.Ok("SendAs"),
        // A first side found as asked after an error, with nothing changed on the second, shows no change granted or
        // removed anything: the right is said as found, with the note that keeps the error.
        SendAsSideState.Unchanged or SendAsSideState.NotNeeded => RightOutcome.Ok("SendAs", unchanged: first.State != SendAsSideState.Confirmed)
            with
        { Note = first.FoundAfterError ? first.Note : null },
        SendAsSideState.Unknown => RightOutcome.Unanswered("SendAs", OtherHalfMissing(grant, user, first, second)),
        _ => RightOutcome.Failed("SendAs", OtherHalfMissing(grant, user, first, second)),
    };

    /// <summary>The change's result from its rights, carrying both sides in the order written and, when it succeeded, saying each.</summary>
    private static PermissionResult OverBothSides(bool grant, string targetMailbox, string user, IReadOnlyList<RightOutcome> outcomes,
        IReadOnlyList<SendAsSide> sides, bool onPrem)
    {
        // A change whose on-premises side was not needed, and that wrote no other right, sent nothing on-premises.
        var writtenOnPrem = !sides.Any(side => side.Side == SendAsSide.OnPremises && side.State == SendAsSideState.NotNeeded)
            || outcomes.Any(outcome => outcome.Right != "SendAs");
        var result = grant
            ? MailboxPermissionOutcome.ForGrant(targetMailbox, user, outcomes, onPrem, writtenOnPrem)
            : MailboxPermissionOutcome.ForRevoke(targetMailbox, user, outcomes, onPrem, writtenOnPrem);
        return result.WithSendAsSides(sides, result.Success ? $"{result.Message.TrimEnd('.')}. {SendAsSide.Summary(sides, grant)}" : result.Message);
    }

    /// <summary>
    /// What a Send As whose first side is settled and whose other side is not is failed with: what became of each side,
    /// why, whose sending is refused meanwhile, and - when the first side was written - that it was left in place.
    /// </summary>
    /// <remarks>
    /// Said of each side as that side came out. A first side that was not needed wrote nothing, so nothing is said to
    /// have been granted or removed there, and nothing to have been left in place.
    /// </remarks>
    internal static string OtherHalfMissing(bool grant, string user, SendAsSide first, SendAsSide missing)
    {
        var done = grant ? "granted" : "removed";
        var reason = (missing.Reason ?? "no reason was given").Trim().TrimEnd('.');
        var written = first.Side;
        var (here, there) = (SendAsSide.In(written), SendAsSide.In(missing.Side));
        var onPremMissing = missing.Side == SendAsSide.OnPremises;
        var refusedBy = onPremMissing ? "on-premises Exchange refused the write: " : "";

        if (first.State == SendAsSideState.NotNeeded)
        {
            var only = missing.State switch
            {
                SendAsSideState.NotAttempted => $"Send As was NOT {done} {there}: {reason}. Nothing was written {there}.",
                SendAsSideState.Failed => $"Send As was NOT {done} {there}: {refusedBy}{reason}.",
                SendAsSideState.NotConfirmed => $"Send As is NOT confirmed {(grant ? "" : "removed ")}{there}: {reason}.",
                _ => $"Whether Send As was {done} {there} is unknown: {reason}.",
            };
            var notNeeded = string.IsNullOrWhiteSpace(first.Reason) ? "" : $": {first.Reason.Trim().TrimEnd('.')}";
            var known = missing.State is SendAsSideState.NotAttempted or SendAsSideState.Failed;
            return grant
                ? $"{only} Nothing was written {here}{notNeeded}. {user} {(known ? "cannot send as this mailbox until this is fixed" : "may not be able to send as this mailbox until this is checked")}"
                : $"{only} Nothing was written {here}{notNeeded}. An {missing.Side} entry that is still there lets {user} send as this mailbox until it is removed";
        }

        // A first side that had nothing to change was not written by this change: it is said as it was found. A removal
        // whose first side leaves an allowing entry took the entry, not the right: said of the entry, and what still
        // grants is said after.
        var unchanged = first.State == SendAsSideState.Unchanged;
        var left = grant ? null : LeftBehind(first);
        var what = left is null ? "Send As" : "The Send As entry";
        var settled = !unchanged ? $"{what} was {done} {here}"
            : first.FoundAfterError ? $"{what} is {(grant ? "in place" : "absent")} {here} ({first.Note})" // found so after an error: not said to have been there before
            : grant ? $"Send As was already in place {here}" : $"{what} was already absent {here}";
        var stillSends = left is null ? ""
            : $"Note: {left} {here}, so {user} {(first.Inherited == SendAsInherited.StillGrants ? "can still" : "may still be able to")} send as this mailbox from {first.Side}. ";
        var not = unchanged ? $"but was NOT {done}" : "but NOT";
        var head = missing.State switch
        {
            SendAsSideState.NotAttempted => $"{settled} {not} {there}: {reason}. Nothing was written {there}.",
            SendAsSideState.Failed => $"{settled} {not} {there}: {refusedBy}{reason}.",
            SendAsSideState.NotConfirmed => $"{settled} but is NOT confirmed {(unchanged && !grant ? "removed " : "")}{there}: {reason}.",
            _ => $"{settled}, and whether it was {done} {there} is unknown: {reason}.",
        };
        // What it means for a sender, by what is known of the side that is not settled: one this change wrote nothing
        // to is to be fixed; one whose outcome is not known, or that was accepted and is not confirmed, is to be
        // checked, not written again. Either way they may be refused: nothing read the entry there.
        var senders = onPremMissing ? "On-premises senders" : "Senders whose mailbox is in Exchange Online";
        var meanwhile = missing.Owed == SendAsOwed.NotWritten ? $"{senders} may be refused until this is fixed." : $"{senders} may be refused until this is checked.";
        return grant
            ? $"{head} {meanwhile} "
              + (unchanged ? $"The {written} entry was left as it was" : $"The {written} grant was left in place")
            : $"{head} {stillSends}An {missing.Side} entry that is still there lets {user} send as this mailbox from {missing.Side} until it is removed. "
              + (unchanged ? $"Nothing was changed {here}" : $"The {written} removal was left in place");
    }

    // One pipeline each, parameters only: the on-premises endpoint runs one command per call and no script. The mailbox is
    // bound by the objectGUID of its on-premises account through Get-User - a cloud mailbox is a remote mailbox on-premises,
    // which Get-Mailbox does not return - and the object is piped in, as the on-premises mailbox paths pipe Get-Mailbox.
    internal const string OnPremSendAsGrantScript =
        "param($Identity, $Trustee) Get-User -Identity $Identity -ErrorAction Stop | Add-ADPermission -User $Trustee -ExtendedRights 'Send As' -Confirm:$false -ErrorAction Stop";

    internal const string OnPremSendAsRevokeScript =
        "param($Identity, $Trustee) Get-User -Identity $Identity -ErrorAction Stop | Remove-ADPermission -User $Trustee -ExtendedRights 'Send As' -Confirm:$false -ErrorAction Stop";

    internal const string OnPremSendAsReadScript =
        "param($Identity, $Trustee) Get-User -Identity $Identity -ErrorAction Stop | Get-ADPermission -User $Trustee -ErrorAction Stop";

    // The same read with no trustee named: every entry on the account, for a caller that asks who holds Send As on it.
    // $Trustee is sent empty and not used.
    internal const string OnPremSendAsHoldersReadScript =
        "param($Identity, $Trustee) Get-User -Identity $Identity -ErrorAction Stop | Get-ADPermission -ErrorAction Stop";

    // The account that read pipes in, read alone, so the caller can count it: a Get-User that answers with nothing and no
    // error pipes nothing on, and its empty answer is not an account read with no entries. $Trustee is sent empty and not used.
    internal const string OnPremSendAsAccountReadScript =
        "param($Identity, $Trustee) Get-User -Identity $Identity -ErrorAction Stop";

    // The same removal and read on a mailbox that lives on-premises, bound by its mailbox GUID through Get-Mailbox, as every
    // on-premises mailbox write here is.
    internal const string OnPremMailboxSendAsRevokeScript =
        "param($Identity, $Trustee) Get-Mailbox -Identity $Identity -ErrorAction Stop | Remove-ADPermission -User $Trustee -ExtendedRights 'Send As' -Confirm:$false -ErrorAction Stop";

    internal const string OnPremMailboxSendAsReadScript =
        "param($Identity, $Trustee) Get-Mailbox -Identity $Identity -ErrorAction Stop | Get-ADPermission -User $Trustee -ErrorAction Stop";

    /// <summary>
    /// Writes and reads back the Send As entry on the on-premises account of a synced cloud mailbox, under this module's
    /// own on-premises secret. Never throws: every way it can go is a <see cref="SendAsSide"/>.
    /// </summary>
    /// <param name="mailboxObjectGuid">The objectGUID of the mailbox's on-premises account, from the target check.</param>
    /// <param name="granteeObjectGuid">The objectGUID of the grantee's on-premises account, from <see cref="OnPremGrantee"/>.</param>
    /// <param name="recheck">
    /// Asked before the session is opened, so an operator who no longer holds the change has nothing read on their behalf,
    /// and again on the session's thread immediately before the write command; a refusal at either writes nothing.
    /// </param>
    private async Task<SendAsSide> OnPremSendAsAsync(bool grant, OnPremHalf half, CommandRecheck recheck)
    {
        var (mailboxObjectGuid, granteeObjectGuid, creds) = (half.MailboxAccount, half.GranteeAccount!, half.Credentials!);
        var pause = ReadBackPause;
        static SendAsSide NotAttempted(string reason) => new(SendAsSide.OnPremises, SendAsSideState.NotAttempted, reason);
        const string write = "the on-premises write";

        if (await recheck.AskAsync() is not null)
            return NotAttempted(RefusedBefore(recheck.Refusal!, write));

        try
        {
            return await ThrottledAsync(() => Task.Run(() =>
            {
                using var runspace = OpenOnPremRunspace(CancellationToken.None);
                using var ps = PowerShell.Create();
                ps.Runspace = runspace;

                try
                {
                    try
                    {
                        ConnectOnPrem(ps, creds.Value.username, creds.Value.password, creds.Value.domain);
                    }
                    catch (Exception ex)
                    {
                        return NotAttempted($"on-premises Exchange could not be reached: {Reason(ex)}");
                    }

                    var session = ps.Runspace.SessionStateProxy.GetVariable("onpremSession");
                    string? AtTheWrite() => RefusedAtTheWrite(recheck, write);
                    return grant
                        ? GrantSendAsOnPrem(ps, session, mailboxObjectGuid, granteeObjectGuid, pause, AtTheWrite)
                        : RevokeSendAsOnPrem(ps, session, mailboxObjectGuid, granteeObjectGuid, pause, AtTheWrite);
                }
                finally
                {
                    RemoveOnPremSession(ps);
                }
            }), _onPremThrottle);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "The on-premises half of a Send As could not be started");
            return NotAttempted($"on-premises Exchange could not be reached: {Reason(ex)}");
        }
    }

    /// <param name="refusedAtTheWrite">
    /// Asked immediately before the write command, once the read has found it is needed: null when it may go, otherwise
    /// why it was not sent - the side is then not attempted.
    /// </param>
    private static SendAsSide GrantSendAsOnPrem(PowerShell ps, object? session, string mailboxObjectGuid, string granteeObjectGuid, Action<TimeSpan> pause,
        Func<string?> refusedAtTheWrite)
    {
        // Read first, as the removal does: an entry of the grantee's own that is already in place is nothing to grant,
        // and is said as that - a run after a half-applied change did not grant it again. A read that cannot be made
        // here settles nothing: the write is sent all the same, and its own read-back decides - unless the read failed
        // because the session itself is gone. A write sent on a dead session reaches nothing and would be read as one
        // whose outcome is unknown, so it is not sent: nothing was written, and the side says so.
        var read = new ConnectionErrorTracker();
        try
        {
            // "Already in place" is the confirmation's own question, asked of an entry of the grantee's own: the grant
            // is in effect. An entry that is there and in doubt - beside a Deny that may override it - is not: the
            // write is sent, and its read-back says what came of it.
            var before = ReadOnPremSendAs(ps, session, mailboxObjectGuid, granteeObjectGuid, read);
            if (before.Allows && before.Grants)
                return new SendAsSide(SendAsSide.OnPremises, SendAsSideState.Unchanged);
        }
        catch (Exception ex) when (SessionFailed(ex, read))
        {
            return new SendAsSide(SendAsSide.OnPremises, SendAsSideState.NotAttempted,
                $"the on-premises session failed while the account's Send As entries were read, so the grant was not sent: {Reason(ex)}");
        }
        catch (Exception)
        {
            // Not an answer: the write below is the change, and it is read back.
        }

        if (refusedAtTheWrite() is { } refused)
            return new SendAsSide(SendAsSide.OnPremises, SendAsSideState.NotAttempted, refused);
        if (SendOnPremSendAs(ps, session, OnPremSendAsGrantScript, mailboxObjectGuid, granteeObjectGuid) is { } notWritten)
            return notWritten;

        try
        {
            var last = default(SendAsReading);
            bool Granted() => (last = ReadOnPremSendAs(ps, session, mailboxObjectGuid, granteeObjectGuid)).Grants;

            return ReadBackShows(true, Granted, pause, hopeless: () => last.Denies)
                ? new SendAsSide(SendAsSide.OnPremises, SendAsSideState.Confirmed)
                : new SendAsSide(SendAsSide.OnPremises, SendAsSideState.NotConfirmed, last.Doubt is { } doubt
                    ? $"on-premises Exchange accepted the write, but reading the account's Send As entries back leaves it in doubt: {doubt}"
                    : last.Denies
                    ? "on-premises Exchange accepted the write, but a Deny entry for the grantee is on the account and overrides it"
                    : "on-premises Exchange accepted the write, but reading the account's Send As entries back does not show it");
        }
        catch (Exception ex)
        {
            return new SendAsSide(SendAsSide.OnPremises, SendAsSideState.Unknown,
                $"on-premises Exchange accepted the write, but the account's Send As entries could not be read back: {Reason(ex)}");
        }
    }

    /// <param name="revokeScript">The removal's command; the account's by objectGUID unless a mailbox's own is given.</param>
    /// <param name="readScript">The read that goes with <paramref name="revokeScript"/>.</param>
    /// <param name="refusedAtTheWrite">As on <see cref="GrantSendAsOnPrem"/>: asked immediately before the removal's command.</param>
    private static SendAsSide RevokeSendAsOnPrem(PowerShell ps, object? session, string mailboxObjectGuid, string granteeObjectGuid, Action<TimeSpan> pause,
        Func<string?> refusedAtTheWrite, string revokeScript = OnPremSendAsRevokeScript, string readScript = OnPremSendAsReadScript)
    {
        // Read first: an entry that was never there is nothing to remove, and is not a failure - so a mailbox put right
        // by hand on one side can still be cleaned up.
        try
        {
            var before = ReadOnPremSendAs(ps, session, mailboxObjectGuid, granteeObjectGuid, readScript: readScript);
            if (!before.Allows)
                return WithInheritedLeft(new SendAsSide(SendAsSide.OnPremises, SendAsSideState.Unchanged), before);
        }
        catch (Exception ex)
        {
            return new SendAsSide(SendAsSide.OnPremises, SendAsSideState.NotAttempted,
                $"the account's on-premises Send As entries could not be read: {Reason(ex)}");
        }

        if (refusedAtTheWrite() is { } refused)
            return new SendAsSide(SendAsSide.OnPremises, SendAsSideState.NotAttempted, refused);
        if (SendOnPremSendAs(ps, session, revokeScript, mailboxObjectGuid, granteeObjectGuid) is { } notRemoved)
            return notRemoved;

        try
        {
            var last = default(SendAsReading);
            return ReadBackShows(false, () => (last = ReadOnPremSendAs(ps, session, mailboxObjectGuid, granteeObjectGuid, readScript: readScript)).Allows, pause)
                ? WithInheritedLeft(new SendAsSide(SendAsSide.OnPremises, SendAsSideState.Confirmed), last)
                : new SendAsSide(SendAsSide.OnPremises, SendAsSideState.NotConfirmed,
                    "on-premises Exchange accepted the removal, but reading the account's Send As entries back still shows it");
        }
        catch (Exception ex)
        {
            return new SendAsSide(SendAsSide.OnPremises, SendAsSideState.Unknown,
                $"on-premises Exchange accepted the removal, but the account's Send As entries could not be read back: {Reason(ex)}");
        }
    }

    /// <summary>
    /// Whether a read's failure is its session's - a dead or broken connection, or a remoting transport failure, as
    /// <see cref="ExchangeServiceBase.OutcomeUnknown"/> reads one for a write - and not on-premises Exchange's own answer.
    /// </summary>
    /// <remarks>
    /// A read stops on its first error, so the session's failure arrives as the error record the stop carries, not on
    /// the error stream a write's is read from: each exception in the chain is looked at, and the record it carries.
    /// </remarks>
    private static bool SessionFailed(Exception ex, ConnectionErrorTracker read)
    {
        if (read.HasConnectionError)
            return true;

        for (var (at, depth) = ((Exception?)ex, 0); at is not null && depth < 16; at = at.InnerException, depth++)
        {
            if (IsConnectionError(at) || IsTransportFailure(at))
                return true;
            if (at is IContainsErrorRecord { ErrorRecord.Exception: { } carried } && !ReferenceEquals(carried, at)
                && (IsConnectionError(carried) || IsTransportFailure(carried)))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>Sends one on-premises Send As write. Null when on-premises Exchange accepted it; otherwise what became of it.</summary>
    private static SendAsSide? SendOnPremSendAs(PowerShell ps, object? session, string script, string mailboxObjectGuid, string granteeObjectGuid)
    {
        var sent = new ConnectionErrorTracker();
        try
        {
            AddOnPremSendAsCommand(ps, session, script, mailboxObjectGuid, granteeObjectGuid, read: false);
            Invoke(ps, sent);
            return null;
        }
        catch (Exception ex)
        {
            ps.Commands.Clear();
            ps.Streams.Error.Clear();
            return new SendAsSide(SendAsSide.OnPremises,
                OutcomeUnknown(ex, sent) ? SendAsSideState.Unknown : SendAsSideState.Failed, Reason(ex));
        }
    }

    /// <summary>
    /// One on-premises Send As command, the write or the read: the script as one pipeline, bound to the two objectGUIDs
    /// and to nothing typed. A write is sent as the on-premises mailbox writes are, so a session that breaks once it is
    /// sent is read as such; a read stops on a remote failure, as the other on-premises reads do.
    /// </summary>
    private static void AddOnPremSendAsCommand(PowerShell ps, object? session, string script, string mailboxObjectGuid, string granteeObjectGuid, bool read)
    {
        ps.AddCommand("Invoke-Command")
          .AddParameter("Session", session)
          .AddParameter("ScriptBlock", ScriptBlock.Create(script))
          .AddParameter("ArgumentList", new object[] { mailboxObjectGuid, granteeObjectGuid });
        if (read)
            ps.AddParameter("ErrorAction", "Stop");
    }

    /// <summary>
    /// Every entry on a mailbox's on-premises account that carries Send As by name, allow or Deny, for a report of who
    /// holds it: the account bound by its objectGUID and nothing typed, read as the change's own read is and its rows
    /// judged by the same test (<see cref="OnPremRoute"/>), so an entry that applies only to the objects below the
    /// account is not one. The account's own SELF entry is left out, as the Exchange Online report leaves it out. A read
    /// that fails throws: the caller says it could not be read, never that there is no entry. So does a read in which
    /// on-premises Exchange does not answer with exactly one account for the objectGUID: the entries are believed only of
    /// an account that was found.
    /// </summary>
    internal static IReadOnlyList<OnPremSendAsHolder> ReadOnPremSendAsHolders(PowerShell ps, object? session, string mailboxObjectGuid)
    {
        try
        {
            AddOnPremSendAsCommand(ps, session, OnPremSendAsAccountReadScript, mailboxObjectGuid, granteeObjectGuid: "", read: true);
            var accounts = Invoke(ps, new ConnectionErrorTracker()).Count;
            if (accounts != 1)
            {
                throw new InvalidOperationException(accounts == 0
                    ? "on-premises Exchange answered with no account for the mailbox's objectGUID"
                    : $"on-premises Exchange answered with {accounts} accounts for the mailbox's objectGUID");
            }

            AddOnPremSendAsCommand(ps, session, OnPremSendAsHoldersReadScript, mailboxObjectGuid, granteeObjectGuid: "", read: true);
            return OnPremSendAsHolders(Invoke(ps, new ConnectionErrorTracker()));
        }
        catch
        {
            ps.Commands.Clear();
            ps.Streams.Error.Clear();
            throw;
        }
    }

    /// <summary>The entries of <see cref="ReadOnPremSendAsHolders"/>, from the rows of the account's <c>Get-ADPermission</c>.</summary>
    internal static IReadOnlyList<OnPremSendAsHolder> OnPremSendAsHolders(IEnumerable<PSObject> rows) =>
        rows.Where(row => OnPremRoute(row) == SendAsRoute.ByName)
            .Select(row => new OnPremSendAsHolder(Text(row.Properties["User"]?.Value) is { Length: > 0 } user ? user : HolderNotNamed,
                OnPremDenies(row), InheritanceOf(row)))
            .Where(holder => !holder.User.Equals("NT AUTHORITY\\SELF", StringComparison.OrdinalIgnoreCase))
            .Distinct()
            .ToList();

    /// <summary>One entry <see cref="ReadOnPremSendAsHolders"/> found: who it names, whether it is a Deny, and whether it is inherited (null: not reported).</summary>
    internal readonly record struct OnPremSendAsHolder(string User, bool Deny, bool? Inherited);

    /// <summary>What an entry whose row names no trustee is listed as: shown, never dropped.</summary>
    internal const string HolderNotNamed = "(no name reported)";

    /// <summary>
    /// What the on-premises account's entries for the grantee show of Send As: one read, its rows judged here because the
    /// endpoint runs no filter script.
    /// </summary>
    /// <param name="read">What the read's invoke classified of its own failure, for a caller that asks whether the session failed.</param>
    private static SendAsReading ReadOnPremSendAs(PowerShell ps, object? session, string mailboxObjectGuid, string granteeObjectGuid,
        ConnectionErrorTracker? read = null, string readScript = OnPremSendAsReadScript)
    {
        AddOnPremSendAsCommand(ps, session, readScript, mailboxObjectGuid, granteeObjectGuid, read: true);
        try
        {
            return OnPremReading(Invoke(ps, read ?? new ConnectionErrorTracker()));
        }
        catch
        {
            ps.Commands.Clear();
            ps.Streams.Error.Clear();
            throw;
        }
    }

    /// <summary>
    /// The reading of <c>Get-ADPermission</c>'s rows for the grantee, by the one test of which rows carry Send As on
    /// the account (<see cref="OnPremRoute"/>): each an allow of the account's own,
    /// an inherited allow, or a Deny.
    /// </summary>
    /// <remarks>
    /// A Deny counts by whichever way it carries Send As: one that names it, and one that denies full control of the
    /// account or every extended right on it and names none - Windows weighs such a Deny before any allow, so a grant
    /// beside one is not in effect. An allow counts only when it names Send As: that is the entry this change writes
    /// and removes. An allow through full control lets its trustee send as well, but it is not this change's entry, so
    /// it is neither "already in place" for a grant - the named entry is still written, and stands when the wider
    /// right is taken away - nor an entry a removal has to take. It is weighed in <see cref="SendAsReading.Wider"/>, so
    /// a removal that leaves one says the grantee can still send.
    /// <para>
    /// An entry that applies only to the objects below the account (<see cref="AppliesToTheAccount"/>) neither lets the
    /// grantee send as the mailbox nor denies it, so it is not counted - by the read before a write and by the read-back
    /// alike, which are this one reading. The rows are the grantee's own: an entry for a group the grantee belongs to
    /// is not among them, so a Deny on such a group is not read.
    /// </para>
    /// </remarks>
    internal static SendAsReading OnPremReading(IEnumerable<PSObject> rows) =>
        SendAsReading.Of(rows, OnPremDenies, OnPremCountsForTheGrantee, widerCounts: row => OnPremRoute(row) is not null);

    private static bool OnPremCountsForTheGrantee(PSObject row) =>
        OnPremRoute(row) is { } route && (route == SendAsRoute.ByName || OnPremDenies(row));

    /// <summary>
    /// How one row of <c>Get-ADPermission</c> carries Send As on the account, or null when it carries none: it names
    /// Send As; or it names no extended right at all and its <c>AccessRights</c> hold the directory's "extended right"
    /// access - every extended right, Send As among them - which full control includes.
    /// </summary>
    /// <remarks>
    /// The directory's own values, the same in every forest: the extended-right access is 0x100 of the access mask and
    /// full control (GenericAll) is 0xF01FF, which holds it. Read by name or by number, as the rows' other enums are.
    /// ASSUMPTION, unverified (no live call): Get-ADPermission reports an entry that grants full control with
    /// <c>AccessRights</c> naming <c>GenericAll</c> and no <c>ExtendedRights</c>, and one that grants every extended
    /// right with <c>ExtendedRight</c> and no <c>ExtendedRights</c>. If it reports them otherwise such a Deny is not
    /// recognised, and a grant beside it may be confirmed though Windows denies it.
    /// </remarks>
    private static SendAsRoute? OnPremRoute(PSObject row)
    {
        if (!AppliesToTheAccount(row))
            return null;
        if (NamesSendAs(row))
            return SendAsRoute.ByName;
        if (ExtendedRightNames(row).Count > 0)
            return null;

        var access = AccessMask(row);
        return (access & FullControlAccess) == FullControlAccess ? SendAsRoute.FullControl
            : (access & ExtendedRightAccess) != 0 ? SendAsRoute.AllExtendedRights
            : null;
    }

    private const int ExtendedRightAccess = 0x100;

    private const int FullControlAccess = 0xF01FF;

    /// <summary>The access one row of <c>Get-ADPermission</c> grants or denies, as a mask: of what its <c>AccessRights</c> name, the two this reading asks about.</summary>
    private static int AccessMask(PSObject row)
    {
        var rights = row.Properties["AccessRights"]?.Value;
        var texts = Unwrap(rights) switch
        {
            null => [],
            string one => [one],
            System.Collections.IEnumerable many => many.Cast<object?>().Select(item => Text(item) ?? ""),
            _ => new[] { Text(rights) ?? "" },
        };

        var mask = 0;
        foreach (var part in texts.SelectMany(text => text.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)))
        {
            if (int.TryParse(part, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out var number))
                mask |= number;
            else if (string.Equals(part, "GenericAll", StringComparison.OrdinalIgnoreCase))
                mask |= FullControlAccess;
            else if (string.Equals(part, "ExtendedRight", StringComparison.OrdinalIgnoreCase))
                mask |= ExtendedRightAccess;
        }

        return mask;
    }

    private static bool OnPremDenies(PSObject row) => IsTrue(row.Properties["Deny"]?.Value);

    /// <summary>
    /// Whether one row of <c>Get-ADPermission</c> applies to the account it is on, by the row's own
    /// <c>InheritanceType</c>: <c>Descendents</c> and <c>Children</c> name the objects below it only. Every other
    /// value - <c>None</c>, <c>All</c>, <c>SelfAndChildren</c> - and a row that does not say, applies to the account.
    /// </summary>
    /// <remarks>
    /// Read by name or, where only the number arrives, by number: of the directory's five inheritance values
    /// (None 0, All 1, Descendents 2, SelfAndChildren 3, Children 4), 2 and 4.
    /// </remarks>
    private static bool AppliesToTheAccount(PSObject row)
    {
        var applies = Text(row.Properties["InheritanceType"]?.Value);
        return !string.Equals(applies, "Descendents", StringComparison.OrdinalIgnoreCase)
            && !string.Equals(applies, "Descendants", StringComparison.OrdinalIgnoreCase)
            && !string.Equals(applies, "Children", StringComparison.OrdinalIgnoreCase)
            && applies is not ("2" or "4");
    }

    /// <summary>Whether one row of <c>Get-ADPermission</c> names Send As, read whether Exchange writes it "Send As" or "Send-As".</summary>
    private static bool NamesSendAs(PSObject row) =>
        ExtendedRightNames(row).Any(name => string.Equals(name.Replace(" ", "").Replace("-", ""), "SendAs", StringComparison.OrdinalIgnoreCase));

    /// <summary>The extended rights one row of <c>Get-ADPermission</c> names, each as its own text; none when it names none.</summary>
    private static IReadOnlyList<string> ExtendedRightNames(PSObject row)
    {
        var rights = row.Properties["ExtendedRights"]?.Value;
        var names = Unwrap(rights) switch
        {
            null => [],
            string one => [one],
            System.Collections.IEnumerable many => many.Cast<object?>().Select(item => Text(item) ?? ""),
            _ => new[] { Text(rights) ?? "" },
        };
        return names.Where(name => !string.IsNullOrWhiteSpace(name)).ToList();
    }

    /// <summary>
    /// Applies one right and records whether it took. A throw is captured, never propagated, so a
    /// later right is still attempted and the caller can report a partial result.
    /// </summary>
    /// <remarks>
    /// <c>Invoke(ps, tracker)</c> still flags connection errors before throwing, so a poisoned
    /// pooled connection is discarded by <c>RunPooledQueryAsync</c> even though the failure is
    /// swallowed here: what the right's own invoke flags is carried to the operation's tracker.
    /// aud-a70 (14): and read for the right itself - a failure its session caused once the command was sent leaves the right
    /// unconfirmed (<see cref="ExchangeServiceBase.OutcomeUnknown"/>), where Exchange's own refusal is a failed right.
    /// Sweep item 21: Exchange answers a grant already in place, or a removal of a right already absent, with a warning and
    /// no error, which this counted as applied. The warning stream is cleared before the right and read after it, so a
    /// right Exchange said changed nothing is a success marked <see cref="RightOutcome.Unchanged"/> - still applied for every
    /// reader of the result, and left out of a bulk run's notices (<see cref="ExchangeNoChangeWarning"/>).
    /// </remarks>
    /// <param name="readBackDecides">
    /// For a right that is read back once it is written - Send As in Exchange Online. An error that names no refusal by
    /// Exchange and shows no lost answer is handed to that read-back marked <see cref="RightOutcome.Undecided"/>: only the
    /// requested state showing settles it, and nothing makes it a failed right. Unconfirmed here when the read-back has
    /// nothing to go by: the error's structure shows the answer was lost, or its session is flagged dead, so a read on it
    /// would fail too. A failed right only when Exchange refused.
    /// </param>
    internal static RightOutcome TryRight(PowerShell ps, ConnectionErrorTracker operation, string right, Action<ConnectionErrorTracker> apply,
        bool readBackDecides = false)
    {
        var own = new ConnectionErrorTracker();
        try
        {
            ps.Streams.Warning.Clear();
            apply(own);
            return RightOutcome.Ok(right, unchanged: ExchangeNoChangeWarning.SaysNothingChanged(ps));
        }
        catch (Exception ex)
        {
            if (!OutcomeUnknown(ex, own))
                return RightOutcome.Failed(right, ex.Message);

            return readBackDecides && !own.HasConnectionError && ReadFailure(ex, own) != FailureReading.AnswerLost
                ? RightOutcome.Failed(right, ex.Message) with { Undecided = true }
                : RightOutcome.Unanswered(right, ex.Message);
        }
        finally
        {
            operation.HasConnectionError |= own.HasConnectionError;
            operation.HasRetriablePrecheckError |= own.HasRetriablePrecheckError;
        }
    }

    /// <summary>
    /// <see cref="TryRight"/> for the on-premises paths, which additionally reset the shared
    /// PowerShell instance.
    /// </summary>
    /// <remarks>
    /// The clear is load-bearing, not tidiness: the on-prem paths reuse ONE PowerShell instance
    /// across both rights, so a failed command left in the pipeline (or its error stream) would be
    /// re-invoked with, and attributed to, the next right.
    /// aud-a70 (14): the right's invoke classifies its own failure, so a session that broke once its Invoke-Command was sent
    /// leaves the right unconfirmed, where Exchange's own refusal is a failed right. A right on-premises Exchange answered
    /// with its warning that nothing changed is a success marked <see cref="RightOutcome.Unchanged"/>, as in Exchange Online.
    /// </remarks>
    private static RightOutcome TryRightOnPrem(PowerShell ps, string right, Action<ConnectionErrorTracker> apply)
    {
        var sent = new ConnectionErrorTracker();
        try
        {
            ps.Streams.Warning.Clear();
            apply(sent);
            return RightOutcome.Ok(right, unchanged: ExchangeNoChangeWarning.SaysNothingChanged(ps));
        }
        catch (Exception ex)
        {
            ps.Commands.Clear();
            ps.Streams.Error.Clear();
            return OutcomeUnknown(ex, sent) ? RightOutcome.Unanswered(right, ex.Message) : RightOutcome.Failed(right, ex.Message);
        }
    }

    /// <param name="actingUser">
    /// REQUIRED and not defaulted: the protected-principal servicer decision needs a real
    /// principal. Bulk is where a servicer grant is MOST useful and it was the path that could not
    /// use it - the single-target form serviced a protected mailbox while the same mailbox in a CSV
    /// was refused (pps-1). Null refuses, so any caller without a principal is safe.
    /// aud-a43: the self-grant check is handed it too, and finds the operator in the directory by it;
    /// null refuses every grant row there as a check that could not be completed.
    /// </param>
    /// <param name="permission">
    /// What a row's writes need of the operator. For each row it is joined to what the protected-principal check found of
    /// that row's mailbox, and asked before the row's location is read and again immediately before each write command
    /// of the row, wherever its mailbox lives - each right, and each side of a Send As on a directory-synced mailbox. A
    /// run given none refuses every row before anything is written. A refusal of the operator refuses that row's writes
    /// from there on and every later row; a protected mailbox the operator may no longer service refuses its own row.
    /// </param>
    /// <param name="accountRead">
    /// The name of the account the click's check read, null when it read none: the self-grant check's string match and
    /// wording use it, and read no name from <paramref name="actingUser"/>. With none, the directory check decides alone.
    /// </param>
    public async Task<BulkOperationResult> ProcessMailboxPermissionsCsvAsync(Stream csvStream, bool isAdd, PermissionValidator validator, string currentUser, AuditService audit, EmailService email, string ipAddress, string ticketNumber, ClaimsPrincipal? actingUser,
        WritePermission? permission = null, string? accountRead = null)
    {
        var records = await BulkCsvRowLimit.ReadRowsAsync<MailboxPermissionCsvRow>(csvStream);
        if (BulkCsvRowLimit.Exceeds(records.Count))
            return BulkCsvRowLimit.Rejected(records.Count);
        var errors = new List<string>();
        var entries = new List<BulkOperationEntry>();
        var successCount = 0;

        // aud-a61. One run of the self-grant check for the whole file: a group several rows name is read once - and a read
        // that failed is that failure for each of them.
        var selfGrantRun = new SelfGrantRun();

        // kd-88. One operation for the whole file: every row's protected-principal and self-grant checks share one fetch of
        // the directory-read credential (aud-a70's rule for the file), where each row's checks fetched it for themselves.
        using var directoryRead = DirectoryReadOperation.Begin();

        // Sweep item 21. One mail per affected person, sent after the loop (owner ruling 2026-11-03).
        var digest = new PermissionChangeDigest();
        var halfApplied = new List<(PermissionResult Result, string Target, string User)>();

        // A refusal of the operator's permission, held for the rest of the run once a row met it.
        WriteRefusal? runRefusal = null;

        foreach (var row in records)
        {
            // Every record of a row is written in a guard of its own: a writer that throws ends neither the row nor the
            // run, and the row's entry says its audit row was not written.
            string Unrecorded(Func<JsonlWriteOutcome> write) => SelfGrantRefusalRecord.NotRecordedSuffix(write, _logger, row.Target, BulkRowRecord);

            // Where the row is, as the single change names it, so a throw is read as the single change reads one: before
            // the write nothing was written; during it - sent, and not returned - its outcome is unknown.
            var step = PermissionChangeFailure.BeforeTheWrite;

            // The row's result once its write has returned, the rights it asked for and whether its own records were
            // written: a throw after that changes none of them, and the catch below says the row from them.
            PermissionResult? written = null;
            var writtenRights = "Mailbox";
            var writtenAction = $"Bulk{(isAdd ? "Add" : "Remove")}"; // the row's own action, which its later step's record is named after
            string? oneSide = null; // what the row says of a Send As removal made on one side by a SID
            var recorded = false;
            try
            {
                // aud-a59. A row that names no target is an invalid row too, refused first: it went on to the protected-target
                // check with '' and was recorded under that check's action.
                if (string.IsNullOrWhiteSpace(row.Target))
                {
                    var unrecorded = Unrecorded(() => audit.LogMailboxPermission(
                        currentUser, ipAddress, $"Bulk{(isAdd ? "Add" : "Remove")}_NoTarget",
                        row.Target, row.User, "Mailbox", false, ticketNumber,
                        errorDetail: BulkRowNamesNoTarget));
                    errors.Add($"{row.Target}/{row.User}: {BulkRowNamesNoTarget}{unrecorded}");
                    entries.Add(new BulkOperationEntry
                    {
                        Target = row.Target,
                        User = row.User,
                        Permission = "Mailbox",
                        Status = "FAILED",
                        Message = "No target specified" + unrecorded
                    });
                    continue;
                }

                // aud-a50. A row that names no user is an invalid row, refused before any check: the self-grant check put ''
                // to Exchange and the directory and recorded the row as a self-grant attempt, and a revocation went on to the
                // write. It is recorded as what it is, and the next row is processed.
                if (string.IsNullOrWhiteSpace(row.User))
                {
                    var unrecorded = Unrecorded(() => audit.LogMailboxPermission(
                        currentUser, ipAddress, $"Bulk{(isAdd ? "Add" : "Remove")}_NoUser",
                        row.Target, row.User, "Mailbox", false, ticketNumber,
                        errorDetail: BulkRowNamesNoUser));
                    errors.Add($"{row.Target}/{row.User}: {BulkRowNamesNoUser}{unrecorded}");
                    entries.Add(new BulkOperationEntry
                    {
                        Target = row.Target,
                        User = row.User,
                        Permission = "Mailbox",
                        Status = "FAILED",
                        Message = "No user specified" + unrecorded
                    });
                    continue;
                }

                var fullAccess = ParseBool(row.FullAccess, "FullAccess");
                var sendAs = ParseBool(row.SendAs, "SendAs");
                var autoMap = ParseBool(string.IsNullOrWhiteSpace(row.AutoMapping) ? "True" : row.AutoMapping, "AutoMapping");

                if (!fullAccess && !sendAs)
                {
                    var unrecorded = Unrecorded(() => audit.LogMailboxPermission(
                        currentUser, ipAddress, $"Bulk{(isAdd ? "Add" : "Remove")}_NoPermissions",
                        row.Target, row.User, "None", false, ticketNumber,
                        errorDetail: "No permissions specified (FullAccess and SendAs are both false)"));
                    errors.Add($"{row.Target}/{row.User}: No permissions specified (FullAccess and SendAs are both false){unrecorded}");
                    entries.Add(new BulkOperationEntry
                    {
                        Target = row.Target,
                        User = row.User,
                        Permission = "None",
                        Status = "FAILED",
                        Message = "No permissions specified" + unrecorded
                    });
                    continue;
                }

                var permissions = new List<string>();
                if (fullAccess) permissions.Add("FullAccess");
                if (sendAs) permissions.Add("SendAs");
                var permType = string.Join("+", permissions);

                // A run that already holds a refusal refuses this row at its entry, in the run's words, before its target
                // is validated or anything is looked up for it.
                if (runRefusal is { } runRefused)
                {
                    var unrecorded = Unrecorded(() => audit.LogMailboxPermission(
                        currentUser, ipAddress, $"Bulk{(isAdd ? "Add" : "Remove")}_{permType}", row.Target, row.User, permType, false, ticketNumber,
                        errorDetail: runRefused.Recorded, extra: runRefused.Extra()));
                    errors.Add($"{row.Target}/{row.User}: {runRefused.Message}{unrecorded}");
                    entries.Add(new BulkOperationEntry
                    {
                        Target = row.Target,
                        User = row.User,
                        Permission = permType,
                        Status = "FAILED",
                        Message = runRefused.Message + unrecorded
                    });
                    continue;
                }

                // Validate target is not excluded. The servicing overload with an explicit module
                // id: the back-compat overload cannot service by construction, which is what made
                // a servicer's CSV row refuse while their single-target submit succeeded (pps-1).
                var targetValidation = await validator.ValidateTargetMailboxAsync(
                    row.Target, actingUser, ServicerModuleId);
                var servicedNote = targetValidation.ServicedNote;
                var validationError = targetValidation.Error;
                if (validationError is not null)
                {
                    var unrecorded = Unrecorded(() => audit.LogMailboxPermission(
                        currentUser, ipAddress, $"Bulk{(isAdd ? "Add" : "Remove")}_ExcludedTarget",
                        row.Target, row.User, permType, false, ticketNumber,
                        errorDetail: validationError));
                    errors.Add($"{row.Target}/{row.User}: {validationError}{unrecorded}");
                    entries.Add(new BulkOperationEntry
                    {
                        Target = row.Target,
                        User = row.User,
                        Permission = "Mailbox",
                        Status = "FAILED",
                        Message = validationError + unrecorded
                    });
                    continue;
                }

                if (isAdd)
                {
                    // aud-a43: the signed-in principal, never currentUser - the logon name is the record's actor only.
                    var selfGrantError = await validator.ValidateSelfGrantAsync(actingUser, accountRead, row.User, selfGrantRun);
                    if (selfGrantError is not null)
                    {
                        // The record carries the validator's own refusal: a check that could not be completed is not a self-grant (aud-a28y).
                        var unrecorded = Unrecorded(() => audit.LogMailboxPermission(
                            currentUser, ipAddress, $"BulkAdd{permType}_SelfGrantAttempt",
                            row.Target, row.User, permType, false, ticketNumber, autoMap,
                            errorDetail: selfGrantError));

                        errors.Add($"{row.Target}/{row.User}: {selfGrantError}{unrecorded}");
                        entries.Add(new BulkOperationEntry
                        {
                            Target = row.Target,
                            User = row.User,
                            Permission = "Mailbox",
                            Status = "FAILED",
                            Message = selfGrantError + unrecorded
                        });
                        continue;
                    }
                }

                var action = $"Bulk{(isAdd ? "Add" : "Remove")}_{permType}";

                // The module's permission is asked for this row, and where its mailbox lives decides which side it is
                // written on, as it does for a single change. A location that could not be read refuses the row with
                // nothing written and the next row still runs; a permission refused refuses this row and every later one.
                // What is asked is everything this row's writes are allowed on: the operator's permission, and - for a
                // protected mailbox - whether the operator may still service it, decided from the servicer entry as it
                // stands at each ask. The row's own last check says what refused it, if anything did.
                var authority = permission?.ForTarget(validator.ProtectionForRecheck(targetValidation, row.Target, ServicerModuleId));
                var recheck = new CommandRecheck(authority, _logger, "a CSV row");
                // One bounded ask, its typed answer kept: a check that timed out refuses the operator, and so the run.
                var rowPermission = new CsvRunPermission(authority, _logger);
                var route = await RouteCsvRowAsync(row.Target, targetValidation.Mailbox, rowPermission);
                var rowRefusal = rowPermission.Typed;
                if (rowRefusal is { OfTheTarget: false })
                    runRefusal = rowRefusal;
                if (route.Refusal is { } notRouted)
                {
                    var unrecorded = Unrecorded(() => audit.LogMailboxPermission(
                        currentUser, ipAddress, action, row.Target, row.User, permType, false, ticketNumber,
                        errorDetail: rowRefusal?.Recorded ?? notRouted,
                        extra: rowRefusal is { } refused
                            ? WithRefusal(ValidatedMailbox.WithWrittenIdentity(null, targetValidation.Mailbox), RefusedAtTheRecheck(refused))
                            : CsvRowRefusalExtra(ValidatedMailbox.WithWrittenIdentity(ProtectedPrincipalServicing.Extra(servicedNote), targetValidation.Mailbox), route.RefusedAt!)));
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

                PermissionResult result;
                if (route.OnPrem)
                {
                    // A mailbox that lives on-premises: the single on-premises change's own write, with what its Send As
                    // on a directory-synced mailbox needs for the Exchange Online side bound here, before anything is written.
                    // A well-known principal, or a removal typed as a SID, is no account: nothing is bound or looked up for it.
                    var namesNoAccount = NamesNoAccount(row.User, removal: !isAdd);
                    var sendAsExchangeOnline = sendAs && permission is not null && targetValidation.Mailbox?.Synced == true && !namesNoAccount
                        ? new SendAsOnPrem(await validator.BindGranteeOnBothSidesAsync(row.User), await validator.BindMailboxOnBothSidesAsync(row.Target, targetValidation.Mailbox))
                        : null;

                    // A change that is not bound on both sides is written on-premises alone, and still for the grantee's
                    // on-premises account, bound here from the forest: the name in the row is never handed to
                    // on-premises Exchange to resolve.
                    var onPremGrantee = GranteeIsBoundInTheForest(targetValidation.Mailbox, sendAs) && !namesNoAccount
                        ? await validator.BindGranteeInForestAsync(row.User)
                        : null;
                    step = PermissionChangeFailure.TheWrite;
                    result = isAdd
                        ? await AddMailboxPermissionsOnPremAsync(row.Target, targetValidation.Mailbox, row.User, fullAccess, sendAs, default, sendAsExchangeOnline, autoMap, onPremGrantee, recheck)
                        : await RemoveMailboxPermissionsOnPremAsync(row.Target, targetValidation.Mailbox, row.User, fullAccess, sendAs, default, sendAsExchangeOnline, onPremGrantee, recheck);
                    (runRefusal, servicedNote) = AfterTheRowsWrites(runRefusal, recheck, authority, result);
                    (written, writtenRights, writtenAction, step) = (result, permType, $"Bulk{(isAdd ? "Add" : "Remove")}_OnPrem_{permType}", PermissionChangeFailure.AfterTheWrite);
                    recorded = RecordOnPremChange(audit, _logger, BulkRowRecord, OnPremChangeActions.CsvRow(isAdd), currentUser, ipAddress, row.Target, row.User,
                        ticketNumber, isAdd, fullAccess, sendAs, autoMap, result, targetValidation.Mailbox, servicedNote);
                }
                else
                {
                    // aud-a2d: this ROW's validated mailbox, never row.Target - the row is written to the
                    // mailbox its own check resolved.
                    // A Send As row on a directory-synced mailbox is written on both sides, as a single change is: this
                    // row's grantee is bound to its on-premises account before anything of the row is written.
                    var sendAsOnPrem = sendAs && permission is not null && targetValidation.Mailbox?.Synced == true
                        ? new SendAsOnPrem(await validator.BindGranteeOnPremAsync(row.User), await validator.BindMailboxOnPremAsync(row.Target, targetValidation.Mailbox))
                        : null;
                    step = PermissionChangeFailure.TheWrite;
                    result = isAdd
                        ? await AddMailboxPermissionsAsync(row.Target, targetValidation.Mailbox, row.User, fullAccess, sendAs, autoMap, default, sendAsOnPrem, recheck)
                        : await RemoveMailboxPermissionsAsync(row.Target, targetValidation.Mailbox, row.User, fullAccess, sendAs, default, sendAsOnPrem, recheck);
                    (runRefusal, servicedNote) = AfterTheRowsWrites(runRefusal, recheck, authority, result);
                    (written, writtenRights, writtenAction, step) = (result, permType, action, PermissionChangeFailure.AfterTheWrite);

                    // Per row, because servicing is decided per row: a batch can mix serviced and
                    // ordinary targets. The note rides extra - a serviced row SUCCEEDS, and errorDetail
                    // is written as null on success, so the record of who permitted it would vanish.
                    // The identity written rides beside it; `target` stays the row as typed.
                    // In its own guard, as the single change's is: the row's writes are done, so a record the writer drops or
                    // that throws leaves the row's result standing and is said in the row's entry.
                    recorded = SelfGrantRefusalRecord.Recorded(() => audit.LogMailboxPermission(
                        currentUser, ipAddress, action, row.Target, row.User, permType,
                        result.Success, ticketNumber, isAdd && fullAccess ? autoMap : null,
                        errorDetail: result.Success ? null : result.Message,
                        extra: WithRefusal(WithWrittenGrantee(WithExchangeOnlineSendAsSide(ValidatedMailbox.WithWrittenIdentity(ProtectedPrincipalServicing.Extra(servicedNote), targetValidation.Mailbox), result), result, onPrem: false), result),
                        filedAs: PermissionChangeFailure.FiledAs(result)), _logger, row.Target, BulkRowRecord); // aud-a70 (14): a right whose outcome is unknown files the row Undetermined

                    // The on-premises side of a Send As row on a synced mailbox has a row of its own.
                    recorded &= SelfGrantRefusalRecord.Recorded(() => LogOnPremSendAsSide(audit, currentUser, ipAddress, $"Bulk{(isAdd ? "Add" : "Remove")}_OnPrem_SendAs", row.Target, row.User,
                        ticketNumber, result, targetValidation.Mailbox, ProtectedPrincipalServicing.Extra(servicedNote)), _logger, row.Target, BulkRowRecord);
                }
                oneSide = result.RefusedBeforeWrite is null ? WrittenOnOneSideBySid(row.User, !isAdd, sendAs, targetValidation.Mailbox, route.OnPrem) : null; // a Send As removal by SID on a synced mailbox: one side
                AfterACsvRowsWrite?.Invoke(); // a test's way into the catch for a step that fails once the write has returned
                var notRecorded = recorded ? "" : " " + SelfGrantRefusalRecord.AuditRowNotWritten;

                // Audit finding A24: the trustee and the mailbox owner are told. The applied rights rather than
                // result.Success so a partial row tells of the part that took (A23); less the rights Exchange answered as
                // changing nothing (sweep item 21). Recorded here and sent once per person after the loop.
                step = PermissionChangeFailure.TellingTheGrantee;
                digest.Record(RightsToTellPeopleOf(result.ChangedRights, result, isAdd), row.Target, row.Target, row.User,
                    trusteeNotified: WellKnown(row.User) is null); // a well-known principal is no person to tell: only the owner is

                // A Send As row that Exchange Online has and the on-premises side does not is still a failed row; its own
                // mails are owed all the same, and are sent after the loop with the digest.
                step = PermissionChangeFailure.TheFollowUp;
                halfApplied.Add((result, row.Target, row.User));
                step = PermissionChangeFailure.Finishing;

                // The row is counted once its entry is in the report, so a throw while the entry is made leaves it
                // uncounted for the catch below, which counts it then.
                if (result.Success)
                {
                    entries.Add(new BulkOperationEntry
                    {
                        Target = row.Target,
                        User = row.User,
                        Permission = permType,
                        Status = "SUCCESS",
                        Message = SayingAlso(result.WithMessage(BulkRowMessage(result, row.User, row.Target, isAdd)), oneSide).Message + notRecorded,
                        AuditRowNotWritten = !recorded, // named in the run's administrator mail, apart from the failed rows
                        StillAllowed = isAdd ? null : StillSendsAfterRemoval(result, row.User), // and so is a removal that leaves the grantee able to send
                        WrittenOnOneSide = oneSide, // and one made on one side by a SID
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
                        Message = SayingAlso(result, oneSide).Message + notRecorded,
                        // For the run's administrator mail: a row whose outcome is unknown, and each side of its Send As.
                        Unconfirmed = result.Unconfirmed,
                        SendAsSides = result.SendAsSides is { Count: > 0 } sides
                            ? string.Join("; ", sides.Select(side => (side with { Reason = null, Note = null }).Describe(isAdd)))
                            : null,
                    });
                    errors.Add($"{row.Target}/{row.User}: {SayingAlso(result, oneSide).Message}{notRecorded}");
                }
            }
            catch (Exception ex) when (written is not null)
            {
                // The write has returned, so its result is the row's: a throw after it changes nothing of what the row
                // says about the write - a row that was written stays a success, one that was refused or failed stays
                // that - and the entry adds the step that failed and whose notices the run's mails will lack.
                var later = PermissionChangeFailure.BulkRowLaterStep(step, ex, PermissionChangeFailure.InItsOwnWords(written, returned => // the row's own words come first
                        SayingAlso(returned.Success ? returned.WithMessage(BulkRowMessage(returned, row.User, row.Target, isAdd)) : returned, oneSide)), recorded,
                    people: PermissionChangeFailure.Owed(() => email.UserNotificationsEnabled && RightsToTellPeopleOf(written.ChangedRights, written, isAdd).Count > 0),
                    followUp: PermissionChangeFailure.Owed(() => HalfOwed(written) is not null),
                    (said, filedAs) => audit.LogMailboxPermission(currentUser, ipAddress, writtenAction + PermissionChangeFailure.LaterStepRecordSuffix,
                        row.Target, row.User, writtenRights, false, ticketNumber, errorDetail: said, filedAs: filedAs),
                    _logger, row.Target, grantee: WellKnown(row.User) is null); // a well-known principal is owed no notice of its own
                entries.Add(new BulkOperationEntry
                {
                    Target = row.Target,
                    User = row.User,
                    Permission = writtenRights,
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
                var unrecorded = Unrecorded(() => audit.LogMailboxPermission(
                    currentUser, ipAddress, $"Bulk{(isAdd ? "Add" : "Remove")}_Error",
                    row.Target, row.User, "Mailbox", false, ticketNumber,
                    errorDetail: thrown.Said, filedAs: thrown.FiledAs));
                entries.Add(new BulkOperationEntry
                {
                    Target = row.Target,
                    User = row.User,
                    Permission = "Mailbox",
                    Status = thrown.Status,
                    Message = thrown.Said + unrecorded,
                    Unconfirmed = thrown.Unconfirmed,
                });
                errors.Add($"{row.Target}/{row.User}: {thrown.Said}{unrecorded}");
            }
        }

        // Sweep item 21: after every row, one mail per trustee and one per owner. Never throws for a failed send.
        await digest.SendAsync(email, currentUser, isAdd, _logger);
        foreach (var (rowResult, target, user) in halfApplied)
            await NotifyHalfOwedAsync(email, rowResult, currentUser, ipAddress, target, user, isAdd, ticketNumber, _logger);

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
    /// What the rows of a change written on a mailbox that lives on-premises are filed under: Full Access, the
    /// on-premises side of Send As and, on a directory-synced mailbox, its Exchange Online side.
    /// </summary>
    internal readonly record struct OnPremChangeActions(string FullAccess, string OnPremSendAs, string ExchangeOnlineSendAs)
    {
        /// <summary>The single change's, as the page's on-premises handler has always filed them.</summary>
        public static OnPremChangeActions Single(bool isAdd)
        {
            var verb = isAdd ? "Add" : "Remove";
            return new($"OnPrem_{verb}FullAccess", $"OnPrem_{verb}SendAs", $"{verb}SendAs");
        }

        /// <summary>A CSV row's.</summary>
        public static OnPremChangeActions CsvRow(bool isAdd)
        {
            var verb = isAdd ? "Add" : "Remove";
            return new($"Bulk{verb}_OnPrem_FullAccess", $"Bulk{verb}_OnPrem_SendAs", $"Bulk{verb}_SendAs");
        }
    }

    /// <summary>
    /// The records of a change written on a mailbox that lives on-premises - the single change's and a CSV row's alike:
    /// one row per right, each with that right's own result, and for a Send As on a directory-synced mailbox one row per
    /// side. Each in its own guard - the writes are done, so a record that is dropped or throws leaves the change's
    /// result standing, and is logged against <paramref name="target"/> as a failed write of <paramref name="record"/>.
    /// False when any was not written.
    /// </summary>
    internal static bool RecordOnPremChange(AuditService audit, ILogger logger, string record, OnPremChangeActions actions, string performedBy,
        string ipAddress, string target, string user, string ticket, bool isAdd, bool fullAccess, bool sendAs, bool autoMap, PermissionResult result,
        ValidatedMailbox? mailbox, string? servicedNote)
    {
        var applied = result.AppliedRights ?? []; // never read from Detail: on a cloud grant that is the OWA link
        var recorded = true;

        // A right's own row names the account its command was written for, beside the grantee as typed - or, for a change
        // refused before anything was sent, the step that refused it.
        // A right Exchange answered as changing nothing says so on its row (NothingChangedAuditKey).
        Dictionary<string, object?>? Extra(string right)
        {
            var extra = WithRefusal(WithWrittenGrantee(ValidatedMailbox.WithWrittenIdentity(ProtectedPrincipalServicing.Extra(servicedNote), mailbox), result, onPrem: true), result);
            if (result.UnchangedRights?.Contains(right, StringComparer.OrdinalIgnoreCase) != true)
                return extra;
            return new Dictionary<string, object?>(extra ?? new Dictionary<string, object?>()) { [NothingChangedAuditKey] = true };
        }

        if (fullAccess)
        {
            var took = result.Success || applied.Contains("FullAccess");
            recorded &= SelfGrantRefusalRecord.Recorded(() => audit.LogMailboxPermission(
                performedBy, ipAddress, actions.FullAccess, target, user, "FullAccess", took, ticket,
                autoMapping: isAdd ? autoMap : null, errorDetail: took ? null : result.Message, extra: Extra("FullAccess"),
                filedAs: PermissionChangeFailure.FiledAs(result, "FullAccess")), logger, target, record);
        }

        if (sendAs && result.SendAsSides is not null)
        {
            // A Send As on a synced mailbox has a row for each side, each with that side's own result.
            recorded &= SelfGrantRefusalRecord.Recorded(() => LogOnPremSendAsSide(audit, performedBy, ipAddress, actions.OnPremSendAs,
                target, user, ticket, result, mailbox, ProtectedPrincipalServicing.Extra(servicedNote)), logger, target, record);
            recorded &= SelfGrantRefusalRecord.Recorded(() => LogExchangeOnlineSendAsSide(audit, performedBy, ipAddress, actions.ExchangeOnlineSendAs,
                target, user, ticket, result, mailbox, ProtectedPrincipalServicing.Extra(servicedNote)), logger, target, record);
        }
        else if (sendAs)
        {
            var took = result.Success || applied.Contains("SendAs");
            recorded &= SelfGrantRefusalRecord.Recorded(() => audit.LogMailboxPermission(
                performedBy, ipAddress, actions.OnPremSendAs, target, user, "SendAs", took, ticket,
                errorDetail: took ? null : result.Message, extra: Extra("SendAs"),
                filedAs: PermissionChangeFailure.FiledAs(result, "SendAs")), logger, target, record);
        }

        return recorded;
    }

    /// <summary>
    /// Sweep item 21. A successful bulk row's outcome when Exchange answered a right it applied as changing nothing: a row
    /// where nothing changed is said as no change, not as granted or removed, and a row where some rights changed says
    /// which did not. Otherwise the result's own message.
    /// </summary>
    internal static string BulkRowMessage(PermissionResult result, string user, string target, bool isAdd)
    {
        if (!result.Success || result.UnchangedRights is not { Count: > 0 } unchanged)
            return result.Message;

        // A Send As found as asked after its write returned an error is not one Exchange answered as nothing to change:
        // the result's own message says what is known of it - the state, the error, and that nothing shows whether this
        // change made it so - and the row adds nothing to that. Only the rights Exchange really answered so are said
        // "already in place" or "already absent".
        var found = result.SendAsSides?.FirstOrDefault(side => side.FoundAfterError);
        var answered = found is null ? unchanged : unchanged.Where(right => right != "SendAs").ToList();
        if (answered.Count == 0)
            return result.Message;

        // The result's message stands, with what Exchange answered added: where another right changed, and where the
        // Send As has more than one side to tell (a synced mailbox's message says each).
        var rights = string.Join(" and ", answered);
        if (result.ChangedRights.Count > 0 || result.SendAsSides is { Count: > 1 })
            return isAdd
                ? $"{result.Message} ({rights}: already in place, nothing changed.)"
                : $"{result.Message} ({rights}: already absent, nothing changed.)";

        // A removal that had nothing to remove and leaves an entry that still grants Send As says both: there was no
        // entry of the grantee's own to remove, and what still lets them send - never that they did not have the right.
        var left = isAdd || !answered.Contains("SendAs") ? null : result.SendAsSides?.FirstOrDefault(side => side.Settled && side.Inherited != SendAsInherited.None);
        var noChange = isAdd
            ? $"No change: {user} already had {rights} on {target} (Exchange reported nothing to grant)."
            : left is not null
            ? $"No change: {user} had no {rights} entry of their own on {target} to remove (Exchange reported nothing to remove). {StillSendsSaid(left, user)}"
            : $"No change: {user} did not have {rights} on {target} (Exchange reported nothing to remove).";
        return found is null
            ? noChange
            : $"{noChange} {MailboxPermissionOutcome.FoundAfterError("SendAs", user, target, found.Note ?? "")}";
    }

    /// <summary>
    /// What a settled removal side that leaves an allowing entry says of it, for a row and the run's administrators'
    /// mail: "Note: an inherited entry still grants Send As in Exchange Online, so jdoe can still send as this mailbox."
    /// </summary>
    internal static string StillSendsSaid(SendAsSide side, string user) =>
        $"Note: {LeftBehind(side)} {SendAsSide.In(side.Side)}, so {user} {(side.Inherited == SendAsInherited.StillGrants ? "can still" : "may still be able to")} send as this mailbox.";

    /// <summary>
    /// For a removal row that succeeded: what still lets the grantee send - each settled side that leaves an allowing
    /// entry, said by <see cref="StillSendsSaid"/> - or null when no side does. The run's administrators' mail names such a row.
    /// </summary>
    internal static string? StillSendsAfterRemoval(PermissionResult result, string user) =>
        result.SendAsSides?.Where(side => side.Settled && side.Inherited != SendAsInherited.None).Select(side => StillSendsSaid(side, user)).ToList() is { Count: > 0 } said
            ? string.Join(" ", said)
            : null;

    // ---- a mailbox that lives on-premises ------------------------------------------------------------------------

    /// <summary>
    /// What the Exchange Online half of a Send As on a synced mailbox that lives on-premises names, settled before
    /// anything is written: the recipient that stands for the mailbox there and the grantee's recipient, each by Exchange
    /// Online's own GUID for it.
    /// </summary>
    private sealed record ExchangeOnlineHalf(Guid Mailbox, Guid Grantee);

    /// <summary>
    /// Whether the grantee was bound to an on-premises account and Exchange Online answered that it holds no recipient
    /// for them: the Exchange Online side of their right is not needed. Only the binding's own determinate answer says
    /// so - a grantee Exchange Online could not be asked about is unbound, and refused.
    /// </summary>
    private static bool GranteeOnPremOnly(SendAsOnPrem sides) =>
        sides.Grantee.NotInExchangeOnline && !string.IsNullOrWhiteSpace(sides.Grantee.DirectoryObjectGuid);

    /// <summary>The Exchange Online side of a grantee Exchange Online does not hold: no entry there could name them.</summary>
    private static SendAsSide ExchangeOnlineNotNeeded(string user) => new(SendAsSide.ExchangeOnline, SendAsSideState.NotNeeded,
        $"{user} does not exist in Exchange Online, so nothing can send as this mailbox from there on their behalf");

    /// <summary>
    /// Both recipients of the Exchange Online half read back in Exchange Online before the first write: null when each
    /// answers as the one the change was checked for, otherwise the refusal - and nothing is written on either side. A
    /// connection the pool cannot give leaves as its own throw, which the caller's mark reads as a write never sent.
    /// </summary>
    private Task<string?> ExchangeOnlineHalfRefusalAsync(string target, string user, ValidatedMailbox mailbox, ExchangeOnlineHalf half,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return RunPooledQueryAsync<string?>((ps, tracker) =>
        {
            try
            {
                BindCloudObject(ps, tracker, target, half.Mailbox, mailbox);
                BindGrantee(ps, tracker, user, half.Grantee);
                return null;
            }
            catch (RecipientNoLongerBound ex)
            {
                return ex.Message;
            }
            catch (Exception ex)
            {
                return SendAsExchangeOnlineNotReady(target, Reason(ex));
            }
        }, allowRetry: true, cancellationToken: cancellationToken);
    }

    /// <summary>
    /// Writes and reads back the Send As entry in Exchange Online on the recipient that stands for a synced mailbox
    /// living on-premises, once its on-premises side is settled. Never throws: every way it can go is a
    /// <see cref="SendAsSide"/>.
    /// </summary>
    /// <remarks>
    /// Both recipients are read back by their own GUIDs immediately before the write, as before the first side; the
    /// write and every read name them by those GUIDs. The on-premises half is never rolled back.
    /// </remarks>
    /// <param name="firstWrite">
    /// Given only when this write is the change's first - nothing was sent on-premises before it: the operator's cancel,
    /// looked at where every first write looks at it, by the pool's wait for a connection and, the connection held and
    /// the reads done, immediately before the write command. A cancel there is thrown, not made a side: nothing was sent.
    /// </param>
    /// <param name="submission">The change's mark, set immediately before the write command when this write is its first.</param>
    private async Task<SendAsSide> ExchangeOnlineSendAsAsync(bool grant, string target, string user, ValidatedMailbox mailbox,
        ExchangeOnlineHalf half, CommandRecheck recheck, CancellationToken firstWrite = default, PermissionWriteSubmission? submission = null)
    {
        static SendAsSide NotAttempted(string reason) => new(SendAsSide.ExchangeOnline, SendAsSideState.NotAttempted, reason);
        const string write = "the Exchange Online write";

        // Asked before the connection is borrowed, so an operator who no longer holds the change has nothing read on
        // their behalf, and again immediately before the write command.
        if (await recheck.AskAsync() is not null)
            return NotAttempted(RefusedBefore(recheck.Refusal!, write));

        var pause = ReadBackPause;
        var sent = false;

        // The recipient and the grantee the write command names, kept from the moment it is sent: a side whose call
        // throws after that is still the side of a command that named them.
        string? sentTo = null, sentFor = null;
        try
        {
            return await RunPooledQueryAsync((ps, tracker) =>
            {
                string identity, trustee;
                try
                {
                    identity = BindCloudObject(ps, tracker, target, half.Mailbox, mailbox);
                    trustee = BindGrantee(ps, tracker, user, half.Grantee);
                }
                catch (RecipientNoLongerBound ex)
                {
                    return NotAttempted(ex.Problem);
                }
                catch (Exception ex)
                {
                    return NotAttempted($"Exchange Online could not be asked for the recipients the right is written for: {Reason(ex)}");
                }

                var notes = new List<string>();
                firstWrite.ThrowIfCancellationRequested(); // a cancel made during the reads above, when nothing has been sent yet
                if (RefusedAtTheWrite(recheck, write) is { } refused)
                    return NotAttempted(refused);
                firstWrite.ThrowIfCancellationRequested(); // a cancel made while the ask above was answered: still nothing sent
                submission?.Submitting();
                (sent, sentTo, sentFor) = (true, identity, trustee);
                var written = ConfirmSendAsInExchangeOnline(ps, tracker, identity, trustee, pause, notes, "", granted: grant, TryRight(ps, tracker, "SendAs", own =>
                {
                    ps.AddCommand(grant ? "Add-RecipientPermission" : "Remove-RecipientPermission")
                      .AddParameter("Identity", identity)
                      .AddParameter("Trustee", trustee)
                      .AddParameter("AccessRights", "SendAs")
                      .AddParameter("Confirm", false);
                    Invoke(ps, own);
                }, readBackDecides: true));
                return ExchangeOnlineSide(written, notes.FirstOrDefault()) with { DirectoryObject = identity, Grantee = trustee };
            }, cancellationToken: firstWrite);
        }
        catch (Exception ex) when (!(!sent && firstWrite.IsCancellationRequested && IsCancellation(ex)))
        {
            _logger.LogWarning(ex, "The Exchange Online half of a Send As on an on-premises mailbox could not be completed");
            return sent
                ? new SendAsSide(SendAsSide.ExchangeOnline, SendAsSideState.Unknown, $"the Exchange Online write was sent and its outcome was not returned: {Reason(ex)}") { DirectoryObject = sentTo, Grantee = sentFor }
                : NotAttempted($"Exchange Online could not be reached: {Reason(ex)}");
        }
    }

    /// <summary>
    /// The Exchange Online half of a Send As on a synced mailbox that lives on-premises, once on-premises Exchange has
    /// answered, and the change's result over both sides: the right is applied only when the on-premises side is settled
    /// and Exchange Online confirmed it or had nothing to change. Anything else fails the right, naming the side written
    /// and the side not.
    /// </summary>
    /// <remarks>
    /// When the on-premises half is not settled the Exchange Online half is not attempted. The operator's cancel is not
    /// looked at here - a change whose first write was sent runs on.
    /// </remarks>
    /// <param name="firstWrite">As on <see cref="ExchangeOnlineSendAsAsync"/>: given only when nothing was sent on-premises first.</param>
    /// <param name="submission">As on <see cref="ExchangeOnlineSendAsAsync"/>.</param>
    private async Task<PermissionResult> WithExchangeOnlineSendAsAsync(bool grant, string targetMailbox, string user, ValidatedMailbox mailbox,
        List<RightOutcome> outcomes, SendAsOnPrem sides, ExchangeOnlineHalf? half, SendAsSide onPremSide, CommandRecheck recheck,
        CancellationToken firstWrite = default, PermissionWriteSubmission? submission = null)
    {
        // No Exchange Online half: the grantee does not exist there, so that side is not needed whatever became of the
        // on-premises one, and Exchange Online is not called.
        var cloudSide = half is null ? ExchangeOnlineNotNeeded(user)
            : onPremSide.Settled ? await ExchangeOnlineSendAsAsync(grant, targetMailbox, user, mailbox, half, recheck, firstWrite, submission)
            : NotAttemptedAfter(onPremSide, SendAsSide.ExchangeOnline);

        _operationTrace?.Step(grant ? "SendAsGrantExchangeOnline" : "SendAsRevokeExchangeOnline", cloudSide.Settled ? "Success" : "Warning",
            backend: "ExchangeOnline", command: grant ? "Add-RecipientPermission" : "Remove-RecipientPermission", target: half?.Mailbox.ToString("D") ?? mailbox.Identity,
            details: new Dictionary<string, object?> { ["state"] = cloudSide.State.ToString() });

        outcomes.Add(onPremSide.Settled ? SecondSideOutcome(grant, user, onPremSide, cloudSide) : FirstSideOutcome(onPremSide, cloudSide));
        return OverBothSides(grant, targetMailbox, user, outcomes, [onPremSide, cloudSide], onPrem: true);
    }

    /// <summary>
    /// The refusal for Full Access, in a change bound on both sides, for a grantee with no on-premises account. Full
    /// Access lives in the mailbox, on-premises, where only an on-premises account can hold it - and none was bound, so
    /// the command would name the grantee as typed and on-premises Exchange would decide who that is. Nothing is
    /// written on either side, Send As included.
    /// </summary>
    internal static string FullAccessNeedsAnOnPremAccount(string target, string user) =>
        OnPremGranteeNotBound(target, "Full Access", $"'{user}' has none (Exchange Online reports it as not directory-synced)")
        + " Send As can be changed on its own for such a grantee: it is written in Exchange Online only.";

    /// <summary>
    /// Whether an on-premises change has its grantee bound in the forest
    /// (<see cref="PermissionValidator.BindGranteeInForestAsync"/>): every one but a Send As on a mailbox Exchange Online
    /// did not answer is not synced, whose grantee is bound on both sides. Either way no on-premises command names
    /// the grantee as typed.
    /// </summary>
    internal static bool GranteeIsBoundInTheForest(ValidatedMailbox? mailbox, bool sendAs) =>
        mailbox is not null && !(sendAs && mailbox.Synced != false);

    /// <summary>
    /// Whether an on-premises change names an entry no account is bound for, on either side: a well-known principal
    /// (<see cref="ExchangeServiceBase.WellKnown"/>), or a removal typed as an entry's SID
    /// (<see cref="ExchangeServiceBase.TypedSid"/>). The page and the CSV loop bind and look up nothing for it.
    /// </summary>
    internal static bool NamesNoAccount(string? user, bool removal) =>
        WellKnown(user) is not null || (removal && TypedSid(user) is not null);

    /// <summary>
    /// What a Send As removal typed as an entry's SID on a directory-synced mailbox says beside its outcome, in its banner,
    /// its CSV row and the administrators' mail: it is made on the side the mailbox lives on alone, an entry for that SID
    /// on the other side is not touched, and how one there is removed. Null for every other change.
    /// </summary>
    internal static string? WrittenOnOneSideBySid(string? user, bool removal, bool sendAs, ValidatedMailbox? mailbox, bool livesOnPrem) =>
        removal && sendAs && mailbox?.Synced == true && WellKnown(user) is null && TypedSid(user) is { } sid
            ? livesOnPrem
                ? $"A Send As removal typed as a SID is made on-premises alone: an entry for {sid} in Exchange Online is not touched - remove one there with Remove-RecipientPermission, or here by the holder's name if a directory still finds it."
                : $"A Send As removal typed as a SID is made in Exchange Online alone: an entry for {sid} on-premises is not touched - remove one there with Remove-ADPermission on the mailbox's account, or here by the holder's name if a directory still finds it."
            : null;

    /// <summary><paramref name="result"/> saying <paramref name="note"/> after its own message, when there is one and something was sent.</summary>
    internal static PermissionResult SayingAlso(PermissionResult result, string? note) =>
        note is null || result.RefusedBeforeWrite is not null ? result : result.WithMessage($"{result.Message.TrimEnd().TrimEnd('.')}. {note}");

    /// <summary>
    /// The refusal of a Send As grant to a well-known principal on a mailbox Exchange Online reports as directory-synced,
    /// whose Send As is written on both sides: Exchange Online holds no recipient for such a principal. Nothing is written.
    /// </summary>
    internal static string WellKnownSendAsNotOnBothSides(string target, ExchangeServiceBase.WellKnownPrincipal principal) =>
        $"Refused: '{principal.Name}' is a well-known principal, which Exchange Online holds no recipient for, and Send As on "
        + $"'{target}' is written in Exchange Online as well as on-premises. {NothingWritten}";

    /// <summary>The rights of a change as a refusal names them.</summary>
    private static string RightsSaid(bool fullAccess, bool sendAs) =>
        fullAccess && sendAs ? "Full Access and Send As" : sendAs ? "Send As" : "Full Access";

    /// <summary>The right when the side written first is not settled: failed, or unknown, with that side's reason, and the other side never written.</summary>
    private static RightOutcome FirstSideOutcome(SendAsSide first, SendAsSide second)
    {
        var said = $"{(first.Reason ?? "no reason was given").Trim().TrimEnd('.')}. Nothing was written {SendAsSide.In(second.Side)}";
        return first.State == SendAsSideState.Unknown ? RightOutcome.Unanswered("SendAs", said) : RightOutcome.Failed("SendAs", said);
    }

    /// <summary>The right when its one side is the change's only one: as that side came out, with its reason.</summary>
    private static RightOutcome OnlySideOutcome(SendAsSide side) => side.State switch
    {
        SendAsSideState.Confirmed => RightOutcome.Ok("SendAs"),
        SendAsSideState.Unchanged => RightOutcome.Ok("SendAs", unchanged: true),
        SendAsSideState.Unknown => RightOutcome.Unanswered("SendAs", side.Reason ?? "no reason was given"),
        SendAsSideState.NotConfirmed => RightOutcome.Failed("SendAs", side.Reason ?? "no reason was given") with { AcceptedNotConfirmed = true },
        _ => RightOutcome.Failed("SendAs", side.Reason ?? "no reason was given"),
    };

    /// <summary>
    /// What a Send As on a synced mailbox that lives on-premises runs with, or null for any other change: the two
    /// accounts on-premises and the two recipients in Exchange Online - none there for a grantee Exchange Online does not
    /// hold (<see cref="GranteeOnPremOnly"/>). Asked only once <see cref="SendAsRefusal"/> passed.
    /// </summary>
    private static (OnPremHalf OnPrem, ExchangeOnlineHalf? Cloud)? BothSidesOf(ValidatedMailbox mailbox, bool sendAs, SendAsOnPrem? sides) =>
        sendAs && mailbox.Synced == true && sides is not null
            ? (new OnPremHalf(MailboxAccount(mailbox, sides)!, sides.Grantee.DirectoryObjectGuid, null),
               GranteeOnPremOnly(sides) ? null : new ExchangeOnlineHalf(sides.MailboxAccount!.ExchangeRecipient!.Value, sides.Grantee.ExchangeRecipient!.Value))
            : null;

    // One pipeline, parameters only, as every on-premises command here. The operator's auto-mapping choice is passed
    // as Exchange Online's grant passes it: on-premises Add-MailboxPermission takes the same parameter.
    internal const string OnPremFullAccessGrantScript =
        "param($Identity, $User, $AutoMapping) Add-MailboxPermission -Identity $Identity -User $User -AccessRights FullAccess -AutoMapping $AutoMapping -Confirm:$false -ErrorAction Stop";

    /// <summary>
    /// The on-premises grant, bound to the validated mailbox's GUID (aud-a2d). Null refuses before a
    /// credential is requested.
    /// </summary>
    /// <remarks>
    /// Send As goes through <c>Add-ADPermission</c>, whose <c>-Identity</c> Microsoft documents as a
    /// DN or a unique name only - not a GUID. So the GUID is resolved by <c>Get-Mailbox</c> (a
    /// mailbox identity, which a GUID is) and the mailbox object is piped in, binding the
    /// permission to that object rather than to any string. One pipeline, so the remote endpoint's
    /// restricted language mode can still run it - the same shape <c>OnPremRecipientExists</c>
    /// uses. That the pipeline binds there is an assumption recorded in aud-a2d.
    /// A mailbox Exchange Online reports as directory-synced has a second side: its Send As is written on its
    /// on-premises account by objectGUID and read back, as the on-premises half of a cloud mailbox's is, and then on
    /// the recipient that stands for it in Exchange Online. Both recipients are read back in Exchange Online before
    /// the first on-premises command, so a change whose second side could not be written starts nothing.
    /// </remarks>
    /// <param name="cancellationToken">
    /// kd-59. The page's activity token, for every step before the first command is sent: the credential fetch (kd-37's seam)
    /// and, since kd-58 A6 (E7), the wait for one of the on-premises server's two slots, a look before the session's runspace
    /// opens and once it has, each connect attempt and the pause between attempts, and a last look immediately before the
    /// mark. A cancel at any of them leaves, as every throw before the mark does, as a
    /// <see cref="PermissionWriteNotSubmittedException"/> - nothing was sent - with the cancellation as its cause; a session
    /// already opened is still removed. Nothing after the mark takes it: once a command is sent the write runs on.
    /// </param>
    /// <param name="exchangeOnline">
    /// What a Send As on a directory-synced mailbox needs for its Exchange Online half (<see cref="SendAsOnPrem"/>, its
    /// mailbox bound by <see cref="PermissionValidator.BindMailboxOnBothSidesAsync"/>). Read only when
    /// <paramref name="sendAs"/> is asked for a mailbox Exchange Online reports as synced; such a change given none is
    /// refused before anything is written. A mailbox that is not synced has one side and is written as before.
    /// </param>
    /// <param name="autoMapping">Whether Outlook opens the mailbox for the grantee by itself; Exchange's own default when not said.</param>
    /// <param name="onPremGrantee">
    /// The grantee's on-premises account as <see cref="PermissionValidator.BindGranteeInForestAsync"/> bound it. Read for
    /// every change but a Send As bound on both sides (<see cref="GranteeIsBoundInTheForest"/>): each command names that
    /// account, and such a change given none, or one that bound nothing, is refused before anything is sent.
    /// </param>
    /// <param name="authority">
    /// Everything the change was allowed on, asked once more on the session's thread once the session is open,
    /// immediately before the first command, and again immediately before each later write - Send As after Full Access,
    /// and the Exchange Online side of a Send As on a synced mailbox. A refusal before the first sends nothing and is the
    /// change's refusal (<see cref="PermissionResult.RecheckRefusal"/>); one before a later write leaves what was written
    /// standing, said, and sends nothing more. None handed over refuses.
    /// </param>
    public Task<PermissionResult> AddMailboxPermissionsOnPremAsync(string targetMailbox, ValidatedMailbox? mailbox, string user, bool fullAccess, bool sendAs,
        CancellationToken cancellationToken = default, SendAsOnPrem? exchangeOnline = null, bool autoMapping = true, OnPremGrantee? onPremGrantee = null,
        WriteAuthority? authority = null) =>
        AddMailboxPermissionsOnPremAsync(targetMailbox, mailbox, user, fullAccess, sendAs, cancellationToken, exchangeOnline, autoMapping, onPremGrantee,
            new CommandRecheck(authority, _logger, "an on-premises mailbox permission write"));

    /// <summary>The on-premises grant, asking <paramref name="recheck"/> before each write, as the Exchange Online grant's.</summary>
    private async Task<PermissionResult> AddMailboxPermissionsOnPremAsync(string targetMailbox, ValidatedMailbox? mailbox, string user, bool fullAccess, bool sendAs,
        CancellationToken cancellationToken, SendAsOnPrem? exchangeOnline, bool autoMapping, OnPremGrantee? onPremGrantee, CommandRecheck recheck)
    {
        if (mailbox is null)
            return PermissionResult.Fail(ValidatedMailbox.Refusal(targetMailbox));
        var wellKnown = WellKnown(user); // no account: named as it is, on-premises alone, and nothing is bound for it
        if (sendAs && wellKnown is not null && mailbox.Synced != false) // one-sided only where the mailbox is known not to be synced
        {
            return RefusedAt(IdentityBindingRefusalStep, mailbox.Synced is null
                ? SendAsSyncStateUnknown(targetMailbox, livesOnPrem: true)
                : WellKnownSendAsNotOnBothSides(targetMailbox, wellKnown));
        }
        if (sendAs && wellKnown is null && SendAsRefusal(targetMailbox, mailbox, user, exchangeOnline, livesOnPrem: true) is { } refusal)
            return RefusedAt(IdentityBindingRefusalStep, refusal);

        // aud-a76: the credentials, the throttle, the runspace, the connect and the session read come before the mark, so a
        // throw from any of them leaves as a PermissionWriteNotSubmittedException: nothing was sent. Each right's own
        // failure is a result (TryRightOnPrem), as before. kd-58 A6 (E7): and each of them takes the operator's cancel.
        var submission = new PermissionWriteSubmission();

        // A synced mailbox: the Exchange Online half's two recipients are read back first, before the mark as well.
        var both = wellKnown is null ? BothSidesOf(mailbox, sendAs, exchangeOnline) : null;
        if (fullAccess && both is { OnPrem.GranteeAccount: null })
            return RefusedAt(IdentityBindingRefusalStep, FullAccessNeedsAnOnPremAccount(targetMailbox, user));

        // A change that is not bound on both sides binds nothing in Exchange Online, and still names an account bound
        // for it in the forest (or a well-known principal by its own name): one with none is refused here, before a
        // credential is asked for.
        string? boundInTheForest = null;
        if (both is null)
        {
            (boundInTheForest, var unbound) = OnPremGranteeIdentity(targetMailbox, user, RightsSaid(fullAccess, sendAs), onPremGrantee, removal: false);
            if (unbound is not null)
                return RefusedAt(IdentityBindingRefusalStep, unbound);
        }
        if (both is { Cloud: { } checkedFirst }
            && await submission.TrackAsync(() => ExchangeOnlineHalfRefusalAsync(targetMailbox, user, mailbox, checkedFirst, cancellationToken)) is { } notReady)
        {
            return RefusedAt(IdentityBindingRefusalStep, notReady);
        }

        // Send As alone, for a grantee with no on-premises account: no on-premises entry can name them, so no session is
        // opened, and the Exchange Online write is the change's first - it takes the operator's cancel as a first write does.
        if (both is { OnPrem.GranteeAccount: null } cloudOnly && !fullAccess)
        {
            var only = await submission.TrackAsync(() => WithExchangeOnlineSendAsAsync(grant: true, targetMailbox, user, mailbox, [], exchangeOnline!,
                cloudOnly.Cloud, OnPremNotNeeded(user), recheck, cancellationToken, submission));
            return RefusedFirstIf(only, recheck, submission); // the change's first write: a refusal before it is the change's
        }

        var creds = await submission.TrackAsync(() => GetModuleCredentialsAsync("on-prem mailbox permission operation", cancellationToken)); // kd-59
        if (creds is null)
            return OnPremWriteCredentialRefused();

        // Every on-premises command of the change names the grantee by the account bound for it - bound on both sides
        // when the change is a Send As on a synced mailbox, so one change is never for two, and in the forest otherwise.
        // A change whose grantee has no such account was refused above: no command names the grantee as typed.
        var grantee = both is { } bound ? bound.OnPrem.GranteeAccount! : boundInTheForest!;
        var pause = ReadBackPause;
        SendAsSide? onPremSide = null;
        List<RightOutcome>? written = null;

        var onPremises = await submission.TrackAsync(() => ThrottledAsync(async () => await Task.Run(() =>
        {
            using var runspace = OpenOnPremRunspace(cancellationToken); // kd-58 E7: a look before the open and once it has opened
            using var ps = PowerShell.Create();
            ps.Runspace = runspace;

            try
            {
                ConnectOnPrem(ps, creds.Value.username, creds.Value.password, creds.Value.domain, cancellationToken: cancellationToken); // kd-58 E7: before each attempt and through each pause
                var session = ps.Runspace.SessionStateProxy.GetVariable("onpremSession");
                // Send As alone on a synced mailbox reads the account's entries before its write: the check before those
                // reads is a check, and claims no write - the claim is made at the Send As command (SendAsRefused).
                var readsFirst = sendAs && !fullAccess && both is not null;
                cancellationToken.ThrowIfCancellationRequested(); // kd-58 E7: the last look, immediately before the mark
                if ((readsFirst ? CheckBeforeTheReads(recheck) : RefusalAtTheCommand(recheck)) is not null)
                    return RefusedAtTheRecheck(recheck.Refusal!); // the session open, nothing sent on it
                cancellationToken.ThrowIfCancellationRequested(); // a cancel made while the ask above was answered: still nothing sent
                if (!readsFirst)
                    submission.Submitting(); // aud-a76: the first Invoke-Command is sent below

                var outcomes = new List<RightOutcome>();

                if (fullAccess)
                {
                    outcomes.Add(TryRightOnPrem(ps, "FullAccess", sent =>
                    {
                        ps.AddCommand("Invoke-Command")
                          .AddParameter("Session", session)
                          .AddParameter("ScriptBlock", ScriptBlock.Create(OnPremFullAccessGrantScript))
                          .AddParameter("ArgumentList", new object[] { mailbox.Identity, grantee, autoMapping });
                        Invoke(ps, sent);
                    }));
                }

                // Send As is a write of its own: everything the change was allowed on is asked again immediately before it.
                // A refusal after Full Access leaves Full Access standing; one before the change's first write is the change's.
                string? SendAsRefused() => RefusedAtTheReadFirstWrite(recheck, "the on-premises write", submission, cancellationToken);
                if (sendAs && both is { } sides)
                {
                    onPremSide = sides.OnPrem.GranteeAccount is null
                        ? OnPremNotNeeded(user)
                        : GrantSendAsOnPrem(ps, session, sides.OnPrem.MailboxAccount, sides.OnPrem.GranteeAccount, pause, SendAsRefused) with { DirectoryObject = sides.OnPrem.MailboxAccount, Grantee = sides.OnPrem.GranteeAccount };
                    if (outcomes.Count == 0 && recheck.Refusal is { } refusedFirst)
                        return RefusedAtTheRecheck(refusedFirst);
                }
                else if (sendAs && fullAccess && RefusalAtTheCommand(recheck) is not null)
                {
                    outcomes.Add(RefusedBeforeItsWrite("SendAs", recheck.Refusal!));
                }
                else if (sendAs)
                {
                    outcomes.Add(TryRightOnPrem(ps, "SendAs", sent =>
                    {
                        var script = ScriptBlock.Create("param($Identity, $Trustee) Get-Mailbox -Identity $Identity -ErrorAction Stop | Add-ADPermission -User $Trustee -ExtendedRights 'Send As' -Confirm:$false -ErrorAction Stop");
                        ps.AddCommand("Invoke-Command")
                          .AddParameter("Session", session)
                          .AddParameter("ScriptBlock", script)
                          .AddParameter("ArgumentList", new object[] { mailbox.Identity, grantee });
                        Invoke(ps, sent);
                    }));
                }

                written = outcomes;
                return MailboxPermissionOutcome.ForGrant(targetMailbox, user, outcomes, onPrem: true);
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

        var named = wellKnown is null && NamedOnPremises(written, onPremSide); // a well-known principal is no directory object to record
        // When on-premises sent nothing (its entry was already as asked), the Exchange Online write is the change's first,
        // and takes the operator's cancel as a first write does.
        return NamingTheGranteeWritten(both is { } second && written is not null && onPremSide is not null
            ? await submission.TrackAsync(() => WithExchangeOnlineSendAsAsync(grant: true, targetMailbox, user, mailbox, written, exchangeOnline!, second.Cloud, onPremSide, recheck,
                submission.Submitted ? default : cancellationToken, submission))
            : onPremises, named, grantee);
    }

    /// <summary>The on-premises revoke; bound exactly as <see cref="AddMailboxPermissionsOnPremAsync"/>, its token too (kd-59, kd-58 A6), and its Exchange Online half.</summary>
    /// <param name="onPremGrantee">
    /// As on <see cref="AddMailboxPermissionsOnPremAsync"/>: the account the removal's commands name. A removal typed as
    /// a SID needs none: it names that entry exactly, on-premises alone (<see cref="ExchangeServiceBase.TypedSid"/>).
    /// </param>
    /// <param name="authority">As on the grant: asked once more immediately before the first command, and before each later write.</param>
    public Task<PermissionResult> RemoveMailboxPermissionsOnPremAsync(string targetMailbox, ValidatedMailbox? mailbox, string user, bool fullAccess, bool sendAs,
        CancellationToken cancellationToken = default, SendAsOnPrem? exchangeOnline = null, OnPremGrantee? onPremGrantee = null,
        WriteAuthority? authority = null) =>
        RemoveMailboxPermissionsOnPremAsync(targetMailbox, mailbox, user, fullAccess, sendAs, cancellationToken, exchangeOnline, onPremGrantee,
            new CommandRecheck(authority, _logger, "an on-premises mailbox permission write"));

    /// <summary>The on-premises removal, asking <paramref name="recheck"/> before each write, as the grant's.</summary>
    private async Task<PermissionResult> RemoveMailboxPermissionsOnPremAsync(string targetMailbox, ValidatedMailbox? mailbox, string user, bool fullAccess, bool sendAs,
        CancellationToken cancellationToken, SendAsOnPrem? exchangeOnline, OnPremGrantee? onPremGrantee, CommandRecheck recheck)
    {
        if (mailbox is null)
            return PermissionResult.Fail(ValidatedMailbox.Refusal(targetMailbox));

        // A removal typed as a SID names one entry exactly, on the mailbox's own account, and so does one of a well-known
        // principal by its own name: nothing is bound for either, on either side, and nothing is asked of Exchange Online.
        var wellKnown = WellKnown(user);
        var entry = wellKnown?.Name ?? TypedSid(user);
        if (entry is null && sendAs && SendAsRefusal(targetMailbox, mailbox, user, exchangeOnline, livesOnPrem: true) is { } refusal)
            return RefusedAt(IdentityBindingRefusalStep, refusal);

        // aud-a76: marked as AddMailboxPermissionsOnPremAsync is; kd-58 A6 (E7): and takes the cancel as it does.
        var submission = new PermissionWriteSubmission();

        // As the grant: a synced mailbox's Exchange Online recipients are read back before anything is written.
        var both = entry is null ? BothSidesOf(mailbox, sendAs, exchangeOnline) : null;
        if (fullAccess && both is { OnPrem.GranteeAccount: null })
            return RefusedAt(IdentityBindingRefusalStep, FullAccessNeedsAnOnPremAccount(targetMailbox, user));

        // As the grant: a removal that is not bound on both sides names an account bound in the forest, or is refused.
        string? boundInTheForest = null;
        if (both is null)
        {
            (boundInTheForest, var unbound) = OnPremGranteeIdentity(targetMailbox, user, RightsSaid(fullAccess, sendAs), onPremGrantee, removal: true);
            if (unbound is not null)
                return RefusedAt(IdentityBindingRefusalStep, unbound);
        }
        if (both is { Cloud: { } checkedFirst }
            && await submission.TrackAsync(() => ExchangeOnlineHalfRefusalAsync(targetMailbox, user, mailbox, checkedFirst, cancellationToken)) is { } notReady)
        {
            return RefusedAt(IdentityBindingRefusalStep, notReady);
        }

        if (both is { OnPrem.GranteeAccount: null } cloudOnly && !fullAccess)
        {
            var only = await submission.TrackAsync(() => WithExchangeOnlineSendAsAsync(grant: false, targetMailbox, user, mailbox, [], exchangeOnline!,
                cloudOnly.Cloud, OnPremNotNeeded(user), recheck, cancellationToken, submission)); // as the grant: the change's first write
            return RefusedFirstIf(only, recheck, submission);
        }

        var creds = await submission.TrackAsync(() => GetModuleCredentialsAsync("on-prem mailbox permission operation", cancellationToken)); // kd-59
        if (creds is null)
            return OnPremWriteCredentialRefused();

        var grantee = both is { } bound ? bound.OnPrem.GranteeAccount! : boundInTheForest!; // as the grant: the account bound for the change - or the SID typed for the entry - never the name typed
        var pause = ReadBackPause;
        SendAsSide? onPremSide = null;
        List<RightOutcome>? written = null;

        var onPremises = await submission.TrackAsync(() => ThrottledAsync(async () => await Task.Run(() =>
        {
            using var runspace = OpenOnPremRunspace(cancellationToken); // kd-58 E7: a look before the open and once it has opened
            using var ps = PowerShell.Create();
            ps.Runspace = runspace;

            try
            {
                ConnectOnPrem(ps, creds.Value.username, creds.Value.password, creds.Value.domain, cancellationToken: cancellationToken); // kd-58 E7: before each attempt and through each pause
                var session = ps.Runspace.SessionStateProxy.GetVariable("onpremSession");
                // As the grant's: a Send As removal alone that reads the entries first claims no write before those reads.
                var readsFirst = sendAs && !fullAccess && (both is not null || wellKnown is not null);
                cancellationToken.ThrowIfCancellationRequested(); // kd-58 E7: the last look, immediately before the mark
                if ((readsFirst ? CheckBeforeTheReads(recheck) : RefusalAtTheCommand(recheck)) is not null)
                    return RefusedAtTheRecheck(recheck.Refusal!); // the session open, nothing sent on it
                cancellationToken.ThrowIfCancellationRequested(); // a cancel made while the ask above was answered: still nothing sent
                if (!readsFirst)
                    submission.Submitting(); // aud-a76: the first Invoke-Command is sent below

                var outcomes = new List<RightOutcome>();

                if (fullAccess)
                {
                    outcomes.Add(TryRightOnPrem(ps, "FullAccess", sent =>
                    {
                        var script = ScriptBlock.Create("param($Identity, $User) Remove-MailboxPermission -Identity $Identity -User $User -AccessRights FullAccess -Confirm:$false -ErrorAction Stop");
                        ps.AddCommand("Invoke-Command")
                          .AddParameter("Session", session)
                          .AddParameter("ScriptBlock", script)
                          .AddParameter("ArgumentList", new object[] { mailbox.Identity, grantee });
                        Invoke(ps, sent);
                    }));
                }

                // As the grant's: everything the change was allowed on is asked again immediately before the Send As write.
                string? SendAsRefused() => RefusedAtTheReadFirstWrite(recheck, "the on-premises write", submission, cancellationToken);
                if (sendAs && both is { } sides)
                {
                    onPremSide = sides.OnPrem.GranteeAccount is null
                        ? OnPremNotNeeded(user)
                        : RevokeSendAsOnPrem(ps, session, sides.OnPrem.MailboxAccount, sides.OnPrem.GranteeAccount, pause, SendAsRefused) with { DirectoryObject = sides.OnPrem.MailboxAccount, Grantee = sides.OnPrem.GranteeAccount };
                    if (outcomes.Count == 0 && recheck.Refusal is { } refusedFirst)
                        return RefusedAtTheRecheck(refusedFirst);
                }
                else if (sendAs && wellKnown is not null)
                {
                    // Read first and back, as a synced mailbox's side is: an entry the mailbox inherits for the principal
                    // outlives the removal, and is said; a removal the read-back does not bear out is not called removed.
                    onPremSide = RevokeSendAsOnPrem(ps, session, mailbox.Identity, grantee, pause, SendAsRefused, OnPremMailboxSendAsRevokeScript, OnPremMailboxSendAsReadScript);
                    if (outcomes.Count == 0 && recheck.Refusal is { } refusedFirst)
                        return RefusedAtTheRecheck(refusedFirst);
                }
                else if (sendAs && fullAccess && RefusalAtTheCommand(recheck) is not null)
                {
                    outcomes.Add(RefusedBeforeItsWrite("SendAs", recheck.Refusal!));
                }
                else if (sendAs)
                {
                    outcomes.Add(TryRightOnPrem(ps, "SendAs", sent =>
                    {
                        ps.AddCommand("Invoke-Command")
                          .AddParameter("Session", session)
                          .AddParameter("ScriptBlock", ScriptBlock.Create(OnPremMailboxSendAsRevokeScript))
                          .AddParameter("ArgumentList", new object[] { mailbox.Identity, grantee });
                        Invoke(ps, sent);
                    }));
                }

                written = outcomes;
                if (both is null && onPremSide is { } only)
                {
                    outcomes.Add(OnlySideOutcome(only));
                    return OverBothSides(grant: false, targetMailbox, user, outcomes, [only], onPrem: true);
                }
                return MailboxPermissionOutcome.ForRevoke(targetMailbox, user, outcomes, onPrem: true);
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

        var named = wellKnown is null && NamedOnPremises(written, onPremSide); // as the grant's
        return NamingTheGranteeWritten(both is { } second && written is not null && onPremSide is not null
            ? await submission.TrackAsync(() => WithExchangeOnlineSendAsAsync(grant: false, targetMailbox, user, mailbox, written, exchangeOnline!, second.Cloud, onPremSide, recheck,
                submission.Submitted ? default : cancellationToken, submission)) // as the grant's: the first write when on-premises sent nothing
            : onPremises, named, grantee);
    }
}
