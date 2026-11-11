using System.Security.Claims;
using ExchangeAdminWeb.Modules;
using ExchangeAdminWeb.Services;
using ExchangeAdminWeb.Services.Storage;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using static ExchangeAdminWeb.Services.ProtectedPrincipalServicing;

namespace ExchangeAdminWeb.Tests;

/// <summary>
/// The protected-principal gate for a write to an Entra user (<see cref="ProtectedPrincipalServicing.ForCloudUserAsync"/>), end
/// to end over the real protection service, the stand-in forest and a stand-in Graph. The user it is given lives in the other
/// domain of the forest and has no Exchange recipient: resolved by its address it is found nowhere, so only the read of its
/// on-premises SID from Graph, bound at the global catalog, can find the account its protection rules name.
/// </summary>
public sealed class CloudUserProtectionTests : IDisposable
{
    internal const string FarUpn = "far@fabrikam.test";
    internal const string FarObjectId = "6a1d0c4e-2b3f-4a5b-8c6d-7e8f90a1b2c3";
    private const string FabrikamSid = "S-1-5-21-444444444-555555555-666666666";
    private const string ServicerSid = "S-1-5-21-1-2-3-4001";
    private const string Module = "RiskyUsers";
    private static readonly Guid StaffOuGuid = Guid.Parse("3c2b1a09-8f7e-4d6c-9b5a-4e3d2c1b0a99");

    private readonly ExchangeWriteHarness _h = new();
    private readonly SelfGrantDirectoryStandIn.Entry _far;
    private readonly IIdentityResolver _exchangeKnowsNobody = Substitute.For<IIdentityResolver>();

    public CloudUserProtectionTests()
    {
        _h.Forest.AddGroup("Fabrikam Domain Users", domainDn: SelfGrantDirectoryStandIn.OtherDomainDn, domainSid: FabrikamSid,
            rid: SelfGrantDirectoryStandIn.DomainUsersRid);
        _h.Forest.Add(new SelfGrantDirectoryStandIn.Entry
        {
            Dn = "OU=Staff," + SelfGrantDirectoryStandIn.OtherDomainDn,
            Class = "organizationalUnit",
            Guid = StaffOuGuid,
        });
        _far = _h.Forest.AddUser("far", upn: FarUpn, domainDn: SelfGrantDirectoryStandIn.OtherDomainDn, domainSid: FabrikamSid);
        _h.GraphSids[FarObjectId] = _far.Sid;
        _exchangeKnowsNobody.ResolveRecipientAsync(Arg.Any<string>()).Returns((ResolvedRecipient?)null);
    }

    public void Dispose() => _h.Dispose();

    private ProtectedPrincipalService Protection(ProtectedPrincipalConfig rules, IIdentityResolver? exchange = null)
    {
        _h.ProtectedValidator(exchange ?? _exchangeKnowsNobody, rules);
        return _h.ProtectedPrincipals!;
    }

    // A rule set that protects one account the tests never write.
    private static ProtectedPrincipalConfig SomeoneElseProtected() => new()
    {
        Users = ["someone@contoso.test"],
        UserIds = [$"{SelfGrantDirectoryStandIn.DomainSid}-9001|someone@contoso.test"],
    };

    private ProtectedPrincipalServicerService Servicers(bool grant = false)
    {
        var rows = new Dictionary<string, string[]> { [Module] = ["S-1-5-21-1-2-3-500"] };
        if (grant)
            rows[ProtectedPrincipalServicerService.SectionKeyFor(Module)] = [ServicerSid];
        var repository = new SectionAccessRepository(TestConfigStore.Create(_h.Dir));
        repository.SaveAll(rows);
        var env = Substitute.For<Microsoft.AspNetCore.Hosting.IWebHostEnvironment>();
        env.ContentRootPath.Returns(_h.Dir);
        return new ProtectedPrincipalServicerService(
            new SectionAccessService(_h.Config, NullLogger<SectionAccessService>.Instance, env, new ModuleCatalog(), repository),
            NullLogger<ProtectedPrincipalServicerService>.Instance);
    }

    private static readonly ClaimsPrincipal Servicer = new(new ClaimsIdentity(
        [new Claim(ClaimTypes.Name, "CONTOSO\\servicer"), new Claim(ClaimTypes.Role, ServicerSid)], "TestAuth"));

    private Task<CloudUserDecision> Decide(ProtectedPrincipalService protection, ProtectedPrincipalServicerService? servicers = null,
        ClaimsPrincipal? actingUser = null, string objectId = FarObjectId, string upn = FarUpn) =>
        ForCloudUserAsync(protection, servicers ?? Servicers(), objectId, upn, actingUser ?? _h.Operator, Module);

    // ----- a SID reported: the account holding it is checked, in its own domain -----

    [Fact]
    public async Task AProtectedUserRow_OnTheAccountInTheOtherDomain_Refuses()
    {
        var protection = Protection(new ProtectedPrincipalConfig { Users = [FarUpn], UserIds = [$"{_far.Sid}|{FarUpn}"] });

        var decision = await Decide(protection);

        Assert.Equal(CloudUserRefusal.Protected, decision.Refusal);
        Assert.Equal([$"User:{FarUpn}"], decision.MatchedRules);
        Assert.False(decision.Unresolved);
        Assert.Contains(_h.Forest.Searches,
            read => read == $"Get-ADObject {SelfGrantDirectoryStandIn.GlobalCatalogEndpoint} (objectSid={_far.Sid})");
    }

    [Fact]
    public async Task AProtectedGroupOfTheOtherDomain_HoldingTheAccount_Refuses()
    {
        var vips = _h.Forest.AddGroup("Fabrikam VIPs", domainDn: SelfGrantDirectoryStandIn.OtherDomainDn, domainSid: FabrikamSid,
            members: [_far]);
        var protection = Protection(new ProtectedPrincipalConfig { Groups = [vips.Sid!] });

        var decision = await Decide(protection);

        Assert.Equal(CloudUserRefusal.Protected, decision.Refusal);
        Assert.Contains($"Group:{vips.Sid}", decision.MatchedRules);
    }

    [Fact]
    public async Task AProtectedOu_HoldingTheAccount_Refuses()
    {
        var ouDn = "OU=Staff," + SelfGrantDirectoryStandIn.OtherDomainDn;
        var protection = Protection(new ProtectedPrincipalConfig
        {
            OrganizationalUnits = [ouDn],
            OuIds = [ProtectedPrincipalIdEntry.Format(StaffOuGuid.ToString(), ouDn)],
        });

        var decision = await Decide(protection);

        Assert.Equal(CloudUserRefusal.Protected, decision.Refusal);
        Assert.Equal([$"OU:{ouDn}"], decision.MatchedRules);
    }

    [Fact]
    public async Task AnAccountNoRuleNames_Proceeds_WithNoNote()
    {
        var other = _h.Forest.AddUser("other", upn: "other@fabrikam.test", domainDn: SelfGrantDirectoryStandIn.OtherDomainDn,
            domainSid: FabrikamSid);
        var protection = Protection(new ProtectedPrincipalConfig { Users = ["other@fabrikam.test"], UserIds = [$"{other.Sid}|other@fabrikam.test"] });

        var decision = await Decide(protection);

        Assert.True(decision.Allowed);
        Assert.Null(decision.ServicedNote);
        Assert.Equal(1, _h.DirectoryReadFetches);
    }

    [Fact]
    public async Task AnAuthorisedServicer_ProceedsOnAProtectedUser_WithTheNote()
    {
        var protection = Protection(new ProtectedPrincipalConfig { Users = [FarUpn], UserIds = [$"{_far.Sid}|{FarUpn}"] });

        var decision = await Decide(protection, Servicers(grant: true), Servicer);

        Assert.True(decision.Allowed);
        Assert.Contains("serviced by an authorised operator", decision.ServicedNote, StringComparison.Ordinal);
        Assert.Contains($"User:{FarUpn}", decision.ServicedNote, StringComparison.Ordinal);
        Assert.DoesNotContain("directory-unresolved", decision.ServicedNote, StringComparison.Ordinal);
    }

    [Fact]
    public async Task SomeoneOutsideTheServicerGroup_IsRefused()
    {
        var protection = Protection(new ProtectedPrincipalConfig { Users = [FarUpn], UserIds = [$"{_far.Sid}|{FarUpn}"] });

        var decision = await Decide(protection, Servicers(grant: true), _h.Operator);

        Assert.Equal(CloudUserRefusal.Protected, decision.Refusal);
        Assert.Null(decision.ServicedNote);
    }

    // ----- fail closed -----

    [Fact]
    public async Task ASyncedUserGraphGivesNoSidFor_Refuses_AsUnavailable()
    {
        _h.GraphSids[FarObjectId] = null;
        _h.GraphSyncFlags[FarObjectId] = true;
        var protection = Protection(SomeoneElseProtected());

        var decision = await Decide(protection);

        Assert.Equal(CloudUserRefusal.Unavailable, decision.Refusal);
        Assert.DoesNotContain(_h.Forest.Searches, read => read.Contains("(objectSid=", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ASyncFlagGraphDidNotAnswer_Refuses_AsUnavailable()
    {
        _h.GraphSids[FarObjectId] = null;
        var protection = Protection(SomeoneElseProtected());

        var decision = await Decide(protection);

        Assert.Equal(CloudUserRefusal.Unavailable, decision.Refusal);
    }

    [Fact]
    public async Task GraphNotAnswered_Refuses_AsUnavailable_WithNoReadBySid()
    {
        _h.GraphSids.Remove(FarObjectId);
        var protection = Protection(SomeoneElseProtected());

        var decision = await Decide(protection);

        Assert.Equal(CloudUserRefusal.Unavailable, decision.Refusal);
        Assert.Equal(1, _h.GraphSidReads);
        Assert.DoesNotContain(_h.Forest.Searches, read => read.Contains("(objectSid=", StringComparison.Ordinal));
    }

    [Fact]
    public async Task TheCatalogReadFailing_Refuses_AsUnavailable()
    {
        _h.Forest.Failures[$"Get-ADObject {SelfGrantDirectoryStandIn.GlobalCatalogEndpoint}"] = SelfGrantDirectoryStandIn.UnreachableServer;
        var protection = Protection(SomeoneElseProtected());

        var decision = await Decide(protection);

        Assert.Equal(CloudUserRefusal.Unavailable, decision.Refusal);
    }

    [Fact]
    public async Task ASidNoAccountHolds_Refuses_AsUnavailable()
    {
        _h.GraphSids[FarObjectId] = FabrikamSid + "-9999";
        var protection = Protection(SomeoneElseProtected());

        var decision = await Decide(protection);

        Assert.Equal(CloudUserRefusal.Unavailable, decision.Refusal);
    }

    [Fact]
    public async Task ASyncedUserWhoseSidNoAccountHolds_Refuses_AsUnavailable()
    {
        _h.GraphSids[FarObjectId] = FabrikamSid + "-9999";
        _h.GraphSyncFlags[FarObjectId] = true;
        var protection = Protection(SomeoneElseProtected());

        var decision = await Decide(protection);

        Assert.Equal(CloudUserRefusal.Unavailable, decision.Refusal);
    }

    [Fact]
    public async Task ANotSyncedUserWhoseSidNoAccountHolds_IsCheckedAsCloudOnly_AndProceeds()
    {
        _h.GraphSids[FarObjectId] = FabrikamSid + "-9999";
        _h.GraphSyncFlags[FarObjectId] = false;
        var protection = Protection(SomeoneElseProtected());

        var decision = await Decide(protection);

        Assert.True(decision.Allowed);
        Assert.True(decision.Unresolved);
    }

    [Fact]
    public async Task ANotSyncedUserWhoseSidNoAccountHolds_IsStillRefusedByALegacyExclusionOfItsObjectId()
    {
        _h.GraphSids[FarObjectId] = FabrikamSid + "-9999";
        _h.GraphSyncFlags[FarObjectId] = false;
        _h.ModuleConfig.SaveModuleConfig("MailboxPermissions", new Dictionary<string, string> { ["ExcludedUsers"] = FarObjectId });
        var protection = Protection(new ProtectedPrincipalConfig());

        var decision = await Decide(protection);

        Assert.Equal(CloudUserRefusal.Protected, decision.Refusal);
        Assert.Equal([$"LegacyExclusion:{FarObjectId}"], decision.MatchedRules);
    }

    [Fact]
    public async Task ANotSyncedUserWhoseSidAnAccountStillHolds_IsCheckedAsThatAccount()
    {
        _h.GraphSyncFlags[FarObjectId] = false;
        var protection = Protection(new ProtectedPrincipalConfig { Users = [FarUpn], UserIds = [$"{_far.Sid}|{FarUpn}"] });

        var decision = await Decide(protection);

        Assert.Equal(CloudUserRefusal.Protected, decision.Refusal);
        Assert.Equal([$"User:{FarUpn}"], decision.MatchedRules);
    }

    // ----- a SID reported, an account with no mail: the address it is known by is a name, never an object id -----

    [Fact]
    public async Task AnAccountWithNoMail_LabelledByItsObjectId_IsKnownByTheUpnGraphGives_SoAnExclusionOfThatUpnRefuses()
    {
        const string graphUpn = "far.renamed@fabrikam.test";
        _h.GraphUpns[FarObjectId] = graphUpn;
        ExcludeLegacy(graphUpn);
        var protection = Protection(new ProtectedPrincipalConfig());

        var decision = await Decide(protection, upn: FarObjectId);

        Assert.Equal(CloudUserRefusal.Protected, decision.Refusal);
        Assert.False(decision.Unresolved);
        Assert.Equal([$"LegacyExclusion:{graphUpn}"], decision.MatchedRules);
    }

    [Fact]
    public async Task AnAccountWithNoMail_LabelledByItsObjectId_WithNoUpnFromGraph_IsKnownByItsOwnUpn_NeverTheObjectId()
    {
        var protection = Protection(new ProtectedPrincipalConfig());

        var (principal, status, _) = await protection.ResolveCloudUserAsync(FarObjectId, FarObjectId);

        Assert.Equal(ProtectedPrincipalService.ResolutionStatus.Resolved, status);
        Assert.Equal(FarUpn, principal!.PrimarySmtpAddress);
        Assert.Equal(FarUpn, principal.UserPrincipalName);
        Assert.Equal(_far.Sid, principal.ObjectSid);
        Assert.Equal(FarObjectId, principal.EntraObjectId);
    }

    [Fact]
    public async Task AnAccountWithNoMailAndNoUpn_LabelledByItsObjectId_HasNoAddress_AndItsRulesStillApply()
    {
        var bare = _h.Forest.AddUser("bare", domainDn: SelfGrantDirectoryStandIn.OtherDomainDn, domainSid: FabrikamSid);
        _h.GraphSids[FarObjectId] = bare.Sid;
        var protection = Protection(new ProtectedPrincipalConfig { Users = ["bare"], UserIds = [$"{bare.Sid}|bare"] });

        var (principal, status, _) = await protection.ResolveCloudUserAsync(FarObjectId, FarObjectId);
        var decision = await Decide(protection, upn: FarObjectId);

        Assert.Equal(ProtectedPrincipalService.ResolutionStatus.Resolved, status);
        Assert.Null(principal!.PrimarySmtpAddress);
        Assert.Equal("", principal.UserPrincipalName);
        Assert.Equal(bare.Sid, principal.ObjectSid);
        Assert.Equal(CloudUserRefusal.Protected, decision.Refusal);
    }

    [Fact]
    public async Task TwoObjectsHoldingTheSid_Refuse_AsAmbiguous()
    {
        _h.Forest.Add(new SelfGrantDirectoryStandIn.Entry
        {
            Dn = "CN=twin,OU=Staff," + SelfGrantDirectoryStandIn.DomainDn,
            Class = "user",
            Sam = "twin",
            Sid = _far.Sid,
        });
        var protection = Protection(SomeoneElseProtected());

        var decision = await Decide(protection);

        Assert.Equal(CloudUserRefusal.Ambiguous, decision.Refusal);
    }

    [Theory]
    [InlineData("")]
    [InlineData("  ")]
    [InlineData("00000000-0000-0000-0000-000000000000")]
    public async Task ABlankUpn_Refuses_AsUnavailable_AskingNothing(string objectId)
    {
        var protection = Protection(SomeoneElseProtected());

        var decision = await Decide(protection, objectId: objectId, upn: " ");

        Assert.Equal(CloudUserRefusal.Unavailable, decision.Refusal);
        Assert.Equal(0, _h.GraphSidReads);
    }

    [Theory]
    [InlineData("")]
    [InlineData(" ")]
    public async Task ABlankUpn_WithAnObjectId_IsCheckedByThatObjectId_AndTheProtectedAccountRefuses(string upn)
    {
        var protection = Protection(new ProtectedPrincipalConfig { Users = [FarUpn], UserIds = [$"{_far.Sid}|{FarUpn}"] });

        var decision = await Decide(protection, upn: upn);

        Assert.Equal(CloudUserRefusal.Protected, decision.Refusal);
        Assert.Equal([$"User:{FarUpn}"], decision.MatchedRules);
        Assert.Equal(1, _h.GraphSidReads);
    }

    [Fact]
    public async Task ABlankUpn_WithAnObjectIdNoRuleNames_IsChecked_AndProceeds()
    {
        var protection = Protection(SomeoneElseProtected());

        var decision = await Decide(protection, upn: "");

        Assert.True(decision.Allowed);
        Assert.Equal(1, _h.GraphSidReads);
    }

    [Fact]
    public async Task ABlankUpn_WithAnObjectIdGraphCannotBeAskedAbout_Refuses_AsUnavailable()
    {
        _h.GraphSids.Remove(FarObjectId);
        var protection = Protection(SomeoneElseProtected());

        var decision = await Decide(protection, upn: "");

        Assert.Equal(CloudUserRefusal.Unavailable, decision.Refusal);
    }

    [Fact]
    public async Task AnAllZeroObjectId_WithAUpn_IsNoObjectId_AndTheUserIsReadFromGraphByThatUpn()
    {
        _h.GraphUsersByUpn[FarUpn] = FarObjectId;
        var protection = Protection(new ProtectedPrincipalConfig { Users = [FarUpn], UserIds = [$"{_far.Sid}|{FarUpn}"] });

        var decision = await Decide(protection, objectId: "00000000-0000-0000-0000-000000000000");

        Assert.Equal(CloudUserRefusal.Protected, decision.Refusal);
    }

    // ----- a write that names its user by UPN alone -----

    [Fact]
    public async Task AUserNamedByUpnAlone_IsReadFromGraphByThatUpn_AndItsAccountIsChecked()
    {
        _h.GraphUsersByUpn[FarUpn] = FarObjectId;
        var protection = Protection(new ProtectedPrincipalConfig { Users = [FarUpn], UserIds = [$"{_far.Sid}|{FarUpn}"] });

        var decision = await Decide(protection, objectId: "");

        Assert.Equal(CloudUserRefusal.Protected, decision.Refusal);
        Assert.Equal(1, _h.GraphSidReads);
    }

    [Fact]
    public async Task AUpnGraphHoldsNoUserFor_IsNotFound()
    {
        var protection = Protection(SomeoneElseProtected());

        var decision = await Decide(protection, objectId: "");

        Assert.Equal(CloudUserRefusal.NotFound, decision.Refusal);
        Assert.DoesNotContain(_h.Forest.Searches, read => read.Contains("(objectSid=", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ACloudOnlyUserNamedByUpnAlone_IsCheckedByTheObjectIdGraphGave()
    {
        _h.GraphUsersByUpn[FarUpn] = FarObjectId;
        _h.GraphSids[FarObjectId] = null;
        _h.GraphSyncFlags[FarObjectId] = false;
        _h.ModuleConfig.SaveModuleConfig("MailboxPermissions", new Dictionary<string, string> { ["ExcludedUsers"] = FarObjectId });
        var protection = Protection(new ProtectedPrincipalConfig());

        var decision = await Decide(protection, objectId: "");

        Assert.Equal(CloudUserRefusal.Protected, decision.Refusal);
        Assert.Equal([$"LegacyExclusion:{FarObjectId}"], decision.MatchedRules);
    }

    // ----- cloud-only: checked as the cloud-identity modules checked it -----

    private static IIdentityResolver ExchangeKnowsCloudOnly(string address, string? objectId)
    {
        var resolver = Substitute.For<IIdentityResolver>();
        resolver.ResolveRecipientAsync(Arg.Any<string>()).Returns((ResolvedRecipient?)null);
        resolver.ResolveRecipientAsync(address).Returns(
            new ResolvedRecipient(address, objectId, "UserMailbox", ExistsOnPrem: false, ExchangeGuid: Guid.NewGuid()));
        return resolver;
    }

    private void GraphSaysCloudOnly()
    {
        _h.GraphSids[FarObjectId] = null;
        _h.GraphSyncFlags[FarObjectId] = false;
    }

    private void ExcludeLegacy(string entry) =>
        _h.ModuleConfig.SaveModuleConfig("MailboxPermissions", new Dictionary<string, string> { ["ExcludedUsers"] = entry });

    [Fact]
    public async Task ACloudOnlyUserExchangeKnows_IsCheckedAsTheCloudOnlyRecipient_AndProceeds()
    {
        const string cloud = "cloud@contoso.test";
        GraphSaysCloudOnly();
        var exchange = ExchangeKnowsCloudOnly(cloud, FarObjectId.ToUpperInvariant());
        var protection = Protection(SomeoneElseProtected(), exchange);

        var decision = await Decide(protection, upn: cloud);

        Assert.True(decision.Allowed);
        Assert.False(decision.Unresolved);
        await exchange.Received().ResolveRecipientAsync(cloud);
    }

    [Fact]
    public async Task ACloudOnlyUserExchangeNamesUnderAnotherObjectId_Refuses_AsUnavailable()
    {
        const string cloud = "cloud@contoso.test";
        GraphSaysCloudOnly();
        var protection = Protection(SomeoneElseProtected(), ExchangeKnowsCloudOnly(cloud, "11111111-2222-4333-8444-555555555555"));

        var decision = await Decide(protection, upn: cloud);

        Assert.Equal(CloudUserRefusal.Unavailable, decision.Refusal);
    }

    [Fact]
    public async Task ACloudOnlyUserExchangeGivesNoObjectIdFor_IsStillRefusedByALegacyExclusionOfItsObjectId()
    {
        const string cloud = "cloud@contoso.test";
        GraphSaysCloudOnly();
        ExcludeLegacy(FarObjectId);
        var protection = Protection(new ProtectedPrincipalConfig(), ExchangeKnowsCloudOnly(cloud, null));

        var decision = await Decide(protection, upn: cloud);

        Assert.Equal(CloudUserRefusal.Protected, decision.Refusal);
        Assert.False(decision.Unresolved);
        Assert.Equal([$"LegacyExclusion:{FarObjectId}"], decision.MatchedRules);
    }

    [Fact]
    public async Task ACloudOnlyUserWhoseNameAnAccountInTheDefaultDomainCarries_IsStillRefusedByALegacyExclusionOfItsObjectId()
    {
        const string cloud = "cloud@contoso.test";
        GraphSaysCloudOnly();
        _h.Forest.AddUser("namesake", upn: cloud);
        ExcludeLegacy(FarObjectId);
        var protection = Protection(new ProtectedPrincipalConfig());

        var decision = await Decide(protection, upn: cloud);

        Assert.Equal(CloudUserRefusal.Protected, decision.Refusal);
        Assert.False(decision.Unresolved);
        Assert.Equal([$"LegacyExclusion:{FarObjectId}"], decision.MatchedRules);
    }

    [Fact]
    public async Task ACloudOnlyUserNobodyKnows_IsCheckedByItsUpnAndObjectId_SoALegacyExclusionByObjectIdRefuses()
    {
        _h.GraphSids[FarObjectId] = null;
        _h.GraphSyncFlags[FarObjectId] = false;
        _h.ModuleConfig.SaveModuleConfig("MailboxPermissions", new Dictionary<string, string> { ["ExcludedUsers"] = FarObjectId });
        var protection = Protection(new ProtectedPrincipalConfig());

        var decision = await Decide(protection);

        Assert.Equal(CloudUserRefusal.Protected, decision.Refusal);
        Assert.True(decision.Unresolved);
        Assert.Equal([$"LegacyExclusion:{FarObjectId}"], decision.MatchedRules);
    }

    // ----- cloud-only: the name the rules are compared against is the one Graph gives -----

    [Fact]
    public async Task ACloudOnlyUserLabelledByItsObjectId_IsCheckedByTheUpnGraphGives_SoAnExclusionOfThatUpnRefuses()
    {
        const string cloud = "cloud@contoso.test";
        GraphSaysCloudOnly();
        _h.GraphUpns[FarObjectId] = cloud;
        ExcludeLegacy(cloud);
        var protection = Protection(new ProtectedPrincipalConfig());

        var decision = await Decide(protection, upn: FarObjectId);

        Assert.Equal(CloudUserRefusal.Protected, decision.Refusal);
        Assert.Equal([$"LegacyExclusion:{cloud}"], decision.MatchedRules);
        Assert.Equal(1, _h.GraphSidReads);
    }

    [Fact]
    public async Task ACloudOnlyUserLabelledByAnotherName_IsCheckedByTheUpnGraphGives_AndResolvedByIt()
    {
        const string cloud = "cloud@contoso.test";
        GraphSaysCloudOnly();
        _h.GraphUpns[FarObjectId] = cloud;
        ExcludeLegacy(cloud);
        var exchange = ExchangeKnowsCloudOnly(cloud, FarObjectId);
        var protection = Protection(new ProtectedPrincipalConfig(), exchange);

        var decision = await Decide(protection, upn: "a label that is no address");

        Assert.Equal(CloudUserRefusal.Protected, decision.Refusal);
        Assert.False(decision.Unresolved);
        await exchange.Received().ResolveRecipientAsync(cloud);
        await exchange.DidNotReceive().ResolveRecipientAsync("a label that is no address");
    }

    [Fact]
    public async Task ACloudOnlyUserWithNoUpnFromGraph_LabelledByItsObjectId_IsCheckedByItsObjectIdAlone()
    {
        GraphSaysCloudOnly();
        ExcludeLegacy(FarObjectId);
        var exchange = ExchangeKnowsCloudOnly("cloud@contoso.test", FarObjectId);
        var protection = Protection(new ProtectedPrincipalConfig(), exchange);

        var (principal, status, unresolved) = await protection.ResolveCloudUserAsync(FarObjectId, FarObjectId.ToUpperInvariant());
        var decision = await Decide(protection, upn: FarObjectId.ToUpperInvariant());

        Assert.Equal(ProtectedPrincipalService.ResolutionStatus.Resolved, status);
        Assert.True(unresolved);
        Assert.Equal("", principal!.UserPrincipalName);
        Assert.Null(principal.PrimarySmtpAddress);
        Assert.Equal(FarObjectId, principal.EntraObjectId);
        Assert.Equal(CloudUserRefusal.Protected, decision.Refusal);
        Assert.True(decision.Unresolved);
        Assert.Equal([$"LegacyExclusion:{FarObjectId}"], decision.MatchedRules);
        await exchange.DidNotReceive().ResolveRecipientAsync(Arg.Any<string>());
    }

    [Fact]
    public async Task ACloudOnlyUserWithNoUpnFromGraph_AndNoRuleNamingIt_Proceeds()
    {
        GraphSaysCloudOnly();
        var protection = Protection(SomeoneElseProtected());

        var decision = await Decide(protection, upn: FarObjectId);

        Assert.True(decision.Allowed);
        Assert.True(decision.Unresolved);
    }

    [Fact]
    public async Task ACloudOnlyUserNobodyKnows_ServicedNote_IsQualifiedDirectoryUnresolved()
    {
        _h.GraphSids[FarObjectId] = null;
        _h.GraphSyncFlags[FarObjectId] = false;
        _h.ModuleConfig.SaveModuleConfig("MailboxPermissions", new Dictionary<string, string> { ["ExcludedUsers"] = FarUpn });
        var protection = Protection(new ProtectedPrincipalConfig());

        var decision = await Decide(protection, Servicers(grant: true), Servicer);

        Assert.True(decision.Allowed);
        Assert.Contains("(directory-unresolved)", decision.ServicedNote, StringComparison.Ordinal);
    }
}
