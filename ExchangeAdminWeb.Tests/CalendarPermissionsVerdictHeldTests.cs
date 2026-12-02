using ExchangeAdminWeb.Services;
using Microsoft.Extensions.Logging.Abstractions;

namespace ExchangeAdminWeb.Tests;

/// <summary>
/// Calendar Permissions while its own check (CalendarPermissions) has not answered, and after it answers. Held, and after a
/// refusal: the form and its recipient look-ahead are absent, and the single change, the on-premises confirmation and the
/// CSV run, called directly, send Exchange nothing. Granted: the form is there and the single change goes to Exchange.
/// </summary>
public sealed class CalendarPermissionsVerdictHeldTests : IDisposable
{
    private readonly ExchangeWriteHarness _h = new();

    public void Dispose() => _h.Dispose();

    private PermissionPageVerdict Opened() => new(_h, new ExchangeAdminWeb.Components.Pages.CalendarPermissions(), "CalendarPermissions",
        "calendar-permissions",
        new CalendarPermissionService(_h.Pool, null!, NullLogger<CalendarPermissionService>.Instance, _h.Config, null!, _h.Trace),
        "CalendarService");

    [Fact]
    public async Task WhileThePagesCheckIsHeld_AndAfterItRefuses_NothingIsShownAndExchangeIsSentNothing()
    {
        using var opened = Opened();

        Assert.False(opened.ShowsTheLookAhead());
        Assert.DoesNotContain("Ticket Number", opened.Rendered.Text(), StringComparison.Ordinal);
        await opened.NothingIsSent();

        opened.Verdict.Release(granted: false);
        await opened.Opening;

        Assert.Equal(["access-denied"], opened.Verdict.Navigation.Visited);
        Assert.False(opened.ShowsTheLookAhead());
        await opened.NothingIsSent();
    }

    [Fact]
    public async Task WhenThePagesCheckIsGranted_TheFormIsThereAndTheChangeGoesToExchange()
    {
        using var opened = Opened();

        opened.Verdict.Release(granted: true);
        await opened.Opening;

        Assert.True(opened.ShowsTheLookAhead());
        Assert.Contains("Ticket Number", opened.Rendered.Text(), StringComparison.Ordinal);
        await RecheckBeforeWriteHarness.Call(opened.Page, "SubmitSingle");
        Assert.NotEmpty(_h.Calls);
    }
}
