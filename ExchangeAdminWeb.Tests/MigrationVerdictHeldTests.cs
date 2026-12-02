using ExchangeAdminWeb.Components.Pages;
using ExchangeAdminWeb.Services;

namespace ExchangeAdminWeb.Tests;

/// <summary>
/// Migration while its own check (MigrationCheck) has not answered, and after it answers: the page is the real one over a
/// real <see cref="MigrationService"/> on the stand-in Exchange, rendered by the real renderer. While the check is held, and
/// after it refuses, the Migration Status tab and the eligibility check are absent, and their handlers, called directly as a
/// click would call them, send Exchange nothing. Granted, the tab is there and reads the batches.
/// </summary>
public sealed class MigrationVerdictHeldTests : IDisposable
{
    private readonly MigrationStubExchange _exchange = new();

    public void Dispose() => _exchange.Dispose();

    private (Migration Page, HeldPageVerdict Verdict, Task Opening, RenderedPage Rendered) OpenedWithTheCheckHeld()
    {
        var page = _exchange.Page(_exchange.Service());
        MigrationStubExchange.Field("authChecked").SetValue(page, false); // opened afresh: no check has answered yet
        MigrationStubExchange.Set(page, "ClientInfo", new ClientInfoService { IpAddress = "10.0.0.5" });
        MigrationStubExchange.Field("singleEmail").SetValue(page, "alice@contoso.test");
        MigrationStubExchange.Field("singleTicketNumber").SetValue(page, "INC0042");
        var verdict = new HeldPageVerdict("MigrationCheck");
        verdict.Inject(page, "migration");
        return (page, verdict, HeldPageVerdict.Open(page), new RenderedPage(page, "migration"));
    }

    private async Task NothingIsSent(Migration page)
    {
        await MigrationStubExchange.Call(page, "SelectStatusTab");
        await MigrationStubExchange.Call(page, "CheckSingleEligibility");
        await MigrationStubExchange.Call(page, "LoadBatchList");
        Assert.Empty(_exchange.Calls);
    }

    [Fact]
    public async Task WhileThePagesCheckIsHeld_AndAfterItRefuses_NothingIsShownAndExchangeIsSentNothing()
    {
        var (page, verdict, opening, rendered) = OpenedWithTheCheckHeld();
        using (rendered)
        {
            Assert.DoesNotContain("Migration Status", rendered.Text(), StringComparison.Ordinal);
            await NothingIsSent(page);

            verdict.Release(granted: false);
            await opening;

            Assert.Equal(["access-denied"], verdict.Navigation.Visited);
            Assert.DoesNotContain("Migration Status", rendered.Text(), StringComparison.Ordinal);
            await NothingIsSent(page);
        }
    }

    [Fact]
    public async Task WhenThePagesCheckIsGranted_TheStatusTabIsThereAndReadsTheBatches()
    {
        var (page, verdict, opening, rendered) = OpenedWithTheCheckHeld();
        using (rendered)
        {
            verdict.Release(granted: true);
            await opening;

            Assert.Contains("Migration Status", rendered.Text(), StringComparison.Ordinal);
            await MigrationStubExchange.Call(page, "SelectStatusTab");
            Assert.Contains(_exchange.Calls.Cast<string>(), call => call.StartsWith("Get-MigrationBatch", StringComparison.Ordinal));
        }
    }
}
