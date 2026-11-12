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
    /// <summary>What a failed write of a CSV row's own audit rows is logged as.</summary>
    private const string BulkRowRecord = "the record of a CSV row's change";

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
    public async Task<PermissionResult> AddMailboxPermissionsAsync(string targetMailbox, ValidatedMailbox? mailbox, string user, bool fullAccess, bool sendAs, bool autoMapping,
        CancellationToken cancellationToken = default, SendAsOnPrem? onPrem = null)
    {
        if (mailbox is null)
            return PermissionResult.Fail(ValidatedMailbox.Refusal(targetMailbox));
        if (sendAs && SendAsRefusal(targetMailbox, mailbox, user, onPrem) is { } refusal)
            return PermissionResult.Fail(refusal);

        // Directory sync does not carry Send As: on a synced mailbox the right is written in Exchange Online, below, and
        // then on the mailbox's on-premises account, and counts as granted only when both are confirmed. Everything the
        // on-premises half needs that can be known beforehand is settled first, so nothing is written to Exchange Online
        // for a change whose on-premises half could not be.
        var bothSides = sendAs && mailbox.Synced == true;
        OnPremHalf? onPremHalf = null;
        if (bothSides)
        {
            (onPremHalf, var notReady) = await PrepareOnPremHalfAsync(targetMailbox, mailbox, onPrem!, cancellationToken);
            if (notReady is not null)
                return PermissionResult.Fail(notReady);
            if (await ReauthorizationRefusalAsync(onPrem!.Reauthorize) is { } denied)
                return PermissionResult.Fail(denied);
        }
        List<RightOutcome>? written = null;
        var notes = new List<string>(); // what a settled Exchange Online side still has to say: an inherited entry a removal leaves

        // Who Exchange Online is told the right is for. On a synced mailbox it is the recipient the on-premises half was
        // bound from, by its own GUID and read back by it below - never the typed string, which Exchange could resolve to
        // someone else by the time it is written. A cloud-only mailbox has one side and names the grantee as typed.
        // Full Access in the same change names the same recipient, so one change is never for two.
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
                    if (bothSides)
                        trustee = BindGrantee(ps, tracker, user, onPrem!.Grantee.ExchangeRecipient!.Value);
                    else
                        ValidateRecipient(ps, user);
                }
                catch (Exception ex)
                {
                    return PermissionResult.Fail(ex.Message);
                }

                var outcomes = new List<RightOutcome>();

                // kd-81. A cancel made since the pool's wait returned - during the reads above - is looked at here, the
                // connection held and the reads done, immediately before the first write command (kd-58 A6: one made during
                // the wait ended the change there). Thrown: RunPooledQueryAsync lets a throw out to its caller, and the pool
                // takes its connection back as for any other throw - before the mark, so nothing was sent. The pool runs this
                // call once (no retry), so no earlier attempt can have sent anything.
                cancellationToken.ThrowIfCancellationRequested();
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

                if (sendAs)
                {
                    outcomes.Add(ConfirmSendAsInExchangeOnline(ps, tracker, mailbox, trustee, ReadBackPause, notes, bothSides, granted: true, TryRight(ps, tracker, "SendAs", own =>
                    {
                        ps.AddCommand("Add-RecipientPermission")
                          .AddParameter("Identity", mailbox.Identity)
                          .AddParameter("Trustee", trustee)
                          .AddParameter("AccessRights", "SendAs")
                          .AddParameter("Confirm", false);
                        Invoke(ps, own);
                    })));
                }

                written = outcomes;
                return MailboxPermissionOutcome.ForGrant(targetMailbox, user, outcomes);
            }, cancellationToken: cancellationToken); // kd-58 A6 (E4): the wait for a connection takes the token, the call does not
        });

        return bothSides && written is not null
            ? await WithOnPremSendAsAsync(grant: true, targetMailbox, user, written, onPrem!, onPremHalf!, notes.FirstOrDefault())
            : cloud;
    }

    /// <param name="mailbox">As on <see cref="AddMailboxPermissionsAsync"/>: null refuses.</param>
    /// <param name="cancellationToken">kd-81. As on <see cref="AddMailboxPermissionsAsync"/>: looked at as the change starts, by the pool's wait for a connection (kd-58 A6) and immediately before its first write command, nothing after.</param>
    /// <param name="onPrem">As on <see cref="AddMailboxPermissionsAsync"/>: the on-premises half of a Send As on a synced mailbox.</param>
    public async Task<PermissionResult> RemoveMailboxPermissionsAsync(string targetMailbox, ValidatedMailbox? mailbox, string user, bool fullAccess, bool sendAs,
        CancellationToken cancellationToken = default, SendAsOnPrem? onPrem = null)
    {
        if (mailbox is null)
            return PermissionResult.Fail(ValidatedMailbox.Refusal(targetMailbox));
        if (sendAs && SendAsRefusal(targetMailbox, mailbox, user, onPrem) is { } refusal)
            return PermissionResult.Fail(refusal);

        // As the grant: on a synced mailbox the removal is made on both sides, counts only when both are confirmed, and
        // is not started when its on-premises half could not be.
        var bothSides = sendAs && mailbox.Synced == true;
        OnPremHalf? onPremHalf = null;
        if (bothSides)
        {
            (onPremHalf, var notReady) = await PrepareOnPremHalfAsync(targetMailbox, mailbox, onPrem!, cancellationToken);
            if (notReady is not null)
                return PermissionResult.Fail(notReady);
            if (await ReauthorizationRefusalAsync(onPrem!.Reauthorize) is { } denied)
                return PermissionResult.Fail(denied);
        }
        List<RightOutcome>? written = null;
        var notes = new List<string>(); // what a settled Exchange Online side still has to say: an inherited entry a removal leaves

        // Who Exchange Online is told the right is for. On a synced mailbox it is the recipient the on-premises half was
        // bound from, by its own GUID and read back by it below - never the typed string, which Exchange could resolve to
        // someone else by the time it is written. A cloud-only mailbox has one side and names the grantee as typed.
        // Full Access in the same change names the same recipient, so one change is never for two.
        var trustee = user;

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
                    else
                        ValidateRecipient(ps, user);
                }
                catch (Exception ex)
                {
                    return PermissionResult.Fail(ex.Message);
                }

                var outcomes = new List<RightOutcome>();
                cancellationToken.ThrowIfCancellationRequested(); // kd-81: a cancel made during the reads above (kd-58 A6: one during the wait ended it there)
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

                if (sendAs)
                {
                    outcomes.Add(ConfirmSendAsInExchangeOnline(ps, tracker, mailbox, trustee, ReadBackPause, notes, bothSides, granted: false, TryRight(ps, tracker, "SendAs", own =>
                    {
                        ps.AddCommand("Remove-RecipientPermission")
                          .AddParameter("Identity", mailbox.Identity)
                          .AddParameter("Trustee", trustee)
                          .AddParameter("AccessRights", "SendAs")
                          .AddParameter("Confirm", false);
                        Invoke(ps, own);
                    })));
                }

                written = outcomes;
                return MailboxPermissionOutcome.ForRevoke(targetMailbox, user, outcomes);
            }, cancellationToken: cancellationToken); // kd-58 A6 (E4): the wait for a connection takes the token, the call does not
        });

        if (bothSides && written is not null)
            return await WithOnPremSendAsAsync(grant: false, targetMailbox, user, written, onPrem!, onPremHalf!, notes.FirstOrDefault());

        // A cloud-only mailbox has no sides to say it in: a removal that leaves an inherited entry says so in its message.
        return cloud.Success && notes.Count > 0
            ? cloud.WithMessage($"{cloud.Message.TrimEnd('.')}. Note: {notes[0]} in Exchange Online, so {user} can still send as this mailbox.")
            : cloud;
    }

    // ---- Send As on a directory-synced cloud mailbox: both sides ---------------------------------------------------

    /// <summary>The refusal for a Send As on a mailbox whose sync state the check did not carry. Nothing is written.</summary>
    internal static string SendAsSyncStateUnknown(string target) =>
        $"Refused: whether '{target}' has an on-premises account could not be read, and Send As has to be written on-premises "
        + "as well when it has one. Nothing was written.";

    /// <summary>The refusal for a Send As on a synced mailbox whose on-premises account could not be bound. Nothing is written.</summary>
    internal static string SendAsNoDirectoryObject(string target, string? problem = null) =>
        $"Refused: '{target}' is directory-synced, so Send As has to be written on its on-premises account as well, and that "
        + $"account could not be identified{(string.IsNullOrWhiteSpace(problem) ? "" : $" ({problem.Trim().TrimEnd('.')})")}. Nothing was written.";

    /// <summary>
    /// The refusal for a Send As whose grantee is directory-synced, or could not be read, and was not bound to exactly one
    /// on-premises user or group. Nothing is written on either side.
    /// </summary>
    internal static string SendAsGranteeNotBound(string target, string? problem) =>
        $"Refused: '{target}' is directory-synced, so Send As has to be written on-premises as well, and "
        + $"{(problem ?? "the grantee's on-premises account could not be identified").Trim().TrimEnd('.')}. Nothing was written.";

    /// <summary>
    /// The refusal for a Send As whose on-premises half cannot be started: no on-premises server set, or the module's
    /// on-premises credential not to be had. Nothing is written on either side.
    /// </summary>
    internal static string SendAsOnPremNotReady(string target, string reason) =>
        $"Refused: '{target}' is directory-synced, so Send As has to be written on-premises as well, and {reason}. Nothing was written.";

    /// <summary>The refusal for a Send As on a synced mailbox handed nothing for its on-premises half. Nothing is written.</summary>
    internal static string SendAsOnPremHalfNotPrepared(string target) =>
        $"Refused: '{target}' is directory-synced, so Send As has to be written on-premises as well, and this change was not "
        + "prepared for that. Nothing was written.";

    /// <summary>
    /// Why a Send As may not start, or null when it may: the mailbox's sync state must be known, and a synced mailbox must
    /// carry the objectGUID of its on-premises account and be handed what the on-premises half needs. Never a guess, and
    /// asked before anything is written. A mailbox Exchange Online reports as cloud-only needs none of it.
    /// </summary>
    internal static string? SendAsRefusal(string target, ValidatedMailbox mailbox, string user, SendAsOnPrem? onPrem) => mailbox.Synced switch
    {
        null => SendAsSyncStateUnknown(target),
        false => null,
        true when onPrem is null => SendAsOnPremHalfNotPrepared(target),
        true when MailboxAccount(mailbox, onPrem) is null => SendAsNoDirectoryObject(target, onPrem.MailboxAccount?.Problem),
        true when !onPrem.Grantee.CloudOnly && string.IsNullOrWhiteSpace(onPrem.Grantee.DirectoryObjectGuid) =>
            SendAsGranteeNotBound(target, onPrem.Grantee.Problem ?? $"the on-premises account of '{user}' could not be identified"),
        true when onPrem.Grantee.ExchangeRecipient is null =>
            SendAsGranteeNotBound(target, $"Exchange Online gave no object GUID for '{user}' to write the right for"),
        true => null,
    };

    /// <summary>
    /// Reads the grantee back in Exchange Online by the GUID its on-premises account was bound from, immediately before
    /// the write, and refuses unless Exchange returns exactly that recipient. Returns the identity every Exchange Online
    /// Send As command of the change names the grantee by: that GUID.
    /// </summary>
    internal static string BindGrantee(PowerShell ps, ConnectionErrorTracker tracker, string user, Guid bound)
    {
        var identity = bound.ToString("D");
        ps.AddCommand("Get-Recipient")
          .AddParameter("Identity", identity)
          .AddParameter("ErrorAction", "Stop");

        // Exchange's own "no such recipient" is an answer about the grantee, said as one; any other failure is the read's.
        var found = ReadUnlessNotFound(ps, tracker);

        if (found.Count == 0)
            throw new InvalidOperationException(GranteeNoLongerHeld(user, identity));
        if (found.Count > 1)
            throw new InvalidOperationException(GranteeAnswersAsSeveral(user, identity, found.Count));
        if (ExchangeIdentityResolver.ReadGuid(found[0], "Guid") != bound)
            throw new InvalidOperationException(GranteeAnswersAsAnother(user, identity));

        return identity;
    }

    /// <summary>The refusal when Exchange Online no longer holds the grantee the change was checked for. Nothing is written.</summary>
    internal static string GranteeNoLongerHeld(string user, string identity) =>
        $"Refused: Exchange Online no longer holds '{user}', the grantee this change was checked for ({identity}). Nothing was written.";

    internal static string GranteeAnswersAsSeveral(string user, string identity, int count) =>
        $"Refused: Exchange Online answered with {count} recipients for '{user}', the grantee this change was checked for ({identity}). Nothing was written.";

    internal static string GranteeAnswersAsAnother(string user, string identity) =>
        $"Refused: Exchange Online now answers for '{user}', the grantee this change was checked for ({identity}), with a different recipient. Nothing was written.";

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
    /// account needs neither. The operator's cancel during the credential fetch leaves as a write never submitted.
    /// </summary>
    private async Task<(OnPremHalf? half, string? refusal)> PrepareOnPremHalfAsync(string target, ValidatedMailbox mailbox, SendAsOnPrem onPrem,
        CancellationToken cancellationToken)
    {
        var mailboxAccount = MailboxAccount(mailbox, onPrem)!;
        if (onPrem.Grantee.CloudOnly)
            return (new OnPremHalf(mailboxAccount, null, null), null);

        if (string.IsNullOrWhiteSpace(_onPremServerUri))
            return (null, SendAsOnPremNotReady(target, OnPremNotConfigured));

        var creds = await new PermissionWriteSubmission().TrackAsync(
            () => GetModuleCredentialsAsync("on-premises Send As for a directory-synced cloud mailbox", cancellationToken));
        return creds is null
            ? (null, SendAsOnPremNotReady(target, $"{OnPremCredentialsUnavailable} (check that the module's on-premises secret is set)"))
            : (new OnPremHalf(mailboxAccount, onPrem.Grantee.DirectoryObjectGuid!, creds), null);
    }

    /// <summary>How many times a side is read back before a write it accepted is reported as not confirmed.</summary>
    internal const int ReadBackAttempts = 3;

    /// <summary>The wait between two read-backs: a read made the moment after a write can be answered before the write shows.</summary>
    internal static readonly TimeSpan ReadBackInterval = TimeSpan.FromSeconds(2);

    /// <summary>Test seam: the wait between two read-backs. Production sleeps <see cref="ReadBackInterval"/>.</summary>
    internal Action<TimeSpan> ReadBackPause { get; set; } = Thread.Sleep;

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
    /// must show, a removal must no longer show. A right that was not accepted is handed back as it is.
    /// </summary>
    /// <remarks>
    /// A removal looks at the trustee's own entries only: an inherited one is not this change's to remove. A read that
    /// fails leaves the right not confirmed, which is a failed right - said as such, with what Exchange accepted.
    /// </remarks>
    internal static RightOutcome ConfirmSendAsInExchangeOnline(PowerShell ps, ConnectionErrorTracker operation, ValidatedMailbox mailbox,
        string user, Action<TimeSpan> pause, List<string> notes, bool bothSides, bool granted, RightOutcome written)
    {
        // A write whose session failed before Exchange answered is already unknown, and is handed back as it is.
        if (written.Unconfirmed)
            return written;

        var accepted = granted ? "grant" : "removal";
        var own = new ConnectionErrorTracker();
        var last = default(SendAsReading);
        bool Shown()
        {
            ps.AddCommand("Get-RecipientPermission")
              .AddParameter("Identity", mailbox.Identity)
              .AddParameter("Trustee", user)
              .AddParameter("AccessRights", "SendAs")
              .AddParameter("ErrorAction", "Stop");
            last = SendAsReading.Of(Invoke(ps, own), IsDeny, _ => true);
            return granted ? last.Grants : last.Allows;
        }

        // A write that threw is Exchange's refusal only if the mailbox bears it out: a timeout or a cancelled call can
        // throw after the write was committed. So it is read once. The requested state showing, or a read that cannot be
        // made, leaves the right unknown - never failed, and never a reason to write the other side.
        var onPremises = bothSides ? " Nothing was written on-premises." : "";
        if (!written.Succeeded)
        {
            var error = (written.Error ?? "the write failed").Trim().TrimEnd('.');
            try
            {
                if (Shown() != granted)
                    return written;

                return RightOutcome.Unanswered("SendAs",
                    $"Exchange Online reported an error for the {accepted} ({error}), but reading it back shows Send As {(granted ? "in place" : "gone")}, so the {accepted} may have taken.{onPremises}");
            }
            catch (Exception ex)
            {
                return RightOutcome.Unanswered("SendAs",
                    $"Exchange Online reported an error for the {accepted} ({error}), and whether it took could not be read back: {Reason(ex)}.{onPremises}");
            }
            finally
            {
                operation.HasConnectionError |= own.HasConnectionError;
                operation.HasRetriablePrecheckError |= own.HasRetriablePrecheckError;
            }
        }

        try
        {

            // A Deny entry does not go away by waiting: it ends the read-back at once.
            if (ReadBackShows(granted, Shown, pause, hopeless: () => granted && last.Denies))
            {
                // The read that settled a removal also shows what the removal cannot take away.
                if (!granted && last.Grants)
                    notes.Add(InheritedEntryStillGrants);
                return written;
            }

            return RightOutcome.Failed("SendAs", !granted
                ? "Exchange Online accepted the removal, but reading it back still shows the entry, so Send As is NOT confirmed removed in Exchange Online"
                : last.Denies
                    ? "Exchange Online accepted the grant, but a Deny entry for the grantee is on the mailbox and overrides it, so Send As is NOT confirmed in Exchange Online"
                    : "Exchange Online accepted the grant, but reading it back does not show it, so Send As is NOT confirmed in Exchange Online");
        }
        catch (Exception ex)
        {
            // Accepted, and its state not read: unknown, as a write whose answer never came back is - not a failed right.
            return RightOutcome.Unanswered("SendAs",
                $"Exchange Online accepted the {accepted}, but it could not be read back: {Reason(ex)}.{onPremises}");
        }
        finally
        {
            operation.HasConnectionError |= own.HasConnectionError;
            operation.HasRetriablePrecheckError |= own.HasRetriablePrecheckError;
        }
    }

    /// <summary>
    /// What one read of a side's Send As entries for the grantee shows: an allowing entry of the grantee's own, an
    /// inherited allowing entry, a Deny entry. A Deny overrides every allow, so a grant is in effect only without one.
    /// </summary>
    internal readonly record struct SendAsReading(bool Allows, bool InheritedAllows, bool Denies)
    {
        /// <summary>Whether the grantee can send as the mailbox on this side: an allowing entry, and no Deny.</summary>
        public bool Grants => (Allows || InheritedAllows) && !Denies;

        /// <summary>The reading of the rows that name Send As (<paramref name="namesSendAs"/>), each judged allow or deny.</summary>
        public static SendAsReading Of(IEnumerable<PSObject> rows, Func<PSObject, bool> isDeny, Func<PSObject, bool> namesSendAs)
        {
            bool allows = false, inherited = false, denies = false;
            foreach (var row in rows.Where(namesSendAs))
            {
                if (isDeny(row))
                    denies = true;
                else if (IsTrue(row.Properties["IsInherited"]?.Value))
                    inherited = true;
                else
                    allows = true;
            }
            return new SendAsReading(allows, inherited, denies);
        }
    }

    /// <summary>
    /// What a side says when a removal is settled - removed, or was not there - and an inherited allowing entry is left:
    /// the grantee can still send as the mailbox from that side. It does not fail the change; it is said.
    /// </summary>
    internal const string InheritedEntryStillGrants = "an inherited entry still grants Send As";

    private static bool IsDeny(PSObject row) =>
        string.Equals(Unwrap(row.Properties["AccessControlType"]?.Value)?.ToString(), "Deny", StringComparison.OrdinalIgnoreCase)
        || IsTrue(row.Properties["Deny"]?.Value);

    private static object? Unwrap(object? value) => value is PSObject wrapped ? wrapped.BaseObject : value;

    private static bool IsTrue(object? value) => Unwrap(value) switch
    {
        bool b => b,
        string s => bool.TryParse(s, out var parsed) && parsed,
        _ => false,
    };

    private static string Reason(Exception ex) => ResolveFailure(ex).primary.Trim().TrimEnd('.');

    /// <summary>
    /// The authorization re-check asked immediately before a side is written: null when the operator may still make the
    /// change, otherwise the refusal. A re-check that throws refuses - it is never read as "still authorized".
    /// </summary>
    private async Task<string?> ReauthorizationRefusalAsync(Func<Task<string?>> reauthorize)
    {
        try
        {
            return await reauthorize();
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "The authorization re-check before a Send As write could not be made - refusing");
            return "Authorization could not be re-checked. Nothing was written.";
        }
    }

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

    /// <summary>
    /// The on-premises side's own row for a Send As on a synced mailbox, in the shape of the on-premises mailbox path's
    /// per-right rows: its own result, the reason when it is not as the change wants it, the mailbox's on-premises account
    /// when a write was sent to it, and <c>mutationAttempted</c> false when nothing was sent. Writes nothing, and answers
    /// Written, for a change that has no on-premises side.
    /// </summary>
    internal static JsonlWriteOutcome LogOnPremSendAsSide(AuditService audit, string performedBy, string ipAddress, string action,
        string target, string user, string ticket, PermissionResult result, ValidatedMailbox? mailbox, Dictionary<string, object?>? extra)
    {
        if (result.SendAsSides?.FirstOrDefault(side => side.Side == SendAsSide.OnPremises) is not { } side)
            return JsonlWriteOutcome.Written;

        extra = ValidatedMailbox.WithWrittenIdentity(extra, mailbox, side.Attempted ? side.DirectoryObject : null)
            ?? new Dictionary<string, object?>();
        extra[SendAsSideAuditKey] = side.Side;
        extra[SendAsSideStateAuditKey] = side.State.ToString();
        if (side.Settled && (side.Reason ?? side.Note) is { } said)
            extra[SendAsSideNoteAuditKey] = said;
        if (side.Attempted && side.Grantee is not null)
            extra[GranteeDirectoryAuditKey] = side.Grantee;
        if (!side.Attempted)
            extra["mutationAttempted"] = false;

        return audit.LogMailboxPermission(performedBy, ipAddress, action, target, user, "SendAs", side.Settled, ticket,
            errorDetail: side.Settled ? null : side.Reason, extra: extra,
            filedAs: side.State == SendAsSideState.Unknown ? AuditResult.Undetermined : null);
    }

    /// <summary>
    /// The mails owed for a Send As that Exchange Online has and the on-premises side does not (owner ruling 2026-11-12):
    /// the change stays failed, and beside its ordinary notification the administrators get a follow-up of its own with
    /// the mailbox, the grantee and the reason, and - when the right was confirmed in Exchange Online by this change and
    /// the on-premises half is known not to be done - the grantee and the mailbox owner are told it works from cloud
    /// mailboxes and not yet from on-premises ones. Sends nothing for any other result. Never throws for a failed send.
    /// </summary>
    /// <remarks>
    /// An on-premises half whose outcome is unknown tells the administrators only: the people are told when it is known
    /// (the rule for every unconfirmed change). An Exchange Online half that was already in place changed nothing for
    /// the people, so they are not mailed again; the administrators still are, because the on-premises half is still owed.
    /// </remarks>
    /// <summary>Why the grantee and the mailbox owner were not mailed, as the administrators' follow-up says it.</summary>
    internal const string PeopleNotToldOutcomeUnknown = "the on-premises outcome is not yet known";
    internal const string PeopleNotToldAlreadyInPlace = "the Exchange Online half was already in place, so nothing changed for them";
    internal const string PeopleNotToldNotificationsOff = "user notifications are switched off";

    internal static async Task NotifyOnPremHalfOwedAsync(EmailService email, PermissionResult result, string performedBy, string ipAddress,
        string target, string user, bool grant, string ticket, ILogger logger)
    {
        if (result.SendAsSides is not { } sides
            || sides.FirstOrDefault(side => side.Side == SendAsSide.ExchangeOnline) is not { Settled: true }
            || sides.FirstOrDefault(side => side.Side == SendAsSide.OnPremises) is not { Settled: false } onPrem)
        {
            return;
        }

        // Whether the grantee and the owner are mailed is decided first, so the follow-up can say what is true of them.
        var peopleNotTold = onPrem.State == SendAsSideState.Unknown ? PeopleNotToldOutcomeUnknown
            : result.HalfAppliedRights.Count == 0 ? PeopleNotToldAlreadyInPlace
            : !email.UserNotificationsEnabled ? PeopleNotToldNotificationsOff
            : null;

        try
        {
            await email.SendOnPremHalfOwedAdminNotificationAsync(performedBy, ipAddress, target, user, grant,
                onPrem.Describe(grant), ticket, peopleNotTold);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "The administrators' follow-up for the on-premises half owed on {Target} could not be sent; the change's result stands", target);
        }

        if (peopleNotTold is not null)
            return;

        try
        {
            await email.SendHalfAppliedUserNotificationAsync(user, target, performedBy, grant);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "The notification to {User} of the half-applied change on {Target} could not be sent; the change's result stands", user, target);
        }

        try
        {
            await email.SendHalfAppliedOwnerNotificationAsync(target, user, performedBy, grant);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "The notification to the owner of {Target} of the half-applied change could not be sent; the change's result stands", target);
        }
    }

    /// <summary>
    /// The rights line of the administrator mail: <paramref name="rights"/>, and for a Send As on a synced mailbox what
    /// became of each side.
    /// </summary>
    internal static string RightsWithSendAsSides(string rights, PermissionResult result, bool grant) =>
        result.SendAsSides is { Count: > 0 } sides ? $"{rights} ({SendAsSide.Summary(sides, grant)})" : rights;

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
        List<RightOutcome> outcomes, SendAsOnPrem onPrem, OnPremHalf half, string? cloudNote)
    {
        var index = outcomes.FindIndex(o => o.Right == "SendAs");
        var cloud = outcomes[index];
        var cloudSide = cloud.Succeeded
            ? new SendAsSide(SendAsSide.ExchangeOnline, cloud.Unchanged ? SendAsSideState.Unchanged : SendAsSideState.Confirmed) { Note = cloudNote }
            : new SendAsSide(SendAsSide.ExchangeOnline, cloud.Unconfirmed ? SendAsSideState.Unknown : SendAsSideState.Failed, cloud.Error);

        SendAsSide onPremSide;
        if (!cloud.Succeeded)
        {
            onPremSide = new SendAsSide(SendAsSide.OnPremises, SendAsSideState.NotAttempted, cloud.Unconfirmed
                ? "whether the Exchange Online half took is unknown, so the on-premises half was not attempted"
                : "the Exchange Online half did not succeed, so the on-premises half was not attempted");
        }
        else if (half.GranteeAccount is null)
        {
            onPremSide = new SendAsSide(SendAsSide.OnPremises, SendAsSideState.NotNeeded,
                $"{user} has no on-premises account, so no on-premises entry can name them");
        }
        else
        {
            onPremSide = await OnPremSendAsAsync(grant, half, onPrem.Reauthorize) with { DirectoryObject = half.MailboxAccount, Grantee = half.GranteeAccount };
        }

        // Who each side's commands named: Exchange's GUID for the recipient, and that recipient's on-premises account.
        cloudSide = cloudSide with { Grantee = onPrem.Grantee.ExchangeRecipient?.ToString("D") };

        _operationTrace?.Step(grant ? "SendAsGrantOnPrem" : "SendAsRevokeOnPrem", onPremSide.Settled ? "Success" : "Warning",
            backend: "OnPremExchange", command: grant ? "Add-ADPermission" : "Remove-ADPermission", target: half.MailboxAccount,
            details: new Dictionary<string, object?> { ["state"] = onPremSide.State.ToString() });

        if (cloud.Succeeded)
        {
            outcomes[index] = onPremSide.State switch
            {
                SendAsSideState.Confirmed => RightOutcome.Ok("SendAs"),
                SendAsSideState.Unchanged or SendAsSideState.NotNeeded => RightOutcome.Ok("SendAs", unchanged: cloud.Unchanged),
                SendAsSideState.Unknown => RightOutcome.Unanswered("SendAs", OnPremHalfMissing(grant, user, onPremSide)),
                _ => RightOutcome.Failed("SendAs", OnPremHalfMissing(grant, user, onPremSide)),
            };
        }

        var result = grant
            ? MailboxPermissionOutcome.ForGrant(targetMailbox, user, outcomes)
            : MailboxPermissionOutcome.ForRevoke(targetMailbox, user, outcomes);
        IReadOnlyList<SendAsSide> sides = [cloudSide, onPremSide];
        return result.WithSendAsSides(sides, result.Success ? $"{result.Message.TrimEnd('.')}. {SendAsSide.Summary(sides, grant)}" : result.Message);
    }

    /// <summary>
    /// What a Send As that Exchange Online confirmed and the on-premises side did not is failed with: the side written,
    /// the side not, why, and that the Exchange Online half was left in place.
    /// </summary>
    internal static string OnPremHalfMissing(bool grant, string user, SendAsSide onPremSide)
    {
        var done = grant ? "granted" : "removed";
        var reason = (onPremSide.Reason ?? "no reason was given").Trim().TrimEnd('.');
        var head = onPremSide.State switch
        {
            SendAsSideState.NotAttempted => $"Send As was {done} in Exchange Online but NOT on-premises: {reason}. Nothing was written on-premises.",
            SendAsSideState.Failed => $"Send As was {done} in Exchange Online but NOT on-premises: on-premises Exchange refused the write: {reason}.",
            SendAsSideState.NotConfirmed => $"Send As was {done} in Exchange Online but is NOT confirmed on-premises: {reason}.",
            _ => $"Send As was {done} in Exchange Online, and whether it was {done} on-premises is unknown: {reason}.",
        };
        return grant
            ? $"{head} On-premises senders will be refused until this is fixed. The Exchange Online grant was left in place"
            : $"{head} An on-premises entry that is still there lets {user} send as this mailbox from on-premises until it is removed. The Exchange Online removal was left in place";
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

    /// <summary>
    /// Writes and reads back the Send As entry on the on-premises account of a synced cloud mailbox, under this module's
    /// own on-premises secret. Never throws: every way it can go is a <see cref="SendAsSide"/>.
    /// </summary>
    /// <param name="mailboxObjectGuid">The objectGUID of the mailbox's on-premises account, from the target check.</param>
    /// <param name="granteeObjectGuid">The objectGUID of the grantee's on-premises account, from <see cref="OnPremGrantee"/>.</param>
    /// <param name="reauthorize">Asked immediately before the session is opened; a refusal writes nothing.</param>
    private async Task<SendAsSide> OnPremSendAsAsync(bool grant, OnPremHalf half, Func<Task<string?>> reauthorize)
    {
        var (mailboxObjectGuid, granteeObjectGuid, creds) = (half.MailboxAccount, half.GranteeAccount!, half.Credentials!);
        var pause = ReadBackPause;
        static SendAsSide NotAttempted(string reason) => new(SendAsSide.OnPremises, SendAsSideState.NotAttempted, reason);

        if (await ReauthorizationRefusalAsync(reauthorize) is { } denied)
            return NotAttempted($"authorization was refused before the on-premises write ({denied.Trim().TrimEnd('.')})");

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
                    return grant
                        ? GrantSendAsOnPrem(ps, session, mailboxObjectGuid, granteeObjectGuid, pause)
                        : RevokeSendAsOnPrem(ps, session, mailboxObjectGuid, granteeObjectGuid, pause);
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

    private static SendAsSide GrantSendAsOnPrem(PowerShell ps, object? session, string mailboxObjectGuid, string granteeObjectGuid, Action<TimeSpan> pause)
    {
        if (SendOnPremSendAs(ps, session, OnPremSendAsGrantScript, mailboxObjectGuid, granteeObjectGuid) is { } notWritten)
            return notWritten;

        try
        {
            var last = default(SendAsReading);
            bool Granted() => (last = ReadOnPremSendAs(ps, session, mailboxObjectGuid, granteeObjectGuid)).Grants;

            return ReadBackShows(true, Granted, pause, hopeless: () => last.Denies)
                ? new SendAsSide(SendAsSide.OnPremises, SendAsSideState.Confirmed)
                : new SendAsSide(SendAsSide.OnPremises, SendAsSideState.NotConfirmed, last.Denies
                    ? "on-premises Exchange accepted the write, but a Deny entry for the grantee is on the account and overrides it"
                    : "on-premises Exchange accepted the write, but reading the account's Send As entries back does not show it");
        }
        catch (Exception ex)
        {
            return new SendAsSide(SendAsSide.OnPremises, SendAsSideState.Unknown,
                $"on-premises Exchange accepted the write, but the account's Send As entries could not be read back: {Reason(ex)}");
        }
    }

    private static SendAsSide RevokeSendAsOnPrem(PowerShell ps, object? session, string mailboxObjectGuid, string granteeObjectGuid, Action<TimeSpan> pause)
    {
        // Read first: an entry that was never there is nothing to remove, and is not a failure - so a mailbox put right
        // by hand on one side can still be cleaned up.
        try
        {
            var before = ReadOnPremSendAs(ps, session, mailboxObjectGuid, granteeObjectGuid);
            if (!before.Allows)
                return new SendAsSide(SendAsSide.OnPremises, SendAsSideState.Unchanged) { Note = before.Grants ? InheritedEntryStillGrants : null };
        }
        catch (Exception ex)
        {
            return new SendAsSide(SendAsSide.OnPremises, SendAsSideState.NotAttempted,
                $"the account's on-premises Send As entries could not be read: {Reason(ex)}");
        }

        if (SendOnPremSendAs(ps, session, OnPremSendAsRevokeScript, mailboxObjectGuid, granteeObjectGuid) is { } notRemoved)
            return notRemoved;

        try
        {
            var last = default(SendAsReading);
            return ReadBackShows(false, () => (last = ReadOnPremSendAs(ps, session, mailboxObjectGuid, granteeObjectGuid)).Allows, pause)
                ? new SendAsSide(SendAsSide.OnPremises, SendAsSideState.Confirmed) { Note = last.Grants ? InheritedEntryStillGrants : null }
                : new SendAsSide(SendAsSide.OnPremises, SendAsSideState.NotConfirmed,
                    "on-premises Exchange accepted the removal, but reading the account's Send As entries back still shows it");
        }
        catch (Exception ex)
        {
            return new SendAsSide(SendAsSide.OnPremises, SendAsSideState.Unknown,
                $"on-premises Exchange accepted the removal, but the account's Send As entries could not be read back: {Reason(ex)}");
        }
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
    /// What the on-premises account's entries for the grantee show of Send As: one read, its rows judged here because the
    /// endpoint runs no filter script.
    /// </summary>
    private static SendAsReading ReadOnPremSendAs(PowerShell ps, object? session, string mailboxObjectGuid, string granteeObjectGuid)
    {
        AddOnPremSendAsCommand(ps, session, OnPremSendAsReadScript, mailboxObjectGuid, granteeObjectGuid, read: true);
        try
        {
            return OnPremReading(Invoke(ps, new ConnectionErrorTracker()));
        }
        catch
        {
            ps.Commands.Clear();
            ps.Streams.Error.Clear();
            throw;
        }
    }

    /// <summary>
    /// The reading of <c>Get-ADPermission</c>'s rows: those that name Send As, each an allow of the account's own, an
    /// inherited allow, or a Deny.
    /// </summary>
    internal static SendAsReading OnPremReading(IEnumerable<PSObject> rows) =>
        SendAsReading.Of(rows, row => IsTrue(row.Properties["Deny"]?.Value), NamesSendAs);

    /// <summary>Whether one row of <c>Get-ADPermission</c> names Send As, read whether Exchange writes it "Send As" or "Send-As".</summary>
    private static bool NamesSendAs(PSObject row)
    {
        var rights = Unwrap(row.Properties["ExtendedRights"]?.Value);
        var names = rights switch
        {
            null => [],
            string one => [one],
            System.Collections.IEnumerable many => many.Cast<object?>().Select(item => Unwrap(item)?.ToString() ?? ""),
            _ => new[] { rights.ToString() ?? "" },
        };
        return names.Any(name => string.Equals(name.Replace(" ", "").Replace("-", ""), "SendAs", StringComparison.OrdinalIgnoreCase));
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
    internal static RightOutcome TryRight(PowerShell ps, ConnectionErrorTracker operation, string right, Action<ConnectionErrorTracker> apply)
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
            return OutcomeUnknown(ex, own) ? RightOutcome.Unanswered(right, ex.Message) : RightOutcome.Failed(right, ex.Message);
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
    /// leaves the right unconfirmed, where Exchange's own refusal is a failed right.
    /// </remarks>
    private static RightOutcome TryRightOnPrem(PowerShell ps, string right, Action<ConnectionErrorTracker> apply)
    {
        var sent = new ConnectionErrorTracker();
        try
        {
            apply(sent);
            return RightOutcome.Ok(right);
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
    /// <param name="reauthorize">
    /// The authorization re-check a Send As row on a directory-synced mailbox asks before each side is written: null when
    /// the operator may still make the change, otherwise the refusal. A run given none refuses those rows before anything
    /// is written.
    /// </param>
    public async Task<BulkOperationResult> ProcessMailboxPermissionsCsvAsync(Stream csvStream, bool isAdd, PermissionValidator validator, string currentUser, AuditService audit, EmailService email, string ipAddress, string ticketNumber, ClaimsPrincipal? actingUser,
        Func<Task<string?>>? reauthorize = null)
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

        foreach (var row in records)
        {
            try
            {
                // aud-a59. A row that names no target is an invalid row too, refused first: it went on to the protected-target
                // check with '' and was recorded under that check's action.
                if (string.IsNullOrWhiteSpace(row.Target))
                {
                    audit.LogMailboxPermission(
                        currentUser, ipAddress, $"Bulk{(isAdd ? "Add" : "Remove")}_NoTarget",
                        row.Target, row.User, "Mailbox", false, ticketNumber,
                        errorDetail: BulkRowNamesNoTarget);
                    errors.Add($"{row.Target}/{row.User}: {BulkRowNamesNoTarget}");
                    entries.Add(new BulkOperationEntry
                    {
                        Target = row.Target,
                        User = row.User,
                        Permission = "Mailbox",
                        Status = "FAILED",
                        Message = "No target specified"
                    });
                    continue;
                }

                // aud-a50. A row that names no user is an invalid row, refused before any check: the self-grant check put ''
                // to Exchange and the directory and recorded the row as a self-grant attempt, and a revocation went on to the
                // write. It is recorded as what it is, and the next row is processed.
                if (string.IsNullOrWhiteSpace(row.User))
                {
                    audit.LogMailboxPermission(
                        currentUser, ipAddress, $"Bulk{(isAdd ? "Add" : "Remove")}_NoUser",
                        row.Target, row.User, "Mailbox", false, ticketNumber,
                        errorDetail: BulkRowNamesNoUser);
                    errors.Add($"{row.Target}/{row.User}: {BulkRowNamesNoUser}");
                    entries.Add(new BulkOperationEntry
                    {
                        Target = row.Target,
                        User = row.User,
                        Permission = "Mailbox",
                        Status = "FAILED",
                        Message = "No user specified"
                    });
                    continue;
                }

                var fullAccess = ParseBool(row.FullAccess, "FullAccess");
                var sendAs = ParseBool(row.SendAs, "SendAs");
                var autoMap = ParseBool(string.IsNullOrWhiteSpace(row.AutoMapping) ? "True" : row.AutoMapping, "AutoMapping");

                if (!fullAccess && !sendAs)
                {
                    audit.LogMailboxPermission(
                        currentUser, ipAddress, $"Bulk{(isAdd ? "Add" : "Remove")}_NoPermissions",
                        row.Target, row.User, "None", false, ticketNumber,
                        errorDetail: "No permissions specified (FullAccess and SendAs are both false)");
                    errors.Add($"{row.Target}/{row.User}: No permissions specified (FullAccess and SendAs are both false)");
                    entries.Add(new BulkOperationEntry
                    {
                        Target = row.Target,
                        User = row.User,
                        Permission = "None",
                        Status = "FAILED",
                        Message = "No permissions specified"
                    });
                    continue;
                }

                var permissions = new List<string>();
                if (fullAccess) permissions.Add("FullAccess");
                if (sendAs) permissions.Add("SendAs");
                var permType = string.Join("+", permissions);

                // Validate target is not excluded. The servicing overload with an explicit module
                // id: the back-compat overload cannot service by construction, which is what made
                // a servicer's CSV row refuse while their single-target submit succeeded (pps-1).
                var targetValidation = await validator.ValidateTargetMailboxAsync(
                    row.Target, actingUser, ServicerModuleId);
                var servicedNote = targetValidation.ServicedNote;
                var validationError = targetValidation.Error;
                if (validationError is not null)
                {
                    audit.LogMailboxPermission(
                        currentUser, ipAddress, $"Bulk{(isAdd ? "Add" : "Remove")}_ExcludedTarget",
                        row.Target, row.User, permType, false, ticketNumber,
                        errorDetail: validationError);
                    errors.Add($"{row.Target}/{row.User}: {validationError}");
                    entries.Add(new BulkOperationEntry
                    {
                        Target = row.Target,
                        User = row.User,
                        Permission = "Mailbox",
                        Status = "FAILED",
                        Message = validationError
                    });
                    continue;
                }

                if (isAdd)
                {
                    // aud-a43: the signed-in principal, never currentUser - the logon name is the record's actor only.
                    var selfGrantError = await validator.ValidateSelfGrantAsync(actingUser, row.User, selfGrantRun);
                    if (selfGrantError is not null)
                    {
                        // The record carries the validator's own refusal: a check that could not be completed is not a self-grant (aud-a28y).
                        audit.LogMailboxPermission(
                            currentUser, ipAddress, $"BulkAdd{permType}_SelfGrantAttempt",
                            row.Target, row.User, permType, false, ticketNumber, autoMap,
                            errorDetail: selfGrantError);

                        errors.Add($"{row.Target}/{row.User}: {selfGrantError}");
                        entries.Add(new BulkOperationEntry
                        {
                            Target = row.Target,
                            User = row.User,
                            Permission = "Mailbox",
                            Status = "FAILED",
                            Message = selfGrantError
                        });
                        continue;
                    }
                }

                // aud-a2d: this ROW's validated mailbox, never row.Target - the row is written to the
                // mailbox its own check resolved.
                // A Send As row on a directory-synced mailbox is written on both sides, as a single change is: this
                // row's grantee is bound to its on-premises account before anything of the row is written.
                var sendAsOnPrem = sendAs && reauthorize is not null && targetValidation.Mailbox?.Synced == true
                    ? new SendAsOnPrem(await validator.BindGranteeOnPremAsync(row.User), reauthorize, await validator.BindMailboxOnPremAsync(row.Target, targetValidation.Mailbox))
                    : null;
                var result = isAdd
                    ? await AddMailboxPermissionsAsync(row.Target, targetValidation.Mailbox, row.User, fullAccess, sendAs, autoMap, onPrem: sendAsOnPrem)
                    : await RemoveMailboxPermissionsAsync(row.Target, targetValidation.Mailbox, row.User, fullAccess, sendAs, onPrem: sendAsOnPrem);

                var action = $"Bulk{(isAdd ? "Add" : "Remove")}_{permType}";
                // Per row, because servicing is decided per row: a batch can mix serviced and
                // ordinary targets. The note rides extra - a serviced row SUCCEEDS, and errorDetail
                // is written as null on success, so the record of who permitted it would vanish.
                // The identity written rides beside it; `target` stays the row as typed.
                // In its own guard, as the single change's is: the row's writes are done, so a record the writer drops or
                // that throws leaves the row's result standing and is said in the row's entry.
                var recorded = SelfGrantRefusalRecord.Recorded(() => audit.LogMailboxPermission(
                    currentUser, ipAddress, action, row.Target, row.User, permType,
                    result.Success, ticketNumber, isAdd && fullAccess ? autoMap : null,
                    errorDetail: result.Success ? null : result.Message,
                    extra: WithExchangeOnlineSendAsSide(ValidatedMailbox.WithWrittenIdentity(ProtectedPrincipalServicing.Extra(servicedNote), targetValidation.Mailbox), result),
                    filedAs: PermissionChangeFailure.FiledAs(result)), _logger, row.Target, BulkRowRecord); // aud-a70 (14): a right whose outcome is unknown files the row Undetermined

                // The on-premises side of a Send As row on a synced mailbox has a row of its own.
                recorded &= SelfGrantRefusalRecord.Recorded(() => LogOnPremSendAsSide(audit, currentUser, ipAddress, $"Bulk{(isAdd ? "Add" : "Remove")}_OnPrem_SendAs", row.Target, row.User,
                    ticketNumber, result, targetValidation.Mailbox, ProtectedPrincipalServicing.Extra(servicedNote)), _logger, row.Target, BulkRowRecord);
                var notRecorded = recorded ? "" : " " + SelfGrantRefusalRecord.AuditRowNotWritten;

                // Audit finding A24: the trustee and the mailbox owner are told. The applied rights rather than
                // result.Success so a partial row tells of the part that took (A23); less the rights Exchange answered as
                // changing nothing (sweep item 21). Recorded here and sent once per person after the loop.
                digest.Record(result.ChangedRights, row.Target, row.Target, row.User);

                // A Send As row that Exchange Online has and the on-premises side does not is still a failed row; its own
                // mails are owed all the same, and are sent after the loop with the digest.
                halfApplied.Add((result, row.Target, row.User));

                if (result.Success)
                {
                    successCount++;
                    entries.Add(new BulkOperationEntry
                    {
                        Target = row.Target,
                        User = row.User,
                        Permission = permType,
                        Status = "SUCCESS",
                        Message = BulkRowMessage(result, row.User, row.Target, isAdd) + notRecorded
                    });
                }
                else
                {
                    errors.Add($"{row.Target}/{row.User}: {result.Message}{notRecorded}");
                    entries.Add(new BulkOperationEntry
                    {
                        Target = row.Target,
                        User = row.User,
                        Permission = permType,
                        Status = "FAILED",
                        Message = result.Message + notRecorded
                    });
                }
            }
            catch (Exception ex)
            {
                audit.LogMailboxPermission(
                    currentUser, ipAddress, $"Bulk{(isAdd ? "Add" : "Remove")}_Error",
                    row.Target, row.User, "Mailbox", false, ticketNumber,
                    errorDetail: ex.Message);
                errors.Add($"{row.Target}/{row.User}: {ex.Message}");
                entries.Add(new BulkOperationEntry
                {
                    Target = row.Target,
                    User = row.User,
                    Permission = "Mailbox",
                    Status = "ERROR",
                    Message = ex.Message
                });
            }
        }

        // Sweep item 21: after every row, one mail per trustee and one per owner. Never throws for a failed send.
        await digest.SendAsync(email, currentUser, isAdd, _logger);
        foreach (var (rowResult, target, user) in halfApplied)
            await NotifyOnPremHalfOwedAsync(email, rowResult, currentUser, ipAddress, target, user, isAdd, ticketNumber, _logger);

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
    /// Sweep item 21. A successful bulk row's outcome when Exchange answered a right it applied as changing nothing: a row
    /// where nothing changed is said as no change, not as granted or removed, and a row where some rights changed says
    /// which did not. Otherwise the result's own message.
    /// </summary>
    internal static string BulkRowMessage(PermissionResult result, string user, string target, bool isAdd)
    {
        if (!result.Success || result.UnchangedRights is not { Count: > 0 } unchanged)
            return result.Message;

        var rights = string.Join(" and ", unchanged);
        if (result.ChangedRights.Count > 0)
            return isAdd
                ? $"{result.Message} ({rights}: already in place, nothing changed.)"
                : $"{result.Message} ({rights}: already absent, nothing changed.)";

        return isAdd
            ? $"No change: {user} already had {rights} on {target} (Exchange reported nothing to grant)."
            : $"No change: {user} did not have {rights} on {target} (Exchange reported nothing to remove).";
    }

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
    /// </remarks>
    /// <param name="cancellationToken">
    /// kd-59. The page's activity token, for every step before the first command is sent: the credential fetch (kd-37's seam)
    /// and, since kd-58 A6 (E7), the wait for one of the on-premises server's two slots, a look before the session's runspace
    /// opens and once it has, each connect attempt and the pause between attempts, and a last look immediately before the
    /// mark. A cancel at any of them leaves, as every throw before the mark does, as a
    /// <see cref="PermissionWriteNotSubmittedException"/> - nothing was sent - with the cancellation as its cause; a session
    /// already opened is still removed. Nothing after the mark takes it: once a command is sent the write runs on.
    /// </param>
    public async Task<PermissionResult> AddMailboxPermissionsOnPremAsync(string targetMailbox, ValidatedMailbox? mailbox, string user, bool fullAccess, bool sendAs,
        CancellationToken cancellationToken = default)
    {
        if (mailbox is null)
            return PermissionResult.Fail(ValidatedMailbox.Refusal(targetMailbox));

        // aud-a76: the credentials, the throttle, the runspace, the connect and the session read come before the mark, so a
        // throw from any of them leaves as a PermissionWriteNotSubmittedException: nothing was sent. Each right's own
        // failure is a result (TryRightOnPrem), as before. kd-58 A6 (E7): and each of them takes the operator's cancel.
        var submission = new PermissionWriteSubmission();
        var creds = await submission.TrackAsync(() => GetModuleCredentialsAsync("on-prem mailbox permission operation", cancellationToken)); // kd-59
        if (creds is null)
            return PermissionResult.Fail("Cannot connect to on-prem Exchange: credentials unavailable.");

        return await submission.TrackAsync(() => ThrottledAsync(async () => await Task.Run(() =>
        {
            using var runspace = OpenOnPremRunspace(cancellationToken); // kd-58 E7: a look before the open and once it has opened
            using var ps = PowerShell.Create();
            ps.Runspace = runspace;

            try
            {
                ConnectOnPrem(ps, creds.Value.username, creds.Value.password, creds.Value.domain, cancellationToken: cancellationToken); // kd-58 E7: before each attempt and through each pause
                var session = ps.Runspace.SessionStateProxy.GetVariable("onpremSession");
                cancellationToken.ThrowIfCancellationRequested(); // kd-58 E7: the last look, immediately before the mark
                submission.Submitting(); // aud-a76: the first Invoke-Command is sent below

                var outcomes = new List<RightOutcome>();

                if (fullAccess)
                {
                    outcomes.Add(TryRightOnPrem(ps, "FullAccess", sent =>
                    {
                        var script = ScriptBlock.Create("param($Identity, $User) Add-MailboxPermission -Identity $Identity -User $User -AccessRights FullAccess -Confirm:$false -ErrorAction Stop");
                        ps.AddCommand("Invoke-Command")
                          .AddParameter("Session", session)
                          .AddParameter("ScriptBlock", script)
                          .AddParameter("ArgumentList", new object[] { mailbox.Identity, user });
                        Invoke(ps, sent);
                    }));
                }

                if (sendAs)
                {
                    outcomes.Add(TryRightOnPrem(ps, "SendAs", sent =>
                    {
                        var script = ScriptBlock.Create("param($Identity, $Trustee) Get-Mailbox -Identity $Identity -ErrorAction Stop | Add-ADPermission -User $Trustee -ExtendedRights 'Send As' -Confirm:$false -ErrorAction Stop");
                        ps.AddCommand("Invoke-Command")
                          .AddParameter("Session", session)
                          .AddParameter("ScriptBlock", script)
                          .AddParameter("ArgumentList", new object[] { mailbox.Identity, user });
                        Invoke(ps, sent);
                    }));
                }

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
    }

    /// <summary>The on-premises revoke; bound exactly as <see cref="AddMailboxPermissionsOnPremAsync"/>, its token too (kd-59, kd-58 A6).</summary>
    public async Task<PermissionResult> RemoveMailboxPermissionsOnPremAsync(string targetMailbox, ValidatedMailbox? mailbox, string user, bool fullAccess, bool sendAs,
        CancellationToken cancellationToken = default)
    {
        if (mailbox is null)
            return PermissionResult.Fail(ValidatedMailbox.Refusal(targetMailbox));

        // aud-a76: marked as AddMailboxPermissionsOnPremAsync is; kd-58 A6 (E7): and takes the cancel as it does.
        var submission = new PermissionWriteSubmission();
        var creds = await submission.TrackAsync(() => GetModuleCredentialsAsync("on-prem mailbox permission operation", cancellationToken)); // kd-59
        if (creds is null)
            return PermissionResult.Fail("Cannot connect to on-prem Exchange: credentials unavailable.");

        return await submission.TrackAsync(() => ThrottledAsync(async () => await Task.Run(() =>
        {
            using var runspace = OpenOnPremRunspace(cancellationToken); // kd-58 E7: a look before the open and once it has opened
            using var ps = PowerShell.Create();
            ps.Runspace = runspace;

            try
            {
                ConnectOnPrem(ps, creds.Value.username, creds.Value.password, creds.Value.domain, cancellationToken: cancellationToken); // kd-58 E7: before each attempt and through each pause
                var session = ps.Runspace.SessionStateProxy.GetVariable("onpremSession");
                cancellationToken.ThrowIfCancellationRequested(); // kd-58 E7: the last look, immediately before the mark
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
                          .AddParameter("ArgumentList", new object[] { mailbox.Identity, user });
                        Invoke(ps, sent);
                    }));
                }

                if (sendAs)
                {
                    outcomes.Add(TryRightOnPrem(ps, "SendAs", sent =>
                    {
                        var script = ScriptBlock.Create("param($Identity, $Trustee) Get-Mailbox -Identity $Identity -ErrorAction Stop | Remove-ADPermission -User $Trustee -ExtendedRights 'Send As' -Confirm:$false -ErrorAction Stop");
                        ps.AddCommand("Invoke-Command")
                          .AddParameter("Session", session)
                          .AddParameter("ScriptBlock", script)
                          .AddParameter("ArgumentList", new object[] { mailbox.Identity, user });
                        Invoke(ps, sent);
                    }));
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
    }
}
