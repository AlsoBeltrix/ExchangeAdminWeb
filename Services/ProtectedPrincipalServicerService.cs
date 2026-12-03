using System.Security.Claims;
using ExchangeAdminWeb.Authorization;

namespace ExchangeAdminWeb.Services;

/// <summary>
/// Whether an operator may act on a protected principal in a given module.
/// </summary>
/// <param name="Allowed">True when the operation may proceed despite the target being protected.</param>
/// <param name="ServicerGroup">The group that authorised it, for the audit record. Null when not allowed.</param>
/// <param name="CouldNotBeRead">
/// Not allowed because the servicer entry could not be read: nothing is known of the operator's grant. Never allowed;
/// a caller that tells it from a denial says the check could not be made.
/// </param>
public readonly record struct ServicerDecision(bool Allowed, string? ServicerGroup, bool CouldNotBeRead = false)
{
    public static ServicerDecision Deny() => new(false, null);
    public static ServicerDecision Allow(string group) => new(true, group);
    public static ServicerDecision Unreadable() => new(false, null, CouldNotBeRead: true);
}

/// <summary>
/// Authorises named teams to service protected principals within specific modules.
/// </summary>
/// <remarks>
/// Built for the **executive support team**, who service VIP mailboxes as their ordinary job
/// (owner 2026-08-06). This is routine authorised work, not an emergency override, which is why
/// there is no per-operation confirmation, no mandatory typed reason and no alert on use: ceremony
/// imposed on daily work teaches people to click through it, and an alert that fires constantly is
/// noise rather than signal. These actions audit exactly like every other action, because they ARE
/// like every other action.
///
/// **Per module, never global** (owner direction). A module with no servicer group configured has
/// no bypass at all, so the capability does not exist anywhere until it is deliberately granted
/// somewhere. Membership is evaluated against the module being used: authorisation in Blocked
/// Senders confers nothing in MFA Reset.
///
/// **The servicer group is distinct from the module's access group.** Being able to USE a module
/// must never imply being able to act on protected principals within it, so this reads its own
/// section-access key.
///
/// SCOPE (owner ruling, option (a)): an authorised servicer may act on ANY protected principal
/// within their granted modules. There is no per-principal pairing; the fence is the module list
/// plus group membership.
///
/// **This service never weakens a protection result.** `CheckAsync` still reports a protected
/// target as protected, and every call site that has not opted in still refuses. A module opts in
/// by consulting this service deliberately, which is what keeps the default safe: a module whose
/// author has not thought about servicing does not get it.
/// </remarks>
public class ProtectedPrincipalServicerService
{
    /// <summary>
    /// Prefix for a module's servicer key. A module's key is this plus its id - e.g.
    /// <c>ProtectedServicer:BlockedSenders</c>.
    /// </summary>
    /// <remarks>
    /// A delimited PREFIX rather than a bare suffix. Concatenating <c>moduleId + "ProtectedServicer"</c>
    /// is ambiguous: a module whose id happened to end in another module's name plus the suffix
    /// could produce a colliding key, and nothing in a flat key space would flag it. The colon
    /// cannot appear in a module id, so <c>ProtectedServicer:X</c> identifies exactly one module
    /// and can never be confused with an ordinary section-access key
    /// (`ModuleCatalog` policy aliases carry no colon).
    /// </remarks>
    public const string SectionKeyPrefix = "ProtectedServicer:";

    private readonly SectionAccessService _sectionAccess;
    private readonly ILogger<ProtectedPrincipalServicerService> _logger;

    public ProtectedPrincipalServicerService(
        SectionAccessService sectionAccess,
        ILogger<ProtectedPrincipalServicerService> logger)
    {
        _sectionAccess = sectionAccess;
        _logger = logger;
    }

    /// <summary>The section-access key holding <paramref name="moduleId"/>'s servicer group(s).</summary>
    /// <remarks>
    /// Refuses a module id containing the delimiter, so a caller cannot construct a key that
    /// resolves to a different module's servicer group. Callers pass compile-time module
    /// constants today; this guards the case where one later comes from configuration.
    /// </remarks>
    public static string SectionKeyFor(string moduleId)
    {
        if (string.IsNullOrWhiteSpace(moduleId) || moduleId.Contains(':'))
            throw new ArgumentException($"Not a valid module id for a servicer key: '{moduleId}'", nameof(moduleId));

        return SectionKeyPrefix + moduleId;
    }

    /// <summary>
    /// Whether <paramref name="user"/> may service protected principals in
    /// <paramref name="moduleId"/>.
    /// </summary>
    /// <remarks>
    /// Fail-closed throughout. No configured group, no principal, an unreadable store, a stored
    /// value that is not a usable group SID, or any exception all deny - a servicer capability that
    /// defaults on is worse than none, because the protection it overrides is the app's strongest
    /// control.
    /// </remarks>
    public ServicerDecision Evaluate(ClaimsPrincipal? user, string moduleId)
    {
        if (user?.Identity?.IsAuthenticated != true || string.IsNullOrWhiteSpace(moduleId))
            return ServicerDecision.Deny();

        try
        {
            var key = SectionKeyFor(moduleId);
            if (!_sectionAccess.TryGetGroupsForSection(key, out var groups))
            {
                _logger.LogWarning("Servicer entry for {Module} could not be read - denying", moduleId);
                return ServicerDecision.Unreadable();
            }

            // Absence is not permission. A module with no servicer group configured has no bypass,
            // which is also what makes rollout safe: the capability does not exist until granted.
            if (groups is null || groups.Length == 0)
                return ServicerDecision.Deny();

            // SIDs only, the way every other gate over this store reads it (review finding sid-1).
            // IsInRole resolves NAMES as well as SIDs, so a name a halted SID migration left here
            // would authorize servicing by name - both same-named groups in two domains - and a
            // well-known SID such as S-1-1-0 would make every operator a servicer. Neither is a
            // group circuit revalidation can compare either, so a servicer authorized through one
            // was never re-checked (aud-a29f). Skipped values deny, like an empty key.
            var usable = GroupMembershipChecker.UsableSidsOnly(groups);
            if (usable.Count < groups.Length)
            {
                _logger.LogWarning(
                    "Servicer key for {Module}: {Skipped} of {Total} configured value(s) are not usable group SIDs and were ignored",
                    moduleId, groups.Length - usable.Count, groups.Length);
            }

            // IsInRole against a stored SID, matching how every other section-access check
            // compares. The Windows token carries group SIDs, so this needs no directory call.
            var granting = usable.FirstOrDefault(user.IsInRole);
            if (granting is null)
                return ServicerDecision.Deny();

            // Decided: nothing read for the log line below can change it.
            LogServicingAuthorised(user, moduleId, granting);
            return ServicerDecision.Allow(granting);
        }
        catch (Exception ex)
        {
            // Fail closed: an unreadable section-access store says nothing about membership.
            _logger.LogWarning(ex, "Servicer check failed for {Module} - denying", moduleId);
            return ServicerDecision.Unreadable();
        }
    }

    // The account a servicing grant was decided for, named by its primary SID claim - already in memory - never by a name
    // read from the identity, which can throw or stall. A log line that fails is dropped: it decides nothing.
    private void LogServicingAuthorised(ClaimsPrincipal user, string moduleId, string group)
    {
        try
        {
            _logger.LogInformation(
                "Protected-principal servicing authorised for account {AccountSid} in {Module} by {Group}",
                user.FindFirst(ClaimTypes.PrimarySid)?.Value ?? "(no account SID)", moduleId, group);
        }
        catch (Exception)
        {
        }
    }

    /// <summary>
    /// Modules that once offered protected-principal servicing and no longer run any protected-principal check, so a
    /// servicer group stored for them grants nothing. Conference Rooms: owner ruling 2026-11-03, "protected principals does
    /// not apply to conference rooms" (docs/ProtectedPrincipalIdentifiers-Plan.md D.2).
    /// </summary>
    internal static readonly IReadOnlyList<string> RetiredModuleIds = ["ConferenceRooms"];

    /// <summary>
    /// Logs, once - call it at startup - each retired module (<see cref="RetiredModuleIds"/>) that still has a servicer
    /// group in the store. The row is left where it is: Module Configuration no longer shows it, its save writes only the
    /// keys it edited, and no gate reads it. Returns the modules logged. Never throws: an unreadable store is logged and
    /// reported as none.
    /// </summary>
    public IReadOnlyList<string> ReportRetiredGrants()
    {
        var logged = new List<string>();
        foreach (var moduleId in RetiredModuleIds)
        {
            try
            {
                var groups = _sectionAccess.GetGroupsForSection(SectionKeyFor(moduleId));
                if (groups is { Length: > 0 })
                {
                    _logger.LogWarning(
                        "{Module} runs no protected-principal check, so the {Count} servicer group(s) stored under {Key} grant "
                        + "nothing. Left in the store; not shown on Module Configuration.",
                        moduleId, groups.Length, SectionKeyFor(moduleId));
                    logged.Add(moduleId);
                }
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Could not read the retired servicer key for {Module}", moduleId);
            }
        }
        return logged;
    }
}
