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

    // The page opened under another account and the click refused at its first ask: the refusal row names the account the
    // ask read, not the page-load account.
    [Theory]
    [MemberData(nameof(Writes))]
    public async Task ARefusalAtTheFirstAsk_IsRecordedUnderTheAccountTheAskRead(string write)
    {
        var page = PageFor();
        RecheckBeforeWriteHarness.SetField(page, "currentUser", "CONTOSO\\opened-the-page");
        _h.Permitted = false;

        await Run(page, write);

        Assert.Empty(_h.Graph.Requests);
        var row = Assert.Single(_h.AuditRows());
        Assert.Equal("Failed", Text(row, "result"));
        Assert.Equal("operator", Text(row, "user"));
    }

    // ---- every row and mail of a write names the account its first ask read, with that account's address ------------

    // The page opened under one account and the write clicked under another, who is allowed: the row and the mail name the
    // account that clicked.
    [Theory]
    [MemberData(nameof(Writes))]
    public async Task AnAllowedWrite_ClickedUnderAnotherAccount_IsRecordedAndMailedUnderTheAccountThatClicked(string write)
    {
        var page = PageFor();
        ClickActorCases.OpenedByAnotherAccount(_h, page);

        await Run(page, write);

        Assert.True(Shown(page).Success, Shown(page).Message);
        Assert.NotEmpty(_h.AdminNotices());
        ClickActorCases.AssertEveryRecordNames(_h, ClickActorCases.Clicker, ClickActorCases.CircuitAddress);
    }

    // With no circuit address, each account with an address of its own: the row, allowed or refused, carries the address
    // of the account that clicked; with no account read, Unknown, never the page-opener's.
    [Theory]
    [InlineData("Create", true, false)]
    [InlineData("Delete", true, false)]
    [InlineData("Create", false, false)]
    [InlineData("Delete", false, true)]
    public async Task AWriteWithNoCircuitAddress_CarriesTheAddressOfTheAccountItNames(string write, bool allowed, bool readNoAccount)
    {
        var page = PageFor();
        ClickActorCases.OpenedByAnotherAccount(_h, page, noCircuitAddress: true);
        if (readNoAccount)
            _h.SignInWithoutAnAccountSid();
        _h.Permitted = allowed;

        await Run(page, write);

        Assert.Equal(allowed, Shown(page).Success);
        ClickActorCases.AssertEveryRecordNames(_h, readNoAccount ? null : ClickActorCases.Clicker,
            readNoAccount ? "Unknown" : ClickActorCases.ClickerAddress);
    }

    // The service's ask refuses after the circuit came to hold yet another account while it got its token: the refusal
    // is recorded under the account that clicked, with its address.
    [Theory]
    [MemberData(nameof(Writes))]
    public async Task ARefusalAtALaterAsk_AfterTheAccountChangedAgain_IsRecordedUnderTheAccountThatClicked(string write)
    {
        var page = PageFor();
        ClickActorCases.OpenedByAnotherAccount(_h, page, noCircuitAddress: true);
        _h.Graph.OnTokenRequest = () => _h.SignInAs(ClickActorCases.Other, ClickActorCases.OtherSid);

        await Run(page, write);

        Assert.Empty(_h.Graph.Requests);
        AssertRefusalRow(Assert.Single(_h.AuditRows()), "AccountChanged", foundAtRecheck: true);
        ClickActorCases.AssertEveryRecordNames(_h, ClickActorCases.Clicker, ClickActorCases.ClickerAddress);
    }

    // A signed-in account whose name throws when read: the write completes as it would have, nothing escapes the
    // handler, and its row and mail name no account rather than the page-opener.
    [Theory]
    [MemberData(nameof(Writes))]
    public async Task AnAccountWhoseNameThrows_WritesAsItWouldHave_AndNamesNoAccount(string write)
    {
        var page = PageFor();
        ClickActorCases.OpenedByAnotherAccount(_h, page);
        _h.SignInWithANameThatThrows(ClickActorCases.ClickerSid);

        await Run(page, write);

        Assert.True(Shown(page).Success, Shown(page).Message);
        ClickActorCases.AssertEveryRecordNames(_h, null, ClickActorCases.CircuitAddress);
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

    // The request went and its answer was lost: Graph may have acted on it, so it is never said as failed, and the
    // administrator is told to refresh the list before trying again.
    [Theory]
    [MemberData(nameof(Writes))]
    public async Task ALostAnswer_IsSaidAsAnOutcomeNotKnown_NeverAsFailed(string write)
    {
        _h.Graph.Faults[RequestOf(write)] = new TaskCanceledException("The request was canceled due to the configured HttpClient.Timeout of 30 seconds elapsing.");
        var page = PageFor();

        await Run(page, write);

        Assert.Contains(RequestOf(write), _h.Graph.Requests);
        var shown = Shown(page);
        Assert.False(shown.Success);
        Assert.True(shown.OutcomeUnknown);
        Assert.StartsWith("Graph's answer was not received, so it is not known whether ", shown.Message, StringComparison.Ordinal);
        Assert.Contains("Refresh the list", shown.Message, StringComparison.Ordinal);
        AssertRecordedAndMailedAsNotKnown(write, shown.Message);
    }

    // A write whose outcome is not known is filed Undetermined and mailed NOT CONFIRMED - never Failed, never FAILED.
    private void AssertRecordedAndMailedAsNotKnown(string write, string said)
    {
        var row = Assert.Single(_h.AuditRows());
        Assert.Equal($"NamedLocations_{write}", Text(row, "action"));
        Assert.Equal("Undetermined", Text(row, "result"));
        Assert.Equal(said, Text(row, "error"));

        var mail = Assert.Single(_h.AdminMails());
        Assert.Contains("NOT CONFIRMED", mail.Subject, StringComparison.Ordinal);
        Assert.DoesNotContain("FAILED", mail.Subject, StringComparison.Ordinal);
    }

    // A request that provably never left is a failure, and says nothing was sent.
    [Theory]
    [MemberData(nameof(Writes))]
    public async Task ARequestThatNeverLeft_IsAFailure_ThatSaysNothingWasSent(string write)
    {
        _h.Graph.Faults[RequestOf(write)] = new HttpRequestException(HttpRequestError.ConnectionError, "No connection could be made.");
        var page = PageFor();

        await Run(page, write);

        var shown = Shown(page);
        Assert.False(shown.OutcomeUnknown);
        Assert.Equal(NamedLocationsService.GraphNotReached, shown.Message);
    }

    // An answer that leaves the outcome unknown - a gateway time-out - and a success that is not the write's completion
    // status are never said as done, nor as failed: for the create, the update and the delete.
    [Theory]
    [InlineData("Create", HttpStatusCode.GatewayTimeout, "Graph's answer (504) does not show whether location 'Head office' was created.")]
    [InlineData("Update", HttpStatusCode.GatewayTimeout, "Graph's answer (504) does not show whether 'Head office' was updated.")]
    [InlineData("Delete", HttpStatusCode.GatewayTimeout, "Graph's answer (504) does not show whether 'Head office' was deleted.")]
    [InlineData("Update", HttpStatusCode.Accepted, "Graph accepted the request (202) but did not confirm whether 'Head office' was updated.")]
    [InlineData("Delete", HttpStatusCode.Accepted, "Graph accepted the request (202) but did not confirm whether 'Head office' was deleted.")]
    public async Task AnAnswerThatDoesNotConfirmTheWrite_IsSaidAsNotKnown_NeverAsDoneOrFailed(string write, HttpStatusCode status, string said)
    {
        _h.Graph[RequestOf(write)] = (status, "");
        var page = PageFor();

        await Run(page, write);

        var shown = Shown(page);
        Assert.False(shown.Success);
        Assert.True(shown.OutcomeUnknown);
        Assert.StartsWith(said, shown.Message, StringComparison.Ordinal);
        AssertRecordedAndMailedAsNotKnown(write, shown.Message);
    }

    // The service's logger throws on every line it writes: a write Graph confirmed stays confirmed - shown as done,
    // recorded Success and mailed as a success - and nothing of the log's failure reaches the page. The line the write
    // logs is still attempted: each of the five writes, the IP and the country create and update and the delete.
    [Theory]
    [InlineData("Create", false, "Created IP location 'Head office'.", "Created IP named location 'Head office' (id=" + LocationId + ")")]
    [InlineData("Create", true, "Created country location 'Head office'.", "Created country named location 'Head office'")]
    [InlineData("Update", false, "Updated 'Head office'.", "Updated IP named location 'Head office' (id=" + LocationId + ")")]
    [InlineData("Update", true, "Updated 'Head office'.", "Updated country named location 'Head office' (id=" + LocationId + ")")]
    [InlineData("Delete", false, "Deleted 'Head office'.", "Deleted named location 'Head office' (id=" + LocationId + ")")]
    public async Task AConfirmedWrite_WhoseServiceLoggerThrows_IsStillDone_OnThePage_InTheRow_AndInTheMail(
        string write, bool country, string said, string logged)
    {
        var page = PageFor();
        var logger = new ThrowingLogger();
        SetProperty(page, "LocationService", new NamedLocationsService(logger, _h.GraphClientsFor("NamedLocations")));

        await (country ? RunCountry(page, write) : Run(page, write));

        Assert.Contains(RequestOf(write), _h.Graph.Requests);
        Assert.Contains(logged, logger.Attempted);
        var shown = Shown(page);
        Assert.True(shown.Success, shown.Message);
        Assert.False(shown.OutcomeUnknown);
        Assert.Equal(said, shown.Message);
        var row = Assert.Single(_h.AuditRows());
        Assert.Equal($"NamedLocations_{write}", Text(row, "action"));
        Assert.Equal("Success", Text(row, "result"));
        var mail = Assert.Single(_h.AdminMails());
        Assert.DoesNotContain("FAILED", mail.Subject, StringComparison.Ordinal);
        Assert.DoesNotContain("NOT CONFIRMED", mail.Subject, StringComparison.Ordinal);
    }

    // The display-name box answers each keystroke, so the name on screen when Save is clicked is the name the click
    // takes: typed into the rendered box and saved with the rendered button - no blur between them - it is the request
    // body's displayName, the row's target, the banner's and the mail's. The handler holds its own copy from its entry,
    // so a keystroke landing while the click is under way (here, at each ask of the operator's permission) renames none.
    [Theory]
    [InlineData("Create")]
    [InlineData("Update")]
    public async Task TheNameTypedBeforeSave_IsSentRecordedShownAndMailed_AndAKeystrokeDuringTheClickChangesNone(string write)
    {
        const string Typed = "Branch office";
        var page = PageFor();
        SetField(page, "authChecked", true);
        SetField(page, "showForm", true);
        SetField(page, "editingLocation", write == "Create" ? null : Office);
        SetField(page, "formType", "ip");
        SetField(page, "formDisplayName", write == "Create" ? "" : Office.DisplayName);
        SetField(page, "formIpRanges", "10.0.0.0/8");
        using var rendered = new RenderedPage(page, "named-locations");
        static bool NameBox(string name, IReadOnlyDictionary<string, object?> attributes, string _) =>
            name == "input" && attributes.TryGetValue("type", out var type) && (string?)type == "text";

        await rendered.Dispatch(NameBox, "oninput", new Microsoft.AspNetCore.Components.ChangeEventArgs { Value = Typed });
        _h.OnEachAsk = () => rendered.Dispatch(NameBox, "oninput", new Microsoft.AspNetCore.Components.ChangeEventArgs { Value = "Late name" });
        await rendered.Dispatch((name, _, text) => name == "button" && text == write, "onclick", new Microsoft.AspNetCore.Components.Web.MouseEventArgs());

        var (_, body) = Assert.Single(_h.Graph.Bodies, sent => sent.Request == RequestOf(write));
        using (var json = System.Text.Json.JsonDocument.Parse(body))
            Assert.Equal(Typed, json.RootElement.GetProperty("displayName").GetString());
        var shown = Shown(page);
        Assert.True(shown.Success, shown.Message);
        Assert.Equal(write == "Create" ? $"Created IP location '{Typed}'." : $"Updated '{Typed}'.", shown.Message);
        var row = Assert.Single(_h.AuditRows());
        Assert.Equal(write == "Create" ? Typed : $"{Typed} ({LocationId})", Text(row, "target"));
        var mail = Assert.Single(_h.AdminMails());
        Assert.Contains(Typed, mail.Body, StringComparison.Ordinal);
        Assert.DoesNotContain("Late name", mail.Subject + mail.Body + shown.Message + body + Text(row, "target"), StringComparison.Ordinal);
    }

    private sealed class ThrowingLogger : Microsoft.Extensions.Logging.ILogger<NamedLocationsService>
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(Microsoft.Extensions.Logging.LogLevel logLevel) => true;

        public void Log<TState>(Microsoft.Extensions.Logging.LogLevel logLevel, Microsoft.Extensions.Logging.EventId eventId, TState state,
            Exception? exception, Func<TState, Exception?, string> formatter)
        {
            lock (Attempted)
                Attempted.Add(formatter(state, exception));
            throw new InvalidOperationException("The logging provider failed.");
        }

        /// <summary>Every line the service tried to write, recorded before the provider failed it.</summary>
        public List<string> Attempted { get; } = [];
    }

    // A country location's create or update, through the same handler as an IP location's.
    private static Task RunCountry(Page page, string write)
    {
        SetField(page, "editingLocation", write == "Create" ? null : new NamedLocation
        {
            Id = LocationId,
            DisplayName = Office.DisplayName,
            LocationType = NamedLocationType.Country,
            CountryCodes = ["GB"],
        });
        SetField(page, "formType", "country");
        SetField(page, "formDisplayName", Office.DisplayName);
        SetField(page, "formCountryCodes", "GB");
        return Call(page, "SaveLocation");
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
