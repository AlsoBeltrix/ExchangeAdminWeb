using System.Management.Automation;
using System.Management.Automation.Runspaces;
using System.Security.Claims;
using ExchangeAdminWeb.Models;

namespace ExchangeAdminWeb.Services;

public class GroupManagementService
{
    private readonly ModuleCredentialService _moduleCredentials;
    private readonly ProtectedPrincipalService _protectedPrincipals;
    private readonly ProtectedPrincipalServicerService _servicers;

    /// <summary>Module id for the servicer grant. Must match the catalog descriptor.</summary>
    private const string ServicerModuleId = "GroupManagement";
    private readonly ILogger<GroupManagementService> _logger;
    private static readonly SemaphoreSlim _adThrottle = new(2, 2);

    public GroupManagementService(
        ModuleCredentialService moduleCredentials,
        ProtectedPrincipalService protectedPrincipals,
        ProtectedPrincipalServicerService servicers,
        ILogger<GroupManagementService> logger)
    {
        _moduleCredentials = moduleCredentials;
        _protectedPrincipals = protectedPrincipals;
        _servicers = servicers;
        _logger = logger;
    }

    /// <summary>
    /// In-service protected-principal gate, enforced immediately before the AD write
    /// regardless of caller or identity format. The Blazor page also checks, but
    /// "UI hiding is not security" (Constitution): a protected member supplied by
    /// sAMAccountName or DOMAIN\user (no '@') bypassed the page's '@'-gated check, and
    /// any non-page caller bypassed protection entirely. Fails closed when resolution
    /// is Unavailable or Ambiguous, mirroring ADAttributeEditorService.SaveAsync.
    /// Returns null when the member is clear to mutate, or a Fail result to abort.
    ///
    /// Resolution falls back to Exchange, which closes a real bypass here: protected rows are
    /// stored as primary SMTP addresses, so a protected member supplied by a secondary alias
    /// resolved NotFound and was allowed straight through. Exchange returns the canonical address,
    /// which then resolves in AD and matches. A cloud-only member cannot reach an on-prem group in
    /// any case - AddMemberAsync's own Get-ADUser lookup rejects it before the write.
    /// </summary>
    /// <summary>
    /// Outcome of the gate: a <paramref name="Denial"/> to return to the caller, or null to
    /// proceed. <paramref name="ServicedNote"/> is set only when the member was protected and
    /// an authorised servicer overrode the refusal; it must reach the page's audit call.
    /// </summary>
    /// <remarks>
    /// <paramref name="ProtectedRules"/> are the rules a protected member matched, for the write's re-check to decide its
    /// servicer grant again; null for a member that is not protected.
    /// </remarks>
    private readonly record struct ProtectionGate(PermissionResult? Denial, string? ServicedNote, IReadOnlyList<string>? ProtectedRules = null);

    private const string ProtectedMemberRefusal = "This member is a protected principal. Operation not permitted.";

    private const string ProtectedResolvedMemberRefusal = ProtectedMemberRefusal + " Contact the IT Support Desk.";

    private const string ProtectedTargetRefusal =
        "This group is a protected principal and its membership cannot be changed. Operation not permitted.";

    /// <summary>
    /// The gate's answer for a protected member: the note when the operator may service it, a check that could not be
    /// made when the servicer entry could not be read, otherwise <paramref name="refusal"/>.
    /// </summary>
    private ProtectionGate ServicedMember(ClaimsPrincipal? actingUser, IReadOnlyList<string> rules, string refusal)
    {
        var (servicedNote, servicerUnreadable) = ProtectedPrincipalServicing.Servicing(_servicers, actingUser, ServicerModuleId, rules);
        if (servicerUnreadable)
            return new(PermissionResult.Refused(ProtectedPrincipalServicing.ServicerUnreadableRefusal), null);
        return servicedNote is null ? new(PermissionResult.Fail(refusal), null) : new(null, servicedNote, rules);
    }

    private async Task<ProtectionGate> CheckProtectedAsync(string member, ClaimsPrincipal? actingUser)
    {
        if (string.IsNullOrWhiteSpace(member))
            return new(null, null);

        try
        {
            // kd-88: one protected-principal check for the resolution and the read of its rules - one credential fetch, one
            // timing line - where each fetched the directory-read credential for itself.
            using var protectionCheck = _protectedPrincipals.BeginCheck(member);
            var (resolved, status) = await _protectedPrincipals.ResolveWithExchangeFallbackAsync(member);
            if (status is ProtectedPrincipalService.ResolutionStatus.Unavailable
                       or ProtectedPrincipalService.ResolutionStatus.Ambiguous)
            {
                return new(PermissionResult.Fail(status == ProtectedPrincipalService.ResolutionStatus.Ambiguous
                    ? "Identity is ambiguous - matches multiple AD users."
                    : "Protection check unavailable. Cannot verify if this member is protected."), null);
            }

            if (resolved != null)
            {
                var check = await _protectedPrincipals.CheckAsync(resolved);
                if (check.CheckFailed)
                    return new(PermissionResult.Fail($"Protection check failed: {check.Reason}"), null);

                // An authorised servicer may proceed. Protection is evaluated first and never
                // weakened - this only decides whether THIS operator may act on a member already
                // known to be protected. A null actingUser refuses, so any caller that does not
                // supply one is safe.
                if (check.IsProtected)
                    return ServicedMember(actingUser, check.MatchedRules, ProtectedMemberRefusal);
            }

            return new(null, null);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Protected principal check failed for member {Member} - blocking as precaution", member);
            return new(PermissionResult.Fail($"Protection check error: {ex.Message}"), null);
        }
    }

    public virtual async Task<List<GroupInfo>> SearchGroupsAsync(string searchTerm)
    {
        // The refusal names why there is no credential, from the lookup's own answer: no secret ID, an ID Delinea
        // returned nothing for, or a module configuration that could not be read.
        var lookup = await LookupCredentialsAsync("on-prem AD group search");
        var creds = lookup.Credentials;
        if (creds is null)
            throw new InvalidOperationException(CredentialUnavailableRefusal("GroupManagement", lookup.Failure, _moduleCredentials?.SecretIdFieldName ?? "DelineaSecretId"));

        return await ThrottledAdAsync(async () => await Task.Run(() =>
        {
            var results = new List<GroupInfo>();
            using var runspace = CreateDirectoryRunspace();
            runspace.Open();
            using var ps = PowerShell.Create();
            ps.Runspace = runspace;

            ActiveDirectoryModuleImport.Import(ps);

            var credential = VaultCredential.ToPSCredential(creds.Value.username, creds.Value.password, creds.Value.domain);
            // The term is a value in an LDAP filter, escaped: it is matched as typed, and a * in it is
            // a character, not a wildcard.
            var escaped = ProtectedPrincipalService.EscapeLdapFilter(searchTerm);

            // Search the whole forest via the global catalog, never just the credential's home
            // domain: without -Server the same filter silently returns one domain's groups and
            // a bare "Domain Admins" row is ambiguous on its face. Null
            // catalog falls back to the local domain - a degraded search beats a broken one.
            var catalog = ResolveSearchGlobalCatalog(ps, credential);

            ps.AddCommand("Get-ADGroup")
              .AddParameter("LDAPFilter", $"(|(name=*{escaped}*)(sAMAccountName=*{escaped}*)(mail=*{escaped}*))")
              .AddParameter("Properties", new[] { "Mail", "GroupCategory", "GroupScope", "SamAccountName", "Description", "ManagedBy" })
              .AddParameter("Credential", credential)
              // Fetch wider than we display so ranking sees more than the shown set -
              // guarantees an exact match is fetched even when many groups share the
              // substring. RankGroups then promotes it to the top; the page shows 100.
              .AddParameter("ResultSetSize", 200)
              .AddParameter("ErrorAction", "Stop");
            // The StartsWith guard is load-bearing, not padding: a failed host lookup once
            // yielded the string ":3268", which Get-ADGroup ACCEPTS and then quietly serves
            // from the local domain (see ADDirectorySearchService.ResolveGlobalCatalog).
            if (catalog is not null && !catalog.StartsWith(':'))
                ps.AddParameter("Server", catalog);
            var groups = ps.Invoke();
            ps.Commands.Clear();

            foreach (var group in groups)
            {
                var category = group.Properties["GroupCategory"]?.Value?.ToString() ?? "";
                var scope = group.Properties["GroupScope"]?.Value?.ToString() ?? "";
                var groupType = category == "Security" ? $"Security ({scope})" : $"Distribution ({scope})";

                var dn = group.Properties["DistinguishedName"]?.Value?.ToString() ?? "";
                results.Add(new GroupInfo
                {
                    Name = group.Properties["Name"]?.Value?.ToString() ?? "",
                    Email = group.Properties["Mail"]?.Value?.ToString() ?? "",
                    Identity = dn,
                    SamAccountName = group.Properties["SamAccountName"]?.Value?.ToString() ?? "",
                    GroupType = groupType,
                    Backend = "OnPremAD",
                    // A forest-wide search returns groups from several domains; derived from the
                    // DN because it is already present - no extra round-trip per row.
                    Domain = ADDirectorySearchService.DnsDomainFromDn(dn),
                    ManagedBy = group.Properties["ManagedBy"]?.Value?.ToString() ?? ""
                });
            }

            return RankGroups(results, searchTerm.Trim()).Take(100).ToList();
        }));
    }

    // Forest global-catalog endpoint, "host:3268", for the group search. SUCCESS is cached for
    // the process (static: this service is scoped per circuit and the forest's catalog does not
    // vary per operator); a FAILURE is never cached, so the next search retries instead of
    // silently pinning search to local-domain-only forever. The asymmetry is load-bearing -
    // ADDirectorySearchService.ResolveGlobalCatalog documents the incident that earned it.
    private static string? _searchGlobalCatalog;

    private string? ResolveSearchGlobalCatalog(PowerShell ps, PSCredential credential)
    {
        if (_searchGlobalCatalog is not null)
            return _searchGlobalCatalog;

        try
        {
            // AddScript with an in-script projection, not AddCommand + property access:
            // reading forest.Properties["GlobalCatalogs"] off the PSObject yields an empty
            // value in a fresh runspace (measured in ADDirectorySearchService).
            ps.AddScript("param($c) (Get-ADForest -Credential $c -ErrorAction Stop).GlobalCatalogs | Select-Object -First 1")
              .AddArgument(credential);
            var gcHost = ps.Invoke().FirstOrDefault(o => o is not null)?.ToString();
            ps.Commands.Clear();

            if (!string.IsNullOrWhiteSpace(gcHost))
            {
                _searchGlobalCatalog = $"{gcHost}:3268";
                return _searchGlobalCatalog;
            }

            _logger.LogWarning("Forest returned no global catalog; group search covers only the local domain");
        }
        catch (Exception ex)
        {
            ps.Commands.Clear();
            _logger.LogWarning(ex, "Could not resolve a global catalog; group search covers only the local domain");
        }

        return null;
    }

    /// <summary>
    /// Orders search results so the most relevant groups surface first, exact match always
    /// at the top. Pure and deterministic so it is unit-testable (the live AD query in
    /// SearchGroupsAsync is not). Tiers (case-insensitive), exact first:
    ///   1. exact match on Name or SamAccountName
    ///   2. Name or SamAccountName starts with the term
    ///   3. remaining (substring) matches
    /// Within a tier, alphabetical by Name (ordinal-ignore-case). A blank term returns the
    /// input ordered by Name.
    /// </summary>
    internal static List<GroupInfo> RankGroups(IEnumerable<GroupInfo> results, string term)
    {
        var list = results ?? Enumerable.Empty<GroupInfo>();

        if (string.IsNullOrWhiteSpace(term))
            return list.OrderBy(g => g.Name, StringComparer.OrdinalIgnoreCase).ToList();

        static int Tier(GroupInfo g, string term)
        {
            bool ExactOn(string? v) => string.Equals(v, term, StringComparison.OrdinalIgnoreCase);
            bool StartsOn(string? v) => !string.IsNullOrEmpty(v) && v.StartsWith(term, StringComparison.OrdinalIgnoreCase);

            if (ExactOn(g.Name) || ExactOn(g.SamAccountName)) return 0;
            if (StartsOn(g.Name) || StartsOn(g.SamAccountName)) return 1;
            return 2;
        }

        return list
            .OrderBy(g => Tier(g, term))
            .ThenBy(g => g.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    /// <summary>
    /// Query-time protection answer for a group the operator is about to open (owner ruling
    /// 2026-08-31: protection fires at first query, not at the write). Resolves the target
    /// into the same full snapshot the write paths gate on, then asks the shared gate.
    /// Fail-closed throughout: no credentials, no resolution, or an errored check all DENY.
    /// DenialMessage null with IsProtected true is the servicer case - viewing and writing
    /// stay available, each write carrying the serviced note.
    /// </summary>
    /// <summary>
    /// Resolves a group's <c>managedBy</c> manager to something that can be emailed.
    /// </summary>
    /// <remarks>
    /// Audit finding A25. Security-group membership changes notified administrators only.
    /// The owner ruling of 2026-10-19 is that the group's MANAGER gets a summary - not the
    /// members, which is "just noise" - so the manager has to be found and turned into an
    /// address.
    ///
    /// Returns null for every way of not having one: no managedBy, a DN that no longer
    /// resolves, a manager object with no mail attribute, or a directory read that fails.
    /// The caller records which, because "this group has no manager" and "the lookup broke"
    /// are different facts and neither may be allowed to look like a sent notification.
    ///
    /// Only <c>managedBy</c> is consulted. Exchange groups can also carry
    /// <c>msExchCoManagedByLink</c> co-owners (see Services/SelfServiceGroups), and the
    /// ruling says manager, singular - widening it is a decision, not an inference.
    /// </remarks>
    public async Task<GroupManagerContact?> GetGroupManagerAsync(GroupInfo group)
    {
        if (group is null || string.IsNullOrWhiteSpace(group.ManagedBy))
            return null;

        var creds = await GetCredentialsAsync("on-prem AD group manager lookup");
        if (creds is null)
            return null;

        var managedBy = group.ManagedBy;

        return await ThrottledAdAsync(async () => await Task.Run(() =>
        {
            try
            {
                using var runspace = CreateDirectoryRunspace();
                runspace.Open();
                using var ps = PowerShell.Create();
                ps.Runspace = runspace;

                ActiveDirectoryModuleImport.Import(ps);

                var credential = VaultCredential.ToPSCredential(creds.Value.username, creds.Value.password, creds.Value.domain);

                // -Identity with the DN, not a filter: the DN is already unambiguous and
                // crosses domains without needing the global catalog.
                ps.AddCommand("Get-ADObject")
                  .AddParameter("Identity", managedBy)
                  .AddParameter("Properties", new[] { "mail", "displayName", "objectClass" })
                  .AddParameter("Credential", credential)
                  .AddParameter("ErrorAction", "Stop");

                // Review of A25: Get-ADObject binds to the credential's own domain unless
                // told otherwise, which is why every other lookup in this service routes by
                // DN. A forest search returns groups from several domains, so an unrouted
                // manager lookup resolved to null for any group outside the home domain -
                // and that null is indistinguishable from "no manager".
                var managerServer = ServerFromDn(managedBy);
                if (managerServer is not null)
                    ps.AddParameter("Server", managerServer);

                var found = ps.Invoke().FirstOrDefault();
                ps.Commands.Clear();

                if (found is null)
                    return null;

                // Review of A25, and the most important line here. managedBy can name a
                // mail-enabled GROUP - including the managed group itself. Mailing that
                // address delivers to every member, which is precisely what the owner
                // refused ("do not email every user in the group"). An unexpected object
                // class is therefore no recipient at all, not a best effort.
                // kd-92. The class as Get-ADObject reports it: a string, the object's most
                // specific class (this file reads it so in ResolveMemberForWrite). Read as a
                // list it came apart into its characters, "u,s,e,r", so no manager matched and
                // none was ever notified. SelfGrantDirectory's one rule reads the string, or the
                // multi-valued attribute's last value, so a computer ("user" among its classes)
                // is still not a user.
                var objectClass = SelfGrantDirectory.ObjectClassOf(found.Properties["objectClass"]?.Value);
                if (!string.Equals(objectClass, "user", StringComparison.OrdinalIgnoreCase))
                {
                    _logger.LogWarning(
                        "managedBy {Dn} on group {Group} is not a user (objectClass: {Class}); refusing to notify it.",
                        managedBy, group.Name, objectClass ?? "none reported");
                    return null;
                }

                var mail = found.Properties["mail"]?.Value?.ToString();
                if (string.IsNullOrWhiteSpace(mail))
                    return null;

                var display = found.Properties["displayName"]?.Value?.ToString();

                return new GroupManagerContact(
                    managedBy,
                    string.IsNullOrWhiteSpace(display) ? managedBy : display,
                    mail.Trim());
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Could not resolve managedBy {Dn} for group {Group}", managedBy, group.Name);
                return null;
            }
        }));
    }

    public virtual async Task<TargetProtectionCheck> CheckTargetProtectionAsync(
        string groupIdentity, string? samAccountName, ClaimsPrincipal? actingUser)
    {
        var creds = await GetCredentialsAsync("on-prem AD protected-target check");
        if (creds is null)
            return new(true, "The protection check could not be completed (AD credentials unavailable).", null);

        ResolvedMember resolvedGroup;
        try
        {
            resolvedGroup = await ThrottledAdAsync(async () => await Task.Run(
                () => ResolveGroupForWrite(creds.Value, samAccountName, groupIdentity)));
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not resolve group {Group} for the protection check - blocking as a precaution", groupIdentity);
            return new(true, "The group could not be resolved right now. Please try again shortly.", null);
        }
        if (resolvedGroup.Error is not null)
            return new(true, resolvedGroup.Error, null);

        var gate = await ProtectedPrincipalServicing.ForWriteTargetAsync(
            _protectedPrincipals, _servicers, resolvedGroup.Principal!, actingUser, ServicerModuleId);
        if (!gate.Allowed)
            return new(true, gate.FailReason
                ?? "This group is a protected principal and its membership cannot be changed. Operation not permitted.", null);
        return new(gate.ServicedNote is not null, null, gate.ServicedNote);
    }

    /// <param name="groupObjectGuid">A batch's group, bound once (<see cref="BindGroupAsync"/>): the list read after the
    /// batch is that group's, read by its objectGUID in the domain <paramref name="groupIdentity"/> names. Null reads by
    /// <paramref name="groupIdentity"/> as before.</param>
    public virtual async Task<GroupMemberList> GetMembersAsync(string groupIdentity, ClaimsPrincipal? actingUser, string? samAccountName = null, Guid? groupObjectGuid = null)
    {
        var creds = await GetCredentialsAsync("on-prem AD group membership lookup");
        if (creds is null)
            return new GroupMemberList { GroupName = groupIdentity, Error = "AD credentials unavailable." };

        return await ThrottledAdAsync(async () => await Task.Run(async () => // rev-b3: the target gate awaits its OU read
        {
            var result = new GroupMemberList { GroupName = groupIdentity };
            using var runspace = CreateDirectoryRunspace();
            runspace.Open();
            using var ps = PowerShell.Create();
            ps.Runspace = runspace;

            ActiveDirectoryModuleImport.Import(ps);

            var credential = VaultCredential.ToPSCredential(creds.Value.username, creds.Value.password, creds.Value.domain);
            // fsr-1: a DN identity (the search row) is used as-is - the name resolver is
            // local-domain-bound and would return the local namesake for a foreign group.
            var resolvedDn = ServerFromDn(groupIdentity) is not null
                ? groupIdentity
                : ResolveAdGroupIdentity(ps, samAccountName, groupIdentity, credential);

            // The member list comes from the group's own linked attribute, NOT Get-ADGroupMember:
            // that cmdlet makes ADWS resolve every member server-side and faults the WHOLE read
            // ("An operations error occurred", GetADGroupMemberFault) when a member belongs to
            // another domain in the forest and cannot be chased under this credential - one
            // WINROOT group nested in an ANALOG group broke the entire listing (dev, 2026-08-28).
            // Comms10k already reads membership this way, for the same cmdlet's 5000-object cap.
            // lst-3: clear whatever ResolveAdGroupIdentity's SilentlyContinue probes left in the
            // shared error stream, so HadErrors below reports THIS read only.
            ps.Streams.Error.Clear();
            ps.AddCommand("Get-ADGroup")
              .AddParameter("Identity", groupObjectGuid is { } bound ? bound.ToString() : resolvedDn)
              .AddParameter("Properties", new[] { "member", "mail", "objectSid" })
              .AddParameter("Credential", credential)
              .AddParameter("ErrorAction", "Stop");
            // fsr-1: the group object lives in its own domain's partition - route the read
            // there, exactly as the primary-group read below already does.
            var memberReadServer = ServerFromDn(resolvedDn);
            if (memberReadServer is not null)
                ps.AddParameter("Server", memberReadServer);
            var groupWithMembers = ps.Invoke().FirstOrDefault(o => o is not null);
            ps.Commands.Clear();
            // lst-3: an errored membership read must never present as an empty or truncated
            // list (Known Failure Class #2) - mirror the self-service twin's rejection.
            if (ps.HadErrors || groupWithMembers is null)
            {
                ps.Streams.Error.Clear();
                result.Error = "The group's membership could not be read.";
                return result;
            }
            // A bound group is wherever it is now: everything below goes by the name it was read with.
            if (groupObjectGuid is not null
                && groupWithMembers.Properties["DistinguishedName"]?.Value?.ToString() is { Length: > 0 } boundDn)
                resolvedDn = boundDn;

            // Query-time protection (owner ruling 2026-08-31): a protected target group reveals
            // its members only to an authorised servicer for this module - the operator learns
            // at first query, never after composing a write. Same full-snapshot shape as the
            // write paths (pgwt-2: a bare DN is not enough to ASK whether it is protected), fed
            // from the group object this read already fetched. The write-path gates stay - this
            // is an additional fence, not a replacement.
            var targetSnapshot = new ResolvedDirectoryPrincipal(
                Source: "GroupManagementService-AD",
                DisplayName: groupWithMembers.Properties["Name"]?.Value?.ToString() ?? resolvedDn,
                UserPrincipalName: string.Empty,
                SamAccountName: groupWithMembers.Properties["SamAccountName"]?.Value?.ToString(),
                PrimarySmtpAddress: groupWithMembers.Properties["mail"]?.Value?.ToString(),
                DistinguishedName: resolvedDn,
                ObjectGuid: groupWithMembers.Properties["ObjectGUID"]?.Value?.ToString(),
                EntraObjectId: null,
                ObjectSid: ProtectedPrincipalService.ObjectSidOf(groupWithMembers));
            var targetGate = await ProtectedPrincipalServicing.ForWriteTargetAsync(
                _protectedPrincipals, _servicers, targetSnapshot, actingUser, ServicerModuleId);
            if (!targetGate.Allowed)
            {
                result.Error = targetGate.FailReason
                    ?? "This group is a protected principal and its membership cannot be viewed here. Operation not permitted.";
                return result;
            }

            foreach (var memberDn in MemberDnsOf(groupWithMembers))
            {
                // One class-agnostic lookup per member, routed to the member's own domain
                // (gmn-8) - a foreign-domain member's partition does not exist on the local DCs.
                // Class, immutable id and details all come from this read; nesting plan S5a's
                // intent (the list reports what a member IS) is preserved with a new source.
                PSObject? detail = null;
                try
                {
                    ps.AddCommand("Get-ADObject")
                      .AddParameter("Identity", memberDn)
                      .AddParameter("Properties", new[] { "mail", "DisplayName" })
                      .AddParameter("Credential", credential)
                      .AddParameter("ErrorAction", "SilentlyContinue");
                    var server = ServerFromDn(memberDn);
                    if (server is not null)
                        ps.AddParameter("Server", server);
                    detail = ps.Invoke().FirstOrDefault(o => o is not null);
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

                // A member that cannot be resolved still appears - named from its DN, kind
                // "Other", with no immutable id so nothing can act on it. Omitting it would
                // present a partial list as complete (Known Failure Class #2).
                var objectClass = detail?.Properties["ObjectClass"]?.Value?.ToString();
                var kind = SelfServiceGroups.GroupMemberClassifier.KindOf(objectClass);

                result.Members.Add(new GroupMemberInfo
                {
                    DisplayName = detail?.Properties["DisplayName"]?.Value?.ToString()
                        ?? detail?.Properties["Name"]?.Value?.ToString()
                        ?? DisplayNameFromDn(memberDn),
                    Email = detail?.Properties["mail"]?.Value?.ToString() ?? "",
                    RecipientType = kind == "User" ? "ADUser" : kind,
                    MemberKind = kind,
                    ObjectGuid = detail?.Properties["ObjectGUID"]?.Value?.ToString() ?? "",
                    DistinguishedName = memberDn
                });
            }

            // lst-2: the linked member attribute does NOT carry primaryGroupID membership,
            // which the replaced Get-ADGroupMember included. Primary membership never crosses
            // domains, so ONE query against the group's own domain restores it. Fail closed
            // throughout: an unreadable SID or an errored primary query is a read error, never
            // a silently narrower list - the silent omission IS the finding.
            var groupSid = groupWithMembers.Properties["SID"]?.Value?.ToString();
            var rid = RidFromSid(groupSid);
            if (rid is null)
            {
                result.Members.Clear();
                result.Error = "The group's membership could not be read.";
                return result;
            }

            var seenDns = new HashSet<string>(
                result.Members.Select(x => x.DistinguishedName), StringComparer.OrdinalIgnoreCase);
            ps.Streams.Error.Clear();
            ps.AddCommand("Get-ADObject")
              .AddParameter("LDAPFilter", $"(primaryGroupID={rid})")
              .AddParameter("Properties", new[] { "mail", "DisplayName" })
              .AddParameter("Credential", credential)
              .AddParameter("ErrorAction", "Stop");
            var groupServer = ServerFromDn(resolvedDn);
            if (groupServer is not null)
                ps.AddParameter("Server", groupServer);
            System.Collections.ObjectModel.Collection<PSObject> primaries;
            try
            {
                primaries = ps.Invoke();
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Primary-group membership read failed for {Group}", groupIdentity);
                result.Members.Clear();
                result.Error = "The group's membership could not be read.";
                return result;
            }
            finally
            {
                ps.Commands.Clear();
            }
            if (ps.HadErrors)
            {
                ps.Streams.Error.Clear();
                result.Members.Clear();
                result.Error = "The group's membership could not be read.";
                return result;
            }

            foreach (var p in primaries)
            {
                var dn = p?.Properties["DistinguishedName"]?.Value?.ToString();
                if (string.IsNullOrWhiteSpace(dn) || !seenDns.Add(dn))
                    continue;
                var cls = p!.Properties["ObjectClass"]?.Value?.ToString();
                var k = SelfServiceGroups.GroupMemberClassifier.KindOf(cls);
                result.Members.Add(new GroupMemberInfo
                {
                    DisplayName = p.Properties["DisplayName"]?.Value?.ToString()
                        ?? p.Properties["Name"]?.Value?.ToString()
                        ?? DisplayNameFromDn(dn),
                    Email = p.Properties["mail"]?.Value?.ToString() ?? "",
                    RecipientType = k == "User" ? "ADUser" : k,
                    MemberKind = k,
                    ObjectGuid = p.Properties["ObjectGUID"]?.Value?.ToString() ?? "",
                    DistinguishedName = dn,
                    // A member cannot be removed from its PRIMARY group - not by
                    // Remove-ADGroupMember and not by the member-attribute write that replaced
                    // it (the link is not on the group's member attribute at all); the page
                    // disables Remove so the affordance is not an always-failing button.
                    IsPrimaryMember = true
                });
            }

            return result;
        }));
    }

    /// <param name="actingUser">
    /// REQUIRED and not defaulted: the servicer decision needs a real principal, and a default
    /// would silently make every caller that forgot it unable to service - or invite an ambient
    /// lookup, which attributes a bypass to whoever is on the thread. Null refuses.
    /// </param>
    /// <param name="memberDn">Resolved DN of a picker selection, when one was made (nesting plan
    /// gmn-3): group search is forest-wide, so two domains can hold same-named groups and only
    /// the DN distinguishes them. Typed input passes null and goes through the exact class-aware
    /// resolver with its exactly-one refusal.</param>
    /// <param name="permission">
    /// What the write needs of its operator, from the page that holds the operator: asked again, with the member's and
    /// the group's servicer grants, as the last thing awaited before the write. None refuses.
    /// </param>
    /// <param name="groupObjectGuid">The group's objectGUID a batch bound once, before its first row
    /// (<see cref="BindGroupAsync"/>): the group is resolved by it, never again by its name, so every row writes the same
    /// group. Null for a single change, which resolves the group as it always has.</param>
    /// <param name="memberObjectGuid">The objectGUID a batch's preview showed for this member, beside
    /// <paramref name="memberDn"/>, the name it had then. The member is resolved by it, and the row is refused - nothing
    /// written - when no object has it any more or the object that has it is no longer at that name: the account
    /// written is the account the administrator saw. Null for a single add.</param>
    public virtual async Task<PermissionResult> AddMemberAsync(string groupIdentity, string member, ClaimsPrincipal? actingUser, string? samAccountName = null, string? memberDn = null, WritePermission? permission = null, Guid? groupObjectGuid = null, string? memberObjectGuid = null)
    {
        // A previewed member whose objectGUID or name was not read cannot be confirmed as the account previewed.
        if (memberObjectGuid is not null && (string.IsNullOrWhiteSpace(memberObjectGuid) || string.IsNullOrWhiteSpace(memberDn)))
            return RefusedBeforeWrite(PreviewedMemberUnread, ChangedSinceCheckedStep);

        // kd-88: the add's two protection gates - the typed identity's below, the resolved principal's after it - are one
        // protected-principal check: one directory-read credential fetch, one timing line.
        using var directoryCheck = _protectedPrincipals.BeginCheck(member);

        // Pre-gate on the typed identity, exactly as before: for USER members this closes the
        // secondary-alias bypass via the Exchange fallback (pinned by tests). A GROUP identity
        // resolves NotFound here and passes through - the class-aware gate on the RESOLVED
        // principal below is what catches it (gmn-1).
        var gate = await CheckProtectedAsync(member, actingUser);
        if (gate.Denial is not null)
            return gate.Denial;

        var creds = await GetCredentialsAsync("on-prem AD group membership add");
        if (creds is null)
            return PermissionResult.Fail("AD credentials unavailable.");

        // Resolve the member ONCE, class-agnostically (nesting plan S5b): user OR group, by the
        // picker's DN when one is held, else by the typed identity through a bound, escaped LDAP
        // filter with an exactly-one refusal. This single resolution feeds BOTH the protection
        // gate and the write target, so the object that clears the gate is provably the object
        // written. A member that cannot be resolved is REFUSED, never dropped through (gmn-1).
        ResolvedMember resolvedMember;
        try
        {
            resolvedMember = await ThrottledAdAsync(async () => await Task.Run(
                () => ResolveMemberForWrite(creds.Value, member, memberDn, memberObjectGuid)));
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not resolve member {Member} for group add - blocking as a precaution", member);
            return PermissionResult.Fail("The member could not be resolved right now. Please try again shortly.");
        }
        // A previewed member is the object with the previewed objectGUID, still at the previewed name; anything else - no
        // object with that objectGUID, or one that has moved or been renamed since - is not the account the administrator saw.
        if (memberObjectGuid is not null && !IsThePreviewedMember(resolvedMember, memberObjectGuid, memberDn))
            return RefusedBeforeWrite(ChangedSinceChecked("member", PreviewAgain), ChangedSinceCheckedStep);
        if (resolvedMember.Error is not null)
            return PermissionResult.Fail(resolvedMember.Error);

        // The AUTHORITATIVE gate runs on the RESOLVED principal, unconditionally (gmn-1,
        // gmn-6): the string pre-gate cannot see a group at all, and misses a USER whose label
        // (a display name, a stale identity) resolves NotFound while the DN/GUID resolves the
        // real - possibly protected - object. Whatever resolution produced is what gets gated,
        // and what gets written.
        var resolvedGate = await CheckResolvedMemberAsync(resolvedMember.Principal!, actingUser);
        if (resolvedGate.Denial is not null)
            return resolvedGate.Denial;
        var typedGate = gate;
        gate = resolvedGate;

        // pgwt T2: resolve the TARGET GROUP once into a full snapshot and gate it BEFORE any
        // write - the group being written into was never protection-checked at all, which is
        // the plan's reason to exist. The snapshot's DN is what the write uses below, so the
        // object cleared is provably the object written. Refusals fail closed (AC5); an
        // authorised ProtectedServicer:GroupManagement operator proceeds with the note in the
        // audit (AC3).
        ResolvedMember resolvedGroup;
        try
        {
            resolvedGroup = await ThrottledAdAsync(async () => await Task.Run(
                () => groupObjectGuid is { } bound
                    ? ResolveBoundGroupForWrite(creds.Value, bound, groupIdentity)
                    : ResolveGroupForWrite(creds.Value, samAccountName, groupIdentity)));
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not resolve group {Group} for member add - blocking as a precaution", groupIdentity);
            return PermissionResult.Fail("The group could not be resolved right now. Please try again shortly.");
        }
        if (resolvedGroup.Error is not null)
            return PermissionResult.Fail(resolvedGroup.Error);

        var targetGate = await ProtectedPrincipalServicing.ForWriteTargetAsync(
            _protectedPrincipals, _servicers, resolvedGroup.Principal!, actingUser, ServicerModuleId);
        if (targetGate.ServicerUnreadable)
            return PermissionResult.Refused(ProtectedPrincipalServicing.ServicerUnreadableRefusal);
        if (!targetGate.Allowed)
            return PermissionResult.Fail(targetGate.FailReason ?? ProtectedTargetRefusal);
        var combinedNote = CombineNotes(gate.ServicedNote, targetGate.ServicedNote);

        // Two halves on the pool, with the throttle held across them, as the AD Attribute Editor's save: the first opens
        // the session, reads the membership, makes the nesting checks and builds the write; between them the operator's
        // authorization is asked once more, as the last thing awaited before the write is sent.
        return await ThrottledAdAsync(async () =>
        {
            var (ended, prepared) = await Task.Run(() =>
                PrepareAdd(creds.Value, resolvedGroup.Principal!, resolvedMember, member, groupIdentity, combinedNote));
            if (prepared is null)
                return ended ?? throw new InvalidOperationException("The add's preparation ended with neither a result nor a write to make.");

            using (prepared)
            {
                return await SendMembershipWriteAsync(prepared, permission, typedGate, gate, targetGate, "a group membership add",
                    noteNow => ConfirmAdd(prepared, member, groupIdentity, noteNow));
            }
        });
    }

    private (PermissionResult? Ended, PreparedMembershipWrite? Prepared) PrepareAdd(
        (string username, string password, string domain) creds, ResolvedDirectoryPrincipal group, ResolvedMember resolvedMember,
        string member, string groupIdentity, string? combinedNote)
    {
        // The write and its read-back are bound to the group's objectGUID and the member's, which a rename or a move does
        // not change.
        if (!Guid.TryParse(group.ObjectGuid, out var groupGuid))
            return (PermissionResult.Fail(GroupGuidUnread).WithServicedNote(combinedNote), null);
        if (!Guid.TryParse(resolvedMember.Principal!.ObjectGuid, out var candidateGuid))
            return (PermissionResult.Fail(MemberGuidUnread).WithServicedNote(combinedNote), null);

        Runspace? runspace = CreateDirectoryRunspace();
        PowerShell? ps = null;
        try
        {
            runspace.Open();
            ps = PowerShell.Create();
            ps.Runspace = runspace;

            ActiveDirectoryModuleImport.Import(ps);

            var credential = VaultCredential.ToPSCredential(creds.username, creds.password, creds.domain);
            // pgwt T2: the DN comes from the SAME snapshot the target gate cleared.
            var resolvedGroupDn = group.DistinguishedName!;
            var candidateDn = resolvedMember.Principal!.DistinguishedName!;

            // Every read of this operation and its write go to one writable controller of the group's domain.
            var (controller, notLocated) = LocateWritableControllerOf(ps, resolvedGroupDn);
            if (controller is null)
                return (NoWritableControllerRefusal(notLocated).WithServicedNote(combinedNote), null);

            // The member is read on a writable controller of its own domain: this one, or one located the same way.
            var (memberController, memberNotLocated) = MemberControllerOf(ps, controller, resolvedGroupDn, candidateDn);
            if (memberController is null)
                return (memberNotLocated!.WithServicedNote(combinedNote), null);

            // The group and the member, read again by objectGUID, must still be where their checks were made.
            if (ChangedSinceItsChecks(ps, credential, controller, groupGuid, resolvedGroupDn, candidateGuid, candidateDn, memberController) is { } changed)
                return (changed.WithServicedNote(combinedNote), null);

            // Idempotent desired-state (AC11b): an add whose member is already present succeeds
            // as a no-op - and is therefore never misreported as a cycle by the guard below.
            var present = ReadDirectMembership(ps, credential, groupGuid, candidateGuid, controller, memberController);
            if (present == DirectMembership.Unreadable)
                return (MembershipUnreadRefusal().WithServicedNote(combinedNote), null);
            if (present == DirectMembership.Member)
                return (PermissionResult.NoChange($"{member} is already a member of {groupIdentity} (on-premises).", combinedNote), null);

            if (resolvedMember.IsGroup)
            {
                // Nesting guards live HERE, immediately before the write, never in the page
                // (gmn-2; GroupManagementService.cs:36-38 records the page-only shape this
                // module already shipped and had bypassed). TARGET = the group being edited,
                // CANDIDATE = the group being added.
                if (IsSelfNest(resolvedGroupDn, candidateDn))
                    return (RefusedBeforeWrite("Refused: a group cannot be nested inside itself.", SelfNestingStep).WithServicedNote(combinedNote), null);

                // Cycle: refuse when TARGET already sits inside CANDIDATE (directly or
                // transitively) - adding CANDIDATE under TARGET would then close a loop. The
                // subject of the query is TARGET and the group searched is CANDIDATE; the
                // mirror question ("is CANDIDATE inside TARGET?") is the benign
                // already-a-member case handled above, never a cycle (gmn-2). TARGET is named by its objectGUID;
                // CANDIDATE by the name it has now, read by its objectGUID on its own domain's controller immediately
                // before the probe. A candidate that cannot be read is refused: the probe cannot be asked.
                var candidateNow = ReadDnByGuid(ps, credential, candidateGuid, memberController);
                if (candidateNow is null)
                    return (PermissionResult.Fail(CandidateUnreadForCycle).WithServicedNote(combinedNote), null);
                ps.AddCommand("Get-ADGroup")
                  .AddParameter("LDAPFilter", BuildCycleProbeFilter(groupGuid, candidateNow))
                  .AddParameter("Credential", credential)
                  .AddParameter("ErrorAction", "Stop")
                  .AddParameter("Server", controller);
                var cycle = ps.Invoke();
                ps.Commands.Clear();
                if (ps.HadErrors)
                {
                    // Fail closed: an unanswerable cycle question is not a "no" (gmn-2).
                    ps.Streams.Error.Clear();
                    return (PermissionResult.Fail("The nesting check could not be completed. Please try again shortly.").WithServicedNote(combinedNote), null);
                }
                // The probe named the candidate by the name it had when read: one renamed, or whose name another took,
                // before the probe answered was not the one asked about.
                if (!SameName(ReadDnByGuid(ps, credential, candidateGuid, memberController), candidateNow))
                    return (PermissionResult.Fail(CandidateUnreadForCycle).WithServicedNote(combinedNote), null);
                if (cycle.Count > 0)
                    return (PermissionResult.Fail($"Refused: '{member}' already contains this group (directly or through nesting), so adding it would create a membership cycle.").WithServicedNote(combinedNote), null);
            }

            // The write, built in full before the ask. AD's own refusals (group scope rules across domains, etc.) surface
            // verbatim through the read-back failure rather than being pre-empted by a local rule that would drift from
            // AD's (AC12). The group's forward member link is written DIRECTLY (2026-09-03): the Add-ADGroupMember form made
            // the cmdlet resolve the member against this same -Server, which cannot see a member from another forest
            // domain - see BuildMemberAttributeWrite. The member is named by its objectGUID, so the link written is to the
            // member checked, whatever its name is when the write lands.
            ps.AddCommand("Set-ADGroup")
              .AddParameter("Identity", groupGuid.ToString())
              .AddParameter("Add", BuildMemberAttributeWrite(candidateGuid))
              .AddParameter("Credential", credential)
              .AddParameter("ErrorAction", "Stop")
              .AddParameter("Server", controller);

            var prepared = new PreparedMembershipWrite(runspace, ps, credential, groupGuid, candidateGuid, controller, memberController);
            runspace = null;
            ps = null;
            return (null, prepared);
        }
        finally
        {
            ps?.Dispose();
            runspace?.Dispose();
        }
    }

    // The add, issued on the pool by the thread that claimed it, and its read-back. Success is decided ONLY by the
    // membership reflecting the change, never by the absence of an exception (Known Failure Class #2).
    private PermissionResult ConfirmAdd(PreparedMembershipWrite prepared, string member, string groupIdentity, Func<string?> noteNow)
    {
        var writeError = prepared.Issue();
        var note = noteNow();

        var after = prepared.ReadBack(_logger, "Post-add", member);
        if (after == DirectMembership.Unreadable)
            return NotConfirmed(ChangeNotConfirmed).WithServicedNote(note);
        if (after != DirectMembership.Member)
        {
            // pgwt-7: every post-override failure carries the note - see WithServicedNote.
            return (writeError is not null
                ? PermissionResult.Fail($"Add failed: {writeError.Message}")
                : PermissionResult.Fail("The add did not take effect. Reload the member list and try again."))
                .WithServicedNote(note);
        }
        if (writeError is not null)
            return ConfirmedDespiteWriteError($"{member} is confirmed a member of {groupIdentity} (on-premises)", writeError, note);
        return PermissionResult.Ok($"{member} added to {groupIdentity} (on-premises).", note);
    }

    /// <summary>
    /// A membership write that reported an error while its read-back shows the membership as asked: the state is confirmed,
    /// but not that this operation made it - another administrator may have made the same change meanwhile, and the write
    /// was refused for that. Said as both, with the write's error in <see cref="PermissionResult.Detail"/> for the record,
    /// and not counted as a change (no change notice is sent for it).
    /// </summary>
    private static PermissionResult ConfirmedDespiteWriteError(string confirmed, Exception writeError, string? note) => new()
    {
        Success = true,
        Changed = false,
        Message = $"{confirmed}, but this operation's write reported an error: {writeError.Message}",
        Detail = writeError.Message,
        ServicedNote = note,
    };

    private const string ChangeNotConfirmed =
        "The change could not be confirmed after writing. Reload the member list to check the current membership.";

    /// <summary>What a not-confirmed membership change names as unconfirmed (<see cref="PermissionResult.UnconfirmedRights"/>).</summary>
    internal const string MembershipChange = "Membership";

    /// <summary>
    /// A membership write that was sent and whose read-back could not be made: whether it took is not known, so it is
    /// neither done nor failed (<see cref="PermissionResult.Unconfirmed"/>) - shown "Not confirmed", audited Undetermined,
    /// mailed as an outcome not known. Both group modules.
    /// </summary>
    internal static PermissionResult NotConfirmed(string message) =>
        new() { Success = false, Message = message, UnconfirmedRights = [MembershipChange] };

    internal const string GroupGuidUnread =
        "The group's objectGUID could not be read, so the change cannot be bound to it. Nothing was written.";

    internal const string MemberGuidUnread =
        "The member's objectGUID could not be read, so the change cannot be bound to it. Nothing was written.";

    /// <summary>
    /// One writable controller of the domain <paramref name="distinguishedName"/> names, located on <paramref name="ps"/>
    /// (<see cref="DomainControllerLocator.LocateWritable"/>), or null with the reason. Every read of one membership
    /// operation and its write name it, so each is answered by the controller that took the others. Both group modules.
    /// </summary>
    internal static (string? Controller, string? NotLocated) LocateWritableControllerOf(PowerShell ps, string? distinguishedName)
    {
        var domain = ServerFromDn(distinguishedName);
        return domain is null
            ? (null, "its distinguished name names no domain")
            : DomainControllerLocator.LocateWritable(ps, domain);
    }

    /// <summary>The refusal of a membership operation for which no writable controller of the group's domain was located.</summary>
    internal static string NoWritableController(string? notLocated) =>
        $"No writable domain controller of the group's domain could be located ({notLocated}): the membership was not read and nothing was written.";

    /// <summary>The step a membership operation is refused at when no writable controller was located: nothing was sent.</summary>
    internal const string ControllerLocationStep = "DomainControllerLocation";

    /// <summary>The step a membership operation is refused at when its group or member is not where it was checked.</summary>
    internal const string ChangedSinceCheckedStep = "ChangedSinceChecked";

    /// <summary>The step a group add is refused at when the group being added is the group being edited.</summary>
    internal const string SelfNestingStep = "SelfNesting";

    /// <summary>A membership operation refused before anything was sent, at <paramref name="step"/>: its record says so.</summary>
    internal static PermissionResult RefusedBeforeWrite(string message, string step) =>
        new() { Success = false, Message = message, RefusedBeforeWrite = step };

    /// <summary>The refusal of a membership operation for which no writable controller was located, recorded as nothing sent.</summary>
    internal static PermissionResult NoWritableControllerRefusal(string? notLocated) =>
        RefusedBeforeWrite(NoWritableController(notLocated), ControllerLocationStep);

    /// <summary>
    /// The refusal of an object read again by its objectGUID that is not where its checks were made: the group modules'
    /// group or member, which the administrator loads again (<paramref name="then"/>), or another module's target.
    /// </summary>
    internal static string ChangedSinceChecked(string what, string? then = "load the group again") =>
        then is null
            ? $"The {what} changed in the directory since it was checked; nothing was written."
            : $"The {what} changed in the directory since it was checked; nothing was written; {then}.";

    /// <summary>What a batch row refused because its previewed member is no longer the same account tells the administrator to do.</summary>
    internal const string PreviewAgain = "resolve the list again";

    /// <summary>The refusal of a batch row whose preview carried no objectGUID or name for the member: it cannot be bound to one.</summary>
    internal const string PreviewedMemberUnread =
        "The member's objectGUID was not read when the list was resolved, so it cannot be confirmed as the account shown; nothing was written; resolve the list again.";

    /// <summary>
    /// The member resolved for a batch row is the account its preview showed: the object with that objectGUID, at the
    /// distinguished name the preview showed.
    /// </summary>
    internal static bool IsThePreviewedMember(ResolvedMember resolved, string previewedGuid, string? previewedDn) =>
        resolved.Error is null
        && Guid.TryParse(resolved.Principal?.ObjectGuid, out var resolvedGuid)
        && Guid.TryParse(previewedGuid, out var previewed)
        && resolvedGuid == previewed
        && SameName(resolved.Principal?.DistinguishedName, previewedDn);

    /// <summary>
    /// The refusal of a membership write whose group or member, read again by its objectGUID at the write's preparation,
    /// is not where its protection check and target gate were made - its distinguished name is not the one they were
    /// made on, or it cannot be read. The checks are not made again at the send, and the write goes by objectGUID, so an
    /// object moved since - into a protected container among others - would be written on its earlier clearance. A
    /// harmless rename is refused too; the administrator loads the group again. Null when both are where they were
    /// checked. The member is read on <paramref name="memberController"/> (<see cref="MemberControllerOf"/>). Both group
    /// modules; a module that checks no group passes null for it.
    /// </summary>
    internal static PermissionResult? ChangedSinceItsChecks(
        PowerShell ps, PSCredential credential, string controller,
        Guid? groupGuid, string? checkedGroupDn, Guid memberGuid, string checkedMemberDn, string memberController)
    {
        if (groupGuid is { } group && !SameName(ReadDnByGuid(ps, credential, group, controller), checkedGroupDn))
            return RefusedBeforeWrite(ChangedSinceChecked("group"), ChangedSinceCheckedStep);

        return SameName(ReadDnByGuid(ps, credential, memberGuid, memberController), checkedMemberDn)
            ? null
            : RefusedBeforeWrite(ChangedSinceChecked("member"), ChangedSinceCheckedStep);
    }

    /// <summary>
    /// The writable controller a membership operation reads its member on, located once for the operation:
    /// <paramref name="controller"/> when the member is in the group's domain, otherwise one writable controller of the
    /// member's own domain located the same way; or, when none was located, the refusal (nothing sent). Both group modules.
    /// </summary>
    internal static (string? Controller, PermissionResult? NotLocated) MemberControllerOf(
        PowerShell ps, string controller, string? groupDn, string memberDn)
    {
        var memberDomain = ServerFromDn(memberDn);
        if (groupDn is null || memberDomain is null
            || string.Equals(memberDomain, ServerFromDn(groupDn), StringComparison.OrdinalIgnoreCase))
            return (controller, null);

        var (located, notLocated) = DomainControllerLocator.LocateWritable(ps, memberDomain);
        return located is null
            ? (null, RefusedBeforeWrite(
                $"No writable domain controller of the member's domain could be located ({notLocated}): nothing was written.",
                ControllerLocationStep))
            : (located, null);
    }

    /// <summary>
    /// The refusal of a group add whose group being added could not be read for the nesting-cycle probe, or was renamed
    /// while the probe was asked.
    /// </summary>
    internal const string CandidateUnreadForCycle =
        "The group being added could not be read, so the nesting check could not be made. Nothing was written.";

    /// <summary>The step a membership operation is refused at when its membership could not be read before the write.</summary>
    internal const string MembershipUnreadStep = "MembershipRead";

    /// <summary>
    /// The refusal of a membership operation whose membership, read before the write, could not be established - the group
    /// or the member could not be read, or changed while it was read: recorded as nothing sent.
    /// </summary>
    internal static PermissionResult MembershipUnreadRefusal() =>
        RefusedBeforeWrite("The group's membership could not be read, so nothing was written; load the group again.", MembershipUnreadStep);

    /// <summary>An object's distinguished name read now is the one its checks were made on; false when either is unknown.</summary>
    internal static bool SameName(string? now, string? checkedDn) =>
        now is not null && checkedDn is not null && string.Equals(now, checkedDn, StringComparison.OrdinalIgnoreCase);

    /// <summary>The distinguished name an object has now, read by its objectGUID on <paramref name="server"/>; null when it cannot be read.</summary>
    private static string? ReadDnByGuid(PowerShell ps, PSCredential credential, Guid id, string server)
    {
        ps.Streams.Error.Clear();
        ps.AddCommand("Get-ADObject")
          .AddParameter("Identity", id.ToString())
          .AddParameter("Credential", credential)
          .AddParameter("ErrorAction", "Stop")
          .AddParameter("Server", server);
        PSObject? found;
        try { found = ps.Invoke().FirstOrDefault(o => o is not null); }
        catch (Exception) { found = null; }
        finally { ps.Commands.Clear(); }
        if (found is null || ps.HadErrors)
        {
            ps.Streams.Error.Clear();
            return null;
        }
        return found.Properties["DistinguishedName"]?.Value?.ToString();
    }

    /// <summary>
    /// A membership write built in full, and the session it is issued on: the group and the member each by its objectGUID,
    /// on the one controller every read of the operation went to (the member read on its own domain's,
    /// <paramref name="memberController"/>). Both group modules' writes.
    /// </summary>
    internal sealed class PreparedMembershipWrite(
        Runspace runspace, PowerShell ps, PSCredential credential, Guid groupGuid, Guid memberGuid, string controller,
        string memberController) : IDisposable
    {
        /// <summary>Issues the write built: the error it ended with, or null. Only the command sits inside the try.</summary>
        public Exception? Issue()
        {
            Exception? writeError = null;
            try { ps.Invoke(); }
            catch (Exception ex) { writeError = ex; }
            finally { ps.Commands.Clear(); ps.Streams.Error.Clear(); }
            return writeError;
        }

        /// <summary>The membership as read after the write; a read that failed is <see cref="DirectMembership.Unreadable"/>.</summary>
        public DirectMembership ReadBack(ILogger logger, string step, string member)
        {
            try
            {
                return ReadDirectMembership(ps, credential, groupGuid, memberGuid, controller, memberController);
            }
            catch (Exception ex)
            {
                AuthorizationRecheck.Report(() => logger.LogWarning(ex, "{Step} membership read-back failed for {Member}", step, member));
                return DirectMembership.Unreadable;
            }
        }

        public void Dispose()
        {
            ps.Dispose();
            runspace.Dispose();
        }
    }

    /// <summary>
    /// The membership write's last step: everything it was allowed on, asked again of the operator as they are now, as
    /// one call - the permission the page states, a protected member's servicer grant and a protected group's, decided
    /// again from the servicer entry as it stands now - and then, on the pool, the write. A refusal sends nothing.
    /// </summary>
    private async Task<PermissionResult> SendMembershipWriteAsync(
        PreparedMembershipWrite prepared, WritePermission? permission, ProtectionGate typedGate, ProtectionGate resolvedGate,
        ProtectedPrincipalServicing.WriteTargetDecision targetGate, string write, Func<Func<string?>, PermissionResult> issueAndConfirm)
    {
        // The member note of the ask that let the write go, as the first check's note was: the resolved member's.
        string? memberNote = null;
        var needed = permission;
        if (typedGate.ProtectedRules is { } typedRules)
            needed = needed?.Also(ask => Task.FromResult(MemberRecheck(ask.Operator, typedRules, ProtectedMemberRefusal, _ => { })));
        if (resolvedGate.ProtectedRules is { } resolvedRules)
            needed = needed?.Also(ask => Task.FromResult(MemberRecheck(ask.Operator, resolvedRules, ProtectedResolvedMemberRefusal, note => memberNote = note)));
        var authority = needed?.ForTarget(targetGate.ForRecheck(_servicers, ServicerModuleId,
            new WriteRefusal(ProtectedTargetRefusal, WriteRefusal.ProtectedPrincipalStep)));

        var sent = await AuthorizationRecheck.SendOnPoolAsync(authority, _logger, write,
            () => issueAndConfirm(() => CombineNotes(memberNote, authority?.ServicedNote)));
        return sent.Refusal is { } refusal ? PermissionResult.Refused(refusal) : sent.Result!;
    }

    // A protected member's servicer grant, decided again of the operator as read at this ask.
    private WriteRefusal? MemberRecheck(ClaimsPrincipal operatorNow, IReadOnlyList<string> rules, string refusal, Action<string> noteNow)
    {
        var (note, couldNotBeRead) = ProtectedPrincipalServicing.Servicing(_servicers, operatorNow, ServicerModuleId, rules);
        if (note is not null)
        {
            noteNow(note);
            return null;
        }

        return couldNotBeRead
            ? ProtectedPrincipalServicing.ServicerUnreadableRefusal
            : new WriteRefusal(refusal, WriteRefusal.ProtectedPrincipalStep);
    }

    /// <param name="actingUser">See <see cref="AddMemberAsync"/>: required, null refuses.</param>
    /// <param name="memberObjectGuid">Immutable objectGUID from the member list (nesting plan
    /// S5b). When present the member resolves by GUID - the value cannot drift between the list
    /// render and the write, and it is the only way a listed GROUP (whose Email is empty) can be
    /// removed. Absent, the typed-identity path applies.</param>
    /// <param name="memberDnHint">The listed member's DN, when known (gmn-8): the GUID stays
    /// the identity key, the DN only routes the lookup to the owning domain's server - a
    /// foreign-domain member's partition does not exist on the local domain's DCs.</param>
    /// <param name="permission">See <see cref="AddMemberAsync"/>: asked again as the last thing awaited before the write; none refuses.</param>
    /// <param name="groupObjectGuid">See <see cref="AddMemberAsync"/>: a batch's group, bound once.</param>
    public virtual async Task<PermissionResult> RemoveMemberAsync(string groupIdentity, string member, ClaimsPrincipal? actingUser, string? samAccountName = null, string? memberObjectGuid = null, string? memberDnHint = null, WritePermission? permission = null, Guid? groupObjectGuid = null)
    {
        // lst-1: a listed row whose immutable identity could not be resolved is INERT. The page
        // sends the row's ObjectGuid verbatim, so a blank (non-null) GUID means exactly that
        // degraded row; refusing here guarantees the resolver can never fall back from the
        // absent immutable key to the mutable display name and act on a same-named local object.
        if (memberObjectGuid is not null && string.IsNullOrWhiteSpace(memberObjectGuid))
            return PermissionResult.Fail("That member could not be fully resolved from the list and cannot be removed here. Reload the member list and try again.");

        // kd-88: the removal's two protection gates are one protected-principal check: one credential fetch, one timing line.
        using var directoryCheck = _protectedPrincipals.BeginCheck(member);

        // String pre-gate as before (secondary-alias bypass for USER members; pinned by tests).
        // Vacuous when the label is empty or names no user - the resolved-principal gate below
        // covers those (gmn-1).
        var gate = await CheckProtectedAsync(member, actingUser);
        if (gate.Denial is not null)
            return gate.Denial;

        var creds = await GetCredentialsAsync("on-prem AD group membership remove");
        if (creds is null)
            return PermissionResult.Fail("AD credentials unavailable.");

        ResolvedMember resolvedMember;
        try
        {
            resolvedMember = await ThrottledAdAsync(async () => await Task.Run(
                () => ResolveMemberForWrite(creds.Value, member, memberDn: memberDnHint, memberObjectGuid)));
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not resolve member {Member} for group remove - blocking as a precaution", member);
            return PermissionResult.Fail("The member could not be resolved right now. Please try again shortly.");
        }
        if (resolvedMember.Error is not null)
            return PermissionResult.Fail(resolvedMember.Error);

        // The AUTHORITATIVE gate runs on the RESOLVED principal, unconditionally (gmn-1,
        // gmn-6): a listed member's label is its DISPLAY NAME when it has no mail - non-blank,
        // yet the string pre-gate resolves it NotFound - so gating "when the label was blank"
        // skipped exactly the members the pre-gate cannot see. The GUID-resolved object is what
        // gets gated, and what gets written.
        var resolvedGate = await CheckResolvedMemberAsync(resolvedMember.Principal!, actingUser);
        if (resolvedGate.Denial is not null)
            return resolvedGate.Denial;
        var typedGate = gate;
        gate = resolvedGate;

        // pgwt T3: removal is NOT exempt - removing the last legitimate member of a protected
        // group is as damaging as adding an illegitimate one, and an attacker's first move is
        // often a removal. Same resolve-once snapshot, same shared gate, same servicer route.
        ResolvedMember resolvedGroup;
        try
        {
            resolvedGroup = await ThrottledAdAsync(async () => await Task.Run(
                () => groupObjectGuid is { } bound
                    ? ResolveBoundGroupForWrite(creds.Value, bound, groupIdentity)
                    : ResolveGroupForWrite(creds.Value, samAccountName, groupIdentity)));
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not resolve group {Group} for member remove - blocking as a precaution", groupIdentity);
            return PermissionResult.Fail("The group could not be resolved right now. Please try again shortly.");
        }
        if (resolvedGroup.Error is not null)
            return PermissionResult.Fail(resolvedGroup.Error);

        var targetGate = await ProtectedPrincipalServicing.ForWriteTargetAsync(
            _protectedPrincipals, _servicers, resolvedGroup.Principal!, actingUser, ServicerModuleId);
        if (targetGate.ServicerUnreadable)
            return PermissionResult.Refused(ProtectedPrincipalServicing.ServicerUnreadableRefusal);
        if (!targetGate.Allowed)
            return PermissionResult.Fail(targetGate.FailReason ?? ProtectedTargetRefusal);
        var combinedNote = CombineNotes(gate.ServicedNote, targetGate.ServicedNote);

        // Two halves on the pool with the throttle held, and the ask between them: see AddMemberAsync.
        return await ThrottledAdAsync(async () =>
        {
            var (ended, prepared) = await Task.Run(() =>
                PrepareRemove(creds.Value, resolvedGroup.Principal!, resolvedMember, member, groupIdentity, combinedNote));
            if (prepared is null)
                return ended ?? throw new InvalidOperationException("The removal's preparation ended with neither a result nor a write to make.");

            using (prepared)
            {
                return await SendMembershipWriteAsync(prepared, permission, typedGate, gate, targetGate, "a group membership removal",
                    noteNow => ConfirmRemove(prepared, member, groupIdentity, noteNow));
            }
        });
    }

    private (PermissionResult? Ended, PreparedMembershipWrite? Prepared) PrepareRemove(
        (string username, string password, string domain) creds, ResolvedDirectoryPrincipal group, ResolvedMember resolvedMember,
        string member, string groupIdentity, string? combinedNote)
    {
        // The write and its read-back are bound to the group's objectGUID and the member's, which a rename or a move does
        // not change.
        if (!Guid.TryParse(group.ObjectGuid, out var groupGuid))
            return (PermissionResult.Fail(GroupGuidUnread).WithServicedNote(combinedNote), null);
        if (!Guid.TryParse(resolvedMember.Principal!.ObjectGuid, out var memberGuid))
            return (PermissionResult.Fail(MemberGuidUnread).WithServicedNote(combinedNote), null);

        Runspace? runspace = CreateDirectoryRunspace();
        PowerShell? ps = null;
        try
        {
            runspace.Open();
            ps = PowerShell.Create();
            ps.Runspace = runspace;

            ActiveDirectoryModuleImport.Import(ps);

            var credential = VaultCredential.ToPSCredential(creds.username, creds.password, creds.domain);
            // pgwt T2: the DN comes from the SAME snapshot the target gate cleared.
            var resolvedGroupDn = group.DistinguishedName!;

            // Every read of this operation and its write go to one writable controller of the group's domain.
            var (controller, notLocated) = LocateWritableControllerOf(ps, resolvedGroupDn);
            if (controller is null)
                return (NoWritableControllerRefusal(notLocated).WithServicedNote(combinedNote), null);

            // The member is read on a writable controller of its own domain: this one, or one located the same way.
            var memberDn = resolvedMember.Principal!.DistinguishedName!;
            var (memberController, memberNotLocated) = MemberControllerOf(ps, controller, resolvedGroupDn, memberDn);
            if (memberController is null)
                return (memberNotLocated!.WithServicedNote(combinedNote), null);

            // The group and the member, read again by objectGUID, must still be where their checks were made.
            if (ChangedSinceItsChecks(ps, credential, controller, groupGuid, resolvedGroupDn, memberGuid, memberDn, memberController) is { } changed)
                return (changed.WithServicedNote(combinedNote), null);

            // Idempotent desired-state: removing a member that is not present is a no-op.
            var present = ReadDirectMembership(ps, credential, groupGuid, memberGuid, controller, memberController);
            if (present == DirectMembership.Unreadable)
                return (MembershipUnreadRefusal().WithServicedNote(combinedNote), null);
            if (present == DirectMembership.NotMember)
                return (PermissionResult.NoChange($"{member} is not a member of {groupIdentity} (on-premises).", combinedNote), null);

            // Same member-attribute write as the add path (2026-09-03): Remove-ADGroupMember
            // resolved the member on the group's DC and failed on a cross-domain nested member -
            // see BuildMemberAttributeWrite. -Confirm stays false so no host preference can
            // turn this write into a prompt. Built in full before the ask, the member named by its objectGUID.
            ps.AddCommand("Set-ADGroup")
              .AddParameter("Identity", groupGuid.ToString())
              .AddParameter("Remove", BuildMemberAttributeWrite(memberGuid))
              .AddParameter("Credential", credential)
              .AddParameter("Confirm", false)
              .AddParameter("ErrorAction", "Stop")
              .AddParameter("Server", controller);

            var prepared = new PreparedMembershipWrite(runspace, ps, credential, groupGuid, memberGuid, controller, memberController);
            runspace = null;
            ps = null;
            return (null, prepared);
        }
        finally
        {
            ps?.Dispose();
            runspace?.Dispose();
        }
    }

    // The removal, issued on the pool by the thread that claimed it, and its read-back. A member is believed gone only
    // when the group itself was read, by its objectGUID, and no longer holds it: a group that could not be read leaves
    // the removal not confirmed, never done.
    private PermissionResult ConfirmRemove(PreparedMembershipWrite prepared, string member, string groupIdentity, Func<string?> noteNow)
    {
        var writeError = prepared.Issue();
        var note = noteNow();

        var after = prepared.ReadBack(_logger, "Post-remove", member);
        if (after == DirectMembership.Unreadable)
            return NotConfirmed(ChangeNotConfirmed).WithServicedNote(note);
        if (after != DirectMembership.NotMember)
        {
            // pgwt-7: every post-override failure carries the note - see WithServicedNote.
            return (writeError is not null
                ? PermissionResult.Fail($"Remove failed: {writeError.Message}")
                : PermissionResult.Fail("The remove did not take effect. Reload the member list and try again."))
                .WithServicedNote(note);
        }
        if (writeError is not null)
            return ConfirmedDespiteWriteError($"{member} is confirmed not a member of {groupIdentity} (on-premises)", writeError, note);
        return PermissionResult.Ok($"{member} removed from {groupIdentity} (on-premises).", note);
    }

    /// <summary>
    /// Batch resolution for the paste-list bulk add (docs/GroupBulkActions-Plan.md S3, AC10):
    /// every kept line in ONE forest-wide query per chunk, then the pure matcher assigns each
    /// line its status. Read-only. No credentials or a failing query mark EVERY line
    /// NotAttempted with the reason - never NotFound (AC7): an unanswered question is not "no".
    /// The write that follows re-resolves each Resolved line by its DN through AddMemberAsync's
    /// unchanged picker path, so nothing here is trusted for the write itself.
    /// </summary>
    public async Task<IReadOnlyList<BulkIdentityList.Resolution>> ResolveBatchAsync(IReadOnlyList<BulkIdentityList.Line> kept)
    {
        if (kept.Count == 0)
            return Array.Empty<BulkIdentityList.Resolution>();

        var creds = await GetCredentialsAsync("on-prem AD bulk member resolution");
        if (creds is null)
            return NotAttempted(kept, "AD credentials unavailable.");

        IReadOnlyList<BulkIdentityList.Candidate> candidates;
        try
        {
            candidates = await ThrottledAdAsync(async () => await Task.Run(() => QueryBatchCandidates(creds.Value, kept)));
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Bulk member resolution query failed - marking every line not attempted");
            return NotAttempted(kept, $"The directory lookup failed: {ex.Message}");
        }

        return BulkIdentityList.Match(kept, candidates, allowGroups: true);
    }

    /// <summary>Every line NotAttempted with one reason - the shape a failed or credential-less batch resolution returns. Pure for unit tests.</summary>
    internal static IReadOnlyList<BulkIdentityList.Resolution> NotAttempted(IReadOnlyList<BulkIdentityList.Line> kept, string reason)
        => kept.Select(l => new BulkIdentityList.Resolution(l, BulkIdentityList.Status.NotAttempted, null, $"Not attempted - {reason}")).ToList();

    /// <summary>
    /// The query half of the batch resolution: one Get-ADObject -LDAPFilter per chunk of at
    /// most BulkIdentityList.ChunkSize lines, class-agnostic (user or group - the admin
    /// module's typed-path scope), against the forest global catalog so a foreign-domain
    /// object is found the same way the picker finds it (falls back to the home domain when
    /// no catalog resolves, as search does). Projects each row to a Candidate, Name included
    /// (gba-3). Throws on a query error - the caller maps it to NotAttempted. Internal virtual
    /// TEST SEAM, like ResolveMemberForWrite.
    /// </summary>
    internal virtual IReadOnlyList<BulkIdentityList.Candidate> QueryBatchCandidates(
        (string username, string password, string domain) creds, IReadOnlyList<BulkIdentityList.Line> kept)
    {
        using var runspace = CreateDirectoryRunspace();
        runspace.Open();
        using var ps = PowerShell.Create();
        ps.Runspace = runspace;

        ActiveDirectoryModuleImport.Import(ps);

        var credential = VaultCredential.ToPSCredential(creds.username, creds.password, creds.domain);
        var catalog = ResolveSearchGlobalCatalog(ps, credential);
        var props = new[] { "Name", "DisplayName", "UserPrincipalName", "SamAccountName", "mail", "DistinguishedName", "ObjectGUID" };

        var results = new List<BulkIdentityList.Candidate>();
        foreach (var chunk in BulkIdentityList.Chunk(kept))
        {
            ps.Streams.Error.Clear();
            ps.AddCommand("Get-ADObject")
              .AddParameter("LDAPFilter", BulkIdentityList.BuildBatchFilter(chunk, allowGroups: true))
              .AddParameter("Properties", props)
              .AddParameter("Credential", credential)
              .AddParameter("ErrorAction", "Stop");
            // The StartsWith guard mirrors SearchGroupsAsync: a failed host lookup once yielded
            // ":3268", which Get-ADObject accepts and quietly serves from the local domain.
            if (catalog is not null && !catalog.StartsWith(':'))
                ps.AddParameter("Server", catalog);
            var objects = ps.Invoke();
            ps.Commands.Clear();
            if (ps.HadErrors)
            {
                // Fail closed for the whole batch: a partially answered query must not read as
                // "these lines were not found" (Known Failure Class 2).
                var first = ps.Streams.Error.FirstOrDefault()?.ToString() ?? "unknown error";
                ps.Streams.Error.Clear();
                throw new InvalidOperationException($"The directory query reported an error: {first}");
            }

            foreach (var o in objects)
            {
                if (o is null)
                    continue;
                results.Add(new BulkIdentityList.Candidate(
                    DistinguishedName: o.Properties["DistinguishedName"]?.Value?.ToString(),
                    ObjectClass: o.Properties["ObjectClass"]?.Value?.ToString(),
                    Name: o.Properties["Name"]?.Value?.ToString(),
                    DisplayName: o.Properties["DisplayName"]?.Value?.ToString(),
                    UserPrincipalName: o.Properties["UserPrincipalName"]?.Value?.ToString(),
                    SamAccountName: o.Properties["SamAccountName"]?.Value?.ToString(),
                    Mail: o.Properties["mail"]?.Value?.ToString(),
                    ObjectGuid: o.Properties["ObjectGUID"]?.Value?.ToString()));
            }
        }
        return results;
    }

    // --- Helpers ---

    /// <summary>Outcome of the class-agnostic member resolution for the write paths (S5b).</summary>
    internal readonly record struct ResolvedMember(ResolvedDirectoryPrincipal? Principal, bool IsGroup, string? Error)
    {
        public static ResolvedMember Failed(string error) => new(null, false, error);
    }

    /// <summary>
    /// TARGET/CANDIDATE self-nest guard: refuses adding a group to itself, compared on the
    /// resolved DNs, never on typed names (gmn-2). Pure so the rule is unit-testable.
    /// </summary>
    internal static bool IsSelfNest(string targetGroupDn, string candidateDn)
        => string.Equals(targetGroupDn, candidateDn, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// The cycle probe (gmn-2): asks whether TARGET (the group being edited) already sits inside
    /// CANDIDATE (the group being added), directly or transitively - if so, adding CANDIDATE
    /// under TARGET closes a loop. The SUBJECT is TARGET and the in-chain group is CANDIDATE;
    /// the INVERTED filter answers the benign already-a-member question and must never be used
    /// here. Pure so the direction is unit-testable (plan AC11b asserts both directions).
    /// </summary>
    internal static string BuildCycleProbeFilter(string targetGroupDn, string candidateDn)
    {
        var targetEsc = ProtectedPrincipalService.EscapeLdapFilter(targetGroupDn);
        var candidateEsc = ProtectedPrincipalService.EscapeLdapFilter(candidateDn);
        return $"(&(distinguishedName={targetEsc})(memberOf:1.2.840.113556.1.4.1941:={candidateEsc}))";
    }

    /// <summary>
    /// The cycle probe of the write path: <see cref="BuildCycleProbeFilter(string, string)"/> with TARGET named by its
    /// objectGUID - the identity the write goes by - and CANDIDATE by the distinguished name it has now
    /// (<paramref name="candidateDnNow"/>, read by its objectGUID immediately before the probe), escaped. Pure.
    /// </summary>
    internal static string BuildCycleProbeFilter(Guid targetGroupGuid, string candidateDnNow) =>
        $"(&{VerifyFilters.AnyGuid([targetGroupGuid.ToString()])}(memberOf:1.2.840.113556.1.4.1941:={ProtectedPrincipalService.EscapeLdapFilter(candidateDnNow)}))";

    /// <summary>
    /// DIRECT-membership probe for the idempotency pre-checks and post-write read-backs, shared by
    /// both group modules (2026-09-02). The SUBJECT is the GROUP and the match is on its forward
    /// <c>member</c> link, so the query must run against the GROUP's own domain
    /// (<see cref="ServerFromDn"/>). The earlier shape made the MEMBER the subject and matched
    /// <c>memberOf</c>: a cross-domain member has no back-link in its own partition and does not
    /// exist in the group's, so the probe answered "not a member" for a membership that is really
    /// there - a removal would have reported a no-op and written nothing. The group's forward link
    /// is the attribute that actually carries a foreign-domain member's DN, which is why both
    /// listings read it. Both values are LDAP-escaped, so neither can alter the filter. Pure so
    /// the subject/attribute pairing is unit-testable.
    /// </summary>
    internal static string BuildDirectMembershipFilter(string groupDn, string memberDn)
    {
        var groupEsc = ProtectedPrincipalService.EscapeLdapFilter(groupDn);
        var memberEsc = ProtectedPrincipalService.EscapeLdapFilter(memberDn);
        return $"(&(distinguishedName={groupEsc})(member={memberEsc}))";
    }

    /// <summary>
    /// <see cref="BuildDirectMembershipFilter(string, string)"/> with the GROUP named by its objectGUID
    /// (<see cref="VerifyFilters.AnyGuid"/>), which a rename or a move does not change. Pure.
    /// </summary>
    internal static string BuildDirectMembershipFilter(Guid groupGuid, string memberDn)
    {
        var memberEsc = ProtectedPrincipalService.EscapeLdapFilter(memberDn);
        return $"(&{VerifyFilters.AnyGuid([groupGuid.ToString()])}(member={memberEsc}))";
    }

    /// <summary>
    /// The filter of the membership read based at the group itself (<see cref="ReadDirectMembership"/>): the group's
    /// forward <c>member</c> link holds the member named by the distinguished name it has now (read by its objectGUID
    /// immediately before), escaped. Pure.
    /// </summary>
    internal static string BuildMemberLinkFilter(string memberDnNow) =>
        $"(member={ProtectedPrincipalService.EscapeLdapFilter(memberDnNow)})";

    /// <summary>
    /// A member named by its objectGUID in Active Directory's alternative form of a distinguished name,
    /// <c>&lt;GUID=...&gt;</c>, for the member VALUE of a membership write only: [MS-ADTS] 3.1.1.3.1.2.4 states the form
    /// is accepted as an attribute value in a modify. It is never put in a filter or a search base, where the
    /// specification does not state it; there an object is named by the name it has now, read by its objectGUID. Pure.
    /// </summary>
    internal static string MemberBinding(Guid memberGuid) => $"<GUID={memberGuid}>";

    /// <summary>
    /// The <c>member</c>-attribute payload for a membership WRITE, shared by both group modules
    /// (2026-09-03). <c>Add-ADGroupMember</c>/<c>Remove-ADGroupMember</c> make the CMDLET resolve
    /// every -Members value, and it resolves them against the -Server the write is routed to -
    /// the GROUP's own DC (<see cref="ServerFromDn"/>) - so a member DN in another forest domain
    /// failed outright: "Cannot find an object with identity: 'CN=Organization Management,...,
    /// DC=winroot,DC=analog,DC=com' under: 'DC=ad,DC=analog,DC=com'". Setting the group's forward
    /// <c>member</c> link with <c>Set-ADGroup -Add</c>/<c>-Remove</c> carries the foreign DN
    /// verbatim with no member-side resolution - the same attribute both listings and
    /// <see cref="BuildDirectMembershipFilter"/> already read, so the write and the read-back
    /// speak about the same DN string. Keyed ordinal-ignore-case to match a PowerShell hashtable
    /// literal, AD attribute names being case-insensitive. Pure and TOTAL: an unusable DN is left
    /// for AD to refuse through the write's terminating error and the read-back, never pre-empted
    /// here (that would move the failure outside the caller's try/catch). Neither form can remove
    /// a member from its PRIMARY group - see <see cref="GroupMemberInfo.IsPrimaryMember"/>.
    /// </summary>
    internal static System.Collections.Hashtable BuildMemberAttributeWrite(string memberDn)
        => new(StringComparer.OrdinalIgnoreCase) { { "member", memberDn } };

    /// <summary>
    /// The membership write of both group modules: <see cref="BuildMemberAttributeWrite(string)"/> with the member named
    /// by its objectGUID (<see cref="MemberBinding"/>), so the link written is to the object whose protection was checked
    /// even when it was renamed, or another took its name, while the write waited. Pure.
    /// </summary>
    internal static System.Collections.Hashtable BuildMemberAttributeWrite(Guid memberGuid)
        => BuildMemberAttributeWrite(MemberBinding(memberGuid));

    /// <summary>
    /// Derives the owning domain's DNS name from a distinguished name's DC components
    /// (gmn-8): the picker's suggestions are deliberately forest-wide, but Get-ADObject binds
    /// to the local domain by default, where a foreign object's partition does not exist -
    /// selecting a WINROOT group on an ANALOG-hosted app failed at resolution. Pure so the
    /// routing rule is unit-testable. Null when the DN carries no DC components (caller then
    /// omits -Server and keeps today's local binding). Splits on unescaped commas only, so an
    /// escaped comma inside a CN cannot smuggle a fake DC segment.
    /// </summary>
    internal static string? ServerFromDn(string? dn)
    {
        if (string.IsNullOrWhiteSpace(dn))
            return null;
        var labels = System.Text.RegularExpressions.Regex.Split(dn, @"(?<=(?<!\\)(?:\\\\)*),")
            .Select(p => p.Trim())
            .Where(p => p.StartsWith("DC=", StringComparison.OrdinalIgnoreCase))
            .Select(p => p[3..])
            .Where(p => p.Length > 0)
            .ToArray();
        return labels.Length == 0 ? null : string.Join('.', labels);
    }

    /// <summary>
    /// The member DNs held on a group's linked <c>member</c> attribute, as surfaced through a
    /// PSObject property (a collection, a single string, or absent for an empty group). Pure so
    /// the projection is unit-testable without a directory.
    /// </summary>
    internal static List<string> MemberDnsOf(PSObject group)
    {
        var dns = new List<string>();
        var raw = group.Properties["member"]?.Value;
        if (raw is string single)
        {
            if (!string.IsNullOrWhiteSpace(single))
                dns.Add(single);
        }
        else if (raw is System.Collections.IEnumerable many)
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
    /// Display fallback for a member that could not be resolved in its own domain: the DN's CN
    /// with AD's comma escaping undone, else the DN itself. Pure for unit tests.
    /// </summary>
    internal static string DisplayNameFromDn(string dn)
        => ProtectedPrincipalService.ExtractCnFromDn(dn)?.Replace("\\,", ",") ?? dn;

    /// <summary>
    /// First non-BLANK of two identity keys (lst-1). Null-coalescing let an empty-string GUID
    /// shadow a real DN, which then fell through to typed-name resolution - the one thing a
    /// degraded row must never do. Pure for unit tests.
    /// </summary>
    internal static string? FirstNonBlank(string? first, string? second)
        => !string.IsNullOrWhiteSpace(first) ? first
         : !string.IsNullOrWhiteSpace(second) ? second
         : null;

    /// <summary>
    /// The RID (final sub-authority) of a SID string, for the primaryGroupID union (lst-2).
    /// Null when the value is not an S-1-... SID with a numeric tail - the caller fails the
    /// read closed rather than querying with garbage. Pure for unit tests.
    /// </summary>
    internal static string? RidFromSid(string? sid)
    {
        if (string.IsNullOrWhiteSpace(sid) || !sid.StartsWith("S-1-", StringComparison.OrdinalIgnoreCase))
            return null;
        var i = sid.LastIndexOf('-');
        if (i < 0 || i == sid.Length - 1)
            return null;
        var tail = sid[(i + 1)..];
        return tail.All(char.IsAsciiDigit) ? tail : null;
    }

    /// <summary>
    /// Class-agnostic exactly-once member resolution for the write paths (S5b). Precedence:
    /// objectGUID (immutable, from the member list) over picker DN over the typed identity via a
    /// bound RFC 4515-escaped -LDAPFilter (replacing the interpolated -Filter strings this
    /// module carried). Accepts user OR group; anything else, zero, or multiple matches is an
    /// error the caller refuses on. For a GROUP the UserPrincipalName is string.Empty, never the
    /// group's name (nesting plan S1 note: MatchesIdentity skips empty candidates, while a group
    /// name in a UPN-shaped field could false-match a protected USER entry sharing the name).
    /// Internal virtual as a TEST SEAM: resolution needs a live directory, and overriding it is
    /// what lets tests prove a GROUP reaches the protection gate (gmn-1) without one.
    /// </summary>
    internal virtual ResolvedMember ResolveMemberForWrite(
        (string username, string password, string domain) creds,
        string memberIdentity, string? memberDn, string? memberObjectGuid)
    {
        using var runspace = CreateDirectoryRunspace();
        runspace.Open();
        using var ps = PowerShell.Create();
        ps.Runspace = runspace;

        ActiveDirectoryModuleImport.Import(ps);

        var credential = VaultCredential.ToPSCredential(creds.username, creds.password, creds.domain);
        var props = new[] { "DisplayName", "UserPrincipalName", "SamAccountName", "mail", "DistinguishedName", "ObjectGUID", "objectSid" };

        PSObject? obj;
        // lst-1: coalesce on non-BLANK, never null-only. A blank GUID beside a real DN must
        // resolve by the DN (routed to its owning domain) or fail - `??` let the empty string
        // win and dropped through to typed-name resolution of the display label.
        var immutableKey = FirstNonBlank(memberObjectGuid, memberDn);
        if (!string.IsNullOrWhiteSpace(immutableKey))
        {
            ps.AddCommand("Get-ADObject")
              .AddParameter("Identity", immutableKey)
              .AddParameter("Properties", props)
              .AddParameter("Credential", credential)
              .AddParameter("ErrorAction", "Stop");
            // gmn-8: bind the lookup to the object's own domain, derived from the DN in hand
            // (the picker's selected DN, or the member list's DN hint alongside the GUID).
            var server = ServerFromDn(memberDn);
            if (server is not null)
                ps.AddParameter("Server", server);
            obj = ps.Invoke().FirstOrDefault();
            ps.Commands.Clear();
            if (obj is null)
                return ResolvedMember.Failed($"'{memberIdentity}' could not be resolved. Reload the list or select the entry again.");
        }
        else
        {
            var m = ProtectedPrincipalService.EscapeLdapFilter(memberIdentity.Trim());
            var filter = "(|" +
                $"(&(objectCategory=person)(objectClass=user)(|(userPrincipalName={m})(mail={m})(sAMAccountName={m})))" +
                $"(&(objectCategory=group)(|(name={m})(sAMAccountName={m})(mail={m})))" +
                ")";
            ps.AddCommand("Get-ADObject")
              .AddParameter("LDAPFilter", filter)
              .AddParameter("Properties", props)
              .AddParameter("Credential", credential)
              .AddParameter("ErrorAction", "Stop");
            var objects = ps.Invoke();
            ps.Commands.Clear();
            if (objects.Count == 0)
                return ResolvedMember.Failed($"'{memberIdentity}' was not found in AD as a user or group.");
            if (objects.Count > 1)
                return ResolvedMember.Failed($"Ambiguous: '{memberIdentity}' matches {objects.Count} directory objects. Select the entry from the search suggestions.");
            obj = objects[0];
        }

        var objectClass = obj.Properties["ObjectClass"]?.Value?.ToString()?.Trim().ToLowerInvariant();
        var isUser = objectClass == "user";
        var isGroup = objectClass == "group";
        if (!isUser && !isGroup)
            return ResolvedMember.Failed($"'{memberIdentity}' is a {objectClass ?? "directory object"}, not a user or group, and cannot be managed here.");
        var dn = obj.Properties["DistinguishedName"]?.Value?.ToString();
        if (string.IsNullOrWhiteSpace(dn))
            return ResolvedMember.Failed($"'{memberIdentity}' resolved without a readable distinguished name.");

        var principal = new ResolvedDirectoryPrincipal(
            Source: "GroupManagementService-AD",
            DisplayName: obj.Properties["DisplayName"]?.Value?.ToString()
                ?? obj.Properties["Name"]?.Value?.ToString() ?? dn,
            UserPrincipalName: isUser ? (obj.Properties["UserPrincipalName"]?.Value?.ToString() ?? string.Empty) : string.Empty,
            SamAccountName: obj.Properties["SamAccountName"]?.Value?.ToString(),
            PrimarySmtpAddress: obj.Properties["mail"]?.Value?.ToString(),
            DistinguishedName: dn,
            ObjectGuid: obj.Properties["ObjectGUID"]?.Value?.ToString(),
            EntraObjectId: null,
            ObjectSid: ProtectedPrincipalService.ObjectSidOf(obj));
        return new ResolvedMember(principal, isGroup, null);
    }

    /// <summary>
    /// Protection gate on an already-RESOLVED principal (gmn-1): the class-agnostic path for
    /// members the string pre-gate cannot see - groups, and GUID-keyed members with no
    /// resolvable label. Same fail-closed and servicer semantics as CheckProtectedAsync; with S1
    /// in place, CheckAsync's Groups rule sees group targets, including the protected group
    /// ITSELF via the DN self-match. Refusals direct to the IT Support Desk (D3).
    /// </summary>
    private async Task<ProtectionGate> CheckResolvedMemberAsync(ResolvedDirectoryPrincipal principal, ClaimsPrincipal? actingUser)
    {
        try
        {
            var check = await _protectedPrincipals.CheckAsync(principal);
            if (check.CheckFailed)
                return new(PermissionResult.Fail($"Protection check failed: {check.Reason}"), null);

            if (check.IsProtected)
                return ServicedMember(actingUser, check.MatchedRules, ProtectedResolvedMemberRefusal);

            return new(null, null);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Protected principal check failed for resolved member - blocking as precaution");
            return new(PermissionResult.Fail($"Protection check error: {ex.Message}"), null);
        }
    }

    /// <summary>What a read of a group's direct membership established.</summary>
    internal enum DirectMembership
    {
        /// <summary>The group was read, and holds the member.</summary>
        Member,

        /// <summary>The group was read, and does not hold the member.</summary>
        NotMember,

        /// <summary>The group, or its membership, could not be read: nothing is known of the member.</summary>
        Unreadable,
    }

    /// <summary>
    /// The direct-membership read of both group modules' pre-checks and read-backs, bound to the GROUP's objectGUID and the
    /// MEMBER's - which a rename or a move does not change. The member is read by its objectGUID on
    /// <paramref name="memberServer"/> (its own domain's writable controller) and the group by its objectGUID on the
    /// operation's one writable controller of the group's domain (<paramref name="server"/>), each for the name it has
    /// now; then ONE search based at the group's current name, base scope, whose filter matches the group's forward
    /// <c>member</c> link to the member's current name (<see cref="BuildMemberLinkFilter"/>). Either object that cannot be
    /// read, a group moved or gone since its read (the base search's error, not an empty answer), a member whose name is
    /// not the one the filter used when it is read again after the search, and a read that failed are
    /// <see cref="DirectMembership.Unreadable"/>, never "not a member"; only the group's own row (its objectGUID
    /// checked) is "member". The filter is decided by the controller, so a group with very many members is answered the
    /// same way.
    /// </summary>
    internal static DirectMembership ReadDirectMembership(
        PowerShell ps, PSCredential credential, Guid groupGuid, Guid memberGuid, string server, string memberServer)
    {
        if (ReadDnByGuid(ps, credential, memberGuid, memberServer) is not { } memberDn
            || ReadDnByGuid(ps, credential, groupGuid, server) is not { } groupDn)
            return DirectMembership.Unreadable;

        ps.Streams.Error.Clear();
        ps.AddCommand("Get-ADObject")
          .AddParameter("SearchBase", groupDn)
          .AddParameter("SearchScope", "Base")
          .AddParameter("LDAPFilter", BuildMemberLinkFilter(memberDn))
          .AddParameter("Credential", credential)
          .AddParameter("ErrorAction", "Stop")
          .AddParameter("Server", server);
        System.Collections.ObjectModel.Collection<PSObject>? found;
        try { found = ps.Invoke(); }
        catch (Exception) { found = null; }
        finally { ps.Commands.Clear(); }
        if (found is null || ps.HadErrors)
        {
            ps.Streams.Error.Clear();
            return DirectMembership.Unreadable;
        }

        // The filter named the member by the name it had when read: a member renamed, or whose name another took, before
        // the search answered was not the one asked about, so the answer says nothing of it.
        if (!SameName(ReadDnByGuid(ps, credential, memberGuid, memberServer), memberDn))
            return DirectMembership.Unreadable;

        var rows = found.Where(o => o is not null).ToList();
        if (rows.Count == 0)
            return DirectMembership.NotMember;
        // Only the group itself can answer: a row that is not it says nothing of this membership.
        return rows.Count == 1 && Guid.TryParse(rows[0].Properties["ObjectGUID"]?.Value?.ToString(), out var answered) && answered == groupGuid
            ? DirectMembership.Member
            : DirectMembership.Unreadable;
    }

    // Internal virtual as a TEST SEAM (this project exposes internals to the test assembly):
    // both write paths fetch credentials before the resolution seam, so without this no test
    // can drive a member past the credential step to prove the resolved-principal gate fires.
    internal virtual async Task<(string username, string password, string domain)?> GetCredentialsAsync(string purpose)
    {
        return await _moduleCredentials.GetCredentialsAsync("GroupManagement", purpose);
    }

    /// <summary>
    /// The module's credential lookup, saying why it returned none (aud-a2y): what the group search refuses in.
    /// </summary>
    /// <remarks>
    /// Internal virtual as a TEST SEAM beside <see cref="GetCredentialsAsync"/>, which the other paths and the fixtures
    /// that drive them keep: the same lookup, the same lines (ModuleCredentialService.GetCredentialsAsync is this lookup's
    /// credential).
    /// </remarks>
    internal virtual Task<ModuleCredentialLookup> LookupCredentialsAsync(string purpose) =>
        _moduleCredentials.LookupCredentialsAsync("GroupManagement", purpose);

    /// <summary>
    /// The refusal a Group Management or Self-Service Groups path gives when the module's AD credential lookup returned
    /// none, in the words for why (aud-a2y; the aud-a2x categories). Pure.
    /// </summary>
    /// <remarks>
    /// Every such refusal said "Check the DelineaSecretId configuration" - also when the ID was set and Delinea returned no
    /// credential for it, or the module's configuration could not be read, so the operator was sent to fix an ID that was
    /// right. That text stays for no secret ID, to the byte. Each starts "AD credentials unavailable.", as before. Delinea's
    /// finer reason is in its own log line, which the text points to.
    /// </remarks>
    /// <param name="secretIdField">
    /// PlatformCutover: the setting the instance reads the ID from (<see cref="ModuleCredentialService.SecretIdFieldName"/>);
    /// on the old vault it is DelineaSecretId and each text is what it was.
    /// </param>
    internal static string CredentialUnavailableRefusal(string moduleId, ModuleCredentialFailure failure, string secretIdField = "DelineaSecretId") => failure switch
    {
        ModuleCredentialFailure.NotReturned =>
            $"AD credentials unavailable. The {secretIdField} for {moduleId} is set, but Delinea returned no credential for it (the application log has its reason).",
        ModuleCredentialFailure.ConfigUnreadable =>
            $"AD credentials unavailable. The {moduleId} module configuration could not be read, so neither could its {secretIdField} (the application log records it).",
        _ => $"AD credentials unavailable. Check the {secretIdField} configuration for {moduleId}.",
    };

    /// <summary>
    /// The session every directory path here opens (psl-7).
    /// </summary>
    /// <remarks>
    /// Internal virtual as a TEST SEAM, the shape of <c>ADAttributeEditorService.CreateDirectoryRunspace</c>: a test
    /// hands back a session whose Import-Module and reads are local functions, so a path runs for real with no
    /// directory. Production builds exactly the session each path used to build inline.
    /// </remarks>
    internal virtual Runspace CreateDirectoryRunspace()
    {
        return DirectorySessionPool.DefaultRunspace();
    }

    private async Task<T> ThrottledAdAsync<T>(Func<Task<T>> operation)
    {
        if (!await _adThrottle.WaitAsync(TimeSpan.FromMinutes(2)))
            throw new InvalidOperationException("AD group service is busy. Please try again shortly.");
        try { return await operation(); }
        finally { _adThrottle.Release(); }
    }

    /// <summary>
    /// Full-snapshot group resolution for the WRITE paths (pgwt T2). ResolveAdGroupIdentity's
    /// bare DN is enough to WRITE to a group and not enough to ASK whether it is protected
    /// (pgwt-2: MatchesIdentity loses three identifiers and CheckPatternMatches returns at its
    /// first line on an empty SamAccountName). The write paths therefore resolve the target
    /// ONCE into a ResolvedDirectoryPrincipal that feeds BOTH the target gate and the write.
    /// Same candidate semantics as ResolveAdGroupIdentity (sam first, then the page's identity;
    /// exactly-one match per candidate), through a bound RFC 4515-escaped filter. A group's
    /// UserPrincipalName stays string.Empty (nesting plan S1 note). Internal virtual as a TEST
    /// SEAM, like ResolveMemberForWrite.
    /// </summary>
    internal virtual ResolvedMember ResolveGroupForWrite(
        (string username, string password, string domain) creds,
        string? samAccountName, string groupIdentity)
    {
        using var runspace = CreateDirectoryRunspace();
        runspace.Open();
        using var ps = PowerShell.Create();
        ps.Runspace = runspace;

        ActiveDirectoryModuleImport.Import(ps);

        var credential = VaultCredential.ToPSCredential(creds.username, creds.password, creds.domain);

        // fsr-1: an identity that IS a DN (the search row's Identity) resolves exactly, by
        // -Identity routed to the DN's owning domain. The candidate loop below matches
        // sam/name/mail in the LOCAL domain only, which cannot see a foreign-domain group
        // and - worse - quietly returns the local NAMESAKE (Domain Admins exists in every
        // domain), so the gate and the write would act on a different group than the
        // operator picked. Exact-or-nothing: a DN that does not resolve NEVER falls
        // through to the name loop, or the namesake swap comes straight back.
        var dnServer = ServerFromDn(groupIdentity);
        if (dnServer is not null)
        {
            try
            {
                ps.AddCommand("Get-ADGroup")
                  .AddParameter("Identity", groupIdentity)
                  .AddParameter("Properties", new[] { "mail", "objectSid" })
                  .AddParameter("Credential", credential)
                  .AddParameter("Server", dnServer)
                  .AddParameter("ErrorAction", "Stop");
                var byDn = ps.Invoke().FirstOrDefault(o => o is not null);
                ps.Commands.Clear();
                if (byDn is null || ps.HadErrors)
                {
                    ps.Streams.Error.Clear();
                    return ResolvedMember.Failed($"AD group not found by its distinguished name: {groupIdentity}");
                }
                return new ResolvedMember(new ResolvedDirectoryPrincipal(
                    Source: "GroupManagementService-AD",
                    DisplayName: byDn.Properties["Name"]?.Value?.ToString() ?? groupIdentity,
                    UserPrincipalName: string.Empty,
                    SamAccountName: byDn.Properties["SamAccountName"]?.Value?.ToString(),
                    PrimarySmtpAddress: byDn.Properties["mail"]?.Value?.ToString(),
                    DistinguishedName: byDn.Properties["DistinguishedName"]?.Value?.ToString() ?? groupIdentity,
                    ObjectGuid: byDn.Properties["ObjectGUID"]?.Value?.ToString(),
                    EntraObjectId: null,
                    ObjectSid: ProtectedPrincipalService.ObjectSidOf(byDn)), IsGroup: true, Error: null);
            }
            catch (Exception)
            {
                ps.Commands.Clear();
                ps.Streams.Error.Clear();
                return ResolvedMember.Failed($"AD group not found by its distinguished name: {groupIdentity}");
            }
        }

        var candidates = new List<string>();
        if (!string.IsNullOrEmpty(samAccountName)) candidates.Add(samAccountName);
        if (!string.IsNullOrEmpty(groupIdentity)) candidates.Add(groupIdentity);

        // 2026-09-02: the name loop ran against the credential's HOME DOMAIN only, so a
        // foreign-domain target named by sam/name/mail alone could not be resolved at all - the
        // gate and the write then failed with "The group could not be resolved right now"
        // (.agents/state.md recorded this as a pre-existing gap). Search the forest through the
        // global catalog, exactly as SearchGroupsAsync does, including its ':' guard: a failed
        // host lookup yields ":3268", which Get-ADGroup ACCEPTS and then serves from the local
        // domain. A null catalog keeps the old local-domain behaviour rather than failing the
        // write outright. A name that exists in TWO domains now matches twice and is refused
        // below - the namesake swap fsr-1 documents fails closed instead of picking the local one.
        var catalog = ResolveSearchGlobalCatalog(ps, credential);

        foreach (var candidate in candidates.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            var esc = ProtectedPrincipalService.EscapeLdapFilter(candidate);
            // Clear first, so HadErrors below reports THIS read and not, say, a failed forest
            // lookup left in the shared stream - which would otherwise skip every candidate and
            // fail a resolution the local domain could have answered (the lst-3 lesson).
            ps.Streams.Error.Clear();
            ps.AddCommand("Get-ADGroup")
              .AddParameter("LDAPFilter", $"(|(sAMAccountName={esc})(name={esc})(mail={esc}))")
              .AddParameter("Properties", new[] { "mail", "objectSid" })
              .AddParameter("Credential", credential)
              .AddParameter("ErrorAction", "Stop");
            if (catalog is not null && !catalog.StartsWith(':'))
                ps.AddParameter("Server", catalog);
            var groups = ps.Invoke();
            ps.Commands.Clear();
            // Only an answer of no group at all moves on to the next identifier. A search that failed says nothing of which
            // groups have the name, and several groups answering it are ambiguous: a later identifier could then pick a
            // different group from the one meant, so both stop here.
            if (ps.HadErrors)
            {
                ps.Streams.Error.Clear();
                return ResolvedMember.Failed($"The directory could not be searched for the group '{candidate}', so nothing was written. Please try again shortly.");
            }
            if (groups.Count == 0)
                continue;
            if (groups.Count > 1)
                return ResolvedMember.Failed($"Ambiguous: '{candidate}' matches {groups.Count} groups in the directory, so nothing was written. Select the group from the search results.");

            var g = groups[0];
            var dn = g?.Properties["DistinguishedName"]?.Value?.ToString();
            if (string.IsNullOrWhiteSpace(dn))
                continue;

            // A global-catalog row is a PARTIAL attribute set, and this snapshot feeds the
            // protected-target gate: an attribute missing from the catalog is a protection entry
            // that cannot match (fail-open). Re-read the match in ITS OWN domain - the same
            // routing the DN fast path above uses - and refuse if that read cannot be made,
            // rather than gating on a partial object or falling through to a namesake.
            var matchServer = ServerFromDn(dn);
            if (matchServer is not null)
            {
                ps.Streams.Error.Clear();
                ps.AddCommand("Get-ADGroup")
                  .AddParameter("Identity", dn)
                  .AddParameter("Properties", new[] { "mail", "objectSid" })
                  .AddParameter("Credential", credential)
                  .AddParameter("Server", matchServer)
                  .AddParameter("ErrorAction", "Stop");
                PSObject? routed = null;
                try { routed = ps.Invoke().FirstOrDefault(o => o is not null); }
                catch (Exception) { routed = null; }
                finally { ps.Commands.Clear(); }
                // psl-7: after a throw caught above, routed is null and HadErrors also reads true though the stream
                // holds no record (measured, psl-7's record) - either operand refuses, as it must.
                if (routed is null || ps.HadErrors)
                {
                    ps.Streams.Error.Clear();
                    return ResolvedMember.Failed(
                        $"AD group '{candidate}' was found in the forest but could not be read in its own domain ({matchServer}).");
                }
                g = routed;
            }

            var principal = new ResolvedDirectoryPrincipal(
                Source: "GroupManagementService-AD",
                DisplayName: g!.Properties["Name"]?.Value?.ToString() ?? dn,
                UserPrincipalName: string.Empty,
                SamAccountName: g.Properties["SamAccountName"]?.Value?.ToString(),
                PrimarySmtpAddress: g.Properties["mail"]?.Value?.ToString(),
                DistinguishedName: dn,
                ObjectGuid: g.Properties["ObjectGUID"]?.Value?.ToString(),
                EntraObjectId: null,
                ObjectSid: ProtectedPrincipalService.ObjectSidOf(g));
            return new ResolvedMember(principal, true, null);
        }

        return ResolvedMember.Failed($"AD group not found. Tried: {string.Join(", ", candidates)}");
    }

    /// <summary>
    /// The group a batch bound before its first row, resolved again for one row's write by that objectGUID - never by
    /// its name, which another group can have taken since - into the same full snapshot <see cref="ResolveGroupForWrite"/>
    /// builds, read in the domain the selection's distinguished name (<paramref name="groupIdentity"/>) names. A group
    /// that cannot be read by it is refused. Internal virtual as a TEST SEAM, like ResolveGroupForWrite.
    /// </summary>
    internal virtual ResolvedMember ResolveBoundGroupForWrite(
        (string username, string password, string domain) creds, Guid groupObjectGuid, string groupIdentity)
    {
        using var runspace = CreateDirectoryRunspace();
        runspace.Open();
        using var ps = PowerShell.Create();
        ps.Runspace = runspace;
        ActiveDirectoryModuleImport.Import(ps);

        var credential = VaultCredential.ToPSCredential(creds.username, creds.password, creds.domain);
        ps.Streams.Error.Clear();
        ps.AddCommand("Get-ADGroup")
          .AddParameter("Identity", groupObjectGuid.ToString())
          .AddParameter("Properties", new[] { "mail", "objectSid" })
          .AddParameter("Credential", credential)
          .AddParameter("ErrorAction", "Stop");
        var server = ServerFromDn(groupIdentity);
        if (server is not null)
            ps.AddParameter("Server", server);
        PSObject? g;
        try { g = ps.Invoke().FirstOrDefault(o => o is not null); }
        catch (Exception) { g = null; }
        finally { ps.Commands.Clear(); }
        var dn = g?.Properties["DistinguishedName"]?.Value?.ToString();
        if (g is null || ps.HadErrors || string.IsNullOrWhiteSpace(dn)
            || !Guid.TryParse(g.Properties["ObjectGUID"]?.Value?.ToString(), out var read) || read != groupObjectGuid)
        {
            ps.Streams.Error.Clear();
            return ResolvedMember.Failed(BoundGroupUnread);
        }

        return new ResolvedMember(new ResolvedDirectoryPrincipal(
            Source: "GroupManagementService-AD",
            DisplayName: g.Properties["Name"]?.Value?.ToString() ?? dn,
            UserPrincipalName: string.Empty,
            SamAccountName: g.Properties["SamAccountName"]?.Value?.ToString(),
            PrimarySmtpAddress: g.Properties["mail"]?.Value?.ToString(),
            DistinguishedName: dn,
            ObjectGuid: groupObjectGuid.ToString(),
            EntraObjectId: null,
            ObjectSid: ProtectedPrincipalService.ObjectSidOf(g)), IsGroup: true, Error: null);
    }

    internal const string BoundGroupUnread =
        "The group this batch began on could not be read by its objectGUID, so nothing was written for this member. Load the group again.";

    /// <summary>
    /// The objectGUID of the group a batch is about to change, resolved once - before its first row - exactly as a
    /// single change resolves it; every row and the member list read after the batch then go by it
    /// (<see cref="AddMemberAsync"/>'s groupObjectGuid). Null with the reason when it cannot be resolved.
    /// </summary>
    public virtual async Task<(Guid? Guid, string? Error)> BindGroupAsync(GroupInfo group)
    {
        var creds = await GetCredentialsAsync("on-prem AD group binding for a batch");
        if (creds is null)
            return (null, "AD credentials unavailable.");
        try
        {
            var resolved = await ThrottledAdAsync(async () => await Task.Run(
                () => ResolveGroupForWrite(creds.Value, group.SamAccountName, group.Identity)));
            if (resolved.Error is not null)
                return (null, resolved.Error);
            return Guid.TryParse(resolved.Principal?.ObjectGuid, out var id)
                ? (id, null)
                : (null, GroupGuidUnread);
        }
        catch (Exception ex)
        {
            AuthorizationRecheck.Report(() => _logger.LogWarning(ex, "Could not bind group {Group} for a batch", group.Identity));
            return (null, "The group could not be resolved right now. Please try again shortly.");
        }
    }

    /// <summary>
    /// Joins the member-gate and target-gate serviced notes for the single audit-note slot;
    /// null when neither was serviced (pgwt T2). Pure for unit tests.
    /// </summary>
    internal static string? CombineNotes(string? memberNote, string? targetNote)
    {
        if (string.IsNullOrWhiteSpace(memberNote))
            return string.IsNullOrWhiteSpace(targetNote) ? null : targetNote;
        return string.IsNullOrWhiteSpace(targetNote) ? memberNote : $"{memberNote}; {targetNote}";
    }

    private static string ResolveAdGroupIdentity(PowerShell ps, string? alias, string email, PSCredential credential)
    {
        var candidates = new List<string>();
        if (!string.IsNullOrEmpty(alias)) candidates.Add(alias);
        if (!string.IsNullOrEmpty(email)) candidates.Add(email);

        foreach (var candidate in candidates.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            var escaped = ProtectedPrincipalService.EscapeLdapFilter(candidate);
            ps.AddCommand("Get-ADGroup")
              .AddParameter("LDAPFilter", $"(|(sAMAccountName={escaped})(name={escaped})(mail={escaped}))")
              .AddParameter("Credential", credential)
              .AddParameter("ErrorAction", "SilentlyContinue");
            var groups = ps.Invoke();
            ps.Commands.Clear();

            if (groups.Count == 1)
                return groups[0].Properties["DistinguishedName"]?.Value?.ToString()
                    ?? throw new InvalidOperationException($"Could not resolve DN for group '{candidate}'.");
        }

        var tried = string.Join(", ", candidates);
        throw new InvalidOperationException($"AD group not found. Tried: {tried}");
    }
}

/// <summary>
/// A group manager who can be emailed: the <c>managedBy</c> DN, a display name and a
/// mailbox. Audit finding A25.
/// </summary>
public sealed record GroupManagerContact(string DistinguishedName, string DisplayName, string Email);

public class GroupInfo
{
    public string Name { get; set; } = "";
    public string Email { get; set; } = "";
    public string Identity { get; set; } = "";
    public string SamAccountName { get; set; } = "";
    public string GroupType { get; set; } = "";
    public string Backend { get; set; } = "OnPremAD";
    /// <summary>DNS domain from the DN's DC components; null when the DN carried none.</summary>
    public string? Domain { get; set; }

    /// <summary>
    /// The group's <c>managedBy</c> distinguished name, or empty when it names no manager.
    /// </summary>
    /// <remarks>
    /// Audit finding A25. A DN, not a mailbox - resolving it needs a second directory read,
    /// which <see cref="GroupManagementService.GetGroupManagerAsync"/> does on demand rather
    /// than on every row of a search.
    /// </remarks>
    public string ManagedBy { get; set; } = "";
    /// <summary>
    /// Display label ("AD", "WINROOT"): the DNS domain's first label, uppercased - the same
    /// convention the forest-wide pickers use. Empty when the domain is unknown, so the page
    /// shows nothing rather than a wrong domain.
    /// </summary>
    public string DomainLabel => string.IsNullOrEmpty(Domain) ? "" : Domain.Split('.')[0].ToUpperInvariant();
}

/// <summary>
/// Outcome of the query-time protected-target check. A non-null <paramref name="DenialMessage"/>
/// means the operator may neither view nor change the group; <paramref name="IsProtected"/> true
/// with a null denial is an authorised servicer, whose writes carry <paramref name="ServicedNote"/>.
/// </summary>
public sealed record TargetProtectionCheck(bool IsProtected, string? DenialMessage, string? ServicedNote);

public class GroupMemberList
{
    public string GroupName { get; set; } = "";
    public string? Error { get; set; }
    public List<GroupMemberInfo> Members { get; set; } = new();
}

public class GroupMemberInfo
{
    public string DisplayName { get; set; } = "";
    public string Email { get; set; } = "";
    public string RecipientType { get; set; } = "";

    /// <summary>Human-readable member kind ("User" / "Group" / "Computer" / "Other") - nesting plan S5a.</summary>
    public string MemberKind { get; set; } = "";

    /// <summary>Immutable directory id (objectGUID), the key the remove path uses (nesting plan S5b).</summary>
    public string ObjectGuid { get; set; } = "";

    /// <summary>Distinguished name - routes lookups to the member's own domain (gmn-8).</summary>
    public string DistinguishedName { get; set; } = "";

    /// <summary>
    /// True when the membership comes from the member's primaryGroupID (lst-2): real
    /// membership the linked member attribute does not carry, and one that neither
    /// Remove-ADGroupMember nor a member-attribute write can remove - the page offers no
    /// Remove for such rows.
    /// </summary>
    public bool IsPrimaryMember { get; set; }
}
