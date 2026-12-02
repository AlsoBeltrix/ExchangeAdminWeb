using System.Reflection;
using System.Security.Claims;
using ExchangeAdminWeb.Models;
using ExchangeAdminWeb.Services;
using ExchangeAdminWeb.Services.Progress;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using GmPage = ExchangeAdminWeb.Components.Pages.GroupManagement;

namespace ExchangeAdminWeb.Tests;

/// <summary>
/// The pages that write on-premises Active Directory only end the result of a write that changed something with the
/// sentence that the cloud shows it only after the next directory sync - and never the result of a write that failed,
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
        var line = OnPremisesSyncNote.Line("the group is");

        Assert.Equal(
            "This change was made in on-premises Active Directory only: if the group is synced to the cloud, the cloud shows it only after the next directory sync.",
            line);
        Assert.Equal("Done.", OnPremisesSyncNote.After("Done.", changed: false, "the group is"));
        Assert.Equal("Done. " + line, OnPremisesSyncNote.After("Done.", changed: true, "the group is"));
    }

    // ---- AD Group Management ----------------------------------------------------------------

    private static readonly string GroupLine = OnPremisesSyncNote.Line("the group is");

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
        SetProperty(page, "Logger", NullLogger<GmPage>.Instance);
        SetProperty(page, "Progress", _progress);
        SetProperty(page, "Tickets", new TicketGate(DormantServiceNow()));
        SetField(page, "currentUser", "CONTOSO\\operator");
        SetField(page, "clientIpAddress", "10.0.0.5");
        await Invoke(page, "SelectGroup", Finance);
        return page;
    }

    private sealed class GmGroups(PermissionResult answer) : GroupManagementService(null!, null!, null!, NullLogger<GroupManagementService>.Instance)
    {
        public override Task<List<GroupInfo>> SearchGroupsAsync(string searchTerm) => Task.FromResult(new List<GroupInfo>());

        public override Task<TargetProtectionCheck> CheckTargetProtectionAsync(
            string groupIdentity, string? samAccountName, ClaimsPrincipal? actingUser) =>
            Task.FromResult(new TargetProtectionCheck(false, null, null));

        public override Task<GroupMemberList> GetMembersAsync(string groupIdentity, ClaimsPrincipal? actingUser, string? samAccountName = null) =>
            Task.FromResult(new GroupMemberList { GroupName = "refreshed", Members = [Jo] });

        public override Task<PermissionResult> AddMemberAsync(string groupIdentity, string member, ClaimsPrincipal? actingUser, string? samAccountName = null, string? memberDn = null) =>
            Task.FromResult(answer);

        public override Task<PermissionResult> RemoveMemberAsync(string groupIdentity, string member, ClaimsPrincipal? actingUser, string? samAccountName = null, string? memberObjectGuid = null, string? memberDnHint = null) =>
            Task.FromResult(answer);
    }

    // ---- harness ----------------------------------------------------------------------------

    private static AuthenticationStateProvider Authentication()
    {
        var authState = Substitute.For<AuthenticationStateProvider>();
        authState.GetAuthenticationStateAsync().Returns(new AuthenticationState(
            new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.Name, "CONTOSO\\operator")], "Negotiate"))));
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
