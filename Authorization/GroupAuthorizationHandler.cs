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
/// Why a requirement failed when the store that decides it could not be read. It is a failure like any other - nothing
/// is granted on it - and it is not a refusal of the operator: nothing is known of their access. A caller that tells
/// the two apart says "could not be checked" where it would have said "denied".
/// </summary>
public sealed class AuthorizationStoreUnreadable(IAuthorizationHandler handler, string message)
    : AuthorizationFailureReason(handler, message)
{
    /// <summary>Whether <paramref name="result"/> failed, at least in part, because a store could not be read.</summary>
    public static bool IsWhy(AuthorizationResult result) =>
        result.Failure?.FailureReasons.Any(reason => reason is AuthorizationStoreUnreadable) == true;
}

public class GroupAuthorizationHandler : AuthorizationHandler<GroupAuthorizationRequirement>
{
    private readonly ILogger<GroupAuthorizationHandler> _logger;
    private readonly SectionAccessService _sectionAccessService;
    private readonly ModuleCatalog _catalog;
    private readonly ModuleEnablementService _enablement;

    public GroupAuthorizationHandler(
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
        var user = context.User;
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
                    context.Fail(new AuthorizationStoreUnreadable(this,
                        $"Whether module {module!.DisplayName} is enabled could not be read."));
                    return Task.CompletedTask;
                }

                _logger.LogWarning("User {User} denied access to {Section} - module {Module} is disabled",
                    userName, requirement.SectionName, module!.Id);
                context.Fail(new AuthorizationFailureReason(this, $"Module {module.DisplayName} is currently disabled."));
                return Task.CompletedTask;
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
                context.Fail(new AuthorizationStoreUnreadable(this,
                    $"The groups allowed for {requirement.SectionName} could not be read."));
                return Task.CompletedTask;
            }

            if (requirement.SectionName == "Application")
                _logger.LogError("Security:AllowedGroups is empty - denying all access until configured");
            else
                _logger.LogError("SectionAccess:{Section} has no groups configured - denying all access", requirement.SectionName);
            context.Fail(new AuthorizationFailureReason(this, $"No groups configured for {requirement.SectionName}. Contact your administrator."));
            return Task.CompletedTask;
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
            _logger.LogInformation("User {User} authorized via a section-access group claim", userName);
            context.Succeed(requirement);
            return Task.CompletedTask;
        }

        foreach (var allowedGroup in usableGroups)
        {
            // No DOMAIN\-stripping fallback. It existed to make a bare name match a qualified one,
            // which is exactly what made two same-named groups in different domains
            // indistinguishable.
            if (user.IsInRole(allowedGroup))
            {
                _logger.LogInformation("User {User} authorized via group {Group}", userName, allowedGroup);
                context.Succeed(requirement);
                return Task.CompletedTask;
            }
        }

        _logger.LogWarning("User {User} denied access to {Section} - not in groups: {Groups}",
            userName, requirement.SectionName, string.Join(", ", groups));

        context.Fail(new AuthorizationFailureReason(this, $"User {userName} is not a member of any allowed group for {requirement.SectionName}"));
        return Task.CompletedTask;
    }
}
