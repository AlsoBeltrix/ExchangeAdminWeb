using System.Security.Claims;
using System.Text.Json;
using System.Text.Json.Serialization;
using ExchangeAdminWeb.Authorization;

namespace ExchangeAdminWeb.Services.Jobs;

/// <summary>
/// Off-circuit authorization for bulk jobs - option (a) (owner, 2026-07-02; docs/BulkJobRunner-Plan.md).
///
/// The app authorizes entirely against a live <see cref="ClaimsPrincipal"/>'s role claims; there is
/// no SAM->groups lookup, so a job worker thread (no live principal) cannot re-run the exact live
/// check. Instead, at submit time - on the circuit, where the principal is present - we capture the
/// submitter's role claims and the section (policy alias) into this snapshot, persisted on the job.
/// The runner then re-checks the snapshot against the section's current allowed-group set per row
/// using the same <see cref="GroupMembershipChecker"/> the live handler uses.
///
/// Honest scope: this authorizes the submission and re-checks the captured claims; it does NOT detect
/// mid-job group-membership revocation. Neither does today's live one-check-per-loop model, so this
/// is parity, not a regression. Submission is still gated up front by the normal policy check on the
/// circuit before a job is ever enqueued.
/// </summary>
public sealed class JobAuthorizationSnapshot
{
    /// <summary>The policy alias / section the job authorizes against (e.g. "ConferenceRooms").</summary>
    public required string Section { get; init; }

    /// <summary>
    /// The submitter's group-claim values captured at submit time (kept for audit/debug). Named
    /// RoleClaims because that is the persisted JSON property name on every job already in the
    /// database; renaming it would make existing snapshots deserialize with an empty list, which
    /// fails closed but cancels in-flight jobs for no reason.
    /// </summary>
    public required IReadOnlyList<string> RoleClaims { get; init; }

    /// <summary>
    /// The section's allowed groups the submitter actually satisfied at submit time - the captured
    /// authorization DECISION, not raw claims. Computed on the circuit using the same match the live
    /// handler uses (group claims AND <see cref="ClaimsPrincipal.IsInRole"/>), so a user authorized
    /// only via the live Windows principal is captured correctly and does not fail closed
    /// off-circuit.
    /// </summary>
    public required IReadOnlyList<string> AuthorizedGroups { get; init; }

    /// <summary>
    /// The granular permissions the job needs beside <see cref="Section"/>: under each one's policy
    /// alias, the groups allowed for it that the submitter satisfied at submit time, decided as
    /// <see cref="AuthorizedGroups"/> is. Null, and left out of the saved JSON, on a job that needs
    /// its module's main permission only.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyDictionary<string, IReadOnlyList<string>>? Granular { get; init; }

    /// <summary>
    /// Captures the authorization decision from a live principal at submit time: evaluates each of
    /// <paramref name="allowedGroupsForSection"/> with the full check (claims + IsInRole) and records
    /// the groups the user satisfied. Must be called on the circuit, where the principal is live.
    /// </summary>
    public static JobAuthorizationSnapshot Capture(ClaimsPrincipal user, string section, IReadOnlyList<string> allowedGroupsForSection)
    {
        ArgumentNullException.ThrowIfNull(user);
        ArgumentNullException.ThrowIfNull(allowedGroupsForSection);

        var claims = GroupMembershipChecker.ExtractGroupClaims(user);

        var authorized = new List<string>();
        foreach (var group in allowedGroupsForSection)
        {
            // SIDs only: IsInRole resolves names too, so an unmigrated row would otherwise be
            // captured as an authorizing group and keep authorizing every row of the job on a
            // name. Review finding sid-1.
            //
            // Unconditional here, unlike GroupAuthorizationHandler, which filters only its dynamic
            // path: the sole caller (ConferenceRooms.razor) feeds this from
            // SectionAccess.GetGroupsForSection - always the migrated section_access store, never
            // the static appsettings groups. A future caller passing static AdminGroups here would
            // silently capture nothing; that is fail-closed, but it would be a bug.
            if (!ExchangeAdminWeb.Authorization.SectionAccessGroupIdentity.IsUsableGroupSid(group))
                continue;
            // Full live check: the Windows principal (IsInRole) OR group claims - mirrors
            // GroupAuthorizationHandler. No DOMAIN\-stripping variant: allowed values are SIDs,
            // which IsInRole resolves natively, and stripping is what made two same-named groups
            // in different domains indistinguishable.
            if (user.IsInRole(group) || GroupMembershipChecker.IsMemberOfAny(claims, [group]))
                authorized.Add(group);
        }

        return new JobAuthorizationSnapshot { Section = section, RoleClaims = claims, AuthorizedGroups = authorized };
    }

    /// <summary>
    /// This snapshot with the decision for the granular permission <paramref name="granularSection"/>
    /// added: the groups of <paramref name="allowedGroupsForGranular"/> the submitter satisfies,
    /// decided as <see cref="Capture"/> decides the main one. For a job whose module's jobs need that
    /// permission as well as the main one. Must be called on the circuit, where the principal is live.
    /// </summary>
    public JobAuthorizationSnapshot WithGranular(ClaimsPrincipal user, string granularSection, IReadOnlyList<string> allowedGroupsForGranular)
    {
        var granular = Granular is null
            ? new Dictionary<string, IReadOnlyList<string>>(StringComparer.Ordinal)
            : new Dictionary<string, IReadOnlyList<string>>(Granular, StringComparer.Ordinal);
        granular[granularSection] = Capture(user, granularSection, allowedGroupsForGranular).AuthorizedGroups;

        return new JobAuthorizationSnapshot { Section = Section, RoleClaims = RoleClaims, AuthorizedGroups = AuthorizedGroups, Granular = granular };
    }

    /// <summary>
    /// Re-evaluates the captured decision against the section's CURRENT allowed-group set: still
    /// authorized only if a group that authorized the submitter at submit time is still allowed now.
    /// Fails closed when nothing was captured or the authorizing group was removed from config. This
    /// is the per-row gate the runner applies before any write.
    /// </summary>
    public bool IsStillAuthorized(IReadOnlyList<string> allowedGroupsForSection) =>
        StillAllowed(AuthorizedGroups, allowedGroupsForSection);

    /// <summary>
    /// <see cref="IsStillAuthorized"/> for the granular permission <paramref name="granularSection"/>,
    /// against the groups allowed for it now. Fails closed when the job captured no decision for that
    /// permission - a job queued before its module's jobs needed it - or captured no group.
    /// </summary>
    public bool IsStillAuthorizedFor(string granularSection, IReadOnlyList<string> allowedGroupsForGranular) =>
        Granular is not null
        && Granular.TryGetValue(granularSection, out var captured)
        && StillAllowed(captured, allowedGroupsForGranular);

    private static bool StillAllowed(IReadOnlyList<string>? capturedGroups, IReadOnlyList<string>? allowedNow)
    {
        if (capturedGroups is null || capturedGroups.Count == 0 || allowedNow is null)
            return false;
        return capturedGroups.Any(captured =>
            allowedNow.Any(current => current.Equals(captured, StringComparison.OrdinalIgnoreCase)));
    }

    public string ToJson() => JsonSerializer.Serialize(this);

    /// <summary>Deserializes a snapshot; returns null for null/blank/invalid JSON so callers fail closed.</summary>
    public static JobAuthorizationSnapshot? FromJson(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
            return null;
        try
        {
            return JsonSerializer.Deserialize<JobAuthorizationSnapshot>(json);
        }
        catch (JsonException)
        {
            return null;
        }
    }
}
