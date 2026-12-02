using System.Net;
using System.Reflection;
using ExchangeAdminWeb.Services;
using Microsoft.Extensions.Logging.Abstractions;
using static ExchangeAdminWeb.Tests.RecheckBeforeWriteHarness;
using Page = ExchangeAdminWeb.Components.Pages.NamedLocations;

namespace ExchangeAdminWeb.Tests;

/// <summary>
/// Each Named Locations write - create, update, delete - asks the operator's permission again as the last thing the
/// service awaits before the request, with its Graph client and token in hand: an operator whose permission goes after
/// the page's own ask sends nothing to Graph and is refused as an operator without it is; one whose permission cannot
/// be read at that moment is refused in the shared piece's words.
/// </summary>
/// <remarks>
/// The compiled page's handlers, driven by reflection over the real <see cref="NamedLocationsService"/>, the real Graph
/// client factory with a stand-in vault, and a stand-in Graph.
/// </remarks>
public sealed class NamedLocationsRecheckBeforeWriteTests : IDisposable
{
    private const BindingFlags PrivateInstance = BindingFlags.Instance | BindingFlags.NonPublic;
    private const string Policy = "NamedLocations";
    private const string LocationId = "7c1d2e3f-4a5b-6c7d-8e9f-a0b1c2d3e4f5";
    private const string Endpoint = "/identity/conditionalAccess/namedLocations";

    private static readonly NamedLocation Office = new()
    {
        Id = LocationId,
        DisplayName = "Head office",
        LocationType = NamedLocationType.Ip,
        IsTrusted = true,
        IpRanges = ["10.0.0.0/8"],
    };

    private readonly RecheckBeforeWriteHarness _h = new();

    public NamedLocationsRecheckBeforeWriteTests()
    {
        _h.Graph[$"POST {Endpoint}"] = (HttpStatusCode.Created, $$"""{"id":"{{LocationId}}"}""");
        _h.Graph[$"PATCH {Endpoint}/{LocationId}"] = (HttpStatusCode.NoContent, "");
        _h.Graph[$"DELETE {Endpoint}/{LocationId}"] = (HttpStatusCode.NoContent, "");
        _h.Graph[$"GET {Endpoint}"] = (HttpStatusCode.OK, """{"value":[]}""");
    }

    public void Dispose() => _h.Dispose();

    public static TheoryData<string, bool> WritesAndWithdrawals()
    {
        var data = new TheoryData<string, bool>();
        foreach (var write in new[] { "Create", "Update", "Delete" })
        {
            data.Add(write, false);
            data.Add(write, true);
        }

        return data;
    }

    public static TheoryData<string> Writes() => new() { "Create", "Update", "Delete" };

    // The permission goes while the service gets its Graph token, after the page's own ask has passed: nothing is sent,
    // and the refusal is the one an operator without the permission gets, marked as found at the re-check.
    [Theory]
    [MemberData(nameof(WritesAndWithdrawals))]
    public async Task PermissionWithdrawnWhileTheServiceGotItsToken_SendsNothing_AndRecordsTheRefusal(string write, bool byRevokingTheCircuit)
    {
        var page = PageFor();
        _h.Graph.OnTokenRequest = () => _h.Withdraw(byRevokingTheCircuit);

        await Run(page, write);

        Assert.Empty(_h.Graph.Requests);
        Assert.Equal(1, _h.Graph.TokenRequests);
        Assert.Equal([Policy, Policy], _h.Asked);

        var row = Assert.Single(_h.AuditRows());
        Assert.Equal($"NamedLocations_{write}", Text(row, "action"));
        Assert.Equal("Failed", Text(row, "result"));
        Assert.Equal(Ticket, Text(row, "ticket"));
        Assert.Equal("Authorization denied", Text(row, "error"));
        AssertRefusalRow(row, "Authorization", foundAtRecheck: true);

        var shown = Shown(page);
        Assert.False(shown.Success);
        Assert.Equal("Authorization denied.", shown.Message);
        Assert.Equal(0, _h.AdminNotifications());
    }

    // The circuit's own revocation mark is set while the service gets its token, and the operator the circuit holds still
    // passes the policy: only a page and a service that read the circuit's mark refuse. Nothing is sent.
    [Theory]
    [MemberData(nameof(Writes))]
    public async Task TheCircuitMarkedRevokedWhileTheServiceGotItsToken_SendsNothing_WhileTheOperatorStillPasses(string write)
    {
        var page = PageFor();
        _h.Graph.OnTokenRequest = _h.MarkTheCircuitRevoked;

        await Run(page, write);

        Assert.Empty(_h.Graph.Requests);
        Assert.True(_h.Permitted);

        var row = Assert.Single(_h.AuditRows());
        Assert.Equal($"NamedLocations_{write}", Text(row, "action"));
        Assert.Equal("Failed", Text(row, "result"));
        Assert.Equal("Authorization denied", Text(row, "error"));
        AssertRefusalRow(row, "Authorization", foundAtRecheck: true);
        Assert.Equal("Authorization denied.", Shown(page).Message);
    }

    // A permission that cannot be read is a refusal - nothing was sent - said as unreadable, not as a denial and not as
    // a failed write: one row, and no mail. At the page's ask or at the service's.
    [Theory]
    [MemberData(nameof(WritesAndWithdrawals))]
    public async Task APermissionThatCannotBeRead_IsRefused_SendsNothing_AndSaysSo(string write, bool atTheServicesAsk)
    {
        var page = PageFor();
        if (atTheServicesAsk)
            _h.Graph.OnTokenRequest = () => _h.PermissionStoreUnreadable = true;
        else
            _h.PermissionStoreUnreadable = true;

        await Run(page, write);

        Assert.Empty(_h.Graph.Requests);
        var row = Assert.Single(_h.AuditRows());
        Assert.Equal($"NamedLocations_{write}", Text(row, "action"));
        Assert.Equal("Failed", Text(row, "result"));
        Assert.Equal(AuthorizationRecheck.UnreadableNothingWritten, Text(row, "error"));
        AssertRefusalRow(row, "Authorization", foundAtRecheck: atTheServicesAsk);
        var shown = Shown(page);
        Assert.False(shown.Success);
        Assert.Equal(AuthorizationRecheck.UnreadableNothingWritten, shown.Message);
        Assert.Equal(0, _h.AdminNotifications());
    }

    // The order is the rule: the token is in hand before the service's ask, and only the request follows it.
    [Theory]
    [MemberData(nameof(Writes))]
    public async Task PermissionHeldThroughout_IsAskedLastWithTheTokenInHand_AndTheWriteIsSent(string write)
    {
        var page = PageFor();

        await Run(page, write);

        // The list is read again afterwards, on a client of its own.
        Assert.Equal(
            [$"ask {Policy}", StandInGraph.TokenRequest, $"ask {Policy}", RequestOf(write), StandInGraph.TokenRequest, $"GET {Endpoint}"],
            _h.Sequence);

        var row = Assert.Single(_h.AuditRows());
        Assert.Equal($"NamedLocations_{write}", Text(row, "action"));
        Assert.Equal("Success", Text(row, "result"));
        Assert.False(row.TryGetProperty("refusedAt", out _));
        var shown = Shown(page);
        Assert.True(shown.Success, shown.Message);
        Assert.Equal(1, _h.AdminNotifications());
    }

    private static string RequestOf(string write) => write switch
    {
        "Create" => $"POST {Endpoint}",
        "Update" => $"PATCH {Endpoint}/{LocationId}",
        _ => $"DELETE {Endpoint}/{LocationId}",
    };

    private static NamedLocationResult Shown(Page page) =>
        (NamedLocationResult?)typeof(Page).GetField("operationResult", PrivateInstance)!.GetValue(page)
        ?? throw new InvalidOperationException("the page showed no result");

    private Page PageFor()
    {
        var page = new Page();
        _h.Inject(page, checksPrincipals: false);
        SetProperty(page, "LocationService", new NamedLocationsService(NullLogger<NamedLocationsService>.Instance, _h.GraphClientsFor("NamedLocations")));
        SetField(page, "formTicketNumber", Ticket);
        return page;
    }

    private static Task Run(Page page, string write)
    {
        switch (write)
        {
            case "Create":
                SetField(page, "editingLocation", null);
                SetField(page, "formType", "ip");
                SetField(page, "formDisplayName", Office.DisplayName);
                SetField(page, "formIpRanges", "10.0.0.0/8");
                return Call(page, "SaveLocation");
            case "Update":
                SetField(page, "editingLocation", Office);
                SetField(page, "formDisplayName", Office.DisplayName);
                SetField(page, "formIpRanges", "10.0.0.0/8");
                return Call(page, "SaveLocation");
            default:
                return Call(page, "DeleteLocation", Office);
        }
    }
}
