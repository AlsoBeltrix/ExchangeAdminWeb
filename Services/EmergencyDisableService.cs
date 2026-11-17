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
    public bool PreState_EntraEnabled { get; init; }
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

    /// <summary>The on-premises disable is done and the cloud still showed the account enabled.</summary>
    Owed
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
    /// What stays true until the sync, in any sign-in configuration: sessions and tokens already issued in the
    /// cloud keep working. Whether a NEW sign-in succeeds depends on how the environment signs in, which the app
    /// neither knows nor assumes, so that half is "may".
    /// </summary>
    public const string Window =
        "Until the next directory sync the cloud account stays enabled: its existing cloud sessions and tokens remain valid, and new sign-in may remain possible.";

    public const string Owed =
        Window + " A second sign-out is OWED once the cloud shows the account disabled: look the account up on the Emergency Disable page and use "
        + Control + ".";

    /// <summary>The page's headline for a disable whose second sign-out is owed: what is done, then what is not.</summary>
    public static string Headline(string displayName) =>
        $"Account {displayName} is disabled on-premises. NOT COMPLETE in the cloud: {Owed}";

    public static string OwedFor(string upn) => $"Second sign-out owed for {upn}. {Owed}";

    public static string StillOwed(string reason) =>
        $"{reason.Trim().TrimEnd('.')}. Sessions were NOT revoked again; the second sign-out is still owed.";

    public static string Done(string upn) =>
        $"The cloud shows {upn} disabled and its sign-in sessions were revoked again. The second sign-out is done.";

    /// <summary>A cloud account that is gone: said as that, since there is nothing to sign out and nothing left owed.</summary>
    public static string NoCloudAccount(string upn) =>
        $"Entra ID holds no account for {upn}: there are no cloud sessions to revoke, and no sign-out is owed for it. Nothing was sent.";
}

/// <summary>What became of one revoke of sign-in sessions.</summary>
public enum RevokeOutcome
{
    /// <summary>Entra ID answered that the sessions were revoked.</summary>
    Revoked,

    /// <summary>The request was never sent: the access token for it could not be had. No session can have been ended.</summary>
    NotSent,

    /// <summary>Entra ID answered, and refused. No session was ended.</summary>
    Refused,

    /// <summary>The request was sent and no answer was received: the sessions may or may not have been revoked.</summary>
    Undetermined
}

/// <summary>What a run says of a revoke that did not come back as made, one sentence per case.</summary>
public static class SessionRevokeText
{
    public static string NotSent(string cause) =>
        $"The revoke was not sent: {cause.Trim().TrimEnd('.')}. No session was ended.";

    public static string Refused(int status, string? graphError) =>
        $"Entra ID refused the revoke ({status}{(string.IsNullOrWhiteSpace(graphError) ? "" : $": {graphError}")}). No session was ended.";

    public static string Undetermined(string cause) =>
        $"Whether the sessions were revoked could not be confirmed: the request was sent and no answer was received ({cause.Trim().TrimEnd('.')}).";
}

/// <summary>The cloud account a run acts on: the object Entra ID holds, bound to the validated on-premises account.</summary>
public sealed record CloudAccount(string ObjectId, bool Enabled, bool IsSynced);

/// <summary>What a read of the cloud account came to.</summary>
public enum CloudAccountStatus
{
    /// <summary>Read, and shown to be the validated account's own.</summary>
    Read,

    /// <summary>Entra ID answered that it holds no such account.</summary>
    NotFound,

    /// <summary>Entra ID holds an account under the name, and it is not shown to be the validated account's own.</summary>
    NotBound,

    /// <summary>No answer, a refusal, or an answer without what the run needs.</summary>
    Unreadable
}

/// <summary>A read of the cloud account: the account when the status is <see cref="CloudAccountStatus.Read"/>, else why not.</summary>
public sealed record CloudAccountRead(CloudAccountStatus Status, CloudAccount? Account, string? Problem)
{
    public static CloudAccountRead Unreadable(string problem) => new(CloudAccountStatus.Unreadable, null, problem);
}

/// <summary>How one run of the second sign-out ended. Only <see cref="Done"/> revoked sessions.</summary>
public enum SecondSignOutOutcome
{
    Refused,
    CloudStateUnreadable,
    CloudAccountNotFound,
    CloudAccountNotBound,
    CloudStillEnabled,

    /// <summary>The revoke was never sent; nothing was written.</summary>
    RevokeNotSent,

    /// <summary>Entra ID answered the revoke, and refused it.</summary>
    RevokeFailed,

    /// <summary>The revoke was sent and not answered: the sessions may or may not have been revoked.</summary>
    RevokeUndetermined,
    Done
}

public sealed record SecondSignOutResult(
    SecondSignOutOutcome Outcome,
    string Message,
    // Attempted only when a revoke was sent; the runs that stop before it mail nobody.
    SecurityNotificationOutcome Notification = SecurityNotificationOutcome.NotAttempted)
{
    public bool Done => Outcome == SecondSignOutOutcome.Done;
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
    SecondSignOutState SecondSignOut = SecondSignOutState.NotNeeded);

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
    Failed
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
    Failed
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

    /// <param name="actingUser">
    /// The operator, for the protected-principal servicer decision. REQUIRED and not defaulted: a
    /// null principal refuses, and a default would quietly make every caller that forgot it into a
    /// caller that cannot service - or, worse, invite an ambient lookup.
    /// </param>
    /// <param name="moveToLockdownOu">
    /// Whether the operator left the lockdown step armed. Required and NOT defaulted, for the
    /// same reason <paramref name="actingUser"/> is: a default quietly turns every caller that
    /// forgot it into a caller with different security behaviour.
    /// </param>
    public async Task<EmergencyDisableResult> DisableAsync(
        ResolvedDirectoryPrincipal target, string ticket, string performedBy, string ip,
        System.Security.Claims.ClaimsPrincipal? actingUser, bool moveToLockdownOu)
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
        var protectionResult = await _protectedPrincipalService.CheckAsync(target);
        if (protectionResult.CheckFailed)
        {
            var failMsg = $"Protected principal check failed: {protectionResult.Reason}";
            _operationTrace.Step("ProtectedPrincipalCheck", "Failed", details: new Dictionary<string, object?> { ["reason"] = protectionResult.Reason });
            steps.Add(new DisableStepResult("ProtectedPrincipalCheck", "BLOCKED", failMsg));
            opScope.Complete(false, failMsg);
            LogRefusal(target, performedBy, ip, ticket, "ProtectedPrincipalCheck", failMsg);
            return new EmergencyDisableResult(false, failMsg, null, steps);
        }
        string? servicedNote = null;
        if (protectionResult.IsProtected)
        {
            // An authorised servicer may proceed. Protection is evaluated first and never
            // weakened - this only decides whether THIS operator may act on a target already
            // known to be protected.
            servicedNote = ProtectedPrincipalServicing.NoteFor(
                _servicers, actingUser, ServicerModuleId, protectionResult.MatchedRules);

            if (servicedNote is null)
            {
                var blockedMsg = $"Target is a protected principal: {protectionResult.Reason}";
                _operationTrace.Step("ProtectedPrincipalCheck", "Blocked", details: new Dictionary<string, object?> { ["matchedRules"] = protectionResult.MatchedRules });
                steps.Add(new DisableStepResult("ProtectedPrincipalCheck", "BLOCKED", blockedMsg));
                opScope.Complete(false, blockedMsg);
                LogRefusal(target, performedBy, ip, ticket, "ProtectedPrincipalCheck", blockedMsg);
                return new EmergencyDisableResult(false, blockedMsg, null, steps);
            }

            // A serviced override is a visible step rather than a silent OK. The step trail is
            // operator-facing and diagnostic, NOT the durable record - the note also goes to the
            // audit event via LogAudit below, which is the store that answers "who permitted
            // this?" later (pps-3: it was in the trail and missing from the audit).
            _operationTrace.Step("ProtectedPrincipalCheck", "Serviced", details: new Dictionary<string, object?> { ["matchedRules"] = protectionResult.MatchedRules });
            steps.Add(new DisableStepResult("ProtectedPrincipalCheck", "SERVICED", servicedNote));
        }
        else
        {
            steps.Add(new DisableStepResult("ProtectedPrincipalCheck", "OK", null));
        }

        // 2. Get AD credentials from Delinea
        var adCreds = await _moduleCredentials.GetCredentialsAsync("EmergencyDisable", "disable compromised account");
        if (adCreds == null)
        {
            var msg = $"AD credentials unavailable from Delinea. Configure EmergencyDisable module's {_moduleConfig?.SecretIdFieldName("DelineaSecretId") ?? "DelineaSecretId"}.";
            _operationTrace.Step("GetADCredentials", "Failed", backend: "Delinea");
            steps.Add(new DisableStepResult("GetADCredentials", "FAILED", msg));
            opScope.Complete(false, msg);
            LogRefusal(target, performedBy, ip, ticket, "GetADCredentials", msg);
            return new EmergencyDisableResult(false, msg, null, steps);
        }
        steps.Add(new DisableStepResult("GetADCredentials", "OK", null));

        // 3. Get Graph credentials from Delinea
        var graphClient = (await _graphClients.GetClientAsync("EmergencyDisable")).Client;
        if (graphClient == null)
        {
            var msg = GraphCredentialsUnavailable();
            _operationTrace.Step("GetGraphCredentials", "Failed", backend: "Delinea");
            steps.Add(new DisableStepResult("GetGraphCredentials", "FAILED", msg));
            opScope.Complete(false, msg);
            LogRefusal(target, performedBy, ip, ticket, "GetGraphCredentials", msg);
            return new EmergencyDisableResult(false, msg, null, steps);
        }
        steps.Add(new DisableStepResult("GetGraphCredentials", "OK", null));

        // 4. Build pre-action snapshot
        bool preAdEnabled;

        try
        {
            preAdEnabled = await ReadAdEnabledState(target, adCreds.Value);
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

        // The cloud account every cloud step of this run acts on: read once, shown to be the copy of the
        // validated on-premises account, and addressed by its object id from here on. One that cannot be read,
        // does not exist or is another account's refuses the run here, before anything is written.
        var preCloud = await ReadCloudAccountAsync(target, graphClient);
        if (preCloud.Account is not { } cloud)
        {
            var msg = $"Failed to read Entra pre-state: {preCloud.Problem}";
            _operationTrace.Step("ReadEntraPreState", "Failed", backend: "MicrosoftGraph",
                details: new Dictionary<string, object?> { ["reason"] = preCloud.Status.ToString() });
            steps.Add(new DisableStepResult("ReadEntraPreState", "FAILED", msg));
            opScope.Complete(false, msg);
            LogRefusal(target, performedBy, ip, ticket, "ReadEntraPreState", msg);
            return new EmergencyDisableResult(false, msg, null, steps);
        }

        var preEntraEnabled = cloud.Enabled;
        var isSynced = cloud.IsSynced;

        steps.Add(new DisableStepResult("ReadPreState", "OK", $"AD={preAdEnabled}, Entra={preEntraEnabled}, Synced={isSynced}"));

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
            PreState_EntraEnabled = preEntraEnabled,
            Steps = steps
        };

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

        // 6. Execute disable steps
        DisableStepResult disableAdResult;
        DisableStepResult resetPwResult;
        LockdownOutcome lockdownOutcome;
        var lockdownStampOutcome = LockdownStampOutcome.NotAttempted;
        var lockdownOuDn = _moduleConfig.GetValue("EmergencyDisable", "LockdownOuDn");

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
                disableAdResult = await ExecuteDisableAD(target, adCreds.Value, adSlotHeld: true);
                steps.Add(disableAdResult);

                resetPwResult = await ExecuteResetPassword(target, adCreds.Value, adSlotHeld: true);
                steps.Add(resetPwResult);

                // The move is gated on the AD disable only. A failed password reset or Entra
                // step does not make the move wrong, but moving a still-enabled account into a
                // lockdown OU produces an object that lies to whoever reads it next.
                var lockdownDecision = DecideLockdown(
                    moveToLockdownOu, disableAdResult.Status == "OK", lockdownOuDn, target.DistinguishedName);

                if (lockdownDecision.Proceed)
                {
                    var (lockdownSteps, outcome, stampOutcome) = await ExecuteMoveToLockdownOu(
                        target, adCreds.Value, lockdownOuDn!.Trim(), adSlotHeld: true);
                    steps.AddRange(lockdownSteps);
                    lockdownOutcome = outcome;
                    lockdownStampOutcome = stampOutcome;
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

        // 6c. Revoke Entra sign-in sessions
        var (revokeResult, revokeOutcome) = await ExecuteRevokeEntraSessions(cloud, target.UserPrincipalName, graphClient);
        steps.Add(revokeResult);

        // 6d. Disable Entra account. For synced users accountEnabled is on-prem mastered and
        // Entra rejects a direct PATCH; the AD disable (6a) is the master and propagates on the
        // next sync, so skip the doomed write and record it as not-applicable rather than failed.
        DisableStepResult disableEntraResult;
        if (ShouldSkipEntraDisable(isSynced))
        {
            const string skipReason = "Skipped: user is synced from on-prem AD; accountEnabled is on-prem mastered. Disabled via AD, propagates to Entra on next directory sync.";
            _operationTrace.Step("DisableEntra", "Skipped", backend: "MicrosoftGraph", target: target.UserPrincipalName, details: new Dictionary<string, object?> { ["reason"] = "onPremisesSyncEnabled" });
            disableEntraResult = new DisableStepResult("DisableEntra", "SKIPPED", skipReason);
        }
        else
        {
            disableEntraResult = await ExecuteDisableEntra(cloud, target.UserPrincipalName, graphClient);
        }
        steps.Add(disableEntraResult);

        // 6e. The second sign-out. The revoke above ran while the cloud still showed a synced account
        // enabled, so it does not cover a sign-in made before the next directory sync. It is a row of
        // its own, never folded into the green steps above it. Decided on the cloud state as it is now,
        // after the on-premises disable - the read taken before it is stale by every step since.
        var disabledOnPremises = disableAdResult.Status == "OK";
        var cloudEnabledNow = isSynced && disabledOnPremises
            ? await IsCloudStillEnabledAsync(target, cloud, graphClient)
            : preEntraEnabled;
        var secondSignOut = DecideSecondSignOut(isSynced, disabledOnPremises, cloudEnabledNow);
        if (secondSignOut == SecondSignOutState.Owed)
        {
            _operationTrace.Step("SecondSignOut", "Owed", backend: "MicrosoftGraph", target: target.UserPrincipalName);
            steps.Add(new DisableStepResult("SecondSignOut", "OWED", SecondSignOutText.Owed));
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
        var allMutationsSucceeded = IsOverallSuccess(
            disableAdResult.Status, resetPwResult.Status, revokeResult.Status, disableEntraResult.Status, lockdownOutcome);

        // A revoke that was sent and not answered is not a failed step. When it is the only thing in doubt
        // the run's outcome is unknown, and it is said and filed as that rather than as a failure.
        var revokeUnconfirmedOnly = revokeOutcome == RevokeOutcome.Undetermined && IsOverallSuccess(
            disableAdResult.Status, resetPwResult.Status, "OK", disableEntraResult.Status, lockdownOutcome);

        var overallSuccess = allMutationsSucceeded;
        var overallError = allMutationsSucceeded ? null
            : revokeUnconfirmedOnly ? RevokeUnconfirmedError
            : "One or more steps failed. Review step details and escalate for manual follow-up.";

        // 8. Audit the operation
        LogAudit(target, performedBy, ip, ticket, overallSuccess, steps, overallError, servicedNote,
            moveToLockdownOu, lockdownOutcome, lockdownStampOutcome, secondSignOut, revokeOutcome,
            revokeUnconfirmedOnly ? AuditResult.Undetermined : null);

        // The owed second sign-out is a durable record of its own: the row above is the disable's, and
        // "which accounts still owe a sign-out?" must be answerable without reading every disable's extra.
        if (secondSignOut == SecondSignOutState.Owed)
            LogSecondSignOutOwed(target, performedBy, ip, ticket);

        // 9. Send security team notification
        var notification = await SendSecurityNotificationAsync(target, performedBy, ip, ticket, overallSuccess, steps,
            moveToLockdownOu, lockdownOutcome, lockdownStampOutcome);

        // An emergency disable the security team never heard about is exactly what someone
        // will later go looking for, so the gap is recorded durably rather than only shown
        // once on a page the operator may already have closed.
        if (notification != SecurityNotificationOutcome.Sent)
            LogNotificationGap(target, performedBy, ip, ticket, notification);

        // The follow-up mail, separate from the disable's notice so it is not read as part of a
        // finished run: it names the account and what is to be done.
        if (secondSignOut == SecondSignOutState.Owed)
            await SendSecondSignOutOwedMailAsync(target, performedBy, ip, ticket);

        // 10. Return result
        opScope.Complete(overallSuccess, overallError);
        return new EmergencyDisableResult(overallSuccess, overallError, finalSnapshot, steps, notification, secondSignOut);
    }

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

    internal async Task<bool> ReadAdEnabledState(ResolvedDirectoryPrincipal target, (string username, string password, string domain) creds)
    {
        if (!await _adThrottle.WaitAsync(TimeSpan.FromSeconds(30)))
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
                  .AddParameter("Identity", target.DistinguishedName)
                  .AddParameter("Properties", new[] { "Enabled" })
                  .AddParameter("Credential", credential)
                  .AddParameter("ErrorAction", "Stop");
                var result = ps.Invoke();
                ps.Commands.Clear();

                if (ps.HadErrors || result.Count == 0)
                {
                    var err = ps.Streams.Error.FirstOrDefault()?.Exception?.Message ?? "Get-ADUser returned no results.";
                    throw new InvalidOperationException(err);
                }

                return result[0].Properties["Enabled"]?.Value as bool? ?? false;
            });
        }
        finally
        {
            _adThrottle.Release();
        }
    }

    /// <summary>What a run is told when Entra ID's answer does not say whether the account is synced.</summary>
    internal const string SyncStateNotReported =
        "Entra ID did not report whether this account is synced from on-premises, and it is not assumed to be cloud-only.";

    /// <summary>
    /// Reads the cloud account a run acts on and binds it to the validated on-premises account.
    /// </summary>
    /// <remarks>
    /// The account is asked for by the object id when one is known - <paramref name="objectId"/>, which a run
    /// passes once it has bound the account, or the id the resolver holds - and by the user principal name
    /// otherwise. A name is not an identifier: the object Entra ID answers with under it is acted on only when
    /// <see cref="CloudBindingProblem"/> finds it to be the validated account's own. Nothing here throws: an
    /// answer that is missing, refused, incomplete or another account's is its status and its reason, and only
    /// <see cref="CloudAccountStatus.Read"/> carries an account.
    /// </remarks>
    private async Task<CloudAccountRead> ReadCloudAccountAsync(
        ResolvedDirectoryPrincipal target, GraphTokenClient graphClient, string? objectId = null)
    {
        var address = !string.IsNullOrWhiteSpace(objectId) ? objectId
            : !string.IsNullOrWhiteSpace(target.EntraObjectId) ? target.EntraObjectId
            : target.UserPrincipalName;

        JsonDocument? doc;
        System.Net.HttpStatusCode status;
        try
        {
            (doc, status) = await graphClient.GetWithStatusAsync(
                $"/users/{Uri.EscapeDataString(address)}?$select=id,accountEnabled,onPremisesSyncEnabled,onPremisesSecurityIdentifier");
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "The cloud account of {Upn} could not be read", target.UserPrincipalName);
            return CloudAccountRead.Unreadable(ex.Message);
        }

        if (doc is null)
        {
            return status == System.Net.HttpStatusCode.NotFound
                ? new CloudAccountRead(CloudAccountStatus.NotFound, null, $"Entra ID holds no account under {address}.")
                : CloudAccountRead.Unreadable($"Graph API returned {(int)status} reading user state.");
        }

        using (doc)
        {
            var root = doc.RootElement;

            var id = root.TryGetProperty("id", out var idProp) && idProp.ValueKind == JsonValueKind.String ? idProp.GetString() : null;
            if (string.IsNullOrWhiteSpace(id))
                return CloudAccountRead.Unreadable("Graph API response missing the account's object id.");

            if (!root.TryGetProperty("accountEnabled", out var enabledProp)
                || enabledProp.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
                return CloudAccountRead.Unreadable("Graph API response missing accountEnabled property.");

            // onPremisesSyncEnabled, read as three states by the one piece that reads it
            // (CloudPasswordResetService.ClassifySyncState): true is synced, a present null or false is cloud-only,
            // and a property that is absent or of another kind is an unanswered question. Unanswered is not
            // "cloud-only" - that reading skips the owed second sign-out and sends a write Entra rejects for a
            // synced account - so the read fails, and the run is refused as for any unreadable cloud state.
            // accountEnabled is on-prem mastered for synced users, so a direct Graph PATCH of it is rejected -
            // see ShouldSkipEntraDisable.
            var syncState = CloudPasswordResetService.ClassifySyncState(root);
            if (syncState == CloudPasswordResetService.SyncState.Unknown)
                return CloudAccountRead.Unreadable(SyncStateNotReported);

            var cloudSid = root.TryGetProperty("onPremisesSecurityIdentifier", out var sidProp) && sidProp.ValueKind == JsonValueKind.String
                ? sidProp.GetString()
                : null;
            if (CloudBindingProblem(target, id, cloudSid) is { } notBound)
                return new CloudAccountRead(CloudAccountStatus.NotBound, null, notBound);

            return new CloudAccountRead(
                CloudAccountStatus.Read,
                new CloudAccount(id, enabledProp.GetBoolean(), syncState == CloudPasswordResetService.SyncState.Synced),
                null);
        }
    }

    /// <summary>
    /// Whether the cloud still shows the bound account enabled, read after the on-premises disable for the
    /// decision on the second sign-out. A read that cannot be made answers "still enabled": of the two
    /// mistakes, the one that leaves a sign-out owed is the safe one.
    /// </summary>
    private async Task<bool> IsCloudStillEnabledAsync(ResolvedDirectoryPrincipal target, CloudAccount cloud, GraphTokenClient graphClient)
    {
        var again = await ReadCloudAccountAsync(target, graphClient, cloud.ObjectId);
        if (again.Account is { } now)
            return now.Enabled;

        _logger.LogWarning(
            "The cloud state of {Upn} could not be read after the on-premises disable ({Status}: {Problem}); a second sign-out is taken as owed",
            target.UserPrincipalName, again.Status, again.Problem);
        return true;
    }

    /// <summary>
    /// Why the cloud object Entra ID answered with is not shown to be the validated account's own, or null when
    /// it is. Pure for testing.
    /// </summary>
    /// <remarks>
    /// The on-premises SID decides it whenever both sides carry one - the SID the directory read for the
    /// validated account, and the <c>onPremisesSecurityIdentifier</c> Entra ID reports for the cloud object -
    /// either way: equal is the account's copy, different is another account's, whatever name they share. With
    /// no SID to compare, the cloud object is the account's only when it is the object the resolver bound the
    /// account to, by object id. Anything else is not bound: a same-named cloud object is not acted on because
    /// of its name.
    /// </remarks>
    internal static string? CloudBindingProblem(ResolvedDirectoryPrincipal target, string cloudObjectId, string? cloudOnPremisesSid)
    {
        var wanted = ProtectedPrincipalIdEntry.CanonicalSid(target.ObjectSid);
        var reported = ProtectedPrincipalIdEntry.CanonicalSid(cloudOnPremisesSid);

        if (wanted is not null && reported is not null)
        {
            return string.Equals(wanted, reported, StringComparison.Ordinal)
                ? null
                : "The cloud account under this name is synced from another on-premises account, so it is not this account's copy.";
        }

        if (ProtectedPrincipalIdEntry.CanonicalGuid(target.EntraObjectId) is { } bound
            && string.Equals(bound, ProtectedPrincipalIdEntry.CanonicalGuid(cloudObjectId), StringComparison.Ordinal))
            return null;

        return wanted is null
            ? "The on-premises account's SID was not read, so the cloud account under this name cannot be shown to be its copy."
            : "Entra ID reports no on-premises identifier for the cloud account under this name, so it cannot be shown to be this account's copy.";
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
    /// <param name="cloudStillEnabled">
    /// The cloud state read AFTER the on-premises disable (<see cref="IsCloudStillEnabledAsync"/>), true when
    /// that read could not be made.
    /// </param>
    internal static SecondSignOutState DecideSecondSignOut(bool isSynced, bool disableAdSucceeded, bool cloudStillEnabled) =>
        isSynced && disableAdSucceeded && cloudStillEnabled ? SecondSignOutState.Owed : SecondSignOutState.NotNeeded;

    /// <summary>
    /// Overall success accounting. The three on-prem/cloud-action mutations must each be OK; the
    /// Entra disable step may be OK or SKIPPED (skipped for synced users, see
    /// <see cref="ShouldSkipEntraDisable"/>). Pure for testing.
    /// </summary>
    /// <summary>What a disable says when every step was made and only the revoke's answer is missing.</summary>
    internal const string RevokeUnconfirmedError =
        "Whether the sign-in sessions were revoked could not be confirmed; every other step was made. Review step details and use Sign out again.";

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
    internal static LockdownDecision DecideLockdown(
        bool requested, bool disableAdSucceeded, string? configuredOuDn, string? targetDn)
    {
        if (!requested)
            return new LockdownDecision(false, LockdownOutcome.NotRequested, null);

        if (string.IsNullOrWhiteSpace(configuredOuDn))
            return new LockdownDecision(false, LockdownOutcome.Failed,
                "Lockdown was requested but no lockdown OU is configured for this module. The account was NOT moved.");

        if (!disableAdSucceeded)
            return new LockdownDecision(false, LockdownOutcome.Skipped,
                "AD disable did not succeed; the account was not moved.");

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

    internal async Task<DisableStepResult> ExecuteDisableAD(ResolvedDirectoryPrincipal target, (string username, string password, string domain) creds, bool adSlotHeld = false)
    {
        if (!adSlotHeld && !await _adThrottle.WaitAsync(TimeSpan.FromSeconds(30)))
            return new DisableStepResult("DisableAD", "FAILED", "AD throttle timeout.");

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

                var verifyError = VerifyBoundObject(ps, target, credential);
                if (verifyError != null)
                {
                    _operationTrace.Step("DisableAD", "Failed", backend: "ActiveDirectory", details: new Dictionary<string, object?> { ["reason"] = verifyError });
                    return new DisableStepResult("DisableAD", "FAILED", verifyError);
                }

                ps.AddCommand("Set-ADUser")
                  .AddParameter("Identity", target.DistinguishedName)
                  .AddParameter("Enabled", false)
                  .AddParameter("Credential", credential)
                  .AddParameter("ErrorAction", "Stop");
                ps.Invoke();
                ps.Commands.Clear();

                if (ps.HadErrors)
                {
                    var err = ps.Streams.Error.FirstOrDefault()?.Exception?.Message ?? "Set-ADUser -Enabled $false failed.";
                    _operationTrace.Step("DisableAD", "Failed", backend: "ActiveDirectory", command: "Set-ADUser -Enabled $false");
                    return new DisableStepResult("DisableAD", "FAILED", err);
                }

                _operationTrace.Step("DisableAD", "Success", backend: "ActiveDirectory", command: "Set-ADUser -Enabled $false", target: target.DistinguishedName);
                return new DisableStepResult("DisableAD", "OK", null);
            });
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "DisableAD step failed for {Target}", target.UserPrincipalName);
            _operationTrace.Step("DisableAD", "Failed", backend: "ActiveDirectory", exception: ex);
            return new DisableStepResult("DisableAD", "FAILED", ex.Message);
        }
        finally
        {
            if (!adSlotHeld)
                _adThrottle.Release();
        }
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
        bool adSlotHeld = false)
    {
        if (!adSlotHeld && !await _adThrottle.WaitAsync(TimeSpan.FromSeconds(30)))
            return (Only("LockdownMove", "FAILED", "AD throttle timeout."), LockdownOutcome.Failed, LockdownStampOutcome.NotAttempted);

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

                var verifyError = VerifyBoundObject(ps, target, credential);
                if (verifyError != null)
                {
                    _operationTrace.Step("LockdownMove", "Failed", backend: "ActiveDirectory", details: new Dictionary<string, object?> { ["reason"] = verifyError });
                    return (Only("LockdownMove", "FAILED", verifyError), LockdownOutcome.Failed, LockdownStampOutcome.NotAttempted);
                }

                // Confirm the destination exists rather than letting Move-ADObject guess or
                // fail obscurely. A missing OU fails the step closed - it never picks another.
                ps.AddCommand("Get-ADOrganizationalUnit")
                  .AddParameter("Identity", lockdownOuDn)
                  .AddParameter("Credential", credential)
                  .AddParameter("ErrorAction", "Stop");
                var ouLookup = ps.Invoke();
                var ouLookupFailed = ps.HadErrors || ouLookup.Count == 0;
                var ouLookupError = ps.Streams.Error.FirstOrDefault()?.Exception?.Message;
                ps.Commands.Clear();
                ps.Streams.Error.Clear();

                if (ouLookupFailed)
                {
                    var err = $"Configured lockdown OU could not be read: {ouLookupError ?? "no such organizational unit."} The account was NOT moved.";
                    _operationTrace.Step("LockdownMove", "Failed", backend: "ActiveDirectory", command: "Get-ADOrganizationalUnit");
                    return (Only("LockdownMove", "FAILED", err), LockdownOutcome.Failed, LockdownStampOutcome.NotAttempted);
                }

                var previousParent = ParentDnOf(target.DistinguishedName) ?? "(unknown)";

                ps.AddCommand("Move-ADObject")
                  .AddParameter("Identity", target.DistinguishedName)
                  .AddParameter("TargetPath", lockdownOuDn)
                  .AddParameter("Credential", credential)
                  .AddParameter("ErrorAction", "Stop");
                ps.Invoke();
                var moveFailed = ps.HadErrors;
                var moveError = ps.Streams.Error.FirstOrDefault()?.Exception?.Message;
                ps.Commands.Clear();
                ps.Streams.Error.Clear();

                if (moveFailed)
                {
                    var err = moveError ?? "Move-ADObject failed.";
                    _operationTrace.Step("LockdownMove", "Failed", backend: "ActiveDirectory", command: "Move-ADObject");
                    return (Only("LockdownMove", "FAILED", err), LockdownOutcome.Failed, LockdownStampOutcome.NotAttempted);
                }

                _operationTrace.Step("LockdownMove", "Success", backend: "ActiveDirectory", command: "Move-ADObject", target: lockdownOuDn);

                // The DN changed with the move, so every write from here binds by ObjectGUID.
                // The stamp gets its OWN step row rather than a sentence inside this one: a
                // failed breadcrumb behind a green LockdownMove is invisible in the table, the
                // notification and the audit at once (edl-2).
                var (stampOutcome, stampDetail) = StampPreviousOu(ps, target, credential, previousParent);

                return (
                    [
                        new DisableStepResult("LockdownMove", "OK", $"Moved to {lockdownOuDn}."),
                        new DisableStepResult("LockdownStamp", stampOutcome == LockdownStampOutcome.Stamped ? "OK" : "FAILED", stampDetail)
                    ],
                    LockdownOutcome.Moved,
                    stampOutcome);
            });
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "LockdownMove step failed for {Target}", target.UserPrincipalName);
            _operationTrace.Step("LockdownMove", "Failed", backend: "ActiveDirectory", exception: ex);
            return (Only("LockdownMove", "FAILED", ex.Message), LockdownOutcome.Failed, LockdownStampOutcome.NotAttempted);
        }
        finally
        {
            if (!adSlotHeld)
                _adThrottle.Release();
        }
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
    private (LockdownStampOutcome Outcome, string Detail) StampPreviousOu(
        PowerShell ps, ResolvedDirectoryPrincipal target, PSCredential credential, string previousParentDn)
    {
        if (string.IsNullOrEmpty(target.ObjectGuid))
            return (LockdownStampOutcome.Failed, "Previous OU NOT stamped: the target has no recorded ObjectGUID to bind the write to.");

        try
        {
            ps.AddCommand("Get-ADUser")
              .AddParameter("Identity", target.ObjectGuid)
              .AddParameter("Properties", new[] { "info" })
              .AddParameter("Credential", credential)
              .AddParameter("ErrorAction", "Stop");
            var reRead = ps.Invoke();
            var readFailed = ps.HadErrors || reRead.Count == 0;
            var readError = ps.Streams.Error.FirstOrDefault()?.Exception?.Message;
            ps.Commands.Clear();
            ps.Streams.Error.Clear();

            if (readFailed)
                return (LockdownStampOutcome.Failed, $"Previous OU NOT stamped: could not re-read the moved object ({readError ?? "no object returned"}).");

            var existingInfo = reRead[0].Properties["info"]?.Value?.ToString();
            var stamp = BuildLockdownStamp(existingInfo, previousParentDn, DateTime.UtcNow);
            if (!stamp.Ok)
            {
                _operationTrace.Step("LockdownStamp", "Failed", backend: "ActiveDirectory", details: new Dictionary<string, object?> { ["reason"] = stamp.Error });
                return (LockdownStampOutcome.Failed, $"Previous OU NOT stamped: {stamp.Error}");
            }

            ps.AddCommand("Set-ADUser")
              .AddParameter("Identity", target.ObjectGuid)
              .AddParameter("Replace", new Hashtable { ["info"] = stamp.Value })
              .AddParameter("Credential", credential)
              .AddParameter("ErrorAction", "Stop");
            ps.Invoke();
            var writeFailed = ps.HadErrors;
            var writeError = ps.Streams.Error.FirstOrDefault()?.Exception?.Message;
            ps.Commands.Clear();
            ps.Streams.Error.Clear();

            if (writeFailed)
            {
                _operationTrace.Step("LockdownStamp", "Failed", backend: "ActiveDirectory", command: "Set-ADUser -Replace info");
                return (LockdownStampOutcome.Failed, $"Previous OU NOT stamped: {writeError ?? "Set-ADUser -Replace info failed."}");
            }

            _operationTrace.Step("LockdownStamp", "Success", backend: "ActiveDirectory", command: "Set-ADUser -Replace info");
            return (LockdownStampOutcome.Stamped, $"Previous OU {previousParentDn} appended to the Notes (info) attribute.");
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Lockdown stamp failed for {Target}", target.UserPrincipalName);
            _operationTrace.Step("LockdownStamp", "Failed", backend: "ActiveDirectory", exception: ex);
            return (LockdownStampOutcome.Failed, $"Previous OU NOT stamped: {ex.Message}");
        }
    }

    internal async Task<DisableStepResult> ExecuteResetPassword(ResolvedDirectoryPrincipal target, (string username, string password, string domain) creds, bool adSlotHeld = false)
    {
        if (!adSlotHeld && !await _adThrottle.WaitAsync(TimeSpan.FromSeconds(30)))
            return new DisableStepResult("ResetPassword", "FAILED", "AD throttle timeout.");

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

                var verifyError = VerifyBoundObject(ps, target, credential);
                if (verifyError != null)
                {
                    _operationTrace.Step("ResetPassword", "Failed", backend: "ActiveDirectory", details: new Dictionary<string, object?> { ["reason"] = verifyError });
                    return new DisableStepResult("ResetPassword", "FAILED", verifyError);
                }

                var newPassword = GenerateRandomPassword(32);
                var secureNewPassword = new System.Security.SecureString();
                foreach (var c in newPassword) secureNewPassword.AppendChar(c);

                ps.AddCommand("Set-ADAccountPassword")
                  .AddParameter("Identity", target.DistinguishedName)
                  .AddParameter("NewPassword", secureNewPassword)
                  .AddParameter("Reset")
                  .AddParameter("Credential", credential)
                  .AddParameter("ErrorAction", "Stop");
                ps.Invoke();
                ps.Commands.Clear();

                if (ps.HadErrors)
                {
                    var err = ps.Streams.Error.FirstOrDefault()?.Exception?.Message ?? "Set-ADAccountPassword failed.";
                    _operationTrace.Step("ResetPassword", "Failed", backend: "ActiveDirectory", command: "Set-ADAccountPassword -Reset");
                    return new DisableStepResult("ResetPassword", "FAILED", err);
                }

                _operationTrace.Step("ResetPassword", "Success", backend: "ActiveDirectory", command: "Set-ADAccountPassword -Reset", target: target.DistinguishedName);
                return new DisableStepResult("ResetPassword", "OK", null);
            });
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "ResetPassword step failed for {Target}", target.UserPrincipalName);
            _operationTrace.Step("ResetPassword", "Failed", backend: "ActiveDirectory", exception: ex);
            return new DisableStepResult("ResetPassword", "FAILED", ex.Message);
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
    /// It says which of four things happened, because they call for different next steps. The token is
    /// acquired first and on its own: a revoke that stops there was never sent, and no session can have been
    /// ended. A request that was sent and not answered - a timeout, a dropped connection - is not a failure:
    /// the sessions may have been revoked, and it is filed as that.
    /// </remarks>
    private async Task<(DisableStepResult Step, RevokeOutcome Outcome)> ExecuteRevokeEntraSessions(
        CloudAccount cloud, string upn, GraphTokenClient graphClient)
    {
        const string command = "POST /users/{id}/revokeSignInSessions";

        try
        {
            await graphClient.EnsureAccessTokenAsync();
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "RevokeEntraSessions was not sent for {Upn}: no access token", upn);
            _operationTrace.Step("RevokeEntraSessions", "Failed", backend: "MicrosoftGraph", command: command, exception: ex);
            return (new DisableStepResult("RevokeEntraSessions", "FAILED", SessionRevokeText.NotSent(ex.Message)), RevokeOutcome.NotSent);
        }

        try
        {
            var (ok, status, safeError) = await graphClient.PostNoContentWithStatusAsync(
                $"/users/{Uri.EscapeDataString(cloud.ObjectId)}/revokeSignInSessions");
            if (!ok)
            {
                _operationTrace.Step("RevokeEntraSessions", "Failed", backend: "MicrosoftGraph", command: command,
                    details: new Dictionary<string, object?> { ["status"] = (int)status, ["graphError"] = safeError });
                return (new DisableStepResult("RevokeEntraSessions", "FAILED", SessionRevokeText.Refused((int)status, safeError)), RevokeOutcome.Refused);
            }

            _operationTrace.Step("RevokeEntraSessions", "Success", backend: "MicrosoftGraph", command: command, target: upn);
            return (new DisableStepResult("RevokeEntraSessions", "OK", null), RevokeOutcome.Revoked);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "RevokeEntraSessions for {Upn} was sent and not answered", upn);
            _operationTrace.Step("RevokeEntraSessions", "Undetermined", backend: "MicrosoftGraph", command: command, exception: ex);
            return (new DisableStepResult("RevokeEntraSessions", "UNDETERMINED", SessionRevokeText.Undetermined(ex.Message)), RevokeOutcome.Undetermined);
        }
    }

    /// <summary>What a run is told when the module's Graph secret is missing or incomplete.</summary>
    private string GraphCredentialsUnavailable() =>
        $"Graph API credentials unavailable from Delinea. Configure EmergencyDisable module's {_moduleConfig?.SecretIdFieldName("GraphDelineaSecretId") ?? "GraphDelineaSecretId"}.";

    /// <summary>
    /// The second sign-out for an account disabled on-premises earlier: revokes its sign-in sessions again,
    /// and only once the cloud shows the account disabled, so that sessions obtained between the disable
    /// and the directory sync end.
    /// </summary>
    /// <remarks>
    /// Fail closed at every read. A cloud state that cannot be read is "could not be read", never
    /// "disabled"; a cloud that still shows the account enabled is not revoked, because a sign-in after
    /// that revoke would still succeed and the sign-out would be recorded as done when it is not. Every run
    /// writes its own audit row; only a run that sent a revoke mails. It uses the module's own Graph
    /// credential and the same ticket, protected-principal and servicing checks as the disable.
    /// </remarks>
    /// <param name="actingUser">The operator, for the protected-principal servicer decision; required, as on the disable.</param>
    public async Task<SecondSignOutResult> SignOutAgainAsync(
        ResolvedDirectoryPrincipal target, string ticket, string performedBy, string ip,
        System.Security.Claims.ClaimsPrincipal? actingUser)
    {
        ticket = TicketGate.Sanitize(ticket);
        var upn = target.UserPrincipalName;

        using var opScope = _operationTrace.BeginOperation(
            module: "EmergencyDisable",
            action: "SecondSignOut",
            actor: performedBy,
            ipAddress: ip,
            target: upn,
            ticket: ticket);

        // One exit for every run that sent no revoke: the trace, the refusal's audit row, the answer.
        SecondSignOutResult NotRevoked(SecondSignOutOutcome outcome, string step, string message, string? note = null)
        {
            _operationTrace.Step(step, "Failed", details: new Dictionary<string, object?> { ["reason"] = message });
            opScope.Complete(false, message);
            LogSecondSignOut(target, performedBy, ip, ticket, outcome, message, note, refusedAt: step);
            return new SecondSignOutResult(outcome, message);
        }

        if (TicketGate.Problem(ticket) is { } ticketRefusal)
            return NotRevoked(SecondSignOutOutcome.Refused, "TicketValidation", SelfGrantRefusalRecord.TicketRefused(ticketRefusal));

        var protectionResult = await _protectedPrincipalService.CheckAsync(target);
        if (protectionResult.CheckFailed)
            return NotRevoked(SecondSignOutOutcome.Refused, "ProtectedPrincipalCheck",
                $"Protected principal check failed: {protectionResult.Reason}");

        string? servicedNote = null;
        if (protectionResult.IsProtected)
        {
            servicedNote = ProtectedPrincipalServicing.NoteFor(
                _servicers, actingUser, ServicerModuleId, protectionResult.MatchedRules);
            if (servicedNote is null)
                return NotRevoked(SecondSignOutOutcome.Refused, "ProtectedPrincipalCheck",
                    $"Target is a protected principal: {protectionResult.Reason}");
        }

        GraphTokenClient? graphClient;
        try
        {
            graphClient = (await _graphClients.GetClientAsync("EmergencyDisable")).Client;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "The Graph credential for the second sign-out of {Upn} could not be fetched", upn);
            graphClient = null;
        }
        if (graphClient == null)
            return NotRevoked(SecondSignOutOutcome.Refused, "GetGraphCredentials",
                SecondSignOutText.StillOwed(GraphCredentialsUnavailable()), servicedNote);

        // The cloud account, read now and bound to the validated account, as the disable binds it. One that
        // no longer exists is said as that - there is nothing to sign out, and nothing left owed for it - and
        // one that is another account's is not acted on.
        var cloudRead = await ReadCloudAccountAsync(target, graphClient);
        if (cloudRead.Status == CloudAccountStatus.NotFound)
            return NotRevoked(SecondSignOutOutcome.CloudAccountNotFound, "ReadEntraState",
                SecondSignOutText.NoCloudAccount(upn), servicedNote);
        if (cloudRead.Status == CloudAccountStatus.NotBound)
            return NotRevoked(SecondSignOutOutcome.CloudAccountNotBound, "ReadEntraState",
                $"{cloudRead.Problem} Nothing was sent.", servicedNote);
        if (cloudRead.Account is not { } cloud)
            return NotRevoked(SecondSignOutOutcome.CloudStateUnreadable, "ReadEntraState",
                SecondSignOutText.StillOwed($"The cloud state of {upn} could not be read: {cloudRead.Problem}"), servicedNote);

        if (cloud.Enabled)
            return NotRevoked(SecondSignOutOutcome.CloudStillEnabled, "ReadEntraState",
                SecondSignOutText.StillOwed($"The cloud still shows {upn} enabled") + " Try again after the next directory sync.",
                servicedNote);

        var (revokeResult, revoke) = await ExecuteRevokeEntraSessions(cloud, upn, graphClient);

        // Never sent: nothing was written, so it is a refusal like the ones above it, with its row and no mail.
        if (revoke == RevokeOutcome.NotSent)
            return NotRevoked(SecondSignOutOutcome.RevokeNotSent, "RevokeEntraSessions",
                $"{revokeResult.Detail} The second sign-out is still owed.", servicedNote);

        var outcome = revoke switch
        {
            RevokeOutcome.Revoked => SecondSignOutOutcome.Done,
            RevokeOutcome.Undetermined => SecondSignOutOutcome.RevokeUndetermined,
            _ => SecondSignOutOutcome.RevokeFailed,
        };
        var done = outcome == SecondSignOutOutcome.Done;
        var message = revoke switch
        {
            RevokeOutcome.Revoked => SecondSignOutText.Done(upn),
            RevokeOutcome.Undetermined =>
                $"The cloud shows {upn} disabled. {revokeResult.Detail} Use {SecondSignOutText.Control} to send it again; until it is confirmed the second sign-out is still owed.",
            _ => $"The cloud shows {upn} disabled, but its sessions were not revoked. {revokeResult.Detail} The second sign-out is still owed.",
        };

        LogSecondSignOut(target, performedBy, ip, ticket, outcome, message, servicedNote, refusedAt: null,
            filedAs: revoke == RevokeOutcome.Undetermined ? AuditResult.Undetermined : null);

        var details = new Dictionary<string, string>
        {
            ["Target UPN"] = upn,
            ["Target DN"] = target.DistinguishedName ?? "(unknown)",
            ["Cloud account"] = "Disabled",
            [revokeResult.Step] = revokeResult.Status + (revokeResult.Detail != null ? $" - {revokeResult.Detail}" : ""),
            ["Second sign-out"] = done ? "DONE" : revoke == RevokeOutcome.Undetermined ? "NOT CONFIRMED" : "STILL OWED",
        };
        var notification = await DispatchNoticeAsync(
            target, performedBy, ip, SecondSignOutAction, done, ticket, details, done ? null : message);
        if (notification != SecurityNotificationOutcome.Sent)
            LogNotificationGap(target, performedBy, ip, ticket, notification);

        opScope.Complete(done, done ? null : message);
        return new SecondSignOutResult(outcome, message, notification);
    }

    /// <summary>
    /// The audit row of one run of the second sign-out. Successful only when sessions were revoked with the
    /// cloud showing the account disabled. A run that sent no revoke is a refusal row, as a refused disable
    /// is: it names the step that stopped it (<paramref name="refusedAt"/>) and that nothing was sent.
    /// </summary>
    private void LogSecondSignOut(
        ResolvedDirectoryPrincipal target,
        string performedBy,
        string ip,
        string ticket,
        SecondSignOutOutcome outcome,
        string message,
        string? servicedNote,
        string? refusedAt,
        AuditResult? filedAs = null)
    {
        var done = outcome == SecondSignOutOutcome.Done;
        var extra = refusedAt != null
            ? SelfGrantRefusalRecord.RefusalExtra(refusedAt)
            : new Dictionary<string, object?>();
        if (ProtectedPrincipalServicing.Extra(servicedNote) is { } serviced)
        {
            foreach (var (key, value) in serviced)
                extra[key] = value;
        }
        extra["outcome"] = outcome.ToString();
        extra["secondSignOut"] = done ? "Done" : "NotDone";

        _audit.LogModuleAction(
            performedBy,
            ip,
            refusedAt != null ? SecondSignOutAction + "_Refused" : SecondSignOutAction,
            "EmergencyDisable",
            target.UserPrincipalName,
            done,
            ticket,
            done ? null : message,
            extra,
            filedAs);
    }

    /// <summary>Disables the cloud account a run has bound, addressed by its object id, as the revoke is.</summary>
    private async Task<DisableStepResult> ExecuteDisableEntra(CloudAccount cloud, string upn, GraphTokenClient graphClient)
    {
        try
        {
            var escaped = Uri.EscapeDataString(cloud.ObjectId);
            var (success, status, safeError) = await graphClient.PatchWithStatusAsync($"/users/{escaped}", new { accountEnabled = false });
            if (!success)
            {
                var detail = $"Graph PATCH disable returned {(int)status} {status}"
                    + (string.IsNullOrWhiteSpace(safeError) ? "." : $": {safeError}");
                _operationTrace.Step("DisableEntra", "Failed", backend: "MicrosoftGraph", command: "PATCH /users/{id} accountEnabled=false",
                    details: new Dictionary<string, object?> { ["status"] = (int)status, ["graphError"] = safeError });
                return new DisableStepResult("DisableEntra", "FAILED", detail);
            }

            _operationTrace.Step("DisableEntra", "Success", backend: "MicrosoftGraph", command: "PATCH /users/{id} accountEnabled=false", target: upn);
            return new DisableStepResult("DisableEntra", "OK", null);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "DisableEntra step failed for {Upn}", upn);
            _operationTrace.Step("DisableEntra", "Failed", backend: "MicrosoftGraph", exception: ex);
            return new DisableStepResult("DisableEntra", "FAILED", ex.Message);
        }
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
        "SKIPPED" or "NOT REQUESTED" => "table-secondary",
        "OWED" or "UNDETERMINED" => "table-warning",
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

    private void LogAudit(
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
        AuditResult? filedAs)
    {
        var stepSummary = steps
            .Where(s => IsReportedStep(s.Step))
            .Select(s => $"{s.Step}={s.Status}")
            .ToArray();

        // "Disabled WITHOUT lockdown" is a materially different act from "disabled and locked
        // down" - the operator declined the protection, or it did not land - so the durable
        // record carries both the request and the outcome, on success as well as on failure.
        var extra = ProtectedPrincipalServicing.Extra(servicedNote) ?? new Dictionary<string, object?>();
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

        // The operation trace already records a "Serviced" step, but the trace is diagnostic and
        // the audit log is the durable record - different stores, different retention, different
        // readers. An override present only in the trace cannot answer "who permitted this?" from
        // the audit log, which is where that question gets asked (pps-3).
        //
        // It rides extra, never errorDetail: a serviced disable SUCCEEDS, and errorDetail is
        // written as null on success.
        _audit.LogModuleAction(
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
        LockdownStampOutcome lockdownStampOutcome)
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
                ["Lockdown"] = LockdownSummary(lockdownRequested, lockdownOutcome, lockdownStampOutcome),
            };

            foreach (var step in steps.Where(s => IsReportedStep(s.Step)))
            {
                stepDetails[step.Step] = step.Status + (step.Detail != null ? $" - {step.Detail}" : "");
            }

            var errorDetail = success ? null : "One or more steps failed. Manual follow-up required.";

            return await DispatchNoticeAsync(target, performedBy, ip, "EmergencyDisable", success, ticket, stepDetails, errorDetail);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to send security team notification for EmergencyDisable of {Target}", target.UserPrincipalName);
            return SecurityNotificationOutcome.Failed;
        }
    }

    /// <summary>The steps the audit row and the notice report: the writes, and the second sign-out a run leaves owed.</summary>
    private static bool IsReportedStep(string step) =>
        step is "DisableAD" or "ResetPassword" or "RevokeEntraSessions" or "DisableEntra" or "LockdownMove" or "LockdownStamp" or "SecondSignOut";

    /// <summary>
    /// Sends one of the module's notices to the security team and to the administrators, and says what
    /// happened to the security team's copy. The disable's notice, the owed second sign-out and the second
    /// sign-out itself all go to the same two recipient sets through here.
    /// </summary>
    private async Task<SecurityNotificationOutcome> DispatchNoticeAsync(
        ResolvedDirectoryPrincipal target,
        string performedBy,
        string ip,
        string action,
        bool success,
        string ticket,
        Dictionary<string, string> stepDetails,
        string? errorDetail)
    {
        try
        {
            var notifyEmail = _moduleConfig.GetValue("EmergencyDisable", "NotifySecurityTeam");

            // sweep-d item 32: BOTH recipient sets, never either. A27 made the configured address the
            // recipient (it had been read only as an on/off switch, with the mail going to the
            // administrators), and in doing so the administrators stopped receiving the notice at all.
            // They are sent it again, separately, so the outcome below stays about the security team
            // alone and an address in both lists gets one mail.
            var securityTeam = EmailService.SplitAddresses(notifyEmail);
            var administrators = _email.AdminRecipients
                .Where(admin => !securityTeam.Contains(admin, StringComparer.OrdinalIgnoreCase))
                .ToList();
            if (administrators.Count > 0)
            {
                var adminDispatch = await _email.SendModuleNotificationAsync(
                    string.Join(";", administrators), performedBy, ip, action, success, ticket, stepDetails, errorDetail);
                if (!adminDispatch.AllDelivered)
                    _logger.LogWarning(
                        "{Action} notice for {Target}: {Delivered} of {Requested} administrator address(es) received it",
                        action, target.UserPrincipalName, adminDispatch.Delivered, adminDispatch.Requested);
            }
            else if (securityTeam.Count == 0)
            {
                _logger.LogWarning("{Action} notice for {Target}: no administrator address is configured (Email:AdminNotificationEmail)",
                    action, target.UserPrincipalName);
            }

            if (securityTeam.Count == 0)
            {
                _logger.LogWarning("EmergencyDisable NotifySecurityTeam email not configured; the security team was not notified");
                return SecurityNotificationOutcome.NotConfigured;
            }

            var dispatch = await _email.SendModuleNotificationAsync(
                string.Join(";", securityTeam),
                performedBy,
                ip,
                action,
                success,
                ticket,
                stepDetails,
                errorDetail);

            if (dispatch.AllDelivered)
                return SecurityNotificationOutcome.Sent;

            return dispatch.AnyDelivered
                ? SecurityNotificationOutcome.PartiallySent
                : SecurityNotificationOutcome.Failed;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to send the {Action} notice for {Target}", action, target.UserPrincipalName);
            return SecurityNotificationOutcome.Failed;
        }
    }

    /// <summary>The audit action of the record that a second sign-out is owed, and of the mail that says so.</summary>
    internal const string SecondSignOutOwedAction = "EmergencyDisable_SecondSignOutOwed";

    /// <summary>The audit action of one run of the second sign-out, and of its mail.</summary>
    internal const string SecondSignOutAction = "EmergencyDisable_SecondSignOut";

    /// <summary>
    /// Records that a second sign-out is owed for an account disabled on-premises while the cloud still
    /// showed it enabled. A row of its own, not successful: something is still to be done for this account.
    /// </summary>
    private void LogSecondSignOutOwed(ResolvedDirectoryPrincipal target, string performedBy, string ip, string ticket)
    {
        _audit.LogModuleAction(
            performedBy,
            ip,
            SecondSignOutOwedAction,
            "EmergencyDisable",
            target.UserPrincipalName,
            false,
            ticket,
            SecondSignOutText.OwedFor(target.UserPrincipalName),
            new Dictionary<string, object?> { ["secondSignOut"] = SecondSignOutState.Owed.ToString() });
    }

    /// <summary>
    /// Mails the security team and the administrators that a second sign-out is owed, naming the account
    /// and what to do. A send that fails is logged and changes nothing: the audit row is the record.
    /// </summary>
    private async Task SendSecondSignOutOwedMailAsync(ResolvedDirectoryPrincipal target, string performedBy, string ip, string ticket)
    {
        var details = new Dictionary<string, string>
        {
            ["Target UPN"] = target.UserPrincipalName,
            ["Target DN"] = target.DistinguishedName ?? "(unknown)",
            ["Second sign-out"] = "OWED",
            ["What to do"] = SecondSignOutText.Owed,
        };

        var outcome = await DispatchNoticeAsync(
            target, performedBy, ip, SecondSignOutOwedAction, success: false, ticket, details,
            SecondSignOutText.OwedFor(target.UserPrincipalName));
        if (outcome != SecurityNotificationOutcome.Sent)
            _logger.LogWarning("The owed second sign-out for {Target} was not mailed to the security team: {Outcome}",
                target.UserPrincipalName, outcome);
    }

    /// <summary>
    /// Records that the security team was not told about a disable that happened.
    /// </summary>
    /// <remarks>
    /// Audit finding A27. Separate from the operation audit record, which is written before
    /// the notification is attempted and so cannot carry its outcome. Reordering the two to
    /// fold it in would put a sent notification ahead of the durable record of the operation,
    /// which is the wrong way round.
    /// </remarks>
    private void LogNotificationGap(
        ResolvedDirectoryPrincipal target,
        string performedBy,
        string ip,
        string ticket,
        SecurityNotificationOutcome outcome)
    {
        _audit.LogModuleAction(
            performedBy,
            ip,
            "EmergencyDisable_NotificationGap",
            "EmergencyDisable",
            target.UserPrincipalName,
            false,
            ticket,
            SecurityNotificationText.For(outcome),
            new Dictionary<string, object?> { ["notification"] = outcome.ToString() });
    }

    /// <summary>
    /// One unambiguous line for the security team: was the account locked down or not. Pure.
    /// </summary>
    internal static string LockdownSummary(
        bool requested, LockdownOutcome outcome, LockdownStampOutcome stamp)
    {
        var line = outcome switch
        {
            LockdownOutcome.Moved => "DISABLED AND LOCKED DOWN - the account was moved to the lockdown OU.",
            LockdownOutcome.AlreadyInPlace => "DISABLED AND LOCKED DOWN - the account was already in the lockdown OU.",
            LockdownOutcome.NotRequested => "DISABLED WITHOUT LOCKDOWN - the operator did not request the lockdown move.",
            _ => requested
                ? "DISABLED WITHOUT LOCKDOWN - the lockdown move was requested but did NOT happen. The account may still be re-enabled through routine delegation. Manual follow-up required."
                : "DISABLED WITHOUT LOCKDOWN - the operator did not request the lockdown move."
        };

        // edl-2: the move can succeed while the breadcrumb does not. Said here rather than left
        // to the step rows, because this is the line the security team reads.
        return stamp == LockdownStampOutcome.Failed
            ? line + " The previous OU was NOT recorded on the account; see the LockdownStamp step. The original location is in the operation snapshot and this audit entry."
            : line;
    }

    /// <remarks>
    /// psl-10. The re-read leaves nothing in the stream for the step's next check: it cleared only its commands, so a record
    /// it wrote past -ErrorAction Stop stayed, and that check - true while any record remains (psl-2) - took it: the
    /// disable and the password reset reported FAILED after their write had been made, and the lockdown move refused as if
    /// its OU could not be read. The re-read is judged by what it returns, as before: no object, or another GUID, refuses;
    /// its failure is the one it throws, which the step's catch reports.
    /// </remarks>
    private static string? VerifyBoundObject(PowerShell ps, ResolvedDirectoryPrincipal target, PSCredential credential)
    {
        ps.AddCommand("Get-ADUser")
          .AddParameter("Identity", target.DistinguishedName)
          .AddParameter("Properties", new[] { "ObjectGUID" })
          .AddParameter("Credential", credential)
          .AddParameter("ErrorAction", "Stop");
        System.Collections.ObjectModel.Collection<PSObject> reRead;
        try
        {
            reRead = ps.Invoke();
        }
        finally
        {
            ps.Commands.Clear();
            ps.Streams.Error.Clear();
        }

        if (reRead.Count == 0)
            return "Target object no longer exists at the recorded DN.";

        if (!string.IsNullOrEmpty(target.ObjectGuid))
        {
            var freshGuid = reRead[0].Properties["ObjectGUID"]?.Value?.ToString();
            if (!string.Equals(freshGuid, target.ObjectGuid, StringComparison.OrdinalIgnoreCase))
                return $"Bound-object mismatch: expected GUID {target.ObjectGuid}, found {freshGuid}.";
        }

        return null;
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
