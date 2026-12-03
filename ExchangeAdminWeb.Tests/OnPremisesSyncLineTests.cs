using System.Reflection;
using System.Security.Claims;
using ExchangeAdminWeb.Models;
using ExchangeAdminWeb.Services;
using ExchangeAdminWeb.Services.Progress;
using ExchangeAdminWeb.Services.SelfServiceGroups;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using AePage = ExchangeAdminWeb.Components.Pages.ADAttributeEditor;
using GmPage = ExchangeAdminWeb.Components.Pages.GroupManagement;
using LicPage = ExchangeAdminWeb.Components.Pages.LicensingUpdates;
using SsgPage = ExchangeAdminWeb.Components.Pages.SelfServiceGroups;

namespace ExchangeAdminWeb.Tests;

/// <summary>
/// The pages that write on-premises Active Directory only end the result of a write that changed something with the
/// sentence that the cloud shows it after the next sync if the directory sync covers it - and never the result of a write that failed,
/// changed nothing or was only partly done. The compiled pages' handlers are driven by reflection with stand-in
/// services; nothing reaches a directory.
/// </summary>
public sealed class OnPremisesSyncLineTests : IDisposable
{
    private const BindingFlags PrivateInstance = BindingFlags.Instance | BindingFlags.NonPublic;
    private const string Ticket = "INC0042";

    private readonly TempDir _temp = new();
    private readonly IConfiguration _config;
    private readonly AuditService _audit;
    private readonly ActivityProgressService _progress = new();

    public OnPremisesSyncLineTests()
    {
        _config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Audit:LogRoot"] = _temp.Path,
        }).Build();
        var log = new JsonlLogService(_config, NullLogger<JsonlLogService>.Instance);
        _audit = new AuditService(log, new OperationTraceService(_config, log));
    }

    public void Dispose()
    {
        _progress.Dispose();
        _temp.Dispose();
    }

    [Fact]
    public void TheSentence_IsConditional_AndNamesNoInterval()
    {
        const string line = OnPremisesSyncNote.Line;

        Assert.Equal(
            "This change was made in on-premises Active Directory only. If your directory sync covers it, the cloud shows it after the next sync.",
            line);
        Assert.Equal("Done.", OnPremisesSyncNote.After("Done.", changed: false));
        Assert.Equal("Done. " + line, OnPremisesSyncNote.After("Done.", changed: true));
    }

    // ---- AD Group Management ----------------------------------------------------------------

    private const string GroupLine = OnPremisesSyncNote.Line;

    private static readonly GroupInfo Finance = new()
    {
        Name = "Finance Team",
        Identity = "CN=Finance Team,OU=Groups,DC=contoso,DC=test",
        SamAccountName = "FinanceTeam",
    };

    private static readonly GroupMemberInfo Jo = new()
    {
        DisplayName = "Jo Doe",
        Email = "jo.doe@contoso.test",
        ObjectGuid = "3c4d5e6f-7081-92a3-b4c5-d6e7f8091a2b",
        DistinguishedName = "CN=Jo Doe,OU=Users,DC=contoso,DC=test",
        MemberKind = "User",
    };

    public static TheoryData<string> GmWrites() => new() { "AddMember", "RemoveMember", "RemoveSelectedAsync", "AddResolvedAsync" };

    [Theory]
    [MemberData(nameof(GmWrites))]
    public async Task Gm_AWriteThatChangedMembership_EndsWithTheSyncLine(string write)
    {
        var groups = new GmGroups(PermissionResult.Ok("Jo Doe changed in Finance Team (on-premises)."));
        var page = await GmPageFor(groups);

        await RunGm(page, write);

        var shown = Field<PermissionResult>(page, "opResult")!;
        Assert.True(shown.Success);
        Assert.EndsWith(" " + GroupLine, shown.Message, StringComparison.Ordinal);
    }

    [Theory]
    [MemberData(nameof(GmWrites))]
    public async Task Gm_AFailedWrite_DoesNotCarryTheSyncLine(string write)
    {
        var groups = new GmGroups(PermissionResult.Fail("The change could not be confirmed after writing. Reload the member list to check the current membership."));
        var page = await GmPageFor(groups);

        await RunGm(page, write);

        var shown = Field<PermissionResult>(page, "opResult")!;
        Assert.False(shown.Success);
        Assert.DoesNotContain("directory sync", shown.Message, StringComparison.Ordinal);
    }

    [Theory]
    [MemberData(nameof(GmWrites))]
    public async Task Gm_AWriteThatChangedNothing_DoesNotCarryTheSyncLine(string write)
    {
        var groups = new GmGroups(PermissionResult.NoChange("Jo Doe is already a member of Finance Team (on-premises)."));
        var page = await GmPageFor(groups);

        await RunGm(page, write);

        var shown = Field<PermissionResult>(page, "opResult")!;
        Assert.True(shown.Success);
        Assert.DoesNotContain("directory sync", shown.Message, StringComparison.Ordinal);
    }

    private static Task RunGm(GmPage page, string write)
    {
        SetField(page, "ticketNumber", Ticket);
        SetField(page, "newMember", Jo.Email);
        SetField(page, "memberList", new GroupMemberList { GroupName = Finance.Name, Members = [Jo] });
        Field<HashSet<string>>(page, "selectedGuids")!.Add(Jo.ObjectGuid);
        SetField(page, "resolution", new List<BulkIdentityList.Resolution>
        {
            new(new BulkIdentityList.Line(1, "jdoe"), BulkIdentityList.Status.Resolved,
                new BulkIdentityList.Candidate(Jo.DistinguishedName, "user", "jdoe", Jo.DisplayName,
                    Jo.Email, "jdoe", Jo.Email, Jo.ObjectGuid),
                ""),
        });
        return write == "RemoveMember" ? Invoke(page, write, Jo) : Invoke(page, write);
    }

    private async Task<GmPage> GmPageFor(GmGroups groups)
    {
        var page = new GmPage();
        SetProperty(page, "GroupService", groups);
        SetProperty(page, "Audit", _audit);
        SetProperty(page, "Email", Substitute.For<EmailService>(_config, NullLogger<EmailService>.Instance));
        SetProperty(page, "AuthStateProvider", Authentication());
        SetProperty(page, "AuthorizationService", Allowing());
        SetProperty(page, "Revocation", new ExchangeAdminWeb.Authorization.CircuitRevocation());
        SetProperty(page, "Logger", NullLogger<GmPage>.Instance);
        SetProperty(page, "Progress", _progress);
        SetProperty(page, "Tickets", new TicketGate(DormantServiceNow()));
        SetProperty(page, "ClientInfo", new ExchangeAdminWeb.Services.ClientInfoService { IpAddress = "10.0.0.5" });
        SetField(page, "currentUser", "CONTOSO\\operator");
        SetField(page, "clientIpAddress", "10.0.0.5");
        await Invoke(page, "SelectGroup", Finance);
        return page;
    }

    /// <summary>Answers each write with the next of <paramref name="answers"/>, the last one again once they run out.</summary>
    private sealed class GmGroups(params PermissionResult[] answers) : GroupManagementService(null!, null!, null!, NullLogger<GroupManagementService>.Instance)
    {
        private int _writes;

        private PermissionResult NextAnswer => answers[Math.Min(Interlocked.Increment(ref _writes) - 1, answers.Length - 1)];

        public override Task<List<GroupInfo>> SearchGroupsAsync(string searchTerm) => Task.FromResult(new List<GroupInfo>());

        public override Task<TargetProtectionCheck> CheckTargetProtectionAsync(
            string groupIdentity, string? samAccountName, ClaimsPrincipal? actingUser) =>
            Task.FromResult(new TargetProtectionCheck(false, null, null));

        public override Task<(Guid? Guid, string? Error)> BindGroupAsync(GroupInfo group) =>
            Task.FromResult<(Guid?, string?)>((Guid.Parse("6c1f3e2a-4b5d-4e6f-8a9b-0c1d2e3f4a5b"), null));

        public override Task<GroupMemberList> GetMembersAsync(string groupIdentity, ClaimsPrincipal? actingUser, string? samAccountName = null, Guid? groupObjectGuid = null) =>
            Task.FromResult(new GroupMemberList { GroupName = "refreshed", Members = [Jo] });

        public override Task<PermissionResult> AddMemberAsync(string groupIdentity, string member, ClaimsPrincipal? actingUser, string? samAccountName = null, string? memberDn = null, WritePermission? permission = null, Guid? groupObjectGuid = null, string? memberObjectGuid = null) =>
            Task.FromResult(NextAnswer);

        public override Task<PermissionResult> RemoveMemberAsync(string groupIdentity, string member, ClaimsPrincipal? actingUser, string? samAccountName = null, string? memberObjectGuid = null, string? memberDnHint = null, WritePermission? permission = null, Guid? groupObjectGuid = null) =>
            Task.FromResult(NextAnswer);
    }

    // ---- Self-Service Groups ----------------------------------------------------------------

    private static readonly ManageableGroup Owned = new()
    {
        ObjectGuid = "7a6b5c4d-3e2f-1a0b-9c8d-7e6f5a4b3c2d",
        DistinguishedName = "CN=Finance Team,OU=Groups,DC=contoso,DC=test",
        Name = "Finance Team",
        GroupType = "Security",
        CanManageMembers = true,
    };

    private static readonly GroupMember OwnedMember = new()
    {
        ObjectGuid = "1f2e3d4c-5b6a-7980-a1b2-c3d4e5f60718",
        DistinguishedName = "CN=Jo Doe,OU=Users,DC=contoso,DC=test",
        DisplayName = "Jo Doe",
        Identity = "jdoe",
        Kind = "User",
        IsRemovable = true,
    };

    public static TheoryData<string> SsgWrites() => new() { "ChangeMember", "RemoveListedMember", "RemoveSelectedAsync", "AddResolvedAsync" };

    [Theory]
    [MemberData(nameof(SsgWrites))]
    public async Task Ssg_AWriteThatChangedMembership_EndsWithTheSyncLine(string write)
    {
        var page = SsgPageFor(new SsgGroups(new MembershipChangeResult(
            PermissionResult.Ok("The user was added to the group."), "jdoe@contoso.test", "Jo Doe", IsSecurityGroup: false, MembershipChanged: true)));

        await RunSsg(page, write);

        var shown = Field<PermissionResult>(page, "changeResult")!;
        Assert.True(shown.Success);
        Assert.EndsWith(" " + GroupLine, shown.Message, StringComparison.Ordinal);
    }

    [Theory]
    [MemberData(nameof(SsgWrites))]
    public async Task Ssg_AFailedWrite_DoesNotCarryTheSyncLine(string write)
    {
        var page = SsgPageFor(new SsgGroups(MembershipChangeResult.From(
            PermissionResult.Fail("The change could not be confirmed after writing. Reload your groups to check the current membership."))));

        await RunSsg(page, write);

        var shown = Field<PermissionResult>(page, "changeResult")!;
        Assert.False(shown.Success);
        Assert.DoesNotContain("directory sync", shown.Message, StringComparison.Ordinal);
    }

    [Theory]
    [MemberData(nameof(SsgWrites))]
    public async Task Ssg_AWriteThatChangedNothing_DoesNotCarryTheSyncLine(string write)
    {
        // The service's own shape for "already a member": a success whose PermissionResult says changed, and
        // MembershipChanged false.
        var page = SsgPageFor(new SsgGroups(new MembershipChangeResult(
            PermissionResult.Ok("That user is already a member of the group."), "jdoe@contoso.test", "Jo Doe", IsSecurityGroup: false, MembershipChanged: false)));

        await RunSsg(page, write);

        var shown = Field<PermissionResult>(page, "changeResult")!;
        Assert.True(shown.Success);
        Assert.DoesNotContain("directory sync", shown.Message, StringComparison.Ordinal);
    }

    // ---- A batch counts what changed --------------------------------------------------------

    // "mixed": one row changed and two were already as asked; "changed": all three changed; "already": none needed to.
    public static TheoryData<string, string> Batches() => new()
    {
        { "AddResolvedAsync", "mixed" }, { "AddResolvedAsync", "changed" }, { "AddResolvedAsync", "already" },
        { "RemoveSelectedAsync", "mixed" }, { "RemoveSelectedAsync", "changed" }, { "RemoveSelectedAsync", "already" },
    };

    private static (int Changed, int Already) Counts(string batch) => batch switch
    {
        "mixed" => (1, 2),
        "changed" => (3, 0),
        _ => (0, 3),
    };

    // What the banner and the table title say of a batch of three: the rows that changed, and those already as asked apart.
    private static (string Banner, string Title) Expected(string write, string batch)
    {
        var (changed, already) = Counts(batch);
        var add = write == "AddResolvedAsync";
        var apart = already > 0 ? $", {already} {(add ? "already member(s)" : "already absent")}" : "";
        var banner = $"{changed} member(s) {(add ? "added to" : "removed from")} Finance Team{apart}." + (changed > 0 ? " " + GroupLine : "");
        var title = $"{(add ? "Add resolved" : "Remove selected")}: {changed} of 3 {(add ? "added" : "removed")}{apart}";
        return (banner, title);
    }

    [Theory]
    [MemberData(nameof(Batches))]
    public async Task Gm_ABatch_CountsTheRowsThatChanged_AndSaysTheAlreadySatisfiedApart(string write, string batch)
    {
        var (changed, already) = Counts(batch);
        var answers = Enumerable.Repeat(PermissionResult.Ok("Changed (on-premises)."), changed)
            .Concat(Enumerable.Repeat(PermissionResult.NoChange("Already as asked (on-premises)."), already)).ToArray();
        var page = await GmPageFor(new GmGroups(answers));
        var members = Three(i => new GroupMemberInfo
        {
            DisplayName = $"Member {i}",
            Email = $"member{i}@contoso.test",
            ObjectGuid = $"3c4d5e6f-7081-92a3-b4c5-d6e7f8091a2{i}",
            DistinguishedName = $"CN=Member {i},OU=Users,DC=contoso,DC=test",
            MemberKind = "User",
        });
        SetField(page, "ticketNumber", Ticket);
        SetField(page, "memberList", new GroupMemberList { GroupName = Finance.Name, Members = members });
        foreach (var member in members)
            Field<HashSet<string>>(page, "selectedGuids")!.Add(member.ObjectGuid);
        SetField(page, "resolution", members.Select((member, i) => new BulkIdentityList.Resolution(
            new BulkIdentityList.Line(i + 1, $"member{i}"), BulkIdentityList.Status.Resolved,
            new BulkIdentityList.Candidate(member.DistinguishedName, "user", $"member{i}", member.DisplayName,
                member.Email, $"member{i}", member.Email, member.ObjectGuid),
            "")).ToList());

        await Invoke(page, write);

        var (banner, title) = Expected(write, batch);
        var shown = Field<PermissionResult>(page, "opResult")!;
        Assert.True(shown.Success);
        Assert.Equal(banner, shown.Message);
        Assert.Equal(title, Field<string>(page, "bulkOutcomeTitle"));
    }

    [Theory]
    [MemberData(nameof(Batches))]
    public async Task Ssg_ABatch_CountsTheRowsThatChanged_AndSaysTheAlreadySatisfiedApart(string write, string batch)
    {
        var (changed, already) = Counts(batch);
        MembershipChangeResult Answer(bool membershipChanged) => new(
            PermissionResult.Ok(membershipChanged ? "Changed." : "Already as asked."), "member@contoso.test", "Member",
            IsSecurityGroup: false, MembershipChanged: membershipChanged);
        var page = SsgPageFor(new SsgGroups([.. Enumerable.Repeat(Answer(true), changed), .. Enumerable.Repeat(Answer(false), already)]));
        var members = Three(i => new GroupMember
        {
            ObjectGuid = $"1f2e3d4c-5b6a-7980-a1b2-c3d4e5f6071{i}",
            DistinguishedName = $"CN=Member {i},OU=Users,DC=contoso,DC=test",
            DisplayName = $"Member {i}",
            Identity = $"member{i}",
            Kind = "User",
            IsRemovable = true,
        });
        SetField(page, "selected", Owned);
        SetField(page, "groupMembers", members);
        foreach (var member in members)
            Field<HashSet<string>>(page, "selectedGuids")!.Add(member.ObjectGuid);
        SetField(page, "resolution", members.Select((member, i) => new BulkIdentityList.Resolution(
            new BulkIdentityList.Line(i + 1, member.Identity), BulkIdentityList.Status.Resolved,
            new BulkIdentityList.Candidate(member.DistinguishedName, "user", member.Identity, member.DisplayName,
                $"{member.Identity}@contoso.test", member.Identity, $"{member.Identity}@contoso.test", member.ObjectGuid),
            "")).ToList());

        await Invoke(page, write);

        var (banner, title) = Expected(write, batch);
        var shown = Field<PermissionResult>(page, "changeResult")!;
        Assert.True(shown.Success);
        Assert.Equal(banner, shown.Message);
        Assert.Equal(title, Field<string>(page, "bulkOutcomeTitle"));
    }

    private static List<T> Three<T>(Func<int, T> member) => [.. Enumerable.Range(0, 3).Select(member)];

    private static Task RunSsg(SsgPage page, string write)
    {
        SetField(page, "selected", Owned);
        SetField(page, "memberIdentity", "jdoe");
        SetField(page, "groupMembers", new List<GroupMember> { OwnedMember });
        Field<HashSet<string>>(page, "selectedGuids")!.Add(OwnedMember.ObjectGuid);
        SetField(page, "resolution", new List<BulkIdentityList.Resolution>
        {
            new(new BulkIdentityList.Line(1, "jdoe"), BulkIdentityList.Status.Resolved,
                new BulkIdentityList.Candidate(OwnedMember.DistinguishedName, "user", "jdoe", "Jo Doe",
                    "jdoe@contoso.test", "jdoe", "jdoe@contoso.test", OwnedMember.ObjectGuid),
                ""),
        });
        return write switch
        {
            "ChangeMember" => (Task)page.GetType().GetMethod(write, PrivateInstance)!.Invoke(page, [MembershipOperation.Add, null])!,
            "RemoveListedMember" => Invoke(page, write, OwnedMember),
            _ => Invoke(page, write),
        };
    }

    private SsgPage SsgPageFor(SsgGroups groups)
    {
        var page = new SsgPage();
        SetProperty(page, "GroupService", groups);
        SetProperty(page, "Audit", _audit);
        SetProperty(page, "Email", Substitute.For<EmailService>(_config, NullLogger<EmailService>.Instance));
        SetProperty(page, "AuthStateProvider", Authentication());
        SetProperty(page, "AuthorizationService", Allowing());
        SetProperty(page, "Revocation", new ExchangeAdminWeb.Authorization.CircuitRevocation());
        SetProperty(page, "Logger", NullLogger<SsgPage>.Instance);
        SetProperty(page, "Progress", _progress);
        SetProperty(page, "ClientInfo", new ExchangeAdminWeb.Services.ClientInfoService { IpAddress = "10.0.0.5" });
        SetField(page, "currentUser", "CONTOSO\\owner");
        SetField(page, "clientIpAddress", "10.0.0.5");
        SetField(page, "callerSid", "S-1-5-21-1000-2000-3000-1001");
        return page;
    }

    /// <summary>Answers each write with the next of <paramref name="answers"/>, the last one again once they run out.</summary>
    private sealed class SsgGroups(params MembershipChangeResult[] answers) : SelfServiceGroupService(null!, null!, null!, NullLogger<SelfServiceGroupService>.Instance)
    {
        private int _writes;

        private MembershipChangeResult NextAnswer => answers[Math.Min(Interlocked.Increment(ref _writes) - 1, answers.Length - 1)];

        public override Task<IReadOnlyList<GroupMember>> GetGroupMembersAsync(
            string callerSid, IReadOnlyCollection<string> callerGroupSids, IReadOnlyCollection<string> denyOnlySids, string groupObjectGuid) =>
            Task.FromResult<IReadOnlyList<GroupMember>>([OwnedMember]);

        public override Task<MembershipChangeResult> ChangeMemberAsync(
            string callerSid, string groupObjectGuid, string memberIdentity, MembershipOperation operation, ClaimsPrincipal? actingUser,
            WritePermission? permission = null) =>
            Task.FromResult(NextAnswer);

        public override Task<MembershipChangeResult> RemoveListedMemberAsync(
            string callerSid, string groupObjectGuid, string memberObjectGuid, ClaimsPrincipal? actingUser, string? memberDn = null,
            WritePermission? permission = null) =>
            Task.FromResult(NextAnswer);
    }

    // ---- AD Attribute Editor ----------------------------------------------------------------

    // The editor's real service over AttributeEditorHarness's in-memory directory: no domain is reached.

    [Fact]
    public async Task AttributeEditor_ASaveThatWroteAndReadBack_EndsWithTheSyncLine()
    {
        using var h = new AttributeEditorHarness();
        var alex = h.Ad.AddAlex();
        var page = AttributeEditorPageShowing(h, alex, new AttributeChange("title", "Job Title", "Analyst", "Lead Analyst"));

        await Invoke(page, "ConfirmSave");

        var shown = Field<(bool success, string message)?>(page, "operationResult")!.Value;
        Assert.True(shown.success);
        Assert.Single(h.Ad.Sets);
        Assert.EndsWith(" " + OnPremisesSyncNote.Line, shown.message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AttributeEditor_ASaveTheReadBackDoesNotConfirm_DoesNotCarryTheSyncLine()
    {
        using var h = new AttributeEditorHarness();
        var alex = h.Ad.AddAlex();
        h.Ad.SetChangesNothing = true;
        var page = AttributeEditorPageShowing(h, alex, new AttributeChange("title", "Job Title", "Analyst", "Lead Analyst"));

        await Invoke(page, "ConfirmSave");

        var shown = Field<(bool success, string message)?>(page, "operationResult")!.Value;
        Assert.False(shown.success);
        Assert.Single(h.Ad.Sets);
        Assert.DoesNotContain("directory sync", shown.message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AttributeEditor_ASaveWithNothingToChange_DoesNotCarryTheSyncLine()
    {
        using var h = new AttributeEditorHarness();
        var alex = h.Ad.AddAlex(title: "Lead Analyst");
        var page = AttributeEditorPageShowing(h, alex, new AttributeChange("title", "Job Title", "Analyst", "Lead Analyst"));

        await Invoke(page, "ConfirmSave");

        var shown = Field<(bool success, string message)?>(page, "operationResult")!.Value;
        Assert.True(shown.success);
        Assert.Empty(h.Ad.Sets);
        Assert.DoesNotContain("directory sync", shown.message, StringComparison.Ordinal);
    }

    private AePage AttributeEditorPageShowing(AttributeEditorHarness h, LocalAd.User user, params AttributeChange[] changes)
    {
        var granted = new HashSet<string>(StringComparer.Ordinal) { "ADAttributeEditor", "ADAttributeEditorLevel1" };
        var authorization = Substitute.For<IAuthorizationService>();
        authorization.AuthorizeAsync(Arg.Any<ClaimsPrincipal>(), Arg.Any<object?>(), Arg.Any<string>())
            .Returns(call => Task.FromResult(granted.Contains(call.ArgAt<string>(2))
                ? AuthorizationResult.Success()
                : AuthorizationResult.Failed()));
        var authState = Substitute.For<AuthenticationStateProvider>();
        authState.GetAuthenticationStateAsync().Returns(new AuthenticationState(AttributeEditorHarness.Operator()));

        var page = new AePage();
        SetProperty(page, "EditorService", h.Service);
        SetProperty(page, "Progress", _progress);
        SetProperty(page, "ProtectedPrincipalService", h.Protection);
        SetProperty(page, "Servicers", h.Servicers);
        SetProperty(page, "AuthStateProvider", authState);
        SetProperty(page, "AuthorizationService", authorization);
        SetProperty(page, "Revocation", new ExchangeAdminWeb.Authorization.CircuitRevocation());
        SetProperty(page, "Tickets", new TicketGate(TestServiceNow.Dormant()));
        SetProperty(page, "Email", h.Email);
        SetProperty(page, "Logger", NullLogger<AePage>.Instance);
        SetProperty(page, "ClientInfo", new ExchangeAdminWeb.Services.ClientInfoService { IpAddress = "10.0.0.5" });
        SetField(page, "currentUser", @"EXAMPLE\operator");
        SetField(page, "clientIpAddress", "10.0.0.5");
        SetField(page, "ticketNumber", Ticket);
        SetField(page, "lookupResult", new AttributeLookupResult(
            true, null, AttributeEditorHarness.PrincipalFor(user), "OnPremAD", false, null, null));
        SetField(page, "pendingChanges", changes.ToList());
        return page;
    }

    // ---- Licensing Updates ------------------------------------------------------------------

    public static TheoryData<int, int> LicensingRunsThatUpdatedNobody() => new() { { 0, 1 }, { 0, 0 } };

    [Fact]
    public async Task Licensing_ARunThatUpdatedAccounts_EndsWithTheSyncLine()
    {
        var page = LicensingPageFor(new Licensing(new LicenseBulkResult(true, null, 1, Succeeded: 1, Unchanged: 0, Protected: 0, Failed: 0,
            [new LicenseApplyRow("alice@contoso.test", "alice@contoso.test", "Success", "E1", "E3", null)])));

        await Invoke(page, "RunApply");

        var shown = Field<(bool success, string message)?>(page, "operationResult")!.Value;
        Assert.True(shown.success);
        Assert.EndsWith(" " + OnPremisesSyncNote.Line, shown.message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Licensing_ARunWithAFailedRow_DoesNotCarryTheSyncLine()
    {
        var page = LicensingPageFor(new Licensing(new LicenseBulkResult(false, "1 row(s) failed.", 2, Succeeded: 1, Unchanged: 0, Protected: 0, Failed: 1,
        [
            new LicenseApplyRow("alice@contoso.test", "alice@contoso.test", "Success", "E1", "E3", null),
            new LicenseApplyRow("bob@contoso.test", "bob@contoso.test", "Error", "E1", null, "Access is denied."),
        ])));

        await Invoke(page, "RunApply");

        var shown = Field<(bool success, string message)?>(page, "operationResult")!.Value;
        Assert.False(shown.success);
        Assert.DoesNotContain("directory sync", shown.message, StringComparison.Ordinal);
    }

    [Theory]
    [MemberData(nameof(LicensingRunsThatUpdatedNobody))]
    public async Task Licensing_ARunThatUpdatedNobody_DoesNotCarryTheSyncLine(int succeeded, int unchanged)
    {
        var page = LicensingPageFor(new Licensing(new LicenseBulkResult(true, null, 1, succeeded, unchanged, Protected: 1 - unchanged, Failed: 0, [])));

        await Invoke(page, "RunApply");

        var shown = Field<(bool success, string message)?>(page, "operationResult")!.Value;
        Assert.True(shown.success);
        Assert.DoesNotContain("directory sync", shown.message, StringComparison.Ordinal);
    }

    private LicPage LicensingPageFor(Licensing service)
    {
        var page = new LicPage();
        SetProperty(page, "LicenseService", service);
        SetProperty(page, "Progress", _progress);
        SetProperty(page, "Audit", _audit);
        SetProperty(page, "Email", Substitute.For<EmailService>(_config, NullLogger<EmailService>.Instance));
        SetProperty(page, "AuthStateProvider", Authentication());
        SetProperty(page, "AuthorizationService", Allowing());
        SetProperty(page, "Revocation", new ExchangeAdminWeb.Authorization.CircuitRevocation());
        SetProperty(page, "Tickets", new TicketGate(TestServiceNow.Dormant()));
        SetProperty(page, "Logger", NullLogger<LicPage>.Instance);
        SetProperty(page, "ClientInfo", new ExchangeAdminWeb.Services.ClientInfoService { IpAddress = "10.0.0.5" });
        SetField(page, "currentUser", "CONTOSO\\operator");
        SetField(page, "clientIpAddress", "10.0.0.5");
        SetField(page, "ticketNumber", Ticket);
        SetField(page, "previewResult", new LicensePreviewResult(true, null, "E3",
        [
            new LicensePreviewRow("alice@contoso.test",
                new ResolvedDirectoryPrincipal("AD", "Alice", "alice@contoso.test", "alice", "alice@contoso.test",
                    "CN=Alice,OU=Users,DC=contoso,DC=test", "5a5a5a5a-0000-4000-8000-000000000001", null),
                "E1", "E3", null),
        ]));
        return page;
    }

    private sealed class Licensing(LicenseBulkResult answer)
        : LicensingUpdatesService(null!, null!, null!, null!, null!, null!, NullLogger<LicensingUpdatesService>.Instance)
    {
        public override Task<LicenseBulkResult> ApplyCsvAsync(LicensePreviewResult preview, string ticket, string performedBy, string ip, ClaimsPrincipal? actingUser,
            WritePermission? permission = null) =>
            Task.FromResult(answer);
    }

    // ---- harness ----------------------------------------------------------------------------

    private static AuthenticationStateProvider Authentication()
    {
        var authState = Substitute.For<AuthenticationStateProvider>();
        authState.GetAuthenticationStateAsync().Returns(new AuthenticationState(
            new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.Name, "CONTOSO\\operator"), new Claim(ClaimTypes.PrimarySid, RecheckBeforeWriteHarness.OperatorSid)], "Negotiate"))));
        return authState;
    }

    private static IAuthorizationService Allowing()
    {
        var authorization = Substitute.For<IAuthorizationService>();
        authorization.AuthorizeAsync(Arg.Any<ClaimsPrincipal>(), Arg.Any<object?>(), Arg.Any<string>())
            .Returns(Task.FromResult(AuthorizationResult.Success()));
        return authorization;
    }

    private ServiceNowService DormantServiceNow()
    {
        var http = Substitute.For<IHttpClientFactory>();
        http.CreateClient(Arg.Any<string>()).Returns(_ => new HttpClient());
        return new ServiceNowService(_config, NullLogger<ServiceNowService>.Instance, http);
    }

    private static Task Invoke(object page, string method, params object[] args) =>
        (Task)page.GetType().GetMethod(method, PrivateInstance)!.Invoke(page, args.Length == 0 ? null : args)!;

    private static void SetProperty(object page, string name, object value) =>
        page.GetType().GetProperty(name, PrivateInstance)!.SetValue(page, value);

    private static void SetField(object page, string name, object? value) =>
        page.GetType().GetField(name, PrivateInstance)!.SetValue(page, value);

    private static T? Field<T>(object page, string name) =>
        (T?)page.GetType().GetField(name, PrivateInstance)!.GetValue(page);
}
