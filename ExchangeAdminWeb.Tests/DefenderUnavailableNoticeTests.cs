using ExchangeAdminWeb.Services;
using static ExchangeAdminWeb.Tests.RecheckBeforeWriteHarness;
using Page = ExchangeAdminWeb.Components.Pages.DefenderEndpointDevices;

namespace ExchangeAdminWeb.Tests;

/// <summary>
/// The page opened while the module is not configured renders its notice; configured, it renders its search form.
/// Rendered by Blazor's own renderer, which rejects a render tree left unbalanced.
/// </summary>
public sealed class DefenderUnavailableNoticeTests : IDisposable
{
    private const string Notice = "Defender for Endpoint Devices is not configured.";

    private readonly ModuleConfigPageHarness _h = new();

    public void Dispose() => _h.Dispose();

    [Fact]
    public void Not_configured_renders_the_notice()
    {
        var shown = _h.Render(PageFor(), "defender-endpoint-devices");

        Assert.Contains(Notice, shown, StringComparison.Ordinal);
        Assert.DoesNotContain("Find devices", shown, StringComparison.Ordinal);
    }

    [Fact]
    public void Configured_renders_the_page()
    {
        _h.Configure("DefenderEndpointDevices");

        var shown = _h.Render(PageFor(), "defender-endpoint-devices");

        Assert.Contains("Find devices", shown, StringComparison.Ordinal);
        Assert.DoesNotContain(Notice, shown, StringComparison.Ordinal);
    }

    private Page PageFor()
    {
        var page = new Page();
        SetProperty(page, "DeviceService", new DefenderEndpointDeviceService(_h.ModuleConfig, null!, null!, null!));
        SetField(page, "authChecked", true);
        return page;
    }
}
