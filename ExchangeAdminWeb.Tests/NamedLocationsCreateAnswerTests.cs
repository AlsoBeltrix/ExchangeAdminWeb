using System.Net;
using ExchangeAdminWeb.Services;
using Microsoft.Extensions.Logging.Abstractions;
using static ExchangeAdminWeb.Tests.RecheckBeforeWriteHarness;
using Page = ExchangeAdminWeb.Components.Pages.NamedLocations;

namespace ExchangeAdminWeb.Tests;

/// <summary>
/// A create Graph answered with 201 Created is a create done, whatever its answer's body: the location's id is read for
/// the log only where the answer carries it as a string on an object, and any other shape - a number, a root that is not
/// an object, a body that is not JSON, none at all, one that breaks while it is read - leaves the banner, the audit row
/// and the mail saying it was created, and the list is read again. Another success status is not a create confirmed.
/// </summary>
/// <remarks>
/// The compiled page's handler, driven by reflection over the real <see cref="NamedLocationsService"/>, the real Graph
/// client factory with a stand-in vault, and a stand-in Graph; the page rendered by Blazor's own renderer
/// (<see cref="RenderedPage"/>).
/// </remarks>
public sealed class NamedLocationsCreateAnswerTests : IDisposable
{
    private const string Endpoint = "/identity/conditionalAccess/namedLocations";

    private readonly RecheckBeforeWriteHarness _h = new();
    private readonly List<RenderedPage> _rendered = [];

    public NamedLocationsCreateAnswerTests() =>
        _h.Graph[$"GET {Endpoint}"] = (HttpStatusCode.OK, """{"value":[]}""");

    public void Dispose()
    {
        foreach (var rendered in _rendered)
            rendered.Dispose();
        _h.Dispose();
    }

    public static TheoryData<string, string> FormsAndAnswers()
    {
        var data = new TheoryData<string, string>();
        foreach (var form in new[] { "ip", "country" })
        {
            // The last: an id that parses as a JSON string and cannot be decoded (an unpaired escaped surrogate).
            foreach (var body in new[] { """{"id":42}""", "[1,2]", "not json", "", """{"id":"\uD800"}""" })
                data.Add(form, body);
        }

        return data;
    }

    [Theory]
    [MemberData(nameof(FormsAndAnswers))]
    public async Task A_create_answered_201_is_reported_audited_and_mailed_as_created_whatever_its_body(string form, string body)
    {
        _h.Graph[$"POST {Endpoint}"] = (HttpStatusCode.Created, body);
        var page = PageFor(form);

        await Call(page, "SaveLocation");

        var shown = RenderedText(page);
        Assert.Contains("Created", shown, StringComparison.Ordinal);
        Assert.Contains("location 'Head office'.", shown, StringComparison.Ordinal);
        Assert.DoesNotContain("Failed", shown, StringComparison.Ordinal);

        var row = Assert.Single(_h.AuditRows());
        Assert.Equal("NamedLocations_Create", Text(row, "action"));
        Assert.Equal("Success", Text(row, "result"));

        var notice = Assert.Single(_h.AdminNotices());
        Assert.True(notice.Success);

        // The list is read again once the create is done.
        Assert.Equal($"GET {Endpoint}", _h.Sequence.Last());
    }

    [Theory]
    [InlineData("ip")]
    [InlineData("country")]
    public async Task A_create_answered_201_whose_body_breaks_while_it_is_read_is_still_a_create(string form)
    {
        _h.Graph[$"POST {Endpoint}"] = (HttpStatusCode.Created, """{"id":"7c1d2e3f"}""");
        _h.Graph.BrokenBodies.Add($"POST {Endpoint}");
        var page = PageFor(form);

        await Call(page, "SaveLocation");

        var shown = RenderedText(page);
        Assert.Contains("Created", shown, StringComparison.Ordinal);
        Assert.DoesNotContain("Failed", shown, StringComparison.Ordinal);
        Assert.Equal("Success", Text(Assert.Single(_h.AuditRows()), "result"));
        Assert.True(Assert.Single(_h.AdminNotices()).Success);
    }

    // The body of a 201 never ends: the create completes from its status at the body's own deadline - the page is not
    // left busy and the row and the mail are written.
    [Fact]
    public async Task A_create_answered_201_whose_body_never_ends_is_completed_from_its_status()
    {
        _h.Graph[$"POST {Endpoint}"] = (HttpStatusCode.Created, """{"id":"7c1d2e3f"}""");
        _h.Graph.StalledBodies.Add($"POST {Endpoint}");
        var page = PageFor("ip");

        await Call(page, "SaveLocation").WaitAsync(TimeSpan.FromSeconds(60), TestContext.Current.CancellationToken);

        Assert.Contains("Created", RenderedText(page), StringComparison.Ordinal);
        Assert.Equal("Success", Text(Assert.Single(_h.AuditRows()), "result"));
        Assert.True(Assert.Single(_h.AdminNotices()).Success);
    }

    [Theory]
    [InlineData("ip", HttpStatusCode.Accepted)]
    [InlineData("country", HttpStatusCode.Accepted)]
    [InlineData("ip", HttpStatusCode.OK)]
    public async Task A_create_answered_with_a_success_other_than_201_is_reported_audited_and_mailed_as_not_confirmed(
        string form, HttpStatusCode status)
    {
        _h.Graph[$"POST {Endpoint}"] = (status, "");
        var page = PageFor(form);

        await Call(page, "SaveLocation");

        var unconfirmed = $"Graph accepted the request for location 'Head office' ({(int)status}) but did not confirm it. "
            + "Refresh the list to see whether it exists before trying again.";
        var shown = RenderedText(page);
        Assert.Contains(unconfirmed, shown, StringComparison.Ordinal);
        Assert.DoesNotContain("Created", shown, StringComparison.Ordinal);

        var row = Assert.Single(_h.AuditRows());
        Assert.Equal("NamedLocations_Create", Text(row, "action"));
        Assert.Equal("Undetermined", Text(row, "result"));
        Assert.Equal(unconfirmed, Text(row, "error"));

        var notice = Assert.Single(_h.AdminNotices());
        Assert.False(notice.Success);
        Assert.Equal(unconfirmed, notice.Error);
        var mail = Assert.Single(_h.AdminMails());
        Assert.Contains("NOT CONFIRMED", mail.Subject, StringComparison.Ordinal);
        Assert.DoesNotContain("FAILED", mail.Subject, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("ip")]
    [InlineData("country")]
    public async Task A_create_Graph_refused_is_still_reported_as_failed(string form)
    {
        _h.Graph[$"POST {Endpoint}"] = (HttpStatusCode.BadRequest, """{"error":{"code":"BadRequest","message":"no"}}""");
        var page = PageFor(form);

        await Call(page, "SaveLocation");

        Assert.Contains("Failed to create named location.", RenderedText(page), StringComparison.Ordinal);
        Assert.Equal("Failed", Text(Assert.Single(_h.AuditRows()), "result"));
    }

    private Page PageFor(string form)
    {
        var page = new Page();
        _h.Inject(page, checksPrincipals: false);
        SetProperty(page, "LocationService", new NamedLocationsService(NullLogger<NamedLocationsService>.Instance, _h.GraphClientsFor("NamedLocations")));
        SetField(page, "authChecked", true);
        SetField(page, "formTicketNumber", Ticket);
        SetField(page, "editingLocation", null);
        SetField(page, "formType", form);
        SetField(page, "formDisplayName", "Head office");
        SetField(page, form == "ip" ? "formIpRanges" : "formCountryCodes", form == "ip" ? "10.0.0.0/8" : "GB");
        return page;
    }

    private string RenderedText(Page page)
    {
        var rendered = new RenderedPage(page, "named-locations");
        _rendered.Add(rendered);
        return rendered.Text();
    }
}
