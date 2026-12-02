using ExchangeAdminWeb.Middleware;
using ExchangeAdminWeb.Modules;
using ExchangeAdminWeb.Services;
using Microsoft.AspNetCore.Authorization;
using System.Security.Claims;

namespace ExchangeAdminWeb.Authorization;

public class GroupAuthorizationRequirement : IAuthorizationRequirement
{
    public string[] AllowedGroups { get; }
    public string SectionName { get; }
    public bool ResolveDynamically { get; }

    public GroupAuthorizationRequirement(string[] allowedGroups, string sectionName = "Application")
    {
        AllowedGroups = allowedGroups;
        SectionName = sectionName;
        ResolveDynamically = false;
    }

    public GroupAuthorizationRequirement(string sectionName, bool dynamic)
    {
        AllowedGroups = Array.Empty<string>();
        SectionName = sectionName;
        ResolveDynamically = dynamic;
    }
}

/// <summary>
/// Why a requirement failed when the store that decides it could not be read, or the directory could not confirm it. It
/// is a failure like any other - nothing is granted on it - and it is not a refusal of the operator: nothing is known of
/// their access. A caller that tells the two apart says "could not be checked" where it would have said "denied".
/// </summary>
public sealed class AuthorizationStoreUnreadable(IAuthorizationHandler handler, string message)
    : AuthorizationFailureReason(handler, message)
{
    /// <summary>
    /// Whether <paramref name="result"/> failed only because a store or the directory could not be read: every reason it
    /// gives is this one. A policy of several requirements of which one was definitely refused - its section grants nothing
    /// to this sign-in - is a refusal, whatever another requirement could not read: asking again cannot change it.
    /// </summary>
    public static bool IsWhy(AuthorizationResult result) =>
        result.Failure?.FailureReasons is { } reasons
        && reasons.Any()
        && reasons.All(reason => reason is AuthorizationStoreUnreadable);
}

/// <summary>
/// Decides every policy the catalog generates: the module is enabled, the stores can be read, the sign-in is in one of
/// the policy's groups - and, where those would grant, the directory agrees (<see cref="OperatorAccessCheck"/>).
/// </summary>
/// <remarks>
/// <para>
/// A sign-in the module's enablement, the stores or its groups refuse is refused as it always was, and costs no lookup.
/// Where they would grant, a module's policy is granted only while the account's answer shows it enabled and in at least
/// one of the policy's groups - with a usable answer recorded, decided in memory, in this call, with no directory call
/// and no thread hop - and an admin policy (the static group list) only on the session comparison with nothing captured,
/// as a page request makes it, where the directory also shows the account in a group of that list. The directory saying no is a denial; a check that could not be made fails with
/// <see cref="AuthorizationStoreUnreadable"/>, never a grant and never a denial of the operator.
/// </para>
/// <para>
/// Not applied with <see cref="CircuitRevalidationOptions.Enabled"/> off, and not to the evaluation of a page's own
/// policy for its HTTP request (the resource is the request, and its endpoint renders a page): the page-request check
/// that follows in that request makes the whole comparison and answers a refusal with its own page and audit line.
/// </para>
/// </remarks>
public class GroupAuthorizationHandler : AuthorizationHandler<GroupAuthorizationRequirement>
{
    private readonly ILogger<GroupAuthorizationHandler> _logger;
    private readonly SectionAccessService _sectionAccessService;
    private readonly ModuleCatalog _catalog;
    private readonly ModuleEnablementService _enablement;

    // Null when the rule is off: revalidation switched off, or a handler built for a test of the stores alone.
    private readonly OperatorAccessCheck? _accessCheck;

    public GroupAuthorizationHandler(
        ILogger<GroupAuthorizationHandler> logger,
        SectionAccessService sectionAccessService,
        ModuleCatalog catalog,
        ModuleEnablementService enablement,
        OperatorAccessCheck accessCheck,
        CircuitRevalidationOptions revalidation)
        : this(logger, sectionAccessService, catalog, enablement)
    {
        ArgumentNullException.ThrowIfNull(accessCheck);
        ArgumentNullException.ThrowIfNull(revalidation);
        _accessCheck = revalidation.Enabled ? accessCheck : null;
    }

    /// <summary>
    /// A handler that decides from the sign-in and the stores alone, as one does with revalidation switched off: for the
    /// tests of what the stores decide, which ask no directory. Internal, so the container never builds it.
    /// </summary>
    internal GroupAuthorizationHandler(
        ILogger<GroupAuthorizationHandler> logger,
        SectionAccessService sectionAccessService,
        ModuleCatalog catalog,
        ModuleEnablementService enablement)
    {
        _logger = logger;
        _sectionAccessService = sectionAccessService;
        _catalog = catalog;
        _enablement = enablement;
    }

    protected override Task HandleRequirementAsync(
        AuthorizationHandlerContext context,
        GroupAuthorizationRequirement requirement)
    {
        var local = DecideLocally(context.User, requirement);
        if (local.Failure is { } failure)
        {
            context.Fail(failure);
            return Task.CompletedTask;
        }

        return GrantIfTheDirectoryAgrees(context, requirement, local.PolicyGroups, local.LogGranted);
    }

    // What the module's enablement, the stores and the sign-in decide, read now: the failure they give, or the policy's
    // groups when they would grant.
    private sealed record LocalDecision(AuthorizationFailureReason? Failure, IReadOnlyList<string> PolicyGroups, Action LogGranted)
    {
        public static LocalDecision Refused(AuthorizationFailureReason failure) => new(failure, [], () => { });

        public static LocalDecision Granting(IReadOnlyList<string> policyGroups, Action logGranted) => new(null, policyGroups, logGranted);
    }

    private LocalDecision DecideLocally(ClaimsPrincipal user, GroupAuthorizationRequirement requirement)
    {
        var userName = user.Identity?.Name ?? "Unknown";

        if (requirement.ResolveDynamically)
        {
            var module = _catalog.GetByPolicyAlias(requirement.SectionName);
            // One read decides both whether the store could be read and whether the module is on: a second read could
            // answer otherwise than the first, and give a refusal a reason that is not why it was refused.
            var enablementRead = true;
            var enabled = true;
            if (module != null)
                enablementRead = _enablement.TryGetModuleEnabled(module.Id, out enabled);
            if (!enablementRead || !enabled)
            {
                // Denied either way. An enablement store that cannot be read is not the same thing as a module an
                // administrator switched off: said apart.
                if (!enablementRead)
                {
                    _logger.LogError("User {User} denied access to {Section} - the module enablement store could not be read",
                        userName, requirement.SectionName);
                    return LocalDecision.Refused(new AuthorizationStoreUnreadable(this,
                        $"Whether module {module!.DisplayName} is enabled could not be read."));
                }

                _logger.LogWarning("User {User} denied access to {Section} - module {Module} is disabled",
                    userName, requirement.SectionName, module!.Id);
                return LocalDecision.Refused(new AuthorizationFailureReason(this, $"Module {module.DisplayName} is currently disabled."));
            }
        }

        // Group SIDs, not role claims. ClaimTypes.Role is empty on every request under Negotiate
        // (measured: 0 of 1687 prod authorizations came through it), while the Windows token
        // carries 333 group SIDs. Only the count is logged - 333 SIDs per request would drown the
        // log and they identify the operator.
        var groupClaims = GroupMembershipChecker.ExtractGroupClaims(user);
        _logger.LogDebug("User {User} carries {Count} group claim(s)", userName, groupClaims.Count);

        // One read gives the groups and whether the store could be read, for the same reason as the enablement's.
        var groups = requirement.AllowedGroups;
        var sectionRead = !requirement.ResolveDynamically
            || _sectionAccessService.TryGetGroupsForSection(requirement.SectionName, out groups);

        if (groups.Length == 0)
        {
            // Denied either way. A section-access store that cannot be read answers every section with no groups,
            // which is not the same thing as a section nobody was granted: said apart.
            if (!sectionRead)
            {
                _logger.LogError("User {User} denied access to {Section} - the section access store could not be read",
                    userName, requirement.SectionName);
                return LocalDecision.Refused(new AuthorizationStoreUnreadable(this,
                    $"The groups allowed for {requirement.SectionName} could not be read."));
            }

            if (requirement.SectionName == "Application")
                _logger.LogError("Security:AllowedGroups is empty - denying all access until configured");
            else
                _logger.LogError("SectionAccess:{Section} has no groups configured - denying all access", requirement.SectionName);
            return LocalDecision.Refused(new AuthorizationFailureReason(this, $"No groups configured for {requirement.SectionName}. Contact your administrator."));
        }

        // SIDs only - but ONLY for the dynamic section_access store, which the SID migration
        // governs. IsInRole resolves NAMES as well as SIDs (measured: IsInRole("Domain Users") is
        // true), so an unmigrated row passed straight through would authorize on a name and keep
        // the same-name ambiguity alive during exactly the window the migration is built to
        // survive (review finding sid-1).
        //
        // Static requirements are NOT filtered. They carry Security:AllowedGroups and
        // Security:AdminGroups from appsettings, which no migration converts and which ship - and
        // are deployed here - as DOMAIN\Name (verified against live prod:
        // AdminGroups = ANALOG\ExchangeWebAdmins). Filtering those would empty the allowed set for
        // the AdminSettings policy and lock every admin out of the page needed to repair the very
        // thing this work stream changes. Review finding sidf-1; the appsettings fallback is an
        // explicit Non-Goal of docs/SectionAccessSidStorage-Plan.md.
        var usableGroups = requirement.ResolveDynamically
            ? GroupMembershipChecker.UsableSidsOnly(groups)
            : groups.Where(g => !string.IsNullOrWhiteSpace(g)).ToList();

        if (requirement.ResolveDynamically && usableGroups.Count < groups.Length)
        {
            _logger.LogWarning(
                "Section {Section}: {Skipped} of {Total} configured group(s) are not SIDs and were "
                + "ignored - the section-access SID migration has not completed for them",
                requirement.SectionName, groups.Length - usableGroups.Count, groups.Length);
        }

        // Claims-based match goes through the shared pure checker so the live handler and the bulk
        // job runner's off-circuit re-check can never diverge (see GroupMembershipChecker). The
        // IsInRole() check remains as well because it consults the live Windows principal, which
        // only exists on a circuit - a job worker has only the captured claims.
        if (GroupMembershipChecker.IsMemberOfAny(groupClaims, usableGroups))
        {
            return LocalDecision.Granting(usableGroups,
                () => _logger.LogInformation("User {User} authorized via a section-access group claim", userName));
        }

        foreach (var allowedGroup in usableGroups)
        {
            // No DOMAIN\-stripping fallback. It existed to make a bare name match a qualified one,
            // which is exactly what made two same-named groups in different domains
            // indistinguishable.
            if (user.IsInRole(allowedGroup))
            {
                return LocalDecision.Granting(usableGroups,
                    () => _logger.LogInformation("User {User} authorized via group {Group}", userName, allowedGroup));
            }
        }

        _logger.LogWarning("User {User} denied access to {Section} - not in groups: {Groups}",
            userName, requirement.SectionName, string.Join(", ", groups));

        return LocalDecision.Refused(
            new AuthorizationFailureReason(this, $"User {userName} is not a member of any allowed group for {requirement.SectionName}"));
    }

    // Everything before this granted. The policy is granted now only if the directory agrees, where the rule applies.
    private Task GrantIfTheDirectoryAgrees(
        AuthorizationHandlerContext context, GroupAuthorizationRequirement requirement, IReadOnlyList<string> policyGroups,
        Action logGranted)
    {
        if (_accessCheck is null || IsAPageRequestsOwnEvaluation(context))
        {
            Grant(context, requirement, logGranted);
            return Task.CompletedTask;
        }

        var user = context.User;
        var userName = user.Identity?.Name ?? "Unknown";

        // The account SID is a claim beside the group claims already read; the name is the one already logged. Both, and the
        // groups, come from the one identity the name is read from, or the decision cannot be made.
        var userSid = OperatorAccessCheck.AccountSidOf(user);
        if (!OperatorAccessCheck.IsAccountSid(userSid))
        {
            FailUnverified(context, requirement, userName,
                "The signed-in principal carries no usable account SID, or its name, account and groups are not one identity's.");
            return Task.CompletedTask;
        }

        if (!requirement.ResolveDynamically)
            return DecideOnTheSessionComparisonAsync(_accessCheck, context, requirement, policyGroups, userName, logGranted);

        Task<AccountAnswerResult> answering;
        try
        {
            answering = _accessCheck.AnswerAsync(userSid!, user.Identity?.Name, AskedBy(requirement), CancellationToken.None);
        }
        catch (Exception ex)
        {
            FailUnverified(context, requirement, userName, $"The access check could not be completed: {ex.Message}");
            return Task.CompletedTask;
        }

        // A usable answer recorded: decided here, in this call - no directory call, no name translation, no thread hop.
        if (answering.IsCompletedSuccessfully)
        {
            DecideOnTheAnswer(context, requirement, policyGroups, userName, answering.Result, logGranted);
            return Task.CompletedTask;
        }

        return DecideWhenAnsweredAsync(answering, context, requirement, userName);
    }

    private async Task DecideWhenAnsweredAsync(
        Task<AccountAnswerResult> answering, AuthorizationHandlerContext context, GroupAuthorizationRequirement requirement,
        string userName)
    {
        AccountAnswerResult answer;
        try
        {
            answer = await answering.ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            FailUnverified(context, requirement, userName, $"The access check could not be completed: {ex.Message}");
            return;
        }

        // The decision waited for the directory, and the module's enablement and the section's groups read before the wait
        // may have changed during it: they are read again, and the answer is compared with the groups as they are now.
        var now = DecideLocally(context.User, requirement);
        if (now.Failure is { } failure)
        {
            context.Fail(failure);
            return;
        }

        DecideOnTheAnswer(context, requirement, now.PolicyGroups, userName, answer, now.LogGranted);
    }

    // A module's policy: the account's answer shows it enabled and in at least one of the policy's groups.
    private void DecideOnTheAnswer(
        AuthorizationHandlerContext context, GroupAuthorizationRequirement requirement, IReadOnlyList<string> policyGroups,
        string userName, AccountAnswerResult result, Action logGranted)
    {
        if (result.Answer is not { } answer)
        {
            FailUnverified(context, requirement, userName, result.Detail);
            return;
        }

        var membership = answer.Membership;
        if (!membership.AccountEnabled)
        {
            Deny(context, requirement, userName, $"The directory says the account of {userName} is disabled.");
            return;
        }

        if (!policyGroups.Any(group => Holds(membership.GroupSids, group)))
        {
            Deny(context, requirement, userName,
                $"The directory says {userName} is not in any allowed group for {requirement.SectionName}.");
            return;
        }

        Grant(context, requirement, logGranted);
    }

    // An admin policy: the session comparison with nothing captured, as a page request makes it - the translation of the
    // static list's names, and the rule for a static group the directory cannot attest to, with it - confirmed only where
    // the directory shows the account in a group of this policy's own list.
    private async Task DecideOnTheSessionComparisonAsync(
        OperatorAccessCheck accessCheck, AuthorizationHandlerContext context, GroupAuthorizationRequirement requirement,
        IReadOnlyList<string> policyGroups, string userName, Action logGranted)
    {
        AccessCheckResult result;
        try
        {
            result = await accessCheck.CheckPolicyAsync(context.User, policyGroups, AskedBy(requirement), CancellationToken.None)
                .ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            result = AccessCheckResult.Unverified($"The access check could not be completed: {ex.Message}");
        }

        switch (result.Outcome)
        {
            case AccessCheckOutcome.Confirmed when !result.NothingToConfirm:
                Grant(context, requirement, logGranted);
                break;
            case AccessCheckOutcome.Refused:
                Deny(context, requirement, userName, $"The directory says no: {result.Detail}");
                break;
            default:
                // "Nothing to confirm" is not an answer: the group that granted is not one the directory was asked about.
                FailUnverified(context, requirement, userName, result.NothingToConfirm
                    ? "The group this access came through is not one the directory can be asked about."
                    : result.Detail);
                break;
        }
    }

    private static void Grant(AuthorizationHandlerContext context, GroupAuthorizationRequirement requirement, Action logGranted)
    {
        logGranted();
        context.Succeed(requirement);
    }

    private void Deny(AuthorizationHandlerContext context, GroupAuthorizationRequirement requirement, string userName, string why)
    {
        _logger.LogWarning("User {User} denied access to {Section} - {Why}", userName, requirement.SectionName, why);
        context.Fail(new AuthorizationFailureReason(this, why));
    }

    // Never a grant, and never a denial of the operator: nothing is known of their access.
    private void FailUnverified(AuthorizationHandlerContext context, GroupAuthorizationRequirement requirement, string userName, string detail)
    {
        _logger.LogWarning("User {User} denied access to {Section} - the directory could not confirm it: {Detail}",
            userName, requirement.SectionName, detail);
        context.Fail(new AuthorizationStoreUnreadable(this,
            $"Whether {userName} still holds {requirement.SectionName} could not be confirmed with the directory. {detail}"));
    }

    private static bool Holds(IReadOnlySet<string> groupSids, string group)
    {
        if (groupSids.Contains(group))
            return true;

        foreach (var sid in groupSids)
        {
            if (string.Equals(sid, group, StringComparison.OrdinalIgnoreCase))
                return true;
        }

        return false;
    }

    private static string AskedBy(GroupAuthorizationRequirement requirement) => $"Policy {requirement.SectionName}";

    // The framework's evaluation of a page's own policy for its HTTP request: the page-request check that follows makes the
    // whole comparison, and answers a refusal with its own page and audit line.
    internal static bool IsAPageRequestsOwnEvaluation(AuthorizationHandlerContext context) =>
        context.Resource is HttpContext http && PageRequestRevalidationMiddleware.RendersAPage(http);
}
