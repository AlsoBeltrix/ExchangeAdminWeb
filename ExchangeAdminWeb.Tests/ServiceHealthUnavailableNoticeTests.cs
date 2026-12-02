using ExchangeAdminWeb.Services;
using static ExchangeAdminWeb.Tests.RecheckBeforeWriteHarness;
using Page = ExchangeAdminWeb.Components.Pages.ServiceHealth;

namespace ExchangeAdminWeb.Tests;

/// <summary>
/// The page opened while the module is not configured renders its notice; configured, it renders the board's state - here
/// a failed read. Rendered by Blazor's own renderer, which rejects a render tree left unbalanced.
/// </summary>
public sealed class ServiceHealthUnavailableNoticeTests : IDisposable
{
    private const string Notice = "Service Health module is not configured. Set";

    private readonly ModuleConfigPageHarness _h = new();

    public void Dispose() => _h.Dispose();

    [Fact]
    public void Not_configured_renders_the_notice()
    {
        var shown = _h.Render(PageFor(), "service-health");

        Assert.Contains(Notice, shown, StringComparison.Ordinal);
        Assert.Contains("Microsoft 365 Service Health", shown, StringComparison.Ordinal);
        Assert.DoesNotContain("Could not read service health.", shown, StringComparison.Ordinal);
    }

    [Fact]
    public void Configured_renders_the_page()
    {
        _h.Configure("ServiceHealth");

        var shown = _h.Render(PageFor(), "service-health");

        Assert.Contains("Could not read service health.", shown, StringComparison.Ordinal);
        Assert.Contains("the stand-in read failed", shown, StringComparison.Ordinal);
        Assert.DoesNotContain(Notice, shown, StringComparison.Ordinal);
    }

    private Page PageFor()
    {
        var page = new Page();
        SetProperty(page, "HealthService", new ServiceHealthService(_h.GraphClients()));
        SetField(page, "authChecked", true);
        SetField(page, "loadError", "the stand-in read failed");
        return page;
    }
}
