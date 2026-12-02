using ExchangeAdminWeb.Services;
using static ExchangeAdminWeb.Tests.RecheckBeforeWriteHarness;
using Page = ExchangeAdminWeb.Components.Pages.IntuneDevices;

namespace ExchangeAdminWeb.Tests;

/// <summary>
/// The page opened while the module is not configured renders its notice; configured, it renders its search form.
/// Rendered by Blazor's own renderer, which rejects a render tree left unbalanced.
/// </summary>
public sealed class IntuneDevicesUnavailableNoticeTests : IDisposable
{
    private const string Notice = "Intune Devices module is not configured. Set";
    private const string SearchLabel = "Start of a device name or user principal name, or an exact serial number";

    private readonly ModuleConfigPageHarness _h = new();

    public void Dispose() => _h.Dispose();

    [Fact]
    public void Not_configured_renders_the_notice()
    {
        var shown = _h.Render(PageFor(), "intune-devices");

        Assert.Contains(Notice, shown, StringComparison.Ordinal);
        Assert.DoesNotContain(SearchLabel, shown, StringComparison.Ordinal);
    }

    [Fact]
    public void Configured_renders_the_page()
    {
        _h.Configure("IntuneDevices");

        var shown = _h.Render(PageFor(), "intune-devices");

        Assert.Contains(SearchLabel, shown, StringComparison.Ordinal);
        Assert.DoesNotContain(Notice, shown, StringComparison.Ordinal);
    }

    private Page PageFor()
    {
        var page = new Page();
        SetProperty(page, "IntuneDeviceService", new IntuneDeviceService(_h.ModuleConfig, _h.GraphClients()));
        SetField(page, "authChecked", true);
        return page;
    }
}
