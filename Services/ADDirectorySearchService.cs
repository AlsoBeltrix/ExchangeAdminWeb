using System.Management.Automation;
using System.Management.Automation.Runspaces;

namespace ExchangeAdminWeb.Services;

/// <summary>
/// Read-only Active Directory search service for autocomplete purposes.
/// Runs under the app pool's ambient identity (no Delinea credential).
/// Its searches are NOT used for authorization, protected-principal enforcement, or writes.
/// </summary>
/// <remarks>
/// kd-88. It also keeps the warm directory sessions the protection checks borrow (<see cref="CheckSessions"/>): runspaces with
/// the ActiveDirectory module imported, kept by this service's cached-runspace rule (<c>GetOrCreateRunspace</c>: reused while
/// open, replaced after a failure) but apart from the searches' own runspace, so a check never waits behind the picker nor
/// the picker behind a check. A session holds no identity: each read a check runs in it names its own credential.
/// </remarks>
public sealed partial class ADDirectorySearchService : IOperatorDirectory, IGroupGrantDirectory
{
    private readonly ILogger<ADDirectorySearchService> _logger;
    private readonly SemaphoreSlim _runspaceLock = new(1, 1);

    private bool? _isAvailable;
    private readonly object _availabilityLock = new();

    /// <summary>
    /// True when the ActiveDirectory module is loadable and AD is reachable.
    /// Checked lazily on first call and cached thereafter.
    /// When false, autocomplete components should render a plain text input.
    /// </summary>
    public bool IsAvailable
    {
        get
        {
            lock (_availabilityLock)
            {
                if (_isAvailable.HasValue)
                    return _isAvailable.Value;
            }

            // First access: probe availability
            ProbeAvailability();

            lock (_availabilityLock)
            {
                return _isAvailable ?? false;
            }
        }
    }

    public ADDirectorySearchService(ILogger<ADDirectorySearchService> logger)
    {
        _logger = logger;
    }

    /// <summary>
    /// Search Active Directory groups matching the given term.
    /// </summary>
    public List<ADSearchResult> SearchGroups(string term, int maxResults = 25)
        => Search(term, "Group", maxResults);

    /// <summary>
    /// Search Active Directory for users, groups, or both.
    /// </summary>
    /// <param name="term">Search term (minimum 3 characters).</param>
    /// <param name="objectKind">"User", "Group", "OU", or "Any".</param>
    /// <param name="maxResults">Maximum results to return (default 25).</param>
    /// <remarks>
    /// "OU" is exclusive: it is never included in "Any", because organizational units are only a
    /// meaningful suggestion where an OU is specifically being chosen, and mixing containers into
    /// a people-and-groups picker would be noise everywhere else.
    /// </remarks>
    public List<ADSearchResult> Search(string term, string objectKind, int maxResults = 25)
    {
        if (string.IsNullOrWhiteSpace(term) || term.Trim().Length < 3)
            return [];

        if (maxResults <= 0)
            maxResults = 25;

        if (!IsAvailable)
            return [];

        try
        {
            if (!_runspaceLock.Wait(TimeSpan.FromSeconds(30)))
            {
                _logger.LogWarning("AD search throttle timeout for term '{Term}'", term);
                return [];
            }

            try
            {
                return ExecuteSearch(term.Trim(), objectKind, maxResults);
            }
            catch
            {
                // A failed search may leave the persistent runspace in a broken
                // state; drop it so the next search builds a fresh one.
                _searchRunspace?.Dispose();
                _searchRunspace = null;
                throw;
            }
            finally
            {
                _runspaceLock.Release();
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "AD directory search failed for term '{Term}' objectKind '{ObjectKind}'", term, objectKind);
            return [];
        }
    }

    /// <summary>
    /// Resolve one user by their Windows SID, for identity resolution rather than
    /// autocomplete. Returns null when the SID does not resolve, AD is unavailable, or the
    /// directory errors (fail-soft, matching <see cref="Search"/>).
    /// </summary>
    /// <remarks>
    /// Deliberately NOT routed through <see cref="Search"/>. That is a wildcard substring
    /// query with a length minimum and a result cap, built for autocomplete; using it as an
    /// identity oracle can return a confidently wrong user (a same-named account in another
    /// trusted domain) and would mail mail-flow data to the wrong person. This binds
    /// <c>-Identity</c> to the SID: immutable, unambiguous, domain-qualified, no post-filter.
    /// Mirrors <c>SelfServiceGroupService.ResolveCallerDn</c>. See
    /// <c>docs/OperatorEmailResolution-Plan.md</c> ("Why the SID").
    /// </remarks>
    public ADSearchResult? FindUserBySid(string sid)
    {
        if (string.IsNullOrWhiteSpace(sid))
            return null;

        if (!IsAvailable)
            return null;

        try
        {
            if (!_runspaceLock.Wait(TimeSpan.FromSeconds(30)))
            {
                _logger.LogWarning("AD lookup throttle timeout resolving a principal by SID");
                return null;
            }

            try
            {
                return ExecuteFindUserBySid(sid.Trim());
            }
            catch
            {
                // A failed lookup may leave the persistent runspace in a broken
                // state; drop it so the next call builds a fresh one.
                _searchRunspace?.Dispose();
                _searchRunspace = null;
                throw;
            }
            finally
            {
                _runspaceLock.Release();
            }
        }
        catch (Exception ex)
        {
            // The SID is not logged: it identifies the operator, and this path runs on every
            // page load. The failure itself is what the operator's empty pre-fill needs explained.
            _logger.LogWarning(ex, "AD lookup by SID failed");
            return null;
        }
    }

    private ADSearchResult? ExecuteFindUserBySid(string sid)
    {
        var runspace = GetOrCreateRunspace();
        using var ps = PowerShell.Create();
        ps.Runspace = runspace;

        // -Identity is a bound parameter, never string interpolation: the SID reaches the
        // cmdlet as data, so no LDAP filter escaping question arises.
        ps.AddCommand("Get-ADUser")
          .AddParameter("Identity", sid)
          .AddParameter("Properties", new[] { "DisplayName", "DistinguishedName", "SamAccountName", "UserPrincipalName", "mail" })
          .AddParameter("ErrorAction", "Stop");

        var users = ps.Invoke();
        ps.Commands.Clear();

        if (ps.HadErrors)
        {
            var errMsg = ps.Streams.Error.FirstOrDefault()?.Exception?.Message ?? "Get-ADUser by SID failed";
            _logger.LogWarning("AD lookup by SID had errors: {Error}", errMsg);
            ps.Streams.Error.Clear();
        }

        // The null-element guard matches MessageTraceService's four mapping loops: a pipeline
        // can yield a null row, and dereferencing it throws an NRE the caller reads as an
        // outage (see docs/MessageTraceNullRow-Plan.md).
        var obj = users.FirstOrDefault(u => u is not null);
        if (obj is null)
            return null;

        return new ADSearchResult(
            DisplayName: obj.Properties["DisplayName"]?.Value?.ToString() ?? "",
            DistinguishedName: obj.Properties["DistinguishedName"]?.Value?.ToString() ?? "",
            SamAccountName: obj.Properties["SamAccountName"]?.Value?.ToString(),
            UserPrincipalName: obj.Properties["UserPrincipalName"]?.Value?.ToString(),
            Email: obj.Properties["mail"]?.Value?.ToString(),
            ObjectType: "User");
    }

    /// <summary>
    /// Exact-match existence check for admin input validation. Unlike <see cref="Search"/>,
    /// separates an affirmative absence from a lookup that could not run.
    /// </summary>
    /// <param name="identity">
    /// The value the operator typed. For users this may be a UPN, mail address, sAMAccountName,
    /// or <c>DOMAIN\username</c>; for groups a DN, <c>DOMAIN\GroupName</c>, or bare name; for OUs
    /// a distinguished name.
    /// </param>
    /// <param name="objectKind">"User", "Group", or "OU".</param>
    /// <remarks>
    /// Deliberately NOT routed through <see cref="Search"/>, for two independent reasons.
    ///
    /// First, <see cref="Search"/> is fail-soft: unavailable, throttle timeout, a thrown
    /// exception, and a too-short term all return an empty list. A caller cannot tell "the
    /// directory says no such object" from "the lookup never ran". Validation must, because the
    /// two demand opposite messages - the first means the operator mistyped, the second means
    /// retry later. Collapsing them tells an admin their correct entry was a typo during an
    /// outage.
    ///
    /// Second, <see cref="Search"/> is a wildcard substring query built for autocomplete, so
    /// <c>jdoe</c> also matches <c>jdoe2</c>. Confirming existence needs an exact match. Same
    /// trap <see cref="FindUserBySid"/> documents for the same reason.
    ///
    /// Ambiguity is not an error here. Resolution must fail closed on multiple matches because
    /// it has to act on one object; this only asks whether the input corresponds to something
    /// real, and several matches still answer yes.
    ///
    /// Runs under the app pool's ambient identity, never the protected-principal directory-read
    /// secret: a read-only existence check does not need that credential's permissions
    /// (.agents/decisions.md 2026-07-31).
    /// </remarks>
    public DirectoryValidationResult ValidateExists(string identity, string objectKind)
    {
        if (string.IsNullOrWhiteSpace(identity))
            return new DirectoryValidationResult(ClassifyOutcome(ValidationStep.BlankInput), null);

        // Not "no such object" - the question was never put to the directory.
        if (!IsAvailable)
            return new DirectoryValidationResult(ClassifyOutcome(ValidationStep.DirectoryUnavailable), null);

        try
        {
            if (!_runspaceLock.Wait(TimeSpan.FromSeconds(30)))
            {
                _logger.LogWarning("AD validation throttle timeout for {ObjectKind}", objectKind);
                return new DirectoryValidationResult(ClassifyOutcome(ValidationStep.ThrottleTimeout), null);
            }

            try
            {
                return ExecuteValidateExists(identity.Trim(), objectKind);
            }
            catch
            {
                // A failed lookup may leave the persistent runspace in a broken
                // state; drop it so the next call builds a fresh one.
                _searchRunspace?.Dispose();
                _searchRunspace = null;
                throw;
            }
            finally
            {
                _runspaceLock.Release();
            }
        }
        catch (Exception ex)
        {
            // Unavailable, never NotFound: an exception means the lookup did not complete, which
            // is not evidence the object is absent.
            _logger.LogWarning(ex, "AD validation lookup failed for {ObjectKind}", objectKind);
            return new DirectoryValidationResult(ClassifyOutcome(ValidationStep.LookupThrew), null);
        }
    }

    /// <summary>
    /// Whether a SID names an object in the forest, and what class it is. For authorization grants,
    /// which store SIDs: a SID's SHAPE says nothing about whether it is a group, or anything at all
    /// (aud-a1b).
    /// </summary>
    /// <remarks>
    /// Found carries the object's class in <see cref="ADSearchResult.ObjectType"/> - "Group" for a
    /// group, otherwise the directory's own class name - so the caller can refuse a user's SID.
    ///
    /// Searched through the global catalog, because a grant may name another domain's group. When
    /// no catalog can be resolved the answer is Unavailable, NOT a local-domain search: the picker's
    /// fail-soft fallback is right for suggestions and wrong here, where a foreign domain's group
    /// would read as nonexistent and a correct grant would be refused as a typo.
    ///
    /// Runs under the app pool's ambient identity like every other validation in this service
    /// (.agents/decisions.md 2026-07-31). Called at SAVE time only; nothing on the authorization
    /// path reads the directory.
    /// </remarks>
    public DirectoryValidationResult ValidateGroupSid(string sid)
    {
        if (string.IsNullOrWhiteSpace(sid))
            return new DirectoryValidationResult(ClassifyOutcome(ValidationStep.BlankInput), null);

        if (!IsAvailable)
            return new DirectoryValidationResult(ClassifyOutcome(ValidationStep.DirectoryUnavailable), null);

        try
        {
            if (!_runspaceLock.Wait(TimeSpan.FromSeconds(30)))
            {
                _logger.LogWarning("AD validation throttle timeout for a group SID");
                return new DirectoryValidationResult(ClassifyOutcome(ValidationStep.ThrottleTimeout), null);
            }

            try
            {
                return ExecuteValidateGroupSid(sid.Trim());
            }
            catch
            {
                // A failed lookup may leave the persistent runspace in a broken state; drop it so
                // the next call builds a fresh one.
                _searchRunspace?.Dispose();
                _searchRunspace = null;
                throw;
            }
            finally
            {
                _runspaceLock.Release();
            }
        }
        catch (Exception ex)
        {
            // Unavailable, never NotFound: the lookup did not complete.
            _logger.LogWarning(ex, "AD validation lookup failed for a group SID");
            return new DirectoryValidationResult(ClassifyOutcome(ValidationStep.LookupThrew), null);
        }
    }

    private DirectoryValidationResult ExecuteValidateGroupSid(string sid)
    {
        var runspace = GetOrCreateRunspace();

        var catalog = ResolveGlobalCatalog(runspace);
        if (catalog is null || catalog.StartsWith(':'))
        {
            _logger.LogWarning("No global catalog could be resolved, so a group SID cannot be confirmed forest-wide");
            return new DirectoryValidationResult(ClassifyOutcome(ValidationStep.DirectoryUnavailable), null);
        }

        using var ps = PowerShell.Create();
        ps.Runspace = runspace;

        // Get-ADObject, not Get-ADGroup: a user's SID must come back as a user, so the caller can
        // say "that is not a group" instead of "no such object". The empty -SearchBase is what makes
        // the catalog search the whole forest (see AtGlobalCatalog).
        ps.AddCommand("Get-ADObject")
          .AddParameter("LDAPFilter", BuildSidFilter(sid))
          .AddParameter("Server", catalog)
          .AddParameter("SearchBase", AtGlobalCatalog)
          .AddParameter("Properties", new[] { "objectClass", "objectSid", "sAMAccountName", "DistinguishedName", "Name" })
          .AddParameter("ResultSetSize", 2)
          .AddParameter("ErrorAction", "Stop");

        var found = ps.Invoke();
        ps.Commands.Clear();

        if (ps.HadErrors)
        {
            var errMsg = ps.Streams.Error.FirstOrDefault()?.Exception?.Message ?? "Get-ADObject by SID failed";
            ps.Streams.Error.Clear();
            _logger.LogWarning("AD group-SID validation had errors: {Error}", errMsg);
            return new DirectoryValidationResult(ClassifyOutcome(ValidationStep.CmdletReportedErrors), null);
        }

        var rows = found.Where(o => o is not null).ToList();
        if (rows.Count == 0)
            return new DirectoryValidationResult(ClassifyOutcome(ValidationStep.CompletedWithNoResults), null);

        // A domain SID names exactly one object; two answers are not an answer.
        if (rows.Count > 1)
            return new DirectoryValidationResult(ClassifyOutcome(ValidationStep.CmdletReportedErrors), null);

        var obj = rows[0];
        var objectClass = obj.Properties["ObjectClass"]?.Value?.ToString() ?? "";
        var dn = obj.Properties["DistinguishedName"]?.Value?.ToString() ?? "";

        return new DirectoryValidationResult(
            ClassifyOutcome(ValidationStep.CompletedWithResults),
            new ADSearchResult(
                DisplayName: obj.Properties["Name"]?.Value?.ToString() ?? "",
                DistinguishedName: dn,
                SamAccountName: obj.Properties["sAMAccountName"]?.Value?.ToString(),
                UserPrincipalName: null,
                Email: null,
                ObjectType: string.Equals(objectClass, "group", StringComparison.OrdinalIgnoreCase) ? "Group" : objectClass,
                ObjectSid: obj.Properties["objectSid"]?.Value?.ToString(),
                DnsDomain: DnsDomainFromDn(dn)));
    }

    /// <summary>The forest-wide lookup of one SID. Pure so its shape is testable.</summary>
    internal static string BuildSidFilter(string sid)
        => $"(objectSid={ProtectedPrincipalService.EscapeLdapFilter(sid.Trim())})";

    /// <summary>
    /// Why a validation attempt ended where it did. Exists so <see cref="ClassifyOutcome"/> can
    /// be a pure function: the absence/failure split is then testable on a machine that HAS a
    /// working Active Directory, which a test guarded on <c>IsAvailable</c> is not.
    /// </summary>
    public enum ValidationStep
    {
        /// <summary>Nothing to look up. Not an outage.</summary>
        BlankInput,

        /// <summary>The ActiveDirectory module is not loadable / AD is not reachable.</summary>
        DirectoryUnavailable,

        /// <summary>Could not acquire the shared runspace lock in time.</summary>
        ThrottleTimeout,

        /// <summary>The directory call raised.</summary>
        LookupThrew,

        /// <summary>The cmdlet wrote to its error stream, so this run proved nothing.</summary>
        CmdletReportedErrors,

        /// <summary>The call completed and returned no objects.</summary>
        CompletedWithNoResults,

        /// <summary>The call completed and returned at least one object.</summary>
        CompletedWithResults
    }

    /// <summary>
    /// Maps a terminating step to its outcome. The only step permitted to yield
    /// <see cref="DirectoryLookupOutcome.NotFound"/> from the directory is
    /// <see cref="ValidationStep.CompletedWithNoResults"/> - a query that actually ran and came
    /// back empty. Every step where the lookup did not complete yields
    /// <see cref="DirectoryLookupOutcome.Unavailable"/>, because a directory that did not answer
    /// is not evidence that an object is absent.
    /// </summary>
    public static DirectoryLookupOutcome ClassifyOutcome(ValidationStep step) => step switch
    {
        ValidationStep.CompletedWithResults => DirectoryLookupOutcome.Found,

        // Blank input never reaches the directory, and telling the operator "AD is down" when
        // they submitted an empty box would be a lie in the other direction.
        ValidationStep.BlankInput => DirectoryLookupOutcome.NotFound,
        ValidationStep.CompletedWithNoResults => DirectoryLookupOutcome.NotFound,

        _ => DirectoryLookupOutcome.Unavailable
    };

    private DirectoryValidationResult ExecuteValidateExists(string identity, string objectKind)
    {
        var runspace = GetOrCreateRunspace();

        // docs/ProtectedPrincipalIdentifiers-Plan.md A.3. Where the question is asked, decided before the lookup:
        //
        // - A USER is looked up in the forest's global catalog, which holds every domain's userPrincipalName, mail,
        //   sAMAccountName and objectSid: a protected user in another domain of the forest could not be entered while
        //   this searched the local domain only. ResultSetSize 2 and Decide's ambiguity refusal keep the exactly-one
        //   rule forest-wide. No catalog is Unavailable, never a local-domain search that would answer NotFound for a
        //   user who exists - the ValidateGroupSid rule.
        // - pgwt-5: a DN names its owning domain, but the default binding is the LOCAL domain - so a forest-wide picker
        //   selection (a WINROOT group) revalidated here read as nonexistent. DN-shaped GROUP and OU input is asked of
        //   its own domain. The live-proven contract that a nonexistent DN under a bogus domain answers NotFound
        //   (ADDirectoryLiveTests) is kept for OUs by routing only a domain the forest's crossRefs know, and answering
        //   NotFound for the rest. NormalizeIdentity already distinguishes a DN's escape-backslash from a DOMAIN\name
        //   separator.
        string? server = null;
        var atCatalog = false;
        var normalized = NormalizeIdentity(identity);
        if (objectKind is "Group" or "OU")
        {
            if (normalized.Contains('=') && DnsDomainFromDn(normalized) is { } dnDomain)
            {
                if (objectKind == "OU")
                {
                    server = ForestDomainServer(runspace, dnDomain);
                    if (server is null)
                        return new DirectoryValidationResult(ClassifyOutcome(ValidationStep.CompletedWithNoResults), null);
                }
                else
                {
                    server = dnDomain;
                }
            }
        }
        else
        {
            server = ResolveGlobalCatalog(runspace);
            if (server is null || server.StartsWith(':'))
            {
                _logger.LogWarning("No global catalog could be resolved, so a user cannot be confirmed forest-wide");
                return new DirectoryValidationResult(ClassifyOutcome(ValidationStep.DirectoryUnavailable), null);
            }
            atCatalog = true;
        }

        using var ps = PowerShell.Create();
        ps.Runspace = runspace;

        var command = objectKind switch
        {
            "Group" => "Get-ADGroup",
            "OU" => "Get-ADOrganizationalUnit",
            _ => "Get-ADUser"
        };

        ps.AddCommand(command)
          .AddParameter("LDAPFilter", BuildExactMatchFilter(identity, objectKind))
          .AddParameter("Properties", ValidationProperties(objectKind))
          .AddParameter("ResultSetSize", 2)
          .AddParameter("ErrorAction", "Stop");
        if (server is not null)
            ps.AddParameter("Server", server);
        // A user is looked up at the catalog, which searches the whole forest only with the empty base; a group or OU
        // routed to its own domain keeps that domain's base, where an empty one is refused.
        if (atCatalog)
            ps.AddParameter("SearchBase", AtGlobalCatalog);

        var found = ps.Invoke();
        ps.Commands.Clear();

        if (ps.HadErrors)
        {
            // The cmdlet reported a problem, so this run proved nothing about existence.
            var errMsg = ps.Streams.Error.FirstOrDefault()?.Exception?.Message ?? $"{command} validation failed";
            ps.Streams.Error.Clear();
            _logger.LogWarning("AD validation had errors for {ObjectKind}: {Error}", objectKind, errMsg);
            return new DirectoryValidationResult(ClassifyOutcome(ValidationStep.CmdletReportedErrors), null);
        }

        // Null-element guard: a pipeline can yield a null row (see docs/MessageTraceNullRow-Plan.md).
        var obj = found.FirstOrDefault(o => o is not null);
        if (obj is null)
            return new DirectoryValidationResult(ClassifyOutcome(ValidationStep.CompletedWithNoResults), null);

        // Ambiguity is still not an error for EXISTENCE (several matches answer "yes"), but
        // the result carries it so kinds that must act on exactly one object - the protected
        // TARGET list stores one group's immutable id - can refuse instead of persisting
        // whichever match AD returned first (pgwt-4). ResultSetSize 2 above makes >1 decisive.
        var matches = found.Count(o => o is not null);

        return new DirectoryValidationResult(
            ClassifyOutcome(ValidationStep.CompletedWithResults),
            new ADSearchResult(
                DisplayName: obj.Properties["DisplayName"]?.Value?.ToString()
                             ?? obj.Properties["Name"]?.Value?.ToString() ?? "",
                DistinguishedName: obj.Properties["DistinguishedName"]?.Value?.ToString() ?? "",
                SamAccountName: obj.Properties["SamAccountName"]?.Value?.ToString(),
                UserPrincipalName: obj.Properties["UserPrincipalName"]?.Value?.ToString(),
                Email: obj.Properties["mail"]?.Value?.ToString(),
                ObjectType: objectKind == "OU" ? "OU" : (objectKind == "Group" ? "Group" : "User"),
                ObjectSid: AccountLockoutRemediationService.SidText(obj.Properties["objectSid"]?.Value),
                ObjectGuid: obj.Properties["ObjectGUID"]?.Value?.ToString()),
            Ambiguous: matches > 1);
    }

    private static string[] ValidationProperties(string objectKind) => objectKind switch
    {
        // The immutable identifier each entry stores beside its label: ObjectGUID for a protected
        // target (docs/ProtectedGroupWriteTarget-Plan.md T0) and an OU, objectSid for a user or a
        // group (docs/ProtectedPrincipalIdentifiers-Plan.md A.2), so validation must return it.
        "Group" => ["DisplayName", "DistinguishedName", "SamAccountName", "mail", "ObjectGUID", "objectSid"],
        "OU" => ["Name", "DistinguishedName", "ObjectGUID"],
        _ => ["DisplayName", "DistinguishedName", "SamAccountName", "UserPrincipalName", "mail", "ObjectGUID", "objectSid"]
    };

    /// <summary>
    /// The DNS name of the forest domain <paramref name="dnsDomain"/> names, from the forest's CN=Partitions crossRefs; null
    /// when the forest has no such domain. Throws when the read fails or names more than one, which the caller reports as
    /// Unavailable: a crossRef read that did not complete is not evidence the domain is absent.
    /// </summary>
    private static string? ForestDomainServer(Runspace runspace, string dnsDomain)
    {
        using var ps = PowerShell.Create();
        ps.Runspace = runspace;

        ps.AddCommand("Get-ADRootDSE").AddParameter("ErrorAction", "Stop");
        var rootDse = ps.Invoke();
        ps.Commands.Clear();
        var configNc = rootDse.FirstOrDefault(o => o is not null)?.Properties["configurationNamingContext"]?.Value?.ToString();
        if (ps.HadErrors || string.IsNullOrWhiteSpace(configNc))
            throw new InvalidOperationException("Could not read the forest's configuration naming context.");

        ps.AddCommand("Get-ADObject")
          .AddParameter("SearchBase", $"CN=Partitions,{configNc}")
          .AddParameter("LDAPFilter", ProtectedGroupMembership.DomainCrossRefFilter(dnsDomain))
          .AddParameter("Properties", new[] { "nETBIOSName", "dnsRoot" })
          .AddParameter("ErrorAction", "Stop");
        var partitions = ps.Invoke().Where(o => o is not null).ToList();
        ps.Commands.Clear();
        if (ps.HadErrors)
            throw new InvalidOperationException("The forest's crossRefs could not be read.");

        return ForestDomainFromCrossRefs(dnsDomain, partitions.Select(p => p.Properties["dnsRoot"]?.Value).ToList());
    }

    /// <summary>
    /// The forest-membership decision over the crossRefs a read for <paramref name="dnsDomain"/> returned (their
    /// <c>dnsRoot</c> values): none is "not a domain of this forest" (null), one is that domain's DNS name, more than one or an
    /// unusable value throws - a read that does not answer as one domain proves nothing. Shared by the OU validation above and
    /// Verify's check of every stored DN (docs/DirectoryObjectVerify-Plan.md B.1, F6).
    /// </summary>
    internal static string? ForestDomainFromCrossRefs(string dnsDomain, IReadOnlyList<object?> dnsRoots)
    {
        if (dnsRoots.Count == 0)
            return null;
        if (dnsRoots.Count > 1)
            throw new InvalidOperationException($"Domain '{dnsDomain}' matches {dnsRoots.Count} crossRefs.");

        return ExchangeAdminWeb.Authorization.SectionAccessDirectoryReading.UnwrapDnsRoot(dnsRoots[0])
               ?? throw new InvalidOperationException($"Domain '{dnsDomain}' has no usable dnsRoot.");
    }

    /// <summary>
    /// Builds the exact-match LDAP filter for an existence check. Separated from the directory
    /// call so the filter shape is testable without a live AD.
    /// </summary>
    /// <remarks>
    /// The per-kind attribute sets are not arbitrary - each mirrors what the protection engine
    /// actually matches on, so validation accepts exactly the identity forms enforcement can
    /// resolve. Users mirror <c>ProtectedPrincipalService.ResolveViaActiveDirectory</c>'s filter;
    /// groups mirror <c>ResolveProtectedGroupDn</c>'s fallback and the three formats
    /// <c>MatchesDnToProtectedGroup</c> supports; an OU is only meaningful to
    /// <c>CheckOuMatches</c> as a DN, since that is a suffix comparison.
    ///
    /// <c>proxyAddresses</c> is deliberately absent: docs/ProtectedPrincipalResolution-Plan.md
    /// rejects broadening the AD filter, because Exchange already normalizes aliases to the
    /// primary address and two mechanisms for one job is the worse design.
    /// </remarks>
    internal static string BuildExactMatchFilter(string identity, string objectKind)
    {
        var escaped = ProtectedPrincipalService.EscapeLdapFilter(NormalizeIdentity(identity));

        return objectKind switch
        {
            "Group" => $"(|(distinguishedName={escaped})(cn={escaped})(sAMAccountName={escaped})(name={escaped}))",
            "OU" => $"(distinguishedName={escaped})",
            _ => $"(|(userPrincipalName={escaped})(mail={escaped})(sAMAccountName={escaped}))"
        };
    }

    /// <summary>
    /// Strips a <c>DOMAIN\</c> prefix, which neither sAMAccountName nor any other AD attribute
    /// carries. The admin page invites this form for users and groups, and
    /// <c>ProtectedPrincipalService.ResolveProtectedGroupDn</c> already strips it the same way -
    /// without this a legitimate <c>CONTOSO\Admins</c> entry would be rejected as nonexistent.
    /// </summary>
    /// <remarks>
    /// A backslash means two different things depending on the input's shape, and conflating them
    /// corrupts real data. In <c>CONTOSO\jdoe</c> it separates a NetBIOS domain; in
    /// <c>OU=Sales\, East,DC=contoso,DC=com</c> it ESCAPES a comma inside a distinguished name,
    /// which is legal AD and exactly the form the group and OU pickers store
    /// (<c>ReturnValueKind="DN"</c>). Stripping through the first backslash unconditionally turned
    /// that DN into <c>, East,DC=contoso,DC=com</c>, so a valid group was refused as nonexistent
    /// and a saved one was badged stale. Review finding ppv-2.
    ///
    /// The discriminator is shape, not object kind: users can be entered as DNs too, and the group
    /// filter matches <c>distinguishedName</c> among other attributes. A DN always carries an
    /// <c>=</c> before any backslash; a <c>DOMAIN\name</c> prefix never does.
    /// </remarks>
    internal static string NormalizeIdentity(string identity)
    {
        var trimmed = identity.Trim();
        var slash = trimmed.IndexOf('\\');

        // A trailing backslash leaves nothing to search for; keep the original so the caller
        // gets a NotFound on the literal input rather than an empty filter matching everything.
        if (slash < 0 || slash == trimmed.Length - 1)
            return trimmed;

        // DN-shaped: the backslash is an escape, not a domain separator. Pass it through intact
        // for EscapeLdapFilter to handle.
        if (trimmed.AsSpan(0, slash).Contains('='))
            return trimmed;

        return trimmed[(slash + 1)..];
    }

    // Reused across searches (created and accessed only while _runspaceLock is
    // held). Building a runspace and importing the ActiveDirectory module per
    // query cost seconds under the global lock, serializing every user's
    // autocomplete keystrokes behind module imports.
    private Runspace? _searchRunspace;

    private Runspace GetOrCreateRunspace()
    {
        if (_searchRunspace is { RunspaceStateInfo.State: RunspaceState.Opened })
            return _searchRunspace;

        _searchRunspace?.Dispose();

        var runspace = CreateSearchRunspace();
        runspace.Open();
        _searchRunspace = runspace;
        return runspace;
    }

    // psl-11. The session the searches and the existence checks open, CreateProbeRunspace's twin and shape (the class is
    // sealed, so a property): a test hands back a session whose directory cmdlets are local functions, so the command each
    // object kind runs is proven with no directory. Production builds the session this always built, which imports the
    // ActiveDirectory module when it opens.
    internal Func<Runspace> CreateSearchRunspace { get; init; } = SearchRunspace;

    // kd-88. The session the warm sessions for checks open, the searches' twin: a test hands back a session of stand-in
    // cmdlets. Production builds the default session; the pool imports the ActiveDirectory module into it as its first command.
    internal Func<Runspace> CreateCheckRunspace { get; init; } = DirectorySessionPool.DefaultRunspace;

    private DirectorySessionPool? _checkSessions;

    /// <summary>
    /// kd-88. The warm directory sessions the protection checks borrow - the protected-principal check's resolution, mailbox
    /// proof and group check, and the self-grant check - created when first asked for.
    /// </summary>
    internal DirectorySessionPool CheckSessions =>
        LazyInitializer.EnsureInitialized(ref _checkSessions, () => new DirectorySessionPool(CreateCheckRunspace));

    private static Runspace SearchRunspace()
    {
        var iss = InitialSessionState.CreateDefault();
        iss.ExecutionPolicy = Microsoft.PowerShell.ExecutionPolicy.Bypass;
        iss.ImportPSModule("ActiveDirectory");
        return RunspaceFactory.CreateRunspace(iss);
    }

    // Forest global-catalog endpoint, "host:3268". Written only on a SUCCESSFUL probe, and only
    // ever while _runspaceLock is held (every caller resolves it inside the locked region), so no
    // separate synchronisation is needed. A failed probe leaves both fields untouched so the next
    // search retries -- see ResolveGlobalCatalog.
    private string? _globalCatalog;
    private bool _globalCatalogProbed;
    private const string NoGlobalCatalog = "";

    /// <summary>
    /// The <c>-SearchBase</c> every search sent to the global catalog states: empty. With no base the AD cmdlets start at
    /// the server's default naming context - on the catalog port as on any other, the catalog's own domain partition,
    /// which does not hold another tree's objects. Microsoft documents an empty base on a catalog port as the search of
    /// every partition, so a forest-wide search says so rather than relying on the forest's shape. A search sent to a
    /// domain keeps that domain's own base: an empty base off the catalog port is refused.
    /// </summary>
    private const string AtGlobalCatalog = "";

    /// <summary>
    /// The forest global catalog to search, or null to search only the local domain.
    /// </summary>
    /// <remarks>
    /// GROUP search must span the forest. Without this, <c>Get-ADGroup</c> defaults to the local
    /// domain and WINROOT groups are simply unreachable from the picker -- verified: the same
    /// filter returns 0 matches locally and 1 against winroot.analog.com, which is why
    /// <c>WINROOT\Enterprise Admins</c> could be granted access by migration but never chosen in
    /// the UI. A global-catalog query on port 3268 returns both domains in one search (measured:
    /// 18 ANALOG + 7 WINROOT for one term, with objectSid populated on all 25).
    ///
    /// A SUCCESS is cached for the life of the service; a FAILURE is not. That asymmetry is the
    /// point. An earlier version set the "probed" flag before running the probe, so a single
    /// transient <c>Get-ADForest</c> failure - which does happen under load - permanently pinned
    /// the service to local-domain-only searching, silently restoring the very bug this fixes.
    /// It surfaced as a test that passed alone and failed in the full suite; the message was
    /// "Forest has 2 domains but group search returned only: ad.analog.com".
    ///
    /// Retrying a failure costs one extra directory call per search until it succeeds, which is
    /// the correct trade against silently degrading forever.
    ///
    /// Fail-soft: when the forest cannot be reached the caller falls back to a local-domain
    /// query, the pre-existing behavior -- a degraded picker beats a broken one.
    /// </remarks>
    private string? ResolveGlobalCatalog(Runspace runspace)
    {
        if (_globalCatalogProbed)
            return _globalCatalog == NoGlobalCatalog ? null : _globalCatalog;

        try
        {
            using var ps = PowerShell.Create();
            ps.Runspace = runspace;

            // AddScript, not AddCommand + property access. Reading
            // forest.Properties["GlobalCatalogs"] out of the returned PSObject yields an empty
            // value in this runspace -- measured, and it silently produced a ":3268" server that
            // Get-ADGroup accepted while quietly falling back to the local domain. Projecting to
            // a string inside PowerShell returns the host correctly.
            ps.AddScript("(Get-ADForest -ErrorAction Stop).GlobalCatalogs | Select-Object -First 1");

            var host = ps.Invoke().FirstOrDefault(o => o is not null)?.ToString();
            ps.Commands.Clear();

            if (!string.IsNullOrWhiteSpace(host))
            {
                // Cache the SUCCESS only. See the remarks: caching a failure permanently
                // degrades the picker to local-domain-only.
                _globalCatalog = $"{host}:3268";
                _globalCatalogProbed = true;
                return _globalCatalog;
            }

            _logger.LogWarning("Forest returned no global catalog; this search covers only the local domain");
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not resolve a global catalog; this search covers only the local domain");
        }

        // Unresolved: return null WITHOUT marking probed, so the next search tries again.
        return null;
    }

    /// <summary>
    /// The DNS domain a distinguished name belongs to, from its DC= components:
    /// <c>CN=x,OU=y,DC=winroot,DC=analog,DC=com</c> -> <c>winroot.analog.com</c>.
    /// </summary>
    /// <remarks>
    /// Pure and internal so the parsing is testable without a directory. Returns null rather than
    /// guessing when there are no DC components - the caller shows no domain instead of a wrong
    /// one.
    /// </remarks>
    internal static string? DnsDomainFromDn(string? distinguishedName)
    {
        if (string.IsNullOrWhiteSpace(distinguishedName))
            return null;

        var parts = new List<string>();
        foreach (var raw in distinguishedName.Split(','))
        {
            var seg = raw.Trim();
            if (seg.StartsWith("DC=", StringComparison.OrdinalIgnoreCase) && seg.Length > 3)
                parts.Add(seg[3..]);
        }

        return parts.Count == 0 ? null : string.Join('.', parts);
    }

    private List<ADSearchResult> ExecuteSearch(string term, string objectKind, int maxResults)
    {
        var escaped = ProtectedPrincipalService.EscapeLdapFilter(term);
        var results = new List<ADSearchResult>();

        var runspace = GetOrCreateRunspace();
        using var ps = PowerShell.Create();
        ps.Runspace = runspace;

        if (objectKind is "User" or "Any")
        {
            var userFilter = $"(|(displayName=*{escaped}*)(sAMAccountName=*{escaped}*)(userPrincipalName=*{escaped}*)(mail=*{escaped}*))";

            ps.AddCommand("Get-ADUser")
              .AddParameter("LDAPFilter", userFilter)
              .AddParameter("Properties", new[] { "DisplayName", "DistinguishedName", "SamAccountName", "UserPrincipalName", "mail" })
              .AddParameter("ResultSetSize", maxResults)
              .AddParameter("ErrorAction", "Stop");

            var users = ps.Invoke();
            ps.Commands.Clear();

            foreach (var obj in users)
            {
                results.Add(new ADSearchResult(
                    DisplayName: obj.Properties["DisplayName"]?.Value?.ToString() ?? "",
                    DistinguishedName: obj.Properties["DistinguishedName"]?.Value?.ToString() ?? "",
                    SamAccountName: obj.Properties["SamAccountName"]?.Value?.ToString(),
                    UserPrincipalName: obj.Properties["UserPrincipalName"]?.Value?.ToString(),
                    Email: obj.Properties["mail"]?.Value?.ToString(),
                    ObjectType: "User"));
            }

            if (ps.HadErrors)
            {
                var errMsg = ps.Streams.Error.FirstOrDefault()?.Exception?.Message ?? "Get-ADUser search failed";
                _logger.LogWarning("AD user search had errors: {Error}", errMsg);
                ps.Streams.Error.Clear();
            }
        }

        if (objectKind is "Group" or "Any")
        {
            var groupFilter = $"(|(displayName=*{escaped}*)(sAMAccountName=*{escaped}*)(mail=*{escaped}*))";

            ps.AddCommand("Get-ADGroup")
              .AddParameter("LDAPFilter", groupFilter)
              .AddParameter("Properties", new[] { "DisplayName", "DistinguishedName", "SamAccountName", "mail", "objectSid" })
              .AddParameter("ResultSetSize", maxResults)
              .AddParameter("ErrorAction", "Stop");

            // Search the whole forest, not just this domain - otherwise WINROOT groups cannot be
            // picked at all. Null when no catalog could be resolved, which leaves the previous
            // local-domain behavior intact rather than failing the search.
            //
            // The StartsWith guard is not defensive padding: a failed host lookup produced the
            // string ":3268", which Get-ADGroup ACCEPTS and then quietly serves from the local
            // domain - the exact bug being fixed, reintroduced silently. Never pass a
            // server string that is only a port.
            //
            // At the catalog the base is stated empty (AtGlobalCatalog); the local-domain fallback keeps its domain's base.
            var catalog = ResolveGlobalCatalog(runspace);
            if (catalog is not null && !catalog.StartsWith(':'))
                ps.AddParameter("Server", catalog).AddParameter("SearchBase", AtGlobalCatalog);

            var groups = ps.Invoke();
            ps.Commands.Clear();

            foreach (var obj in groups)
            {
                results.Add(new ADSearchResult(
                    DisplayName: obj.Properties["DisplayName"]?.Value?.ToString() ?? obj.Properties["Name"]?.Value?.ToString() ?? "",
                    DistinguishedName: obj.Properties["DistinguishedName"]?.Value?.ToString() ?? "",
                    SamAccountName: obj.Properties["SamAccountName"]?.Value?.ToString(),
                    UserPrincipalName: null,
                    Email: obj.Properties["mail"]?.Value?.ToString(),
                    ObjectType: "Group",
                    // SecurityIdentifier.ToString() yields the canonical "S-1-5-21-..." form, which
                    // is what section access stores and what IsInRole resolves.
                    ObjectSid: obj.Properties["objectSid"]?.Value?.ToString(),
                    // A forest-wide search returns groups from several domains, so a bare name is
                    // ambiguous in the picker exactly as it was on the admin page. Derived from the
                    // DN because it is already present - no extra round-trip per row.
                    DnsDomain: DnsDomainFromDn(obj.Properties["DistinguishedName"]?.Value?.ToString())));
            }

            if (ps.HadErrors)
            {
                var errMsg = ps.Streams.Error.FirstOrDefault()?.Exception?.Message ?? "Get-ADGroup search failed";
                _logger.LogWarning("AD group search had errors: {Error}", errMsg);
                ps.Streams.Error.Clear();
            }
        }

        // Deliberately NOT part of "Any" - see the remarks on Search. An OU suggestion is only
        // wanted where an OU is being picked.
        if (objectKind is "OU")
        {
            // Matched on name and DN: an operator either recalls what the OU is called, or is
            // pasting/refining a path they already have.
            var ouFilter = $"(&(objectClass=organizationalUnit)(|(name=*{escaped}*)(distinguishedName=*{escaped}*)))";

            ps.AddCommand("Get-ADOrganizationalUnit")
              .AddParameter("LDAPFilter", ouFilter)
              .AddParameter("Properties", new[] { "Name", "DistinguishedName" })
              .AddParameter("ResultSetSize", maxResults)
              .AddParameter("ErrorAction", "Stop");

            var ous = ps.Invoke();
            ps.Commands.Clear();

            foreach (var obj in ous)
            {
                if (obj is null)
                    continue;

                results.Add(new ADSearchResult(
                    // "Name", not "DisplayName" - Get-ADOrganizationalUnit does not return the
                    // latter, and reading it yields a blank suggestion label. Guarded by
                    // ADDirectoryLiveTests.Search_Ou_MapsNameAndDistinguishedName.
                    DisplayName: obj.Properties["Name"]?.Value?.ToString() ?? "",
                    DistinguishedName: obj.Properties["DistinguishedName"]?.Value?.ToString() ?? "",
                    SamAccountName: null,
                    UserPrincipalName: null,
                    Email: null,
                    ObjectType: "OU"));
            }

            if (ps.HadErrors)
            {
                var errMsg = ps.Streams.Error.FirstOrDefault()?.Exception?.Message ?? "Get-ADOrganizationalUnit search failed";
                _logger.LogWarning("AD OU search had errors: {Error}", errMsg);
                ps.Streams.Error.Clear();
            }
        }

        // Sort by DisplayName, then cap to maxResults (relevant when objectKind is "Any"
        // and both user + group results are combined)
        results.Sort((a, b) => string.Compare(a.DisplayName, b.DisplayName, StringComparison.OrdinalIgnoreCase));

        if (results.Count > maxResults)
            results = results.GetRange(0, maxResults);

        return results;
    }

    // psl-7. The session the availability probe opens. A TEST SEAM - the class is sealed, so a property rather than
    // a virtual (AdSiteDirectory.WorkerScheduler's shape): a test hands back a session whose Import-Module is a local
    // function. Production builds the session the probe always did.
    internal Func<Runspace> CreateProbeRunspace { get; init; } = DirectorySessionPool.DefaultRunspace;

    private void ProbeAvailability()
    {
        try
        {
            using var runspace = CreateProbeRunspace();
            runspace.Open();

            using var ps = PowerShell.Create();
            ps.Runspace = runspace;

            ActiveDirectoryModuleImport.Import(ps);

            // psl-7: the import's throw is its failure, reported by the catch below. The HadErrors check that stood
            // here could not see that error under Stop, and marked the directory unavailable only for a record
            // written past the preference, with the module loaded.
            lock (_availabilityLock) { _isAvailable = true; }
            _logger.LogInformation("ActiveDirectory module loaded successfully. AD autocomplete is available.");
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex,
                "ActiveDirectory module is not available. AD autocomplete will be disabled. " +
                "Ensure RSAT Active Directory tools are installed.");
            lock (_availabilityLock) { _isAvailable = false; }
        }
    }
}

/// <summary>
/// The three answers an existence check can give. The distinction between <see cref="NotFound"/>
/// and <see cref="Unavailable"/> is the point of the type: one means the operator mistyped, the
/// other means retry later, and reporting the first when the second is true tells an admin their
/// correct entry was a typo during an outage.
/// </summary>
public enum DirectoryLookupOutcome
{
    /// <summary>The directory answered and the object exists.</summary>
    Found,

    /// <summary>The directory answered and no such object exists. An affirmative absence.</summary>
    NotFound,

    /// <summary>The lookup could not be performed. NOT evidence of absence.</summary>
    Unavailable
}

/// <summary>
/// The result of an existence check. <see cref="Match"/> is populated only when
/// <see cref="Outcome"/> is <see cref="DirectoryLookupOutcome.Found"/>.
/// </summary>
public sealed record DirectoryValidationResult(
    DirectoryLookupOutcome Outcome,
    ADSearchResult? Match,
    bool Ambiguous = false);

/// <summary>
/// Represents a single Active Directory search result for autocomplete display.
/// </summary>
/// <param name="DisplayName">The object's display name.</param>
/// <param name="DistinguishedName">Full LDAP distinguished name.</param>
/// <param name="SamAccountName">Pre-Windows 2000 logon name (may be null for groups without one).</param>
/// <param name="UserPrincipalName">UPN (users only, null for groups).</param>
/// <param name="Email">Primary email address if set.</param>
/// <param name="ObjectType">"User" or "Group".</param>
/// <param name="ObjectSid">
/// The object's security identifier, populated for group results. Optional with a null default so
/// the many existing construction sites are unaffected; a caller needing an identity must treat
/// null as "no SID available" rather than falling back to a name.
/// </param>
/// <param name="DnsDomain">
/// The DNS domain the object came from (e.g. <c>winroot.analog.com</c>), for group results from a
/// forest-wide search. Null when unknown - a picker showing several domains must then omit the
/// label rather than assume the local one.
/// </param>
/// <param name="EmployeeId">
/// The user's <c>employeeID</c>, populated by the forest-wide single-user lookups
/// (<see cref="ADDirectorySearchService.FindUserByEmployeeId"/> and
/// <see cref="ADDirectorySearchService.FindUserByLogonName"/>), which request it. Optional with a
/// null default, the precedent <paramref name="ObjectSid"/> set, so the existing construction sites
/// are unaffected. From those lookups null means the user carries none; from anywhere else it
/// means the attribute was not read, and must not be taken for an answer.
/// </param>
public sealed record ADSearchResult(
    string DisplayName,
    string DistinguishedName,
    string? SamAccountName,
    string? UserPrincipalName,
    string? Email,
    string ObjectType,
    string? ObjectSid = null,
    string? DnsDomain = null,
    string? ObjectGuid = null,
    string? EmployeeId = null)
{
    /// <summary>
    /// The NetBIOS-style label to show beside a name (<c>ANALOG</c>, <c>WINROOT</c>), or null.
    /// </summary>
    /// <remarks>
    /// Derived from <see cref="DnsDomain"/>'s first label, uppercased. That matches this forest,
    /// where ANALOG is ad.analog.com and WINROOT is winroot.analog.com, and it matches what
    /// Windows returns from a SID translation - the form used everywhere else in the app.
    ///
    /// It is a display convention, not an authority: NetBIOS names can in principle differ from
    /// the first DNS label. Nothing authorization-related reads this; the SID is the identity.
    /// Resolving the true NetBIOS name would need a CN=Partitions lookup per row, which is not
    /// worth a directory round-trip for a label in a dropdown.
    /// </remarks>
    public string? NetBiosDomain =>
        string.IsNullOrWhiteSpace(DnsDomain) ? null : DnsDomain.Split('.')[0].ToUpperInvariant();
}
