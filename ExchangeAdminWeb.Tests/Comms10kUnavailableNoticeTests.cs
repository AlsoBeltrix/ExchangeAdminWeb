using ExchangeAdminWeb.Services;
using ExchangeAdminWeb.Services.Jobs;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using static ExchangeAdminWeb.Tests.RecheckBeforeWriteHarness;
using Page = ExchangeAdminWeb.Components.Pages.Comms10k;

namespace ExchangeAdminWeb.Tests;

/// <summary>
/// The page opened while the module is not configured renders its notice, and the result of a refused replace with it;
/// configured, it renders its member and replace cards. Rendered by Blazor's own renderer, which rejects a render tree
/// left unbalanced.
/// </summary>
public sealed class Comms10kUnavailableNoticeTests : IDisposable
{
    private const string Notice = "Module not configured. Set the Comms-10k AD credential in Admin Settings.";

    private readonly ModuleConfigPageHarness _h = new();

    public void Dispose() => _h.Dispose();

    [Fact]
    public void Not_configured_renders_the_notice()
    {
        var shown = _h.Render(PageFor(), "comms-10k");

        Assert.Contains(Notice, shown, StringComparison.Ordinal);
        Assert.DoesNotContain("Replace Members", shown, StringComparison.Ordinal);
    }

    [Fact]
    public void Not_configured_still_shows_the_result_of_a_refused_replace()
    {
        var page = PageFor();
        SetField(page, "result", new Comms10kUpdateResult { Success = false, Message = "Authorization denied." });

        var shown = _h.Render(page, "comms-10k");

        Assert.Contains(Notice, shown, StringComparison.Ordinal);
        Assert.Contains("Authorization denied.", shown, StringComparison.Ordinal);
    }

    [Fact]
    public void Configured_renders_the_page()
    {
        _h.Configure("Comms10k", "DelineaSecretId");

        var shown = _h.Render(PageFor(), "comms-10k");

        Assert.Contains("Current Members", shown, StringComparison.Ordinal);
        Assert.Contains("Replace Members", shown, StringComparison.Ordinal);
        Assert.DoesNotContain(Notice, shown, StringComparison.Ordinal);
    }

    private Page PageFor()
    {
        var page = new Page();
        SetProperty(page, "Comms10kService", new Comms10kService(NullLogger<Comms10kService>.Instance, _h.ModuleConfig, null!));
        SetProperty(page, "BulkJobs", new BulkJobService(null!, null!, new BulkJobProcessorRegistry([]), null!,
            new ConfigurationBuilder().Build(), NullLogger<BulkJobService>.Instance));
        SetField(page, "authChecked", true);
        return page;
    }
}
