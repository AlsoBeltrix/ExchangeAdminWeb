using ExchangeAdminWeb.Services;
using Microsoft.Extensions.Logging.Abstractions;
using static ExchangeAdminWeb.Tests.RecheckBeforeWriteHarness;
using Page = ExchangeAdminWeb.Components.Pages.MfaReset;

namespace ExchangeAdminWeb.Tests;

/// <summary>
/// The page opened while the module is not configured renders its notice, and the result of a refused reset with it;
/// configured, it renders its user form. Rendered by Blazor's own renderer, which rejects a render tree left unbalanced.
/// </summary>
public sealed class MfaResetUnavailableNoticeTests : IDisposable
{
    private const string Notice = "Microsoft Graph API is not configured. Contact your administrator.";

    private readonly ModuleConfigPageHarness _h = new();

    public void Dispose() => _h.Dispose();

    [Fact]
    public void Not_configured_renders_the_notice()
    {
        var shown = _h.Render(PageFor(), "mfa-reset");

        Assert.Contains(Notice, shown, StringComparison.Ordinal);
        Assert.DoesNotContain("List Methods", shown, StringComparison.Ordinal);
    }

    [Fact]
    public void Not_configured_still_shows_the_result_of_a_refused_reset()
    {
        var page = PageFor();
        SetField(page, "result", new MfaResetResult { Success = false, Message = "Authorization denied." });

        var shown = _h.Render(page, "mfa-reset");

        Assert.Contains(Notice, shown, StringComparison.Ordinal);
        Assert.Contains("Authorization denied.", shown, StringComparison.Ordinal);
    }

    [Fact]
    public void Configured_renders_the_page()
    {
        _h.Configure("MfaReset");

        var shown = _h.Render(PageFor(), "mfa-reset");

        Assert.Contains("List Methods", shown, StringComparison.Ordinal);
        Assert.DoesNotContain(Notice, shown, StringComparison.Ordinal);
    }

    private Page PageFor()
    {
        var page = new Page();
        SetProperty(page, "MfaService", new MfaResetService(NullLogger<MfaResetService>.Instance, _h.GraphClients()));
        SetField(page, "authChecked", true);
        return page;
    }
}
