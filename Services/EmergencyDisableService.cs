using System.Collections;
using System.Management.Automation;
using System.Management.Automation.Runspaces;
using System.Security.Cryptography;
using System.Text.Json;

namespace ExchangeAdminWeb.Services;

public sealed record DisableStepResult(string Step, string Status, string? Detail);

public sealed record DisableSnapshot
{
    public string OperationId { get; init; } = "";
    public DateTime Timestamp { get; init; }
    public string Actor { get; init; } = "";
    public string Ticket { get; init; } = "";
    public string TargetUpn { get; init; } = "";
    public string TargetDn { get; init; } = "";
    public string? TargetObjectGuid { get; init; }
    public bool PreState_AdEnabled { get; init; }

    /// <summary>
    /// The cloud account's enabled state as the lookup read it, written or not; null when no cloud account was read -
    /// none found, or a state that could not be read. <see cref="PreState_EntraLookup"/> says which.
    /// </summary>
    public bool? PreState_EntraEnabled { get; init; }

    /// <summary>How the cloud lookup came out, before the run held it to what was confirmed (a <see cref="CloudLookupKind"/>).</summary>
    public string PreState_EntraLookup { get; init; } = "";

    /// <summary>
    /// The cloud account the run is about to write, as it was confirmed - its tenant, object id and user principal
    /// name - and the cloud writes intended for it (<see cref="CloudWrites"/>), recorded before the first write so a
    /// run cut off among its writes can be reconciled; null, and no writes, for a run that writes nothing in the cloud.
    /// </summary>
    public string? CloudTenant { get; init; }
    public string? CloudObjectId { get; init; }
    public string? CloudUserPrincipalName { get; init; }

    /// <summary>The cloud writes intended, in order: "disable, revoke" for an account the run disables itself, "revoke" for a synced one.</summary>
    public string CloudWrites { get; init; } = "";
    public List<DisableStepResult> Steps { get; init; } = new();
}

/// <summary>
/// What happened to the security-team notification for one emergency disable.
/// </summary>
/// <remarks>
/// Audit finding A27. The page said "Security team notified." on every success, whether or
/// not a recipient was configured and whether or not the send worked. The operator acting in
/// an incident needs to know when the notification did NOT go, because then telling the
/// security team is still their job.
/// </remarks>
public enum SecurityNotificationOutcome
{
    NotAttempted,
    NotConfigured,
    Sent,
    PartiallySent,
    Failed
}

/// <summary>
/// The one sentence the operator is shown about the notification.
/// </summary>
/// <remarks>
/// Audit finding A27. It lives here, not in the page, so there is exactly one place where
/// the claim is written and a test can hold it to the outcome it describes.
/// </remarks>
public static class SecurityNotificationText
{
    public static string For(SecurityNotificationOutcome outcome) => outcome switch
    {
        SecurityNotificationOutcome.Sent => "Security team notified.",
        SecurityNotificationOutcome.PartiallySent =>
            "SECURITY TEAM ONLY PARTIALLY NOTIFIED: some recipients did not receive it. Confirm manually.",
        SecurityNotificationOutcome.NotConfigured =>
            "SECURITY TEAM NOT NOTIFIED: no NotifySecurityTeam recipient is configured for this module. Tell them manually.",
        SecurityNotificationOutcome.Failed =>
            "SECURITY TEAM NOT NOTIFIED: sending failed. Tell them manually.",
        _ => "Security team notification was not attempted.",
    };

    /// <summary>The notices the module sends, as the sentence names them.</summary>
    public const string DisableNotice = "the disable";
    public const string DisableOwedNotice = "the disable and the sign-out it leaves owed";
    public const string SignOutNotice = "this sign-out";

    /// <summary>The disable's notice by what it carried: the sign-out a run leaves owed is part of it.</summary>
    public static string DisableNoticeFor(SecondSignOutState secondSignOut) =>
        secondSignOut is SecondSignOutState.NotNeeded or SecondSignOutState.NotKnown ? DisableNotice : DisableOwedNotice;

    /// <summary>
    /// The same sentence, naming the notice it speaks of. The module sends more than one - the disable's, and
    /// one for each Sign out again - and "notified" alone does not say of what.
    /// </summary>
    public static string For(SecurityNotificationOutcome outcome, string notice) => outcome switch
    {
        SecurityNotificationOutcome.Sent => $"Security team notified of {notice}.",
        SecurityNotificationOutcome.PartiallySent =>
            $"SECURITY TEAM ONLY PARTIALLY NOTIFIED of {notice}: some recipients did not receive it. Confirm manually.",
        SecurityNotificationOutcome.NotConfigured =>
            $"SECURITY TEAM NOT NOTIFIED of {notice}: no NotifySecurityTeam recipient is configured for this module. Tell them manually.",
        SecurityNotificationOutcome.Failed =>
            $"SECURITY TEAM NOT NOTIFIED of {notice}: sending failed. Tell them manually.",
        _ => $"No notice of {notice} was attempted.",
    };

    /// <summary>The same for the administrators' copy of a notice, when it did not go to every address.</summary>
    public static string ForAdministrators(SecurityNotificationOutcome outcome, string notice) => outcome switch
    {
        SecurityNotificationOutcome.PartiallySent =>
            $"ADMINISTRATORS ONLY PARTIALLY NOTIFIED of {notice}: some addresses did not receive it.",
        _ => $"ADMINISTRATORS NOT NOTIFIED of {notice}: sending failed.",
    };
}

/// <summary>
/// Whether sign-in sessions must be revoked a second time. For an account synced from on-premises the
/// cloud copy stays enabled until the next directory sync, so a sign-in in that window gets sessions the
/// first revoke does not cover.
/// </summary>
public enum SecondSignOutState
{
    /// <summary>A cloud-only account, an account the cloud already showed disabled, or a disable that did not happen.</summary>
    NotNeeded,

    /// <summary>
    /// The on-premises disable is done, this run's sign-out was made, and the cloud still shows the account
    /// enabled: one more sign-out is owed once the cloud shows it disabled.
    /// </summary>
    Owed,

    /// <summary>
    /// The account is disabled and this run's own sign-out is not confirmed, so its refresh tokens and session
    /// cookies are still valid: a sign-out is owed now, and no sync mends it.
    /// </summary>
    OwedNow,

    /// <summary>Both: a sign-out now, for the one this run did not make, and another once the cloud shows the account disabled.</summary>
    OwedNowAndAfterSync,

    /// <summary>
    /// Cloud accounts that carry this account's own SID were found and none was touched, so their sessions
    /// stand: a sign-out is owed, and it can only be made by hand in Entra ID - this module's Sign out again
    /// will not act on them either.
    /// </summary>
    OwedByHand,

    /// <summary>
    /// A cloud account was found that the run did not write and that is not shown to be this account's: whether
    /// a sign-out is owed for this person is not known here. Never "not needed".
    /// </summary>
    NotKnown
}

/// <summary>
/// The sentences about the cloud lag and the second sign-out, in one place so the page, the step row, the
/// audit row and the mails say the same thing.
/// </summary>
public static class SecondSignOutText
{
    /// <summary>The label of the page's control; the texts below name it.</summary>
    public const string Control = "Sign out again";

    /// <summary>
    /// What a revoke of sign-in sessions does, said once and the same wherever a run speaks of one. It
    /// invalidates the account's refresh tokens and its session cookies; it does not reach access that has
    /// already been issued, which can go on being used until it expires. No text of this module says that a
    /// revoke "ends every session".
    /// </summary>
    public const string WhatARevokeDoes =
        "its refresh tokens and session cookies are invalidated; access already issued can remain usable until it expires";

    /// <summary>
    /// What stays true until the sync, in any sign-in configuration: the cloud account is enabled, so a
    /// sign-out made before the sync does not cover a session started after it. Whether a NEW sign-in succeeds
    /// depends on how the environment signs in, which the app neither knows nor assumes, so that half is "may".
    /// It says nothing of what the account already had: that is the run's own sign-out to say, and this
    /// sentence stands after one that was made as well as after one that was not.
    /// </summary>
    public const string Window =
        "Until the next directory sync the cloud account stays enabled: new sign-in may remain possible, and a sign-out made before the sync does not cover a session started after it.";

    public const string Owed =
        Window + " A second sign-out is OWED once the cloud shows the account disabled: look the account up on the Emergency Disable page and use "
        + Control + ".";

    /// <summary>
    /// What a disable says of its own sign-out when that was not confirmed: the account's refresh tokens and
    /// session cookies are still valid - or, for a revoke sent and not answered, may be.
    /// </summary>
    public static string FirstSignOutNotMade(RevokeOutcome revoke) => revoke == RevokeOutcome.Undetermined
        ? "Whether this run's sign-out was made could not be confirmed, so the account's refresh tokens and session cookies may still be valid"
        : "This run's sign-out was NOT made, so the account's refresh tokens and session cookies are still valid";

    /// <summary>
    /// What stays true for a cloud account that is not synced from on-premises and was left enabled - its cloud
    /// disable was needed and was not made: no sync will disable it, so it stays enabled until someone does.
    /// </summary>
    public const string NotSyncedLeftEnabled =
        "The cloud account is not synced from on-premises and is still ENABLED: no sync will disable it, and new sign-in may remain possible. "
        + "Disable it in Entra ID, or run the disable again.";

    private const string OwedOnceDisabled =
        " A sign-out is OWED once it is disabled: look the account up on the Emergency Disable page and use " + Control + ".";

    public const string OwedNotSynced = NotSyncedLeftEnabled + OwedOnceDisabled;

    /// <summary>
    /// The same for a cloud account whose cloud disable was sent, ended in an error and could not be read back:
    /// it is not said to be still enabled, which is not known, and what to do starts with looking.
    /// </summary>
    public const string NotSyncedDisableNotConfirmed =
        "The cloud account is not synced from on-premises, and whether this run disabled it is NOT confirmed: no sync will disable it, and new sign-in may remain possible. "
        + "Check it in Entra ID and disable it there if it is still enabled, or run the disable again.";

    /// <summary>What to do about an on-premises disable that was sent, ended in an error and could not be read back.</summary>
    public const string CheckOnPremises = "Check the account on-premises, and run the disable again if it is still enabled.";

    /// <summary>What a run says beside what is owed when its on-premises disable is not confirmed.</summary>
    public const string OnPremisesDisableNotConfirmed = "Whether the on-premises disable was made is NOT confirmed. " + CheckOnPremises;

    /// <summary>
    /// What is owed after a disable, and when: the step row, the audit row and the mail all say this. A cloud
    /// account left enabled is owed whichever way it would have been disabled: a synced one once the sync has
    /// disabled it, one that is not synced once someone has.
    /// </summary>
    /// <param name="cloudDisableNotConfirmed">
    /// Whether this run's own disable of a cloud account that is not synced is not confirmed: then the account
    /// is not said to be still enabled.
    /// </param>
    public static string For(SecondSignOutState state, RevokeOutcome revoke, bool synced = true, bool cloudDisableNotConfirmed = false)
    {
        var notSynced = cloudDisableNotConfirmed ? NotSyncedDisableNotConfirmed : NotSyncedLeftEnabled;
        return state switch
        {
            SecondSignOutState.Owed => synced ? Owed : notSynced + OwedOnceDisabled,
            SecondSignOutState.OwedNow =>
                $"{FirstSignOutNotMade(revoke)}: look the account up on the Emergency Disable page and use {Control} NOW.",
            SecondSignOutState.OwedNowAndAfterSync when synced =>
                $"{FirstSignOutNotMade(revoke)}: look the account up on the Emergency Disable page and use {Control} NOW, not after the sync. "
                + $"{Window} A further sign-out is OWED once the cloud shows the account disabled.",
            SecondSignOutState.OwedNowAndAfterSync =>
                $"{FirstSignOutNotMade(revoke)}: look the account up on the Emergency Disable page and use {Control} NOW. "
                + $"{notSynced} A further sign-out is OWED once it is disabled.",
            SecondSignOutState.OwedByHand => OwedByHand,
            _ => "",
        };
    }

    /// <summary>
    /// What is said of a synced cloud account that was matched by its name only, wherever a run would otherwise
    /// say to wait for the sync: nothing shows that THIS on-premises account is what it is synced from, so the
    /// sync may never disable it - and what to do if it does not.
    /// </summary>
    public const string SyncNotKnownForNameOnly =
        "The cloud account was matched by name only, so whether the next directory sync disables it is NOT known: if it is still enabled "
        + "after the next sync, check which on-premises account it is synced from and that account's sync (export) result before deciding where to disable it - "
        + "a delayed or failed export looks the same, and Entra ID refuses a direct disable of a synced account.";

    /// <summary>What is owed when several cloud accounts carry this account's SID and none was touched.</summary>
    public const string OwedByHand =
        "Several cloud accounts carry this account's on-premises SID and none was touched, so their sign-in sessions were NOT revoked. "
        + "A sign-out is OWED BY HAND: in Entra ID, disable those that are this person's and revoke their sessions - " + Control + " will not act on them.";

    /// <summary>Whether a state is one this page's own control can settle: the sign-outs owed by hand or not known are not.</summary>
    public static bool OwedHere(SecondSignOutState state) =>
        state is SecondSignOutState.Owed or SecondSignOutState.OwedNow or SecondSignOutState.OwedNowAndAfterSync;

    /// <summary>
    /// The page's headline for a disable that leaves a sign-out owed, built from what the run's steps came to:
    /// where the account is disabled, then what became of its sign-out - made, not made, or not confirmed.
    /// It says "disabled" only of the side that is, and "NOT signed out" only when that is known.
    /// </summary>
    /// <param name="onPremisesDisableNotConfirmed">
    /// Whether the on-premises disable was sent, ended in an error and could not be read back: the account is
    /// then said to be neither disabled nor not disabled on-premises, and what to do about it is said.
    /// </param>
    /// <param name="cloudDisableNotConfirmed">The same for this run's own disable of a cloud account that is not synced.</param>
    public static string Headline(
        string displayName, SecondSignOutState state, RevokeOutcome revoke, bool synced = true, bool disabledOnPremises = true,
        bool onPremisesDisableNotConfirmed = false, bool cloudDisableNotConfirmed = false)
    {
        var where = onPremisesDisableNotConfirmed
            ? $"Whether account {displayName} was disabled on-premises is NOT confirmed"
            : disabledOnPremises
                ? $"Account {displayName} is disabled on-premises"
                : $"Account {displayName} is NOT disabled on-premises - its cloud account is disabled";
        var signOut = state == SecondSignOutState.Owed ? ". NOT COMPLETE in the cloud"
            : revoke == RevokeOutcome.Undetermined ? ", and whether it was signed out is NOT confirmed"
            : ", and it is NOT signed out";
        return $"{where}{signOut}: {For(state, revoke, synced, cloudDisableNotConfirmed)}"
            + (onPremisesDisableNotConfirmed ? $" {CheckOnPremises}" : "");
    }

    public static string OwedFor(
        string upn, SecondSignOutState state, RevokeOutcome revoke, bool synced = true, bool cloudDisableNotConfirmed = false) =>
        $"{(state == SecondSignOutState.Owed ? "Second sign-out" : "Sign-out")} owed for {upn}. {For(state, revoke, synced, cloudDisableNotConfirmed)}";

    /// <summary>A run that sent nothing: why, that no session was ended by it, and that the sign-out stays owed.</summary>
    public static string StillOwed(string reason) =>
        $"{reason.Trim().TrimEnd('.')}. Nothing was sent, so no session was ended by this run; the sign-out is still owed.";

    /// <summary>The cloud account a revoke went to, named by itself, for a run whose on-premises name is not its name.</summary>
    public static string SentTo(CloudAccount cloud) =>
        $"The revoke went to the cloud account {cloud.Named}, object id {cloud.ObjectId}.";

    /// <summary>What a page says of a disable whose cloud account could not be read, once its owed sign-out is done.</summary>
    public static string SettledAfterUnreadCloud(string displayName) =>
        $"The disable of account {displayName} ran while its cloud account could not be read; the sign-out that left owed is now done (see above). What the disable did on-premises is in its steps, as it left them.";

    /// <summary>
    /// The disable's warning once a revoke after an unread cloud was made and more is still owed: the sign-out it said
    /// was owed now is made, and what is owed next is the follow-up's own notice.
    /// </summary>
    public static string SignedOutAfterUnreadCloud(string displayName) =>
        $"The disable of account {displayName} ran while its cloud account could not be read; its cloud account has now been signed out, and what is still owed is said above. What the disable did on-premises is in its steps, as it left them.";

    /// <summary>A revoke of another cloud object than the one a disable left a sign-out owed for: it does not settle that one.</summary>
    public static string AnotherObject(string? signedOut, string owedFor) =>
        $"This run signed out cloud object {signedOut ?? "(unknown)"}; the sign-out the disable left owed is for cloud object {owedFor}, and it is STILL OWED.";

    public static string Done(string upn) =>
        $"The cloud shows {upn} disabled and its sign-in sessions were revoked: {WhatARevokeDoes}. The sign-out is done.";

    /// <summary>
    /// A revoke made while the cloud still shows the account enabled: made, and not the last one owed. Never
    /// "done".
    /// </summary>
    /// <summary>A revoke made whose account, read again after it, is not as the plan found it: the sign-out stays owed.</summary>
    public static string RevokedNotSettled(string upn, string why) =>
        $"The sign-in sessions of {upn} were revoked, but read again after the revoke {why.Trim().TrimEnd('.')}, so the sign-out is STILL OWED: "
        + $"once the account is disabled, use {Control} again.";

    public static string SignedOutNowStillOwed(string upn, bool synced) => synced
        ? $"{upn} is disabled on-premises and the cloud still shows it enabled. Its sign-in sessions were revoked now: {WhatARevokeDoes}. "
          + "A further sign-out is STILL OWED once the cloud shows the account disabled: until the next directory sync the cloud account stays enabled, and new sign-in may remain possible."
        : $"{upn} is disabled on-premises and its cloud account is still enabled. Its sign-in sessions were revoked now: {WhatARevokeDoes}. "
          + "The cloud account is not synced from on-premises, so no sync will disable it: it is NOT disabled in the cloud, new sign-in may remain possible, and a sign-out is STILL OWED once it is disabled there.";

    /// <summary>
    /// What confirming Sign out again will do for the account as it stands: the sentence the page shows before
    /// the operator confirms, one for each state in which a revoke is sent.
    /// </summary>
    public static string WillDo(SignOutPlanKind kind, string upn, bool synced) => kind switch
    {
        SignOutPlanKind.CompleteTheSignOut =>
            $"The cloud shows {upn} disabled. Confirm to revoke its sign-in sessions: {WhatARevokeDoes}. That completes the sign-out.",
        SignOutPlanKind.SignOutNowStillOwed when synced =>
            $"{upn} is disabled on-premises and the cloud still shows it enabled. Confirm to revoke its sign-in sessions now: {WhatARevokeDoes}. A further sign-out stays owed until the cloud shows the account disabled.",
        SignOutPlanKind.SignOutNowStillOwed =>
            $"{upn} is disabled on-premises and its cloud account, which is not synced from on-premises, is still enabled. Confirm to revoke its sign-in sessions now: {WhatARevokeDoes}. The cloud account stays enabled, and a sign-out stays owed, until it is disabled in Entra ID.",
        SignOutPlanKind.SignOutEnabledOnPremises =>
            $"The cloud shows {upn} disabled, but the account is ENABLED on-premises: {EnabledOnPremisesMeans(synced)}. Confirm to revoke its sign-in sessions now: {WhatARevokeDoes}. That does not complete the sign-out - disable the account again, then sign it out again.",
        _ => "",
    };

    /// <summary>The state an account was read in, as the sentence a run that sends a revoke opens with.</summary>
    public static string StateFor(SignOutPlanKind kind, string upn) => kind switch
    {
        SignOutPlanKind.CompleteTheSignOut => $"The cloud shows {upn} disabled.",
        SignOutPlanKind.SignOutNowStillOwed => $"{upn} is disabled on-premises and the cloud still shows it enabled.",
        SignOutPlanKind.SignOutEnabledOnPremises => $"The cloud shows {upn} disabled, and the account is ENABLED on-premises.",
        _ => "",
    };

    /// <summary>
    /// What an account that is enabled on-premises means for a cloud account shown disabled: a sync that joins
    /// the two undoes the cloud's state; without one the cloud stays as it is and the account still works on-premises.
    /// </summary>
    public static string EnabledOnPremisesMeans(bool synced) => synced
        ? "the next directory sync will re-enable it in the cloud"
        : "it can still sign in on-premises (its cloud account is not synced from it, so the cloud stays disabled)";

    /// <summary>
    /// A revoke made for an account the cloud shows disabled and the directory shows enabled: the sessions are
    /// revoked, and the account is not disabled where it counts. Never "done".
    /// </summary>
    public static string SignedOutEnabledOnPremises(string upn, bool synced) =>
        $"The cloud shows {upn} disabled and its sign-in sessions were revoked: {WhatARevokeDoes}. But the account is ENABLED on-premises: {EnabledOnPremisesMeans(synced)}. "
        + "This sign-out is NOT the last one owed: disable the account again, then sign it out again.";

    /// <summary>An account that is not disabled anywhere: the control signs out a disabled account, and is no general sign-out.</summary>
    public static string NotDisabled(string upn) =>
        $"{upn} is not disabled: it is enabled on-premises and in the cloud. Nothing was sent. {Control} signs out an account that has been disabled; disable it first.";

    /// <summary>
    /// The same for an account with no on-premises half. No sync is spoken of, since none concerns it - and it
    /// is not told to "disable it first" here, because this module disables on-premises accounts and cannot
    /// disable this one: it says where the account can be disabled.
    /// </summary>
    public static string NotDisabledCloudOnly(string upn) =>
        $"{upn} is not disabled: its cloud account is enabled, and it has no on-premises account. Nothing was sent. "
        + $"Emergency Disable cannot disable an account that exists only in the cloud: disable it in Entra ID, then use {Control} to revoke its sessions.";
}

/// <summary>What became of one revoke of sign-in sessions.</summary>
public enum RevokeOutcome
{
    /// <summary>Entra ID answered that the sessions were revoked.</summary>
    Revoked,

    /// <summary>No revoke was called for: the run had no cloud account of this one to sign out.</summary>
    NotAttempted,

    /// <summary>The request provably never left: no token for it, or no connection to send it on. Nothing can have been revoked.</summary>
    NotSent,

    /// <summary>Entra ID answered that the request was not carried out (a 4xx). Nothing was revoked.</summary>
    Refused,

    /// <summary>
    /// No answer was received, or the answer was a server failure that does not say whether the revoke was made:
    /// the sessions may or may not have been revoked.
    /// </summary>
    Undetermined
}

/// <summary>What a run says of a revoke that did not come back as made, one sentence per case.</summary>
public static class SessionRevokeText
{
    public static string NotSent(string cause) =>
        $"The revoke was not sent: {cause.Trim().TrimEnd('.')}. Nothing was revoked.";

    public static string Refused(int status, string? graphError) =>
        $"Entra ID refused the revoke ({status}{(string.IsNullOrWhiteSpace(graphError) ? "" : $": {graphError}")}). Nothing was revoked.";

    public static string Unanswered(string cause) =>
        $"Whether the sessions were revoked could not be confirmed: no answer was received ({cause.Trim().TrimEnd('.')}).";

    public static string SuccessWithoutTrue(int status) =>
        $"Whether the sessions were revoked could not be confirmed: Entra ID answered {status} without the action's answer that they were (value true).";

    public static string AnsweredWithoutSaying(int status, string? graphError) =>
        $"Whether the sessions were revoked could not be confirmed: Entra ID answered {status}{(string.IsNullOrWhiteSpace(graphError) ? "" : $" ({graphError})")}, which does not say whether the revoke was made.";
}

/// <summary>
/// What a step says of a write that ended in an error once it had been sent. An error then does not say that
/// the write was not made, so the state is read back and the step says what the read showed: found as asked,
/// the write is made and the error is kept beside it; found as it was, the write failed; not readable, the
/// step is not confirmed - neither made nor failed. A password reset cannot be read back.
/// </summary>
public static class ReadBackText
{
    /// <summary>The status of a step whose write was sent and whose outcome is not known.</summary>
    public const string NotConfirmed = "NOT CONFIRMED";

    private static string Said(string error) => $"{error.Trim().TrimEnd('.')}.";

    private static string FoundInPlace(string inPlace, string error) =>
        $"Found in place after an error: {inPlace}. The error: {Said(error)}";

    private static string NotInPlace(string error, string asItWas) =>
        $"{Said(error)} Read back after the error: {asItWas}.";

    private static string Unreadable(string error, string whether, string notRead, string toDo) =>
        $"{Said(error)} Whether {whether} is NOT confirmed: it could not be read back ({notRead.Trim().TrimEnd('.')}). {toDo}";

    /// <summary>Why a write is not read back when no controller was located to send it to: any other may not yet show it.</summary>
    public const string NoWriteController =
        "no domain controller was located for the write, so it cannot be read back from the one that took it, and another may not yet show it";

    public static string DisableFoundInPlace(string error) => FoundInPlace("the account is disabled on-premises", error);

    public static string DisableNotInPlace(string error) => NotInPlace(error, "the account is still enabled on-premises");

    public static string DisableNotConfirmed(string error, string notRead) =>
        Unreadable(error, "the account was disabled on-premises", notRead, SecondSignOutText.CheckOnPremises);

    public static string MoveFoundInPlace(string lockdownOu, string error) => FoundInPlace($"the account is in {lockdownOu}", error);

    /// <summary>A move read back where it was: the move that was sent may still finish, so it is not confirmed either way.</summary>
    public static string MoveNotYetInPlace(string error, string whereItIs) =>
        $"{Said(error)} Read back after the error: the account is not yet in the lockdown OU - it is at {whereItIs}. Whether it was moved is NOT confirmed: "
        + "the move that was sent may still finish. Check where the account is: outside the lockdown OU it may still be re-enabled through routine delegation.";

    public static string MoveNotConfirmed(string error, string notRead) =>
        Unreadable(error, "the account was moved to the lockdown OU", notRead,
            "Check where the account is: outside the lockdown OU it may still be re-enabled through routine delegation.");

    /// <summary>A password reset the directory did not answer: nothing can be read back, so it is not confirmed.</summary>
    /// <param name="answered">
    /// Whether the directory answered with an error that names no refusal, rather than not answering: neither shows
    /// that the reset was not made.
    /// </param>
    public static string ResetNotConfirmed(string error, bool answered = false) =>
        $"{Said(error)} {(answered ? "The password reset ended in an error that does not show whether it was made" : "The directory did not answer the password reset")}, and a reset cannot be read back: whether the password was reset is NOT confirmed. Run the disable again to reset it.";

    /// <summary>
    /// A cloud disable whose answer was lost, read back once: one read may show the account as it was before the
    /// write, or before a write still in flight, so what it observed is said and the disable is not confirmed.
    /// </summary>
    public static string CloudDisableObserved(string error, bool foundEnabled) =>
        $"{Said(error)} Read back after the error: the cloud account was found {(foundEnabled ? "still enabled" : "disabled")}. "
        + (foundEnabled
            ? "Whether the disable failed is NOT confirmed: the write that was sent may still land. Check it in Entra ID, and disable it there if it is still enabled."
            : "That this run disabled it is NOT confirmed: one read can show a state from before the write. Check it in Entra ID, and disable it there if it is enabled.");

    public static string CloudDisableNotConfirmed(string error, string notRead) =>
        Unreadable(error, "the cloud account was disabled", notRead, "Check it in Entra ID, and disable it there if it is still enabled.");
}

/// <summary>
/// The cloud account a run writes to: the object Entra ID holds for this account, addressed by its object id -
/// with what names it to a person who has to say whether it is this account's.
/// </summary>
public sealed record CloudAccount(
    string ObjectId, bool Enabled, bool IsSynced,
    string? DisplayName = null, string? UserPrincipalName = null, DateTimeOffset? Created = null,
    // For a synced account, the distinguished name Entra ID reports for the on-premises account it is synced from.
    string? OnPremisesDistinguishedName = null)
{
    /// <summary>The account as an operator is shown it: its display name, its user principal name and the day it was created.</summary>
    public string Named =>
        $"{(string.IsNullOrWhiteSpace(DisplayName) ? "(no display name)" : DisplayName)} <{(string.IsNullOrWhiteSpace(UserPrincipalName) ? "no user principal name" : UserPrincipalName)}>, "
        + (Created is { } at
            ? $"created {at.UtcDateTime.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture)}"
            : "creation date not reported");
}

/// <summary>What a run does with a cloud account that is matched to the on-premises account by its name only.</summary>
public enum NameOnlyMatchRule
{
    /// <summary>Shown to the operator before the run, and written only when the operator includes it by an explicit tick.</summary>
    Offered,

    /// <summary>Never written: the on-premises steps run, and the run is incomplete.</summary>
    NeverTouched,

    /// <summary>Written without asking the operator.</summary>
    WrittenWithoutAsking
}

/// <summary>
/// The cloud side of an account as the operator was shown it before confirming a run: how it was found, which
/// object, and - for an account matched by its name only - whether the operator included it. A run writes in
/// the cloud only what this says, and only to the object it names.
/// </summary>
/// <param name="CloudDisableConfirmed">
/// Whether what was shown included disabling the cloud account itself - shown not synced. A run that would now
/// disable it, the account being not synced at the write, is a plan that changed unless this is set.
/// </param>
public sealed record CloudConfirmation(CloudLookupKind Kind, string? ObjectId, bool NameOnlyMatchIncluded, bool CloudDisableConfirmed = false)
{
    /// <summary>Nothing was shown, so nothing in the cloud was confirmed and nothing is written there.</summary>
    public static readonly CloudConfirmation Nothing = new(CloudLookupKind.Unreadable, null, false);

    /// <summary>What the operator confirmed, from what the page showed and the tick it offered for a match by name only.</summary>
    public static CloudConfirmation Of(CloudLookup? shown, bool nameOnlyMatchIncluded) => shown is null
        ? Nothing
        : new(shown.Kind, shown.Account?.ObjectId, nameOnlyMatchIncluded && shown.Kind == CloudLookupKind.MatchedByName,
            shown.Account is { IsSynced: false });
}

/// <summary>
/// How the cloud side of an account stands for a run. It decides what is written in the cloud and what the
/// run says of it. Whatever it finds, the on-premises steps run - a cloud state that cannot be read at all
/// included: then nothing is written in the cloud and the run is incomplete (<see cref="CloudStateUnreadableRule"/>).
/// </summary>
public enum CloudLookupKind
{
    /// <summary>The cloud object carries this account's on-premises SID, or is the object the lookup bound the account to.</summary>
    Bound,

    /// <summary>
    /// The tenant's account under this account's exact name, with no on-premises identifier on it. Nothing
    /// but the name ties it to this account, so whether it is written is not the lookup's to say
    /// (<see cref="NameOnlyMatchRule"/>): at a write this kind stands only for a match the run may write.
    /// </summary>
    MatchedByName,

    /// <summary>
    /// A cloud account matched by its name only that the run does not write: the operator did not include
    /// it, or the rule never touches one. Nothing is written to it, and the run is incomplete.
    /// </summary>
    NameOnlyNotIncluded,

    /// <summary>
    /// What Entra ID holds at the write is not what the operator was shown and confirmed - another object,
    /// or found another way. Nothing is written in the cloud, and the run says the plan changed.
    /// </summary>
    PlanChanged,

    /// <summary>
    /// More than one cloud account carries this account's own on-premises SID: which is this account's cannot
    /// be said, so none is written - and their sessions stand, which is owed by hand.
    /// </summary>
    SeveralUnderTheSid,

    /// <summary>
    /// A cloud account is there under the name and it is not shown to be this account's - it carries another
    /// on-premises SID, which is positive evidence that it is another account's. Nothing is written to it,
    /// and the run is incomplete.
    /// </summary>
    NotTouched,

    /// <summary>
    /// A cloud account matched by its name only that is synced from on-premises, and the on-premises account it is
    /// synced from is not shown to be this one: it could not be put to the protection check, so nothing is written
    /// to it, and the run is incomplete with a sign-out owed now.
    /// </summary>
    SourceNotEstablished,

    /// <summary>Entra ID holds no account for this one: there is nothing to do in the cloud.</summary>
    None,

    /// <summary>The cloud state could not be read at all.</summary>
    Unreadable
}

/// <summary>
/// What a run found for the cloud side: the account when there is one to write to, and what the run says of
/// how it was found - or why there is none.
/// </summary>
public sealed record CloudLookup(CloudLookupKind Kind, CloudAccount? Account, string? Detail);

/// <summary>What a run says of the cloud side when it is not the plain case of an account bound by its sync anchor.</summary>
public static class CloudLookupText
{
    public static string MatchedByName(string upn) =>
        $"The cloud account was matched by its name ({upn}), not by its sync anchor: Entra ID reports no on-premises identifier for it.";

    public const string AnotherAccounts =
        "The cloud account under this name carries another on-premises account's SID, so it belongs to that account and is NOT touched.";

    public const string NotComparable =
        "The cloud account under this name carries an on-premises identifier that could not be compared with this account's, so it is NOT touched.";

    /// <summary>A cloud object that carries this account's SID and is not the object the lookup bound the account to.</summary>
    public static string IdentifiersDisagree(string foundObjectId, string boundObjectId) =>
        $"The cloud account found under this account's on-premises SID (object id {foundObjectId}) is not the object the lookup bound the account to "
        + $"(object id {boundObjectId}): the SID and the object id disagree, so neither is touched.";

    /// <summary>A synced cloud account under the name whose on-premises source is not shown to be this account.</summary>
    public static string SourceNotEstablished(CloudAccount found) =>
        $"A cloud account under this name was found ({found.Named}; object id {found.ObjectId}). It is synced from on-premises, Entra ID reports no SID for it, "
        + (found.OnPremisesDistinguishedName is { Length: > 0 } source
            ? $"and the distinguished name it reports as its source ({source}) is no stable identifier - a name can be reused"
            : "and Entra ID does not report which on-premises account it is synced from")
        + ": it is not shown to be this one and could not be put to the protection check, so it is NOT touched.";

    /// <summary>The cloud account read again just before the revoke, and no longer shown to be this account's: nothing is sent to it.</summary>
    public static string ContradictedBeforeTheRevoke(CloudAccount found, string? why) =>
        $"Read again just before the revoke, the cloud account ({found.Named}; object id {found.ObjectId}) is no longer shown to be this account's"
        + (string.IsNullOrWhiteSpace(why) ? "" : $" ({why.Trim().TrimEnd('.')})")
        + ", so its sessions were NOT revoked and nothing was written in the cloud.";

    /// <summary>What is owed after such a read: this person's sessions were not revoked anywhere.</summary>
    public const string OwedAfterAContradiction =
        "A sign-out is OWED NOW: find this person's cloud account in Entra ID and revoke its sessions there, or look the account up again and use "
        + SecondSignOutText.Control + ".";

    /// <summary>The cloud disable of an account shown synced and found no longer synced just before the revoke: not made, and why.</summary>
    public const string NoLongerSyncedAtTheRevoke =
        "Not made: read again just before the revoke, the cloud account is no longer synced from on-premises, so no directory sync will disable it, "
        + "and the direct disable it now needs was not what was confirmed. It is still ENABLED until it is disabled in Entra ID.";

    public const string NotTheBoundObject =
        "The cloud account found for this account is not the one its lookup bound it to, so it is NOT touched.";

    /// <summary>How a cloud account matched by the object id its lookup bound it to, not by a SID, was found.</summary>
    public const string BoundByObjectId = "found by the cloud object id this account's lookup bound it to (no on-premises SID was compared)";

    /// <summary>What a run that writes a match by name only adds to how it was matched: who decided it.</summary>
    public const string NameOnlyMatchConfirmed = "The operator was shown this cloud account and included it before the run.";

    /// <summary>A cloud account matched by its name only that the run did not write, named so a person can find it.</summary>
    public static string NameOnlyNotIncluded(CloudAccount found) =>
        $"A cloud account under this name was found ({found.Named}; object id {found.ObjectId}). Nothing ties it to this account but its name, "
        + "it was not included when the run was confirmed, and it is NOT touched.";

    /// <summary>
    /// What Entra ID holds at the write is not what was shown and confirmed: nothing is written in the cloud,
    /// and the run says what is there now.
    /// </summary>
    public static string PlanChanged(CloudLookup found) =>
        "What Entra ID holds for this account is not what was shown when the run was confirmed, so nothing is written in the cloud. Found now: "
        + found.Kind switch
        {
            CloudLookupKind.Bound when found.Account is { } bound =>
                $"a cloud account that carries this account's on-premises SID ({bound.Named}; object id {bound.ObjectId}).",
            CloudLookupKind.MatchedByName when found.Account is { } byName =>
                $"a cloud account matched by its name only ({byName.Named}; object id {byName.ObjectId}).",
            _ => found.Detail ?? "nothing that was shown.",
        };

    /// <summary>The same object, now not synced: a run would disable it in the cloud, which was not confirmed.</summary>
    public static string PlanChangedToADisable(CloudAccount found) =>
        "What Entra ID holds for this account is not what was shown when the run was confirmed, so nothing is written in the cloud. Found now: "
        + $"the same cloud account ({found.Named}; object id {found.ObjectId}), no longer synced from on-premises, so a run would also disable it in the cloud - which was not confirmed.";

    /// <summary>What to do about a cloud account a run did not write, by why it did not.</summary>
    public static string WhatToDo(CloudLookupKind kind) => kind switch
    {
        CloudLookupKind.PlanChanged =>
            "Look the account up again: the page shows what Entra ID holds now, and the run can be confirmed and made again for the cloud.",
        CloudLookupKind.NameOnlyNotIncluded =>
            "If that cloud account is this person's, disable it and sign it out in Entra ID - or look the account up again and include it.",
        CloudLookupKind.SeveralUnderTheSid =>
            "Find the accounts that carry this SID in Entra ID: disable those that are this person's and revoke their sessions there.",
        CloudLookupKind.SourceNotEstablished =>
            "A sign-out is OWED BY HAND: find which on-premises account that cloud account is synced from; if it is this person's, revoke its sessions in Entra ID - " + SecondSignOutText.Control + " will not act on it.",
        CloudLookupKind.Unreadable => CloudStateUnreadableRule.WhatToDo,
        _ => WhatToDoNotTouched,
    };

    /// <summary>
    /// What a run says of a cloud step it did not make because there was no cloud account for it to write:
    /// that it was not made, and why - the reason the lookup gave, which differs with what was found.
    /// </summary>
    public static string NotMade(CloudLookup lookup) => $"Not made. {lookup.Detail}";

    /// <summary>
    /// What a disable owes when it wrote nothing in the cloud, by what it found there. None found: nothing.
    /// Several accounts under this account's own SID: a sign-out by hand. An account that is not shown to be
    /// this account's: not known. A cloud account that could not be read was neither disabled nor signed out:
    /// a sign-out now. And nothing for an account this run did not disable on-premises.
    /// </summary>
    public static SecondSignOutState OwedWithNothingWritten(CloudLookupKind kind, bool disabledOnPremises) => kind switch
    {
        _ when !disabledOnPremises => SecondSignOutState.NotNeeded,
        CloudLookupKind.None => SecondSignOutState.NotNeeded,
        CloudLookupKind.SeveralUnderTheSid => SecondSignOutState.OwedByHand,
        CloudLookupKind.SourceNotEstablished => SecondSignOutState.OwedByHand,
        CloudLookupKind.Unreadable => SecondSignOutState.OwedNow,
        _ => SecondSignOutState.NotKnown,
    };

    /// <summary>
    /// The cloud side as the operator is shown it before confirming: which cloud account a run will act on and
    /// how it was found, or why it will act on none.
    /// </summary>
    public static string Shown(CloudLookup? shown, NameOnlyMatchRule rule) => shown switch
    {
        null => "Cloud account: not looked up. Nothing will be written in the cloud.",
        { Kind: CloudLookupKind.Bound, Account: { } bound } =>
            $"Cloud account: {bound.Named} (object id {bound.ObjectId}; {(bound.IsSynced ? "synced" : "not synced")}), "
            + $"{(shown.Detail == BoundByObjectId ? BoundByObjectId : "found by this account's on-premises SID")}.",
        { Kind: CloudLookupKind.MatchedByName, Account: { } byName } =>
            $"Cloud account found by NAME ONLY: {byName.Named} (object id {byName.ObjectId}; {(byName.IsSynced ? "synced" : "not synced")}). "
            + "Nothing but its name ties it to this account. "
            + rule switch
            {
                NameOnlyMatchRule.Offered => "It is written only if you include it below; left out, it is not touched and the run is incomplete.",
                NameOnlyMatchRule.NeverTouched => "It will NOT be touched, and the run will be incomplete.",
                _ => "It will be written as this account's.",
            },
        { Kind: CloudLookupKind.None } none => $"Cloud account: none found. {none.Detail}",
        { Kind: CloudLookupKind.Unreadable } unread =>
            $"Cloud account: could not be read. {unread.Detail} A disable now runs the on-premises steps and writes nothing in the cloud: "
            + "the cloud account is NOT disabled or signed out, and a sign-out is owed at once. Look the account up again to see whether Entra ID answers.",
        { } other => $"Cloud account: nothing will be written to it. {other.Detail}",
    };

    /// <summary>
    /// What a disable will do in the cloud for the plan shown, as the lines of its confirmation: exactly that,
    /// and nothing it does not hold.
    /// </summary>
    public static IReadOnlyList<string> WillDoInTheCloud(CloudLookup? shown, bool nameOnlyMatchIncluded, NameOnlyMatchRule rule)
    {
        var writes = shown is { Account: not null } && shown.Kind switch
        {
            CloudLookupKind.Bound => true,
            CloudLookupKind.MatchedByName => rule == NameOnlyMatchRule.WrittenWithoutAsking
                || (rule == NameOnlyMatchRule.Offered && nameOnlyMatchIncluded),
            _ => false,
        };

        if (!writes)
        {
            return shown switch
            {
                { Kind: CloudLookupKind.MatchedByName, Account: { } leftOut } =>
                    [$"NOT touch the cloud account {leftOut.Named}, matched to this account by name only: the run will be INCOMPLETE"],
                { Kind: CloudLookupKind.Unreadable } =>
                    ["Nothing in the cloud: the cloud account could not be read, so it will NOT be disabled or signed out, and the run will be INCOMPLETE with a sign-out owed at once"],
                { Kind: CloudLookupKind.None } => ["Nothing in the cloud: no cloud account was found"],
                { Kind: CloudLookupKind.SeveralUnderTheSid } =>
                    ["Nothing in the cloud: several cloud accounts carry this account's SID and none will be touched, so the run will be INCOMPLETE"],
                { Kind: CloudLookupKind.SourceNotEstablished } =>
                    ["Nothing in the cloud: the cloud account under this name is synced from an on-premises account that is not shown to be this one, so it will NOT be disabled or signed out, and the run will be INCOMPLETE with a sign-out owed by hand"],
                null => ["Nothing in the cloud: the cloud account was not looked up"],
                _ => ["Nothing in the cloud: the cloud account found is not shown to be this account's, and the run will be INCOMPLETE"],
            };
        }

        var written = shown!.Account!;
        return
        [
            $"Revoke the sign-in sessions of the cloud account {written.Named} (refresh tokens and session cookies; access already issued can last until it expires)",
            written.IsSynced
                ? "Leave its cloud disable to the next directory sync: Entra ID refuses a direct disable of a synced account"
                : "Disable that cloud account",
        ];
    }

    /// <summary>
    /// What "none found" leaves open, said with every such answer: the lookup knows what this app found in the
    /// tenant it reads, not that the person has no cloud account - one under another name, or a deleted one,
    /// gives the same answers.
    /// </summary>
    public const string NotCovered =
        "Nothing was done in the cloud. A cloud account this person has under another name, or a deleted one, is not covered: check Entra ID.";

    /// <summary>
    /// No cloud account was FOUND for this one - by the object the lookup bound it to, or by its name alone -
    /// in the tenant the module's Graph credential reads. It is what the lookup found, and no more than that.
    /// </summary>
    public static string NoCloudAccount(string upn, bool byObjectId, string tenant) => byObjectId
        ? $"No cloud account was found for {upn} in {tenant}: Entra ID does not hold the object the lookup bound it to. {NotCovered}"
        : $"No cloud account was found under the name {upn} in {tenant}; it was looked for by that name only. {NotCovered}";

    /// <summary>The same, from both answers: none found under this account's on-premises SID, and none under its name.</summary>
    public static string NoCloudAccountBySidOrName(string upn, string tenant) =>
        $"No cloud account was found for this account in {tenant}: none under its on-premises SID and none under the name {upn}. {NotCovered}";

    /// <summary>A search by on-premises SID that was not answered in full: the cloud state is not known.</summary>
    public static string SidSearchNotAnswered(string reason) =>
        $"The search of Entra ID for this account's on-premises SID was not answered: {reason.Trim().TrimEnd('.')}.";

    public const string MoreThanOneUnderTheSid =
        "Entra ID holds more than one account under this account's on-premises SID, so which is this account's cannot be said and none is touched.";

    public const string ListedAndThenNotFound =
        "Entra ID listed a cloud account under this account's on-premises SID and then answered that it holds no such object.";

    /// <summary>What to do about a cloud account a run did not touch: only a person can say whose it is.</summary>
    public const string WhatToDoNotTouched =
        "Check it in Entra ID: a cloud account that is this person's is to be disabled and its sessions revoked there; for one that is another person's, nothing more is owed in the cloud for this account.";

    /// <summary>The result of a disable whose on-premises steps are done and whose cloud side was left untouched.</summary>
    public static string Incomplete(string detail, CloudLookupKind kind = CloudLookupKind.NotTouched) =>
        $"INCOMPLETE: the account is disabled on-premises. {detail} {WhatToDo(kind)}";
}

/// <summary>
/// The rule for a cloud state that cannot be read at all: the on-premises steps run as for any account, nothing
/// is written or sent in the cloud, and the run is incomplete - never a success - with a sign-out owed now.
/// </summary>
/// <remarks>
/// "Cannot be read" is not an answer about the account - it is no Graph credential for the module, or no usable
/// answer to the first look at the cloud (a throttled or failed request, a timeout, an answer that does not say
/// whether the account is synced, a search by SID that was not answered). No cloud write is made on a state that
/// was not read. The authorization re-check and the protection check still refuse before anything is written.
/// The rule's words are stated once, here, so that the page, the rows and the mail say the same.
/// </remarks>
public static class CloudStateUnreadableRule
{
    /// <summary>What a run says of a cloud account it could not read: why, and that nothing was done to it.</summary>
    public static string NotRead(string? cause) =>
        $"The cloud account could not be read ({(string.IsNullOrWhiteSpace(cause) ? "no answer" : cause.Trim().TrimEnd('.'))}), "
        + "so it was NOT disabled and its sign-in sessions were NOT revoked: nothing was written or sent in the cloud.";

    /// <summary>What to do about it: a sign-out is owed now, by this page once Entra ID answers or by hand.</summary>
    public const string WhatToDo =
        "A sign-out is OWED NOW: use " + SecondSignOutText.Control + " once Entra ID answers, or disable the cloud account and revoke its sessions in Entra ID by hand.";

    /// <summary>The row of the module's Graph credential when it could not be had: the cloud cannot be read without it.</summary>
    public static string NoCredential(string unavailable) =>
        $"{unavailable.Trim().TrimEnd('.')}. Without it the cloud account cannot be read: the on-premises steps run and nothing is written in the cloud.";
}

/// <summary>
/// How one run of Sign out again ended. <see cref="Done"/> and <see cref="SignedOutNowStillOwed"/> revoked
/// sessions; only <see cref="Done"/> leaves nothing owed.
/// </summary>
public enum SecondSignOutOutcome
{
    /// <summary>The ticket, the protection check or the module's Graph secret stopped it.</summary>
    Refused,

    /// <summary>
    /// A check, not a run: the account's state was read, a revoke would be sent, and nothing has been - the
    /// message is what confirming will do.
    /// </summary>
    AwaitingConfirmation,
    CloudStateUnreadable,
    CloudAccountNotFound,
    CloudAccountNotBound,

    /// <summary>The cloud account is matched by its name only and the run may not write it: not included by the operator, or never touched by rule.</summary>
    CloudAccountNotIncluded,

    /// <summary>What Entra ID holds at the confirmed run is not what the check showed: nothing is sent.</summary>
    CloudPlanChanged,

    /// <summary>The account's on-premises state could not be read, whatever the cloud shows: nothing is sent.</summary>
    OnPremisesStateUnreadable,

    /// <summary>The account is enabled in the cloud and on-premises (or has no on-premises half): there is no disable to follow.</summary>
    AccountNotDisabled,

    /// <summary>The revoke was never sent; nothing was written.</summary>
    RevokeNotSent,

    /// <summary>Entra ID answered the revoke, and refused it.</summary>
    RevokeFailed,

    /// <summary>The revoke was sent and not answered: the sessions may or may not have been revoked.</summary>
    RevokeUndetermined,

    /// <summary>
    /// Sessions were revoked while the cloud still shows the account enabled - it is disabled on-premises - so
    /// a further sign-out stays owed.
    /// </summary>
    SignedOutNowStillOwed,

    /// <summary>
    /// Sessions were revoked with the cloud showing the account disabled - and the account is ENABLED
    /// on-premises: it has to be disabled again, and this is not the last sign-out owed.
    /// </summary>
    SignedOutEnabledOnPremises,

    /// <summary>Sessions were revoked with the account disabled in the cloud and, where it has an on-premises half, there.</summary>
    Done
}

public sealed record SecondSignOutResult(
    SecondSignOutOutcome Outcome,
    string Message,
    // Attempted only when a revoke was sent; the runs that stop before it mail nobody.
    SecurityNotificationOutcome Notification = SecurityNotificationOutcome.NotAttempted,
    // For a check that awaits confirmation: the cloud account it read and how it is matched - what the
    // operator is shown, and what the confirmed run is then held to.
    CloudLookup? Cloud = null,
    // For a run that sent a revoke: the cloud object it was sent to, and the tenant of its id.
    string? CloudObjectId = null,
    string? CloudTenant = null)
{
    public bool Done => Outcome == SecondSignOutOutcome.Done;

    /// <summary>
    /// Whether this run settles a sign-out owed for the cloud object a disable acted on: done, and sent to that same
    /// object in that same tenant. A disable that acted on no cloud object leaves its owed sign-out to whichever
    /// object is this account's.
    /// </summary>
    public bool SettlesTheSignOutOwedFor(string? objectId, string? tenant) => Done && RevokedTheObject(objectId, tenant);

    /// <summary>Whether this run's revoke went to that cloud object in that tenant - or no object is named.</summary>
    public bool RevokedTheObject(string? objectId, string? tenant) =>
        objectId is null
        || (string.Equals(objectId, CloudObjectId, StringComparison.OrdinalIgnoreCase)
            && string.Equals(tenant ?? "", CloudTenant ?? "", StringComparison.OrdinalIgnoreCase));

    /// <summary>Whether this run revoked the account's sessions, done or not.</summary>
    public bool SessionsRevoked => Outcome is SecondSignOutOutcome.Done or SecondSignOutOutcome.SignedOutNowStillOwed
        or SecondSignOutOutcome.SignedOutEnabledOnPremises;
}

/// <summary>
/// What Sign out again would do for an account as it stands: refuse, complete the sign-out, sign out now with
/// more owed, or sign out an account the cloud shows disabled whose on-premises state does not bear that out.
/// </summary>
public enum SignOutPlanKind
{
    Refuse,
    CompleteTheSignOut,
    SignOutNowStillOwed,
    SignOutEnabledOnPremises
}

/// <summary>
/// The states of an account read for Sign out again, and what follows from them. <see cref="Cloud"/> is the
/// cloud account a revoke goes to, set unless the plan is to refuse; <see cref="Outcome"/> is the refusal when
/// it is, and otherwise how the run ends once its revoke is made; <see cref="Text"/> is the refusal when it is,
/// and otherwise what confirming will do.
/// </summary>
public sealed record SignOutPlan(
    SignOutPlanKind Kind,
    CloudAccount? Cloud,
    SecondSignOutOutcome Outcome,
    string Step,
    string Text,
    // Set when the cloud account was matched by its name and not by its sync anchor: what the run says of that.
    string? MatchedByName = null)
{
    /// <summary>The state the account was read in, as one sentence: what a run that sends a revoke says before what became of it.</summary>
    public string State { get; init; } = "";

    /// <summary>What the run says once its revoke is made.</summary>
    public string Revoked { get; init; } = "";

    /// <summary>The on-premises account as it was read, for the notice: null for an account with no on-premises half.</summary>
    public string? OnPremises { get; init; }

    /// <summary>The cloud lookup as it was read, before it was held to any confirmation: what a check shows the operator.</summary>
    public CloudLookup? Shown { get; init; }

    /// <summary>
    /// The on-premises account as the assessment read it, when it did: the read is by object GUID, so this is the
    /// account as it is now - where it is and its names - whatever it was looked up under.
    /// </summary>
    internal EmergencyDisableService.OnPremisesState? OnPremisesRead { get; init; }

    public static SignOutPlan Refuse(SecondSignOutOutcome outcome, string step, string message) =>
        new(SignOutPlanKind.Refuse, null, outcome, step, message);

    /// <summary>A plan in which a revoke is sent: where it goes, how the run then ends, and what it says at each point.</summary>
    public static SignOutPlan Send(
        SignOutPlanKind kind, CloudAccount cloud, SecondSignOutOutcome outcome, string willDo, string state, string revoked,
        string? matchedByName) =>
        new(kind, cloud, outcome, "RevokeEntraSessions", Said(willDo, matchedByName), matchedByName)
        {
            State = state,
            Revoked = Said(revoked, matchedByName),
        };

    /// <summary>A sentence, with what the run says of how the cloud account was matched after it, when it says anything.</summary>
    private static string Said(string sentence, string? ofTheMatch) =>
        ofTheMatch is null ? sentence : $"{sentence} {ofTheMatch}";
}

public sealed record EmergencyDisableResult(
    bool Success,
    string? Error,
    DisableSnapshot? Snapshot,
    List<DisableStepResult> Steps,
    // Defaulted so the refusal returns above the notification step stay as they are: they did
    // not attempt it, and that is a different fact from attempting it and failing.
    SecurityNotificationOutcome Notification = SecurityNotificationOutcome.NotAttempted,
    // Defaulted for the same reason: a refused disable owes no second sign-out.
    SecondSignOutState SecondSignOut = SecondSignOutState.NotNeeded,
    // What became of this run's own sign-out; the texts about what is owed read it. A refusal before any write sent
    // none, so that is the default: the run that writes always says what its revoke came to.
    RevokeOutcome Revoke = RevokeOutcome.NotAttempted,
    // How the cloud side stood - the plain case unless the run says otherwise - and what the run says of it.
    CloudLookupKind Cloud = CloudLookupKind.Bound,
    string? CloudDetail = null,
    // The on-premises steps are done and a cloud account under the name was left untouched: not a success,
    // and not a failed step either. Error then says what was done, what was not, and what to do.
    bool IncompleteInTheCloud = false,
    // The account as the run left it, for a run that got as far as its writes: the same account, under the
    // distinguished name it has now. A lockdown move changes that name, and whoever holds the account for a
    // later action - the page, for Sign out again - must hold it as it is.
    ResolvedDirectoryPrincipal? Target = null,
    // Whether the cloud account the run wrote is synced from on-premises: what is owed for one it left enabled
    // is said differently for each.
    bool CloudSynced = true,
    // The cloud object the run acted on, by its object id, and the tenant that id is in: a sign-out it leaves owed is
    // owed for that object, and is settled only by a revoke of it.
    string? CloudObjectId = null,
    string? CloudTenant = null,
    // Whether the on-premises account is disabled as the run last observed it - by this run, or already before it.
    bool DisabledOnPremises = false,
    // Whether all that keeps the run from a success is a step whose outcome is not known: it is then neither a
    // success nor a failure, and Error names the steps.
    bool OutcomeNotConfirmed = false);

/// <summary>
/// Outcome of the lockdown-OU move. Only <see cref="NotRequested"/>, <see cref="Moved"/> and
/// <see cref="AlreadyInPlace"/> are compatible with overall success; a requested move that did
/// not happen fails the operation (Known Failure Class 2 - no blanket success).
/// </summary>
public enum LockdownOutcome
{
    NotRequested,
    Moved,
    AlreadyInPlace,
    Skipped,
    Failed,

    /// <summary>
    /// The move was sent, ended in an error, and where the account is could not be read back: it may be in
    /// the lockdown OU or where it was. Not a success, and not a failure that is known.
    /// </summary>
    NotConfirmed
}

/// <summary>
/// What the lockdown step should do, decided without touching the directory. When
/// <see cref="Proceed"/> is false the outcome and detail are final and no AD call is made.
/// </summary>
public sealed record LockdownDecision(bool Proceed, LockdownOutcome Outcome, string? Detail);

/// <summary>
/// Result of building the appended info-attribute value. <see cref="Value"/> is set only when
/// <see cref="Ok"/>; the builder refuses rather than truncating.
/// </summary>
public sealed record LockdownStampResult(bool Ok, string? Value, string? Error);

/// <summary>
/// Outcome of the previous-OU breadcrumb written to the moved object's info attribute. It is
/// tracked and reported separately from <see cref="LockdownOutcome"/> rather than folded into
/// the move's step: the move can succeed while the stamp fails, and a missing breadcrumb must
/// not be invisible behind a green row (edl-2). It still does not fail the operation - the
/// previous OU is held authoritatively in the snapshot and the audit.
/// </summary>
public enum LockdownStampOutcome
{
    NotAttempted,
    Stamped,
    Failed,

    /// <summary>The stamp was sent, ended in an error, and the Notes could not be read back: it may or may not be there.</summary>
    NotConfirmed
}

public class EmergencyDisableService
{
    private readonly ModuleCredentialService _moduleCredentials;
    private readonly ModuleConfigService _moduleConfig;
    private readonly ProtectedPrincipalService _protectedPrincipalService;
    private readonly ProtectedPrincipalServicerService _servicers;
    private readonly OperationTraceService _operationTrace;
    private readonly AuditService _audit;
    private readonly EmailService _email;
    private readonly GraphClientFactory _graphClients;
    private readonly IConfiguration _config;
    private readonly ILogger<EmergencyDisableService> _logger;

    private static readonly SemaphoreSlim _adThrottle = new(2, 2);

    /// <summary>Module id for the servicer grant. Must match the catalog descriptor.</summary>
    private const string ServicerModuleId = "EmergencyDisable";

    public EmergencyDisableService(
        ModuleCredentialService moduleCredentials,
        ModuleConfigService moduleConfig,
        ProtectedPrincipalService protectedPrincipalService,
        ProtectedPrincipalServicerService servicers,
        OperationTraceService operationTrace,
        AuditService audit,
        EmailService email,
        GraphClientFactory graphClients,
        IConfiguration config,
        ILogger<EmergencyDisableService> logger)
    {
        _moduleCredentials = moduleCredentials;
        _moduleConfig = moduleConfig;
        _protectedPrincipalService = protectedPrincipalService;
        _servicers = servicers;
        _operationTrace = operationTrace;
        _audit = audit;
        _email = email;
        _graphClients = graphClients;
        _config = config;
        _logger = logger;
    }

    /// <param name="permission">
    /// What the disable needs of its operator, from the page that holds them: asked again, with the protected-principal
    /// servicer decision for the account, as the last step before each write. REQUIRED and not defaulted: a null
    /// permission refuses, and a default would quietly make every caller that forgot it into one that is never asked.
    /// </param>
    /// <param name="moveToLockdownOu">
    /// Whether the operator left the lockdown step armed. Required and NOT defaulted, for the
    /// same reason <paramref name="permission"/> is: a default quietly turns every caller that
    /// forgot it into a caller with different security behaviour.
    /// </param>
    /// <param name="confirmedCloud">
    /// The cloud side as the operator was shown it and confirmed it. Required and NOT defaulted, for the same
    /// reason: the cloud writes go only to what it names, and a default would be a write nobody confirmed.
    /// </param>
    public async Task<EmergencyDisableResult> DisableAsync(
        ResolvedDirectoryPrincipal target, string ticket, string performedBy, string ip,
        WritePermission? permission, CloudConfirmation confirmedCloud, bool moveToLockdownOu)
    {
        // Decision 2026-11-09: the ticket is judged, traced and recorded sanitized - control and format characters
        // removed, then trimmed.
        ticket = TicketGate.Sanitize(ticket);

        using var opScope = _operationTrace.BeginOperation(
            module: "EmergencyDisable",
            action: "DisableCompromisedAccount",
            actor: performedBy,
            ipAddress: ip,
            target: target.UserPrincipalName,
            ticket: ticket);

        var steps = new List<DisableStepResult>();

        if (TicketGate.Problem(ticket) is { } ticketRefusal)
        {
            _operationTrace.Step("TicketValidation", "Failed");
            steps.Add(new DisableStepResult("TicketValidation", "FAILED", ticketRefusal));
            opScope.Complete(false, ticketRefusal);
            LogRefusal(target, performedBy, ip, ticket, "TicketValidation", ticketRefusal);
            return new EmergencyDisableResult(false, ticketRefusal, null, steps);
        }

        steps.Add(new DisableStepResult("TicketValidation", "OK", null));

        // 1. Protected principal check (fail-closed)
        var protection = await JudgeProtectionForDisableAsync(target, permission);
        if (protection.Refusal is { } protectionRefusal)
        {
            _operationTrace.Step("ProtectedPrincipalCheck", protection.Trace, details: protection.TraceDetails);
            steps.Add(protection.Typed is { } typed
                ? new DisableStepResult(typed.RefusedAt, "REFUSED", protectionRefusal)
                : new DisableStepResult("ProtectedPrincipalCheck", "BLOCKED", protectionRefusal));
            opScope.Complete(false, protectionRefusal);
            LogRefusal(target, performedBy, ip, ticket, protection);
            return new EmergencyDisableResult(false, protectionRefusal, null, steps);
        }
        var servicedNote = protection.ServicedNote;
        var run = new DisableRunAuthority(protection.Authority);
        if (servicedNote is not null)
        {
            // A serviced override is a visible step rather than a silent OK. The step trail is
            // operator-facing and diagnostic, NOT the durable record - the note also goes to the
            // audit event via LogAudit below, which is the store that answers "who permitted
            // this?" later (pps-3: it was in the trail and missing from the audit).
            _operationTrace.Step("ProtectedPrincipalCheck", protection.Trace, details: protection.TraceDetails);
            steps.Add(new DisableStepResult("ProtectedPrincipalCheck", "SERVICED", servicedNote));
        }
        else
        {
            steps.Add(new DisableStepResult("ProtectedPrincipalCheck", "OK", null));
        }

        // 2. Get AD credentials from Delinea. A fetch that throws is a credential that could not be had: the
        // run is refused with its row, as for one that is missing, and not ended by an error that leaves none.
        (string username, string password, string domain)? adCreds;
        try
        {
            adCreds = await _moduleCredentials.GetCredentialsAsync("EmergencyDisable", "disable compromised account");
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "The directory credential for the disable of {Upn} could not be fetched", target.UserPrincipalName);
            adCreds = null;
        }

        if (adCreds == null)
        {
            var msg = AdCredentialsUnavailable();
            _operationTrace.Step("GetADCredentials", "Failed", backend: "Delinea");
            steps.Add(new DisableStepResult("GetADCredentials", "FAILED", msg));
            opScope.Complete(false, msg);
            LogRefusal(target, performedBy, ip, ticket, "GetADCredentials", msg);
            return new EmergencyDisableResult(false, msg, null, steps);
        }
        steps.Add(new DisableStepResult("GetADCredentials", "OK", null));

        // 3. Get Graph credentials from Delinea. A fetch that throws is a credential that could not be had: the
        // run is refused with its row, as for one that is missing, and not ended by an error that leaves none.
        GraphTokenClient? graphClient;
        try
        {
            graphClient = (await _graphClients.GetClientAsync("EmergencyDisable")).Client;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "The Graph credential for the disable of {Upn} could not be fetched", target.UserPrincipalName);
            graphClient = null;
        }

        if (graphClient == null)
        {
            // Without the credential the cloud cannot be read at all: CloudStateUnreadableRule. The on-premises
            // steps run, and nothing is written in the cloud.
            _operationTrace.Step("GetGraphCredentials", "Failed", backend: "Delinea");
            steps.Add(new DisableStepResult("GetGraphCredentials", "FAILED", CloudStateUnreadableRule.NoCredential(GraphCredentialsUnavailable())));
        }
        else
        {
            steps.Add(new DisableStepResult("GetGraphCredentials", "OK", null));
        }

        // 4. Build pre-action snapshot
        // One writable controller of the account's own domain is located first: the read before the writes, the
        // snapshot built from it, every write and every read back go to it. None located: each goes to whichever
        // answers, and a write that ended in an error stays not confirmed.
        var (writeController, notLocated) = await LocateWriteControllerAsync(target);
        if (writeController is null)
            _operationTrace.Step("LocateDomainController", "Failed", backend: "ActiveDirectory",
                details: new Dictionary<string, object?> { ["reason"] = notLocated });

        OnPremisesState onPremises;

        try
        {
            onPremises = await ReadAdEnabledState(target, adCreds.Value, server: writeController);
        }
        catch (Exception ex)
        {
            var msg = $"Failed to read AD pre-state: {ex.Message}";
            _operationTrace.Step("ReadADPreState", "Failed", backend: "ActiveDirectory", exception: ex);
            steps.Add(new DisableStepResult("ReadADPreState", "FAILED", msg));
            opScope.Complete(false, msg);
            LogRefusal(target, performedBy, ip, ticket, "ReadADPreState", msg);
            return new EmergencyDisableResult(false, msg, null, steps);
        }

        var preAdEnabled = onPremises.Enabled;

        // The account was read by its object GUID, and the directory said where it is now. Moved since it was
        // looked up, it is this run's account under its present name from here on - every write names it by
        // that - and the protection check, which reads group and OU rules from where an account is, is made
        // again for where it is. One that now refuses stops the run before anything is written.
        // Not only where it is: everything the check reads of it comes from this read, and a read that does not
        // report what the check needs refuses the run.
        var (asItIsNow, notReported) = AsItIsNow(target, onPremises);
        if (asItIsNow is null)
        {
            var msg = $"{NotCheckable(notReported!)} Nothing was written.";
            _operationTrace.Step("ProtectedPrincipalCheck", "Failed", details: new Dictionary<string, object?> { ["reason"] = msg });
            steps.Add(new DisableStepResult("ProtectedPrincipalCheck", "BLOCKED", msg));
            opScope.Complete(false, msg);
            LogRefusal(target, performedBy, ip, ticket, "ProtectedPrincipalCheck", msg);
            return new EmergencyDisableResult(false, msg, null, steps);
        }

        if (!ReferenceEquals(asItIsNow, target))
        {
            var changed = ChangedSinceLookup(target, asItIsNow);
            target = asItIsNow;
            var again = await JudgeProtectionForDisableAsync(target, permission);
            if (again.Refusal is { } refusedWhereItIs)
            {
                var msg = $"{refusedWhereItIs} {changed}";
                _operationTrace.Step("ProtectedPrincipalCheck", again.Trace, details: again.TraceDetails);
                steps.Add(new DisableStepResult("ProtectedPrincipalCheck", "BLOCKED", msg));
                opScope.Complete(false, msg);
                LogRefusal(target, performedBy, ip, ticket, again with { Refusal = msg });
                return new EmergencyDisableResult(false, msg, null, steps);
            }

            servicedNote = again.ServicedNote;
            run = new DisableRunAuthority(again.Authority);
            steps.Add(new DisableStepResult("ProtectedPrincipalCheck", servicedNote is null ? "OK" : "SERVICED",
                servicedNote is null ? changed : $"{servicedNote} {changed}"));
        }

        // The cloud side of this account: the object every cloud step of this run writes to, by its object
        // id - or that there is none of this account's to write. It decides what is written in the cloud. It
        // does not decide whether the on-premises steps run: an account whose cloud side is another account's
        // object, or matched only by name, or which has no cloud account at all, is still disabled
        // on-premises - and so is one whose cloud state could not be read at all: nothing is written in the
        // cloud for it, and the run is incomplete with a sign-out owed now (CloudStateUnreadableRule).
        var lookup = graphClient is null
            ? new CloudLookup(CloudLookupKind.Unreadable, null, GraphCredentialsUnavailable())
            : await FindCloudAccountAsync(target, graphClient);
        if (lookup.Kind == CloudLookupKind.Unreadable)
        {
            _operationTrace.Step("ReadEntraPreState", "Failed", backend: "MicrosoftGraph",
                details: new Dictionary<string, object?> { ["reason"] = lookup.Detail });
        }

        // What is there now is held to what the operator was shown and confirmed: the cloud writes go only to
        // that object, found that way, and a match by name only is written only as its rule says. Anything
        // else leaves the cloud untouched - the on-premises steps run as they do for any untouched account -
        // and the run says so. A state that could not be read is said as that, with why.
        // What was observed of the cloud, kept apart from what the run may write: the recovery snapshot records it.
        var observedCloud = lookup;
        lookup = HoldToWhatWasConfirmed(lookup, confirmedCloud, NameOnlyMatches, disables: true);
        if (lookup.Kind == CloudLookupKind.Unreadable)
            lookup = lookup with { Detail = CloudStateUnreadableRule.NotRead(lookup.Detail) };

        var cloud = lookup.Account;
        var preEntraEnabled = cloud?.Enabled ?? false;
        var isSynced = cloud?.IsSynced ?? false;

        steps.Add(new DisableStepResult("ReadPreState", "OK", cloud is null
            ? $"AD={preAdEnabled}, Entra={(lookup.Kind == CloudLookupKind.Unreadable ? "could not be read" : "no cloud account of this one")}"
            : $"AD={preAdEnabled}, Entra={preEntraEnabled}, Synced={isSynced}"));

        // How the cloud side was found is a row of its own whenever it is not the plain case, so a cloud
        // account matched by name, or left untouched, is said on the page, in the audit row and in the mail.
        if (CloudAccountStep(lookup) is { } cloudStep)
        {
            _operationTrace.Step("CloudAccount", lookup.Kind.ToString(), backend: "MicrosoftGraph", target: target.UserPrincipalName);
            steps.Add(cloudStep);
        }

        var snapshot = new DisableSnapshot
        {
            OperationId = opScope.OperationId,
            Timestamp = DateTime.UtcNow,
            Actor = performedBy,
            Ticket = ticket,
            TargetUpn = target.UserPrincipalName,
            TargetDn = target.DistinguishedName ?? "",
            TargetObjectGuid = target.ObjectGuid,
            PreState_AdEnabled = preAdEnabled,
            PreState_EntraEnabled = observedCloud.Account?.Enabled,
            PreState_EntraLookup = observedCloud.Kind.ToString(),
            CloudTenant = cloud is null ? null : graphClient?.TenantId,
            CloudObjectId = cloud?.ObjectId,
            CloudUserPrincipalName = cloud?.UserPrincipalName,
            CloudWrites = CloudWritesFor(cloud),
            Steps = steps
        };

        // The operator's permission, and the servicer grant for a protected account, asked again before the run goes on
        // record: everything since the last ask - the vault, the directory and Graph reads - took time. A refusal here is
        // a disable refused before any write, recorded as one. Each write asks again, as the last step before it is sent.
        if (await AuthorizationRecheck.RefusalAsync(run.Authority, _logger, "an emergency disable") is { } beforeTheRecord)
        {
            _operationTrace.Step(beforeTheRecord.RefusedAt, "Failed", details: new Dictionary<string, object?> { ["reason"] = beforeTheRecord.Message });
            steps.Add(new DisableStepResult(beforeTheRecord.RefusedAt, "REFUSED", beforeTheRecord.Message));
            opScope.Complete(false, beforeTheRecord.Message);
            LogRefusal(target, performedBy, ip, ticket, beforeTheRecord);
            return new EmergencyDisableResult(false, beforeTheRecord.Message, null, steps);
        }

        servicedNote = run.Authority?.ServicedNote ?? servicedNote;

        // 5. Write snapshot to disk BEFORE mutations
        try
        {
            PersistSnapshot(snapshot);
        }
        catch (Exception ex)
        {
            var msg = $"Failed to persist pre-action snapshot: {ex.Message}";
            _operationTrace.Step("PersistSnapshot", "Failed", exception: ex);
            steps.Add(new DisableStepResult("PersistSnapshot", "FAILED", msg));
            opScope.Complete(false, msg);
            LogRefusal(target, performedBy, ip, ticket, "PersistSnapshot", msg);
            return new EmergencyDisableResult(false, msg, snapshot, steps);
        }
        steps.Add(new DisableStepResult("PersistSnapshot", "OK", null));

        // The run is on record before its first write. Its closing row is written after every write, so a run
        // the process ends in the middle of would otherwise leave nothing in the audit log at all: a begun row
        // with no closing row for the same operation is how that is seen.
        LogBegun(target, performedBy, ip, ticket, opScope.OperationId, moveToLockdownOu, lookup, snapshot);

        // 6. Execute disable steps. From here on the run writes, and nothing may end it without its closing
        // row, its owed decision and its notice. Every step reports its own failure; an error that no step
        // caught is caught below, said as a step of its own, and the run closes with what it did. Each result
        // starts as "not reached", which is what it is until its step has run.
        var disableAdResult = NotReached("DisableAD");

        // The on-premises account's enabled state as last OBSERVED, kept apart from whether this run's disable was
        // made: the reading before the run until the disable says more - an account read disabled before a disable
        // that was never sent is still disabled. Null when nothing says which.
        bool? adEnabledAfterTheDisable = preAdEnabled;
        var resetPwResult = NotReached("ResetPassword");
        var lockdownOutcome = moveToLockdownOu ? LockdownOutcome.Skipped : LockdownOutcome.NotRequested;
        var lockdownStampOutcome = LockdownStampOutcome.NotAttempted;
        var revokeResult = NotReached("RevokeEntraSessions");
        var revokeOutcome = RevokeOutcome.NotAttempted;
        var disableEntraResult = NotReached("DisableEntra");
        bool? cloudEnabledAfterTheDisable = null;
        var cloudDisableRan = false;

        // What the cloud showed when the revoke was to be made, and whether it was then no longer synced: read before the
        // revoke's ask, and kept for a run that stops there as for one that goes on.
        var cloudEnabledAtTheRevoke = preEntraEnabled;
        var syncStopped = false;
        var secondSignOut = SecondSignOutState.NotNeeded;
        var disabledOnPremises = false;

        // The on-premises disable sent, ended in an error and not readable back: possibly made and possibly
        // not. Each decision below that depends on it takes the reading that is the cautious one for it.
        var disableNotConfirmed = false;
        string? stoppedOn = null;
        var lockdownOuDn = _moduleConfig.GetValue("EmergencyDisable", "LockdownOuDn");

        try
        {
            if (!await _adThrottle.WaitAsync(TimeSpan.FromSeconds(30)))
            {
                disableAdResult = new DisableStepResult("DisableAD", "FAILED", "AD throttle timeout.");
                resetPwResult = new DisableStepResult("ResetPassword", "FAILED", "AD throttle timeout.");
                steps.Add(disableAdResult);
                steps.Add(resetPwResult);

                // The disable did not happen, so the move must not either - the same rule as any
                // other failed disable, reached by the same decision function.
                var throttledDecision = DecideLockdown(moveToLockdownOu, false, lockdownOuDn, target.DistinguishedName);
                lockdownOutcome = throttledDecision.Outcome;
                steps.Add(LockdownStep(throttledDecision));
            }
            else
            {
                try
                {
                    // 6a/6b/6c. Hold the AD slot across every AD mutation so another emergency op cannot interleave between disable, reset and the lockdown move.
                    // The controller located before the first read takes every write of the run.
                    // Each write asks the operator's permission as its last step before it is sent; one refused ends the
                    // run there (StopIfRefused), and the run closes below with what it did.
                    (disableAdResult, adEnabledAfterTheDisable) = await ExecuteDisableADObservedAsync(
                        target, adCreds.Value, run, adSlotHeld: true, preAdEnabled, writeController);
                    steps.Add(disableAdResult);
                    StopIfRefused(run);

                    BetweenSteps("ResetPassword");
                    resetPwResult = await ExecuteResetPassword(target, adCreds.Value, run, adSlotHeld: true, writeController);
                    steps.Add(resetPwResult);
                    StopIfRefused(run);
                    BetweenSteps("LockdownMove");

                    // The move is gated on the AD disable only. A failed password reset or Entra
                    // step does not make the move wrong, but moving a still-enabled account into a
                    // lockdown OU produces an object that lies to whoever reads it next. A disable that is
                    // not confirmed may have left the account enabled, so it is not moved either.
                    var lockdownDecision = DecideLockdown(
                        moveToLockdownOu, disableAdResult.Status == "OK", lockdownOuDn, target.DistinguishedName,
                        disableNotConfirmed: disableAdResult.Status == ReadBackText.NotConfirmed);

                    if (lockdownDecision.Proceed)
                    {
                        var (lockdownSteps, outcome, stampOutcome) = await ExecuteMoveToLockdownOu(
                            target, adCreds.Value, lockdownOuDn!.Trim(), run, adSlotHeld: true, writeController);
                        steps.AddRange(lockdownSteps);
                        lockdownOutcome = outcome;
                        lockdownStampOutcome = stampOutcome;
                        StopIfRefused(run);
                    }
                    else
                    {
                        lockdownOutcome = lockdownDecision.Outcome;
                        steps.Add(LockdownStep(lockdownDecision));
                    }
                }
                finally
                {
                    _adThrottle.Release();
                }
            }

            disabledOnPremises = adEnabledAfterTheDisable == false;
            disableNotConfirmed = disableAdResult.Status == ReadBackText.NotConfirmed;

            // For what is owed, a disable that is not confirmed is taken as possibly made: of the two mistakes,
            // the one that leaves a sign-out owed for an account that turns out enabled is the safe one.
            // So is an account whose state nothing read says: its check failed and it could not be read again.
            var possiblyDisabledOnPremises = disabledOnPremises || disableNotConfirmed || adEnabledAfterTheDisable is null;

            // Whether a synced account's window is open is read BEFORE the revoke, after the on-premises disable.
            // The window is shut only if the cloud already showed the account disabled when the revoke was
            // made: no sign-in can then follow it. Read after the revoke, a sync landing between the two
            // would read as "no window" for a run whose revoke was made while sign-in was still possible -
            // so a sync in that gap leaves the second sign-out owed. A read that fails is "still enabled".
            // The same read is held to the account again: identifiers that now say the object is not this
            // account's withhold the revoke, and an object no longer synced is a plan that changed.
            string? contradicted = null;
            if (cloud is not null && graphClient is not null && isSynced && possiblyDisabledOnPremises)
            {
                BetweenSteps("CloudStateBeforeTheRevoke");
                (cloudEnabledAtTheRevoke, contradicted, syncStopped) = await ReadCloudBeforeTheRevokeAsync(target, cloud, graphClient);
                if (contradicted is not null)
                {
                    lookup = new CloudLookup(CloudLookupKind.NotTouched, null, contradicted);
                    cloud = null;
                    steps.Add(CloudAccountStep(lookup)!);
                }
            }

            if (cloud is null || graphClient is null)
            {
                // No cloud write: there is no cloud account of this one to write, or none could be read. The two
                // cloud steps are rows all the same, each saying it was not made and why, so no reader takes their absence for success.
                var noCloudWrite = CloudLookupText.NotMade(lookup);
                revokeOutcome = RevokeOutcome.NotAttempted;
                revokeResult = new DisableStepResult("RevokeEntraSessions", "SKIPPED", noCloudWrite);
                disableEntraResult = new DisableStepResult("DisableEntra", "SKIPPED", noCloudWrite);
                steps.Add(revokeResult);
                steps.Add(disableEntraResult);

                // Nothing written is not always nothing owed: accounts under this account's own SID keep their
                // sessions, which is owed by hand, and an account not shown to be this one's leaves it not known.
                // A cloud account whose identifiers contradicted it just before the revoke was sent nothing: its
                // sessions, and this person's, stand - a sign-out is owed.
                secondSignOut = contradicted is not null && possiblyDisabledOnPremises
                    ? SecondSignOutState.OwedNow
                    : CloudLookupText.OwedWithNothingWritten(lookup.Kind, possiblyDisabledOnPremises);
                if (secondSignOut is SecondSignOutState.OwedByHand or SecondSignOutState.OwedNow)
                    steps.Add(new DisableStepResult("SecondSignOut", "OWED",
                        (contradicted is not null ? CloudLookupText.OwedAfterAContradiction : OwedWithNothingWrittenText(secondSignOut, lookup.Kind))
                        + (disableNotConfirmed ? $" {SecondSignOutText.OnPremisesDisableNotConfirmed}" : "")));
            }
            else
            {
                // 6c/6d. The revoke of sign-in sessions and the cloud disable, in the order the account calls for.
                if (ShouldSkipEntraDisable(isSynced))
                {
                    // A synced account: revoke, and no cloud disable. accountEnabled is on-prem mastered and
                    // Entra rejects a direct PATCH; the AD disable (6a) is the master and propagates on the
                    // next sync, so the doomed write is skipped and recorded as not-applicable rather than failed.
                    // No longer synced when it was read again: no sync will disable it, and that is what is owed for it
                    // whatever the revoke's ask answers.
                    if (syncStopped)
                        isSynced = false;
                    BetweenSteps("RevokeEntraSessions");
                    (revokeResult, revokeOutcome) = await ExecuteRevokeEntraSessions(cloud, target.UserPrincipalName, graphClient, run);
                    steps.Add(revokeResult);
                    StopIfRefused(run);
                    BetweenSteps("DisableEntra");

                    var skipReason = SyncedCloudDisableSkipped(
                        disabledOnPremises, lookup.Kind == CloudLookupKind.MatchedByName, disableNotConfirmed);
                    _operationTrace.Step("DisableEntra", "Skipped", backend: "MicrosoftGraph", target: target.UserPrincipalName, details: new Dictionary<string, object?> { ["reason"] = "onPremisesSyncEnabled" });
                    // No longer synced when it was read again: no sync will disable it, and the direct disable it now
                    // needs was not what the operator confirmed - it is not made, and the run says so.
                    disableEntraResult = syncStopped
                        ? new DisableStepResult("DisableEntra", "NOT MADE", CloudLookupText.NoLongerSyncedAtTheRevoke)
                        : new DisableStepResult("DisableEntra", "SKIPPED", skipReason);
                    steps.Add(disableEntraResult);
                }
                else
                {
                    // A cloud account this run disables itself: the disable first, the revoke after it. Revoked
                    // first, a sign-in made before the disable landed would keep sessions nobody revoked, with
                    // nothing owed. A disable that is not made does not hold the revoke back - it is still sent,
                    // and the account, left enabled, is owed.
                    BetweenSteps("DisableEntra");
                    (disableEntraResult, cloudEnabledAfterTheDisable) = await ExecuteDisableEntra(cloud, target.UserPrincipalName, graphClient, run);
                    cloudDisableRan = true;
                    steps.Add(disableEntraResult);
                    StopIfRefused(run);

                    BetweenSteps("RevokeEntraSessions");
                    (revokeResult, revokeOutcome) = await ExecuteRevokeEntraSessions(cloud, target.UserPrincipalName, graphClient, run);
                    steps.Add(revokeResult);
                    StopIfRefused(run);
                }

                // 6e. The second sign-out. The revoke above ran while the cloud still showed a synced account
                // enabled, so it does not cover a sign-in made before the next directory sync. It is a row of
                // its own, never folded into the green steps above it. Decided on the cloud state as the revoke
                // found it - read after the on-premises disable and before the revoke, not the read taken before
                // the disable, which is stale by every step since - and, for an account that is not synced, on
                // what this run's own cloud disable came to.
                // And on whether this run's own sign-out was made: one that was not leaves the sessions the account
                // already had, which no sync ends, so a sign-out is owed now and the row says so.
                // For an account that is not synced, what is owed follows the cloud state last OBSERVED, kept
                // apart from whether this run's write was made: a read back that found it enabled stands over the
                // earlier reading, and a state nothing observed - a disable not confirmed - is taken as still enabled.
                var cloudEnabledNow = isSynced
                    ? cloudEnabledAtTheRevoke
                    : cloudEnabledAfterTheDisable ?? true;
                secondSignOut = DecideSecondSignOut(possiblyDisabledOnPremises, cloudEnabledNow, revokeOutcome == RevokeOutcome.Revoked);
                if (secondSignOut != SecondSignOutState.NotNeeded)
                {
                    _operationTrace.Step("SecondSignOut", "Owed", backend: "MicrosoftGraph", target: target.UserPrincipalName,
                        details: new Dictionary<string, object?> { ["owed"] = secondSignOut.ToString(), ["revoke"] = revokeOutcome.ToString() });
                    // For a synced account matched by name only, "after the sync" is said with what is not known of it.
                    steps.Add(new DisableStepResult("SecondSignOut", "OWED",
                        SecondSignOutText.For(secondSignOut, revokeOutcome, isSynced, disableEntraResult.Status == ReadBackText.NotConfirmed)
                        + (isSynced && lookup.Kind == CloudLookupKind.MatchedByName ? $" {SecondSignOutText.SyncNotKnownForNameOnly}" : "")
                        + (disableNotConfirmed ? $" {SecondSignOutText.OnPremisesDisableNotConfirmed}" : "")));
                }
            }
        }
        catch (RunRefused)
        {
            // A write's ask refused: the write was not sent, and no write after it is. The run closes below as every run
            // does, with each step it did not make said as not made, and why.
        }
        catch (Exception ex)
        {
            // An error no step caught, somewhere among the writes. What was done stays done, and is not left
            // without its record: the error is a step of its own, and the run goes on to its closing row, its
            // owed decision and its notice with the steps it has.
            _logger.LogError(ex, "The disable of {Upn} stopped on an unexpected error among its writes", target.UserPrincipalName);
            _operationTrace.Step("UnexpectedError", "Failed", exception: ex);
            stoppedOn = ex.Message;
            steps.Add(new DisableStepResult("UnexpectedError", "FAILED",
                $"The run stopped on an error it did not expect: {ex.Message.Trim().TrimEnd('.')}. The steps above are what it did; a step that is not listed was not reached."));
        }

        // A write refused at its ask. Every write the run had still to make is a row that says it was not made, and why:
        // the same rows whether the refusal came before the first write or between two.
        var refused = run.Refusal;
        if (refused is not null)
        {
            var notMade = NotMadeBecause(refused);
            _operationTrace.Step(refused.RefusedAt, "Failed", details: new Dictionary<string, object?> { ["reason"] = refused.Message, ["afterAWrite"] = run.Sent });

            // The rows below are built from what the disable came to, as the run's other rows are.
            disabledOnPremises = adEnabledAfterTheDisable == false;
            disableNotConfirmed = disableAdResult.Status == ReadBackText.NotConfirmed;
            if (!steps.Any(step => step.Step == "DisableAD"))
                steps.Add(disableAdResult = new DisableStepResult("DisableAD", NotMadeStatus, notMade));
            if (!steps.Any(step => step.Step == "ResetPassword"))
                steps.Add(resetPwResult = new DisableStepResult("ResetPassword", NotMadeStatus, notMade));
            if (moveToLockdownOu && !steps.Any(step => step.Step == "LockdownMove"))
            {
                lockdownOutcome = LockdownOutcome.Skipped;
                steps.Add(new DisableStepResult("LockdownMove", NotMadeStatus, notMade));
            }

            if (steps.Any(step => step is { Step: "LockdownMove", Status: NotMadeStatus }) && !steps.Any(step => step.Step == "LockdownStamp"))
                steps.Add(new DisableStepResult("LockdownStamp", NotMadeStatus, notMade));

            if (cloud is not null && graphClient is not null)
            {
                // A synced account read no longer synced before the revoke needs the direct disable no sync will make.
                if (!steps.Any(step => step.Step == "DisableEntra"))
                    steps.Add(disableEntraResult = syncStopped
                        ? new DisableStepResult("DisableEntra", NotMadeStatus, CloudLookupText.NoLongerSyncedAtTheRevoke)
                        : isSynced
                        ? new DisableStepResult("DisableEntra", "SKIPPED", SyncedCloudDisableSkipped(
                            disabledOnPremises, lookup.Kind == CloudLookupKind.MatchedByName, disableNotConfirmed))
                        : new DisableStepResult("DisableEntra", NotMadeStatus, notMade));
                if (!steps.Any(step => step.Step == "RevokeEntraSessions"))
                    steps.Add(revokeResult = new DisableStepResult("RevokeEntraSessions", NotMadeStatus, notMade));
            }
            else if (!steps.Any(step => step.Step == "RevokeEntraSessions"))
            {
                var noCloudWrite = CloudLookupText.NotMade(lookup);
                steps.Add(revokeResult = new DisableStepResult("RevokeEntraSessions", "SKIPPED", noCloudWrite));
                steps.Add(disableEntraResult = new DisableStepResult("DisableEntra", "SKIPPED", noCloudWrite));
            }

            steps.Add(new DisableStepResult(RefusedStep, "REFUSED", refused.Message));
        }

        // Refused at the first write's ask: nothing was written. The run closes with its closing row - the row its begun
        // row is paired with - saying that nothing was attempted, owes nothing and mails nobody, as a disable refused
        // before any write mails nobody.
        if (refused is not null && !run.Sent)
        {
            var nothingWritten = NothingWrittenAtTheFirstWrite(refused, adEnabledAfterTheDisable);
            var firstSnapshot = snapshot with { Steps = new List<DisableStepResult>(steps) };
            try
            {
                PersistSnapshot(firstSnapshot);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Failed to update snapshot file with final step results for operation {OpId}", opScope.OperationId);
            }

            opScope.Complete(false, nothingWritten);
            LogClosedWithNothingWritten(target, performedBy, ip, ticket, steps, nothingWritten, moveToLockdownOu, lockdownOutcome,
                lockdownStampOutcome, lookup.Kind, opScope.OperationId, refused);
            return new EmergencyDisableResult(false, nothingWritten, firstSnapshot, steps, SecurityNotificationOutcome.NotAttempted,
                SecondSignOutState.NotNeeded, RevokeOutcome.NotAttempted, lookup.Kind, lookup.Detail, false, target, cloud is null || isSynced,
                cloud?.ObjectId, cloud is null ? null : graphClient?.TenantId, adEnabledAfterTheDisable == false, false);
        }

        if (stoppedOn is not null || refused is not null)
        {
            // What is owed for a run that stopped is decided on the cautious reading: the cloud account it was
            // to sign out is taken as still enabled unless this run disabled it, and its sign-out as made only
            // if the revoke was answered.
            // A run a refusal stopped is decided on what it observed, as a run that went on is: the on-premises state as last
            // read (not known is possibly disabled), and the cloud state as last read - before the revoke for a synced account
            // or one read no longer synced, after this run's own cloud disable when that ran.
            disabledOnPremises = adEnabledAfterTheDisable == false;
            disableNotConfirmed = disableAdResult.Status == ReadBackText.NotConfirmed;
            var possiblyDisabledOnPremises = disabledOnPremises || disableNotConfirmed || adEnabledAfterTheDisable is null;
            var cloudStillEnabled = refused is null
                ? disableEntraResult.Status != "OK"
                : !isSynced && cloudDisableRan ? cloudEnabledAfterTheDisable ?? true : cloudEnabledAtTheRevoke;
            secondSignOut = cloud is null
                ? CloudLookupText.OwedWithNothingWritten(lookup.Kind, possiblyDisabledOnPremises)
                : DecideSecondSignOut(possiblyDisabledOnPremises, cloudStillEnabled, revokeOutcome == RevokeOutcome.Revoked);
            // Every sign-out owed is said, by hand as well as here: OwedHere decides only whether the page's button can settle it.
            if (secondSignOut is not (SecondSignOutState.NotNeeded or SecondSignOutState.NotKnown) && !steps.Any(step => step.Step == "SecondSignOut"))
                steps.Add(new DisableStepResult("SecondSignOut", "OWED",
                    (cloud is null
                        ? OwedWithNothingWrittenText(secondSignOut, lookup.Kind)
                        : SecondSignOutText.For(secondSignOut, revokeOutcome, isSynced, disableEntraResult.Status == ReadBackText.NotConfirmed))
                    + (disableNotConfirmed ? $" {SecondSignOutText.OnPremisesDisableNotConfirmed}" : "")));
        }

        // 7. Update snapshot with step results
        var finalSnapshot = snapshot with { Steps = new List<DisableStepResult>(steps) };
        try
        {
            PersistSnapshot(finalSnapshot);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to update snapshot file with final step results for operation {OpId}", opScope.OperationId);
        }

        // Determine overall success. AD disable / reset / revoke must each be OK; the Entra
        // disable may be OK or SKIPPED (skipped for synced users - see ShouldSkipEntraDisable).
        // The on-premises half is judged by itself too: with no cloud account of this one there are no cloud
        // steps to judge, and a cloud account left untouched leaves the run incomplete whatever the rest did.
        var onPremisesDone = IsOverallSuccess(disableAdResult.Status, resetPwResult.Status, "OK", "SKIPPED", lockdownOutcome);
        var cloudLeftUntouched = lookup.Kind is CloudLookupKind.NotTouched or CloudLookupKind.NameOnlyNotIncluded
            or CloudLookupKind.PlanChanged or CloudLookupKind.SeveralUnderTheSid or CloudLookupKind.Unreadable
            or CloudLookupKind.SourceNotEstablished;
        // A run that stopped on an error it did not expect is not a success, whatever its steps had done by then.
        // So is a run a refusal stopped among its writes.
        var stopped = stoppedOn is not null || refused is not null;
        var allMutationsSucceeded = !stopped && (cloud is null
            ? onPremisesDone && !cloudLeftUntouched
            : IsOverallSuccess(disableAdResult.Status, resetPwResult.Status, revokeResult.Status, disableEntraResult.Status, lockdownOutcome));

        // A revoke that was sent and not answered is not a failed step. When it is the only thing in doubt
        // the run's outcome is unknown, and it is said and filed as that rather than as a failure.
        var revokeUnconfirmedOnly = !stopped && revokeOutcome == RevokeOutcome.Undetermined && IsOverallSuccess(
            disableAdResult.Status, resetPwResult.Status, "OK", disableEntraResult.Status, lockdownOutcome);

        // On-premises done and the cloud account under the name left alone: not a failed step either, and
        // not a success - the run says what it did, what it did not touch, and what is to be done about it.
        var incompleteInTheCloud = !stopped && cloudLeftUntouched && onPremisesDone;

        // The writes that were sent, ended in an error and could not be read back - and the password reset the
        // directory did not answer. Such a step is neither made nor failed: the run is not a success with one,
        // and when every other step was made it is not a failure either - its outcome is not known.
        var notConfirmed = NotConfirmedSteps(disableAdResult, resetPwResult, lockdownOutcome, disableEntraResult);

        // A lockdown move withheld because the disable is not confirmed is that doubt's consequence, not a
        // step that failed: the run says it was not made, and is not a known failure for it.
        var lockdownWithheld = disableNotConfirmed && lockdownOutcome == LockdownOutcome.Skipped;
        var stepsUnconfirmedOnly = !stopped && notConfirmed.Count > 0 && !cloudLeftUntouched && IsOverallSuccess(
            AsIfMade(disableAdResult.Status), AsIfMade(resetPwResult.Status),
            cloud is null || revokeOutcome == RevokeOutcome.Undetermined ? "OK" : revokeResult.Status,
            cloud is null ? "SKIPPED" : AsIfMade(disableEntraResult.Status),
            lockdownOutcome == LockdownOutcome.NotConfirmed || lockdownWithheld ? LockdownOutcome.Moved : lockdownOutcome);
        var notConfirmedError = stopped || notConfirmed.Count == 0 ? null
            : stepsUnconfirmedOnly
                ? NotConfirmedError(
                    revokeOutcome == RevokeOutcome.Undetermined ? [.. notConfirmed, "RevokeEntraSessions"] : notConfirmed, lockdownWithheld)
                : FailedAndNotConfirmedError(notConfirmed);

        var overallSuccess = allMutationsSucceeded;
        var overallError = allMutationsSucceeded ? null
            : refused is not null ? RefusedAmongItsWrites(refused)
            : stoppedOn is not null ? StoppedAmongItsWrites(stoppedOn)
            : incompleteInTheCloud ? CloudLookupText.Incomplete(lookup.Detail!, lookup.Kind)
            : revokeUnconfirmedOnly ? RevokeUnconfirmedError
            : notConfirmedError ?? "One or more steps failed. Review step details and escalate for manual follow-up.";

        // 8. Audit the operation. A row that cannot be written is logged and does not stop what follows it:
        // the owed row and the notice are not this row's to withhold, and the page is not sent back to its
        // confirm form for a run that was made.
        try
        {
            // The writer does not throw for a row it could not write: it says so, and that is read here.
            // The grant the writes were sent under: as the last ask before a sent write held it, and every one when it changed.
            if (run.NotesHeld.Count > 0)
                servicedNote = run.NotesHeld[^1];
            var written = LogAudit(target, performedBy, ip, ticket, overallSuccess, steps, overallError, servicedNote,
                moveToLockdownOu, lockdownOutcome, lockdownStampOutcome, secondSignOut, revokeOutcome,
                revokeUnconfirmedOnly || stepsUnconfirmedOnly ? AuditResult.Undetermined : null, lookup.Kind, opScope.OperationId, refused,
                servicedNotesHeld: run.NotesHeld);
            if (written != JsonlWriteOutcome.Written)
            {
                _logger.LogError("The closing audit row of the disable of {Upn} could not be written ({Outcome})", target.UserPrincipalName, written);
                steps.Add(new DisableStepResult("AuditRow", "FAILED", ClosingRowNotWritten));
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "The audit row of the disable of {Upn} could not be written", target.UserPrincipalName);
            steps.Add(new DisableStepResult("AuditRow", "FAILED", ClosingRowNotWritten));
        }

        // The owed second sign-out is a durable record of its own: the row above is the disable's, and
        // "which accounts still owe a sign-out?" must be answerable without reading every disable's extra.
        // A row that cannot be written is logged and does not stop the notice below, which carries what is
        // owed too; the disable's own row already says it in its extra.
        if (secondSignOut is not (SecondSignOutState.NotNeeded or SecondSignOutState.NotKnown))
            TryLogSecondSignOutOwed(target, performedBy, ip, ticket, secondSignOut, revokeOutcome,
                (lookup.Kind is CloudLookupKind.Unreadable or CloudLookupKind.SourceNotEstablished
                    ? $"Sign-out owed for {target.UserPrincipalName}. {lookup.Detail} {OwedWithNothingWrittenText(secondSignOut, lookup.Kind)}"
                    : SecondSignOutText.OwedFor(target.UserPrincipalName, secondSignOut, revokeOutcome, isSynced,
                        disableEntraResult.Status == ReadBackText.NotConfirmed))
                + (lookup.Kind == CloudLookupKind.MatchedByName ? $" {lookup.Detail}" : "")
                + (isSynced && lookup.Kind == CloudLookupKind.MatchedByName ? $" {SecondSignOutText.SyncNotKnownForNameOnly}" : "")
                + (disableNotConfirmed ? $" {SecondSignOutText.OnPremisesDisableNotConfirmed}" : ""),
                cloud?.ObjectId, cloud is null ? null : graphClient?.TenantId);

        // 9. Send security team notification. One notice: for a run that leaves a sign-out owed, or whose
        // own sign-out is unconfirmed, it is not sent as a plain SUCCESS or FAILED - its subject, header and
        // status say what is not finished, and it carries what to do - so no second mail is needed to say so.
        var notification = await SendSecurityNotificationAsync(target, performedBy, ip, ticket, overallSuccess, steps,
            moveToLockdownOu, lockdownOutcome, lockdownStampOutcome, secondSignOut, revokeOutcome, revokeUnconfirmedOnly,
            incompleteInTheCloud ? overallError : null, lookup.Kind, isSynced, notConfirmedError, stepsUnconfirmedOnly,
            disabledOnPremises && disableAdResult.Status != "OK", refused is not null ? overallError : null);

        // An emergency disable the security team never heard about is exactly what someone
        // will later go looking for, so the gap is recorded durably rather than only shown
        // once on a page the operator may already have closed.
        var disableNotice = SecurityNotificationText.DisableNoticeFor(secondSignOut);
        if (notification != SecurityNotificationOutcome.Sent)
            TryLogNotificationGap(target, performedBy, ip, ticket, notification, "EmergencyDisable", disableNotice);

        // 10. Return result. The account is handed back as the run left it: a lockdown move gave it a new
        // distinguished name, and a later action on it - Sign out again - must not go by the old one.
        var targetNow = lockdownOutcome == LockdownOutcome.Moved && MovedDn(target.DistinguishedName, lockdownOuDn!) is { } movedTo
            ? target with { DistinguishedName = movedTo }
            : target;
        // Completed as the closing row is filed: a run whose only open steps are not confirmed is Undetermined.
        opScope.Complete(revokeUnconfirmedOnly || stepsUnconfirmedOnly ? AuditResult.Undetermined
            : overallSuccess ? AuditResult.Success
            : AuditResult.Failed, overallError);
        return new EmergencyDisableResult(overallSuccess, overallError, finalSnapshot, steps, notification, secondSignOut, revokeOutcome,
            lookup.Kind, lookup.Detail, incompleteInTheCloud, targetNow, cloud is null || isSynced,
            cloud?.ObjectId, cloud is null ? null : graphClient?.TenantId, disabledOnPremises,
            !overallSuccess && !incompleteInTheCloud && (revokeUnconfirmedOnly || stepsUnconfirmedOnly));
    }

    /// <summary>A step's result before the step has run: a run that stops early says so of every step it did not reach.</summary>
    private static DisableStepResult NotReached(string step) => new(step, "NOT REACHED", null);

    /// <summary>
    /// What is owed for a run that wrote nothing in the cloud, in words: by hand for several accounts under the
    /// SID, now for a cloud account that could not be read.
    /// </summary>
    private static string OwedWithNothingWrittenText(SecondSignOutState state, CloudLookupKind kind) =>
        kind == CloudLookupKind.SourceNotEstablished ? CloudLookupText.WhatToDo(kind)
        : state == SecondSignOutState.OwedByHand ? SecondSignOutText.OwedByHand : CloudStateUnreadableRule.WhatToDo;

    /// <summary>What a disable says when an error no step caught stopped it among its writes.</summary>
    internal static string StoppedAmongItsWrites(string error) =>
        $"The run stopped on an error it did not expect ({error.Trim().TrimEnd('.')}). What its steps did before that stands: "
        + "review the step details, check the account, and run the disable again for what is missing.";

    /// <summary>
    /// What each write of one run asks as its last step before it is sent (<see cref="Authority"/>), and what became of
    /// those asks: the first refusal, which ends the run, and whether any write was sent before it.
    /// </summary>
    internal sealed class DisableRunAuthority(WriteAuthority? authority)
    {
        public WriteAuthority? Authority { get; } = authority;

        /// <summary>The refusal that stopped the run; null while every ask has let its write go.</summary>
        public WriteRefusal? Refusal { get; private set; }

        /// <summary>Whether a write of the run was sent.</summary>
        public bool Sent { get; private set; }

        /// <summary>A write's ask refused: the write is not sent, and the run makes no write after it.</summary>
        internal DisableStepResult Refused(string step, WriteRefusal refusal)
        {
            Refusal ??= refusal;
            return new DisableStepResult(step, NotMadeStatus, NotMadeBecause(refusal));
        }

        /// <summary>
        /// The servicer notes of the grants that let the run's writes go, in the order they first did: each the note the
        /// ask before a sent write held. Empty for an account that is not protected, and until a write was sent.
        /// </summary>
        public List<string> NotesHeld { get; } = [];

        /// <summary>A write's ask let it go, and it was handed to the directory or to Graph.</summary>
        internal void Went()
        {
            Sent = true;
            if (Authority?.ServicedNote is { } note && !NotesHeld.Contains(note))
                NotesHeld.Add(note);
        }
    }

    /// <summary>
    /// The closing row of a run whose first write's ask refused: the row its begun row is paired with, by the operation's
    /// id, saying that nothing was attempted and what refused. A row that cannot be written is said in the steps.
    /// </summary>
    private void LogClosedWithNothingWritten(
        ResolvedDirectoryPrincipal target, string performedBy, string ip, string ticket, List<DisableStepResult> steps, string nothingWritten,
        bool lockdownRequested, LockdownOutcome lockdownOutcome, LockdownStampOutcome lockdownStampOutcome, CloudLookupKind cloud,
        string operationId, WriteRefusal refused)
    {
        try
        {
            var written = LogAudit(target, performedBy, ip, ticket, false, steps, nothingWritten, servicedNote: null,
                lockdownRequested, lockdownOutcome, lockdownStampOutcome, SecondSignOutState.NotNeeded, RevokeOutcome.NotAttempted,
                null, cloud, operationId, refused, mutationAttempted: false);
            if (written != JsonlWriteOutcome.Written)
            {
                _logger.LogError("The closing audit row of the disable of {Upn} could not be written ({Outcome})", target.UserPrincipalName, written);
                steps.Add(new DisableStepResult("AuditRow", "FAILED", ClosingRowNotWritten));
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "The audit row of the disable of {Upn} could not be written", target.UserPrincipalName);
            steps.Add(new DisableStepResult("AuditRow", "FAILED", ClosingRowNotWritten));
        }
    }

    /// <summary>Ends the run's writes once a write's ask has refused; the run closes as every run closes.</summary>
    private sealed class RunRefused : Exception;

    private static void StopIfRefused(DisableRunAuthority run)
    {
        if (run.Refusal is not null)
            throw new RunRefused();
    }

    /// <summary>The status of a write a run did not make because its ask refused, and of every write after it.</summary>
    internal const string NotMadeStatus = "NOT MADE";

    /// <summary>The row that names the refusal that stopped a run.</summary>
    internal const string RefusedStep = "Authorization";

    /// <summary>The step of a refusal of a write whose account is no longer where, or what, its protection check read.</summary>
    internal const string ChangedInTheDirectoryStep = "ChangedInTheDirectory";

    /// <summary>What a write's read at issue says of an account that changed in the directory since its protection was checked.</summary>
    /// <param name="withheld">The write not sent, once an earlier write of the run was: then only it and those after it were not written.</param>
    internal static string ChangedInTheDirectory(string why, string? withheld = null) => withheld is null
        ? $"The account changed in the directory since it was checked ({why.Trim().TrimEnd('.')}); nothing was written."
        : $"The account changed in the directory since it was checked ({why.Trim().TrimEnd('.')}): the {withheld} was not sent, nor any write after it.";

    /// <summary>Why a write was not made, in its row: the refusal, in the module's words for it.</summary>
    internal static string NotMadeBecause(WriteRefusal refusal) =>
        refusal.CouldNotBeMade ? "Not made - your permission to disable accounts could not be re-checked."
        : refusal.RefusedAt == WriteRefusal.AccountChangedStep ? $"Not made - {AuthorizationRecheck.AccountChanged.TrimEnd('.').ToLowerInvariant()}."
        : refusal.RefusedAt == ChangedInTheDirectoryStep ? "Not made - the account changed in the directory since it was checked."
        : refusal.OfTheTarget ? "Not made - you may no longer service this protected account."
        : "Not made - your permission to disable accounts could no longer be confirmed.";

    /// <summary>What a disable says when the first write's ask refused: nothing was written, and the account was not disabled.</summary>
    /// <param name="lastRead">The account's on-premises enabled state as this run last read it, before the refusal; null when not known.</param>
    internal static string NothingWrittenAtTheFirstWrite(WriteRefusal refusal, bool? lastRead) =>
        $"{NotMadeBecause(refusal)} " + lastRead switch
        {
            true => "Nothing was written: this run sent no disable, and when it last read the account, before the refusal, it was enabled on-premises.",
            false => "Nothing was written: this run sent no disable, and when it last read the account, before the refusal, it was already disabled on-premises.",
            null => "Nothing was written: this run sent no disable, and the account's on-premises state was not known when it last read it, before the refusal.",
        };

    /// <summary>What a disable says when a write's ask refused after an earlier write of the run was sent.</summary>
    internal static string RefusedAmongItsWrites(WriteRefusal refusal) =>
        $"The run stopped among its writes: {NotMadeBecause(refusal).Replace("Not made - ", "", StringComparison.Ordinal).TrimEnd('.')}. "
        + "What its steps did before that stands, and the steps marked NOT MADE were not sent: review the step details, check the account, and run the disable again for what is missing.";

    /// <summary>The steps of a run whose write was sent and whose outcome is not known, in the order they ran. Pure.</summary>
    internal static List<string> NotConfirmedSteps(
        DisableStepResult disableAd, DisableStepResult resetPassword, LockdownOutcome lockdown, DisableStepResult disableEntra)
    {
        var steps = new List<string>();
        if (disableAd.Status == ReadBackText.NotConfirmed) steps.Add(disableAd.Step);
        if (resetPassword.Status == ReadBackText.NotConfirmed) steps.Add(resetPassword.Step);
        if (lockdown == LockdownOutcome.NotConfirmed) steps.Add("LockdownMove");
        if (disableEntra.Status == ReadBackText.NotConfirmed) steps.Add(disableEntra.Step);
        return steps;
    }

    /// <summary>A step's status with "not confirmed" read as made: what the run would come to if it was.</summary>
    private static string AsIfMade(string status) => status == ReadBackText.NotConfirmed ? "OK" : status;

    /// <summary>What a disable says when no step is known to have failed and the outcome of some is not known.</summary>
    /// <param name="lockdownWithheld">Whether the lockdown move was not made because the on-premises disable is not confirmed.</param>
    internal static string NotConfirmedError(IEnumerable<string> steps, bool lockdownWithheld = false) =>
        $"Whether these steps were made could not be confirmed: {string.Join(", ", steps)}. No step that the run's result depends on failed. "
        + (lockdownWithheld ? "The account was NOT moved to the lockdown OU, because its disable is not confirmed. " : "")
        + "Review the step details, check the account, and run the disable again for what is not in place.";

    /// <summary>What a disable says when a step failed or was not made and the outcome of others is not known.</summary>
    internal static string FailedAndNotConfirmedError(IEnumerable<string> steps) =>
        $"One or more steps failed or were not made, and whether these were made could not be confirmed: {string.Join(", ", steps)}. "
        + "Review step details and escalate for manual follow-up.";

    /// <summary>
    /// A point between two steps of a disable's writes. Production does nothing here. It is a test seam, as
    /// <see cref="CreateDirectoryRunspace"/> is: a test stops a run at one, to show that a run stopped among
    /// its writes still closes with its audit row, its owed decision and its notice.
    /// </summary>
    internal virtual void BetweenSteps(string next)
    {
    }

    /// <summary>
    /// The row that says how the cloud side was found, or null for the plain case of an account bound by its
    /// sync anchor, which needs no row.
    /// </summary>
    private static DisableStepResult? CloudAccountStep(CloudLookup lookup) => lookup.Kind switch
    {
        CloudLookupKind.MatchedByName => new DisableStepResult("CloudAccount", "MATCHED BY NAME", lookup.Detail),
        CloudLookupKind.NotTouched or CloudLookupKind.NameOnlyNotIncluded or CloudLookupKind.PlanChanged
            or CloudLookupKind.SeveralUnderTheSid or CloudLookupKind.SourceNotEstablished => new DisableStepResult("CloudAccount", "NOT TOUCHED", lookup.Detail),
        CloudLookupKind.None => new DisableStepResult("CloudAccount", "NONE", lookup.Detail),
        CloudLookupKind.Unreadable => new DisableStepResult("CloudAccount", "NOT READ", lookup.Detail),
        _ => null,
    };

    /// <summary>
    /// What the protected-principal check came to for one account and one operator: a refusal, or leave to go
    /// on - with the servicing note when the account is protected and this operator may service it.
    /// <see cref="Trace"/> and <see cref="TraceDetails"/> are what the operation trace is told of it.
    /// </summary>
    /// <see cref="Authority"/> is what each write of the run asks last: the operator's permission and, for a protected
    /// account, who may service it, decided again at every ask. <see cref="Typed"/> is the shared ask's refusal when that
    /// is what refused - the operator's permission, a check that could not be made - rather than the check itself.
    private sealed record ProtectionVerdict(
        string? Refusal, string? ServicedNote, string Trace, Dictionary<string, object?>? TraceDetails,
        WriteAuthority? Authority = null, WriteRefusal? Typed = null);

    /// <summary>
    /// The protected-principal check (fail closed) and, for a protected account, the servicing decision. One
    /// place for every time a run makes it - at its start, and again when a read shows the account is no
    /// longer where it was looked up - so that the two cannot come apart.
    /// </summary>
    /// <remarks>
    /// An authorised servicer may proceed. Protection is evaluated first and never weakened - servicing only
    /// decides whether THIS operator may act on a target already known to be protected.
    /// </remarks>
    private async Task<ProtectionVerdict> JudgeProtectionAsync(ResolvedDirectoryPrincipal target, WritePermission? permission)
    {
        var result = await _protectedPrincipalService.CheckAsync(target);
        if (result.CheckFailed)
        {
            return new ProtectionVerdict($"Protected principal check failed: {result.Reason}", null, "Failed",
                new Dictionary<string, object?> { ["reason"] = result.Reason });
        }

        var protectedRefusal = $"Target is a protected principal: {result.Reason}";
        var authority = permission?.ForTarget(result.IsProtected
            ? TargetProtection.Protected(_servicers, ServicerModuleId, result.MatchedRules, qualifier: null,
                new WriteRefusal(protectedRefusal, WriteRefusal.ProtectedPrincipalStep))
            : TargetProtection.NotProtected);
        var matched = result.IsProtected ? new Dictionary<string, object?> { ["matchedRules"] = result.MatchedRules } : null;

        // The operator's permission and, for a protected account, the servicer grant as it stands now: one ask, through the
        // shared piece. A servicer entry that could not be read is a check that could not be made, said as that - never
        // the protected account's refusal.
        if (await AuthorizationRecheck.RefusalAsync(authority, _logger, "an emergency disable") is { } refusal)
        {
            return refusal.OfTheTarget
                ? new ProtectionVerdict(protectedRefusal, null, "Blocked", matched)
                : new ProtectionVerdict(refusal.Message, null, "Failed", new Dictionary<string, object?> { ["reason"] = refusal.Message },
                    Typed: refusal);
        }

        return result.IsProtected
            ? new ProtectionVerdict(null, authority!.ServicedNote, "Serviced", matched, authority)
            : new ProtectionVerdict(null, null, "Success", null, authority);
    }

    /// <summary>
    /// The check as a disable makes it: one that throws is a check that failed - the run is refused, fail
    /// closed, with the refusal's audit row - and not an error that ends the run with no row at all.
    /// </summary>
    private async Task<ProtectionVerdict> JudgeProtectionForDisableAsync(ResolvedDirectoryPrincipal target, WritePermission? permission)
    {
        try
        {
            return await JudgeProtectionAsync(target, permission);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "The protected-principal check for the disable of {Upn} threw", target.UserPrincipalName);
            return new ProtectionVerdict($"Protected principal check failed: {ex.Message}", null, "Failed",
                new Dictionary<string, object?> { ["reason"] = ex.Message });
        }
    }

    /// <summary>What a run says of a protection check it made again because the account had moved since it was looked up.</summary>
    internal static string MovedSinceLookup(string? currentDn) =>
        $"The account has moved since it was looked up, so it was checked again where it is now: {currentDn}.";

    /// <summary>
    /// The session each of the four directory steps below opens (psl-8): the pre-state read, the disable, the lockdown
    /// move and the password reset.
    /// </summary>
    /// <remarks>
    /// Internal virtual as a TEST SEAM, GroupManagementService's shape (psl-7): a test hands back a session whose
    /// Import-Module and directory cmdlets are local functions, and calls the four steps - internal for that reason -
    /// directly. Production builds exactly the session each step used to build inline. Each step imports the module through
    /// ActiveDirectoryModuleImport: they cleared only the commands, so a record the import wrote past -ErrorAction Stop stayed
    /// in the stream and the step's own check took it - the pre-state read threw it as its error, the lockdown move refused
    /// as if its OU could not be read, and the disable and the reset reported FAILED after their write had been made.
    /// </remarks>
    internal virtual Runspace CreateDirectoryRunspace()
    {
        return DirectorySessionPool.DefaultRunspace();
    }

    /// <summary>The on-premises account as the directory holds it at the time of a read: its state, and where it is.</summary>
    /// <remarks>
    /// It carries what the protection check reads of an account - its names and its SID - as the read found them, so
    /// that the check is made on the account as it is, not as it was looked up.
    /// </remarks>
    internal sealed record OnPremisesState(bool Enabled, string? DistinguishedName)
    {
        public string? SamAccountName { get; init; }
        public string? UserPrincipalName { get; init; }
        public string? ObjectSid { get; init; }
        public string? Mail { get; init; }

        /// <summary>The object GUID the read returned: for an account held without one, the GUID its writes are bound to from then on.</summary>
        public string? ObjectGuid { get; init; }
    }

    /// <summary>Why an account held with neither its object GUID nor its SID is not read: nothing shows the object read is the one selected.</summary>
    internal const string NoImmutableIdentifier =
        "The account is held without its object GUID or its SID, so nothing shows that the object read under its name is the account selected.";

    /// <summary>What a read is told for an account that has no on-premises object to read.</summary>
    internal const string NoOnPremisesObject =
        "This account has no on-premises directory object. Emergency Disable cannot disable an account that exists only in the cloud: disable it in Entra ID.";

    /// <summary>
    /// Reads the validated on-premises account's state - enabled or not, and the distinguished name it has now.
    /// </summary>
    /// <remarks>
    /// By its object GUID, which a move does not change: a distinguished name read at the lookup names nothing
    /// once the account has been moved - by the lockdown step of this module's own disable, for one - and a read
    /// by it would answer "no such object" for an account that is there. Only an account with no GUID on record
    /// is read by the name it was resolved under. The answer carries the name the account has now, so the caller
    /// can tell that it moved.
    /// </remarks>
    /// <param name="adSlotHeld">
    /// Whether the caller holds the directory slot already: a step that reads the account back after its own
    /// write does, and the read takes none.
    /// </param>
    /// <param name="server">The domain controller to ask, when the read must be answered by one in particular; null asks any.</param>
    internal async Task<OnPremisesState> ReadAdEnabledState(
        ResolvedDirectoryPrincipal target, (string username, string password, string domain) creds, bool adSlotHeld = false,
        string? server = null)
    {
        var identity = !string.IsNullOrWhiteSpace(target.ObjectGuid) ? target.ObjectGuid : target.DistinguishedName;
        if (string.IsNullOrWhiteSpace(identity))
            throw new InvalidOperationException(NoOnPremisesObject);

        if (!adSlotHeld && !await _adThrottle.WaitAsync(TimeSpan.FromSeconds(30)))
            throw new TimeoutException("AD throttle timeout while reading pre-state.");

        try
        {
            return await Task.Run(() =>
            {
                using var runspace = CreateDirectoryRunspace();
                runspace.Open();
                using var ps = PowerShell.Create();
                ps.Runspace = runspace;

                ActiveDirectoryModuleImport.Import(ps);

                var credential = VaultCredential.ToPSCredential(creds.username, creds.password, creds.domain);

                ps.AddCommand("Get-ADUser")
                  .AddParameter("Identity", identity)
                  .AddParameter("Properties", new[] { "Enabled", "ObjectGUID", "SamAccountName", "UserPrincipalName", "SID", "mail" })
                  .AddParameter("Credential", credential)
                  .AddParameter("ErrorAction", "Stop");
                OnServer(ps, server);
                var result = ps.Invoke();
                ps.Commands.Clear();

                if (ps.HadErrors || result.Count == 0)
                {
                    var err = ps.Streams.Error.FirstOrDefault()?.Exception?.Message ?? "Get-ADUser returned no results.";
                    throw new InvalidOperationException(err);
                }

                // The state read is the validated account's. Read by GUID it is that object by construction;
                // the answer is still held to it, and it is what decides for an account read by name, where an
                // object that took the name since must not be read in the validated account's place.
                if (!string.IsNullOrEmpty(target.ObjectGuid))
                {
                    var freshGuid = result[0].Properties["ObjectGUID"]?.Value?.ToString();
                    if (!string.Equals(freshGuid, target.ObjectGuid, StringComparison.OrdinalIgnoreCase))
                        throw new InvalidOperationException($"Bound-object mismatch: expected GUID {target.ObjectGuid}, found {freshGuid}.");
                }
                else
                {
                    // Read by name, the object there now may be another that took the name. Only the SID the account
                    // was resolved with shows it is the same account; with no SID on record nothing does, and the
                    // read is refused rather than taken for the account selected.
                    var savedSid = ProtectedPrincipalIdEntry.CanonicalSid(target.ObjectSid)
                        ?? throw new InvalidOperationException(NoImmutableIdentifier);
                    var freshSid = ProtectedPrincipalIdEntry.CanonicalSid(result[0].Properties["SID"]?.Value?.ToString());
                    if (!string.Equals(freshSid, savedSid, StringComparison.Ordinal))
                        throw new InvalidOperationException($"Bound-object mismatch: the account under {identity} carries SID {freshSid ?? "(none)"}, not {savedSid}.");
                }

                // And an answer without the state is not "disabled".
                var enabled = result[0].Properties["Enabled"]?.Value as bool?
                    ?? throw new InvalidOperationException("Active Directory did not report whether the account is enabled.");
                string? Read(string name) => result[0].Properties[name]?.Value?.ToString() is { Length: > 0 } value ? value : null;
                return new OnPremisesState(enabled, Read("DistinguishedName"))
                {
                    SamAccountName = Read("SamAccountName"),
                    UserPrincipalName = Read("UserPrincipalName"),
                    ObjectSid = Read("SID"),
                    Mail = Read("mail"),
                    ObjectGuid = Read("ObjectGUID"),
                };
            });
        }
        finally
        {
            if (!adSlotHeld)
                _adThrottle.Release();
        }
    }

    /// <summary>
    /// The account as it stands once a read has said where it is now: the same account, under the distinguished
    /// name the directory gave, when that is not the one it was looked up under. Pure.
    /// </summary>
    /// <remarks>
    /// Everything the protection check reads of the account comes from the read: its distinguished name, its
    /// sAMAccountName, its user principal name, its SID and its mail address. A read that does not report one the
    /// check needs - the distinguished name, the sAMAccountName or the SID, which every directory account has, or a
    /// user principal name the directory supplied when the account was looked up - gives no account to check, and
    /// <c>Missing</c> names it. What was typed to look the account up is not its user principal name.
    /// A mail address the read does not report leaves the one the lookup had. The account is handed back as the same
    /// instance when nothing differs.
    /// </remarks>
    internal static (ResolvedDirectoryPrincipal? Now, string? Missing) AsItIsNow(ResolvedDirectoryPrincipal target, OnPremisesState read)
    {
        var missing = new List<string>();
        if (string.IsNullOrWhiteSpace(read.DistinguishedName)) missing.Add("distinguished name");
        if (string.IsNullOrWhiteSpace(read.SamAccountName)) missing.Add("sAMAccountName");
        if (string.IsNullOrWhiteSpace(read.ObjectSid)) missing.Add("SID");
        // Only a user principal name the directory itself supplied can be missing from a read: one the field holds
        // because the account was looked up by what was typed (its mail address) was never the account's.
        if (target.UserPrincipalNameFromDirectory && !string.IsNullOrWhiteSpace(target.UserPrincipalName)
            && string.IsNullOrWhiteSpace(read.UserPrincipalName))
            missing.Add("user principal name");
        if (missing.Count > 0)
            return (null, string.Join(", ", missing));

        static bool Same(string? a, string? b) => string.Equals(a ?? "", b ?? "", StringComparison.OrdinalIgnoreCase);

        // An account held without its GUID is bound, from this read on, to the GUID the read returned: the read was
        // shown to be the account by its SID, and the writes after it then verify that object, not a name.
        if (string.IsNullOrWhiteSpace(target.ObjectGuid) && !string.IsNullOrWhiteSpace(read.ObjectGuid))
            target = target with { ObjectGuid = read.ObjectGuid };
        var mail = read.Mail ?? target.PrimarySmtpAddress;
        var sid = ProtectedPrincipalIdEntry.CanonicalSid(read.ObjectSid) ?? read.ObjectSid;
        if (Same(target.DistinguishedName, read.DistinguishedName) && Same(target.SamAccountName, read.SamAccountName)
            && Same(target.UserPrincipalName, read.UserPrincipalName ?? target.UserPrincipalName)
            && Same(ProtectedPrincipalIdEntry.CanonicalSid(target.ObjectSid) ?? target.ObjectSid, sid) && Same(target.PrimarySmtpAddress, mail))
            return (target, null);

        return (target with
        {
            DistinguishedName = read.DistinguishedName,
            SamAccountName = read.SamAccountName,
            UserPrincipalName = read.UserPrincipalName ?? target.UserPrincipalName,
            ObjectSid = sid,
            PrimarySmtpAddress = mail,
        }, null);
    }

    /// <summary>What a run says of an account whose read did not report what the protection check needs: nothing is written.</summary>
    internal static string NotCheckable(string missing) =>
        $"The directory's read of the account did not report its {missing}, so the protection check cannot be made on the account as it is now.";

    /// <summary>What a run says of a protection check it made again because the account is not as it was looked up.</summary>
    internal static string ChangedSinceLookup(ResolvedDirectoryPrincipal before, ResolvedDirectoryPrincipal now) =>
        before with { ObjectGuid = now.ObjectGuid } == now
            ? $"The account was held without its object GUID: it was read under its name, shown to be the account by its SID, and checked again as read: {now.SamAccountName}, {now.DistinguishedName}."
        : string.Equals(before.DistinguishedName, now.DistinguishedName, StringComparison.OrdinalIgnoreCase)
            ? $"The account is not as it was looked up (its names or SID differ in the directory now), so it was checked again as it is now: {now.SamAccountName}, {now.DistinguishedName}."
            : MovedSinceLookup(now.DistinguishedName);

    /// <summary>
    /// The distinguished name an object has after a move into <paramref name="newParentDn"/>: its own relative
    /// name - everything up to the first comma no backslash escapes - under the new parent. Null when the name
    /// has no relative part to keep. Pure.
    /// </summary>
    internal static string? MovedDn(string? dn, string newParentDn)
    {
        if (string.IsNullOrWhiteSpace(dn)) return null;

        var backslashes = 0;
        for (var i = 0; i < dn.Length; i++)
        {
            if (dn[i] == '\\')
            {
                backslashes++;
                continue;
            }

            if (dn[i] == ',' && backslashes % 2 == 0)
                return i == 0 ? null : $"{dn[..i]},{newParentDn.Trim()}";

            backslashes = 0;
        }

        return null;
    }

    /// <summary>What a run is told when Entra ID's answer does not say whether the account is synced.</summary>
    internal const string SyncStateNotReported =
        "Entra ID did not report whether this account is synced from on-premises, and it is not assumed to be cloud-only.";

    /// <summary>One cloud object as Entra ID answered for it: what a run needs to know of it, and nothing decided yet.</summary>
    private sealed record CloudObject(CloudAccount Account, string? OnPremisesSid);

    private enum CloudReadStatus
    {
        Read,

        /// <summary>Entra ID answered, definitely, that it holds no such object.</summary>
        NotFound,

        /// <summary>No answer, a refusal, or an answer without what the run needs: nothing is known.</summary>
        Unreadable
    }

    private sealed record CloudObjectRead(CloudReadStatus Status, CloudObject? Object, string? Problem)
    {
        public static CloudObjectRead Unreadable(string problem) => new(CloudReadStatus.Unreadable, null, problem);
    }

    /// <summary>
    /// Reads one cloud object - by its object id or by a user principal name - and decides nothing about whose
    /// it is. Nothing here throws: an answer that is missing, refused or incomplete is its status and its
    /// reason. A definite "no such object" is <see cref="CloudReadStatus.NotFound"/>, which is an answer, and
    /// is never mixed with a state that could not be read.
    /// </summary>
    private async Task<CloudObjectRead> ReadCloudObjectAsync(GraphTokenClient graphClient, string address, string upnForLog)
    {
        JsonDocument? doc;
        System.Net.HttpStatusCode status;
        try
        {
            (doc, status) = await graphClient.GetWithStatusAsync(
                $"/users/{Uri.EscapeDataString(address)}?$select=id,accountEnabled,onPremisesSyncEnabled,onPremisesSecurityIdentifier,onPremisesDistinguishedName,displayName,userPrincipalName,createdDateTime");
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "The cloud account of {Upn} could not be read", upnForLog);
            return CloudObjectRead.Unreadable(ex.Message);
        }

        if (doc is null)
        {
            return status == System.Net.HttpStatusCode.NotFound
                ? new CloudObjectRead(CloudReadStatus.NotFound, null, $"Entra ID holds no account under {address}.")
                : CloudObjectRead.Unreadable($"Graph API returned {(int)status} reading user state.");
        }

        using (doc)
        {
            var root = doc.RootElement;

            // An answer that is not an object has none of what the run needs, and asking it for a property
            // throws: it is a state that could not be read, said as that.
            if (root.ValueKind != JsonValueKind.Object)
                return CloudObjectRead.Unreadable("Graph API answered the read of the account with something that is not an account.");

            var id = root.TryGetProperty("id", out var idProp) && idProp.ValueKind == JsonValueKind.String ? idProp.GetString() : null;
            if (string.IsNullOrWhiteSpace(id))
                return CloudObjectRead.Unreadable("Graph API response missing the account's object id.");

            if (!root.TryGetProperty("accountEnabled", out var enabledProp)
                || enabledProp.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
                return CloudObjectRead.Unreadable("Graph API response missing accountEnabled property.");

            // onPremisesSyncEnabled, read as three states by the one piece that reads it
            // (CloudPasswordResetService.ClassifySyncState): true is synced, a present null or false is cloud-only,
            // and a property that is absent or of another kind is an unanswered question. Unanswered is not
            // "cloud-only" - that reading skips the owed second sign-out and sends a write Entra rejects for a
            // synced account - so the read fails, and the cloud state is one that could not be read.
            // accountEnabled is on-prem mastered for synced users, so a direct Graph PATCH of it is rejected -
            // see ShouldSkipEntraDisable.
            var syncState = CloudPasswordResetService.ClassifySyncState(root);
            if (syncState == CloudPasswordResetService.SyncState.Unknown)
                return CloudObjectRead.Unreadable(SyncStateNotReported);

            var cloudSid = root.TryGetProperty("onPremisesSecurityIdentifier", out var sidProp) && sidProp.ValueKind == JsonValueKind.String
                ? sidProp.GetString()
                : null;

            // What names the object to a person, read with it: each is said as it was given, or left out.
            string? Text(string name) =>
                root.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
            var created = DateTimeOffset.TryParse(
                Text("createdDateTime"), System.Globalization.CultureInfo.InvariantCulture,
                System.Globalization.DateTimeStyles.AssumeUniversal, out var at)
                    ? at
                    : (DateTimeOffset?)null;

            return new CloudObjectRead(
                CloudReadStatus.Read,
                new CloudObject(
                    new CloudAccount(id, enabledProp.GetBoolean(), syncState == CloudPasswordResetService.SyncState.Synced,
                        Text("displayName"), Text("userPrincipalName"), created, Text("onPremisesDistinguishedName")),
                    cloudSid),
                null);
        }
    }

    /// <summary>
    /// Finds the cloud side of the validated account: the object to write to, or why there is none.
    /// </summary>
    /// <remarks>
    /// By the account's on-premises SID first: the cloud object synced from this account carries it whatever
    /// its name in the cloud is, so the search finds an account whose cloud name differs, and a name alone
    /// would not. It is asked with the module's own Graph client, of users only. Only when that search
    /// answers in full that Entra ID holds no object under the SID - or the account has no SID to search by -
    /// is the account read by the object id the lookup bound it to, when it holds one, and otherwise by its
    /// user principal name; what the object under that address is to this account is
    /// <see cref="ClassifyCloudObject"/>'s to say. "No cloud account" is concluded only from a full answer to
    /// both: a search or a read that was not answered is a state that could not be read. The answer is about
    /// the cloud side only. Whatever it is, a state that could not be read included, the on-premises steps
    /// of a disable run.
    /// </remarks>
    private async Task<CloudLookup> FindCloudAccountAsync(ResolvedDirectoryPrincipal target, GraphTokenClient graphClient)
    {
        var upn = target.UserPrincipalName;
        var sid = ProtectedPrincipalIdEntry.CanonicalSid(target.ObjectSid);

        if (sid is not null)
        {
            IReadOnlyList<string>? underTheSid;
            string? notAnswered;
            try
            {
                (underTheSid, _, notAnswered) = await GraphOnPremisesSidSource.SearchBySidAsync(graphClient, sid, groups: false);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "The search of Entra ID by the on-premises SID of {Upn} failed", upn);
                return new CloudLookup(CloudLookupKind.Unreadable, null, CloudLookupText.SidSearchNotAnswered(ex.Message));
            }

            if (underTheSid is null)
                return new CloudLookup(CloudLookupKind.Unreadable, null, CloudLookupText.SidSearchNotAnswered(notAnswered!));

            // More than one object under one SID: which of them is this account's cannot be said, so none is written.
            if (underTheSid.Count > 1)
                return new CloudLookup(CloudLookupKind.SeveralUnderTheSid, null, CloudLookupText.MoreThanOneUnderTheSid);

            if (underTheSid.Count == 1)
            {
                var listed = await ReadCloudObjectAsync(graphClient, underTheSid[0], upn);
                if (listed.Object is not { } own)
                {
                    return new CloudLookup(CloudLookupKind.Unreadable, null, listed.Status == CloudReadStatus.NotFound
                        ? CloudLookupText.ListedAndThenNotFound
                        : listed.Problem);
                }

                return ClassifyCloudObject(target, own.Account, own.OnPremisesSid);
            }
        }

        var byObjectId = !string.IsNullOrWhiteSpace(target.EntraObjectId);
        var address = byObjectId ? target.EntraObjectId! : upn;

        var read = await ReadCloudObjectAsync(graphClient, address, upn);
        if (read.Status == CloudReadStatus.NotFound)
        {
            return new CloudLookup(CloudLookupKind.None, null, sid is not null && !byObjectId
                ? CloudLookupText.NoCloudAccountBySidOrName(upn, TenantRead())
                : CloudLookupText.NoCloudAccount(upn, byObjectId, TenantRead()));
        }
        if (read.Object is not { } found)
            return new CloudLookup(CloudLookupKind.Unreadable, null, read.Problem);

        return ClassifyCloudObject(target, found.Account, found.OnPremisesSid);
    }

    /// <summary>
    /// The tenant the lookup reads, as a run names it: the one the module's Graph credential is for, by the ID
    /// of the secret that holds it. The tenant's own id is a field of that secret and is not written out.
    /// </summary>
    private string TenantRead() =>
        _moduleConfig?.GetSecretId("EmergencyDisable", "GraphDelineaSecretId") is { } secretId
            ? $"the tenant the module's Graph credential is for (Graph Delinea Secret ID {secretId})"
            : "the tenant the module's Graph credential is for";

    /// <summary>
    /// What a run does with a cloud account matched to the on-premises account by its name only. One switch:
    /// the three answers are <see cref="NameOnlyMatchRule"/>'s, and every path that meets such an account
    /// reads it here.
    /// </summary>
    internal static readonly NameOnlyMatchRule NameOnlyMatches = NameOnlyMatchRule.Offered;

    /// <summary>
    /// The cloud side of an account, looked up for the page to show before anything is confirmed: which cloud
    /// account a run would act on and how it is found, or why it would act on none. It reads and writes
    /// nothing else, and does not throw: a module with no Graph credential, or a lookup that fails, is a cloud
    /// state that could not be read.
    /// </summary>
    public async Task<CloudLookup> LookUpCloudAccountAsync(ResolvedDirectoryPrincipal target)
    {
        try
        {
            var graphClient = (await _graphClients.GetClientAsync("EmergencyDisable")).Client;
            return graphClient is null
                ? new CloudLookup(CloudLookupKind.Unreadable, null, GraphCredentialsUnavailable())
                : await FindCloudAccountAsync(target, graphClient);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "The cloud account of {Upn} could not be looked up", target.UserPrincipalName);
            return new CloudLookup(CloudLookupKind.Unreadable, null, ex.Message);
        }
    }

    /// <summary>
    /// Holds what a run finds in the cloud at its write to what the operator was shown and confirmed. Pure for
    /// testing.
    /// </summary>
    /// <remarks>
    /// A run writes in the cloud only to the object the operator was shown, found the way it was shown:
    /// another object, or another kind of match, is a plan that changed, and nothing is written for it. A
    /// match by name only is written only as the rule says - offered, it needs the operator's explicit
    /// inclusion - and is otherwise left untouched. A state that could not be read is not this piece's to
    /// judge: it is handed back as it is.
    /// </remarks>
    /// <param name="disables">
    /// Whether the run disables a cloud account that is not synced (a disable does; Sign out again only revokes): a
    /// cloud disable the confirmation did not include is then a plan that changed.
    /// </param>
    internal static CloudLookup HoldToWhatWasConfirmed(CloudLookup found, CloudConfirmation confirmed, NameOnlyMatchRule rule, bool disables = false)
    {
        if (found.Kind == CloudLookupKind.Unreadable)
            return found;

        var asShown = found.Kind == confirmed.Kind
            && string.Equals(found.Account?.ObjectId, confirmed.ObjectId, StringComparison.OrdinalIgnoreCase);
        if (!asShown)
            return new CloudLookup(CloudLookupKind.PlanChanged, null, CloudLookupText.PlanChanged(found));

        // The same object, found the same way - and no longer synced: the run would add a cloud disable that was not
        // what the operator confirmed, so it writes nothing in the cloud.
        if (disables && found.Account is { IsSynced: false } nowNotSynced && !confirmed.CloudDisableConfirmed)
            return new CloudLookup(CloudLookupKind.PlanChanged, null, CloudLookupText.PlanChangedToADisable(nowNotSynced));

        if (found.Kind != CloudLookupKind.MatchedByName)
            return found;

        return rule switch
        {
            NameOnlyMatchRule.WrittenWithoutAsking => found,
            NameOnlyMatchRule.Offered when confirmed.NameOnlyMatchIncluded =>
                found with { Detail = $"{found.Detail} {CloudLookupText.NameOnlyMatchConfirmed}" },
            _ => new CloudLookup(CloudLookupKind.NameOnlyNotIncluded, null, CloudLookupText.NameOnlyNotIncluded(found.Account!)),
        };
    }

    /// <summary>
    /// Whether the cloud still shows the account enabled, read by its object id after the on-premises disable
    /// and before the revoke, for the decision on the second sign-out. A read that cannot be made answers
    /// "still enabled": of the two mistakes, the one that leaves a sign-out owed is the safe one.
    /// </summary>
    /// <remarks>
    /// The read is held to the account as the first lookup was: classified again on what it carries, it must still be
    /// this object, shown this account's the same way - otherwise <c>Contradicted</c> says why, and nothing is sent to
    /// it. <c>NoLongerSynced</c>: it is not synced now, so no sync will disable it.
    /// </remarks>
    private async Task<(bool Enabled, string? Contradicted, bool NoLongerSynced)> ReadCloudBeforeTheRevokeAsync(
        ResolvedDirectoryPrincipal target, CloudAccount cloud, GraphTokenClient graphClient)
    {
        var again = await ReadCloudObjectAsync(graphClient, cloud.ObjectId, target.UserPrincipalName);
        if (again.Object is { } now)
        {
            var heldTo = ClassifyCloudObject(target, now.Account, now.OnPremisesSid);
            if (heldTo.Account is null || !string.Equals(heldTo.Account.ObjectId, cloud.ObjectId, StringComparison.OrdinalIgnoreCase))
                return (true, CloudLookupText.ContradictedBeforeTheRevoke(now.Account, heldTo.Detail), false);
            return (now.Account.Enabled, null, !now.Account.IsSynced);
        }

        _logger.LogWarning(
            "The cloud state of {Upn} could not be read after the on-premises disable ({Status}: {Problem}); a second sign-out is taken as owed",
            target.UserPrincipalName, again.Status, again.Problem);
        return (true, null, false);
    }

    /// <summary>
    /// What the cloud object found for the validated account is to that account. Pure for testing.
    /// </summary>
    /// <remarks>
    /// An on-premises SID on both sides decides it, either way: equal is the account's own copy, different is
    /// positive evidence that the object is another account's, whatever name they share - and that one is never
    /// written. Without that, the object the lookup bound the account to is the account's, and another object
    /// than that one is not. An object with NO on-premises identifier, for an account the lookup bound to
    /// nothing, gives no evidence against it and none for it: it is the tenant's account under this account's
    /// exact name, matched by name only - whether that is written is the operator's to say, on what the
    /// object is (<see cref="HoldToWhatWasConfirmed"/>). An identifier on the cloud object that cannot be compared - this account's SID was not read, or
    /// the identifier is not a SID - is not evidence of ownership either way, so that object is not written.
    /// </remarks>
    internal static CloudLookup ClassifyCloudObject(ResolvedDirectoryPrincipal target, CloudAccount account, string? cloudOnPremisesSid)
    {
        var cloudObjectId = account.ObjectId;
        var wanted = ProtectedPrincipalIdEntry.CanonicalSid(target.ObjectSid);
        var reported = ProtectedPrincipalIdEntry.CanonicalSid(cloudOnPremisesSid);

        if (wanted is not null && reported is not null)
        {
            if (!string.Equals(wanted, reported, StringComparison.Ordinal))
                return new CloudLookup(CloudLookupKind.NotTouched, null, CloudLookupText.AnotherAccounts);

            // Every immutable identifier held must agree: the SID matching does not outweigh an object id the lookup
            // bound the account to that is not this object's.
            return ProtectedPrincipalIdEntry.CanonicalGuid(target.EntraObjectId) is { } bound
                && !string.Equals(bound, ProtectedPrincipalIdEntry.CanonicalGuid(cloudObjectId), StringComparison.Ordinal)
                ? new CloudLookup(CloudLookupKind.NotTouched, null, CloudLookupText.IdentifiersDisagree(cloudObjectId, target.EntraObjectId!))
                : new CloudLookup(CloudLookupKind.Bound, account, null);
        }

        // No SID on both sides to decide it. The object the lookup bound the account to is the account's; any
        // other object, when the lookup bound one, is not.
        if (ProtectedPrincipalIdEntry.CanonicalGuid(target.EntraObjectId) is { } boundByTheLookup)
        {
            return string.Equals(boundByTheLookup, ProtectedPrincipalIdEntry.CanonicalGuid(cloudObjectId), StringComparison.Ordinal)
                ? new CloudLookup(CloudLookupKind.Bound, account, CloudLookupText.BoundByObjectId)
                : new CloudLookup(CloudLookupKind.NotTouched, null, CloudLookupText.NotTheBoundObject);
        }

        if (!string.IsNullOrWhiteSpace(cloudOnPremisesSid))
            return new CloudLookup(CloudLookupKind.NotTouched, null, CloudLookupText.NotComparable);

        // A synced object matched by its name only is synced from SOME on-premises account. The protection check was
        // made on this one; it covers the cloud object only when a stable identifier shows the object is synced from
        // it - and with no SID reported, none does here. A distinguished name is no such identifier: it can be
        // reused, and Entra ID can still report an old one. The immutable id Entra ID holds for a synced account
        // ("used to associate an on-premises Active Directory user account to their Microsoft Entra user object",
        // Graph v1.0 user resource) is not said there to hold any one directory attribute, so it is not matched to
        // one. Such an object could not be put to the check, and nothing is written to it.
        if (account.IsSynced)
            return new CloudLookup(CloudLookupKind.SourceNotEstablished, null, CloudLookupText.SourceNotEstablished(account));

        return new CloudLookup(CloudLookupKind.MatchedByName, account, CloudLookupText.MatchedByName(target.UserPrincipalName));
    }

    /// <summary>
    /// For directory-synced users, <c>accountEnabled</c> is mastered on-premises and Entra
    /// rejects a direct Graph PATCH of it ("on-premises mastered Directory Synced objects").
    /// The on-prem AD disable already handles the master copy, which propagates on the next
    /// directory sync, so the direct Entra disable is skipped for synced users. Pure for testing.
    /// </summary>
    internal static bool ShouldSkipEntraDisable(bool isSynced) => isSynced;

    /// <summary>
    /// Whether a second sign-out is owed after this run. Only for a synced account whose on-premises
    /// disable is made and which the cloud still shows enabled once it is: that is the one case with a
    /// window in which a new sign-in gets sessions the revoke of this run does not cover. A cloud-only account
    /// is disabled in the cloud by this run, and an account the cloud shows disabled has no window.
    /// Pure for testing.
    /// </summary>
    /// <remarks>
    /// And, apart from that window, whenever this run's own sign-out is not confirmed for an account the run
    /// left disabled somewhere: its refresh tokens and session cookies are still valid, and no sync changes that. That
    /// sign-out is owed NOW - not once the cloud shows the account disabled - and, where the window is open
    /// too, another after it. An account disabled nowhere owes nothing: the run failed, and is run again.
    /// </remarks>
    /// <param name="cloudStillEnabled">
    /// The cloud state this run's revoke was made in: for a synced account the read made AFTER the on-premises
    /// disable and BEFORE the revoke (<see cref="ReadCloudBeforeTheRevokeAsync"/>), true when that read could not be
    /// made; for an account that is not synced, whether this run's own cloud disable left it enabled.
    /// </param>
    /// <param name="revokeConfirmed">Whether Entra ID answered that this run's revoke was made.</param>
    internal static SecondSignOutState DecideSecondSignOut(bool disableAdSucceeded, bool cloudStillEnabled, bool revokeConfirmed)
    {
        // A cloud account left enabled after the on-premises disable is owed a sign-out once it is disabled,
        // whichever way that comes: by the next sync for a synced account, by a person for one that is not
        // synced and whose cloud disable this run did not make. No sync will ever close the second.
        var windowOpen = disableAdSucceeded && cloudStillEnabled;
        var disabledSomewhere = disableAdSucceeded || !cloudStillEnabled;

        if (!revokeConfirmed && disabledSomewhere)
            return windowOpen ? SecondSignOutState.OwedNowAndAfterSync : SecondSignOutState.OwedNow;

        return windowOpen ? SecondSignOutState.Owed : SecondSignOutState.NotNeeded;
    }

    /// <summary>
    /// Overall success accounting. The three on-prem/cloud-action mutations must each be OK; the
    /// Entra disable step may be OK or SKIPPED (skipped for synced users, see
    /// <see cref="ShouldSkipEntraDisable"/>). Pure for testing.
    /// </summary>
    /// <summary>What a disable says when every step was made and only the revoke's answer is missing.</summary>
    internal const string RevokeUnconfirmedError =
        "Whether the sign-in sessions were revoked could not be confirmed, and no step that the run's result depends on failed. Review the step details for what each step did, and use Sign out again.";

    internal static bool IsOverallSuccess(string disableAdStatus, string resetPwStatus, string revokeStatus, string disableEntraStatus, LockdownOutcome lockdown) =>
        disableAdStatus == "OK" &&
        resetPwStatus == "OK" &&
        revokeStatus == "OK" &&
        (disableEntraStatus == "OK" || disableEntraStatus == "SKIPPED") &&
        lockdown is LockdownOutcome.NotRequested or LockdownOutcome.Moved or LockdownOutcome.AlreadyInPlace;

    /// <summary>
    /// The maximum length of the AD <c>info</c> attribute (schema rangeUpper). The stamp refuses
    /// rather than truncating when an append would exceed it.
    /// </summary>
    internal const int InfoAttributeMaxLength = 1024;

    /// <summary>
    /// Decides the lockdown step without touching the directory. Everything decidable from the
    /// request flag, the disable outcome and the two DNs lives here so it is testable. Pure.
    /// </summary>
    /// <param name="disableNotConfirmed">
    /// Whether the AD disable was sent, ended in an error and could not be read back. The account may still be
    /// enabled, so it is not moved - and the row says that the disable is not confirmed, not that it failed.
    /// </param>
    internal static LockdownDecision DecideLockdown(
        bool requested, bool disableAdSucceeded, string? configuredOuDn, string? targetDn, bool disableNotConfirmed = false)
    {
        if (!requested)
            return new LockdownDecision(false, LockdownOutcome.NotRequested, null);

        if (string.IsNullOrWhiteSpace(configuredOuDn))
            return new LockdownDecision(false, LockdownOutcome.Failed,
                "Lockdown was requested but no lockdown OU is configured for this module. The account was NOT moved.");

        if (!disableAdSucceeded)
            return new LockdownDecision(false, LockdownOutcome.Skipped, disableNotConfirmed
                ? "Whether the AD disable was made is not confirmed; the account was not moved."
                : "AD disable did not succeed; the account was not moved.");

        if (string.IsNullOrWhiteSpace(targetDn))
            return new LockdownDecision(false, LockdownOutcome.Failed,
                "Lockdown was requested but the target has no distinguished name. The account was NOT moved.");

        var currentParent = ParentDnOf(targetDn);
        if (currentParent != null && string.Equals(currentParent, configuredOuDn.Trim(), StringComparison.OrdinalIgnoreCase))
            return new LockdownDecision(false, LockdownOutcome.AlreadyInPlace,
                "Account is already in the lockdown OU; no move was needed.");

        return new LockdownDecision(true, LockdownOutcome.Moved, null);
    }

    /// <summary>
    /// The parent container of a distinguished name: everything after the first comma that is
    /// not escaped by a backslash. RFC 4514 allows an escaped comma inside an RDN value
    /// (CN=Doe\, Jane), so a naive Split(',') picks the wrong parent for those objects. Returns
    /// null when the DN has no parent component. Pure.
    /// </summary>
    internal static string? ParentDnOf(string? dn)
    {
        if (string.IsNullOrWhiteSpace(dn)) return null;

        var backslashes = 0;
        for (var i = 0; i < dn.Length; i++)
        {
            if (dn[i] == '\\')
            {
                backslashes++;
                continue;
            }

            if (dn[i] == ',' && backslashes % 2 == 0)
            {
                var parent = dn[(i + 1)..].Trim();
                return parent.Length == 0 ? null : parent;
            }

            backslashes = 0;
        }

        return null;
    }

    /// <summary>
    /// Builds the new <c>info</c> value: the existing content, then the stamp on its own line.
    /// ADUC renders info as the multi-line Notes box, so the separator is CRLF, matching the
    /// source script (Set-AccountSecurityHold.ps1). A prior stamp is never removed - nothing in
    /// this app may parse the stamp (owner ruling 2026-10-05), so it cannot be recognised to be
    /// replaced. Refuses rather than truncating when the result would exceed the schema limit.
    /// Pure.
    /// </summary>
    internal static LockdownStampResult BuildLockdownStamp(
        string? existingInfo, string previousParentDn, DateTime timestamp)
    {
        var line = $"[EMERGENCY DISABLE {timestamp:yyyy-MM-dd}] previous OU: {previousParentDn}";

        var combined = string.IsNullOrEmpty(existingInfo)
            ? line
            : existingInfo + "\r\n" + line;

        if (combined.Length > InfoAttributeMaxLength)
            return new LockdownStampResult(false, null,
                $"Appending the lockdown stamp would exceed the {InfoAttributeMaxLength}-character limit of the info attribute " +
                $"({combined.Length} characters). Nothing was written; the previous OU is recorded in the operation snapshot and the audit entry.");

        return new LockdownStampResult(true, combined, null);
    }

    internal async Task<DisableStepResult> ExecuteDisableAD(
        ResolvedDirectoryPrincipal target, (string username, string password, string domain) creds, DisableRunAuthority run, bool adSlotHeld = false) =>
        (await ExecuteDisableADObservedAsync(target, creds, run, adSlotHeld, enabledBefore: true, server: null)).Step;

    /// <summary>
    /// A directory session a write was prepared on and is still to be sent on: open across the write's ask, so that the
    /// ask is the last thing awaited before the command is handed over. Disposing it closes the session.
    /// </summary>
    private sealed class DirectoryWrite(Runspace runspace, PowerShell shell, PowerShell reader, PSCredential credential) : IDisposable
    {
        public PowerShell Shell { get; } = shell;

        /// <summary>
        /// A second shell on the same session, for the read made at issue (<see cref="ReadAtIssue"/>): the write's own shell
        /// holds its command, built before the ask.
        /// </summary>
        public PowerShell Reader { get; } = reader;

        public PSCredential Credential { get; } = credential;

        public void Dispose()
        {
            Reader.Dispose();
            Shell.Dispose();
            runspace.Dispose();
        }
    }

    /// <summary>Opens a directory session for a write and imports the module: blocking, so run on the pool.</summary>
    private DirectoryWrite OpenDirectoryWrite((string username, string password, string domain) creds)
    {
        var runspace = CreateDirectoryRunspace();
        PowerShell? ps = null;
        PowerShell? reader = null;
        try
        {
            runspace.Open();
            ps = PowerShell.Create();
            ps.Runspace = runspace;
            ActiveDirectoryModuleImport.Import(ps);
            reader = PowerShell.Create();
            reader.Runspace = runspace;
            return new DirectoryWrite(runspace, ps, reader, VaultCredential.ToPSCredential(creds.username, creds.password, creds.domain));
        }
        catch
        {
            reader?.Dispose();
            ps?.Dispose();
            runspace.Dispose();
            throw;
        }
    }

    /// <summary>
    /// Opens a directory session for a write and builds the write's command on it, not sent: blocking, so run on the pool.
    /// </summary>
    private DirectoryWrite PrepareDirectoryWrite(
        (string username, string password, string domain) creds, Action<PowerShell, PSCredential> build)
    {
        var session = OpenDirectoryWrite(creds);
        try
        {
            build(session.Shell, session.Credential);
            return session;
        }
        catch
        {
            session.Dispose();
            throw;
        }
    }

    /// <summary>The on-premises disable, and the account's enabled state as last observed once it has run.</summary>
    /// <returns>
    /// The step, and whether the account is enabled as last observed: false once it is disabled, true when a read
    /// back found it enabled, <paramref name="enabledBefore"/> - the reading before - for a write that was never
    /// sent, what the read at issue showed for a write it withheld, and null when nothing says which (sent and not
    /// readable back).
    /// </returns>
    /// <param name="server">
    /// The controller the write is sent to, and the one a write that ended in an error is read back from. Null: the
    /// write goes to whichever answers, and such a write is not confirmed - another controller may not yet show it.
    /// </param>
    private async Task<(DisableStepResult Step, bool? EnabledAfter)> ExecuteDisableADObservedAsync(
        ResolvedDirectoryPrincipal target, (string username, string password, string domain) creds, DisableRunAuthority run, bool adSlotHeld,
        bool enabledBefore, string? server)
    {
        if (!adSlotHeld && !await _adThrottle.WaitAsync(TimeSpan.FromSeconds(30)))
            return (new DisableStepResult("DisableAD", "FAILED", "AD throttle timeout."), enabledBefore);

        // Whether the write itself was sent. An error from then on does not say that the write was not made -
        // a session that dropped, a timeout - so the account is read back and the step says what the read showed.
        var writeSent = false;
        var notVerified = false;
        try
        {
            // Prepared on the pool: the session opened and the command built, addressed to the account's object GUID. Then
            // the operator's permission is asked, as the last thing awaited, and on the worker that issues the write the
            // account is read again by that GUID and the write handed over, with nothing awaited between the two.
            var write = await Task.Run(() => PrepareDirectoryWrite(creds, (ps, credential) =>
            {
                ps.AddCommand("Set-ADUser")
                  .AddParameter("Identity", target.ObjectGuid)
                  .AddParameter("Enabled", false)
                  .AddParameter("Credential", credential)
                  .AddParameter("ErrorAction", "Stop");
                OnServer(ps, server);
            }));

            using (write)
            {
                var sent = await AuthorizationRecheck.SendOnPoolAsync(run.Authority, _logger, "an on-premises disable", () =>
                {
                    // Not where, or not what, its protection was checked on: not written, and nothing after it is.
                    var now = ReadAtIssue(write.Reader, target, target.DistinguishedName, write.Credential, server);
                    if (now.Changed is { } why)
                        return (run.Refused("DisableAD", ChangedRefusal(why, run, "on-premises disable")), (bool?)(now.Enabled ?? enabledBefore));

                    // Not readable: not sent, the step fails, and the run goes on to what it can still do.
                    if (now.NotRead is { } notRead)
                    {
                        notVerified = true;
                        _operationTrace.Step("DisableAD", "Failed", backend: "ActiveDirectory", details: new Dictionary<string, object?> { ["reason"] = notRead });
                        return (new DisableStepResult("DisableAD", "FAILED", NotVerifiedAtIssue(notRead)), (bool?)enabledBefore);
                    }

                    var ps = write.Shell;
                    writeSent = true;
                    run.Went();
                    ps.Invoke();
                    ps.Commands.Clear();

                    if (ps.HadErrors)
                        throw new InvalidOperationException(ps.Streams.Error.FirstOrDefault()?.Exception?.Message ?? "Set-ADUser -Enabled $false failed.");

                    _operationTrace.Step("DisableAD", "Success", backend: "ActiveDirectory", command: "Set-ADUser -Enabled $false", target: target.DistinguishedName);
                    return (new DisableStepResult("DisableAD", "OK", null), (bool?)false);
                });

                if (sent.Refusal is { } refusal)
                    return (run.Refused("DisableAD", refusal), enabledBefore);

                // The check at issue could not be made, so nothing was sent, and what was read before says nothing of the
                // account now: it is read again by its GUID before the run says anything of its state or decides what is
                // owed; a read that cannot be made leaves its state not known.
                return notVerified ? (sent.Result.Item1, await EnabledAsReadAgainAsync()) : sent.Result;
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "DisableAD step failed for {Target}", target.UserPrincipalName);
            _operationTrace.Step("DisableAD", "Failed", backend: "ActiveDirectory", command: writeSent ? "Set-ADUser -Enabled $false" : null, exception: ex);
            return writeSent
                ? await ReadTheDisableBackAsync(target, creds, ex.Message, server)
                : (new DisableStepResult("DisableAD", "FAILED", ex.Message), enabledBefore);
        }
        finally
        {
            if (!adSlotHeld)
                _adThrottle.Release();
        }

        async Task<bool?> EnabledAsReadAgainAsync()
        {
            try
            {
                return (await ReadAdEnabledState(target, creds, adSlotHeld: true, server)).Enabled;
            }
            catch (Exception readFailure)
            {
                _logger.LogError(readFailure, "{Target} could not be read again after its disable was not sent", target.UserPrincipalName);
                return null;
            }
        }
    }

    /// <summary>
    /// What the on-premises disable came to when it ended in an error after it was sent, by reading the account
    /// back by its GUID under the slot the step holds: disabled, the write is made and the error is kept beside
    /// it; still enabled, it failed; not readable, it is not confirmed.
    /// </summary>
    private async Task<(DisableStepResult Step, bool? EnabledAfter)> ReadTheDisableBackAsync(
        ResolvedDirectoryPrincipal target, (string username, string password, string domain) creds, string error, string? server)
    {
        // Read back only from the controller that took the write: another may not yet show it, either way.
        if (server is null)
        {
            _operationTrace.Step("DisableAD", "NotConfirmed", backend: "ActiveDirectory");
            return (new DisableStepResult("DisableAD", ReadBackText.NotConfirmed, ReadBackText.DisableNotConfirmed(error, ReadBackText.NoWriteController)), null);
        }

        OnPremisesState now;
        try
        {
            now = await ReadAdEnabledState(target, creds, adSlotHeld: true, server);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "The on-premises account {Target} could not be read back after its disable ended in an error", target.UserPrincipalName);
            _operationTrace.Step("DisableAD", "NotConfirmed", backend: "ActiveDirectory", exception: ex);
            return (new DisableStepResult("DisableAD", ReadBackText.NotConfirmed, ReadBackText.DisableNotConfirmed(error, ex.Message)), null);
        }

        if (now.Enabled)
            return (new DisableStepResult("DisableAD", "FAILED", ReadBackText.DisableNotInPlace(error)), true);

        _operationTrace.Step("DisableAD", "Success", backend: "ActiveDirectory", command: "Set-ADUser -Enabled $false", target: target.DistinguishedName,
            details: new Dictionary<string, object?> { ["foundInPlaceAfter"] = error });
        return (new DisableStepResult("DisableAD", "OK", ReadBackText.DisableFoundInPlace(error)), false);
    }

    /// <summary>
    /// Moves the target into the configured lockdown OU and appends the previous parent OU to
    /// its info attribute. Returns the step result and the outcome the caller folds into overall
    /// success. The stamp is deliberately NOT allowed to fail the move: its information is held
    /// authoritatively in the snapshot and the audit, so a stamp failure is reported loudly in
    /// the step detail while the move itself still counts as done.
    /// </summary>
    internal async Task<(List<DisableStepResult> Steps, LockdownOutcome Outcome, LockdownStampOutcome Stamp)> ExecuteMoveToLockdownOu(
        ResolvedDirectoryPrincipal target,
        (string username, string password, string domain) creds,
        string lockdownOuDn,
        DisableRunAuthority run,
        bool adSlotHeld = false,
        string? server = null)
    {
        if (!adSlotHeld && !await _adThrottle.WaitAsync(TimeSpan.FromSeconds(30)))
            return (Only("LockdownMove", "FAILED", "AD throttle timeout."), LockdownOutcome.Failed, LockdownStampOutcome.NotAttempted);

        // Whether the move itself was sent: an error from then on does not say that the account was not moved,
        // so where it is is read back.
        var moveSent = false;
        try
        {
            // Prepared on the pool - the session, the destination's read and the command, addressed to the account's object
            // GUID - then asked, then, on the worker that issues it, the account read again by that GUID and the move sent.
            // The session stays open for the stamp, which is asked for in its turn.
            var (write, ended) = await Task.Run(() =>
            {
                var session = OpenDirectoryWrite(creds);
                try
                {
                    var ps = session.Shell;

                    // Confirm the destination exists rather than letting Move-ADObject guess or
                    // fail obscurely. A missing OU fails the step closed - it never picks another.
                    ps.AddCommand("Get-ADOrganizationalUnit")
                      .AddParameter("Identity", lockdownOuDn)
                      .AddParameter("Credential", session.Credential)
                      .AddParameter("ErrorAction", "Stop");
                    OnServer(ps, server);
                    var ouLookup = ps.Invoke();
                    var ouLookupFailed = ps.HadErrors || ouLookup.Count == 0;
                    var ouLookupError = ps.Streams.Error.FirstOrDefault()?.Exception?.Message;
                    ps.Commands.Clear();
                    ps.Streams.Error.Clear();

                    if (ouLookupFailed)
                    {
                        var err = $"Configured lockdown OU could not be read: {ouLookupError ?? "no such organizational unit."} The account was NOT moved.";
                        _operationTrace.Step("LockdownMove", "Failed", backend: "ActiveDirectory", command: "Get-ADOrganizationalUnit");
                        session.Dispose();
                        return (null, (Only("LockdownMove", "FAILED", err), LockdownOutcome.Failed, LockdownStampOutcome.NotAttempted));
                    }

                    ps.AddCommand("Move-ADObject")
                      .AddParameter("Identity", target.ObjectGuid)
                      .AddParameter("TargetPath", lockdownOuDn)
                      .AddParameter("Credential", session.Credential)
                      .AddParameter("ErrorAction", "Stop");
                    OnServer(ps, server);
                    return ((DirectoryWrite?)session, default((List<DisableStepResult>, LockdownOutcome, LockdownStampOutcome)));
                }
                catch
                {
                    session.Dispose();
                    throw;
                }
            });

            if (write is null)
                return ended;

            using var held = write;
            var previousParent = ParentDnOf(target.DistinguishedName) ?? "(unknown)";
            var sent = await AuthorizationRecheck.SendOnPoolAsync(run.Authority, _logger, "a lockdown move", () =>
            {
                // Not where, or not what, its protection was checked on: not moved, and nothing after it is written.
                var now = ReadAtIssue(write.Reader, target, target.DistinguishedName, write.Credential, server);
                if (now.Changed is { } why)
                    return run.Refused("LockdownMove", ChangedRefusal(why, run, "lockdown move"));

                // Not readable: not moved, the step fails, and the run goes on.
                if (now.NotRead is { } notRead)
                {
                    _operationTrace.Step("LockdownMove", "Failed", backend: "ActiveDirectory", details: new Dictionary<string, object?> { ["reason"] = notRead });
                    return new DisableStepResult("LockdownMove", "FAILED", NotVerifiedAtIssue(notRead));
                }

                var ps = write.Shell;
                moveSent = true;
                run.Went();
                ps.Invoke();
                var moveFailed = ps.HadErrors;
                var moveError = ps.Streams.Error.FirstOrDefault()?.Exception?.Message;
                ps.Commands.Clear();
                ps.Streams.Error.Clear();

                if (moveFailed)
                    throw new InvalidOperationException(moveError ?? "Move-ADObject failed.");

                _operationTrace.Step("LockdownMove", "Success", backend: "ActiveDirectory", command: "Move-ADObject", target: lockdownOuDn);
                return (DisableStepResult?)null;
            });

            if (sent.Refusal is { } refusal)
                return ([run.Refused("LockdownMove", refusal)], LockdownOutcome.Skipped, LockdownStampOutcome.NotAttempted);
            if (sent.Result is { } notMoved)
                return ([notMoved], notMoved.Status == "FAILED" ? LockdownOutcome.Failed : LockdownOutcome.Skipped, LockdownStampOutcome.NotAttempted);

            // The stamp gets its OWN step row rather than a sentence inside this one: a
            // failed breadcrumb behind a green LockdownMove is invisible in the table, the
            // notification and the audit at once (edl-2). It is a write of its own, asked for in its turn, and held to the
            // name the move gave the account.
            var (stampOutcome, stampDetail) = await StampPreviousOuAsync(
                write, target, previousParent, MovedDn(target.DistinguishedName, lockdownOuDn), server, run);

            return (
                [
                    new DisableStepResult("LockdownMove", "OK", $"Moved to {lockdownOuDn}."),
                    new DisableStepResult("LockdownStamp", stampOutcome is null ? NotMadeStatus : StampStatus(stampOutcome.Value), stampDetail)
                ],
                LockdownOutcome.Moved,
                stampOutcome ?? LockdownStampOutcome.NotAttempted);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "LockdownMove step failed for {Target}", target.UserPrincipalName);
            _operationTrace.Step("LockdownMove", "Failed", backend: "ActiveDirectory", command: moveSent ? "Move-ADObject" : null, exception: ex);
            return moveSent
                ? await ReadTheMoveBackAsync(target, creds, lockdownOuDn, ex.Message, server, run)
                : (Only("LockdownMove", "FAILED", ex.Message), LockdownOutcome.Failed, LockdownStampOutcome.NotAttempted);
        }
        finally
        {
            if (!adSlotHeld)
                _adThrottle.Release();
        }
    }

    /// <summary>
    /// What the lockdown move came to when it ended in an error after it was sent, by reading where the account
    /// is by its GUID under the slot the step holds: in the lockdown OU, the move is made, the error is kept
    /// beside it and the breadcrumb is written; elsewhere, or not readable, it is not confirmed - the move may still finish.
    /// </summary>
    private async Task<(List<DisableStepResult> Steps, LockdownOutcome Outcome, LockdownStampOutcome Stamp)> ReadTheMoveBackAsync(
        ResolvedDirectoryPrincipal target, (string username, string password, string domain) creds, string lockdownOuDn, string error,
        string? server, DisableRunAuthority run)
    {
        string? whereItIs;
        string? notRead = null;
        try
        {
            // Read back only from the controller that took the move: another may not yet show it.
            whereItIs = server is null
                ? throw new InvalidOperationException(ReadBackText.NoWriteController)
                : (await ReadAdEnabledState(target, creds, adSlotHeld: true, server)).DistinguishedName;
            if (string.IsNullOrWhiteSpace(whereItIs))
                notRead = "the directory did not say where the account is";
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Where {Target} is could not be read back after its lockdown move ended in an error", target.UserPrincipalName);
            whereItIs = null;
            notRead = ex.Message;
        }

        if (notRead is not null)
        {
            _operationTrace.Step("LockdownMove", "NotConfirmed", backend: "ActiveDirectory",
                details: new Dictionary<string, object?> { ["reason"] = notRead });
            return (Only("LockdownMove", ReadBackText.NotConfirmed, ReadBackText.MoveNotConfirmed(error, notRead)),
                LockdownOutcome.NotConfirmed, LockdownStampOutcome.NotAttempted);
        }

        // Not there yet is not "not moved": the move that was sent may still finish, so it is not confirmed.
        if (!string.Equals(ParentDnOf(whereItIs), lockdownOuDn.Trim(), StringComparison.OrdinalIgnoreCase))
        {
            _operationTrace.Step("LockdownMove", "NotConfirmed", backend: "ActiveDirectory",
                details: new Dictionary<string, object?> { ["observedAt"] = whereItIs, ["error"] = error });
            return (Only("LockdownMove", ReadBackText.NotConfirmed, ReadBackText.MoveNotYetInPlace(error, whereItIs!)),
                LockdownOutcome.NotConfirmed, LockdownStampOutcome.NotAttempted);
        }

        _operationTrace.Step("LockdownMove", "Success", backend: "ActiveDirectory", command: "Move-ADObject", target: lockdownOuDn,
            details: new Dictionary<string, object?> { ["foundInPlaceAfter"] = error });

        // The breadcrumb is still to be written, in a session of its own: the one the move ran in is gone.
        var previousParent = ParentDnOf(target.DistinguishedName) ?? "(unknown)";
        (LockdownStampOutcome? Outcome, string Detail) stamped;
        DirectoryWrite? session = null;
        try
        {
            session = await Task.Run(() => OpenDirectoryWrite(creds));
            stamped = await StampPreviousOuAsync(session, target, previousParent, MovedDn(target.DistinguishedName, lockdownOuDn), server, run);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Lockdown stamp failed for {Target}", target.UserPrincipalName);
            stamped = (LockdownStampOutcome.Failed, $"Previous OU NOT stamped: {ex.Message}");
        }
        finally
        {
            session?.Dispose();
        }

        return (
            [
                new DisableStepResult("LockdownMove", "OK", ReadBackText.MoveFoundInPlace(lockdownOuDn, error)),
                new DisableStepResult("LockdownStamp", stamped.Outcome is { } outcome ? StampStatus(outcome) : NotMadeStatus, stamped.Detail)
            ],
            LockdownOutcome.Moved,
            stamped.Outcome ?? LockdownStampOutcome.NotAttempted);
    }

    /// <summary>One step, as the list shape the move method returns.</summary>
    private static List<DisableStepResult> Only(string step, string status, string? detail) =>
        [new DisableStepResult(step, status, detail)];

    /// <summary>
    /// Appends the previous parent OU to the moved object's info attribute, bound by ObjectGUID
    /// because the DN changed when the object moved. Returns its own outcome and a human-readable
    /// detail; it never throws out of the move step, because the stamp is a breadcrumb and not
    /// the record. The outcome is reported separately so a failed breadcrumb is visible rather
    /// than buried in a successful move's detail text (edl-2).
    /// </summary>
    /// <returns>The stamp's outcome and detail; a null outcome for a stamp not made because its ask refused.</returns>
    /// <param name="movedDn">The name the move gave the account: the stamp is written only to the account still there.</param>
    private async Task<(LockdownStampOutcome? Outcome, string Detail)> StampPreviousOuAsync(
        DirectoryWrite session, ResolvedDirectoryPrincipal target, string previousParentDn, string? movedDn, string? server, DisableRunAuthority run)
    {
        // Prepared on the pool on the move's own session - the Notes re-read and the write built - then asked, then, on the
        // worker that issues it, the account read again by its GUID and the stamp sent.
        var (ended, before, written) = await Task.Run(() => PrepareStamp(session.Shell, target, session.Credential, previousParentDn, server));
        if (ended is { } done)
            return done;

        BetweenSteps("LockdownStamp");
        var sent = await AuthorizationRecheck.SendOnPoolAsync(run.Authority, _logger, "a lockdown stamp", () =>
        {
            var now = ReadAtIssue(session.Reader, target, movedDn, session.Credential, server);
            if (now.Changed is { } why)
                return ((LockdownStampOutcome?)null, run.Refused("LockdownStamp", ChangedRefusal(why, run, "lockdown stamp")).Detail!);

            // Not readable: the breadcrumb is not added, the move stands, and the run goes on.
            if (now.NotRead is { } notRead)
            {
                _operationTrace.Step("LockdownStamp", "Failed", backend: "ActiveDirectory", details: new Dictionary<string, object?> { ["reason"] = notRead });
                return (LockdownStampOutcome.Failed, $"Previous OU NOT stamped. {NotVerifiedAtIssue(notRead)}");
            }

            // The stamp replaces the Notes with those it was built from and its line: Notes someone changed while the ask
            // waited are kept, and the breadcrumb is not added.
            if (!string.Equals(now.Info ?? "", before, StringComparison.Ordinal))
            {
                _operationTrace.Step("LockdownStamp", "Failed", backend: "ActiveDirectory", details: new Dictionary<string, object?> { ["reason"] = "notesChanged" });
                return (LockdownStampOutcome.Failed, NotesChangedWhileAsked(previousParentDn));
            }

            run.Went();
            return IssueStamp(session.Shell, target, session.Credential, server, before!, written!, previousParentDn);
        });

        if (sent.Refusal is { } refusal)
            return (null, run.Refused("LockdownStamp", refusal).Detail!);

        return sent.Result;
    }

    /// <summary>What a stamp says when the Notes changed between its preparation and its send: not written, the newer Notes kept.</summary>
    internal static string NotesChangedWhileAsked(string previousParentDn) =>
        "Previous OU NOT stamped: the Notes (info) changed while the permission was being confirmed, so the breadcrumb was not added "
        + $"and the newer Notes were kept. The previous OU ({previousParentDn}) is in the operation snapshot and the audit entry.";

    /// <summary>
    /// The stamp's preparation: the Notes re-read by the account's GUID and the write built on the session, not sent.
    /// Answers with the stamp's outcome when it ends here; otherwise with the Notes as read and as the write sets them.
    /// </summary>
    private ((LockdownStampOutcome?, string)? Ended, string? Before, string? Written) PrepareStamp(
        PowerShell ps, ResolvedDirectoryPrincipal target, PSCredential credential, string previousParentDn, string? server)
    {
        if (string.IsNullOrEmpty(target.ObjectGuid))
            return ((LockdownStampOutcome.Failed, "Previous OU NOT stamped: the target has no recorded ObjectGUID to bind the write to."), null, null);

        try
        {
            ps.AddCommand("Get-ADUser")
              .AddParameter("Identity", target.ObjectGuid)
              .AddParameter("Properties", new[] { "info" })
              .AddParameter("Credential", credential)
              .AddParameter("ErrorAction", "Stop");
            OnServer(ps, server);
            var reRead = ps.Invoke();
            var readFailed = ps.HadErrors || reRead.Count == 0;
            var readError = ps.Streams.Error.FirstOrDefault()?.Exception?.Message;
            ps.Commands.Clear();
            ps.Streams.Error.Clear();

            if (readFailed)
                return ((LockdownStampOutcome.Failed, $"Previous OU NOT stamped: could not re-read the moved object ({readError ?? "no object returned"})."), null, null);

            var existingInfo = reRead[0].Properties["info"]?.Value?.ToString();
            var stamp = BuildLockdownStamp(existingInfo, previousParentDn, DateTime.UtcNow);
            if (!stamp.Ok)
            {
                _operationTrace.Step("LockdownStamp", "Failed", backend: "ActiveDirectory", details: new Dictionary<string, object?> { ["reason"] = stamp.Error });
                return ((LockdownStampOutcome.Failed, $"Previous OU NOT stamped: {stamp.Error}"), null, null);
            }

            ps.AddCommand("Set-ADUser")
              .AddParameter("Identity", target.ObjectGuid)
              .AddParameter("Replace", new Hashtable { ["info"] = stamp.Value })
              .AddParameter("Credential", credential)
              .AddParameter("ErrorAction", "Stop");
            OnServer(ps, server);
            return (null, existingInfo ?? "", stamp.Value!);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Lockdown stamp failed for {Target}", target.UserPrincipalName);
            _operationTrace.Step("LockdownStamp", "Failed", backend: "ActiveDirectory", exception: ex);
            ps.Commands.Clear();
            ps.Streams.Error.Clear();
            return ((LockdownStampOutcome.Failed, $"Previous OU NOT stamped: {ex.Message}"), null, null);
        }
    }

    /// <summary>
    /// The stamp's write, built by <see cref="PrepareStamp"/>, handed over and read: run only once its ask has let it go.
    /// Sent, an error does not say the stamp is missing: the Notes are read back before it is called that.
    /// </summary>
    private (LockdownStampOutcome? Outcome, string Detail) IssueStamp(
        PowerShell ps, ResolvedDirectoryPrincipal target, PSCredential credential, string? server, string before, string written, string previousParentDn)
    {
        try
        {
            ps.Invoke();
            var writeFailed = ps.HadErrors;
            var writeError = ps.Streams.Error.FirstOrDefault()?.Exception?.Message;
            ps.Commands.Clear();
            ps.Streams.Error.Clear();

            if (writeFailed)
            {
                _operationTrace.Step("LockdownStamp", "Failed", backend: "ActiveDirectory", command: "Set-ADUser -Replace info");
                return ReadTheStampBack(ps, target, credential, server, before, written, writeError ?? "Set-ADUser -Replace info failed.", previousParentDn);
            }

            _operationTrace.Step("LockdownStamp", "Success", backend: "ActiveDirectory", command: "Set-ADUser -Replace info");
            return (LockdownStampOutcome.Stamped, $"Previous OU {previousParentDn} appended to the Notes (info) attribute.");
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Lockdown stamp failed for {Target}", target.UserPrincipalName);
            _operationTrace.Step("LockdownStamp", "Failed", backend: "ActiveDirectory", exception: ex);

            // Sent, an error does not say the stamp is missing: the Notes are read back before it is called that.
            return written is not null
                ? ReadTheStampBack(ps, target, credential, server, before!, written, ex.Message, previousParentDn)
                : (LockdownStampOutcome.Failed, $"Previous OU NOT stamped: {ex.Message}");
        }
    }

    /// <summary>
    /// What a stamp that ended in an error after it was sent came to, by reading the Notes back by the account's GUID
    /// from the controller that took it: exactly as this run wrote them - the Notes read before and this run's line -
    /// it is stamped; exactly as they were before, it is missing; anything else, not readable, or no controller known
    /// to have taken the write, it is not confirmed. A line an earlier run left, the same to the day, is not this run's.
    /// </summary>
    private (LockdownStampOutcome Outcome, string Detail) ReadTheStampBack(
        PowerShell ps, ResolvedDirectoryPrincipal target, PSCredential credential, string? server, string before, string written, string error,
        string previousParentDn)
    {
        string? info;
        try
        {
            // Read back only from the controller that took the write: another may not yet show it, either way.
            if (server is null)
                throw new InvalidOperationException(ReadBackText.NoWriteController);

            ps.Commands.Clear();
            ps.Streams.Error.Clear();
            ps.AddCommand("Get-ADUser")
              .AddParameter("Identity", target.ObjectGuid)
              .AddParameter("Properties", new[] { "info" })
              .AddParameter("Credential", credential)
              .AddParameter("ErrorAction", "Stop");
            OnServer(ps, server);
            var read = ps.Invoke();
            var failed = ps.HadErrors || read.Count == 0;
            var readError = ps.Streams.Error.FirstOrDefault()?.Exception?.Message;
            ps.Commands.Clear();
            ps.Streams.Error.Clear();
            if (failed)
                throw new InvalidOperationException(readError ?? "no object returned");
            info = read[0].Properties["info"]?.Value?.ToString();
        }
        catch (Exception readFailure)
        {
            _operationTrace.Step("LockdownStamp", "NotConfirmed", backend: "ActiveDirectory", exception: readFailure);
            return (LockdownStampOutcome.NotConfirmed,
                $"{error.Trim().TrimEnd('.')}. Whether the previous OU was stamped is NOT confirmed: the Notes could not be read back ({readFailure.Message.Trim().TrimEnd('.')}). The previous OU is in the operation snapshot and the audit entry.");
        }

        if (string.Equals(info ?? "", written, StringComparison.Ordinal))
        {
            _operationTrace.Step("LockdownStamp", "Success", backend: "ActiveDirectory", command: "Set-ADUser -Replace info",
                details: new Dictionary<string, object?> { ["foundInPlaceAfter"] = error });
            return (LockdownStampOutcome.Stamped,
                $"Found in place after an error: previous OU {previousParentDn} is in the Notes (info) attribute. The error: {error.Trim().TrimEnd('.')}.");
        }

        if (string.Equals(info ?? "", before, StringComparison.Ordinal))
            return (LockdownStampOutcome.Failed, $"Previous OU NOT stamped: {error.Trim().TrimEnd('.')}. Read back after the error: the Notes are as they were before it.");

        _operationTrace.Step("LockdownStamp", "NotConfirmed", backend: "ActiveDirectory");
        return (LockdownStampOutcome.NotConfirmed,
            $"{error.Trim().TrimEnd('.')}. Whether the previous OU was stamped is NOT confirmed: the Notes read back are neither as they were nor as this run wrote them. The previous OU is in the operation snapshot and the audit entry.");
    }

    /// <summary>The step status of a stamp's outcome.</summary>
    private static string StampStatus(LockdownStampOutcome outcome) => outcome switch
    {
        LockdownStampOutcome.Stamped => "OK",
        LockdownStampOutcome.NotConfirmed => ReadBackText.NotConfirmed,
        _ => "FAILED",
    };

    /// <param name="server">The controller the run's writes go to; null, whichever answers.</param>
    internal async Task<DisableStepResult> ExecuteResetPassword(
        ResolvedDirectoryPrincipal target, (string username, string password, string domain) creds, DisableRunAuthority run,
        bool adSlotHeld = false, string? server = null)
    {
        if (!adSlotHeld && !await _adThrottle.WaitAsync(TimeSpan.FromSeconds(30)))
            return new DisableStepResult("ResetPassword", "FAILED", "AD throttle timeout.");

        // Whether the reset itself was sent. A password cannot be read back, so a reset the directory did not
        // answer is not confirmed - neither made nor failed; one it answered with an error failed.
        var resetSent = false;
        try
        {
            // Prepared on the pool - the session, the new password and the command, addressed to the account's object GUID -
            // then asked, then, on the worker that issues it, the account read again by that GUID and the reset sent.
            using var write = await Task.Run(() => PrepareDirectoryWrite(creds, (ps, credential) =>
            {
                var newPassword = GenerateRandomPassword(32);
                var secureNewPassword = new System.Security.SecureString();
                foreach (var c in newPassword) secureNewPassword.AppendChar(c);

                ps.AddCommand("Set-ADAccountPassword")
                  .AddParameter("Identity", target.ObjectGuid)
                  .AddParameter("NewPassword", secureNewPassword)
                  .AddParameter("Reset")
                  .AddParameter("Credential", credential)
                  .AddParameter("ErrorAction", "Stop");
                OnServer(ps, server);
            }));

            var sent = await AuthorizationRecheck.SendOnPoolAsync(run.Authority, _logger, "a password reset", () =>
            {
                // Not where, or not what, its protection was checked on: not reset, and nothing after it is written.
                var now = ReadAtIssue(write.Reader, target, target.DistinguishedName, write.Credential, server);
                if (now.Changed is { } why)
                    return run.Refused("ResetPassword", ChangedRefusal(why, run, "password reset"));

                // Not readable: not reset, the step fails, and the run goes on.
                if (now.NotRead is { } notRead)
                {
                    _operationTrace.Step("ResetPassword", "Failed", backend: "ActiveDirectory", details: new Dictionary<string, object?> { ["reason"] = notRead });
                    return new DisableStepResult("ResetPassword", "FAILED", NotVerifiedAtIssue(notRead));
                }

                var ps = write.Shell;
                resetSent = true;
                run.Went();
                ps.Invoke();
                ps.Commands.Clear();

                if (ps.HadErrors)
                {
                    // The reset was sent: only an error record that shows the directory refused it is a failure.
                    var record = ps.Streams.Error.FirstOrDefault();
                    var err = record?.Exception?.Message ?? "Set-ADAccountPassword failed.";
                    var refused = record?.Exception is { } recorded && ResetRefused(new RuntimeException(err, recorded, record));
                    _operationTrace.Step("ResetPassword", refused ? "Failed" : "NotConfirmed", backend: "ActiveDirectory", command: "Set-ADAccountPassword -Reset");
                    return refused
                        ? new DisableStepResult("ResetPassword", "FAILED", err)
                        : new DisableStepResult("ResetPassword", ReadBackText.NotConfirmed, ReadBackText.ResetNotConfirmed(err, answered: true));
                }

                _operationTrace.Step("ResetPassword", "Success", backend: "ActiveDirectory", command: "Set-ADAccountPassword -Reset", target: target.DistinguishedName);
                return new DisableStepResult("ResetPassword", "OK", null);
            });

            return sent.Refusal is { } refusal ? run.Refused("ResetPassword", refusal) : sent.Result!;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "ResetPassword step failed for {Target}", target.UserPrincipalName);
            // Once the reset was sent, only an identifiable refusal is a failure: a lost reply, an unrecognised exception
            // or an error that names no refusal leaves it not confirmed - the directory may have changed the password.
            var notConfirmed = resetSent && !ResetRefused(ex);
            _operationTrace.Step("ResetPassword", notConfirmed ? "NotConfirmed" : "Failed", backend: "ActiveDirectory", exception: ex);
            return notConfirmed
                ? new DisableStepResult("ResetPassword", ReadBackText.NotConfirmed,
                    ReadBackText.ResetNotConfirmed(ex.Message, answered: DirectoryFailure.Read(ex) != DirectoryFailureKind.DidNotAnswer))
                : new DisableStepResult("ResetPassword", "FAILED", ex.Message);
        }
        finally
        {
            if (!adSlotHeld)
                _adThrottle.Release();
        }
    }

    /// <summary>
    /// Revokes the sign-in sessions of the cloud account a run has bound, addressed by its object id: the
    /// object signed out is the one that was read and shown to be the account's own, not whatever a name
    /// resolves to at the moment of the write.
    /// </summary>
    /// <remarks>
    /// It says which of four things happened (<see cref="ClassifyRevoke"/>), because they call for different
    /// next steps, and it never says more than it knows: "not sent" only for a request that provably never
    /// left, "refused" only for an answer that says the revoke was not made.
    /// </remarks>
    private async Task<(DisableStepResult Step, RevokeOutcome Outcome)> ExecuteRevokeEntraSessions(
        CloudAccount cloud, string upn, GraphTokenClient graphClient, DisableRunAuthority run)
    {
        const string command = "POST /users/{id}/revokeSignInSessions";

        // The token taken and the request built, then the operator's permission asked as the last thing awaited, then the
        // request handed over. A token that cannot be had is a request that never left.
        var sent = await SendPreparedAsync(graphClient, run, "a session revoke",
            token => graphClient.PreparePostNoContent($"/users/{Uri.EscapeDataString(cloud.ObjectId)}/revokeSignInSessions", null, token));
        if (sent.Refusal is { } refusal)
            return (run.Refused("RevokeEntraSessions", refusal), RevokeOutcome.NotAttempted);

        var attempt = sent.Result!;
        var (outcome, detail) = ClassifyRevoke(attempt);
        if (outcome == RevokeOutcome.Revoked)
        {
            _operationTrace.Step("RevokeEntraSessions", "Success", backend: "MicrosoftGraph", command: command, target: upn);
            return (new DisableStepResult("RevokeEntraSessions", "OK", null), outcome);
        }

        _logger.LogError(attempt.Failure, "RevokeEntraSessions for {Upn}: {Outcome} (status {Status})", upn, outcome, attempt.Status);
        _operationTrace.Step("RevokeEntraSessions", outcome == RevokeOutcome.Undetermined ? "Undetermined" : "Failed",
            backend: "MicrosoftGraph", command: command, exception: attempt.Failure,
            details: new Dictionary<string, object?> { ["outcome"] = outcome.ToString(), ["status"] = (int?)attempt.Status, ["graphError"] = attempt.SafeError });
        return (new DisableStepResult("RevokeEntraSessions", outcome == RevokeOutcome.Undetermined ? "UNDETERMINED" : "FAILED", detail), outcome);
    }

    /// <summary>
    /// What a revoke came to, from how far its request got and what was answered. Pure for testing.
    /// </summary>
    /// <remarks>
    /// Made: a 2xx that answers value true. Not sent: the request provably never left - nothing can have been revoked. Refused: an
    /// answered 4xx, which says the request was not carried out. Unknown: no answer at all, and equally a 5xx
    /// (or a 408), which says the service failed and not whether the revoke was made before it did. "Nothing
    /// was revoked" is said only where it is known.
    /// </remarks>
    /// <summary>
    /// One Graph write of a run: the token taken and the request built before the ask, then the ask and the handover
    /// (<see cref="AuthorizationRecheck.SendAsync{T}"/>). It reports how far the write got as the attempt-shaped writes
    /// do; a token that cannot be had, or a request that cannot be built, never left.
    /// </summary>
    private async Task<SentWrite<GraphWriteAttempt>> SendPreparedAsync(
        GraphTokenClient graphClient, DisableRunAuthority run, string write, Func<GraphTokenClient.TokenInHand, GraphTokenClient.PreparedWrite> prepare)
    {
        GraphTokenClient.PreparedWrite request;
        try
        {
            request = prepare(await graphClient.TakeTokenAsync());
        }
        catch (Exception ex)
        {
            return new SentWrite<GraphWriteAttempt>(null, new GraphWriteAttempt(GraphWriteStage.NotSent, null, null, ex));
        }

        // A send of the run only once it may have reached Graph: answered, or sent and not answered. One proven never to have
        // left is not; one that throws is not known not to have left, and counts. An earlier send is never un-counted.
        var sent = await AuthorizationRecheck.SendAsync(run.Authority, _logger, write, async () =>
        {
            GraphWriteAttempt attempt;
            try
            {
                attempt = await request.AttemptAsync();
            }
            catch
            {
                run.Went();
                throw;
            }

            if (attempt.Stage != GraphWriteStage.NotSent)
                run.Went();
            return attempt;
        });
        return sent;
    }

    internal static (RevokeOutcome Outcome, string? Detail) ClassifyRevoke(GraphWriteAttempt attempt)
    {
        switch (attempt.Stage)
        {
            case GraphWriteStage.NotSent:
                return (RevokeOutcome.NotSent, SessionRevokeText.NotSent(attempt.Failure?.Message ?? "the request could not be made"));
            case GraphWriteStage.Unanswered:
                return (RevokeOutcome.Undetermined, SessionRevokeText.Unanswered(attempt.Failure?.Message ?? "no answer was received"));
        }

        var status = attempt.Status is { } answered ? (int)answered : 0;

        // Microsoft's documentation of user: revokeSignInSessions (Graph v1.0) says: "If successful, this method returns
        // a 2xx series response code." Its example response is "HTTP/1.1 200 OK" with the body
        // {"@odata.context": "https://graph.microsoft.com/v1.0/$metadata#Edm.Boolean", "value": true}. The action
        // answers a Boolean, so a revoke is "revoked" only on its affirmative answer, value true: a success status with
        // value false, with no body, or with one that cannot be read does not say the sessions were revoked, and is
        // not confirmed.
        if (status is >= 200 and < 300)
            return AnsweredTrue(attempt.Body)
                ? (RevokeOutcome.Revoked, null)
                : (RevokeOutcome.Undetermined, SessionRevokeText.SuccessWithoutTrue(status));
        if (status is >= 400 and < 500 and not 408)
            return (RevokeOutcome.Refused, SessionRevokeText.Refused(status, attempt.SafeError));
        return (RevokeOutcome.Undetermined, SessionRevokeText.AnsweredWithoutSaying(status, attempt.SafeError));
    }

    /// <summary>Whether an action's answer is a JSON object whose <c>value</c> is true. Pure.</summary>
    internal static bool AnsweredTrue(string? body)
    {
        if (string.IsNullOrWhiteSpace(body))
            return false;
        try
        {
            using var doc = JsonDocument.Parse(body);
            return doc.RootElement.ValueKind == JsonValueKind.Object
                && doc.RootElement.TryGetProperty("value", out var value)
                && value.ValueKind == JsonValueKind.True;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    /// <summary>
    /// Whether a password reset that was sent failed with the directory's own refusal - an answer
    /// (<see cref="DirectoryFailureKind.Answered"/>: no such object, permission denied, a fault the server sent) - and so
    /// was not made. Anything else does not show that the password was not changed.
    /// </summary>
    internal static bool ResetRefused(Exception error) => DirectoryFailure.Read(error) == DirectoryFailureKind.Answered;

    /// <summary>What a run is told when the module's Graph secret is missing or incomplete.</summary>
    private string GraphCredentialsUnavailable() =>
        $"Graph API credentials unavailable from Delinea. Configure EmergencyDisable module's {_moduleConfig?.SecretIdFieldName("GraphDelineaSecretId") ?? "GraphDelineaSecretId"}.";

    /// <summary>What a run is told when the module's directory secret is missing or incomplete.</summary>
    private string AdCredentialsUnavailable() =>
        $"AD credentials unavailable from Delinea. Configure EmergencyDisable module's {_moduleConfig?.SecretIdFieldName("DelineaSecretId") ?? "DelineaSecretId"}.";

    /// <summary>
    /// Sign out again: revokes the sign-in sessions of an account that has been disabled, when a disable left
    /// a sign-out owed for it.
    /// </summary>
    /// <remarks>
    /// What it does follows from the account's state at the time of the run (<see cref="AssessSignOutAsync"/>),
    /// on both sides. The cloud showing it disabled and the directory too: the revoke completes the sign-out.
    /// The cloud showing it disabled and the directory showing it ENABLED: the revoke is made and the run is a
    /// warning - the account has to be disabled again - never "done". An on-premises account that cannot be
    /// read: nothing is sent, whatever the cloud shows - where the account is now, and so whether it is
    /// protected, is not known. Disabled on-premises with the cloud still showing it enabled: the revoke is
    /// made now - and so covers a disable whose own revoke was not made - and a further sign-out stays owed;
    /// that run is never "done" either. Disabled nowhere: refused, because this is not a general sign-out. A
    /// cloud state that cannot be read: nothing is sent. Every run writes its own audit row; only a run that
    /// sent a revoke mails. It uses the module's own credentials and the same ticket, protected-principal and
    /// servicing checks as the disable.
    /// </remarks>
    /// <param name="permission">What the sign-out needs of its operator, asked again as the last step before the revoke; required, as on the disable.</param>
    /// <param name="confirmedCloud">
    /// The cloud account as the check showed it and the operator confirmed it. Required: the revoke goes only
    /// to that object, found that way, and a match by name only is signed out only when it was included.
    /// </param>
    /// <param name="owedFor">
    /// The cloud object, and the tenant of its id, a disable left this sign-out owed for, when it acted on one: a revoke of
    /// another object settles nothing owed for it, and the row and the notice say it is still owed.
    /// </param>
    public Task<SecondSignOutResult> SignOutAgainAsync(
        ResolvedDirectoryPrincipal target, string ticket, string performedBy, string ip,
        WritePermission? permission, CloudConfirmation confirmedCloud,
        (string ObjectId, string? Tenant)? owedFor = null) =>
        RunSignOutAgainAsync(target, ticket, performedBy, ip, permission, confirmedCloud, owedFor);

    /// <summary>
    /// The check before the confirmation: the same ticket, protection and credential gates and the same reads
    /// of the account's state as <see cref="SignOutAgainAsync"/>, and nothing sent.
    /// </summary>
    /// <remarks>
    /// The write is confirmed knowing what it will do, and what it will do depends on the state the account
    /// is in, which is only known by reading it. A state in which a revoke would be sent answers
    /// <see cref="SecondSignOutOutcome.AwaitingConfirmation"/> with that sentence and writes no audit row: it
    /// is a read. A state in which none would be is the refusal it would be on the run itself, with its row,
    /// so an operator who asked for a sign-out and was refused is on record whether or not a confirmation was
    /// ever shown. The confirmed run reads the state again: it acts on the account as it is then.
    /// </remarks>
    public Task<SecondSignOutResult> CheckSignOutAgainAsync(
        ResolvedDirectoryPrincipal target, string ticket, string performedBy, string ip,
        WritePermission? permission) =>
        RunSignOutAgainAsync(target, ticket, performedBy, ip, permission, confirmedCloud: null);

    /// <param name="confirmedCloud">What the operator confirmed, for the run that sends; null for the check, which sends nothing.</param>
    private async Task<SecondSignOutResult> RunSignOutAgainAsync(
        ResolvedDirectoryPrincipal target, string ticket, string performedBy, string ip,
        WritePermission? permission, CloudConfirmation? confirmedCloud,
        (string ObjectId, string? Tenant)? owedFor = null)
    {
        var confirmed = confirmedCloud is not null;
        ticket = TicketGate.Sanitize(ticket);
        var upn = target.UserPrincipalName;

        // Where the run is and what it has done, for the row of an error that stops it: no exit of this
        // method - not a throw from the protection check, not one from opening the operation - leaves no row.
        var stage = "BeginOperation";
        RevokeOutcome? revokeSent = null;
        SecondSignOutResult? settled = null;

        try
        {
            using var opScope = _operationTrace.BeginOperation(
                module: "EmergencyDisable",
                action: confirmed ? "SecondSignOut" : "SecondSignOutCheck",
                actor: performedBy,
                ipAddress: ip,
                target: upn,
                ticket: ticket);

            // One exit for every run that sent no revoke: the trace, the refusal's audit row, the answer.
            SecondSignOutResult NotRevoked(SecondSignOutOutcome outcome, string step, string message, string? note = null, bool foundAtRecheck = false)
            {
                _operationTrace.Step(step, "Failed", details: new Dictionary<string, object?> { ["reason"] = message });
                opScope.Complete(false, message);
                LogSecondSignOut(target, performedBy, ip, ticket, outcome, message, note, refusedAt: step, foundAtRecheck: foundAtRecheck);
                return settled = new SecondSignOutResult(outcome, message);
            }

            // A refusal of the shared ask - the operator's permission, a check that could not be made - in its own words.
            SecondSignOutResult RefusedByTheAsk(WriteRefusal refusal) =>
                NotRevoked(SecondSignOutOutcome.Refused, refusal.RefusedAt, SecondSignOutText.StillOwed(refusal.Message.Replace(" Nothing was written.", "", StringComparison.Ordinal)),
                    foundAtRecheck: refusal.AtRecheck);

            stage = "TicketValidation";
            if (TicketGate.Problem(ticket) is { } ticketRefusal)
                return NotRevoked(SecondSignOutOutcome.Refused, "TicketValidation", SelfGrantRefusalRecord.TicketRefused(ticketRefusal));

            stage = "ProtectedPrincipalCheck";
            var protection = await JudgeProtectionAsync(target, permission);
            if (protection.Typed is { } askRefused)
                return RefusedByTheAsk(askRefused);
            if (protection.Refusal is { } protectionRefusal)
                return NotRevoked(SecondSignOutOutcome.Refused, "ProtectedPrincipalCheck", protectionRefusal);

            var servicedNote = protection.ServicedNote;
            var run = new DisableRunAuthority(protection.Authority);

            stage = "GetGraphCredentials";
            GraphTokenClient? graphClient;
            try
            {
                graphClient = (await _graphClients.GetClientAsync("EmergencyDisable")).Client;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "The Graph credential for the sign-out of {Upn} could not be fetched", upn);
                graphClient = null;
            }
            if (graphClient == null)
                return NotRevoked(SecondSignOutOutcome.Refused, "GetGraphCredentials",
                    SecondSignOutText.StillOwed(GraphCredentialsUnavailable()), servicedNote);

            stage = "ReadState";

            // The on-premises account first, by its object GUID: the directory says where it is now and what it is
            // called. An account that has moved or been renamed since it was looked up - into the lockdown OU by a
            // disable, for one - is this run's account as it is now, and the protection check, which reads group
            // and OU rules from where an account is, is made again on it before anything else. Only then is the
            // cloud account looked for, against that identity: a cloud account found under the name the account
            // had is not this one's. Everything the check reads of it comes from that read, and one that does not
            // report what the check needs sends nothing.
            var onPremisesRead = HasOnPremisesHalf(target)
                ? await ReadOnPremisesForSignOutAsync(target)
                : ((OnPremisesState?)null, (string?)null, "ReadEntraState");
            var (asItIsNow, notReported) = onPremisesRead.Item1 is { } read ? AsItIsNow(target, read) : (target, null);
            if (asItIsNow is null)
                return NotRevoked(SecondSignOutOutcome.Refused, "ProtectedPrincipalCheck",
                    SecondSignOutText.StillOwed(NotCheckable(notReported!)));
            if (!ReferenceEquals(asItIsNow, target))
            {
                stage = "ProtectedPrincipalCheck";
                var changed = ChangedSinceLookup(target, asItIsNow);
                target = asItIsNow;
                var again = await JudgeProtectionAsync(target, permission);
                if (again.Typed is { } askRefusedWhereItIs)
                    return RefusedByTheAsk(askRefusedWhereItIs);
                if (again.Refusal is { } refusedWhereItIs)
                    return NotRevoked(SecondSignOutOutcome.Refused, "ProtectedPrincipalCheck",
                        $"{refusedWhereItIs} {changed} Nothing was sent.");

                servicedNote = again.ServicedNote;
                run = new DisableRunAuthority(again.Authority);
                upn = target.UserPrincipalName;
                stage = "ReadState";
            }

            var plan = await AssessSignOutAsync(target, graphClient, confirmedCloud, onPremisesRead);
            if (plan.Cloud is not { } cloud)
                return NotRevoked(plan.Outcome, plan.Step, plan.Text, servicedNote);

            // The check ends here: the state is read, a revoke would be sent, and none is. What confirming
            // will do is the answer; a read leaves no audit row.
            if (!confirmed)
            {
                opScope.Complete(true, null);
                return settled = new SecondSignOutResult(SecondSignOutOutcome.AwaitingConfirmation, plan.Text, Cloud: plan.Shown);
            }

            stage = "RevokeEntraSessions";
            // The revoke asks the operator's permission as its last step before it is sent: refused, nothing is sent, and
            // the sign-out is still owed.
            var (revokeResult, revoke) = await ExecuteRevokeEntraSessions(cloud, upn, graphClient, run);
            if (run.Refusal is { } revokeRefused)
                return RefusedByTheAsk(revokeRefused);
            servicedNote = run.Authority?.ServicedNote ?? servicedNote;
            revokeSent = revoke == RevokeOutcome.NotSent ? null : revoke;

            // Never sent: nothing was written, so it is a refusal like the ones above it, with its row and no mail.
            if (revoke == RevokeOutcome.NotSent)
                return NotRevoked(SecondSignOutOutcome.RevokeNotSent, "RevokeEntraSessions",
                    $"{revokeResult.Detail} The sign-out is still owed.", servicedNote);

            // What the revoke came to, said with the state it was sent in. Made, the run ends as its plan said:
            // done only for an account disabled wherever it exists - never while the cloud still shows it
            // enabled, and never while it is enabled on-premises or its state there is not known.
            var (outcome, message) = revoke switch
            {
                RevokeOutcome.Revoked => (plan.Outcome, plan.Revoked),
                RevokeOutcome.Undetermined => (SecondSignOutOutcome.RevokeUndetermined, Said(
                    $"{plan.State} {revokeResult.Detail} Use {SecondSignOutText.Control} to send it again; until it is confirmed the sign-out is still owed.",
                    plan.MatchedByName)),
                _ => (SecondSignOutOutcome.RevokeFailed, Said(
                    $"{plan.State} Its sessions were not revoked. {revokeResult.Detail} The sign-out is still owed.",
                    plan.MatchedByName)),
            };
            // Done only on a state read after the revoke: the account the plan found disabled may have been re-enabled while
            // the ask waited, and can then sign in again. Read again - the cloud object, and the on-premises account it has -
            // and anything but disabled, or a read that cannot be made, leaves the revoke made and the sign-out STILL OWED.
            if (revoke == RevokeOutcome.Revoked && outcome == SecondSignOutOutcome.Done)
            {
                stage = "ReadStateAfterTheRevoke";
                if (await NotSettledAfterTheRevokeAsync(target, cloud, graphClient) is { } notSettled)
                {
                    outcome = SecondSignOutOutcome.SignedOutNowStillOwed;
                    message = Said(SecondSignOutText.RevokedNotSettled(upn, notSettled), plan.MatchedByName);
                }
                stage = "RevokeEntraSessions";
            }

            // A revoke of another object than the one a disable left this sign-out owed for settles nothing owed for that
            // one: it is never "done", and the row, the owed row and the notice say the first is STILL OWED.
            var owedElsewhere = revoke == RevokeOutcome.Revoked && owedFor is { } owed
                && !(string.Equals(owed.ObjectId, cloud.ObjectId, StringComparison.OrdinalIgnoreCase)
                    && string.Equals(owed.Tenant ?? "", graphClient.TenantId ?? "", StringComparison.OrdinalIgnoreCase));
            if (owedElsewhere)
            {
                if (outcome == SecondSignOutOutcome.Done)
                    outcome = SecondSignOutOutcome.SignedOutNowStillOwed;
                message = $"{message} {SecondSignOutText.AnotherObject(cloud.ObjectId, owedFor!.Value.ObjectId)}";
            }
            var done = outcome == SecondSignOutOutcome.Done;
            var revoked = revoke == RevokeOutcome.Revoked;

            // The cloud account the revoke went to is named by its own user principal name and object id beside the
            // on-premises identity whenever its name is not that one - found by the SID, it can differ, and the old
            // name may now be another person's.
            if (!string.Equals(cloud.UserPrincipalName, upn, StringComparison.OrdinalIgnoreCase))
                message = $"{message} {SecondSignOutText.SentTo(cloud)}";

            // The run's own row. One that cannot be written is logged and said, and stops nothing after it: the
            // revoke has its answer, the answer is what the run reports, and the notice does not wait on the row.
            // The writer's own answer is read as the disable's is: a row it says it dropped is not written.
            stage = "Record";
            var rowWritten = false;
            try
            {
                var written = LogSecondSignOut(target, performedBy, ip, ticket, outcome, message, servicedNote, refusedAt: null,
                    filedAs: revoke == RevokeOutcome.Undetermined ? AuditResult.Undetermined : null,
                    matchedByName: plan.MatchedByName is not null, sentTo: cloud);
                rowWritten = written == JsonlWriteOutcome.Written;
                if (!rowWritten)
                    _logger.LogError("The audit row of the sign-out of {Upn} ({Outcome}) could not be written ({Written})", upn, outcome, written);
            }
            catch (Exception rowFailure)
            {
                _logger.LogError(rowFailure, "The audit row of the sign-out of {Upn} ({Outcome}) could not be written", upn, outcome);
            }

            if (!rowWritten)
                message = $"{message} {SignOutRowNotWritten}";

            // The run's own row is written. Whatever fails from here - the owed row, the mail, its gap row -
            // does not unmake it: the answer stands. Its notice is "not attempted" until one has been: nothing
            // is said of a notice before the step that sends it.
            settled = new SecondSignOutResult(outcome, message, CloudObjectId: cloud.ObjectId, CloudTenant: graphClient.TenantId);

            // Signed out, and more is owed - after the sync, or because the account is enabled on-premises and has
            // to be disabled again: what is still owed is its own durable row, as after a disable. A row that
            // cannot be written is logged and does not stop the notice, which carries what is owed too.
            if (outcome is SecondSignOutOutcome.SignedOutNowStillOwed or SecondSignOutOutcome.SignedOutEnabledOnPremises)
                TryLogSecondSignOutOwed(target, performedBy, ip, ticket, SecondSignOutState.Owed, revoke, message,
                    owedElsewhere ? owedFor!.Value.ObjectId : cloud.ObjectId, owedElsewhere ? owedFor!.Value.Tenant : graphClient.TenantId);

            var details = new Dictionary<string, string>
            {
                ["Target UPN"] = upn,
                ["Target DN"] = target.DistinguishedName ?? "(unknown)",
                ["Cloud account"] = cloud.Enabled ? "Enabled" : "Disabled",
                // The object the revoke was sent to, whatever its answer: "signed out" is said only of an affirmative one.
                ["Revoke target"] = $"{cloud.Named}; object id {cloud.ObjectId}",
                [revokeResult.Step] = revokeResult.Status + (revokeResult.Detail != null ? $" - {revokeResult.Detail}" : ""),
                ["Second sign-out"] = outcome switch
                {
                    SecondSignOutOutcome.Done => "DONE",
                    SecondSignOutOutcome.RevokeUndetermined => "NOT CONFIRMED",
                    _ => "STILL OWED",
                },
            };
            if (revoked)
                details["Cloud account signed out"] = $"{cloud.Named}; object id {cloud.ObjectId}";
            if (plan.OnPremises is { } onPremisesState)
                details["On-premises account"] = onPremisesState;
            if (owedFor is { } owedObject)
                details["Sign-out owed for"] = $"cloud object {owedObject.ObjectId}: " + (owedElsewhere ? "STILL OWED - this revoke went to another object"
                    : done ? "settled by this revoke" : "not settled by this run");
            if (plan.MatchedByName is { } match)
                details["CloudAccount"] = $"MATCHED BY NAME - {match}";
            if (!rowWritten)
                details["AuditRow"] = $"FAILED - {SignOutRowNotWritten}";
            var notification = await DispatchNoticeAsync(
                target, performedBy, ip, NoticeActionFor(outcome), revoked, ticket, details, done ? null : message,
                SignOutNoticeState(outcome), SecurityNotificationText.SignOutNotice);
            // Only now is there something to say of the notice: what its dispatch came to.
            settled = settled with { Notification = notification };
            if (notification != SecurityNotificationOutcome.Sent)
                TryLogNotificationGap(target, performedBy, ip, ticket, notification, NoticeActionFor(outcome), SecurityNotificationText.SignOutNotice);

            opScope.Complete(revoked ? AuditResult.Success
                : revoke == RevokeOutcome.Undetermined ? AuditResult.Undetermined
                : AuditResult.Failed, revoked ? null : message);
            return settled;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Sign out again for {Upn} stopped on an error at {Stage}", upn, stage);

            // After the run's row: that row is the record, and the answer it describes is the answer.
            if (settled is not null)
                return settled;

            // Before it. Nothing sent is a refusal, as any other; a revoke already sent is not - its answer was
            // had and not recorded, so the row says what it was and is filed as an outcome still to be checked.
            var sent = revokeSent is not null;
            var message = sent
                ? $"Sign out again for {upn} stopped on an error after its revoke ({revokeSent}): {ex.Message}. The revoke is not otherwise recorded: check the account, and treat the sign-out as still owed."
                : SecondSignOutText.StillOwed($"Sign out again for {upn} stopped on an error at {stage}: {ex.Message}");
            var outcome = sent ? SecondSignOutOutcome.RevokeUndetermined : SecondSignOutOutcome.Refused;
            try
            {
                LogSecondSignOut(target, performedBy, ip, ticket, outcome, message, servicedNote: null,
                    refusedAt: sent ? null : stage, filedAs: sent ? AuditResult.Undetermined : null);
            }
            catch (Exception auditFailure)
            {
                _logger.LogError(auditFailure, "The audit row of the stopped sign-out of {Upn} could not be written", upn);
            }

            return new SecondSignOutResult(outcome, message);
        }
    }

    /// <summary>
    /// Reads the account's state for Sign out again - the cloud account, found as the disable finds it, and
    /// the on-premises account, whichever way the cloud stands - and says what follows from it. It writes
    /// nothing.
    /// </summary>
    /// <remarks>
    /// A state that cannot be read is "could not be read", never "disabled": with the cloud unreadable, or an
    /// on-premises account that cannot be read, nothing is sent. The second is fail closed for a further
    /// reason: the protection check judges the account by the distinguished name the page holds, and only this
    /// read, by GUID, says where the account is now. With the cloud showing it disabled and the directory read,
    /// what the run says is the directory's: done, or enabled on-premises. The on-premises state is read with the module's
    /// own directory credential, at the time of the run, from the validated account itself
    /// (<see cref="ReadAdEnabledState"/>). A cloud account that does not exist is said as that - there is
    /// nothing to sign out, and nothing left owed for it - and one that is another account's is not acted on.
    /// </remarks>
    /// <param name="heldTo">
    /// For the confirmed run, what the operator was shown and confirmed: the revoke goes only to that. Null for
    /// the check, which shows what is there.
    /// </param>
    /// <param name="onPremisesRead">
    /// The on-premises account as the run read it before this, for the account as it is now (<paramref name="target"/>).
    /// </param>
    private async Task<SignOutPlan> AssessSignOutAsync(
        ResolvedDirectoryPrincipal target, GraphTokenClient graphClient, CloudConfirmation? heldTo,
        (OnPremisesState? State, string? NotRead, string Step) onPremisesRead)
    {
        var upn = target.UserPrincipalName;

        var found = await FindCloudAccountAsync(target, graphClient);

        // The confirmed run is held to what was shown: another object, or another kind of match, sends nothing,
        // and a match by name only is signed out only when it was included. The check shows what is there -
        // except a match by name only that the rule never touches, which there is nothing to confirm for.
        var lookup = heldTo is not null
            ? HoldToWhatWasConfirmed(found, heldTo, NameOnlyMatches)
            : found.Kind == CloudLookupKind.MatchedByName && NameOnlyMatches == NameOnlyMatchRule.NeverTouched
                ? new CloudLookup(CloudLookupKind.NameOnlyNotIncluded, null, CloudLookupText.NameOnlyNotIncluded(found.Account!))
                : found;
        if (lookup.Kind == CloudLookupKind.PlanChanged)
            return SignOutPlan.Refuse(SecondSignOutOutcome.CloudPlanChanged, "ReadEntraState",
                $"{lookup.Detail} Nothing was sent. Use {SecondSignOutText.Control} once more to see what Entra ID holds now.");
        if (lookup.Kind == CloudLookupKind.NameOnlyNotIncluded)
            return SignOutPlan.Refuse(SecondSignOutOutcome.CloudAccountNotIncluded, "ReadEntraState",
                $"{lookup.Detail} Nothing was sent. {CloudLookupText.WhatToDo(CloudLookupKind.NameOnlyNotIncluded)}");
        if (lookup.Kind == CloudLookupKind.None)
            return SignOutPlan.Refuse(SecondSignOutOutcome.CloudAccountNotFound, "ReadEntraState", $"{lookup.Detail} Nothing was sent.");
        if (lookup.Kind is CloudLookupKind.NotTouched or CloudLookupKind.SeveralUnderTheSid or CloudLookupKind.SourceNotEstablished)
            return SignOutPlan.Refuse(SecondSignOutOutcome.CloudAccountNotBound, "ReadEntraState",
                $"{lookup.Detail} {CloudLookupText.WhatToDo(lookup.Kind)} Nothing was sent.");
        if (lookup.Account is not { } cloud)
            return SignOutPlan.Refuse(SecondSignOutOutcome.CloudStateUnreadable, "ReadEntraState",
                SecondSignOutText.StillOwed($"The cloud state of {upn} could not be read: {lookup.Detail}"));

        // A cloud account matched by its name is signed out as the disable signs it out, and every sentence
        // about it says how it was matched.
        var matchedByName = lookup.Kind != CloudLookupKind.MatchedByName ? null
            : cloud.IsSynced ? $"{lookup.Detail} {SecondSignOutText.SyncNotKnownForNameOnly}"
            : lookup.Detail;
        SignOutPlan Send(SignOutPlanKind kind, SecondSignOutOutcome outcome, string willDo, string revoked) =>
            SignOutPlan.Send(kind, cloud, outcome, willDo, SecondSignOutText.StateFor(kind, upn), revoked, matchedByName);

        // The on-premises account, whichever way the cloud stands: the cloud's "disabled" is only the last
        // sync's word, and an account that is enabled on-premises is not disabled, whatever the cloud shows.
        var hasOnPremises = HasOnPremisesHalf(target);
        var (onPremises, notRead, readStep) = onPremisesRead;

        SignOutPlan plan;
        if (!cloud.Enabled)
        {
            // Disabled in the cloud. What a revoke comes to is the on-premises account's to say - and whether one
            // may be sent at all: the protection check judges the account by where the page holds it, and only
            // the read of the on-premises account, by its GUID, says where it is now. An account that has an
            // on-premises half that cannot be read - or a synced one with none bound to read - may have moved to
            // where it is protected, and nothing here could tell: nothing is sent (fail closed).
            if (hasOnPremises && onPremises is null)
            {
                plan = SignOutPlan.Refuse(SecondSignOutOutcome.OnPremisesStateUnreadable, readStep, SecondSignOutText.StillOwed(
                    $"The cloud shows {upn} disabled, and its on-premises account could not be read ({notRead!.Trim().TrimEnd('.')}), so where it is now and whether it is protected there is not known"));
            }
            else if (!hasOnPremises && cloud.IsSynced)
            {
                plan = SignOutPlan.Refuse(SecondSignOutOutcome.OnPremisesStateUnreadable, "ReadADState", SecondSignOutText.StillOwed(
                    $"The cloud shows {upn} disabled and synced from on-premises, and no on-premises account is bound to it whose state could be read"));
            }
            else if (!hasOnPremises || onPremises is { Enabled: false })
            {
                // Disabled there too, or an account that has no on-premises half: the sign-out is done.
                plan = Send(SignOutPlanKind.CompleteTheSignOut, SecondSignOutOutcome.Done,
                    SecondSignOutText.WillDo(SignOutPlanKind.CompleteTheSignOut, upn, cloud.IsSynced), SecondSignOutText.Done(upn));
            }
            else
            {
                // ENABLED there: the sessions are revoked and the account is not disabled - a warning, never "done".
                plan = Send(SignOutPlanKind.SignOutEnabledOnPremises, SecondSignOutOutcome.SignedOutEnabledOnPremises,
                    SecondSignOutText.WillDo(SignOutPlanKind.SignOutEnabledOnPremises, upn, cloud.IsSynced),
                    SecondSignOutText.SignedOutEnabledOnPremises(upn, cloud.IsSynced));
            }
        }
        else if (!hasOnPremises)
        {
            // Still enabled in the cloud, and no on-premises half: there is no disable to follow, and no sync
            // concerns it.
            plan = cloud.IsSynced
                ? SignOutPlan.Refuse(SecondSignOutOutcome.OnPremisesStateUnreadable, "ReadADState", SecondSignOutText.StillOwed(
                    $"The cloud still shows {upn} enabled, and no on-premises account is bound to it whose state could be read"))
                : SignOutPlan.Refuse(SecondSignOutOutcome.AccountNotDisabled, "ReadEntraState", SecondSignOutText.NotDisabledCloudOnly(upn));
        }
        else if (onPremises is null)
        {
            // Still enabled in the cloud, and the on-premises state unknown: not taken for disabled.
            plan = SignOutPlan.Refuse(SecondSignOutOutcome.OnPremisesStateUnreadable, readStep, SecondSignOutText.StillOwed(
                $"The cloud still shows {upn} enabled, and its on-premises state could not be read: {notRead}"));
        }
        else
        {
            // Still enabled in the cloud. Whether there is a disable to follow is the on-premises account's state.
            plan = onPremises.Enabled
                ? SignOutPlan.Refuse(SecondSignOutOutcome.AccountNotDisabled, "ReadADState", SecondSignOutText.NotDisabled(upn))
                : Send(SignOutPlanKind.SignOutNowStillOwed, SecondSignOutOutcome.SignedOutNowStillOwed,
                    SecondSignOutText.WillDo(SignOutPlanKind.SignOutNowStillOwed, upn, cloud.IsSynced),
                    SecondSignOutText.SignedOutNowStillOwed(upn, cloud.IsSynced));
        }

        return plan with
        {
            Shown = found,
            OnPremisesRead = onPremises,
            OnPremises = !hasOnPremises ? null : onPremises is null ? $"Not read: {notRead}" : onPremises.Enabled ? "ENABLED" : "Disabled",
        };
    }

    /// <summary>
    /// The on-premises account's state for Sign out again, read with the module's own directory credential, or
    /// why it could not be read and the step that stopped it. It does not throw.
    /// </summary>
    private async Task<(OnPremisesState? State, string? NotRead, string Step)> ReadOnPremisesForSignOutAsync(ResolvedDirectoryPrincipal target)
    {
        try
        {
            var adCreds = await _moduleCredentials.GetCredentialsAsync("EmergencyDisable", "sign out again");
            if (adCreds == null)
                return (null, AdCredentialsUnavailable(), "GetADCredentials");

            // Read where the disable's writes went: from a writable controller of the account's own domain, located
            // now - or, with none located, from whichever answers.
            var (controller, _) = await LocateWriteControllerAsync(target);
            return (await ReadAdEnabledState(target, adCreds.Value, server: controller), null, "ReadADState");
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "The on-premises state of {Upn} could not be read for the sign-out", target.UserPrincipalName);
            return (null, ex.Message, "ReadADState");
        }
    }

    /// <summary>
    /// Why a revoke that the plan said settles the sign-out does not, as the account reads after it: the cloud object
    /// enabled or not readable, or its on-premises account enabled or not readable. Null when both are still disabled.
    /// </summary>
    private async Task<string?> NotSettledAfterTheRevokeAsync(ResolvedDirectoryPrincipal target, CloudAccount cloud, GraphTokenClient graphClient)
    {
        var cloudNow = await ReadCloudObjectAsync(graphClient, cloud.ObjectId, target.UserPrincipalName);
        if (cloudNow.Object is not { } read)
            return $"the cloud account could not be read ({(cloudNow.Problem ?? "no answer").Trim().TrimEnd('.')})";
        if (read.Account.Enabled)
            return "the cloud shows it enabled";
        if (!HasOnPremisesHalf(target))
            return null;

        var (state, notRead, _) = await ReadOnPremisesForSignOutAsync(target);
        return state is null ? $"its on-premises account could not be read ({(notRead ?? "no answer").Trim().TrimEnd('.')})"
            : state.Enabled ? "it is enabled on-premises"
            : null;
    }

    /// <summary>Whether the account has an on-premises object the directory can be asked about: one it names by GUID or by distinguished name.</summary>
    private static bool HasOnPremisesHalf(ResolvedDirectoryPrincipal target) =>
        !string.IsNullOrWhiteSpace(target.ObjectGuid) || !string.IsNullOrWhiteSpace(target.DistinguishedName);

    /// <summary>A sentence, with what the run says of how the cloud account was matched after it, when it says anything.</summary>
    private static string Said(string sentence, string? ofTheMatch) =>
        ofTheMatch is null ? sentence : $"{sentence} {ofTheMatch}";

    /// <summary>The action a run that sent a revoke is filed and mailed under: its own when more is owed after it.</summary>
    private static string NoticeActionFor(SecondSignOutOutcome outcome) =>
        outcome is SecondSignOutOutcome.SignedOutNowStillOwed or SecondSignOutOutcome.SignedOutEnabledOnPremises
            ? SignOutNowAction
            : SecondSignOutAction;

    /// <summary>
    /// The audit row of one run of Sign out again. A run that sent no revoke is a refusal row, as a refused
    /// disable is: it names the step that stopped it (<paramref name="refusedAt"/>) and that nothing was sent.
    /// The row of a revoke that was made is a success; whether the sign-out is thereby done is its own field,
    /// and a revoke made with more owed after it is filed under its own action, so no reader counts it as the
    /// last one.
    /// </summary>
    /// <returns>What became of the row, as the writer said.</returns>
    internal virtual JsonlWriteOutcome LogSecondSignOut(
        ResolvedDirectoryPrincipal target,
        string performedBy,
        string ip,
        string ticket,
        SecondSignOutOutcome outcome,
        string message,
        string? servicedNote,
        string? refusedAt,
        AuditResult? filedAs = null,
        bool matchedByName = false,
        CloudAccount? sentTo = null,
        bool foundAtRecheck = false)
    {
        var revoked = outcome is SecondSignOutOutcome.Done or SecondSignOutOutcome.SignedOutNowStillOwed
            or SecondSignOutOutcome.SignedOutEnabledOnPremises;
        var extra = refusedAt != null
            ? SelfGrantRefusalRecord.RefusalExtra(refusedAt)
            : new Dictionary<string, object?>();
        if (refusedAt != null && foundAtRecheck)
            extra[WriteRefusal.AtRecheckKey] = true;
        // A revoke sent to a cloud account matched by its name says so in its row, as the disable's row does.
        if (matchedByName)
            extra["cloudAccount"] = CloudLookupKind.MatchedByName.ToString();
        if (ProtectedPrincipalServicing.Extra(servicedNote) is { } serviced)
        {
            foreach (var (key, value) in serviced)
                extra[key] = value;
        }
        extra["outcome"] = outcome.ToString();
        // The cloud account the revoke was sent to, by its own name and id: the row's target is the on-premises name.
        if (sentTo is not null)
        {
            extra["cloudObjectId"] = sentTo.ObjectId;
            extra["cloudUserPrincipalName"] = sentTo.UserPrincipalName;
        }
        extra["secondSignOut"] = outcome switch
        {
            SecondSignOutOutcome.Done => "Done",
            SecondSignOutOutcome.SignedOutNowStillOwed or SecondSignOutOutcome.SignedOutEnabledOnPremises => "Owed",
            // Sent and not answered: whether it was made is not known, so the field says neither done nor not done.
            SecondSignOutOutcome.RevokeUndetermined => "Undetermined",
            _ => "NotDone",
        };

        return _audit.LogModuleAction(
            performedBy,
            ip,
            refusedAt != null ? SecondSignOutAction + "_Refused" : NoticeActionFor(outcome),
            "EmergencyDisable",
            target.UserPrincipalName,
            revoked,
            ticket,
            revoked ? null : message,
            extra,
            filedAs);
    }

    /// <summary>Disables the cloud account a run has bound, addressed by its object id, as the revoke is.</summary>
    /// <remarks>
    /// It says FAILED only where the disable is known not to have been made: the request provably never left,
    /// or Entra ID answered that it was not carried out (a 4xx). A request that was sent and not answered, or
    /// answered with a failure of the service (a 5xx, a 408), does not say whether the disable was made before
    /// it failed, so the object is read back by its id - and the step stays not confirmed whatever that one read
    /// shows, saying what it observed: the write may still land, or the read show a state from before it.
    /// </remarks>
    /// <returns>
    /// The step, and the cloud account's enabled state as last observed: false once the disable is answered, true when
    /// a read back found it enabled, the earlier reading for a request that did nothing, and null when nothing shows
    /// this run disabled it.
    /// </returns>
    private async Task<(DisableStepResult Step, bool? EnabledAfter)> ExecuteDisableEntra(
        CloudAccount cloud, string upn, GraphTokenClient graphClient, DisableRunAuthority run)
    {
        const string command = "PATCH /users/{id} accountEnabled=false";

        GraphWriteAttempt attempt;
        try
        {
            var sent = await SendPreparedAsync(graphClient, run, "a cloud disable",
                token => graphClient.PreparePatch($"/users/{Uri.EscapeDataString(cloud.ObjectId)}", new { accountEnabled = false }, token));
            if (sent.Refusal is { } refusal)
                return (run.Refused("DisableEntra", refusal), cloud.Enabled);
            attempt = sent.Result!;
        }
        catch (Exception ex)
        {
            // The attempt reports its own failures; whatever still escapes it is not known to be before the send.
            attempt = new GraphWriteAttempt(GraphWriteStage.Unanswered, null, null, ex);
        }

        var answered = attempt.Stage == GraphWriteStage.Answered;
        var status = attempt.Status is { } given ? (int)given : 0;
        if (answered && status is >= 200 and < 300)
        {
            _operationTrace.Step("DisableEntra", "Success", backend: "MicrosoftGraph", command: command, target: upn);
            return (new DisableStepResult("DisableEntra", "OK", null), false);
        }

        var error = answered
            ? $"Graph PATCH disable returned {status} {attempt.Status}" + (string.IsNullOrWhiteSpace(attempt.SafeError) ? "." : $": {attempt.SafeError}")
            : attempt.Failure?.Message ?? "the request could not be made";
        _logger.LogError(attempt.Failure, "DisableEntra step failed for {Upn} ({Stage}, status {Status})", upn, attempt.Stage, attempt.Status);
        _operationTrace.Step("DisableEntra", "Failed", backend: "MicrosoftGraph", command: command, exception: attempt.Failure,
            details: new Dictionary<string, object?> { ["stage"] = attempt.Stage.ToString(), ["status"] = (int?)attempt.Status, ["graphError"] = attempt.SafeError });

        if (attempt.Stage == GraphWriteStage.NotSent || (answered && status is >= 400 and < 500 and not 408))
            return (new DisableStepResult("DisableEntra", "FAILED", error), cloud.Enabled);

        var now = await ReadCloudObjectAsync(graphClient, cloud.ObjectId, upn);
        if (now.Object is not { } read)
        {
            _operationTrace.Step("DisableEntra", "NotConfirmed", backend: "MicrosoftGraph",
                details: new Dictionary<string, object?> { ["reason"] = now.Problem });
            return (new DisableStepResult("DisableEntra", ReadBackText.NotConfirmed,
                ReadBackText.CloudDisableNotConfirmed(error, now.Problem ?? "Entra ID gave no answer")), null);
        }

        // One read after a lost answer is what was observed, not what the write came to: the write stays not
        // confirmed either way, and an account found disabled is still owed as if enabled - nothing shows this run
        // disabled it.
        _operationTrace.Step("DisableEntra", "NotConfirmed", backend: "MicrosoftGraph",
            details: new Dictionary<string, object?> { ["observedEnabled"] = read.Account.Enabled, ["observedAt"] = DateTimeOffset.UtcNow, ["error"] = error });
        return (new DisableStepResult("DisableEntra", ReadBackText.NotConfirmed, ReadBackText.CloudDisableObserved(error, read.Account.Enabled)),
            read.Account.Enabled ? true : null);
    }

    private void PersistSnapshot(DisableSnapshot snapshot)
    {
        var logRoot = AuditLogRoot.Require(_config);
        var snapshotDir = Path.Combine(logRoot, "ExchangeAdminWeb", "snapshots");
        Directory.CreateDirectory(snapshotDir);

        var filePath = Path.Combine(snapshotDir, $"{snapshot.OperationId}.json");
        var tempPath = Path.Combine(snapshotDir, $"{snapshot.OperationId}.{Guid.NewGuid():N}.tmp");

        var options = new JsonSerializerOptions { WriteIndented = true, PropertyNamingPolicy = JsonNamingPolicy.CamelCase };
        var json = JsonSerializer.Serialize(snapshot, options);

        try
        {
            File.WriteAllText(tempPath, json);
            if (File.Exists(filePath))
                File.Replace(tempPath, filePath, null);
            else
                File.Move(tempPath, filePath);
        }
        finally
        {
            if (File.Exists(tempPath))
                try { File.Delete(tempPath); } catch { }
        }

        _logger.LogInformation("Snapshot persisted to {Path} for operation {OpId}", filePath, snapshot.OperationId);
    }

    /// <summary>
    /// The step row for a lockdown outcome decided without touching AD. Every run gets a row,
    /// including a declined one: an unticked box is the operator declining the protection the
    /// step exists to provide, which is a decision and not an absence.
    /// </summary>
    private static DisableStepResult LockdownStep(LockdownDecision decision) =>
        new("LockdownMove", StepStatusFor(decision.Outcome),
            decision.Detail ?? "Lockdown move was not requested by the operator.");

    internal static string StepStatusFor(LockdownOutcome outcome) => outcome switch
    {
        LockdownOutcome.Moved => "OK",
        LockdownOutcome.AlreadyInPlace => "SKIPPED",
        LockdownOutcome.Skipped => "SKIPPED",
        LockdownOutcome.Failed => "FAILED",
        LockdownOutcome.NotConfirmed => ReadBackText.NotConfirmed,
        _ => "NOT REQUESTED"
    };

    /// <summary>
    /// Table row class for a step status in the result table (edl-1). Declining the lockdown is
    /// a decision the operator is entitled to make, so NOT REQUESTED is neutral and must never
    /// land in the danger bucket beside a genuine failure - the page previously painted every
    /// status other than OK and SKIPPED red, which made an authorised choice look like an error
    /// on every run. Lives here rather than inline in the page so it is testable. Pure.
    /// </summary>
    internal static string RowClassFor(string status) => status switch
    {
        "OK" => "table-success",
        "SKIPPED" or "NOT REQUESTED" or "NONE" => "table-secondary",
        "OWED" or "UNDETERMINED" or ReadBackText.NotConfirmed or "MATCHED BY NAME" or "NOT TOUCHED" or "NOT READ" => "table-warning",
        _ => "table-danger"
    };

    /// <summary>
    /// Writes a durable audit row for an emergency disable that was REFUSED before any change
    /// was attempted.
    /// </summary>
    /// <remarks>
    /// Audit finding A28. Every refusal - a missing ticket, a failed or blocked
    /// protected-principal check, unavailable credentials, an unreadable pre-state, an
    /// unpersistable snapshot - returned before <see cref="LogAudit"/> and left nothing in the
    /// audit log. The operation trace recorded them, but the trace is diagnostic: different
    /// store, different retention, different readers. "Who tried to emergency-disable this
    /// account and was stopped?" could not be answered from the durable record at all.
    ///
    /// An attempt on a protected principal is exactly the event someone will later go looking
    /// for, and it was the one leaving no trace.
    /// </remarks>
    private void LogRefusal(
        ResolvedDirectoryPrincipal target,
        string performedBy,
        string ip,
        string ticket,
        string step,
        string reason)
    {
        _audit.LogModuleAction(
            performedBy,
            ip,
            "EmergencyDisable_Refused",
            "EmergencyDisable",
            target.UserPrincipalName,
            false,
            ticket,
            reason,
            SelfGrantRefusalRecord.RefusalExtra(step));
    }

    /// <summary>The same row for a refusal of the shared ask: recorded by what refused, as it is wherever it is found.</summary>
    private void LogRefusal(ResolvedDirectoryPrincipal target, string performedBy, string ip, string ticket, WriteRefusal refusal) =>
        _audit.LogModuleAction(performedBy, ip, "EmergencyDisable_Refused", "EmergencyDisable", target.UserPrincipalName, false, ticket,
            refusal.Recorded, refusal.Extra());

    /// <summary>The row of a protection check that refused: the shared ask's refusal when it was that, otherwise the check's own.</summary>
    private void LogRefusal(ResolvedDirectoryPrincipal target, string performedBy, string ip, string ticket, ProtectionVerdict verdict)
    {
        if (verdict.Typed is { } typed)
        {
            LogRefusal(target, performedBy, ip, ticket, typed with { Message = verdict.Refusal ?? typed.Message, AuditDetail = verdict.Refusal ?? typed.Recorded });
        }
        else
        {
            LogRefusal(target, performedBy, ip, ticket, "ProtectedPrincipalCheck", verdict.Refusal!);
        }
    }

    /// <summary>The audit action of the row written when a disable is about to make its first write.</summary>
    internal const string BegunAction = "EmergencyDisable_Begun";

    /// <summary>
    /// Records that a disable is about to write: who, for which account, under which ticket, and what it is
    /// about to do. Written after every refusal has been passed and before the first write.
    /// </summary>
    /// <remarks>
    /// The run's closing row (<see cref="LogAudit"/>) is written after its last write, and both carry the
    /// operation's id. A begun row with no closing row for the same id is a run that was cut off - the process
    /// ended - somewhere among its writes: the account may be disabled, moved or neither, and the snapshot
    /// written just before (<c>snapshots/&lt;operation id&gt;.json</c> under the audit log root) holds what it
    /// was before. Nothing recovers such a run; running the disable again is safe. A row that cannot be written
    /// is logged and does not stop a disable that every check has passed.
    /// </remarks>
    /// <summary>The cloud writes a run intends for the account it holds, in order, as the write order decides them. Pure.</summary>
    internal static string CloudWritesFor(CloudAccount? cloud) => cloud switch
    {
        null => "",
        { IsSynced: true } => "revoke",
        _ => "disable, revoke",
    };

    private void LogBegun(
        ResolvedDirectoryPrincipal target, string performedBy, string ip, string ticket, string operationId,
        bool lockdownRequested, CloudLookup cloud, DisableSnapshot snapshot)
    {
        try
        {
            _audit.LogModuleAction(
                performedBy,
                ip,
                BegunAction,
                "EmergencyDisable",
                target.UserPrincipalName,
                true,
                ticket,
                null,
                new Dictionary<string, object?>
                {
                    ["operationId"] = operationId,
                    ["aboutTo"] = "Disable the on-premises account and reset its password"
                        + (lockdownRequested ? ", move it to the lockdown OU" : "")
                        + (cloud.Account is null ? "; write nothing in the cloud"
                            : cloud.Account.IsSynced ? "; revoke the sign-in sessions of its cloud account"
                            : "; disable its cloud account and revoke its sign-in sessions"),
                    ["cloudAccount"] = cloud.Kind.ToString(),
                    // The cloud object the writes go to, as the snapshot holds it: a run cut off between them is
                    // reconciled against this object, not against what a later lookup finds.
                    ["cloudTenant"] = snapshot.CloudTenant,
                    ["cloudObjectId"] = snapshot.CloudObjectId,
                    ["cloudUserPrincipalName"] = snapshot.CloudUserPrincipalName,
                    ["cloudWrites"] = snapshot.CloudWrites,
                });
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "The row recording that the disable of {Upn} was begun could not be written", target.UserPrincipalName);
        }
    }

    /// <summary>The step a page's own authorization re-check refuses at, in the refusal rows below.</summary>
    public const string AuthorizationStep = "Authorization";

    /// <summary>
    /// Records a disable the PAGE refused before it reached this service - its authorization re-check - as
    /// the same refusal row a refusal made here leaves. The page decides; the row's shape is this service's.
    /// </summary>
    public void RecordDisableRefused(
        ResolvedDirectoryPrincipal target, string ticket, string performedBy, string ip, string step, string reason) =>
        LogRefusal(target, performedBy, ip, TicketGate.Sanitize(ticket), step, reason);

    /// <summary>The same for Sign out again: the page's refusal, in the row a refusal of it made here leaves.</summary>
    public void RecordSignOutAgainRefused(
        ResolvedDirectoryPrincipal target, string ticket, string performedBy, string ip, string step, string reason) =>
        LogSecondSignOut(target, performedBy, ip, TicketGate.Sanitize(ticket), SecondSignOutOutcome.Refused, reason,
            servicedNote: null, refusedAt: step);

    /// <summary>What a disable says when its closing audit row could not be written.</summary>
    public const string ClosingRowNotWritten =
        "The closing audit row of this run could NOT be written: record it by hand. The steps above are what the run did.";

    /// <summary>What a Sign out again says, on the page and in its notice, when its own audit row could not be written.</summary>
    public const string SignOutRowNotWritten = "The audit row of this run could NOT be written: record it by hand.";

    /// <summary>The closing row's field naming every servicer grant a run's writes were sent under, when there was more than one.</summary>
    internal const string ServicedNotesHeldKey = "protectedPrincipalServicedByEachGrant";

    /// <summary>The closing row's field holding each reported step's outcome, by step.</summary>
    internal const string StepOutcomesKey = "stepOutcomes";

    /// <returns>What became of the row, as the writer said.</returns>
    internal virtual JsonlWriteOutcome LogAudit(
        ResolvedDirectoryPrincipal target,
        string performedBy,
        string ip,
        string ticket,
        bool success,
        List<DisableStepResult> steps,
        string? errorDetail,
        string? servicedNote,
        bool lockdownRequested,
        LockdownOutcome lockdownOutcome,
        LockdownStampOutcome lockdownStampOutcome,
        SecondSignOutState secondSignOut,
        RevokeOutcome revoke,
        AuditResult? filedAs,
        CloudLookupKind cloud,
        string operationId,
        WriteRefusal? refused = null,
        bool mutationAttempted = true,
        IReadOnlyList<string>? servicedNotesHeld = null)
    {
        var stepSummary = steps
            .Where(s => IsReportedStep(s.Step))
            .Select(s => $"{s.Step}={s.Status}")
            .ToArray();

        // "Disabled WITHOUT lockdown" is a materially different act from "disabled and locked
        // down" - the operator declined the protection, or it did not land - so the durable
        // record carries both the request and the outcome, on success as well as on failure.
        var extra = ProtectedPrincipalServicing.Extra(servicedNote) ?? new Dictionary<string, object?>();
        // Each reported step's outcome in a field of its own, always: the error text may be a refusal, or null on success.
        var outcomes = new Dictionary<string, string>();
        foreach (var step in steps.Where(s => IsReportedStep(s.Step)))
            outcomes[step.Step] = step.Status;
        extra[StepOutcomesKey] = outcomes;

        // A grant that changed during the run: every one its writes were sent under, in order.
        if (servicedNotesHeld is { Count: > 1 })
            extra[ServicedNotesHeldKey] = servicedNotesHeld.ToArray();
        extra["lockdownRequested"] = lockdownRequested;
        extra["lockdownOutcome"] = lockdownOutcome.ToString();
        // edl-2: AuditService writes error as null on a successful event, so a stamp failure
        // that does not fail the operation reaches no other durable field.
        extra["lockdownStampOutcome"] = lockdownStampOutcome.ToString();
        // A successful row is written with a null error, so "done on-premises, a second sign-out owed"
        // reaches this row through extra or not at all.
        extra["secondSignOut"] = secondSignOut.ToString();
        // Whether this run's own sign-out was made, refused, never sent or left unanswered: the four are not
        // one "failed", and what is still to be done for the account differs with each.
        extra["revoke"] = revoke.ToString();
        // How the cloud side stood: bound by its sync anchor, matched by name, left untouched, or none. A
        // successful row has a null error, so a cloud account matched by name reaches the row here.
        extra["cloudAccount"] = cloud.ToString();
        // The operation this row closes: the row that the run was begun carries the same id.
        extra["operationId"] = operationId;
        // Where the account was when the run began: after a lockdown move it is the location the account
        // came from, which the stamp on the account may not hold.
        extra["targetDn"] = target.DistinguishedName;
        // A cloud account matched by its name only was written because the operator, shown it, included it:
        // the row names that operator and the time, and this says the match was theirs to make.
        if (cloud == CloudLookupKind.MatchedByName && NameOnlyMatches == NameOnlyMatchRule.Offered)
            extra["nameOnlyMatchIncludedByOperator"] = true;

        // A run a write's ask stopped: what refused, that it was found at the re-check, and - when it stopped at the
        // first write - that nothing was attempted. A run that had written before it was stopped attempted what it wrote.
        if (refused is not null)
        {
            foreach (var (key, value) in refused.Extra())
                extra[key] = value;
            if (mutationAttempted)
                extra.Remove("mutationAttempted");
        }

        // The operation trace already records a "Serviced" step, but the trace is diagnostic and
        // the audit log is the durable record - different stores, different retention, different
        // readers. An override present only in the trace cannot answer "who permitted this?" from
        // the audit log, which is where that question gets asked (pps-3).
        //
        // It rides extra, never errorDetail: a serviced disable SUCCEEDS, and errorDetail is
        // written as null on success.
        return _audit.LogModuleAction(
            performedBy,
            ip,
            "EmergencyDisable",
            "EmergencyDisable",
            target.UserPrincipalName,
            success,
            ticket,
            errorDetail ?? (success ? null : string.Join("; ", stepSummary)),
            extra,
            filedAs);
    }

    internal async Task<SecurityNotificationOutcome> SendSecurityNotificationAsync(
        ResolvedDirectoryPrincipal target,
        string performedBy,
        string ip,
        string ticket,
        bool success,
        List<DisableStepResult> steps,
        bool lockdownRequested,
        LockdownOutcome lockdownOutcome,
        LockdownStampOutcome lockdownStampOutcome,
        // Defaulted to a run that owes nothing and whose own sign-out was made: the plain notice.
        SecondSignOutState secondSignOut = SecondSignOutState.NotNeeded,
        RevokeOutcome revoke = RevokeOutcome.Revoked,
        bool revokeUnconfirmedOnly = false,
        // Set for a run whose on-premises steps are done and whose cloud account was left untouched: its result.
        string? incompleteInTheCloud = null,
        // How the cloud side stood at the write: what is to be done about an untouched account follows from it.
        CloudLookupKind cloud = CloudLookupKind.Bound,
        // Whether the cloud account is synced from on-premises: what is owed for one left enabled differs with it.
        bool cloudSynced = true,
        // Set for a run with a step that was sent and whose outcome is not known: its result, which says which.
        string? notConfirmedError = null,
        // Whether such steps are all that keeps the run from a success: then it is not sent as FAILED.
        bool stepsUnconfirmedOnly = false,
        // Whether this run's disable was not made and the account was read disabled before it.
        bool disabledBeforeTheRun = false,
        // Set for a run a refusal stopped among its writes: its result, which says what was not made and why.
        string? refusedError = null)
    {
        try
        {
            var stepDetails = new Dictionary<string, string>
            {
                ["Target UPN"] = target.UserPrincipalName,
                ["Target DN"] = target.DistinguishedName ?? "(unknown)",
                // Stated outright rather than left to be inferred from the step rows: the
                // reader of this mail needs to know whether the account can be re-enabled by
                // routine helpdesk rights.
                // It says DISABLED only for an account whose on-premises disable was made: the line is the one
                // the security team reads, and must not contradict the DisableAD row beside it.
                ["Lockdown"] = LockdownSummary(lockdownRequested, lockdownOutcome, lockdownStampOutcome,
                    steps.Any(step => step is { Step: "DisableAD", Status: "OK" }),
                    steps.Any(step => step is { Step: "DisableAD", Status: ReadBackText.NotConfirmed }), disabledBeforeTheRun),
            };

            foreach (var step in steps.Where(s => IsReportedStep(s.Step)))
            {
                stepDetails[step.Step] = step.Status + (step.Detail != null ? $" - {step.Detail}" : "");
            }

            // What is still to be done for the account, in a row of its own under the steps.
            if (steps.Any(step => step is { Step: "CloudAccount", Status: "NOT TOUCHED" }))
                stepDetails["What to do"] = CloudLookupText.WhatToDo(cloud);
            else if (secondSignOut is not (SecondSignOutState.NotNeeded or SecondSignOutState.NotKnown))
                stepDetails["What to do"] = steps.LastOrDefault(step => step.Step == "SecondSignOut")?.Detail
                    ?? SecondSignOutText.For(secondSignOut, revoke, cloudSynced);

            var errorDetail = success ? null
                : refusedError ?? incompleteInTheCloud ?? notConfirmedError ?? (revokeUnconfirmedOnly ? RevokeUnconfirmedError
                : "One or more steps failed. Manual follow-up required.");

            return await DispatchNoticeAsync(target, performedBy, ip, "EmergencyDisable", success, ticket, stepDetails, errorDetail,
                DisableNoticeState(success, secondSignOut, revoke, revokeUnconfirmedOnly, incompleteInTheCloud is not null, cloud, stepsUnconfirmedOnly),
                SecurityNotificationText.DisableNoticeFor(secondSignOut));
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to send security team notification for EmergencyDisable of {Target}", target.UserPrincipalName);
            return SecurityNotificationOutcome.Failed;
        }
    }

    /// <summary>
    /// The steps the audit row and the notice report: the writes, the second sign-out a run leaves owed, and how
    /// the cloud account was found when that is not the plain case.
    /// </summary>
    private static bool IsReportedStep(string step) =>
        step is "CloudAccount" or "DisableAD" or "ResetPassword" or "RevokeEntraSessions" or "DisableEntra" or "LockdownMove"
            or "LockdownStamp" or "SecondSignOut" or "UnexpectedError" or "AuditRow" or RefusedStep;

    /// <summary>
    /// What the disable's notice states in place of SUCCESS or FAILED, or null when one of those is the truth.
    /// Pure for testing.
    /// </summary>
    /// <remarks>
    /// A run whose steps all worked and which leaves a sign-out owed is not a success to the reader of the
    /// mail: sent as one - green header, "Status SUCCESS" - the lag was one row in the body. A run whose own
    /// sign-out was not made is not just "failed" either: the one thing to do about it, now, is its headline.
    /// </remarks>
    /// <param name="stepsUnconfirmedOnly">
    /// Whether all that keeps the run from a success is a step that was sent and whose outcome is not known - the
    /// on-premises disable, the password reset, the lockdown move or the cloud disable. Such a run is not a
    /// failure that is known, and its notice says what it is, with what is owed beside it.
    /// </param>
    internal static ModuleNoticeState? DisableNoticeState(
        bool success, SecondSignOutState secondSignOut, RevokeOutcome revoke, bool revokeUnconfirmedOnly,
        bool incompleteInTheCloud = false, CloudLookupKind cloud = CloudLookupKind.NotTouched, bool stepsUnconfirmedOnly = false) => incompleteInTheCloud
            ? new ModuleNoticeState(cloud switch
            {
                CloudLookupKind.PlanChanged => CloudPlanChangedNotice,
                CloudLookupKind.SeveralUnderTheSid => SeveralUnderTheSidNotice,
                CloudLookupKind.SourceNotEstablished => SourceNotEstablishedNotice,
                CloudLookupKind.Unreadable => CloudNotReadNotice,
                _ => IncompleteInTheCloudNotice,
            })
            : stepsUnconfirmedOnly ? new ModuleNoticeState(secondSignOut switch
            {
                SecondSignOutState.Owed => StepsNotConfirmedNotice + " - SECOND SIGN-OUT OWED",
                SecondSignOutState.OwedNow or SecondSignOutState.OwedNowAndAfterSync => StepsNotConfirmedNotice + " - SIGN OUT AGAIN NOW",
                _ => StepsNotConfirmedNotice,
            })
            // Done on-premises with no cloud account found: what was done is said, and that none was found -
            // not a plain SUCCESS, which would say more of the cloud than the lookup knows.
            : success && cloud == CloudLookupKind.None ? new ModuleNoticeState(NoCloudAccountFoundNotice)
            : secondSignOut switch
            {
                SecondSignOutState.Owed when success => new ModuleNoticeState("INCOMPLETE IN THE CLOUD - SECOND SIGN-OUT OWED"),
                SecondSignOutState.Owed => new ModuleNoticeState("FAILED - SECOND SIGN-OUT OWED", IsFailure: true),
                SecondSignOutState.OwedNow or SecondSignOutState.OwedNowAndAfterSync when revoke != RevokeOutcome.Undetermined =>
                    new ModuleNoticeState("NOT SIGNED OUT - SIGN OUT AGAIN NOW", IsFailure: true),

                // The revoke's answer is missing. Alone, that is an outcome not known and not a failure. Beside a
                // step that did fail the run is a failure, and the notice says both: the page is red and the row
                // is filed Failed, and a notice that said only "not confirmed" would say less than either.
                SecondSignOutState.OwedNow or SecondSignOutState.OwedNowAndAfterSync => revokeUnconfirmedOnly
                    ? new ModuleNoticeState("SIGN-OUT NOT CONFIRMED - SIGN OUT AGAIN NOW")
                    : new ModuleNoticeState("FAILED - SIGN-OUT NOT CONFIRMED - SIGN OUT AGAIN NOW", IsFailure: true),
                _ when revoke == RevokeOutcome.Undetermined => revokeUnconfirmedOnly
                    ? new ModuleNoticeState("UNDETERMINED - SIGN-OUT NOT CONFIRMED")
                    : new ModuleNoticeState("FAILED - SIGN-OUT NOT CONFIRMED", IsFailure: true),
                _ => null,
            };

    /// <summary>What the notice states for a run in which no step is known to have failed and the outcome of some is not known.</summary>
    internal const string StepsNotConfirmedNotice = "NOT CONFIRMED - CHECK THE ACCOUNT";

    /// <summary>What the notice states for a run that disabled the account on-premises and left a cloud account under its name untouched.</summary>
    internal const string IncompleteInTheCloudNotice = "INCOMPLETE - CLOUD ACCOUNT UNDER THIS NAME NOT TOUCHED";

    /// <summary>What the notice states for a run that disabled the account on-premises and wrote nothing in the cloud because what it found there was not what had been confirmed.</summary>
    internal const string CloudPlanChangedNotice = "INCOMPLETE - NOTHING WRITTEN IN THE CLOUD - NOT WHAT WAS CONFIRMED";

    /// <summary>What the notice states for a run that disabled the account on-premises and found no cloud account to act on.</summary>
    internal const string NoCloudAccountFoundNotice = "DISABLED ON-PREMISES - NO CLOUD ACCOUNT FOUND";

    /// <summary>What the notice states for a run that disabled the account on-premises and could not read its cloud account, so wrote nothing there.</summary>
    internal const string CloudNotReadNotice = "INCOMPLETE - CLOUD ACCOUNT COULD NOT BE READ - NOT DISABLED OR SIGNED OUT IN THE CLOUD - SIGN OUT AGAIN NOW";

    /// <summary>What the notice states for a run that disabled the account on-premises and left a synced cloud account under its name untouched, its source not shown to be this account.</summary>
    internal const string SourceNotEstablishedNotice = "INCOMPLETE - CLOUD ACCOUNT UNDER THIS NAME IS SYNCED FROM AN ACCOUNT NOT SHOWN TO BE THIS ONE - NOT TOUCHED - SIGN-OUT OWED BY HAND";

    /// <summary>What the notice states for a run that disabled the account on-premises and found several cloud accounts under its SID, none of which it touched.</summary>
    internal const string SeveralUnderTheSidNotice = "INCOMPLETE - SEVERAL CLOUD ACCOUNTS CARRY THIS SID - NONE TOUCHED - SIGN-OUT OWED BY HAND";

    /// <summary>What the notice of one run of Sign out again states in place of SUCCESS or FAILED, or null. Pure.</summary>
    internal static ModuleNoticeState? SignOutNoticeState(SecondSignOutOutcome outcome) => outcome switch
    {
        SecondSignOutOutcome.SignedOutNowStillOwed => new ModuleNoticeState("SIGNED OUT NOW - A FURTHER SIGN-OUT IS STILL OWED"),
        SecondSignOutOutcome.SignedOutEnabledOnPremises =>
            new ModuleNoticeState("SIGNED OUT - BUT ENABLED ON-PREMISES - DISABLE IT AGAIN", IsFailure: true),
        SecondSignOutOutcome.RevokeUndetermined => new ModuleNoticeState("UNDETERMINED - SIGN-OUT NOT CONFIRMED"),
        _ => null,
    };

    /// <summary>
    /// Sends one of the module's notices to the security team and to the administrators, and says what
    /// happened to the security team's copy. The disable's notice and the notice of each Sign out again go
    /// to the same two recipient sets through here. With a <paramref name="state"/>, both copies state it in
    /// place of SUCCESS or FAILED.
    /// </summary>
    private async Task<SecurityNotificationOutcome> DispatchNoticeAsync(
        ResolvedDirectoryPrincipal target,
        string performedBy,
        string ip,
        string action,
        bool success,
        string ticket,
        Dictionary<string, string> stepDetails,
        string? errorDetail,
        ModuleNoticeState? state = null,
        // The notice as a sentence names it, for the gap row of a copy that did not go.
        string notice = SecurityNotificationText.DisableNotice)
    {
        try
        {
            // One place where the mail is handed over: the plain notice as every caller sends it, or the stated one.
            Task<NotificationDispatch> SendTo(string recipients) => state is null
                ? _email.SendModuleNotificationAsync(recipients, performedBy, ip, action, success, ticket, stepDetails, errorDetail)
                : _email.SendModuleNotificationAsync(recipients, performedBy, ip, action, state, ticket, stepDetails, errorDetail);

            var notifyEmail = _moduleConfig.GetValue("EmergencyDisable", "NotifySecurityTeam");

            // sweep-d item 32: BOTH recipient sets, never either. A27 made the configured address the
            // recipient (it had been read only as an on/off switch, with the mail going to the
            // administrators), and in doing so the administrators stopped receiving the notice at all.
            // They are sent it again, separately, so the outcome below stays about the security team
            // alone and an address in both lists gets one mail.
            // One send per distinct address - the administrators' first, then the security team's that are not also
            // theirs - and each audience's outcome over its FULL membership: an address on both lists counts for both.
            var securityTeam = EmailService.SplitAddresses(notifyEmail);
            var administrators = _email.AdminRecipients.ToList();
            var delivered = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
            foreach (var address in administrators.Concat(securityTeam))
            {
                if (delivered.ContainsKey(address))
                    continue;
                bool went;
                try
                {
                    went = (await SendTo(address)).AllDelivered;
                }
                catch (Exception sendFailure)
                {
                    _logger.LogError(sendFailure, "The {Action} notice for {Target} could not be sent to one address", action, target.UserPrincipalName);
                    went = false;
                }
                delivered[address] = went;
            }

            static SecurityNotificationOutcome Over(IReadOnlyCollection<string> audience, Dictionary<string, bool> delivered) =>
                audience.All(address => delivered[address]) ? SecurityNotificationOutcome.Sent
                : audience.Any(address => delivered[address]) ? SecurityNotificationOutcome.PartiallySent
                : SecurityNotificationOutcome.Failed;

            if (administrators.Count > 0)
            {
                var adminOutcome = Over(administrators, delivered);
                if (adminOutcome != SecurityNotificationOutcome.Sent)
                {
                    _logger.LogWarning("{Action} notice for {Target}: not every administrator address received it", action, target.UserPrincipalName);

                    // The administrators' copy that did not go is on record as the security team's is: a gap row of
                    // its own, saying whose copy it was.
                    TryLogNotificationGap(target, performedBy, ip, ticket, adminOutcome, action, notice, administrators: true);
                }
            }
            else
            {
                // No administrator configured is a gap of its own, whatever the security team's list holds.
                _logger.LogWarning("{Action} notice for {Target}: no administrator address is configured (Email:AdminNotificationEmail)",
                    action, target.UserPrincipalName);
                TryLogNotificationGap(target, performedBy, ip, ticket, SecurityNotificationOutcome.NotConfigured, action, notice, administrators: true);
            }

            if (securityTeam.Count == 0)
            {
                _logger.LogWarning("EmergencyDisable NotifySecurityTeam email not configured; the security team was not notified");
                return SecurityNotificationOutcome.NotConfigured;
            }

            return Over(securityTeam, delivered);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to send the {Action} notice for {Target}", action, target.UserPrincipalName);
            return SecurityNotificationOutcome.Failed;
        }
    }

    /// <summary>
    /// Writes the row that a sign-out is owed. One that cannot be written is logged and stops nothing after it:
    /// the run's own row is already written, and the notice that follows carries what is owed.
    /// </summary>
    private void TryLogSecondSignOutOwed(
        ResolvedDirectoryPrincipal target, string performedBy, string ip, string ticket,
        SecondSignOutState state, RevokeOutcome revoke, string text, string? cloudObjectId, string? tenant)
    {
        try
        {
            LogSecondSignOutOwed(target, performedBy, ip, ticket, state, revoke, text, cloudObjectId, tenant);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "The row recording that a sign-out is owed for {Upn} could not be written", target.UserPrincipalName);
        }
    }

    /// <summary>The audit action of the record that a sign-out is owed.</summary>
    internal const string SecondSignOutOwedAction = "EmergencyDisable_SecondSignOutOwed";

    /// <summary>The audit action of one run of the second sign-out, and of its mail.</summary>
    internal const string SecondSignOutAction = "EmergencyDisable_SecondSignOut";

    /// <summary>The audit action of a revoke made while the cloud still shows the account enabled, and of its mail.</summary>
    internal const string SignOutNowAction = "EmergencyDisable_SignOutNow";

    /// <summary>
    /// Records that a sign-out is owed for an account: the one after the sync, the one this run did not make,
    /// or both - <paramref name="state"/> and <paramref name="revoke"/> say which, and <paramref name="text"/>
    /// says it in words. A row of its own, not successful: something is still to be done for this account.
    /// </summary>
    /// <remarks>Internal virtual as a test seam, as <see cref="CreateDirectoryRunspace"/> is: a test makes this one row fail.</remarks>
    /// <param name="cloudObjectId">The cloud object the sign-out is owed for, when the run acted on one; with the tenant its id is in.</param>
    internal virtual void LogSecondSignOutOwed(
        ResolvedDirectoryPrincipal target, string performedBy, string ip, string ticket,
        SecondSignOutState state, RevokeOutcome revoke, string text, string? cloudObjectId = null, string? tenant = null)
    {
        _audit.LogModuleAction(
            performedBy,
            ip,
            SecondSignOutOwedAction,
            "EmergencyDisable",
            target.UserPrincipalName,
            false,
            ticket,
            text,
            new Dictionary<string, object?>
            {
                ["secondSignOut"] = state.ToString(),
                ["revoke"] = revoke.ToString(),
                ["cloudObjectId"] = cloudObjectId,
                ["tenant"] = tenant,
            });
    }

    /// <summary>
    /// Records that the security team was not told of something the module did: a disable, or one run of
    /// Sign out again.
    /// </summary>
    /// <remarks>
    /// Audit finding A27. Separate from the operation audit record, which is written before
    /// the notification is attempted and so cannot carry its outcome. Reordering the two to
    /// fold it in would put a sent notification ahead of the durable record of the operation,
    /// which is the wrong way round.
    /// Each notice has its own gap row: the action is the notice's own with "_NotificationGap" - the
    /// disable's is EmergencyDisable_NotificationGap, as it always was - and the row names the notice in its
    /// text and in <c>notice</c>, so a sign-out the security team never heard of is not filed as a disable's.
    /// </remarks>
    /// <param name="noticeAction">The action the notice was sent under.</param>
    /// <param name="notice">The notice as the sentence names it (<see cref="SecurityNotificationText"/>).</param>
    /// <param name="administrators">Whether the copy that did not go was the administrators', not the security team's.</param>
    internal virtual void LogNotificationGap(
        ResolvedDirectoryPrincipal target,
        string performedBy,
        string ip,
        string ticket,
        SecurityNotificationOutcome outcome,
        string noticeAction,
        string notice,
        bool administrators = false)
    {
        _audit.LogModuleAction(
            performedBy,
            ip,
            noticeAction + "_NotificationGap",
            "EmergencyDisable",
            target.UserPrincipalName,
            false,
            ticket,
            administrators ? SecurityNotificationText.ForAdministrators(outcome, notice) : SecurityNotificationText.For(outcome, notice),
            new Dictionary<string, object?>
            {
                ["notification"] = outcome.ToString(),
                ["notice"] = noticeAction,
                ["recipients"] = administrators ? "administrators" : "securityTeam",
            });
    }

    /// <summary>
    /// Writes a gap row. One that cannot be written is logged and stops nothing: the run it belongs to has
    /// been made, and its answer stands.
    /// </summary>
    private void TryLogNotificationGap(
        ResolvedDirectoryPrincipal target, string performedBy, string ip, string ticket,
        SecurityNotificationOutcome outcome, string noticeAction, string notice, bool administrators = false)
    {
        try
        {
            LogNotificationGap(target, performedBy, ip, ticket, outcome, noticeAction, notice, administrators);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "The row recording a notice of {Action} that did not go for {Upn} could not be written", noticeAction, target.UserPrincipalName);
        }
    }

    /// <summary>
    /// What the skipped cloud disable of a synced account says: Entra ID takes that state from the directory,
    /// so the row says what the directory was left in - disabled, and the sync will carry it, or NOT disabled,
    /// and no sync will. Pure.
    /// </summary>
    /// <param name="matchedByNameOnly">
    /// Whether the synced cloud account is tied to this account by its name only: then nothing shows that this
    /// account is what it is synced from, and the row does not promise that the sync will carry the disable.
    /// </param>
    /// <param name="disableNotConfirmed">
    /// Whether the on-premises disable was sent, ended in an error and could not be read back: then the row says
    /// neither that the sync will carry the disable nor that it will not.
    /// </param>
    internal static string SyncedCloudDisableSkipped(bool disabledOnPremises, bool matchedByNameOnly = false, bool disableNotConfirmed = false) =>
        disableNotConfirmed
            ? "Skipped: user is synced from on-prem AD; accountEnabled is on-prem mastered. Whether the on-premises disable was made is NOT confirmed, so whether the next directory sync disables the account in Entra is not known."
        : !disabledOnPremises
            ? "Skipped: user is synced from on-prem AD; accountEnabled is on-prem mastered. The on-premises disable was NOT made, so the account is NOT disabled and no directory sync will disable it in Entra."
            : matchedByNameOnly
                ? $"Skipped: the cloud account is synced, and Entra ID refuses a direct disable of a synced account. {SecondSignOutText.SyncNotKnownForNameOnly}"
                : "Skipped: user is synced from on-prem AD; accountEnabled is on-prem mastered. Disabled via AD, propagates to Entra on next directory sync.";

    /// <summary>
    /// One unambiguous line for the security team: was the account disabled, and was it locked down. Pure.
    /// </summary>
    /// <param name="disabledOnPremises">
    /// Whether this run's on-premises disable was made. The line opens DISABLED only when it was: with the
    /// disable failed it says NOT DISABLED, as the DisableAD row and the subject do.
    /// </param>
    /// <param name="disableNotConfirmed">
    /// Whether the on-premises disable was sent, ended in an error and could not be read back: the line then
    /// says neither DISABLED nor NOT DISABLED.
    /// </param>
    /// <param name="disabledBeforeTheRun">
    /// Whether this run's disable was not made and the account was read disabled before it, and nothing read since says
    /// otherwise: it is disabled, and not by this run.
    /// </param>
    internal static string LockdownSummary(
        bool requested, LockdownOutcome outcome, LockdownStampOutcome stamp, bool disabledOnPremises = true, bool disableNotConfirmed = false,
        bool disabledBeforeTheRun = false)
    {
        if (!disabledOnPremises && disabledBeforeTheRun && !disableNotConfirmed)
        {
            return requested
                ? "ALREADY DISABLED ON-PREMISES - this run's disable did not succeed, and the account was read disabled before it; it was not moved to the lockdown OU. Manual follow-up required."
                : "ALREADY DISABLED ON-PREMISES - this run's disable did not succeed, and the account was read disabled before it. The operator did not request the lockdown move. Manual follow-up required.";
        }

        if (disableNotConfirmed)
        {
            return requested
                ? "DISABLE NOT CONFIRMED ON-PREMISES - the on-premises disable ended in an error and the account could not be read back; it was not moved to the lockdown OU. Check the account: manual follow-up required."
                : "DISABLE NOT CONFIRMED ON-PREMISES - the on-premises disable ended in an error and the account could not be read back. The operator did not request the lockdown move. Check the account: manual follow-up required.";
        }

        if (!disabledOnPremises)
        {
            return requested
                ? "NOT DISABLED ON-PREMISES - the on-premises disable FAILED, and the account was not moved to the lockdown OU. Manual follow-up required."
                : "NOT DISABLED ON-PREMISES - the on-premises disable FAILED. The operator did not request the lockdown move. Manual follow-up required.";
        }

        var line = outcome switch
        {
            LockdownOutcome.Moved => "DISABLED AND LOCKED DOWN - the account was moved to the lockdown OU.",
            LockdownOutcome.AlreadyInPlace => "DISABLED AND LOCKED DOWN - the account was already in the lockdown OU.",
            LockdownOutcome.NotRequested => "DISABLED WITHOUT LOCKDOWN - the operator did not request the lockdown move.",
            LockdownOutcome.NotConfirmed => "DISABLED - LOCKDOWN NOT CONFIRMED - the move to the lockdown OU ended in an error and where the account is could not be read back. Outside the lockdown OU it may still be re-enabled through routine delegation. Check where it is: manual follow-up required.",
            _ => requested
                ? "DISABLED WITHOUT LOCKDOWN - the lockdown move was requested but did NOT happen. The account may still be re-enabled through routine delegation. Manual follow-up required."
                : "DISABLED WITHOUT LOCKDOWN - the operator did not request the lockdown move."
        };

        // edl-2: the move can succeed while the breadcrumb does not. Said here rather than left
        // to the step rows, because this is the line the security team reads.
        if (stamp == LockdownStampOutcome.NotConfirmed)
            return line + " Whether the previous OU was recorded on the account is NOT confirmed; see the LockdownStamp step. The original location is in the operation snapshot and this audit entry.";

        return stamp == LockdownStampOutcome.Failed
            ? line + " The previous OU was NOT recorded on the account; see the LockdownStamp step. The original location is in the operation snapshot and this audit entry."
            : line;
    }

    /// <summary>
    /// What the read made at issue found, one of three: the account as its protection was checked (neither set) - the write
    /// goes; the directory's answer that it changed (<see cref="AtIssue.Changed"/>) - the run stops; or no answer
    /// (<see cref="AtIssue.NotRead"/>) - the write is not sent, its step fails, and the run goes on. With the account's
    /// enabled state and Notes as an answered read found them.
    /// </summary>
    private sealed record AtIssue(string? Changed, bool? Enabled, string? Info, string? NotRead = null);

    /// <summary>
    /// The account read again by its object GUID, on the worker that issues a write and immediately before it: the
    /// write goes only to the account its protection was checked on, where it was checked. The directory answering with
    /// another object under the GUID, a distinguished name other than <paramref name="expectedDn"/>, no name, or its
    /// definite answer that no object has the GUID: the account changed. A read that cannot be made - a controller that
    /// cannot be reached, a timeout, any error that is not that definite answer - says nothing of the account: it is
    /// not taken for a change.
    /// </summary>
    /// <remarks>
    /// psl-10. The read leaves nothing in the stream: it clears its commands and its records, and is judged by what it
    /// returns. It runs on the session's second shell, so the write's command, built before the ask, stays as it was.
    /// </remarks>
    /// <param name="expectedDn">
    /// The account's distinguished name as its protection was checked - after this run's own lockdown move, the name
    /// that move gave it.
    /// </param>
    private static AtIssue ReadAtIssue(PowerShell ps, ResolvedDirectoryPrincipal target, string? expectedDn, PSCredential credential, string? server)
    {
        if (string.IsNullOrWhiteSpace(target.ObjectGuid))
            return new("it is held without its object GUID, so no write can be bound to it", null, null);
        if (string.IsNullOrWhiteSpace(expectedDn))
            return new("where its protection was checked is not known", null, null);

        ps.Commands.Clear();
        ps.Streams.Error.Clear();
        ps.AddCommand("Get-ADUser")
          .AddParameter("Identity", target.ObjectGuid)
          .AddParameter("Properties", new[] { "ObjectGUID", "Enabled", "info" })
          .AddParameter("Credential", credential)
          .AddParameter("ErrorAction", "Stop");
        OnServer(ps, server);
        System.Collections.ObjectModel.Collection<PSObject> read;
        try
        {
            read = ps.Invoke();
        }
        catch (Exception ex)
        {
            // The directory's own "no such object", read by its structure as the directory code reads it elsewhere.
            return PowerShellProtectedGroupDirectory.IsConfirmedAbsence(ex, target.ObjectGuid)
                ? new("the directory answered that no object has its object GUID", null, null)
                : new(null, null, null, ex.Message.Trim().TrimEnd('.'));
        }
        finally
        {
            ps.Commands.Clear();
            ps.Streams.Error.Clear();
        }

        // Nothing returned and no error: not the directory's definite answer, so not a change.
        if (read.Count == 0)
            return new(null, null, null, "the directory returned no object");

        var found = read[0].Properties;
        var guid = found["ObjectGUID"]?.Value?.ToString();
        if (!string.Equals(guid, target.ObjectGuid, StringComparison.OrdinalIgnoreCase))
            return new($"the directory answered for another object ({guid ?? "no GUID"})", null, null);

        var enabled = found["Enabled"]?.Value as bool?;
        var dn = found["DistinguishedName"]?.Value?.ToString()?.Trim();
        if (string.IsNullOrWhiteSpace(dn))
            return new("the directory did not say where it is", enabled, null);
        if (!string.Equals(dn, expectedDn.Trim(), StringComparison.OrdinalIgnoreCase))
            return new($"it is now {dn}", enabled, null);

        return new(null, enabled, found["info"]?.Value?.ToString());
    }

    /// <summary>
    /// What a write's step says when the read at its issue could not be made: not sent, and why - as a check before a write
    /// that failed has always been said. It says nothing of the account having changed.
    /// </summary>
    internal static string NotVerifiedAtIssue(string notRead) =>
        $"Not sent: the account could not be verified before the write - its read by object GUID could not be made ({notRead.Trim().TrimEnd('.')}).";

    /// <summary>The refusal of a write whose account changed in the directory since its protection was checked.</summary>
    /// <remarks>"Nothing was written" only for a run that has sent nothing; after a write, it names the write withheld.</remarks>
    private static WriteRefusal ChangedRefusal(string why, DisableRunAuthority run, string write) =>
        new(ChangedInTheDirectory(why, run.Sent ? write : null), ChangedInTheDirectoryStep, AtRecheck: true);

    /// <summary>Sends the command just added to one domain controller, when one is named; with none, to whichever answers.</summary>
    private static void OnServer(PowerShell ps, string? server)
    {
        if (!string.IsNullOrWhiteSpace(server))
            ps.AddParameter("Server", server);
    }

    /// <summary>
    /// The DNS name of the domain an account is in, from the domain components of its distinguished name; null when
    /// it has none. Read from the account itself at run time, never named. Pure.
    /// </summary>
    internal static string? DomainOfDn(string? dn)
    {
        if (string.IsNullOrWhiteSpace(dn)) return null;
        var labels = new List<string>();
        for (var rest = dn.Trim(); rest is not null;)
        {
            var parent = ParentDnOf(rest);
            var rdn = (parent is null ? rest : rest[..(rest.Length - parent.Length)]).TrimEnd().TrimEnd(',').Trim();
            if (rdn.StartsWith("DC=", StringComparison.OrdinalIgnoreCase))
                labels.Add(rdn[3..].Trim());
            rest = parent;
        }
        return labels.Count == 0 ? null : string.Join(".", labels);
    }

    /// <summary>
    /// One writable domain controller of the account's own domain, as the locator names it now
    /// (<see cref="DomainControllerLocator.DiscoveryParameters"/>, on this module's own session), or null with the reason.
    /// The writes of a run go to it, and a write that ended in an error is read back from it: another controller may
    /// not yet show what it took, either way. It never throws.
    /// </summary>
    internal virtual async Task<(string? Host, string? NotLocated)> LocateWriteControllerAsync(ResolvedDirectoryPrincipal target)
    {
        var domain = DomainOfDn(target.DistinguishedName);
        if (domain is null)
            return (null, "the account's distinguished name names no domain");

        try
        {
            return await Task.Run<(string?, string?)>(() =>
            {
                using var runspace = CreateDirectoryRunspace();
                runspace.Open();
                using var ps = PowerShell.Create();
                ps.Runspace = runspace;
                ActiveDirectoryModuleImport.Import(ps);

                ps.AddCommand(DomainControllerLocator.Command);
                foreach (var (name, value) in DomainControllerLocator.DiscoveryParameters(domain, writable: true, rediscover: false))
                    ps.AddParameter(name, value);
                var found = ps.Invoke();
                if (ps.HadErrors || found.Count == 0)
                    return (null, ps.Streams.Error.FirstOrDefault()?.Exception?.Message ?? "the locator named no domain controller");

                var host = found[0]?.Properties["HostName"]?.Value switch
                {
                    string one => one,
                    IEnumerable many => many.Cast<object?>().FirstOrDefault()?.ToString(),
                    _ => null,
                };
                return string.IsNullOrWhiteSpace(host) ? (null, "the locator named no domain controller") : (host.Trim(), null);
            });
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "No writable domain controller could be located for {Upn}", target.UserPrincipalName);
            return (null, ex.Message);
        }
    }

    private static string GenerateRandomPassword(int length)
    {
        const string chars = "abcdefghijklmnopqrstuvwxyzABCDEFGHIJKLMNOPQRSTUVWXYZ0123456789!@#$%^&*()-_=+[]{}|;:,.<>?";
        var password = new char[length];
        for (int i = 0; i < length; i++)
            password[i] = chars[RandomNumberGenerator.GetInt32(chars.Length)];
        return new string(password);
    }
}
