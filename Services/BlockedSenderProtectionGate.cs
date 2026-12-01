using System.Security.Claims;

namespace ExchangeAdminWeb.Services;

/// <summary>
/// What the protected-principal gate decided about an unblock target.
/// </summary>
/// <param name="Denied">True when the unblock must not proceed.</param>
/// <param name="Reason">Operator-facing reason when denied; null when allowed.</param>
/// <param name="AuditDetail">
/// What to record in the audit event. Separate from <paramref name="Reason"/> on purpose: the
/// banner stays generic (an operator does not need to be told which protection rule matched, and
/// enumerating rules to whoever types an address is a small disclosure), while the audit must name
/// the rule so a later reviewer can tell WHY the refusal happened. Falls back to the operator
/// message when there is nothing more specific to say.
/// </param>
public readonly record struct BlockedSenderGateDecision(bool Denied, string? Reason, string? AuditDetail = null)
{
    /// <summary>
    /// For an unblock that is allowed, what the gate found of the sender in the form the unblock's re-check needs: not
    /// protected, or protected and unblocked only while the operator may service it. Null when denied.
    /// </summary>
    public TargetProtection? Protection { get; init; }

    public static BlockedSenderGateDecision Allow() => new(false, null) { Protection = TargetProtection.NotProtected };

    public static BlockedSenderGateDecision Deny(string reason, string? auditDetail = null) =>
        new(true, reason, auditDetail ?? reason);

    /// <summary>
    /// Refused because the servicer entry that decides who may service a protected sender could not be read: a check
    /// that could not be made, never a protected-target refusal. Its refusal is <see cref="NotMade"/>.
    /// </summary>
    public static BlockedSenderGateDecision ServicerUnreadable()
    {
        var refusal = ProtectedPrincipalServicing.ServicerUnreadableRefusal;
        return new(true, refusal.Message, refusal.Message) { NotMade = refusal };
    }

    /// <summary>For a denial that is a check that could not be made, its refusal, recorded as one; null for any other.</summary>
    public WriteRefusal? NotMade { get; init; }

    /// <summary>
    /// Allowed because the operator is an authorised servicer for this module, even though the
    /// target IS a protected principal.
    /// </summary>
    /// <remarks>
    /// Carries an audit detail while allowing, which no other Allow does: the operation proceeds
    /// normally for the operator, and the audit records that a protected principal was serviced
    /// and under whose authority. That record is the whole accountability story for this feature -
    /// there is no confirmation prompt or alert, by design, because this is routine work.
    /// </remarks>
    public static BlockedSenderGateDecision AllowAsServicer(string auditDetail, TargetProtection protection) =>
        new(false, null, auditDetail) { Protection = protection };
}

/// <summary>
/// Decides whether a blocked-sender address may be unblocked, given the protected-principal rules.
/// </summary>
/// <remarks>
/// A dedicated gate rather than <see cref="PermissionValidator.ValidateTargetMailboxAsync"/>,
/// because that method's NotFound policy belongs to a different question. For a mailbox-permission target,
/// "neither directory has this recipient" means a bad address and denying is right. A blocked
/// sender is different: the row came from <c>Get-BlockedSenderAddress</c> and is frequently
/// external, stale, or an address that no longer resolves - that is often WHY it was blocked.
/// Denying every unresolvable address would make the module unable to clear exactly the entries it
/// exists to clear.
///
/// So this gate resolves through Exchange **unconditionally** and applies unblock-specific policy
/// to the outcome. It is a plain service with no runspace of its own, so every branch is testable
/// against a substituted <see cref="ProtectedPrincipalService"/>.
/// </remarks>
public class BlockedSenderProtectionGate
{
    /// <summary>Module id, used to look up this module's authorised-servicer group.</summary>
    public const string ModuleId = "BlockedSenders";

    private readonly ProtectedPrincipalService _protectedPrincipals;
    private readonly ProtectedPrincipalServicerService _servicers;
    private readonly ILogger<BlockedSenderProtectionGate> _logger;

    public BlockedSenderProtectionGate(
        ProtectedPrincipalService protectedPrincipals,
        ProtectedPrincipalServicerService servicers,
        ILogger<BlockedSenderProtectionGate> logger)
    {
        _protectedPrincipals = protectedPrincipals;
        _servicers = servicers;
        _logger = logger;
    }

    /// <summary>Message shown when the target is protected. Public so tests assert the real string.</summary>
    public const string ProtectedMessage =
        "Access denied: this address belongs to a protected principal and cannot be unblocked through this interface.";

    /// <summary>Message shown when protection could not be evaluated.</summary>
    public const string UnavailableMessage =
        "Access denied: the protected-principal check could not be completed. Try again shortly or contact your administrator.";

    /// <summary>Message shown when the address matches more than one directory object.</summary>
    public const string AmbiguousMessage =
        "Access denied: this address is ambiguous - it matches multiple directory objects. Contact your administrator.";

    /// <summary>
    /// Decides whether <paramref name="address"/> may be unblocked.
    /// </summary>
    /// <remarks>
    /// Status policy, stated explicitly because each one means something different here:
    /// <list type="bullet">
    /// <item><c>Resolved</c> - a real principal; run the protection rules against it.</item>
    /// <item><c>Ambiguous</c> - deny. Two objects answer to this address, so protection cannot be
    /// evaluated for the one actually meant.</item>
    /// <item><c>Unavailable</c> - deny. A directory that did not answer is not evidence of absence
    /// (Known Failure Class #3).</item>
    /// <item><c>NotFound</c> - ALLOW. Both directories affirmatively answered "no such recipient",
    /// so there is no principal to protect. This is the deliberate difference from the mailbox
    /// gate, and it is what keeps external and decommissioned senders unblockable.</item>
    /// </list>
    /// </remarks>
    /// <param name="user">
    /// The operator, passed in rather than read from ambient state. An authorised-servicer
    /// decision must never depend on whoever happens to be on the thread: there is no
    /// HttpContext in off-circuit work, and a static current-user would attribute a bypass to the
    /// wrong person. A null user simply cannot service, which is the safe default.
    /// </param>
    public async Task<BlockedSenderGateDecision> EvaluateAsync(string address, ClaimsPrincipal? user = null)
    {
        if (string.IsNullOrWhiteSpace(address))
            return BlockedSenderGateDecision.Deny("A sender address is required.");

        // Load FIRST, and never short-circuit on HasCentralConfig. An earlier version returned
        // Allow when there was no central config, which skipped two things that matter:
        //
        //  - the LEGACY MailboxPermissions/ExcludedUsers list, which LoadEffectiveConfig returns
        //    independently of the central store and which is still live protection data. "Never
        //    configured centrally" is exactly the state where the legacy list is the only
        //    protection there is, so short-circuiting there un-protected precisely the deployments
        //    relying on it;
        //  - the corruption check. An unreadable MailboxPermissions config makes LoadEffectiveConfig
        //    fail closed, and returning early meant that failure was never consulted.
        var (config, legacyExclusions, loadError) = _protectedPrincipals.LoadEffectiveConfig();
        if (loadError != null)
        {
            // Fail closed: a config that cannot be READ says nothing about whether this address is
            // protected, so the only safe answer is to refuse.
            _logger.LogWarning("Blocking unblock of {Address} - protection config load failed: {Reason}", address, loadError);
            return BlockedSenderGateDecision.Deny($"Access denied: {loadError}");
        }

        // Only now, with both sources read successfully and both empty, is there provably nothing
        // to protect. Resolving would be a directory round-trip that cannot change the answer.
        var hasCentralRules = config is not null &&
            (config.Users.Length > 0 || config.Groups.Length > 0
             || config.OrganizationalUnits.Length > 0 || config.SamAccountNamePatterns.Length > 0);

        if (!hasCentralRules && legacyExclusions.Length == 0)
            return BlockedSenderGateDecision.Allow();

        // kd-88: one protected-principal check for the sender's resolution and the read of its rules - one credential fetch,
        // one timing line - where each fetched the directory-read credential for itself.
        using var directoryCheck = _protectedPrincipals.BeginCheck(address);

        ProtectedPrincipalService.ResolutionStatus status;
        ResolvedDirectoryPrincipal? resolved;
        try
        {
            // Unconditionally through Exchange: a blocked sender is very often cloud-only or
            // alias-addressed, and an AD-only resolve reports both as NotFound.
            (resolved, status) = await _protectedPrincipals.ResolveWithExchangeFallbackAsync(address);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Blocking unblock of {Address} - resolution threw", address);
            return BlockedSenderGateDecision.Deny(UnavailableMessage);
        }

        switch (status)
        {
            case ProtectedPrincipalService.ResolutionStatus.Ambiguous:
                _logger.LogWarning("Blocking unblock of {Address} - identity is ambiguous", address);
                return BlockedSenderGateDecision.Deny(AmbiguousMessage);

            case ProtectedPrincipalService.ResolutionStatus.Unavailable:
                _logger.LogWarning("Blocking unblock of {Address} - directory unavailable", address);
                return BlockedSenderGateDecision.Deny(UnavailableMessage);

            case ProtectedPrincipalService.ResolutionStatus.NotFound:
                // Neither directory knows this address, so there is no DIRECTORY object to protect.
                // That is not the same as "no protected ROW mentions it": a protected user row is a
                // literal string, and MatchesIdentity compares it against the target's UPN and
                // primary SMTP address. Someone may deliberately protect an address that does not
                // currently resolve. So check the rows against the raw address before allowing -
                // the same treatment MFA Reset gives its unresolved targets, and skipping it here
                // would leave the two modules inconsistent for no reason.
                //
                // Group, OU and pattern rules cannot match an object with no DN and no SAM; they
                // are inapplicable rather than skipped.
                return await CheckRawAddressAsync(address, user);
        }

        if (resolved is null)
        {
            // Resolved-with-null is not a state the resolver documents. Refuse rather than guess:
            // an unexpected shape must not become an allow.
            _logger.LogWarning("Blocking unblock of {Address} - resolver reported Resolved with no principal", address);
            return BlockedSenderGateDecision.Deny(UnavailableMessage);
        }

        var check = await _protectedPrincipals.CheckAsync(resolved);

        if (check.CheckFailed)
        {
            // The check RAN but could not evaluate a rule (e.g. group membership needed a directory
            // that did not answer). An unevaluated rule is not a passed rule.
            _logger.LogWarning("Blocking unblock of {Address} - protection check failed: {Reason}", address, check.Reason);
            return BlockedSenderGateDecision.Deny($"Access denied: {check.Reason}");
        }

        if (check.IsProtected)
        {
            var rules = string.Join(", ", check.MatchedRules);

            // The target IS protected. An authorised servicer may proceed anyway; everyone else is
            // refused. Note the ordering: protection is evaluated FIRST and its result is never
            // weakened - the servicer check only decides whether this operator may act on a target
            // already known to be protected. See ProtectedPrincipalServicerService.
            var servicer = _servicers.Evaluate(user, BlockedSenderProtectionGate.ModuleId);
            if (servicer.Allowed)
            {
                _logger.LogInformation(
                    "Authorised servicer unblocking protected principal {Address} - matched rules: {Rules}, authorised by {Group}",
                    address, rules, servicer.ServicerGroup);

                return BlockedSenderGateDecision.AllowAsServicer(
                    $"Protected principal serviced by an authorised operator - matched rules: {rules}; authorised by {servicer.ServicerGroup}",
                    ServicedOnly(check.MatchedRules, qualifier: null));
            }

            // An entry that could not be read says nothing of this operator's grant: a check not made, not this refusal.
            if (servicer.CouldNotBeRead)
            {
                _logger.LogWarning("Blocking unblock of protected principal {Address} - the servicer entry could not be read", address);
                return BlockedSenderGateDecision.ServicerUnreadable();
            }

            _logger.LogWarning("Blocking unblock of protected principal {Address} - matched rules: {Rules}", address, rules);

            // Generic banner, specific audit. docs/BlockedSenders.md promises the Event Log names
            // the protection rule, and it must actually do so - a reviewer asking "why was this
            // refused" cannot answer it from the operator's message alone.
            return BlockedSenderGateDecision.Deny(ProtectedMessage, $"Protected principal - matched rules: {rules}");
        }

        return BlockedSenderGateDecision.Allow();
    }

    // A protected sender an authorised servicer may unblock, for the unblock's re-check: who may service it is decided
    // again at every ask, from the servicer entry as it stands then, with the note and the refusal this gate gives.
    private TargetProtection ServicedOnly(IReadOnlyCollection<string> matchedRules, string? qualifier) =>
        TargetProtection.Protected(_servicers, ModuleId, matchedRules, qualifier,
            new WriteRefusal(ProtectedMessage, WriteRefusal.ProtectedPrincipalStep,
                $"Protected principal{(qualifier is null ? "" : $" ({qualifier})")} - matched rules: {string.Join(", ", matchedRules)}"));

    /// <summary>
    /// Runs the protected-principal rules against an address that resolved to no directory object.
    /// </summary>
    /// <remarks>
    /// Only the user rows can match here, and that is enough to matter: they are literal strings
    /// compared against the target's UPN and primary SMTP address
    /// (<c>ProtectedPrincipalService.MatchesIdentity</c>), so an address protected deliberately -
    /// including one that no longer resolves - is still caught. Group, OU and SamAccountName rules
    /// need an on-prem DN or SAM that this principal does not have; they are inapplicable, not
    /// skipped.
    /// </remarks>
    private async Task<BlockedSenderGateDecision> CheckRawAddressAsync(string address, ClaimsPrincipal? user)
    {
        var synthetic = new ResolvedDirectoryPrincipal(
            Source: "BlockedSenders-Unresolved",
            DisplayName: address,
            UserPrincipalName: address,
            SamAccountName: null,
            PrimarySmtpAddress: address.Contains('@') ? address : null,
            DistinguishedName: null,
            ObjectGuid: null,
            EntraObjectId: null);

        var check = await _protectedPrincipals.CheckAsync(synthetic);

        if (check.CheckFailed)
        {
            _logger.LogWarning("Blocking unblock of {Address} - protection check failed on the unresolved address: {Reason}", address, check.Reason);
            return BlockedSenderGateDecision.Deny($"Access denied: {check.Reason}");
        }

        if (check.IsProtected)
        {
            var rules = string.Join(", ", check.MatchedRules);

            // Same servicer rule as the resolved path. A protected row naming an address that no
            // longer resolves is still a protected principal, and the team authorised to service
            // protected principals is authorised to service this one too - anything else would
            // make the capability depend on whether a directory happened to answer.
            var servicer = _servicers.Evaluate(user, ModuleId);
            if (servicer.Allowed)
            {
                _logger.LogInformation(
                    "Authorised servicer unblocking unresolved protected address {Address} - matched rules: {Rules}, authorised by {Group}",
                    address, rules, servicer.ServicerGroup);

                return BlockedSenderGateDecision.AllowAsServicer(
                    $"Protected principal (directory-unresolved) serviced by an authorised operator - matched rules: {rules}; authorised by {servicer.ServicerGroup}",
                    ServicedOnly(check.MatchedRules, qualifier: "directory-unresolved"));
            }

            if (servicer.CouldNotBeRead)
            {
                _logger.LogWarning("Blocking unblock of unresolved protected address {Address} - the servicer entry could not be read", address);
                return BlockedSenderGateDecision.ServicerUnreadable();
            }

            _logger.LogWarning("Blocking unblock of {Address} - unresolved, but a protected row names it: {Rules}", address, rules);
            return BlockedSenderGateDecision.Deny(ProtectedMessage, $"Protected principal (directory-unresolved) - matched rules: {rules}");
        }

        _logger.LogInformation(
            "No such recipient in Active Directory or Exchange Online for {Address} and no protected row names it - allowing unblock", address);
        return BlockedSenderGateDecision.Allow();
    }
}
