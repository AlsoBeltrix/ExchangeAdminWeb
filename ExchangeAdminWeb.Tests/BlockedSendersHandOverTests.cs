using System.Text.Json;
using ExchangeAdminWeb.Models.BlockedSenders;
using ExchangeAdminWeb.Services;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.JSInterop;
using static ExchangeAdminWeb.Tests.SubmittedValueHarness;
using Page = ExchangeAdminWeb.Components.Pages.BlockedSenders;

namespace ExchangeAdminWeb.Tests;

/// <summary>
/// Blocked Senders' CSV export writes its ExportCsv line when the file is sent: one line whether the browser answers
/// or not, none when the call faults as it is made, and the one line when the browser's script fails.
/// </summary>
public sealed class BlockedSendersHandOverTests : HandOverPageTests<Page>
{
    protected override string Route => "blocked-senders";

    protected override Page PageFor(HandOverScript js)
    {
        var page = new Page();
        Set(page, "Progress", Progress);
        Set(page, "Audit", Audit);
        Set(page, "Logger", NullLogger<Page>.Instance);
        Set(page, "JS", js);
        SetField(page, "authChecked", true);
        SetField(page, "loadStarted", true); // the list is loaded; rendering does not load it again
        SetField(page, "currentUser", @"CONTOSO\operator");
        SetField(page, "clientIpAddress", "10.0.0.5");
        SetField(page, "blockedSenders", new List<BlockedSenderInfo>
        {
            new() { SenderAddress = "one@contoso.test", Reason = "Outbound spam" },
            new() { SenderAddress = "two@contoso.test", Reason = "Outbound spam" },
        });
        return page;
    }

    protected override Task Export(Page page) => Call(page, "DownloadCsvAsync");

    protected override void AssertTheSentLine(JsonElement row)
    {
        Assert.Equal("ExportCsv", Text(row, "action"));
        Assert.Equal("BlockedSenders", Text(row, "category"));
        Assert.Equal("2 rows", Text(row, "target"));
        Assert.Equal("Success", Text(row, "result"));
        Assert.Equal("operator", Text(row, "user"));
        Assert.Equal("10.0.0.5", Text(row, "ip"));
    }

    [Theory]
    [InlineData(HandOverAnswer.Answers)]
    [InlineData(HandOverAnswer.NeverAnswers)]
    public async Task AFileSent_IsRecordedOnce_WithTheLineItHad(HandOverAnswer answer)
    {
        await SentAndAnsweredOrNot(answer);

        Assert.Equal((true, answer == HandOverAnswer.Answers ? "2 blocked sender(s) exported." : FileHandOver.NotConfirmed),
            Assert.Single(Progress.Handles).Outcome);
    }

    [Fact]
    public async Task AHandOverThatFaultsAtOnce_RecordsNothing_AndFaultsTheHandlerAsBefore()
    {
        var page = PageFor(new HandOverScript(HandOverAnswer.FaultsAtOnce));

        await Assert.ThrowsAsync<JSDisconnectedException>(() => Export(page));

        Assert.Empty(Rows());
        Assert.DoesNotContain(FileHandOver.NotConfirmed, Shown(page), StringComparison.Ordinal);
    }

    protected override string ReloadMethod => "LoadBlockedSenders";

    // The page has no Blocked Senders service here, so the reload fails at once and reads nothing.
    [Fact]
    public Task TheNotConfirmedNotice_GoesWithAReloadOfTheList() => TheNoticeGoesWithAReloadOfTheList();

    [Fact]
    public Task AnExportsAnswerLostAfterAReload_IsNotSaidOverTheNewList() => AnAnswerLostAfterAReload_IsNotSaidOverTheNewList();

    [Fact]
    public async Task AScriptError_LeavesTheOneSentLine_AndFaultsTheHandlerAsBefore()
    {
        var page = PageFor(new HandOverScript(HandOverAnswer.ScriptError));

        await Assert.ThrowsAsync<JSException>(() => Export(page));

        AssertTheSentLine(Assert.Single(Rows()));
        Assert.DoesNotContain(FileHandOver.NotConfirmed, Shown(page), StringComparison.Ordinal);
    }
}
