using ExchangeAdminWeb.Services;
using static ExchangeAdminWeb.Tests.RecheckBeforeWriteHarness;
using Page = ExchangeAdminWeb.Components.Pages.RiskyUsers;

namespace ExchangeAdminWeb.Tests;

/// <summary>
/// The page opened while the module is not configured renders its notice; configured, it renders its lookup and browse
/// cards. Rendered by Blazor's own renderer, which rejects a render tree left unbalanced.
/// </summary>
public sealed class RiskyUsersUnavailableNoticeTests : IDisposable
{
    private const string Notice = "Risky Users module is not configured. Set";

    private readonly ModuleConfigPageHarness _h = new();

    public void Dispose() => _h.Dispose();

    [Fact]
    public void Not_configured_renders_the_notice()
    {
        var shown = _h.Render(PageFor(), "risky-users");

        Assert.Contains(Notice, shown, StringComparison.Ordinal);
        Assert.DoesNotContain("Ask about one person", shown, StringComparison.Ordinal);
    }

    [Fact]
    public void Configured_renders_the_page()
    {
        _h.Configure("RiskyUsers");

        var shown = _h.Render(PageFor(), "risky-users");

        Assert.Contains("Ask about one person", shown, StringComparison.Ordinal);
        Assert.Contains("Browse all risky users", shown, StringComparison.Ordinal);
        Assert.DoesNotContain(Notice, shown, StringComparison.Ordinal);
    }

    private Page PageFor()
    {
        var page = new Page();
        SetProperty(page, "RiskyUsersService", new RiskyUsersService(_h.ModuleConfig, _h.GraphClients()));
        SetField(page, "authChecked", true);
        return page;
    }
}
