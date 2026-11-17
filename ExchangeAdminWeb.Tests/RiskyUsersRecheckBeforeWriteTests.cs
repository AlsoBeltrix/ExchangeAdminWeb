using System.Net;
using ExchangeAdminWeb.Services;
using static ExchangeAdminWeb.Tests.RecheckBeforeWriteHarness;
using Page = ExchangeAdminWeb.Components.Pages.RiskyUsers;

namespace ExchangeAdminWeb.Tests;

/// <summary>
/// The Risky Users remediate grant is asked again after the protected-principal check, as the last thing awaited
/// before the write: an operator whose grant is withdrawn while that check runs sends nothing to Graph and is refused
/// as an operator without the grant is.
/// </summary>
/// <remarks>
/// The compiled page's ExecuteActionAsync, driven by reflection over the real <see cref="RiskyUsersService"/> and a
/// stand-in Graph that accepts the dismissal.
/// </remarks>
public sealed class RiskyUsersRecheckBeforeWriteTests : IDisposable
{
    private const string Policy = "RiskyUsersRemediate";
    private const string Dismiss = "POST /identityProtection/riskyUsers/dismiss";

    private readonly RecheckBeforeWriteHarness _h = new();

    public void Dispose() => _h.Dispose();

    private static RiskyUser Jo() => new()
    {
        Id = "6a7b8c9d-0e1f-4a2b-8c3d-4e5f60718293",
        UserPrincipalName = "jo.doe@contoso.com",
        UserDisplayName = "Jo Doe",
        RiskLevel = "high",
        RiskState = "atRisk",
    };

    // Withdrawn either way: the grant taken away, or the circuit revoked - which only an ask that reads the operator
    // afresh can see.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task GrantWithdrawnWhileTheProtectionCheckRan_SendsNothing_AndRecordsTheRefusal(bool byRevokingTheCircuit)
    {
        var page = PageWithATicket();
        _h.DuringTheProtectionCheck = () => _h.Withdraw(byRevokingTheCircuit);

        await Call(page, "ExecuteActionAsync", Jo(), RiskyUserAction.Dismiss);

        Assert.Empty(_h.Graph.Requests);
        Assert.Equal([Policy, ProtectionCheck, Policy], _h.Asked);

        var row = Assert.Single(_h.AuditRows());
        Assert.Equal("RiskyUsers_Dismiss", Text(row, "action"));
        Assert.Equal("RiskyUsers", Text(row, "category"));
        Assert.Equal("Failed", Text(row, "result"));
        Assert.Equal(Jo().UserPrincipalName, Text(row, "target"));
        Assert.Equal(Ticket, Text(row, "ticket"));
        Assert.Equal("Authorization denied - RiskyUsersRemediate", Text(row, "error"));

        var (success, message) = Shown(page);
        Assert.False(success);
        Assert.Equal("Authorization denied. Remediation requires the Risky Users Remediate permission.", message);
        Assert.Equal(0, _h.AdminNotifications());
    }

    // The service's own ask: the grant goes while the service is getting its Graph token, after both of the page's
    // asks have passed. Nothing is sent, and the refusal is the one an operator without the grant gets.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task GrantWithdrawnWhileTheServiceGotItsToken_SendsNothing_AndRecordsTheRefusal(bool byRevokingTheCircuit)
    {
        var page = PageWithATicket();
        _h.Graph.OnTokenRequest = () => _h.Withdraw(byRevokingTheCircuit);

        await Call(page, "ExecuteActionAsync", Jo(), RiskyUserAction.Dismiss);

        Assert.Empty(_h.Graph.Requests);
        Assert.Equal(1, _h.Graph.TokenRequests);
        Assert.Equal([Policy, ProtectionCheck, Policy, Policy], _h.Asked);

        var row = Assert.Single(_h.AuditRows());
        Assert.Equal("RiskyUsers_Dismiss", Text(row, "action"));
        Assert.Equal("Failed", Text(row, "result"));
        Assert.Equal(Jo().UserPrincipalName, Text(row, "target"));
        Assert.Equal(Ticket, Text(row, "ticket"));
        Assert.Equal("Authorization denied - RiskyUsersRemediate", Text(row, "error"));

        var (success, message) = Shown(page);
        Assert.False(success);
        Assert.Equal("Authorization denied. Remediation requires the Risky Users Remediate permission.", message);
        Assert.Equal(0, _h.AdminNotifications());
    }

    // The order is the rule: the token is in hand before the last ask, and only the request follows it.
    [Fact]
    public async Task GrantHeldThroughout_IsAskedLastWithTheTokenInHand_AndTheDismissalIsSent()
    {
        var page = PageWithATicket();

        await Call(page, "ExecuteActionAsync", Jo(), RiskyUserAction.Dismiss);

        Assert.Equal(
            [$"ask {Policy}", ProtectionCheck, $"ask {Policy}", StandInGraph.TokenRequest, $"ask {Policy}", Dismiss],
            _h.Sequence);

        var row = Assert.Single(_h.AuditRows());
        Assert.Equal("RiskyUsers_Dismiss", Text(row, "action"));
        Assert.Equal("Success", Text(row, "result"));
        Assert.True(Shown(page).Success, Shown(page).Message);
        Assert.Equal(1, _h.AdminNotifications());
    }

    // A grant that cannot be read is a refusal like any other - nothing was sent - and not a failed action: one row
    // in the shared piece's words, and no mail. Whichever ask it is: the page's two, or the service's.
    [Theory]
    [InlineData("first")]
    [InlineData("second")]
    [InlineData("service")]
    public async Task AGrantThatCannotBeRead_IsRefused_SendsNothing_AndMailsNobody(string atWhichAsk)
    {
        var page = PageWithATicket();
        const string unreadable = "the section access store could not be read";
        switch (atWhichAsk)
        {
            case "first":
                _h.PermissionUnreadable = unreadable;
                break;
            case "second":
                _h.DuringTheProtectionCheck = () => _h.PermissionUnreadable = unreadable;
                break;
            default:
                _h.Graph.OnTokenRequest = () => _h.PermissionUnreadable = unreadable;
                break;
        }

        await Call(page, "ExecuteActionAsync", Jo(), RiskyUserAction.Dismiss);

        Assert.Empty(_h.Graph.Requests);
        var row = Assert.Single(_h.AuditRows());
        Assert.Equal("RiskyUsers_Dismiss", Text(row, "action"));
        Assert.Equal("Failed", Text(row, "result"));
        Assert.Equal(AuthorizationRecheck.UnreadableNothingWritten, Text(row, "error"));
        var (success, message) = Shown(page);
        Assert.False(success);
        Assert.Equal(AuthorizationRecheck.UnreadableNothingWritten, message);
        Assert.Equal(0, _h.AdminNotifications());
    }

    /// <summary>The verdict the page shows for the user's row.</summary>
    private static (bool Success, string Message) Shown(Page page)
    {
        var outcomes = (System.Collections.IDictionary)typeof(Page)
            .GetField("rowOutcomes", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!.GetValue(page)!;
        var outcome = outcomes[Jo().Id]!;
        return ((bool)outcome.GetType().GetProperty("Success")!.GetValue(outcome)!,
            (string)outcome.GetType().GetProperty("Message")!.GetValue(outcome)!);
    }

    private Page PageWithATicket()
    {
        _h.Graph[Dismiss] = (HttpStatusCode.NoContent, "");

        var page = new Page();
        _h.Inject(page);
        SetProperty(page, "RiskyUsersService", new RiskyUsersService(() => Task.FromResult<GraphTokenClient?>(_h.GraphClient())));
        SetField(page, "actionTicket", Ticket);
        return page;
    }
}
