using ExchangeAdminWeb.Services;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Page = ExchangeAdminWeb.Components.Pages.RecipientLookup;

namespace ExchangeAdminWeb.Tests;

/// <summary>
/// Recipient Lookup while its own check (RecipientLookup) has not answered, and after it answers: the real page over a real
/// <see cref="RecipientLookupService"/> on the stand-in Exchange, rendered by the real renderer. Held, and after a refusal:
/// the lookup form is absent and the lookup, called directly, sends Exchange nothing. Granted: the form is there and the
/// lookup reads the recipient.
/// </summary>
public sealed class RecipientLookupVerdictHeldTests : IDisposable
{
    private readonly MigrationStubExchange _exchange = new();
    private readonly ExchangeAdminWeb.Services.Progress.ActivityProgressService _progress = new();

    public void Dispose()
    {
        _progress.Dispose();
        _exchange.Dispose();
    }

    private (Page Page, HeldPageVerdict Verdict, Task Opening, RenderedPage Rendered) OpenedWithTheCheckHeld()
    {
        var page = new Page();
        RecheckBeforeWriteHarness.SetProperty(page, "LookupService", _exchange.RecipientLookup());
        RecheckBeforeWriteHarness.SetProperty(page, "Audit", _exchange.Audit);
        RecheckBeforeWriteHarness.SetProperty(page, "Progress", _progress);
        RecheckBeforeWriteHarness.SetProperty(page, "Logger", NullLogger<Page>.Instance);
        RecheckBeforeWriteHarness.SetProperty(page, "JS", Substitute.For<Microsoft.JSInterop.IJSRuntime>());
        RecheckBeforeWriteHarness.SetProperty(page, "ClientInfo", new ClientInfoService { IpAddress = "10.0.0.5" });
        RecheckBeforeWriteHarness.SetField(page, "emailAddress", "alice@contoso.test");
        var verdict = new HeldPageVerdict("RecipientLookup");
        verdict.Inject(page, "recipient-lookup");
        return (page, verdict, HeldPageVerdict.Open(page), new RenderedPage(page, "recipient-lookup"));
    }

    [Fact]
    public async Task WhileThePagesCheckIsHeld_AndAfterItRefuses_NothingIsShownAndExchangeIsSentNothing()
    {
        var (page, verdict, opening, rendered) = OpenedWithTheCheckHeld();
        using (rendered)
        {
            Assert.DoesNotContain("Email Address", rendered.Text(), StringComparison.Ordinal);
            await RecheckBeforeWriteHarness.Call(page, "RunLookup");
            Assert.Empty(_exchange.Calls);

            verdict.Release(granted: false);
            await opening;

            Assert.Equal(["access-denied"], verdict.Navigation.Visited);
            Assert.DoesNotContain("Email Address", rendered.Text(), StringComparison.Ordinal);
            await RecheckBeforeWriteHarness.Call(page, "RunLookup");
            Assert.Empty(_exchange.Calls);
        }
    }

    [Fact]
    public async Task WhenThePagesCheckIsGranted_TheFormIsThereAndTheLookupReadsTheRecipient()
    {
        var (page, verdict, opening, rendered) = OpenedWithTheCheckHeld();
        using (rendered)
        {
            verdict.Release(granted: true);
            await opening;

            Assert.Contains("Email Address", rendered.Text(), StringComparison.Ordinal);
            await RecheckBeforeWriteHarness.Call(page, "RunLookup");
            Assert.NotEmpty(_exchange.Calls);
        }
    }
}
