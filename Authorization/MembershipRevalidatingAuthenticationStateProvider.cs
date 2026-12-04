using System.Runtime.CompilerServices;
using System.Security.Claims;
using ExchangeAdminWeb.Services;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.AspNetCore.Components.Server;

namespace ExchangeAdminWeb.Authorization;

/// <summary>
/// The circuit's authentication state, re-validated against the directory while the circuit is
/// open (aud-a29b, option 1 of the record).
/// </summary>
/// <remarks>
/// <para>
/// Replaces the framework's <c>ServerAuthenticationStateProvider</c>, which keeps the principal a
/// circuit opened with for as long as it lives. The framework loop calls
/// <see cref="ValidateAuthenticationStateAsync"/> every <see cref="CircuitRevalidationOptions.Interval"/>,
/// and <see cref="CircuitRevocationGate"/> adds one check when a circuit opens, because under
/// Kerberos a reload presents the same group SIDs as before - and holds the new circuit until that
/// check has answered (aud-a29c).
/// </para>
/// <para>
/// On an invalid verdict the order is fixed: the circuit's <see cref="CircuitRevocation"/> is set,
/// then the audit line is written, then the principal is replaced with an anonymous one. The
/// revocation comes first so nothing that can fail afterwards - the audit included - can leave the
/// circuit unrevoked.
/// </para>
/// <para>
/// Re-implements <see cref="IHostEnvironmentAuthenticationStateProvider"/>. The framework hands a
/// circuit its principal through that interface, and not only when it opens: a SignalR reconnect
/// (<c>ComponentHub.ConnectCircuit</c> -&gt; <c>CircuitHost.SetCircuitUser</c>) sets the new
/// connection's principal, which under Kerberos carries the same stale groups. Once revoked, the
/// circuit is only ever given an anonymous one.
/// </para>
/// <para>
/// kd-90. Everything the revalidation path reads of a principal - its account SID and groups for
/// the check, its name for the warning and the audit line - comes from a copy of its claims taken
/// when the principal is handed to the circuit (or first read by it), never from the identity
/// again: the token behind a <c>WindowsIdentity</c> is disposed with the request that carried it.
/// </para>
/// </remarks>
public sealed class MembershipRevalidatingAuthenticationStateProvider
    : RevalidatingServerAuthenticationStateProvider, IHostEnvironmentAuthenticationStateProvider
{
    internal const string AuditAction = "SessionRevalidation";
    internal const string AuditCategory = "Authentication";
    internal const string TriggerInterval = "Interval";
    internal const string TriggerCircuitOpened = "CircuitOpened";
    internal const string TriggerStartup = "Startup";
    internal const string TriggerPageRequest = "PageRequest";
    internal const string TriggerActivity = "Activity";
    internal const string ReasonDisabled = "Disabled";
    internal const string SystemActor = "System";
    internal const string SystemAddress = "localhost";

    /// <summary>
    /// What the off-switch means for an operator whose access was removed, said in the startup warning
    /// and the audit line alike (aud-a29h). Not "until it is reloaded": with revalidation off nothing
    /// consults the directory at all, and under Kerberos a reload brings back the ticket's groups.
    /// </summary>
    internal const string DisabledConsequence =
        "Nothing re-checks an operator's group membership against the directory - not an open tab, not a "
        + "reload, not a page request. An operator removed from an AD group, or disabled, keeps the access "
        + "their Windows sign-in carries: under Kerberos every reload and page request brings back the same "
        + "groups until their ticket is renewed or expires, and a tab already open keeps its access until it "
        + "is closed or the app restarts.";

    private static readonly Task<AuthenticationState> Anonymous =
        Task.FromResult(new AuthenticationState(new ClaimsPrincipal(new ClaimsIdentity())));

    private readonly CircuitMembershipRevalidator _revalidator;
    private readonly CircuitRevocation _revocation;
    private readonly CircuitRevalidationOptions _options;
    private readonly AuditService _audit;
    private readonly ClientInfoService _clientInfo;
    private readonly ILogger _logger;
    private readonly CancellationTokenSource _disposed = new();

    // The grants this circuit was confirmed through (aud-a29d): captured by the first check (the
    // circuit-open check) and added to by every valid check after it. Only ever grows - a grant
    // leaves this set only with the circuit - so a grant removed from the store cannot quietly drop
    // out of what is compared.
    private readonly object _grantsSync = new();
    private readonly HashSet<AuthorizationGrant> _grants = new();

    // kd-90. What the revalidation path reads of a principal: a copy of its claims - its name, its account SID, its groups -
    // as plain strings, taken once, the first time this circuit is handed the principal or reads it, and read in its place
    // ever after. The framework disposes a WindowsIdentity's token with the request that carried it and the circuit outlives
    // that request, so a later read of the identity itself throws ObjectDisposedException (dev app-20261030.log 09:45:36: in
    // Revoke, past the revocation, before its warning and its audit line, so the operator was signed out silently). Keyed by
    // the principal: a reconnect's new principal is copied when it is handed over, and a principal no longer held is
    // collected with its copy.
    private readonly ConditionalWeakTable<ClaimsPrincipal, ClaimsPrincipal> _copies = new();

    private readonly OperatorAccessCheck _accessCheck;
    private readonly CircuitAccessNotice _notice;

    // What makes this tab fresh for what its browser sends: the answer its last confirmed check rested on, for which account,
    // and under which hand-over. Null when its last check confirmed nothing, or refused, or could not be made.
    private Freshness? _fresh;

    // What the host last handed the tab, published as one reference: a new one with every hand-over, so a check that reads it
    // once has the principal and the hand-over it belongs to together, and a confirmation never outlives the principal it was
    // made for. Null until the host hands the tab one.
    private HandedPrincipal? _handed;

    public MembershipRevalidatingAuthenticationStateProvider(
        ILoggerFactory loggerFactory,
        CircuitMembershipRevalidator revalidator,
        CircuitRevocation revocation,
        CircuitRevalidationOptions options,
        AuditService audit,
        ClientInfoService clientInfo,
        OperatorAccessCheck accessCheck,
        CircuitAccessNotice notice)
        : base(loggerFactory)
    {
        _revalidator = revalidator;
        _revocation = revocation;
        _options = options;
        _audit = audit;
        _clientInfo = clientInfo;
        _accessCheck = accessCheck;
        _notice = notice;
        _logger = loggerFactory.CreateLogger<MembershipRevalidatingAuthenticationStateProvider>();
    }

    protected override TimeSpan RevalidationInterval => _options.Interval;

    /// <summary>A copy of the grants this circuit was confirmed through.</summary>
    internal IReadOnlySet<AuthorizationGrant> CapturedGrants
    {
        get
        {
            lock (_grantsSync)
                return new HashSet<AuthorizationGrant>(_grants);
        }
    }

    protected override Task<bool> ValidateAuthenticationStateAsync(
        AuthenticationState authenticationState, CancellationToken cancellationToken)
        => ValidateAsync(authenticationState.User, TriggerInterval, cancellationToken);

    // The framework's way in - circuit creation, server rendering and, the reason this exists, a
    // reconnect. The framework's own sign-out calls the base method directly and is unaffected.
    // kd-90: the principal is copied here, inside the request that carries its token, before anything needs to read it.
    void IHostEnvironmentAuthenticationStateProvider.SetAuthenticationState(Task<AuthenticationState> authenticationStateTask)
    {
        var revoked = _revocation.IsRevoked;
        if (!revoked && authenticationStateTask.IsCompletedSuccessfully)
            _ = Copy(authenticationStateTask.Result.User, out _);

        // A principal handed to the tab ends what made it fresh: what it sends next is checked for this principal, and the
        // outcome of a check made for the one before is applied to nothing. The principal and its hand-over are one reference.
        var published = revoked ? Anonymous : authenticationStateTask;
        Volatile.Write(ref _handed, new HandedPrincipal(published));
        Volatile.Write(ref _fresh, null);
        HandingOver?.Invoke();

        SetAuthenticationState(published);
    }

    /// <summary>Run inside a hand-over, before the framework's own state is set: a test's interleaving; nothing else sets it.</summary>
    internal Action? HandingOver { get; set; }

    /// <summary>
    /// True when <paramref name="user"/> may keep its access. False revokes the circuit first, so a
    /// caller that only signs out cannot leave it usable.
    /// </summary>
    /// <remarks>
    /// Every failure, including one this code did not anticipate, is a revocation. The framework
    /// loop would sign the circuit out on a throw too, but without setting the revocation - and so
    /// without the gate, the reconnect refusal or the audit line.
    /// </remarks>
    internal async Task<bool> ValidateAsync(ClaimsPrincipal user, string trigger, CancellationToken cancellationToken)
    {
        // The operator's off-switch. The one place both the interval loop and the open check pass
        // through, so off means no directory read and no revocation on either path. Startup has
        // already logged and audited that it is off (ReportIfDisabled).
        if (!_options.Enabled)
            return true;

        if (_revocation.IsRevoked)
            return false;

        // kd-90. The copy from here on, never the live identity: the check reads its SID and groups, the revocation its name.
        // A principal that could not be read even the first time is not one whose access can be confirmed.
        var copy = Copy(user, out var unreadable);
        if (copy is null)
        {
            Revoke(user, MembershipRevalidationResult.LookupFailed(
                $"The signed-in principal could not be read, so its access cannot be re-checked: {unreadable}"), trigger);
            return false;
        }

        MembershipRevalidationResult result;
        try
        {
            result = await _revalidator.RevalidateAsync(copy, CapturedGrants, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            cancellationToken.ThrowIfCancellationRequested();
            throw;
        }
        catch (Exception ex)
        {
            result = MembershipRevalidationResult.LookupFailed($"The access re-check failed unexpectedly: {ex.Message}");
        }

        if (result.IsValid)
        {
            // Two failed reads in a row end the session however short the interval, but the count is not this circuit's:
            // the revalidator keeps it per account beside the recorded answer, so a page request, a reload and every tab
            // charge the same one, and the second in a row comes back as LookupFailed and is revoked below.

            // What this check confirmed joins what the circuit is held to; nothing is taken out, so
            // a grant first seen now is watched from now on.
            lock (_grantsSync)
                _grants.UnionWith(result.Grants);

            // A tab whose access could not be verified stays so: a confirmation does not undo what it dropped.
            return true;
        }

        Revoke(user, result, trigger);
        return false;
    }

    /// <summary>
    /// The check run once when a circuit opens; started by <see cref="CircuitRevocationGate"/>, which
    /// holds the circuit until this answers. True when access was confirmed, or there was nothing to
    /// confirm (an unauthenticated circuit); false when it revoked the circuit, or the circuit closed
    /// first. Never throws. Stops quietly once the circuit is disposed - there is no session left to
    /// end, and nothing it held may run.
    /// </summary>
    internal async Task<bool> CheckAtCircuitOpenAsync()
    {
        var cancellationToken = _disposed.Token;
        ClaimsPrincipal? user = null;
        try
        {
            user = (await GetAuthenticationStateAsync().ConfigureAwait(false)).User;
            // kd-90: whether it is authenticated, from the copy too; one that cannot be read is checked, and refused there.
            if (Copy(user, out _) is { } copy && copy.Identity?.IsAuthenticated != true)
                return true;

            if (await ValidateAsync(user, TriggerCircuitOpened, cancellationToken).ConfigureAwait(false))
                return true;

            SetAuthenticationState(Anonymous);
            return false;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return false;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "The circuit-open access check failed; ending the session");
            Revoke(user, MembershipRevalidationResult.LookupFailed($"The access check failed: {ex.Message}"), TriggerCircuitOpened);
            SetAuthenticationState(Anonymous);
            return false;
        }
    }

    /// <summary>
    /// True when what this tab's browser sends may pass with no check: its last check confirmed on an answer that is still
    /// the account's recorded answer and still usable under the rule, the tab has not been handed a principal since, and
    /// its access has never been found unverifiable (<see cref="CircuitAccessNotice"/>). A tab whose last check had nothing
    /// to confirm is never fresh. Takes no allocation and waits for nothing.
    /// </summary>
    internal bool IsFreshForActivity() => FreshHandOver() is not null;

    /// <summary>The hand-over the tab is fresh under, or null when it is not fresh (<see cref="IsFreshForActivity"/>).</summary>
    internal object? FreshHandOver()
    {
        var fresh = Volatile.Read(ref _fresh);
        return fresh is not null
            && !_notice.IsRaised
            && ReferenceEquals(fresh.Handed, Volatile.Read(ref _handed))
            && ReferenceEquals(_accessCheck.UsableAnswerFor(fresh.UserSid), fresh.Answer)
                ? fresh.Handed
                : null;
    }

    /// <summary>
    /// True while <paramref name="handOver"/> - the hand-over a confirmation was made under - is still the tab's and the tab
    /// is open: what waited on that confirmation may still be released.
    /// </summary>
    internal bool StillHolds(object? handOver) =>
        handOver is not null && ReferenceEquals(handOver, Volatile.Read(ref _handed)) && !IsClosed;

    /// <summary>True once the tab is disposed.</summary>
    internal bool IsClosed => _disposed.IsCancellationRequested;

    /// <summary>
    /// The check made for what the browser sends on an opened tab that is not fresh (<see cref="CircuitRevocationGate"/>):
    /// the session comparison of the tab's principal and the grants it was confirmed through. Never throws.
    /// </summary>
    /// <remarks>
    /// Confirmed: the grants join what the tab is held to, and the tab is fresh on that answer. Refused: the tab is revoked
    /// exactly as any other refusal - mark, warning, one audit line, anonymous principal. Unverified: the tab is not ended,
    /// its principal is untouched, its grants are as they were; the notice is raised, before the outcome is returned, so the
    /// tab takes nothing more from its browser; it writes one warning and one audit line when it comes up, and none after.
    /// Closed: the tab was disposed while it waited; nothing is written. Each outcome is applied only while the
    /// principal it was made for is still the tab's: a check made for a principal the tab has since been handed another in
    /// place of - a confirmation, a refusal or one that could not be made - counts for nothing, and the tab's current principal
    /// is checked instead.
    /// </remarks>
    /// <param name="deadline">
    /// The end of the whole wait - the state read, the check and any check made again for a principal handed over meanwhile:
    /// once it is cancelled the outcome is Unverified.
    /// </param>
    internal async Task<ActivityCheck> CheckForActivityAsync(CancellationToken deadline)
    {
        if (!_options.Enabled)
            return new ActivityCheck(ActivityCheckOutcome.Confirmed, Volatile.Read(ref _handed));

        CheckingForActivity?.Invoke();

        var cancellationToken = _disposed.Token;
        using var wait = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, deadline);
        while (true)
        {
            if (_revocation.IsRevoked)
                return ActivityCheckOutcome.Refused;

            if (cancellationToken.IsCancellationRequested)
                return ActivityCheckOutcome.Closed;

            // The principal and its hand-over, read once: whatever this check finds is about this principal only.
            var handed = Volatile.Read(ref _handed);
            ClaimsPrincipal? user = null;
            ClaimsPrincipal? copy = null;
            AccessCheckResult result;
            try
            {
                if (handed is null)
                    throw new InvalidOperationException("The tab has not been handed a principal.");

                user = (await handed.State.WaitAsync(wait.Token).ConfigureAwait(false)).User;
                copy = Copy(user, out var unreadable);
                if (copy is null)
                {
                    result = AccessCheckResult.Unverified(
                        $"The signed-in principal could not be read, so its access cannot be re-checked: {unreadable}");
                }
                else if (copy.Identity?.IsAuthenticated != true)
                {
                    // On an opened tab nothing an unauthenticated principal sends is confirmed.
                    result = AccessCheckResult.Unverified(
                        "The tab's principal is not authenticated, so nothing it sends can be confirmed.");
                }
                else if (!OperatorAccessCheck.IsAccountSid(OperatorAccessCheck.AccountSidOf(copy)))
                {
                    result = AccessCheckResult.Unverified(
                        "The signed-in principal carries no usable account SID, or its name, account and groups are not one identity's.");
                }
                else
                {
                    result = await _accessCheck.CheckAsync(copy, CapturedGrants, TriggerActivity, wait.Token).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                return ActivityCheckOutcome.Closed;
            }
            catch (OperationCanceledException) when (deadline.IsCancellationRequested)
            {
                result = AccessCheckResult.Unverified(
                    $"The access check did not finish within {_options.LookupTimeout.TotalSeconds:0} seconds.");
            }
            catch (Exception ex)
            {
                result = AccessCheckResult.Unverified($"The access check failed unexpectedly: {ex.Message}");
            }

            // The tab was handed another principal meanwhile: this outcome is not about it.
            if (!ReferenceEquals(handed, Volatile.Read(ref _handed)))
                continue;

            switch (result.Outcome)
            {
                case AccessCheckOutcome.Confirmed:
                    lock (_grantsSync)
                        _grants.UnionWith(result.Grants);

                    if (!result.NothingToConfirm && result.Answer is { } answer && OperatorAccessCheck.AccountSidOf(copy!) is { } userSid)
                        Volatile.Write(ref _fresh, new Freshness(userSid, answer, handed!));

                    return new ActivityCheck(ActivityCheckOutcome.Confirmed, handed);

                case AccessCheckOutcome.Refused:
                    Revoke(
                        user,
                        new MembershipRevalidationResult(result.RefusalReason, result.RemovedGroupSids, result.Detail),
                        TriggerActivity);
                    SetAuthenticationState(Anonymous);
                    return ActivityCheckOutcome.Refused;

                default:
                    RaiseNotice(user, result.Detail);
                    return ActivityCheckOutcome.Unverified;
            }
        }
    }

    /// <summary>Run as a tab's activity check begins: a test's way to make the check throw; nothing else sets it.</summary>
    internal Action? CheckingForActivity { get; set; }

    /// <summary>
    /// The gate's own check for this tab threw: the tab is marked as one whose access could not be verified, for its current
    /// principal, with the one warning and the one audit line any such tab writes. Never throws.
    /// </summary>
    internal void MarkUnverified(string detail)
    {
        try
        {
            ClaimsPrincipal? user = null;
            if (Volatile.Read(ref _handed)?.State is { IsCompletedSuccessfully: true } state)
                user = state.Result.User;

            RaiseNotice(user, detail);
        }
        catch (Exception ex)
        {
            // Whatever failed, the tab is marked.
            try
            {
                _notice.TryRaise();
                _logger.LogError(ex, "Marking the tab as unverified failed");
            }
            catch (Exception)
            {
                // TryRaise sets the flag before it raises Changed, so only a handler or the log can have thrown here.
            }
        }
    }

    // Unverified on an open tab: the notice, and - only when it comes up - one warning and one audit line. Nothing else.
    private void RaiseNotice(ClaimsPrincipal? user, string detail)
    {
        bool raised;
        try
        {
            raised = _notice.TryRaise();
        }
        catch (Exception ex)
        {
            // Changed is raised only once the notice has come up, so a handler's throw means it did.
            _logger.LogError(ex, "Showing the access notice failed");
            raised = true;
        }

        if (!raised)
            return;

        var account = AccountOf(user);
        _logger.LogWarning(
            "Access for {User} could not be verified ({Trigger}); what the tab sent was not run, the tab takes nothing more "
            + "until it is reloaded, and the session stays open. {Detail}",
            account, TriggerActivity, detail);

        WriteAuditLine(
            _audit, _logger, account, _clientInfo.IpAddress, OperatorAccessCheck.UnverifiedReason,
            Array.Empty<string>(), detail, TriggerActivity);
    }

    private sealed record Freshness(string UserSid, AccountAnswer Answer, HandedPrincipal Handed);

    // One hand-over: its identity tells it from every other, even one of the same principal.
    private sealed class HandedPrincipal(Task<AuthenticationState> state)
    {
        public Task<AuthenticationState> State { get; } = state;
    }

    /// <summary>
    /// The gate's backstop (aud-a29c): the open check did not answer within the gate's hold, so the
    /// circuit's access was never confirmed. Revokes with
    /// <see cref="CircuitRevocationReason.PendingCheckTimedOut"/>, audits once, signs the circuit out.
    /// </summary>
    /// <remarks>
    /// The account is read only if the state is already there: the stuck check may be waiting on that
    /// very state, and the audit line then names "Unknown" rather than block.
    /// </remarks>
    internal void RevokeUnconfirmedOpenCheck(TimeSpan waited)
    {
        ClaimsPrincipal? user = null;
        try
        {
            var state = GetAuthenticationStateAsync();
            if (state.IsCompletedSuccessfully)
                user = state.Result.User;
        }
        catch (InvalidOperationException)
        {
            // No state was ever set: nothing to name.
        }

        Revoke(
            user,
            new MembershipRevalidationResult(
                CircuitRevocationReason.PendingCheckTimedOut,
                Array.Empty<string>(),
                $"The access check that runs when a circuit opens did not finish within {waited.TotalSeconds:0.#} seconds."),
            TriggerCircuitOpened);
        SetAuthenticationState(Anonymous);
    }

    /// <summary>
    /// When the off-switch is set, says so once at startup: one warning line and one audit line.
    /// True when it reported.
    /// </summary>
    /// <remarks>
    /// Revocation that is switched off must not look like revocation that found nothing. The audit
    /// line uses this provider's own action and category with reason <c>Disabled</c>, so anyone
    /// reading the trail for ended sessions also finds the period in which none could be ended. It
    /// is filed Failed so its explanation is kept; the actor is <c>System</c>, as no operator caused
    /// it. An audit failure is logged and does not stop startup.
    /// </remarks>
    internal static bool ReportIfDisabled(CircuitRevalidationOptions options, AuditService audit, ILogger logger)
    {
        if (options.Enabled)
            return false;

        logger.LogWarning(
            "Revocation revalidation is disabled by configuration ({Key} = false). " + DisabledConsequence,
            CircuitRevalidationSettings.EnabledKey);

        try
        {
            audit.LogModuleAction(
                SystemActor, SystemAddress, AuditAction, AuditCategory, CircuitRevalidationSettings.EnabledKey,
                success: false,
                errorDetail: "Revocation revalidation is disabled by configuration. " + DisabledConsequence,
                extra: new Dictionary<string, object?>
                {
                    ["reason"] = ReasonDisabled,
                    ["trigger"] = TriggerStartup,
                });
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Audit failed for the disabled revocation revalidation");
        }

        return true;
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
            _disposed.Cancel();

        base.Dispose(disposing);
    }

    /// <summary>
    /// Revokes the circuit and writes its one audit line. A second call for the same circuit does
    /// neither.
    /// </summary>
    /// <remarks>
    /// The line names the operator, the reason, what triggered the check and, for a membership
    /// change, the removed group SIDs - SIDs only, the convention <c>LogSettingsChange</c> already
    /// follows; never a group name. An audit failure is logged and does not undo the revocation.
    /// </remarks>
    private void Revoke(ClaimsPrincipal? user, MembershipRevalidationResult result, string trigger)
    {
        if (!_revocation.TryRevoke(result.Reason ?? CircuitRevocationReason.LookupFailed))
            return;

        // kd-90. The name from the principal's copy, never its live identity. Read from a WindowsIdentity whose token was
        // disposed with its request it threw here - past the revocation, so the circuit was signed out with neither the
        // warning nor the audit line below.
        var account = AccountOf(user);

        _logger.LogWarning(
            "Session for {User} ended by access revalidation ({Trigger}): {Reason}. {Detail}",
            account, trigger, result.Reason, result.Detail);

        WriteAuditLine(
            _audit, _logger, account, _clientInfo.IpAddress, (result.Reason ?? CircuitRevocationReason.LookupFailed).ToString(),
            result.RemovedGroupSids, result.Detail, trigger);
    }

    // kd-90. The account a revocation names: the name in the principal's copy, or "Unknown" when there is none - never the
    // live identity and never a throw, so the warning and the audit line after it are always written.
    private string AccountOf(ClaimsPrincipal? user)
    {
        string? account = null;
        try
        {
            account = Copy(user, out _)?.Identity?.Name;
        }
        catch (Exception)
        {
            // Copy itself does not throw; this keeps the two lines after the revocation unconditional whatever a principal does.
        }

        return string.IsNullOrWhiteSpace(account) ? "Unknown" : account;
    }

    // kd-90. The principal's copy, taken the first time this circuit sees the principal and kept beside it; null, with why,
    // when it cannot be read even then.
    private ClaimsPrincipal? Copy(ClaimsPrincipal? user, out string? unreadable)
    {
        unreadable = null;
        if (user is null)
            return null;

        try
        {
            return _copies.GetValue(user, Detached);
        }
        catch (Exception ex)
        {
            unreadable = ex.Message;
            return null;
        }
    }

    /// <summary>
    /// kd-90. A principal of plain claims copied from <paramref name="user"/>: each identity's claims, authentication type,
    /// name and role claim types, read now and nothing behind them - no token, no handle - so reading it can never throw.
    /// </summary>
    internal static ClaimsPrincipal Detached(ClaimsPrincipal user) =>
        new(user.Identities
            .Select(identity => new ClaimsIdentity(
                identity.Claims
                    .Select(claim => new Claim(claim.Type, claim.Value, claim.ValueType, claim.Issuer, claim.OriginalIssuer))
                    .ToList(),
                identity.AuthenticationType, identity.NameClaimType, identity.RoleClaimType))
            .ToList());

    /// <summary>
    /// The one audit line for access revalidation refusing an operator - a circuit it ended, or a page
    /// request it refused (aud-a29g). One writer, so the trail reads the same whichever refused.
    /// </summary>
    /// <remarks>
    /// Names the operator, the reason, what triggered the check and, for a membership change, the
    /// removed group SIDs - SIDs only, never a group name. A refused page request also names the page
    /// it asked for (<paramref name="requestPath"/>, aud-a29i); a circuit has no request and passes
    /// none. An audit failure is logged and never undoes the refusal it records. The reason is text, so
    /// a check that could not be made is recorded under its own name
    /// (<see cref="OperatorAccessCheck.UnverifiedReason"/>), never under one that means the directory said no.
    /// </remarks>
    internal static void WriteAuditLine(
        AuditService audit, ILogger logger, string account, string ipAddress, string reason,
        IReadOnlyList<string> removedGroupSids, string detail, string trigger, string? requestPath = null)
    {
        try
        {
            var extra = new Dictionary<string, object?>
            {
                ["reason"] = reason,
                ["trigger"] = trigger,
            };

            if (removedGroupSids.Count > 0)
                extra["removedGroupSids"] = removedGroupSids.ToArray();

            if (requestPath is not null)
                extra["path"] = requestPath;

            audit.LogModuleAction(
                account, ipAddress, AuditAction, AuditCategory, account,
                success: false, errorDetail: detail, extra: extra);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Audit failed for an access revalidation refusal ({Trigger})", trigger);
        }
    }
}
