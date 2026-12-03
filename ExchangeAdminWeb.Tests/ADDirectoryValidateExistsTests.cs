using ExchangeAdminWeb.Services;
using Microsoft.Extensions.Logging.Abstractions;

namespace ExchangeAdminWeb.Tests;

/// <summary>
/// Guards <see cref="ADDirectorySearchService.ValidateExists"/> - the existence check the
/// Protected Principals admin page gates new entries on
/// (docs/ProtectedPrincipalInputValidation-Plan.md).
///
/// Two properties are load-bearing:
///
/// 1. A lookup that could not run reports Unavailable, never NotFound. The two drive opposite
///    operator messages - "check the name" versus "AD unreachable, try again later" - so
///    collapsing them tells an admin their correct entry was a typo during an outage. This is
///    why the method exists at all instead of reusing Search, which returns an empty list for
///    unavailable, throttle timeout, exception and short term alike.
///
/// 2. The filter is exact-match, not the autocomplete's wildcard. Search would let `jdoe`
///    validate against `jdoe2` and report a nonexistent account as real.
///
/// The directory call itself needs a live AD, so these cover the decision helpers it defers to
/// plus the outcome the service returns when AD is absent (the CI condition).
/// </summary>
/// <remarks>
/// psl-10. No test here talks to a live directory, so the class is not in LiveDirectoryCollection, whose rule is that such a
/// class must not join. The one that searched - <see cref="Search_AllObjectKindsIncludingOu_DoNotThrow"/>, through the
/// production probe, which imports the real module and, where it loads, searches the live directory - takes psl-8's stand-in
/// (<see cref="ADDirectorySearchServiceTests.CreateService"/>). <see cref="CreateService"/> below is still the production
/// probe's service, and only the blank-input and short-term tests use it: both return before the probe. A test that needs
/// the directory belongs on the stand-in, or in ADDirectoryLiveTests.
/// </remarks>
public class ADDirectoryValidateExistsTests
{
    private static ADDirectorySearchService CreateService()
        => new(NullLogger<ADDirectorySearchService>.Instance);

    // ---- absence vs failure --------------------------------------------------
    //
    // Asserted against ClassifyOutcome rather than ValidateExists. A test that drives the public
    // method can only observe the unavailable path on a machine with no working AD, so on a
    // developer box with RSAT it would skip and pass vacuously - which is exactly what happened
    // when this suite was first written, and the non-vacuity probe caught it.

    [Theory]
    [InlineData(ADDirectorySearchService.ValidationStep.DirectoryUnavailable)]
    [InlineData(ADDirectorySearchService.ValidationStep.ThrottleTimeout)]
    [InlineData(ADDirectorySearchService.ValidationStep.LookupThrew)]
    [InlineData(ADDirectorySearchService.ValidationStep.CmdletReportedErrors)]
    public void ClassifyOutcome_LookupDidNotComplete_IsUnavailable_NeverNotFound(
        ADDirectorySearchService.ValidationStep step)
    {
        // THE fail-closed case. Each of these is a question the directory never answered.
        // Reporting NotFound would tell an admin their correct entry was a typo during an outage,
        // and the refusal message would send them chasing a mistake they did not make.
        Assert.Equal(DirectoryLookupOutcome.Unavailable, ADDirectorySearchService.ClassifyOutcome(step));
    }

    [Fact]
    public void ClassifyOutcome_QueryRanAndFoundNothing_IsNotFound()
    {
        // The one and only path from the directory to NotFound: a query that actually completed.
        Assert.Equal(
            DirectoryLookupOutcome.NotFound,
            ADDirectorySearchService.ClassifyOutcome(ADDirectorySearchService.ValidationStep.CompletedWithNoResults));
    }

    [Fact]
    public void ClassifyOutcome_QueryRanAndFoundSomething_IsFound()
    {
        Assert.Equal(
            DirectoryLookupOutcome.Found,
            ADDirectorySearchService.ClassifyOutcome(ADDirectorySearchService.ValidationStep.CompletedWithResults));
    }

    [Fact]
    public void ClassifyOutcome_BlankInput_IsNotFound_NotUnavailable()
    {
        // Blank never reaches the directory, so "AD is down" would be wrong in the other
        // direction - the entry really is invalid and the operator should be told so.
        Assert.Equal(
            DirectoryLookupOutcome.NotFound,
            ADDirectorySearchService.ClassifyOutcome(ADDirectorySearchService.ValidationStep.BlankInput));
    }

    [Fact]
    public void ClassifyOutcome_EveryStepIsClassified()
    {
        // A step added later without a mapping falls into the `_` arm and becomes Unavailable.
        // That default is safe, but it should be a decision rather than an oversight, so this
        // fails loudly if the enum grows.
        var steps = Enum.GetValues<ADDirectorySearchService.ValidationStep>();
        Assert.Equal(7, steps.Length);

        foreach (var step in steps)
            Assert.True(Enum.IsDefined(ADDirectorySearchService.ClassifyOutcome(step)));
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData(null)]
    public void ValidateExists_BlankInput_IsNotFound_WithoutConsultingTheDirectory(string? identity)
    {
        // Drives the real public method: blank must short-circuit before any directory call, so
        // this assertion holds whether or not the host has AD.
        var result = CreateService().ValidateExists(identity!, "User");

        Assert.Equal(DirectoryLookupOutcome.NotFound, result.Outcome);
        Assert.Null(result.Match);
    }

    // ---- exact-match filters -------------------------------------------------

    [Fact]
    public void BuildExactMatchFilter_User_MirrorsTheProtectionEnginesFilter()
    {
        // Must accept exactly the identity forms ResolveViaActiveDirectory resolves, or an entry
        // could validate and then never match at enforcement time.
        var filter = ADDirectorySearchService.BuildExactMatchFilter("jdoe@contoso.com", "User");

        Assert.Equal(
            "(|(userPrincipalName=jdoe@contoso.com)(mail=jdoe@contoso.com)(sAMAccountName=jdoe@contoso.com))",
            filter);
    }

    [Fact]
    public void BuildExactMatchFilter_Group_CoversDnCnAndSamAccountName()
    {
        var filter = ADDirectorySearchService.BuildExactMatchFilter("VR Staff", "Group");

        Assert.Equal(
            "(|(distinguishedName=VR Staff)(cn=VR Staff)(sAMAccountName=VR Staff)(name=VR Staff))",
            filter);
    }

    [Fact]
    public void BuildExactMatchFilter_Ou_MatchesOnDnOnly()
    {
        // CheckOuMatches is a DN suffix comparison, so only a DN is meaningful for an OU.
        var filter = ADDirectorySearchService.BuildExactMatchFilter("OU=Tier0,DC=contoso,DC=com", "OU");

        Assert.Equal("(distinguishedName=OU=Tier0,DC=contoso,DC=com)", filter);
    }

    [Theory]
    [InlineData("User")]
    [InlineData("Group")]
    [InlineData("OU")]
    public void BuildExactMatchFilter_NeverEmitsAWildcard(string objectKind)
    {
        // The autocomplete's substring filter would let `jdoe` validate against `jdoe2`. A
        // literal asterisk in the input must be escaped, not passed through as a matcher.
        var filter = ADDirectorySearchService.BuildExactMatchFilter("jdoe", objectKind);
        Assert.DoesNotContain("*", filter);

        var withStar = ADDirectorySearchService.BuildExactMatchFilter("jd*e", objectKind);
        Assert.DoesNotContain("*", withStar);
        Assert.Contains("\\2a", withStar);
    }

    [Fact]
    public void BuildExactMatchFilter_EscapesLdapMetacharacters()
    {
        var filter = ADDirectorySearchService.BuildExactMatchFilter("a(b)c", "User");

        Assert.Contains("\\28", filter);
        Assert.Contains("\\29", filter);
    }

    [Fact]
    public void BuildExactMatchFilter_UnknownObjectKind_FallsBackToTheUserFilter()
    {
        // Defensive: a caller passing an unrecognized kind must not produce an unbounded filter.
        var filter = ADDirectorySearchService.BuildExactMatchFilter("jdoe", "Nonsense");

        Assert.StartsWith("(|(userPrincipalName=", filter);
        Assert.DoesNotContain("*", filter);
    }

    // ---- DOMAIN\ prefix handling ---------------------------------------------

    [Theory]
    [InlineData("CONTOSO\\jdoe", "jdoe")]
    [InlineData("contoso\\VR Staff", "VR Staff")]
    [InlineData("jdoe", "jdoe")]
    [InlineData("jdoe@contoso.com", "jdoe@contoso.com")]
    [InlineData("  CONTOSO\\jdoe  ", "jdoe")]
    public void NormalizeIdentity_StripsTheDomainPrefix(string input, string expected)
    {
        // The admin page invites DOMAIN\username, but no AD attribute stores that form. Without
        // stripping, a legitimate CONTOSO\Admins entry would be refused as nonexistent.
        Assert.Equal(expected, ADDirectorySearchService.NormalizeIdentity(input));
    }

    [Theory]
    [InlineData("OU=Sales\\, East,DC=contoso,DC=com")]
    [InlineData("CN=VIP\\, Tier0,OU=Groups,DC=contoso,DC=com")]
    [InlineData("CN=Doe\\, Jane,OU=Users,DC=contoso,DC=com")]
    public void NormalizeIdentity_DnWithEscapedComma_IsNotTreatedAsADomainPrefix(string dn)
    {
        // Review finding ppv-2. A backslash inside a DN escapes a comma - legal AD, and exactly
        // what the group and OU pickers store. Stripping through it turned
        // "OU=Sales\, East,DC=contoso,DC=com" into ", East,DC=contoso,DC=com", so a valid entry
        // was refused as nonexistent and a saved one was badged stale.
        Assert.Equal(dn, ADDirectorySearchService.NormalizeIdentity(dn));
    }

    [Theory]
    [InlineData("OU=Sales\\, East,DC=contoso,DC=com", "OU")]
    [InlineData("CN=VIP\\, Tier0,OU=Groups,DC=contoso,DC=com", "Group")]
    public void BuildExactMatchFilter_DnWithEscapedComma_KeepsTheWholeDn(string dn, string kind)
    {
        var filter = ADDirectorySearchService.BuildExactMatchFilter(dn, kind);

        // The whole DN survives to the filter (LDAP-escaped), rather than only the tail after
        // the escape character.
        Assert.Contains(ProtectedPrincipalService.EscapeLdapFilter(dn), filter);
    }

    [Fact]
    public void NormalizeIdentity_TrailingBackslash_KeepsTheOriginal()
    {
        // Stripping would leave an empty term, and an empty exact-match filter matches every
        // object - turning a malformed entry into a confident "exists".
        Assert.Equal("CONTOSO\\", ADDirectorySearchService.NormalizeIdentity("CONTOSO\\"));
    }

    [Fact]
    public void BuildExactMatchFilter_DomainQualifiedGroup_SearchesTheBareName()
    {
        var filter = ADDirectorySearchService.BuildExactMatchFilter("CONTOSO\\VR Staff", "Group");

        Assert.Contains("(cn=VR Staff)", filter);
        Assert.DoesNotContain("CONTOSO", filter);
    }

    // ---- OU search (slice 3) -------------------------------------------------

    [Theory]
    [InlineData("User")]
    [InlineData("Group")]
    [InlineData("OU")]
    [InlineData("Any")]
    public void Search_AllObjectKindsIncludingOu_DoNotThrow(string objectKind)
    {
        // OU routes to Get-ADOrganizationalUnit rather than Get-ADUser/Get-ADGroup, so it needs
        // its own smoke coverage; the existing suite only knew about User/Group/Any.
        // psl-10. On psl-8's stand-in, which checks the directory unavailable and its one import before handing the service
        // over: every kind, OU included, answers nothing and throws nothing - the fail-soft contract, on every host. It used
        // the production probe, which searched the live directory wherever the module loads.
        var results = ADDirectorySearchServiceTests.CreateService().Search("test search term", objectKind);
        Assert.Empty(results);
    }

    [Theory]
    [InlineData("User")]
    [InlineData("Group")]
    [InlineData("OU")]
    [InlineData("Any")]
    public void Search_EachObjectKind_ReachesItsCommand(string objectKind)
    {
        // psl-11. The theory above proves the unavailable path only - Search returns at its availability guard - so a
        // regression in the command each kind runs would ship green. Here the directory is AVAILABLE, on stand-ins
        // (ADDirectorySearchServiceTests.AvailableStandInService, no directory): each kind runs its command and only its
        // own - a group through the forest's global catalog, "Any" users and groups but never OUs - and maps the answer.
        var calls = new List<string>();
        var svc = ADDirectorySearchServiceTests.AvailableStandInService(calls);

        var results = svc.Search("test search term", objectKind);

        var catalog = $"Get-ADGroup|{ADDirectorySearchServiceTests.StandInGlobalCatalog}:3268";
        Assert.Equal(objectKind switch
        {
            "User" => ["Get-ADUser"],
            "Group" => ["Get-ADForest", catalog],
            "OU" => ["Get-ADOrganizationalUnit"],
            _ => new[] { "Get-ADUser", "Get-ADForest", catalog },
        }, calls);
        Assert.Equal(objectKind switch
        {
            "User" => ["User"],
            "Group" => ["Group"],
            "OU" => ["OU"],
            _ => new[] { "Group", "User" },
        }, results.Select(r => r.ObjectType).OrderBy(t => t, StringComparer.Ordinal));
        if (objectKind == "OU")
        {
            // The OU's label is its Name - Get-ADOrganizationalUnit returns no DisplayName - as ADDirectoryLiveTests guards
            // against the real cmdlet where a directory is reachable.
            var ou = Assert.Single(results);
            Assert.Equal("Test Rooms", ou.DisplayName);
            Assert.Equal("OU=Test Rooms,DC=example,DC=test", ou.DistinguishedName);
        }
        if (objectKind is "Group" or "Any")
            Assert.Equal("example.test", Assert.Single(results, r => r.ObjectType == "Group").DnsDomain);
    }

    // ---- kd-55: the existence check itself, on the available stand-in --------------------------------
    // ValidateExists is what the Protected Principals admin page gates new entries on, and until psl-11 opened the search
    // session nothing here could run it: the tests above cover its decision helpers and the unavailable path. These run the
    // real method on the stand-in (ADDirectorySearchServiceTests.AvailableStandInService, no directory): the command each
    // kind asks, what it maps back, and - the distinction the class exists for - an absence reported as NotFound.

    [Theory]
    [InlineData("User", "Get-ADUser|" + ADDirectorySearchServiceTests.StandInGlobalCatalog + ":3268", "Alex Doe", "CN=Alex Doe,OU=Staff,DC=example,DC=test")]
    [InlineData("Group", "Get-ADGroup|", "Finance Approvers", "CN=Finance Approvers,OU=Groups,DC=example,DC=test")]
    [InlineData("OU", "Get-ADOrganizationalUnit", "Test Rooms", "OU=Test Rooms,DC=example,DC=test")]
    public void ValidateExists_EachObjectKind_AsksItsCommand_AndMapsTheMatch(string objectKind, string call, string label, string dn)
    {
        var calls = new List<string>();
        var svc = ADDirectorySearchServiceTests.AvailableStandInService(calls);

        var result = svc.ValidateExists("Finance Approvers", objectKind);

        // ppi-s1: a user is looked up in the forest's global catalog, so it is found in whichever domain holds it.
        Assert.Equal(objectKind == "User" ? ["Get-ADForest", call] : [call], calls);
        Assert.Equal(DirectoryLookupOutcome.Found, result.Outcome);
        Assert.False(result.Ambiguous);
        var match = Assert.IsType<ADSearchResult>(result.Match);
        Assert.Equal(objectKind, match.ObjectType);
        Assert.Equal(label, match.DisplayName);
        Assert.Equal(dn, match.DistinguishedName);
        // Every entry stores its object's immutable identifier beside its label, so validation must return it: the
        // objectGUID of a group (a protected target) and of an OU, the objectSid of a user and of a group.
        Assert.Equal(objectKind switch
        {
            "Group" => ADDirectorySearchServiceTests.StandInGroupGuid,
            "OU" => ADDirectorySearchServiceTests.StandInOuGuid,
            _ => ADDirectorySearchServiceTests.StandInUserGuid,
        }, match.ObjectGuid);
        Assert.Equal(objectKind switch
        {
            "Group" => "S-1-5-21-1000000000-1000000000-1000000000-2001",
            "OU" => null,
            _ => ADDirectorySearchServiceTests.StandInUserSid,
        }, match.ObjectSid);
    }

    [Fact]
    public void ValidateExists_AUser_WithNoGlobalCatalog_IsUnavailable_NeverALocalSearch()
    {
        // ppi-s1 (plan A.3). Without a catalog the lookup cannot see the other domains, so a local search would answer
        // NotFound for a user who exists in one of them - telling the admin to check a name that is right.
        var calls = new List<string>();
        var svc = ADDirectorySearchServiceTests.AvailableStandInService(calls, catalog: "");

        var result = svc.ValidateExists("alex.doe@example.test", "User");

        Assert.Equal(DirectoryLookupOutcome.Unavailable, result.Outcome);
        Assert.DoesNotContain(calls, c => c.StartsWith("Get-ADUser", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("OU=Test Rooms,DC=winroot,DC=example,DC=test", "Get-ADOrganizationalUnit|winroot.example.test")]
    [InlineData("OU=Test Rooms,DC=example,DC=test", "Get-ADOrganizationalUnit|example.test")]
    public void ValidateExists_ADnShapedOu_InADomainTheForestKnows_IsAskedOfThatDomain(string identity, string call)
    {
        // ppi-s1 (plan A.3): an OU in another domain of the forest could not be entered while OUs were looked up in the
        // local domain only.
        var calls = new List<string>();
        var svc = ADDirectorySearchServiceTests.AvailableStandInService(calls);

        var result = svc.ValidateExists(identity, "OU");

        Assert.Equal(DirectoryLookupOutcome.Found, result.Outcome);
        Assert.Equal(["Get-ADRootDSE", "Get-ADObject", call], calls);
    }

    [Fact]
    public void ValidateExists_ADnShapedOu_InADomainTheForestDoesNotKnow_IsNotFound_AndNothingIsAskedOfIt()
    {
        // The live-proven contract (ADDirectoryLiveTests): a nonexistent DN under a bogus domain answers NotFound, never
        // Unavailable - routing the lookup to a host that does not exist would turn the affirmative absence into an outage.
        var calls = new List<string>();
        var svc = ADDirectorySearchServiceTests.AvailableStandInService(calls);

        var result = svc.ValidateExists("OU=NoSuchOu,DC=invalid,DC=example", "OU");

        Assert.Equal(DirectoryLookupOutcome.NotFound, result.Outcome);
        Assert.Equal(["Get-ADRootDSE", "Get-ADObject"], calls);
    }

    [Theory]
    [InlineData("User")]
    [InlineData("Group")]
    [InlineData("OU")]
    public void ValidateExists_NothingMatches_IsNotFound_NeverUnavailable(string objectKind)
    {
        // The query ran and answered nothing: an affirmative absence. Reported as Unavailable it would tell an admin to
        // retry later instead of checking the name - the inversion this method exists to prevent.
        var calls = new List<string>();
        var svc = ADDirectorySearchServiceTests.AvailableStandInService(calls, answers: "none");

        var result = svc.ValidateExists("Finance Approvers", objectKind);

        Assert.Equal(DirectoryLookupOutcome.NotFound, result.Outcome);
        Assert.Null(result.Match);
        // One lookup; a user's is preceded by the catalog discovery (ppi-s1).
        Assert.Single(calls, c => c != "Get-ADForest");
    }

    [Theory]
    [InlineData("CN=Finance Approvers,OU=Groups,DC=winroot,DC=example,DC=test", "winroot.example.test")]
    [InlineData("Finance Approvers", "")]
    public void ValidateExists_ADnShapedGroup_IsAskedOfItsOwnDomain(string identity, string server)
    {
        // pgwt-5: a DN names its owning domain and the default binding is the local one, so a forest-wide picker selection
        // revalidated here read as nonexistent. Only the Group kind routes, and only for a DN.
        var calls = new List<string>();
        var svc = ADDirectorySearchServiceTests.AvailableStandInService(calls);

        var result = svc.ValidateExists(identity, "Group");

        Assert.Equal(DirectoryLookupOutcome.Found, result.Outcome);
        Assert.Equal([$"Get-ADGroup|{server}"], calls);
    }

    // ---- the search base: a search sent to the global catalog states an empty one ---------------------------------------
    // With no base the AD cmdlets start at the server's default naming context - at the catalog, its own domain partition,
    // which does not hold another tree's objects. Every search sent to the catalog states the empty base, which Microsoft
    // documents as the search of every partition; a search sent to a domain, or to the local domain, states none.

    private const string AtCatalog = ADDirectorySearchServiceTests.StandInGlobalCatalog + ":3268";

    [Theory]
    [InlineData("User", new string[0])]
    [InlineData("Group", new[] { "Get-ADGroup|" + AtCatalog + "|[]" })]
    [InlineData("OU", new string[0])]
    [InlineData("Any", new[] { "Get-ADGroup|" + AtCatalog + "|[]" })]
    public void Search_AGroupSearchAtTheCatalog_StatesTheEmptyBase_AndNoOtherSearchStatesOne(string objectKind, string[] expected)
    {
        var bases = new List<string>();
        var svc = ADDirectorySearchServiceTests.AvailableStandInService([], bases: bases);

        svc.Search("test search term", objectKind);

        Assert.Equal(expected, bases);
    }

    [Fact]
    public void Search_WithNoCatalog_SearchesTheLocalDomain_WithItsOwnBase()
    {
        // The picker's fallback when no catalog resolves: an empty base sent to a domain is refused there.
        var calls = new List<string>();
        var bases = new List<string>();
        var svc = ADDirectorySearchServiceTests.AvailableStandInService(calls, catalog: "", bases: bases);

        svc.Search("test search term", "Group");

        Assert.Contains("Get-ADGroup|", calls);
        Assert.Empty(bases);
    }

    [Fact]
    public void ValidateExists_AUser_IsLookedUpAtTheCatalog_WithTheEmptyBase()
    {
        var bases = new List<string>();
        var svc = ADDirectorySearchServiceTests.AvailableStandInService([], bases: bases);

        Assert.Equal(DirectoryLookupOutcome.Found, svc.ValidateExists("alex.doe@example.test", "User").Outcome);
        Assert.Equal([$"Get-ADUser|{AtCatalog}|[]"], bases);
    }

    [Theory]
    [InlineData("CN=Finance Approvers,OU=Groups,DC=winroot,DC=example,DC=test", "Group", new string[0])]
    [InlineData("Finance Approvers", "Group", new string[0])]
    [InlineData("OU=Test Rooms,DC=winroot,DC=example,DC=test", "OU", new[] { "Get-ADObject||[CN=Partitions,CN=Configuration,DC=example,DC=test]" })]
    public void ValidateExists_AGroupOrOuAskedOfADomain_KeepsThatDomainsBase(string identity, string objectKind, string[] expected)
    {
        // Only the forest's crossRef read states a base, its own partitions container; the lookup itself states none.
        var bases = new List<string>();
        var svc = ADDirectorySearchServiceTests.AvailableStandInService([], bases: bases);

        Assert.Equal(DirectoryLookupOutcome.Found, svc.ValidateExists(identity, objectKind).Outcome);
        Assert.Equal(expected, bases);
    }

    [Fact]
    public void ValidateGroupSid_IsLookedUpAtTheCatalog_WithTheEmptyBase()
    {
        var calls = new List<string>();
        var bases = new List<string>();
        var svc = ADDirectorySearchServiceTests.AvailableStandInService(calls, bases: bases);

        var result = svc.ValidateGroupSid("S-1-5-21-1000000000-1000000000-1000000000-2001");

        Assert.Equal(DirectoryLookupOutcome.Found, result.Outcome);
        Assert.Equal("Group", result.Match?.ObjectType);
        Assert.Equal(["Get-ADForest", $"Get-ADObject|{AtCatalog}"], calls);
        Assert.Equal([$"Get-ADObject|{AtCatalog}|[]"], bases);
    }

    [Fact]
    public void ValidateExists_MoreThanOneMatch_IsFoundAndAmbiguous()
    {
        // pgwt-4: several matches still answer "it exists", and the caller that must store exactly one object is told.
        // kd-64: with the calls captured, as the cases above capture them - passing an empty list threw the one piece of
        // evidence away, so the case would have passed just as well had the query never run.
        var calls = new List<string>();
        var svc = ADDirectorySearchServiceTests.AvailableStandInService(calls, answers: "two");

        var result = svc.ValidateExists("Finance Approvers", "Group");

        Assert.Equal(["Get-ADGroup|"], calls);
        Assert.Equal(DirectoryLookupOutcome.Found, result.Outcome);
        Assert.True(result.Ambiguous);
    }

    [Fact]
    public void Search_OuTermTooShort_ReturnsEmpty()
    {
        // The 3-character minimum is a shared guard, but OU was added after it was written.
        Assert.Empty(CreateService().Search("ou", "OU"));
    }

    // ---- result shape --------------------------------------------------------

    [Fact]
    public void DirectoryValidationResult_FoundCarriesTheMatch()
    {
        var match = new ADSearchResult("John", "CN=John,DC=x", "jdoe", "jdoe@x.com", "jdoe@x.com", "User");
        var result = new DirectoryValidationResult(DirectoryLookupOutcome.Found, match);

        Assert.Equal(DirectoryLookupOutcome.Found, result.Outcome);
        Assert.Equal("CN=John,DC=x", result.Match!.DistinguishedName);
    }

    [Fact]
    public void DirectoryLookupOutcome_DistinguishesAbsenceFromFailure()
    {
        // Stated as a test because the whole design rests on these being separate values.
        Assert.NotEqual(DirectoryLookupOutcome.NotFound, DirectoryLookupOutcome.Unavailable);
    }
}
