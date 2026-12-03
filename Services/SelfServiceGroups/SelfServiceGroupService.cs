using System.Collections.ObjectModel;
using System.Management.Automation;
using System.Management.Automation.Runspaces;
using System.Security.Claims;
using ExchangeAdminWeb.Models;

namespace ExchangeAdminWeb.Services.SelfServiceGroups;

/// <summary>
/// On-prem AD self-service group service (plan docs/SelfServiceGroupManagement-Plan.md, on-prem only
/// scope). Task 1: the ownership reverse-lookup - "the groups I own". The signed-in Windows principal
/// is resolved ONCE to an immutable directory object (by SID) and its DN is used to query, per-user,
/// the groups where it is the <c>managedBy</c> owner or a listed <c>msExchCoManagedByLink</c>
/// co-manager. This is a bounded per-user server-side query, never a tenant scan.
///
/// Credential isolation (Spec): reads use THIS module's own credential
/// (<c>ModuleCredentialService.LookupCredentialsAsync("SelfServiceGroups", ...)</c>), not another
/// module's. Injection safety (codex F11): the caller identity is a bound -Identity parameter (never
/// interpolated), and the ownership filter is built by <see cref="AdOwnershipFilter"/> with RFC 4515
/// escaping and passed as a bound -LDAPFilter value.
///
/// Ownership alone is NOT authorization (task 1). Task 2 enforces eligibility AT LIST TIME: the
/// managedBy/msExchCoManagedByLink filter is necessary but not sufficient (a group can name the caller
/// as manager with "Manager can update membership" UNCHECKED), so for each candidate group this reads
/// the group's DACL through a credentialed AD drive and includes it only when the caller's own SID holds
/// an Allow member-write ACE (the WriteProperty-on-<c>member</c> ACE that checkbox grants, or
/// GenericWrite/GenericAll) that no Deny revokes - classified by the pure, unit-tested
/// <see cref="GroupMembershipAce"/>. A candidate that fails is EXCLUDED (fail-closed, Known Failure
/// Class #3), never shown-then-refused. Every write still re-checks (task 5). The live AD query and DACL
/// read are validated against PROD AD from the dev instance (both instances run on this server against
/// the same live directory); the pure cores are unit-tested (AdOwnershipFilterTests, GroupMembershipAceTests).
/// </summary>
public class SelfServiceGroupService
{
    private readonly ModuleCredentialService _moduleCredentials;
    private readonly ProtectedPrincipalService _protectedPrincipals;
    private readonly ProtectedPrincipalServicerService _servicers;

    /// <summary>Module id for the servicer grant. Must match the catalog descriptor.</summary>
    private const string ServicerModuleId = "SelfServiceGroups";
    private readonly ILogger<SelfServiceGroupService> _logger;
    private static readonly SemaphoreSlim _adThrottle = new(2, 2);

    // Serializes membership writes PER GROUP (plan section 6.5): two concurrent changes to the same
    // group must not interleave their read-check-write cycles. Keyed on the group's immutable objectGUID.
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, SemaphoreSlim> _groupWriteLocks = new(StringComparer.OrdinalIgnoreCase);

    // The group properties both the ownership reverse-lookup and the single-group search load.
    private static readonly string[] GroupProperties =
        ["Description", "managedBy", "msExchCoManagedByLink", "GroupCategory", "GroupScope", "mail"];

    public SelfServiceGroupService(
        ModuleCredentialService moduleCredentials,
        ProtectedPrincipalService protectedPrincipals,
        ProtectedPrincipalServicerService servicers,
        ILogger<SelfServiceGroupService> logger)
    {
        _moduleCredentials = moduleCredentials;
        _protectedPrincipals = protectedPrincipals;
        _servicers = servicers;
        _logger = logger;
    }

    /// <summary>
    /// Returns the on-prem AD groups the given caller owns (managedBy or msExchCoManagedByLink). The
    /// caller is identified by their immutable Windows SID - the self-service owner is ALWAYS the
    /// authenticated principal (AC6); no submitted group/owner id can widen this. Throws on a hard AD
    /// failure so the page surfaces a clear error rather than an empty list (AC8, never "no groups
    /// found" on failure).
    /// </summary>
    /// <param name="callerSid">The authenticated Windows principal's SID (e.g. "S-1-5-21-..."). MUST be
    /// a SID string taken from the authenticated principal at a trusted boundary. It is validated as a
    /// SID here so an alternate identity form (DN, GUID, sAMAccountName) - which Get-ADUser -Identity
    /// would otherwise happily accept and resolve to a DIFFERENT principal - is rejected. This is what
    /// keeps the self-service owner always the authenticated caller (AC6), not any submitted id.</param>
    public async Task<IReadOnlyList<ManageableGroup>> GetOwnedGroupsAsync(
        string callerSid, IReadOnlyCollection<string> callerGroupSids, IReadOnlyCollection<string> denyOnlySids)
    {
        if (string.IsNullOrWhiteSpace(callerSid))
            throw new ArgumentException("Caller SID is required.", nameof(callerSid));
        if (!IsSecurityIdentifier(callerSid))
            throw new ArgumentException(
                "Caller identity must be a Windows SID from the authenticated principal, not an alternate identity form.",
                nameof(callerSid));

        var lookup = await LookupCredentialsAsync("on-prem AD ownership reverse-lookup");
        var creds = lookup.Credentials;
        if (creds is null)
            throw new InvalidOperationException(CredentialRefusal(lookup.Failure));

        return await ThrottledAdAsync(async () => await Task.Run(() =>
        {
            using var runspace = CreateDirectoryRunspace();
            runspace.Open();
            using var ps = PowerShell.Create();
            ps.Runspace = runspace;

            var credential = VaultCredential.ToPSCredential(creds.Value.username, creds.Value.password, creds.Value.domain);
            PrepareAdRunspace(ps);

            var callerDn = ResolveCallerDn(ps, credential, callerSid);

            var filter = AdOwnershipFilter.BuildOwnedGroupsFilter(callerDn);
            // No ResultSetSize cap: this is already bounded to the groups ONE user owns, and a silent
            // truncation would read as a complete list (Known Failure Class #2). Get-ADGroup pages
            // internally (ResultPageSize) and returns all matches.
            var groups = ReadGroups(ps, credential, filter);

            // Cache owner-DN -> display-name across groups so shared owners resolve once.
            var ownerDisplayCache = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            var results = new List<ManageableGroup>();

            foreach (var group in groups)
            {
                // List-time eligibility (task 2, plan section 6.3): being the managedBy manager is necessary
                // but NOT sufficient - "Manager can update membership" may be unchecked. Include the
                // group ONLY when the caller holds member-write on it; fail-closed exclusion otherwise.
                var groupDn = group.Properties["DistinguishedName"]?.Value?.ToString() ?? "";
                if (!CallerCanManageMembers(ps, credential, groupDn, callerSid, callerGroupSids, denyOnlySids))
                    continue;

                results.Add(ProjectGroup(ps, credential, group, callerDn, ownerDisplayCache, canManageMembers: true));
            }

            return (IReadOnlyList<ManageableGroup>)results;
        }));
    }

    /// <summary>
    /// On-demand single-group search (plan section 6.3): resolves ONE user-typed group name and returns it
    /// ONLY if the signed-in caller can manage its membership. This exists because there is no
    /// domain-wide scan - a user who knows they can manage a group (e.g. via a direct per-group ACE)
    /// types its name. The name is resolved injection-safely (RFC 4515-escaped, no PowerShell
    /// interpolation, exact match, no wildcards - codex F11) and the SAME DACL eligibility check as the
    /// list path decides manageability, so this can never surface a group the caller cannot edit.
    /// </summary>
    /// <param name="callerSid">The authenticated Windows principal's SID (validated as a SID, per
    /// <see cref="GetOwnedGroupsAsync"/>).</param>
    /// <param name="groupName">The user-typed group name (matched exactly against name / sAMAccountName).</param>
    /// <returns>A <see cref="GroupSearchResult"/>: the group when manageable; otherwise a
    /// not-found-or-not-manageable outcome whose message tells the user to contact the IT Support Desk.
    /// The two are deliberately indistinguishable to the user so the search cannot be used to probe
    /// which groups exist.</returns>
    public async Task<GroupSearchResult> SearchManageableGroupAsync(
        string callerSid, IReadOnlyCollection<string> callerGroupSids, IReadOnlyCollection<string> denyOnlySids, string groupName)
    {
        if (string.IsNullOrWhiteSpace(callerSid))
            throw new ArgumentException("Caller SID is required.", nameof(callerSid));
        if (!IsSecurityIdentifier(callerSid))
            throw new ArgumentException(
                "Caller identity must be a Windows SID from the authenticated principal, not an alternate identity form.",
                nameof(callerSid));
        if (string.IsNullOrWhiteSpace(groupName))
            throw new ArgumentException("Group name is required.", nameof(groupName));

        var lookup = await LookupCredentialsAsync("on-prem AD single-group search");
        var creds = lookup.Credentials;
        if (creds is null)
            throw new InvalidOperationException(CredentialRefusal(lookup.Failure));

        return await ThrottledAdAsync(async () => await Task.Run(() =>
        {
            using var runspace = CreateDirectoryRunspace();
            runspace.Open();
            using var ps = PowerShell.Create();
            ps.Runspace = runspace;

            var credential = VaultCredential.ToPSCredential(creds.Value.username, creds.Value.password, creds.Value.domain);
            PrepareAdRunspace(ps);

            var callerDn = ResolveCallerDn(ps, credential, callerSid);

            var filter = AdOwnershipFilter.BuildGroupByNameFilter(groupName.Trim());
            var found = ReadGroups(ps, credential, filter);

            // Not-found and not-manageable return the SAME outcome (contact IT Support Desk): the
            // search must not double as a directory-enumeration oracle. An ambiguous match (>1 group
            // with the typed name) is treated the same way - the user cannot disambiguate here.
            const string contactSupport =
                "That group was not found, or you do not have permission to manage its membership. " +
                "If you believe you should be able to manage it, contact the IT Support Desk.";

            if (found.Count != 1)
                return new GroupSearchResult(null, contactSupport);

            var group = found[0];
            var groupDn = group.Properties["DistinguishedName"]?.Value?.ToString() ?? "";
            if (!CallerCanManageMembers(ps, credential, groupDn, callerSid, callerGroupSids, denyOnlySids))
                return new GroupSearchResult(null, contactSupport);

            var ownerDisplayCache = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            var manageable = ProjectGroup(ps, credential, group, callerDn, ownerDisplayCache, canManageMembers: true);
            return new GroupSearchResult(manageable, null);
        }));
    }

    /// <summary>
    /// Returns the direct members of a group the signed-in caller is eligible to manage (plan
    /// docs/SelfServiceGroupsMemberListingAndPicker-Plan.md, member listing). Eligibility is
    /// re-checked here (fail-closed, <see cref="CallerCanManageMembers"/>) so a caller who cannot
    /// manage the group gets NO member list - never a leaked membership. The caller is identified by
    /// their immutable Windows SID (AC6, as the other read paths enforce). Throws on a hard AD failure
    /// or an ineligible/deleted group so the page surfaces a clear error rather than an empty list
    /// presented as "no members" (Known Failure Class #2).
    ///
    /// Each member is projected to <see cref="GroupMember"/> primitives in PowerShell so no
    /// System.DirectoryServices type crosses into C#; removability is decided by the pure, unit-tested
    /// <see cref="GroupMemberClassifier"/> (USER-only, matching the first-cut write scope).
    /// </summary>
    /// <param name="callerSid">The authenticated Windows principal's SID (validated as a SID, per
    /// <see cref="GetOwnedGroupsAsync"/>).</param>
    /// <param name="groupObjectGuid">The immutable objectGUID of the target group (from a
    /// <see cref="ManageableGroup"/> the caller loaded).</param>
    public virtual async Task<IReadOnlyList<GroupMember>> GetGroupMembersAsync(
        string callerSid, IReadOnlyCollection<string> callerGroupSids, IReadOnlyCollection<string> denyOnlySids, string groupObjectGuid)
    {
        if (string.IsNullOrWhiteSpace(callerSid))
            throw new ArgumentException("Caller SID is required.", nameof(callerSid));
        if (!IsSecurityIdentifier(callerSid))
            throw new ArgumentException(
                "Caller identity must be a Windows SID from the authenticated principal, not an alternate identity form.",
                nameof(callerSid));
        if (string.IsNullOrWhiteSpace(groupObjectGuid))
            throw new ArgumentException("Group objectGUID is required.", nameof(groupObjectGuid));

        var lookup = await LookupCredentialsAsync("on-prem AD group member listing");
        var creds = lookup.Credentials;
        if (creds is null)
            throw new InvalidOperationException(CredentialRefusal(lookup.Failure));

        return await ThrottledAdAsync(async () => await Task.Run(() =>
        {
            using var runspace = DirectorySessionPool.DefaultRunspace();
            runspace.Open();
            using var ps = PowerShell.Create();
            ps.Runspace = runspace;

            var credential = VaultCredential.ToPSCredential(creds.Value.username, creds.Value.password, creds.Value.domain);
            PrepareAdRunspace(ps);

            // Re-read the group by its immutable objectGUID (never a display name); null => gone.
            var group = ResolveGroupByGuid(ps, credential, groupObjectGuid);
            if (group is null)
                throw new InvalidOperationException("That group no longer exists, or could not be read.");
            var groupDn = group.Properties["DistinguishedName"]?.Value?.ToString() ?? "";

            // Fail-closed eligibility gate (AC-M4): a caller who cannot manage the group is never
            // shown its membership. Throw rather than return empty, so the page shows an error.
            if (!CallerCanManageMembers(ps, credential, groupDn, callerSid, callerGroupSids, denyOnlySids))
                throw new InvalidOperationException("You are not permitted to view or manage this group's membership.");

            // The member list comes from the group's own linked attribute, NOT Get-ADGroupMember:
            // that cmdlet makes ADWS resolve every member server-side and faults the WHOLE read
            // ("An operations error occurred", GetADGroupMemberFault) when a member belongs to
            // another domain in the forest and cannot be chased under this credential - one
            // WINROOT group nested in an ANALOG group broke the entire listing (dev, 2026-08-28).
            ps.AddCommand("Get-ADGroup")
              .AddParameter("Identity", groupObjectGuid)
              .AddParameter("Properties", new[] { "member" })
              .AddParameter("Credential", credential)
              .AddParameter("ErrorAction", "Stop");
            var withMembers = ps.Invoke().FirstOrDefault(o => o is not null);
            ps.Commands.Clear();
            if (ps.HadErrors || withMembers is null)
            {
                ps.Streams.Error.Clear();
                // An errored read must not read as "no members" (Known Failure Class #2).
                throw new InvalidOperationException("The group's membership could not be read.");
            }

            var results = new List<GroupMember>();
            foreach (var memberDn in GroupManagementService.MemberDnsOf(withMembers))
            {
                // One class-agnostic lookup per member, routed to the member's own domain (a
                // foreign-domain member's partition does not exist on the local DCs, gmn-8). A
                // member that cannot be resolved still appears - named from its DN, kind
                // "Other", not removable - because omitting it would present a partial list as
                // complete (Known Failure Class #2).
                PSObject? m = null;
                try
                {
                    ps.AddCommand("Get-ADObject")
                      .AddParameter("Identity", memberDn)
                      .AddParameter("Properties", new[] { "SamAccountName", "UserPrincipalName" })
                      .AddParameter("Credential", credential)
                      .AddParameter("ErrorAction", "SilentlyContinue");
                    var server = GroupManagementService.ServerFromDn(memberDn);
                    if (server is not null)
                        ps.AddParameter("Server", server);
                    m = ps.Invoke().FirstOrDefault(o => o is not null);
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex,
                        "Member {MemberDn} could not be resolved in its own domain - listing it from the DN alone",
                        memberDn);
                }
                finally
                {
                    ps.Commands.Clear();
                    ps.Streams.Error.Clear();
                }

                var objectClass = m?.Properties["ObjectClass"]?.Value?.ToString();
                var sam = m?.Properties["SamAccountName"]?.Value?.ToString() ?? "";
                var upn = m?.Properties["UserPrincipalName"]?.Value?.ToString();
                results.Add(new GroupMember
                {
                    ObjectGuid = m?.Properties["ObjectGUID"]?.Value?.ToString() ?? "",
                    DistinguishedName = memberDn,
                    DisplayName = m?.Properties["Name"]?.Value?.ToString()
                                  ?? (sam.Length > 0 ? sam : GroupManagementService.DisplayNameFromDn(memberDn)),
                    Identity = !string.IsNullOrWhiteSpace(upn) ? upn : sam,
                    Kind = GroupMemberClassifier.KindOf(objectClass),
                    IsRemovable = GroupMemberClassifier.IsRemovable(objectClass),
                });
            }

            // lst-2: union primaryGroupID membership back in - real membership the linked
            // member attribute does not carry (Get-ADGroupMember used to include it). Primary
            // membership never crosses domains, so one query against the group's own domain
            // suffices. Fail closed: an unreadable SID or an errored query is a read error,
            // never a silently narrower list.
            var groupSidValue = withMembers.Properties["SID"]?.Value?.ToString();
            var rid = GroupManagementService.RidFromSid(groupSidValue);
            if (rid is null)
                throw new InvalidOperationException("The group's membership could not be read.");

            var seenDns = new HashSet<string>(
                results.Select(r => r.DistinguishedName), StringComparer.OrdinalIgnoreCase);
            ps.Streams.Error.Clear();
            ps.AddCommand("Get-ADObject")
              .AddParameter("LDAPFilter", $"(primaryGroupID={rid})")
              .AddParameter("Properties", new[] { "SamAccountName", "UserPrincipalName" })
              .AddParameter("Credential", credential)
              .AddParameter("ErrorAction", "Stop");
            var groupServer = GroupManagementService.ServerFromDn(groupDn);
            if (groupServer is not null)
                ps.AddParameter("Server", groupServer);
            var primaries = ps.Invoke();
            ps.Commands.Clear();
            if (ps.HadErrors)
            {
                ps.Streams.Error.Clear();
                throw new InvalidOperationException("The group's membership could not be read.");
            }

            foreach (var p in primaries)
            {
                var dn = p?.Properties["DistinguishedName"]?.Value?.ToString();
                if (string.IsNullOrWhiteSpace(dn) || !seenDns.Add(dn))
                    continue;
                var cls = p!.Properties["ObjectClass"]?.Value?.ToString();
                var psam = p.Properties["SamAccountName"]?.Value?.ToString() ?? "";
                var pupn = p.Properties["UserPrincipalName"]?.Value?.ToString();
                results.Add(new GroupMember
                {
                    ObjectGuid = p.Properties["ObjectGUID"]?.Value?.ToString() ?? "",
                    DistinguishedName = dn,
                    DisplayName = p.Properties["Name"]?.Value?.ToString()
                                  ?? (psam.Length > 0 ? psam : GroupManagementService.DisplayNameFromDn(dn)),
                    Identity = !string.IsNullOrWhiteSpace(pupn) ? pupn : psam,
                    Kind = GroupMemberClassifier.KindOf(cls),
                    // lst-2: a member cannot be removed from its primary group - neither
                    // Remove-ADGroupMember nor the member-attribute write that replaced it can
                    // do it - so never offer the affordance, whatever the class.
                    IsRemovable = false,
                });
            }

            return (IReadOnlyList<GroupMember>)results;
        }));
    }

    /// <summary>
    /// Adds or removes a single USER member on a group the signed-in caller is eligible to manage
    /// (plan task 5, section 6.5). This is the ONLY mutation in the first cut. Every safety re-check
    /// runs immediately before the write (AC5), fail-closed on any failure:
    /// <list type="number">
    /// <item>the caller identity is a genuine Windows SID (AC6, as the read paths enforce);</item>
    /// <item>the affected member is resolved USER-ONLY to exactly one immutable id (codex F7) - a
    ///   not-found or ambiguous member is refused;</item>
    /// <item>that SAME resolved member passes the protected-principal check
    ///   (<see cref="ProtectedPrincipalService.CheckAsync"/> on the one resolution, not a second
    ///   independent lookup), fail-closed when protected or the check cannot complete (Known Failure
    ///   Class #3);</item>
    /// <item>the group still exists, and the caller still holds member-write on it RIGHT NOW - the
    ///   same DACL eligibility check the list uses (<see cref="CallerCanManageMembers"/>), re-read
    ///   here so a revoked right blocks the write even though the page still lists the group;</item>
    /// <item>the change is expressed as idempotent desired-state via
    ///   <see cref="MembershipChangeReconciler.PlanWrite"/> (add-if-absent / remove-if-present), so a
    ///   retry is a safe no-op; and</item>
    /// <item>after the write, membership is READ BACK and reconciled
    ///   (<see cref="MembershipChangeReconciler.IsDesiredStateReached"/>) so a write that did not take
    ///   effect is reported as failed, never as blind success (codex F10, Known Failure Class #2).</item>
    /// </list>
    /// Writes to the same group are serialized (<see cref="_groupWriteLocks"/>). The residual TOCTOU
    /// window between the last check and the service-account write is accepted and documented (owner
    /// decision 2026-07-27); the AD write credential's least-privilege ACL/JEA rights are the backstop.
    /// Audit + notification are the caller's (page) responsibility (plan section 6.5); this method
    /// returns a <see cref="MembershipChangeResult"/> - the user-facing <see cref="PermissionResult"/>
    /// plus the facts the caller needs for the mandatory notifications that are only known here (the
    /// affected member's resolved SMTP/display from the SINGLE resolution above, and whether the group
    /// is a security group). No second directory lookup is done for notify (codex F1 anti-pattern).
    /// </summary>
    /// <param name="callerSid">The authenticated Windows principal's SID (validated as a SID, per
    /// <see cref="GetOwnedGroupsAsync"/>). The self-service owner is ALWAYS the authenticated caller.</param>
    /// <param name="groupObjectGuid">The immutable objectGUID of the target group (from a
    /// <see cref="ManageableGroup"/> the caller loaded). The write target is keyed on this id, never a
    /// display name (codex F11).</param>
    /// <param name="memberIdentity">The user-typed identity of the USER member to add/remove
    /// (UPN / email / sAMAccountName).</param>
    /// <param name="operation">Add or Remove.</param>
    /// <param name="actingUser">
    /// The authenticated principal, for the protected-principal servicer decision only. REQUIRED and
    /// not defaulted: a default would silently make every caller that forgot it unable to service -
    /// or invite an ambient lookup, which attributes a bypass to whoever is on the thread. Null
    /// refuses. This does NOT replace <paramref name="callerSid"/>: ownership and eligibility still
    /// key on the SID, so the servicer grant cannot become a second, weaker route to those checks.
    /// </param>
    /// <param name="permission">
    /// What the write needs of its operator, from the page that holds the operator: asked again, with a protected
    /// member's servicer grant, as the last thing awaited before the write. None refuses.
    /// </param>
    public virtual async Task<MembershipChangeResult> ChangeMemberAsync(
        string callerSid, string groupObjectGuid, string memberIdentity, MembershipOperation operation,
        ClaimsPrincipal? actingUser, WritePermission? permission = null)
    {
        if (string.IsNullOrWhiteSpace(callerSid))
            throw new ArgumentException("Caller SID is required.", nameof(callerSid));
        if (!IsSecurityIdentifier(callerSid))
            throw new ArgumentException(
                "Caller identity must be a Windows SID from the authenticated principal, not an alternate identity form.",
                nameof(callerSid));
        if (string.IsNullOrWhiteSpace(groupObjectGuid))
            throw new ArgumentException("Group objectGUID is required.", nameof(groupObjectGuid));
        if (string.IsNullOrWhiteSpace(memberIdentity))
            return MembershipChangeResult.From(PermissionResult.Fail("A member identity is required."));

        // Audit finding A4. The DACL re-check below must evaluate the caller's whole token, not
        // just their own SID, or a Deny carried by one of their groups is invisible. The token
        // groups come from the live principal, so a null one leaves the check unable to see
        // denies at all - refuse rather than evaluate a partial DACL, which is the permissive
        // direction.
        if (actingUser is null)
            return MembershipChangeResult.From(PermissionResult.Fail(
                "Your identity could not be read, so group permissions cannot be evaluated. Reload the page and try again."));

        if (NotTheActingUsersSid(callerSid, actingUser) is { } notTheirs)
            return notTheirs;

        var callerGroupSids = ExchangeAdminWeb.Authorization.GroupMembershipChecker.ExtractGroupClaims(actingUser);
        var denyOnlySids = ExchangeAdminWeb.Authorization.GroupMembershipChecker.ExtractDenyOnlyGroupClaims(actingUser);

        // Fetch THIS module's credential first: it is used both to resolve the affected member and to
        // perform the write, so the resolution the protection check runs on and the write target are the
        // same directory object seen through the same credential.
        var lookup = await LookupCredentialsAsync("on-prem AD self-service membership change");
        var creds = lookup.Credentials;
        if (creds is null)
            return MembershipChangeResult.From(PermissionResult.Fail(CredentialRefusal(lookup.Failure)));

        // Resolve the affected member ONCE, USER-ONLY, to an immutable principal (codex F7, F11), using
        // THIS module's credential. This single resolution feeds BOTH the protected-principal gate below
        // AND the write target (member.DistinguishedName), so the principal that clears the protection
        // check is provably the one written - no second, differently-credentialed or untrimmed lookup can
        // drift the identity between check and write. A resolution error fails closed (Known Failure
        // Class #3).
        ResolvedDirectoryPrincipal? member;
        try
        {
            member = await ThrottledAdAsync(async () => await Task.Run(
                () => ResolveUserMember(creds.Value, memberIdentity)));
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not resolve the affected member - blocking as a precaution");
            return MembershipChangeResult.From(PermissionResult.Fail("The member could not be resolved right now. Please try again shortly."));
        }
        if (member is null || string.IsNullOrWhiteSpace(member.DistinguishedName))
        {
            // D1 / nesting plan S3: on the ADD path only, one extra class-bounded probe
            // distinguishes "you typed a GROUP into a users-only control" from a genuine miss, so
            // the refusal states the scope rule instead of reading as a typo. The probe runs only
            // after a user-resolution miss, so the happy path costs nothing; a probe failure
            // degrades to the generic message rather than blocking the refusal.
            var identityIsGroup = false;
            if (operation == MembershipOperation.Add)
            {
                try
                {
                    identityIsGroup = await ThrottledAdAsync(async () => await Task.Run(
                        () => GroupWithIdentityExists(creds.Value, memberIdentity)));
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "Group probe after a member-resolution miss failed; returning the generic not-found message");
                }
            }
            return MembershipChangeResult.From(PermissionResult.Fail(
                ComposeMemberNotFoundMessage(memberIdentity, operation, identityIsGroup)));
        }

        // Protected-principal check on the SAME resolved member (not a second, independent lookup).
        // Fail-closed when protected or the check cannot complete (Known Failure Class #3). Enforced in
        // the service, not just the page, so protection cannot be bypassed by a non-page caller ("UI
        // hiding is not security").
        var protection = await CheckMemberProtectedAsync(member, actingUser);
        if (protection.Denial is not null)
            return MembershipChangeResult.From(protection.Denial);

        return await ApplyMembershipChangeAsync(callerSid, groupObjectGuid, creds.Value, member, operation, protection, actingUser, permission);
    }

    /// <summary>
    /// Single executor for every membership write (nesting plan S4): serialize per group,
    /// re-check eligibility, idempotency pre-check, the operator's authorization asked again, write,
    /// then read-back reconciliation. Both public entry points - typed ChangeMemberAsync and
    /// list-driven RemoveListedMemberAsync - feed this method, so the check-write-reconcile contract
    /// cannot diverge between them.
    /// </summary>
    private async Task<MembershipChangeResult> ApplyMembershipChangeAsync(
        string callerSid, string groupObjectGuid,
        (string username, string password, string domain) creds,
        ResolvedDirectoryPrincipal member, MembershipOperation operation, ProtectionGate protection,
        ClaimsPrincipal? actingUser, WritePermission? permission)
    {
        // Audit finding A4: the DACL re-check below evaluates the caller's whole token. The
        // principal is non-null by the time execution reaches here - ChangeMemberAsync refuses
        // without one - and an empty set would make group-carried denies invisible, which is
        // the permissive direction.
        var callerGroupSids = ExchangeAdminWeb.Authorization.GroupMembershipChecker.ExtractGroupClaims(actingUser);
        var denyOnlySids = ExchangeAdminWeb.Authorization.GroupMembershipChecker.ExtractDenyOnlyGroupClaims(actingUser);

        // Serialize per-group so two changes to the same group cannot interleave their check->write
        // cycles (plan section 6.5). Keyed on the immutable objectGUID.
        var gate = _groupWriteLocks.GetOrAdd(groupObjectGuid, _ => new SemaphoreSlim(1, 1));
        if (!await gate.WaitAsync(TimeSpan.FromMinutes(2)))
            return MembershipChangeResult.From(PermissionResult.Fail("That group is busy with another change. Please try again shortly."));

        try
        {
            // Two halves on the pool, with the group's write lock and the throttle held across them, as the admin
            // module's membership writes: the first opens the session, re-reads the group, re-checks eligibility, reads
            // the membership and builds the write; between them the operator's authorization is asked once more, as
            // the last thing awaited before the write is sent.
            return await ThrottledAdAsync(async () =>
            {
                var (ended, prepared) = await Task.Run(() => PrepareMembershipChange(
                    callerSid, groupObjectGuid, creds, member, operation, protection.ServicedNote, callerGroupSids, denyOnlySids));
                if (prepared is null)
                    return ended ?? throw new InvalidOperationException("The membership change's preparation ended with neither a result nor a write to make.");

                using (prepared.Write)
                {
                    return await SendMembershipChangeAsync(prepared, member, operation, protection, permission);
                }
            });
        }
        finally
        {
            gate.Release();
        }
    }

    private const string GroupNoLongerReadable = "That group no longer exists, or could not be read. Reload your groups and try again.";

    private const string ChangeNotConfirmed =
        "The change could not be confirmed after writing. Reload your groups to check the current membership.";

    private const string ProtectedMemberRefusal =
        "That user is a protected account and cannot be changed here. Contact the IT Support Desk.";

    /// <summary>A membership write built in full, and whether its group is a security group (the affected-user notice).</summary>
    private sealed record PreparedMembershipChange(GroupManagementService.PreparedMembershipWrite Write, bool IsSecurityGroup);

    private (MembershipChangeResult? Ended, PreparedMembershipChange? Prepared) PrepareMembershipChange(
        string callerSid, string groupObjectGuid, (string username, string password, string domain) creds,
        ResolvedDirectoryPrincipal member, MembershipOperation operation, string? combinedNote,
        IReadOnlyCollection<string> callerGroupSids, IReadOnlyCollection<string> denyOnlySids)
    {
        // The member is bound by its objectGUID in the write and the read-back, as the group is: the link written is to
        // the member checked, whatever its name is when the write lands.
        if (!Guid.TryParse(member.ObjectGuid, out var memberGuid))
            return (MembershipChangeResult.From(PermissionResult.Fail(GroupManagementService.MemberGuidUnread)), null);
        Runspace? runspace = CreateDirectoryRunspace();
        PowerShell? ps = null;
        try
        {
            runspace.Open();
            ps = PowerShell.Create();
            ps.Runspace = runspace;

            var credential = VaultCredential.ToPSCredential(creds.username, creds.password, creds.domain);
            PrepareAdRunspace(ps);

            var callerDn = ResolveCallerDn(ps, credential, callerSid);

            // Re-read the group by its immutable objectGUID (AC5): resolves nothing if the group was
            // deleted since load, and gives us the current DN for the ACL + membership operations.
            var group = ResolveGroupByGuid(ps, credential, groupObjectGuid);
            if (group is null)
                return (MembershipChangeResult.From(PermissionResult.Fail(GroupNoLongerReadable)), null);

            // The write and its read-back are bound to the group's objectGUID, which a rename or a move does not change.
            if (!Guid.TryParse(groupObjectGuid, out var groupGuid))
                return (MembershipChangeResult.From(PermissionResult.Fail(GroupManagementService.GroupGuidUnread)), null);

            // Every read after this one and the write go to one writable controller of the group's domain, which the
            // read above named: the group is read again there, and everything below is decided from that read.
            var (controller, notLocated) = GroupManagementService.LocateWritableControllerOf(
                ps, group.Properties["DistinguishedName"]?.Value?.ToString());
            if (controller is null)
                return (MembershipChangeResult.From(GroupManagementService.NoWritableControllerRefusal(notLocated)), null);
            group = ResolveGroupByGuid(ps, credential, groupObjectGuid, controller);
            if (group is null)
                return (MembershipChangeResult.From(PermissionResult.Fail(GroupNoLongerReadable)), null);
            var groupDn = group.Properties["DistinguishedName"]?.Value?.ToString() ?? "";

            // The member, read again by objectGUID, must still be where its protection check was made; the group's own
            // checks below are all made here, on this read (self-service consults no Protected Group Targets).
            // The member is read on a writable controller of its own domain: this one, or one located the same way.
            var (memberController, memberNotLocated) = GroupManagementService.MemberControllerOf(ps, controller, groupDn, member.DistinguishedName!);
            if (memberController is null)
                return (MembershipChangeResult.From(memberNotLocated!), null);
            if (GroupManagementService.ChangedSinceItsChecks(ps, credential, controller, null, groupDn, memberGuid, member.DistinguishedName!, memberController) is { } changed)
                return (MembershipChangeResult.From(changed), null);

            // Whether the target is a SECURITY group decides if the affected user is notified (AC10,
            // Constitution "Notifications" scopes affected-user notify to access changes; on-prem
            // security-group membership is the access-bearing case). Read from the re-read group.
            var isSecurityGroup = string.Equals(
                group.Properties["GroupCategory"]?.Value?.ToString(), "Security", StringComparison.OrdinalIgnoreCase);

            // Re-check eligibility RIGHT NOW (AC5): the caller's member-write right may have been
            // revoked since the page listed the group. Same fail-closed DACL check the list uses.
            // kd-88: timed and logged, as every protection check in a write path is.
            bool mayWriteMembers;
            using (DirectoryReadOperation.BeginCheck(_logger, "Self-service access check", groupDn))
                mayWriteMembers = CallerCanManageMembers(ps, credential, groupDn, callerSid, callerGroupSids, denyOnlySids, controller, groupGuid);
            if (!mayWriteMembers)
                return (MembershipChangeResult.From(PermissionResult.Fail("You are no longer permitted to manage this group's membership.")), null);

            // Protected Group Targets deliberately do NOT gate self-service (owner ruling
            // 2026-08-31, .agents/decisions.md): the eligibility check above means the
            // caller already holds write-member rights on this group in AD itself, so an
            // app-side refusal is inconvenience, not security. The admin module keeps its
            // target gate - that path acts with the app's privileged credential.

            // Idempotent desired-state (slice 5a): only write if the current membership requires it.
            // Uses the member bound once above - no second resolution. A membership that cannot be read
            // is refused with nothing written.
            var membership = GroupManagementService.ReadDirectMembership(ps, credential, groupGuid, memberGuid, controller, memberController);
            if (membership == GroupManagementService.DirectMembership.Unreadable)
                return (MembershipChangeResult.From(GroupManagementService.MembershipUnreadRefusal()), null);
            var plan = MembershipChangeReconciler.PlanWrite(operation, membership == GroupManagementService.DirectMembership.Member);
            if (plan == MembershipWriteAction.AlreadySatisfied)
            {
                // No write happened, so no affected-user notification (MembershipChanged stays false).
                return (new MembershipChangeResult(
                    PermissionResult.Ok(operation == MembershipOperation.Add
                        ? "That user is already a member of the group."
                        : "That user is not a member of the group.",
                        combinedNote),
                    member.PrimarySmtpAddress, member.DisplayName, isSecurityGroup, MembershipChanged: false), null);
            }

            // The write sets the group's forward `member` link directly (2026-09-03). The
            // Add-/Remove-ADGroupMember form made the CMDLET resolve the member, and it
            // resolves against the -Server applied below - the group's own DC - so removing
            // the cross-domain nested `Organization Management` (WINROOT) from an ANALOG
            // group failed with "Cannot find an object with identity ... under:
            // 'DC=ad,DC=analog,DC=com'". See GroupManagementService.BuildMemberAttributeWrite:
            // the attribute takes the member with no member-side resolution, and it is the same
            // attribute the read-back matches, by the same objectGUID. Built in full before the ask.
            if (operation == MembershipOperation.Add)
            {
                ps.AddCommand("Set-ADGroup")
                  .AddParameter("Identity", groupGuid.ToString())
                  .AddParameter("Add", GroupManagementService.BuildMemberAttributeWrite(memberGuid))
                  .AddParameter("Credential", credential)
                  .AddParameter("ErrorAction", "Stop");
            }
            else
            {
                ps.AddCommand("Set-ADGroup")
                  .AddParameter("Identity", groupGuid.ToString())
                  .AddParameter("Remove", GroupManagementService.BuildMemberAttributeWrite(memberGuid))
                  .AddParameter("Credential", credential)
                  .AddParameter("Confirm", false)
                  .AddParameter("ErrorAction", "Stop");
            }
            // The write acts on the GROUP object, so it goes to the controller of the group's own domain every read
            // above went to - the same rule the admin module's writes carry. The member may live in another domain;
            // that is the group's stored link, not this cmdlet's binding.
            ps.AddParameter("Server", controller);

            var prepared = new GroupManagementService.PreparedMembershipWrite(runspace, ps, credential, groupGuid, memberGuid, controller, memberController);
            runspace = null;
            ps = null;
            return (null, new PreparedMembershipChange(prepared, isSecurityGroup));
        }
        finally
        {
            ps?.Dispose();
            runspace?.Dispose();
        }
    }

    /// <summary>
    /// The membership write's last step: the permission the page states, and a protected member's servicer grant
    /// decided again from the servicer entry as it stands now, asked of the operator as they are now, as one call -
    /// and then, on the pool, the write. A refusal sends nothing. Self-service consults no Protected Group Targets
    /// (owner ruling 2026-08-31), so the protected principal the write is checked against is the member.
    /// </summary>
    private async Task<MembershipChangeResult> SendMembershipChangeAsync(
        PreparedMembershipChange prepared, ResolvedDirectoryPrincipal member, MembershipOperation operation,
        ProtectionGate protection, WritePermission? permission)
    {
        var authority = permission?.ForTarget(protection.ProtectedRules is { } rules
            ? TargetProtection.Protected(_servicers, ServicerModuleId, rules, qualifier: null,
                new WriteRefusal(ProtectedMemberRefusal, WriteRefusal.ProtectedPrincipalStep))
            : TargetProtection.NotProtected);

        var sent = await AuthorizationRecheck.SendOnPoolAsync(authority, _logger,
            operation == MembershipOperation.Add ? "a self-service membership add" : "a self-service membership removal",
            () => ConfirmMembershipChange(prepared, member, operation, authority?.ServicedNote));
        return sent.Refusal is { } refusal ? MembershipChangeResult.From(PermissionResult.Refused(refusal)) : sent.Result!;
    }

    // The write, issued on the pool by the thread that claimed it, and its read-back (slice 5a / codex F10, Known
    // Failure Class #2). The write (ErrorAction=Stop) can throw a TERMINATING error - including a timeout that fires
    // AFTER the change already committed at the DC - so whether it "succeeded" is decided ONLY by the read-back, never
    // by the presence or absence of that exception. The read-back reads the group itself first, by its objectGUID: a
    // member is believed gone only from a group that was read, and a group that could not be read leaves the change
    // not confirmed.
    private MembershipChangeResult ConfirmMembershipChange(
        PreparedMembershipChange prepared, ResolvedDirectoryPrincipal member, MembershipOperation operation, string? note)
    {
        var writeError = prepared.Write.Issue();

        var after = prepared.Write.ReadBack(_logger, "Post-write", member.DisplayName);
        if (after == GroupManagementService.DirectMembership.Unreadable)
            return MembershipChangeResult.From(GroupManagementService.NotConfirmed(ChangeNotConfirmed).WithServicedNote(note));

        if (!MembershipChangeReconciler.IsDesiredStateReached(operation, after == GroupManagementService.DirectMembership.Member))
        {
            if (writeError is not null)
                AuthorizationRecheck.Report(() => _logger.LogWarning(writeError, "Membership write threw and the read-back shows the desired state was not reached"));
            return MembershipChangeResult.From(PermissionResult.Fail(ChangeNotConfirmed).WithServicedNote(note));
        }

        // Write applied and confirmed by read-back: carry the notify metadata so the caller can
        // audit + notify (MembershipChanged true only here, where a real add/remove took effect).
        return new MembershipChangeResult(
            PermissionResult.Ok(operation == MembershipOperation.Add
                ? "The user was added to the group."
                : "The user was removed from the group.",
                note),
            member.PrimarySmtpAddress, member.DisplayName, prepared.IsSecurityGroup, MembershipChanged: true);
    }

    /// <summary>
    /// List-driven membership REMOVAL keyed on the member's IMMUTABLE objectGUID (nesting plan S4,
    /// D2) - the only path that can remove a GROUP member. A display identity (sAMAccountName/UPN)
    /// can drift or collide between the list render and the write; the GUID cannot. The member is
    /// resolved once via Get-ADObject, accepted only as objectClass user or group, run through the
    /// SAME protection gate as the typed path (with S1 in place a protected nested group is refused
    /// with the IT Support Desk message, D3), and fed to the same single executor.
    /// Typed identities keep using <see cref="ChangeMemberAsync"/>, which stays USER-only (D1).
    /// Audit and notification remain the caller's (page) responsibility, as on the typed path.
    /// <paramref name="memberDn"/> is the listed row's own distinguished name, threaded through so
    /// the resolution can bind to the member's OWN domain (2026-09-02): removing the cross-domain
    /// nested group <c>Organization Management</c> (WINROOT) from an ANALOG group failed at
    /// resolution, because a GUID lookup with no -Server asks the credential's home domain for an
    /// object whose partition does not exist there. Optional: a caller without a DN keeps today's
    /// home-domain lookup, which still BLOCKS on no match.
    /// </summary>
    /// <param name="permission">See <see cref="ChangeMemberAsync"/>: asked again as the last thing awaited before the write; none refuses.</param>
    public virtual async Task<MembershipChangeResult> RemoveListedMemberAsync(
        string callerSid, string groupObjectGuid, string memberObjectGuid, ClaimsPrincipal? actingUser,
        string? memberDn = null, WritePermission? permission = null)
    {
        if (string.IsNullOrWhiteSpace(callerSid))
            throw new ArgumentException("Caller SID is required.", nameof(callerSid));
        if (!IsSecurityIdentifier(callerSid))
            throw new ArgumentException(
                "Caller identity must be a Windows SID from the authenticated principal, not an alternate identity form.",
                nameof(callerSid));
        if (string.IsNullOrWhiteSpace(groupObjectGuid))
            throw new ArgumentException("Group objectGUID is required.", nameof(groupObjectGuid));
        if (string.IsNullOrWhiteSpace(memberObjectGuid))
            return MembershipChangeResult.From(PermissionResult.Fail("A member objectGUID is required."));

        // aud-a4b finding 2. ChangeMemberAsync refuses a null principal, and I wrote on aud-a4
        // that the principal is therefore non-null by the time the DACL re-check runs. That was
        // false for THIS entry point: it reaches the same shared writer, and an empty token set
        // makes group-carried denies invisible. The UI always passes authState.User, so this
        // closes a service-boundary gap rather than a page bypass - but the boundary is what
        // the guard is for.
        if (actingUser is null)
            return MembershipChangeResult.From(PermissionResult.Fail(
                "Your identity could not be read, so group permissions cannot be evaluated. Reload the page and try again."));

        if (NotTheActingUsersSid(callerSid, actingUser) is { } notTheirs)
            return notTheirs;

        var lookup = await LookupCredentialsAsync("on-prem AD self-service membership change");
        var creds = lookup.Credentials;
        if (creds is null)
            return MembershipChangeResult.From(PermissionResult.Fail(CredentialRefusal(lookup.Failure)));

        // Resolve the affected member ONCE by its immutable objectGUID, using THIS module's
        // credential; the single resolution feeds both the protection gate and the write target,
        // exactly as on the typed path. A resolution error fails closed (Known Failure Class #3).
        ResolvedDirectoryPrincipal? member;
        try
        {
            member = await ThrottledAdAsync(async () => await Task.Run(
                () => ResolveListedMemberByGuid(creds.Value, memberObjectGuid, memberDn)));
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not resolve the listed member - blocking as a precaution");
            return MembershipChangeResult.From(PermissionResult.Fail("The member could not be resolved right now. Please try again shortly."));
        }
        if (member is null || string.IsNullOrWhiteSpace(member.DistinguishedName))
            return MembershipChangeResult.From(PermissionResult.Fail("That member could not be found, or is not a user or group. Reload the member list and try again."));

        var protection = await CheckMemberProtectedAsync(member, actingUser);
        if (protection.Denial is not null)
            return MembershipChangeResult.From(protection.Denial);

        return await ApplyMembershipChangeAsync(callerSid, groupObjectGuid, creds.Value, member, MembershipOperation.Remove, protection, actingUser, permission);
    }

    /// <summary>
    /// Batch resolution for the paste-list bulk add (docs/GroupBulkActions-Plan.md S5, AC9):
    /// every kept line in ONE home-domain, USER-only query per chunk - the same filter shape
    /// and binding as <see cref="ResolveUserMember"/>, so a line that previews as Resolved
    /// resolves the same way when <see cref="ChangeMemberAsync"/> re-resolves it at commit -
    /// then the pure matcher assigns each line its status with groups NOT allowed (nesting plan
    /// D1: self-service never adds a group). For every line the user query missed, one batched
    /// class-bounded probe asks whether it names a GROUP, so the refusal states the scope rule
    /// instead of reading as a typo (the S3 message); a probe failure keeps the generic reason.
    /// Read-only, no eligibility check (resolution is a lookup; eligibility is re-checked inside
    /// every write). No credentials or a failing query mark EVERY line NotAttempted with the
    /// reason - never NotFound (AC7). Nothing here is trusted for the write itself.
    /// </summary>
    public async Task<IReadOnlyList<BulkIdentityList.Resolution>> ResolveBatchAsync(
        string callerSid, IReadOnlyList<BulkIdentityList.Line> kept)
    {
        if (string.IsNullOrWhiteSpace(callerSid))
            throw new ArgumentException("Caller SID is required.", nameof(callerSid));
        if (!IsSecurityIdentifier(callerSid))
            throw new ArgumentException(
                "Caller identity must be a Windows SID from the authenticated principal, not an alternate identity form.",
                nameof(callerSid));
        if (kept.Count == 0)
            return Array.Empty<BulkIdentityList.Resolution>();

        var lookup = await LookupCredentialsAsync("on-prem AD self-service bulk member resolution");
        var creds = lookup.Credentials;
        if (creds is null)
            return GroupManagementService.NotAttempted(kept, CredentialRefusal(lookup.Failure));

        IReadOnlyList<BulkIdentityList.Candidate> candidates;
        try
        {
            candidates = await ThrottledAdAsync(async () => await Task.Run(() => QueryBatchCandidates(creds.Value, kept)));
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Self-service bulk member resolution query failed - marking every line not attempted");
            return GroupManagementService.NotAttempted(kept, $"The directory lookup failed: {ex.Message}");
        }

        var matched = BulkIdentityList.Match(kept, candidates, allowGroups: false);

        var misses = matched.Where(r => r.Status == BulkIdentityList.Status.NotFound).Select(r => r.Line).ToList();
        if (misses.Count == 0)
            return matched;

        IReadOnlyList<string> groupNamed;
        try
        {
            groupNamed = await ThrottledAdAsync(async () => await Task.Run(() => ProbeGroupIdentities(creds.Value, misses)));
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Group probe after bulk resolution misses failed; keeping the generic not-found reasons");
            return matched;
        }

        var groupSet = new HashSet<string>(groupNamed, StringComparer.OrdinalIgnoreCase);
        return matched.Select(r => r.Status == BulkIdentityList.Status.NotFound && groupSet.Contains(r.Line.Text)
                ? r with { Reason = ComposeMemberNotFoundMessage(r.Line.Text, MembershipOperation.Add, identityIsGroup: true) }
                : r)
            .ToList();
    }

    /// <summary>
    /// This module's credential lookup, saying why it returned none - every path here takes its credential through it.
    /// Internal virtual as a TEST SEAM (this project exposes internals to the test assembly), like
    /// GroupManagementService.GetCredentialsAsync: without it no test can drive a path past the credential step.
    /// </summary>
    /// <remarks>
    /// aud-a2y. It was GetCredentialsAsync, serving the batch resolution only, while the other five paths asked the
    /// credential service directly; all six refused "Check the DelineaSecretId configuration" whatever the lookup's reason.
    /// Each now refuses with <see cref="CredentialRefusal"/>, from this lookup's own answer - not from a second read of
    /// the config that an edit in between could contradict. The same credential and the same log lines as before:
    /// ModuleCredentialService.GetCredentialsAsync is this lookup's credential.
    /// </remarks>
    internal virtual Task<ModuleCredentialLookup> LookupCredentialsAsync(string purpose)
        => _moduleCredentials.LookupCredentialsAsync("SelfServiceGroups", purpose);

    /// <summary>The refusal for no credential, in the words for why (aud-a2y; Group Management's shared text).</summary>
    private string CredentialRefusal(ModuleCredentialFailure failure) =>
        GroupManagementService.CredentialUnavailableRefusal("SelfServiceGroups", failure, _moduleCredentials?.SecretIdFieldName ?? "DelineaSecretId");

    /// <summary>
    /// The query half of the batch resolution: one Get-ADUser -LDAPFilter per chunk of at most
    /// BulkIdentityList.ChunkSize lines, USER-only, bound to the module credential's home
    /// domain (no -Server) exactly as <see cref="ResolveUserMember"/> is, so preview and commit
    /// agree. Projects each row to a Candidate, Name included (gba-3; a user's Name is not a
    /// matching key, but the record is shared). Throws on a query error - the caller maps it to
    /// NotAttempted. Internal virtual TEST SEAM.
    /// </summary>
    internal virtual IReadOnlyList<BulkIdentityList.Candidate> QueryBatchCandidates(
        (string username, string password, string domain) creds, IReadOnlyList<BulkIdentityList.Line> kept)
    {
        using var runspace = DirectorySessionPool.DefaultRunspace();
        runspace.Open();
        using var ps = PowerShell.Create();
        ps.Runspace = runspace;

        var credential = VaultCredential.ToPSCredential(creds.username, creds.password, creds.domain);
        PrepareAdRunspace(ps);
        var props = new[] { "Name", "DisplayName", "UserPrincipalName", "SamAccountName", "mail", "DistinguishedName", "ObjectGUID" };

        var results = new List<BulkIdentityList.Candidate>();
        foreach (var chunk in BulkIdentityList.Chunk(kept))
        {
            ps.Streams.Error.Clear();
            ps.AddCommand("Get-ADUser")
              .AddParameter("LDAPFilter", BulkIdentityList.BuildBatchFilter(chunk, allowGroups: false))
              .AddParameter("Properties", props)
              .AddParameter("Credential", credential)
              .AddParameter("ErrorAction", "Stop");
            var users = ps.Invoke();
            ps.Commands.Clear();
            if (ps.HadErrors)
            {
                // Fail closed for the whole batch: a partially answered query must not read as
                // "these lines were not found" (Known Failure Class 2).
                var first = ps.Streams.Error.FirstOrDefault()?.ToString() ?? "unknown error";
                ps.Streams.Error.Clear();
                throw new InvalidOperationException($"The directory query reported an error: {first}");
            }

            foreach (var u in users)
            {
                if (u is null)
                    continue;
                results.Add(new BulkIdentityList.Candidate(
                    DistinguishedName: u.Properties["DistinguishedName"]?.Value?.ToString(),
                    ObjectClass: u.Properties["ObjectClass"]?.Value?.ToString(),
                    Name: u.Properties["Name"]?.Value?.ToString(),
                    DisplayName: u.Properties["DisplayName"]?.Value?.ToString(),
                    UserPrincipalName: u.Properties["UserPrincipalName"]?.Value?.ToString(),
                    SamAccountName: u.Properties["SamAccountName"]?.Value?.ToString(),
                    Mail: u.Properties["mail"]?.Value?.ToString(),
                    ObjectGuid: u.Properties["ObjectGUID"]?.Value?.ToString()));
            }
        }
        return results;
    }

    /// <summary>
    /// The batched form of <see cref="GroupWithIdentityExists"/> for the lines the user query
    /// missed: one class-bounded Get-ADObject per chunk, OR-ing
    /// <see cref="AdOwnershipFilter.BuildGroupProbeFilter"/> per line, returning the line texts
    /// that name a GROUP (matched back on name, sAMAccountName or mail, ordinal-ignore-case).
    /// Shapes wording only, never the outcome. Throws on a query error - the caller keeps the
    /// generic reasons. Internal virtual TEST SEAM.
    /// </summary>
    internal virtual IReadOnlyList<string> ProbeGroupIdentities(
        (string username, string password, string domain) creds, IReadOnlyList<BulkIdentityList.Line> misses)
    {
        using var runspace = DirectorySessionPool.DefaultRunspace();
        runspace.Open();
        using var ps = PowerShell.Create();
        ps.Runspace = runspace;

        var credential = VaultCredential.ToPSCredential(creds.username, creds.password, creds.domain);
        PrepareAdRunspace(ps);

        var named = new List<string>();
        foreach (var chunk in BulkIdentityList.Chunk(misses))
        {
            var filter = "(|" + string.Concat(chunk.Select(l => AdOwnershipFilter.BuildGroupProbeFilter(l.Text))) + ")";
            ps.Streams.Error.Clear();
            ps.AddCommand("Get-ADObject")
              .AddParameter("LDAPFilter", filter)
              .AddParameter("Properties", new[] { "Name", "SamAccountName", "mail" })
              .AddParameter("Credential", credential)
              .AddParameter("ErrorAction", "Stop");
            var groups = ps.Invoke();
            ps.Commands.Clear();
            if (ps.HadErrors)
            {
                ps.Streams.Error.Clear();
                throw new InvalidOperationException("The group probe reported an error.");
            }

            foreach (var line in chunk)
            {
                var hit = groups.Any(g => g is not null && (
                    Eq(g.Properties["Name"]?.Value?.ToString(), line.Text)
                    || Eq(g.Properties["SamAccountName"]?.Value?.ToString(), line.Text)
                    || Eq(g.Properties["mail"]?.Value?.ToString(), line.Text)));
                if (hit)
                    named.Add(line.Text);
            }
        }
        return named;

        static bool Eq(string? a, string b) => !string.IsNullOrWhiteSpace(a) && string.Equals(a.Trim(), b, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Resolves a listed member by objectGUID for <see cref="RemoveListedMemberAsync"/>. Accepts
    /// objectClass user OR group only (nesting plan S4); anything else resolves null and the caller
    /// refuses. For a GROUP the UserPrincipalName is string.Empty, NEVER the group's name:
    /// MatchesIdentity skips empty candidates, while a group name in a UPN-shaped field could
    /// false-match a protected USER entry sharing the name. A group's identity flows through
    /// SamAccountName, DistinguishedName and ObjectGuid; its mail attribute rides
    /// PrimarySmtpAddress so the affected-member notification runs on the same predicate as a
    /// user's (D6 - no class check added anywhere).
    /// The lookup is routed to the member's own domain, derived from the DN the listing already
    /// carries for that row - the same rule the listing itself uses (GetGroupMembersAsync, and
    /// GroupManagementService.ServerFromDn's gmn-8 note). Without it a foreign-domain member
    /// resolved to nothing and the removal was refused with "could not be resolved right now"
    /// (dev, 2026-09-02). A row with no DN falls back to the home domain and still blocks on a
    /// miss - fail closed either way (Known Failure Class #3).
    /// </summary>
    /// <remarks>Internal virtual as a TEST SEAM, as <see cref="CreateDirectoryRunspace"/>.</remarks>
    internal virtual ResolvedDirectoryPrincipal? ResolveListedMemberByGuid(
        (string username, string password, string domain) creds, string memberObjectGuid, string? memberDn)
    {
        using var runspace = DirectorySessionPool.DefaultRunspace();
        runspace.Open();
        using var ps = PowerShell.Create();
        ps.Runspace = runspace;

        var credential = VaultCredential.ToPSCredential(creds.username, creds.password, creds.domain);
        ActiveDirectoryModuleImport.Import(ps);

        ps.AddCommand("Get-ADObject")
          .AddParameter("Identity", memberObjectGuid)
          .AddParameter("Properties", new[] { "DisplayName", "UserPrincipalName", "SamAccountName", "mail", "DistinguishedName", "ObjectGUID", "objectSid" })
          .AddParameter("Credential", credential)
          .AddParameter("ErrorAction", "Stop");
        // Bind the GUID lookup to the domain that owns the listed row, exactly as the listing
        // does; null (no DC components, or no DN in hand) omits -Server and keeps the old
        // home-domain binding rather than guessing a server.
        var server = GroupManagementService.ServerFromDn(memberDn);
        if (server is not null)
            ps.AddParameter("Server", server);
        var objects = ps.Invoke();
        ps.Commands.Clear();

        if (objects.Count != 1)
            return null;
        var o = objects[0];
        var objectClass = o.Properties["ObjectClass"]?.Value?.ToString()?.Trim().ToLowerInvariant();
        var isUser = objectClass == "user";
        var isGroup = objectClass == "group";
        if (!isUser && !isGroup)
            return null;
        var dn = o.Properties["DistinguishedName"]?.Value?.ToString();
        if (string.IsNullOrWhiteSpace(dn))
            return null;

        var displayName = o.Properties["DisplayName"]?.Value?.ToString();
        var plainName = o.Properties["Name"]?.Value?.ToString();
        return new ResolvedDirectoryPrincipal(
            Source: "SelfServiceGroupService-AD",
            DisplayName: displayName ?? plainName ?? dn,
            UserPrincipalName: isUser ? (o.Properties["UserPrincipalName"]?.Value?.ToString() ?? string.Empty) : string.Empty,
            SamAccountName: o.Properties["SamAccountName"]?.Value?.ToString(),
            PrimarySmtpAddress: o.Properties["mail"]?.Value?.ToString(),
            DistinguishedName: dn,
            ObjectGuid: o.Properties["ObjectGUID"]?.Value?.ToString(),
            EntraObjectId: null,
            ObjectSid: ProtectedPrincipalService.ObjectSidOf(o));
    }

    /// <summary>
    /// Protected-principal gate on the affected member (plan section 6.5, codex F9). Runs
    /// <see cref="ProtectedPrincipalService.CheckAsync"/> on the SAME principal already resolved for the
    /// write (not a second, independent lookup), so the account that clears this gate is provably the one
    /// written. Refuses the change when the member is protected OR when the check cannot be completed -
    /// fail-closed (Known Failure Class #3). Returns null when the member is clear to mutate, or a Fail
    /// result to abort.
    /// </summary>
    /// <summary>
    /// Outcome of the gate: a <paramref name="Denial"/> to return to the caller, or null to proceed.
    /// <paramref name="ServicedNote"/> is set only when the member was protected and an authorised
    /// servicer overrode the refusal; it must reach the page's audit call.
    /// </summary>
    /// <remarks>
    /// <paramref name="ProtectedRules"/> are the rules a protected member matched, for the write's re-check to decide its
    /// servicer grant again; null for a member that is not protected.
    /// </remarks>
    internal readonly record struct ProtectionGate(PermissionResult? Denial, string? ServicedNote, IReadOnlyList<string>? ProtectedRules = null);

    /// <remarks>
    /// Internal rather than private as a TEST SEAM (the project already exposes internals to
    /// ExchangeAdminWeb.Tests). ChangeMemberAsync fetches this module's AD credential before it
    /// reaches this gate and returns early when none is configured, so no test can drive the gate
    /// through the public method without a live directory. Exposing the decision itself is what
    /// makes the servicer path testable at all; it stays a decision with no side effects.
    /// </remarks>
    internal async Task<ProtectionGate> CheckMemberProtectedAsync(
        ResolvedDirectoryPrincipal member, ClaimsPrincipal? actingUser)
    {
        try
        {
            var check = await _protectedPrincipals.CheckAsync(member);
            if (check.CheckFailed)
                return new(PermissionResult.Fail("The protection check could not be completed. Please try again shortly."), null);

            // An authorised servicer may proceed. Protection is evaluated first and never weakened -
            // this only decides whether THIS operator may act on a member already known to be
            // protected. A null actingUser refuses, so any caller that does not supply one is safe.
            //
            // Note this module's ordinary user is a group owner, not an administrator, so the grant
            // will almost never match here; that is correct rather than pointless. An IT operator who
            // holds the grant and is also a group owner gets the same override they have elsewhere,
            // and every other self-service user keeps hitting the refusal.
            // A servicer entry that could not be read says nothing of the operator's grant: a check that could not be
            // made, refused in those words, never the protected member's refusal.
            if (check.IsProtected)
            {
                var (servicedNote, servicerUnreadable) = ProtectedPrincipalServicing.Servicing(
                    _servicers, actingUser, ServicerModuleId, check.MatchedRules);

                if (servicerUnreadable)
                    return new(PermissionResult.Refused(ProtectedPrincipalServicing.ServicerUnreadableRefusal), null);
                if (servicedNote is null)
                    return new(PermissionResult.Fail(ProtectedMemberRefusal), null);

                return new(null, servicedNote, check.MatchedRules.ToList());
            }

            return new(null, null);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Protected-principal check failed for member - blocking as a precaution");
            return new(PermissionResult.Fail("The protection check could not be completed. Please try again shortly."), null);
        }
    }

    /// <summary>
    /// Re-reads a group by its immutable objectGUID (bound -Identity, no interpolation). Returns null
    /// when the group cannot be resolved (e.g. deleted since the caller loaded it) so the caller fails
    /// closed rather than writing to a stale target.
    /// </summary>
    /// <remarks>
    /// Internal for the tests (psl-8): it is the first read after <see cref="PrepareAdRunspace"/> on the member listing and
    /// the membership change, and its HadErrors check is where an import's leftover record used to read as a vanished group.
    /// </remarks>
    internal static PSObject? ResolveGroupByGuid(PowerShell ps, PSCredential credential, string groupObjectGuid, string? server = null)
    {
        try
        {
            ps.AddCommand("Get-ADGroup")
              .AddParameter("Identity", groupObjectGuid)
              .AddParameter("Properties", GroupProperties)
              .AddParameter("Credential", credential)
              .AddParameter("ErrorAction", "Stop");
            if (server is not null)
                ps.AddParameter("Server", server);
            var found = ps.Invoke();
            ps.Commands.Clear();
            if (ps.HadErrors)
            {
                ps.Streams.Error.Clear();
                return null;
            }
            return found.FirstOrDefault();
        }
        catch
        {
            ps.Commands.Clear();
            ps.Streams.Error.Clear();
            return null;
        }
    }

    /// <summary>
    /// Resolves the affected member USER-ONLY (codex F7) to exactly one immutable principal via an
    /// injection-safe, RFC 4515-escaped -LDAPFilter (codex F11,
    /// <see cref="AdOwnershipFilter.BuildUserByIdentityFilter"/>) using THIS module's credential. The
    /// SINGLE resolution both the protected-principal gate and the write consume: returning the whole
    /// <see cref="ResolvedDirectoryPrincipal"/> (identifiers + DN) means the account checked for
    /// protection is provably the account written. Returns null unless EXACTLY one user matches - a
    /// not-found or ambiguous identity is refused so the write never targets the wrong or an unintended
    /// principal. Runs in its own runspace so it can execute before the write-phase runspace is built.
    /// </summary>
    /// <remarks>Internal virtual as a TEST SEAM, as <see cref="CreateDirectoryRunspace"/>.</remarks>
    internal virtual ResolvedDirectoryPrincipal? ResolveUserMember(
        (string username, string password, string domain) creds, string memberIdentity)
    {
        using var runspace = DirectorySessionPool.DefaultRunspace();
        runspace.Open();
        using var ps = PowerShell.Create();
        ps.Runspace = runspace;

        var credential = VaultCredential.ToPSCredential(creds.username, creds.password, creds.domain);
        ActiveDirectoryModuleImport.Import(ps);

        var filter = AdOwnershipFilter.BuildUserByIdentityFilter(memberIdentity.Trim());
        ps.AddCommand("Get-ADUser")
          .AddParameter("LDAPFilter", filter)
          .AddParameter("Properties", new[] { "DisplayName", "UserPrincipalName", "SamAccountName", "mail", "DistinguishedName", "ObjectGUID", "objectSid" })
          .AddParameter("Credential", credential)
          .AddParameter("ErrorAction", "Stop");
        var users = ps.Invoke();
        ps.Commands.Clear();

        if (users.Count != 1)
            return null;
        var u = users[0];
        var dn = u.Properties["DistinguishedName"]?.Value?.ToString();
        if (string.IsNullOrWhiteSpace(dn))
            return null;

        return new ResolvedDirectoryPrincipal(
            Source: "SelfServiceGroupService-AD",
            DisplayName: u.Properties["DisplayName"]?.Value?.ToString() ?? memberIdentity,
            UserPrincipalName: u.Properties["UserPrincipalName"]?.Value?.ToString() ?? memberIdentity,
            SamAccountName: u.Properties["SamAccountName"]?.Value?.ToString(),
            PrimarySmtpAddress: u.Properties["mail"]?.Value?.ToString(),
            DistinguishedName: dn,
            ObjectGuid: u.Properties["ObjectGUID"]?.Value?.ToString(),
            EntraObjectId: null,
            ObjectSid: ProtectedPrincipalService.ObjectSidOf(u));
    }

    /// <summary>
    /// Message selection for a member-resolution miss (nesting plan S3). D1 (owner, 2026-08-11):
    /// self-service NEVER adds a group - a typed group gets a refusal that names the scope rule
    /// and directs to the IT Support Desk; everything else keeps the existing not-found message.
    /// The group probe result is only consulted on the ADD path; removal keeps the generic miss.
    /// Extracted static so the selection is unit-testable without a directory.
    /// </summary>
    internal static string ComposeMemberNotFoundMessage(
        string memberIdentity, MembershipOperation operation, bool identityIsGroup)
    {
        if (operation == MembershipOperation.Add && identityIsGroup)
            return $"'{memberIdentity}' is a group. Only users can be added here - to nest a group " +
                   "inside this group, open an IT Support Desk ticket.";
        return $"'{memberIdentity}' did not match exactly one user. Check the identity and try again.";
    }

    /// <summary>
    /// Class-bounded existence probe behind the S3 refusal message: does the typed identity name an
    /// AD GROUP? Read-only, runs in its own runspace under this module's credential, and is only
    /// reached after a user resolution returned no match. Errors return false - the probe shapes
    /// the refusal's wording, never the authorization outcome.
    /// </summary>
    private static bool GroupWithIdentityExists(
        (string username, string password, string domain) creds, string memberIdentity)
    {
        using var runspace = DirectorySessionPool.DefaultRunspace();
        runspace.Open();
        using var ps = PowerShell.Create();
        ps.Runspace = runspace;

        return GroupWithIdentityExists(ps, VaultCredential.ToPSCredential(creds.username, creds.password, creds.domain), memberIdentity);
    }

    /// <summary>
    /// The probe's sequence on a caller-supplied PowerShell (psl-8) - internal as a TEST SEAM, psl-2's shape, so it runs
    /// against local stand-in functions without a directory; the overload above owns the runspace.
    /// </summary>
    /// <remarks>
    /// The import goes through ActiveDirectoryModuleImport. It cleared only the commands, so a record the import wrote past
    /// -ErrorAction Stop stayed in the stream and the probe's own HadErrors check took it: no group answered, and a typed
    /// group was refused as a typo instead of by the scope rule.
    /// </remarks>
    internal static bool GroupWithIdentityExists(PowerShell ps, PSCredential credential, string memberIdentity)
    {
        ActiveDirectoryModuleImport.Import(ps);

        ps.AddCommand("Get-ADObject")
          .AddParameter("LDAPFilter", AdOwnershipFilter.BuildGroupProbeFilter(memberIdentity.Trim()))
          .AddParameter("Credential", credential)
          .AddParameter("ErrorAction", "Stop");
        var result = ps.Invoke();
        ps.Commands.Clear();
        if (ps.HadErrors)
        {
            ps.Streams.Error.Clear();
            return false;
        }
        return result.Count > 0;
    }

    /// <summary>
    /// Imports the ActiveDirectory module into the runspace. Every AD read/write in this service binds
    /// THIS module's credential explicitly via -Credential (Spec credential isolation), so no
    /// credentialed provider drive is needed. (An earlier version mounted a credentialed "SsgAd" AD
    /// drive for Get-Acl reads; that read returned an empty DACL here and was replaced by
    /// Get-ADGroup -Properties nTSecurityDescriptor - see <see cref="CallerCanManageMembers"/>.)
    /// </summary>
    /// <remarks>
    /// psl-8. Through ActiveDirectoryModuleImport, so the import's error is the one it throws and it leaves nothing in the
    /// stream. It cleared only the commands, and four of its callers check HadErrors at their first read after it: the
    /// member listing and the membership change at the group's re-read (a leftover record read as "That group no longer
    /// exists"), the owned-groups list and the single-group search at the first group's DACL check (that group excluded).
    /// Internal for the tests.
    /// </remarks>
    internal static void PrepareAdRunspace(PowerShell ps) => ActiveDirectoryModuleImport.Import(ps);

    /// <summary>
    /// The session the owned-groups list and the single-group search open (psl-10).
    /// </summary>
    /// <remarks>
    /// Internal virtual as a TEST SEAM, GroupManagementService's and EmergencyDisableService's shape: a test hands back a
    /// session whose Import-Module and directory cmdlets are local functions, so the two paths run for real with no
    /// directory. Production builds exactly the session both built inline. The other paths still build theirs.
    /// </remarks>
    internal virtual Runspace CreateDirectoryRunspace()
    {
        return DirectorySessionPool.DefaultRunspace();
    }

    /// <summary>
    /// Resolves the caller ONCE to their DN via the immutable SID (bound -Identity, no interpolation).
    /// This resolved DN is the sole ownership key used downstream (codex F11). Throws when the caller
    /// cannot be resolved, so the surface shows a clear error rather than an empty result.
    /// </summary>
    /// <remarks>
    /// psl-10. The read leaves nothing in the stream for the reads after it: it cleared only its commands, so a record it
    /// wrote past -ErrorAction Stop stayed, and the first group's <see cref="CallerCanManageMembers"/> check - true while any
    /// record remains (psl-2) - took it for that group's DACL read: the group was left out of the owned-groups list, and the
    /// single-group search answered that it was not found. The read is judged by what it returns, as before. Its two callers
    /// read the groups straight after it, and that read clears too, so the caller read's own clear is what keeps any later
    /// check - not only that one - from taking its record. Internal for the tests.
    /// </remarks>
    internal static string ResolveCallerDn(PowerShell ps, PSCredential credential, string callerSid)
    {
        ps.AddCommand("Get-ADUser")
          .AddParameter("Identity", callerSid)
          .AddParameter("Credential", credential)
          .AddParameter("ErrorAction", "Stop");
        Collection<PSObject> callerResults;
        try
        {
            callerResults = ps.Invoke();
        }
        finally
        {
            ps.Commands.Clear();
            ps.Streams.Error.Clear();
        }

        var callerDn = callerResults.FirstOrDefault()?.Properties["DistinguishedName"]?.Value?.ToString();
        if (string.IsNullOrWhiteSpace(callerDn))
            throw new InvalidOperationException("Could not resolve the signed-in user in Active Directory.");
        return callerDn;
    }

    /// <summary>
    /// The group read of the owned-groups list and the single-group search: Get-ADGroup by a bound -LDAPFilter, with the
    /// properties both project, its failure the one it throws (psl-10).
    /// </summary>
    /// <remarks>
    /// Clears the commands and the error stream after itself, as <see cref="ResolveCallerDn"/> does and for the same
    /// reason: a record the read left past -ErrorAction Stop was taken by the first group's DACL check. The groups are the
    /// ones it returned.
    /// </remarks>
    private static Collection<PSObject> ReadGroups(PowerShell ps, PSCredential credential, string ldapFilter)
    {
        ps.AddCommand("Get-ADGroup")
          .AddParameter("LDAPFilter", ldapFilter)
          .AddParameter("Properties", GroupProperties)
          .AddParameter("Credential", credential)
          .AddParameter("ErrorAction", "Stop");
        try
        {
            return ps.Invoke();
        }
        finally
        {
            ps.Commands.Clear();
            ps.Streams.Error.Clear();
        }
    }

    /// <summary>
    /// Projects a Get-ADGroup result into a normalized <see cref="ManageableGroup"/>, resolving the
    /// other owners' display names (caller excluded). <paramref name="canManageMembers"/> is set by
    /// the caller only after the DACL eligibility check has passed.
    /// </summary>
    private static ManageableGroup ProjectGroup(
        PowerShell ps,
        PSCredential credential,
        PSObject group,
        string callerDn,
        Dictionary<string, string> ownerDisplayCache,
        bool canManageMembers)
    {
        var category = group.Properties["GroupCategory"]?.Value?.ToString() ?? "";
        var scope = group.Properties["GroupScope"]?.Value?.ToString() ?? "";
        var groupType = category == "Security" ? $"Security ({scope})" : $"Distribution ({scope})";

        var otherOwners = new List<string>();
        foreach (var ownerDn in CollectOwnerDns(group)
                     .Where(dn => !string.Equals(dn, callerDn, StringComparison.OrdinalIgnoreCase))
                     .Distinct(StringComparer.OrdinalIgnoreCase))
        {
            otherOwners.Add(ResolveOwnerDisplay(ps, credential, ownerDn, ownerDisplayCache));
        }

        return new ManageableGroup
        {
            ObjectGuid = group.Properties["ObjectGUID"]?.Value?.ToString() ?? "",
            DistinguishedName = group.Properties["DistinguishedName"]?.Value?.ToString() ?? "",
            Name = group.Properties["Name"]?.Value?.ToString() ?? "",
            SamAccountName = group.Properties["SamAccountName"]?.Value?.ToString() ?? "",
            Description = group.Properties["Description"]?.Value?.ToString(),
            GroupType = groupType,
            OtherOwners = otherOwners,
            CanManageMembers = canManageMembers,
        };
    }

    /// <summary>
    /// List-time eligibility check (task 2, plan section 6.3): reads the group's DACL and returns true
    /// ONLY when the caller's own SID holds an Allow member-write ACE (WriteProperty-on-<c>member</c>,
    /// GenericWrite, or GenericAll) that no Deny member-write ACE for the same SID revokes. Classification
    /// is delegated to the pure, unit-tested <see cref="GroupMembershipAce"/>, keyed on rights BITS (never
    /// the ObjectType name) so a Self-Membership ACE - which shares the <c>member</c> schema GUID - never
    /// counts.
    ///
    /// The DACL is read via <c>Get-ADGroup -Properties nTSecurityDescriptor</c> and its
    /// <c>GetAccessRules</c>. An earlier version read <c>Get-Acl AD:\&lt;DN&gt;</c> through a credentialed
    /// provider drive; live validation on 2026-07-28 showed that path returns an EMPTY <c>.Access</c>
    /// collection in this runspace (0 ACEs, blank Owner) while the same group's DACL enumerates 298 rules
    /// via nTSecurityDescriptor - so every group was fail-closed excluded and the page always showed "no
    /// groups". The nTSecurityDescriptor read returns the real DACL under the same module credential.
    ///
    /// Fail-closed (Known Failure Class #3): an unreadable DACL, or any error, returns false so the
    /// group is EXCLUDED rather than shown as manageable. The per-ACE projection runs in PowerShell so
    /// this type takes no dependency on System.DirectoryServices ACL types; C# sees only primitives.
    /// </summary>
    private bool CallerCanManageMembers(
        PowerShell ps, PSCredential credential, string groupDn, string callerSid,
        IReadOnlyCollection<string> callerGroupSids,
        IReadOnlyCollection<string> denyOnlySids,
        string? server = null,
        Guid? groupGuid = null)
    {
        if (string.IsNullOrWhiteSpace(groupDn))
            return false;
        // A write's check reads the descriptor of the group it writes - by the objectGUID the write names - not of
        // whichever object holds the group's name now.
        var readIdentity = groupGuid is { } id ? id.ToString() : groupDn;

        Collection<PSObject> aces;
        try
        {
            // Read the DACL via Get-ADGroup -Properties nTSecurityDescriptor (bound -Identity, no
            // interpolation) and project each access rule to primitives (Allow/Deny, rights int,
            // ObjectType GUID, trustee SID) so no ACL type crosses back into C#. GetAccessRules with
            // targetType=SecurityIdentifier yields the trustee SID directly, so no per-ACE Translate()
            // round-trip is needed. This replaces the Get-Acl AD:\ drive read that returned an empty
            // .Access here (see summary). A write's check names the controller its write goes to.
            ps.AddScript(
                "param($identity, $cred, $server) " +
                "$read = @{ Identity = $identity;Properties = 'nTSecurityDescriptor'; Credential = $cred; ErrorAction = 'Stop' }; " +
                "if ($server) { $read.Server = $server }; " +
                "$g = Get-ADGroup @read; " +
                "$rules = $g.nTSecurityDescriptor.GetAccessRules($true, $true, [System.Security.Principal.SecurityIdentifier]); " +
                "foreach ($ace in $rules) { " +
                "  [pscustomobject]@{ " +
                "    Type = $ace.AccessControlType.ToString(); " +
                "    Rights = [int]$ace.ActiveDirectoryRights; " +
                "    ObjectType = $ace.ObjectType.ToString(); " +
                "    Sid = $ace.IdentityReference.Value; " +
                // aud-a4b finding 3: without these, an INHERIT_ONLY ace - which applies only to
                // child objects and never to this group - was read as an effective grant.
                "    IsInherited = [bool]$ace.IsInherited; " +
                "    InheritOnly = ([int]$ace.PropagationFlags -band 2) -eq 2 " +
                "  } " +
                "}")
              .AddArgument(readIdentity)
              .AddArgument(credential)
              .AddArgument(server);
            DirectoryReadOperation.CountRead(); // kd-88: the timing line's count
            aces = ps.Invoke();
        }
        catch
        {
            ps.Commands.Clear();
            // psl-5: GetOwnedGroupsAsync reuses this PowerShell for the next group, and HadErrors
            // below is true while ANY record remains, so a kept record hid that next group too.
            ps.Streams.Error.Clear();
            return false;
        }
        finally
        {
            ps.Commands.Clear();
        }

        if (ps.HadErrors)
        {
            ps.Streams.Error.Clear();
            return false;
        }

        // Project to primitives, then let the pure evaluator decide. Audit finding A4 lived in
        // the loop that used to be here: it matched each ACE against the caller's OWN SID only,
        // so a Deny carried by one of their groups was invisible. The decision moved into
        // GroupMembershipAce.GrantsMemberWrite because this method needs a domain controller
        // and therefore was never unit-tested.
        //
        // Anything that is neither Allow nor Deny is dropped here rather than guessed at.
        var entries = new List<GroupMembershipAce.Entry>(aces.Count);
        foreach (var ace in aces)
        {
            var type = ace.Properties["Type"]?.Value?.ToString();
            var isDeny = string.Equals(type, "Deny", StringComparison.OrdinalIgnoreCase);
            if (!isDeny && !string.Equals(type, "Allow", StringComparison.OrdinalIgnoreCase))
                continue;

            var objectTypeRaw = ace.Properties["ObjectType"]?.Value?.ToString();
            entries.Add(new GroupMembershipAce.Entry(
                ace.Properties["Sid"]?.Value?.ToString(),
                isDeny,
                ace.Properties["Rights"]?.Value is int r ? r : 0,
                Guid.TryParse(objectTypeRaw, out var g) ? g : Guid.Empty,
                // Absent or unreadable flags are treated as "applies, not inherited" - the
                // shape that gets EVALUATED rather than skipped, so a projection fault cannot
                // quietly drop a Deny.
                ace.Properties["IsInherited"]?.Value is bool inh && inh,
                ace.Properties["InheritOnly"]?.Value is bool io && io));
        }

        // aud-a4b finding 7. The token is the web server's view of the caller and need not carry
        // the domain-local groups of THIS group's domain, so a Deny one of them carries could be
        // skipped while an individual Allow granted. Any Deny the token cannot decide - and only
        // when one could change the answer - is settled from the directory, in the group's own
        // domain, under this module's credential; failure refuses.
        return ResourceDomainDenies.CallerMayWriteMembers(
            entries, callerSid, callerGroupSids, denyOnlySids, groupDn,
            new PowerShellProtectedGroupDirectory(ps, credential), _logger);
    }

    /// <summary>
    /// Gathers the owner DNs from a group's managedBy (single) and msExchCoManagedByLink (multi-valued)
    /// attributes. Both are DN-valued directory links.
    /// </summary>
    private static List<string> CollectOwnerDns(PSObject group)
    {
        var dns = new List<string>();

        var managedBy = group.Properties["managedBy"]?.Value?.ToString();
        if (!string.IsNullOrWhiteSpace(managedBy))
            dns.Add(managedBy);

        var coManaged = group.Properties["msExchCoManagedByLink"]?.Value;
        if (coManaged is string single)
        {
            if (!string.IsNullOrWhiteSpace(single))
                dns.Add(single);
        }
        else if (coManaged is System.Collections.IEnumerable many)
        {
            foreach (var o in many)
            {
                var s = o?.ToString();
                if (!string.IsNullOrWhiteSpace(s))
                    dns.Add(s);
            }
        }

        return dns;
    }

    /// <summary>
    /// Resolves an owner DN to a display name (falling back to Name, then the raw DN), caching the
    /// result. A failed lookup for one owner never fails the whole load - the DN is shown instead.
    /// </summary>
    private static string ResolveOwnerDisplay(
        PowerShell ps, PSCredential credential, string ownerDn, Dictionary<string, string> cache)
    {
        if (cache.TryGetValue(ownerDn, out var cached))
            return cached;

        ps.AddCommand("Get-ADObject")
          .AddParameter("Identity", ownerDn)
          .AddParameter("Properties", new[] { "displayName" })
          .AddParameter("Credential", credential)
          .AddParameter("ErrorAction", "SilentlyContinue");
        var resolved = ps.Invoke();
        ps.Commands.Clear();

        var first = resolved.FirstOrDefault();
        var display = first?.Properties["displayName"]?.Value?.ToString()
                      ?? first?.Properties["Name"]?.Value?.ToString()
                      ?? ownerDn;

        cache[ownerDn] = display;
        return display;
    }

    /// <summary>
    /// True only when the value is a Windows SID in STRING form (e.g. "S-1-5-21-...-1105"). Uses the
    /// framework SID parser so no other -Identity form (DN, GUID, sAMAccountName) passes, AND rejects
    /// SDDL 2-letter aliases: <c>new SecurityIdentifier("BA")</c> succeeds and resolves to
    /// BUILTIN\Administrators, so parse-success alone is NOT sufficient - the alias would then reach
    /// <c>Get-ADUser -Identity</c> as a DIFFERENT principal than the authenticated caller (codex
    /// slice-2 finding). The value must round-trip to the canonical SID string it parsed to; an alias
    /// ("BA" -> "S-1-5-32-544") does not, a genuine SID string does. Pure and static so it is
    /// unit-testable without AD.
    /// </summary>
    internal static bool IsSecurityIdentifier(string value)
    {
        if (string.IsNullOrWhiteSpace(value))
            return false;
        try
        {
            var sid = new System.Security.Principal.SecurityIdentifier(value);
            // Reject SDDL aliases (BA, DA, SY, WD, ...) and any padded form: only the exact canonical
            // SID string is accepted, since that same string is what reaches Get-ADUser -Identity.
            return string.Equals(sid.Value, value, StringComparison.OrdinalIgnoreCase);
        }
        catch (ArgumentException)
        {
            return false;
        }
    }

    /// <summary>
    /// The account SID of <paramref name="principal"/> - its one primary SID claim - when it is a usable account SID;
    /// otherwise null. A membership write's caller SID is this SID of the principal the click's check read, so the
    /// caller's own SID and the group SIDs its eligibility is decided on come from one account.
    /// </summary>
    internal static string? WriterSidOf(ClaimsPrincipal? principal)
    {
        if (principal is null)
            return null;
        try
        {
            var sid = ExchangeAdminWeb.Authorization.OperatorAccessCheck.AccountSidOf(principal);
            return ExchangeAdminWeb.Authorization.OperatorAccessCheck.IsAccountSid(sid) ? sid : null;
        }
        catch (Exception)
        {
            return null;
        }
    }

    // A write's eligibility is decided on one account: its own SID and its groups. A caller SID that is not the acting
    // principal's own would mix one account's SID with another's groups, so it is refused before anything is read.
    private MembershipChangeResult? NotTheActingUsersSid(string callerSid, ClaimsPrincipal actingUser)
    {
        if (WriterSidOf(actingUser) is { } own && string.Equals(own, callerSid, StringComparison.OrdinalIgnoreCase))
            return null;

        _logger.LogWarning("Self-service membership change refused: the caller SID is not the acting principal's own");
        return MembershipChangeResult.From(PermissionResult.Fail("You are no longer permitted to manage this group's membership."));
    }

    private async Task<T> ThrottledAdAsync<T>(Func<Task<T>> operation)
    {
        if (!await _adThrottle.WaitAsync(TimeSpan.FromMinutes(2)))
            throw new InvalidOperationException("Self-service group service is busy. Please try again shortly.");
        try { return await operation(); }
        finally { _adThrottle.Release(); }
    }
}
