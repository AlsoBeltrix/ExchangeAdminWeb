using ExchangeAdminWeb.Services;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.JSInterop;
using static ExchangeAdminWeb.Tests.MigrationStubExchange;
using static ExchangeAdminWeb.Tests.SubmittedValueHarness;
using Page = ExchangeAdminWeb.Components.Pages.BitLockerRecovery;

namespace ExchangeAdminWeb.Tests;

/// <summary>
/// BitLocker Recovery's key export writes its audit line when the file is sent: one line, with the action and fields
/// it had, whether the browser answers or not; none when the call faults as it is made. A browser that never answers
/// is told on the page as sent and not confirmed, and the click handler ends normally.
/// </summary>
public sealed class BitLockerRecoveryHandOverTests : IDisposable
{
    private readonly TempDir _temp = new();
    private readonly AuditService _audit;
    private readonly RecordingProgress _progress = new();

    public BitLockerRecoveryHandOverTests()
    {
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Audit:LogRoot"] = _temp.Path,
        }).Build();
        var log = new JsonlLogService(config, NullLogger<JsonlLogService>.Instance);
        _audit = new AuditService(log, new OperationTraceService(config, log));
    }

    public void Dispose() => _temp.Dispose();

    private Page PageFor(HandOverScript js)
    {
        var page = new Page();
        Set(page, "Progress", _progress);
        Set(page, "Audit", _audit);
        Set(page, "Logger", NullLogger<Page>.Instance);
        Set(page, "JS", js);
        SetField(page, "authChecked", true);
        SetField(page, "currentUser", @"CONTOSO\operator");
        SetField(page, "clientIpAddress", "10.0.0.5");
        SetField(page, "searched", true);
        SetField(page, "searchTicket", "INC0001");
        SetField(page, "results", new List<BitLockerRecoveryKey>
        {
            new() { RowId = 1, ComputerName = "PC-01", RecoveryPassword = "111111-222222-333333-444444-555555-666666-777777-888888", KeyId = "KEY-1",
                FirstSeenSource = "archive", ResultSource = BitLockerRecoveryKeySource.Archive },
            new() { RowId = 2, ComputerName = "PC-02", RecoveryPassword = "211111-222222-333333-444444-555555-666666-777777-888888", KeyId = "KEY-2",
                FirstSeenSource = "archive", ResultSource = BitLockerRecoveryKeySource.Archive },
        });
        return page;
    }

    private void AssertTheSentLine(System.Text.Json.JsonElement row)
    {
        Assert.Equal("ExportRecoveryKeysCsv", Text(row, "action"));
        Assert.Equal("BitLockerRecovery", Text(row, "category"));
        Assert.Equal("2 keys", Text(row, "target"));
        Assert.Equal("Success", Text(row, "result"));
        Assert.Equal("INC0001", Text(row, "ticket"));
        Assert.Equal("operator", Text(row, "user"));
        Assert.Equal("10.0.0.5", Text(row, "ip"));
    }

    private static string Shown(Page page)
    {
        using var rendered = new RenderedPage(page, "bitlocker-recovery");
        return rendered.Text();
    }

    [Theory]
    [InlineData(HandOverAnswer.Answers)]
    [InlineData(HandOverAnswer.NeverAnswers)]
    public async Task AFileSent_IsRecordedOnce_WithTheLineItHad(HandOverAnswer answer)
    {
        var js = new HandOverScript(answer);
        var page = PageFor(js);
        js.AnswerWhen = () => HandOverRows.Count(_temp.Path) == 1;

        var handler = Call(page, "DownloadCsvAsync");
        await handler;

        Assert.True(handler.IsCompletedSuccessfully);
        Assert.True(js.HeldAtAnswer, "the line was not written before the browser answered");
        Assert.Equal("downloadFile", Assert.Single(js.Calls).Identifier);
        AssertTheSentLine(Assert.Single(AuditRows(_temp.Path)));
        var shown = Shown(page);
        if (answer == HandOverAnswer.Answers)
        {
            Assert.DoesNotContain(FileHandOver.NotConfirmed, shown, StringComparison.Ordinal);
            Assert.Equal((true, "2 recovery key(s) exported."), Assert.Single(_progress.Handles).Outcome);
        }
        else
        {
            Assert.Contains(FileHandOver.NotConfirmed, shown, StringComparison.Ordinal);
            Assert.DoesNotContain("failed", shown, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("downloaded", shown, StringComparison.OrdinalIgnoreCase);
            Assert.Equal((true, FileHandOver.NotConfirmed), Assert.Single(_progress.Handles).Outcome);
        }
    }

    [Fact]
    public async Task AHandOverThatFaultsAtOnce_RecordsNothing_AndFaultsTheHandlerAsBefore()
    {
        var js = new HandOverScript(HandOverAnswer.FaultsAtOnce);
        var page = PageFor(js);

        await Assert.ThrowsAsync<JSDisconnectedException>(() => Call(page, "DownloadCsvAsync"));

        Assert.Empty(AuditRows(_temp.Path));
        Assert.DoesNotContain(FileHandOver.NotConfirmed, Shown(page), StringComparison.Ordinal);
    }

    [Fact]
    public async Task AScriptError_LeavesTheOneSentLine_AndFaultsTheHandlerAsBefore()
    {
        var js = new HandOverScript(HandOverAnswer.ScriptError);
        var page = PageFor(js);

        await Assert.ThrowsAsync<JSException>(() => Call(page, "DownloadCsvAsync"));

        AssertTheSentLine(Assert.Single(AuditRows(_temp.Path)));
        Assert.DoesNotContain(FileHandOver.NotConfirmed, Shown(page), StringComparison.Ordinal);
    }
}
