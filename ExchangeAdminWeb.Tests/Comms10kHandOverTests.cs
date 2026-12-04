using System.Text.Json;
using ExchangeAdminWeb.Services;
using ExchangeAdminWeb.Services.Progress;
using Page = ExchangeAdminWeb.Components.Pages.Comms10k;

namespace ExchangeAdminWeb.Tests;

/// <summary>
/// Comms-10k's two exports write their audit lines (Comms10k_Export, Comms10k_ExportRejected) when the file is sent:
/// one line whether the browser answers or not, none when the call faults as it is made, and the one line when the
/// browser's script fails. A browser that never answers is told beside the button as sent and not confirmed, never as
/// a download that could not be made.
/// </summary>
public sealed partial class Comms10kRefusalTests
{
    private static string HandOverAction(string handler) => handler == "DownloadFull" ? "Comms10k_Export" : "Comms10k_ExportRejected";

    private static string HandOverFailurePrefix(string handler) =>
        handler == "DownloadFull" ? "Could not download the member list: " : "Could not download the errors CSV: ";

    private static int HandOverLines(Fixture fixture, string action)
    {
        try
        {
            return fixture.C2Audits(action).Count;
        }
        catch (Exception ex) when (ex is IOException or JsonException)
        {
            return -1;
        }
    }

    private static void AssertTheSentLine(JsonElement row, string handler)
    {
        Assert.Equal(HandOverAction(handler), row.GetProperty("action").GetString());
        Assert.Equal("Success", row.GetProperty("result").GetString());
        Assert.Equal(handler == "DownloadFull" ? "Comms-10k" : "1 address(es)", row.GetProperty("target").GetString());
    }

    private static (Page Page, HandOverScript Js) HandOverPage(Fixture fixture, ActivityProgressService progress, string handler, HandOverAnswer answer)
    {
        var (page, _, _) = C7Page(fixture, progress);
        C8SetExportRows(page, fixture, handler, [[Address, "person", "Person"]]);
        var js = new HandOverScript(answer);
        SetPageProperty(page, "JS", js);
        return (page, js);
    }

    [Theory]
    [InlineData("DownloadFull", HandOverAnswer.Answers)]
    [InlineData("DownloadFull", HandOverAnswer.NeverAnswers)]
    [InlineData("DownloadRejections", HandOverAnswer.Answers)]
    [InlineData("DownloadRejections", HandOverAnswer.NeverAnswers)]
    public async Task AnExportSent_IsRecordedOnce_WithTheLineItHad(string handler, HandOverAnswer answer)
    {
        using var fixture = new Fixture();
        using var progress = new ActivityProgressService();
        var (page, js) = HandOverPage(fixture, progress, handler, answer);
        var action = HandOverAction(handler);
        js.AnswerWhen = () => HandOverLines(fixture, action) == 1;

        var run = InvokePage(page, handler);
        await run;

        Assert.True(run.IsCompletedSuccessfully);
        Assert.True(js.HeldAtAnswer, "the line was not written before the browser answered");
        Assert.Equal("downloadFile", Assert.Single(js.Calls).Identifier);
        AssertTheSentLine(Assert.Single(fixture.C2Audits(action)), handler);
        Assert.Null(C5Field<string?>(page, handler == "DownloadFull" ? "memberExportError" : "rejectionsExportError"));
        Assert.False(C5Field<bool>(page, "isLoading"));
        var shown = ShownText(page);
        Assert.DoesNotContain(HandOverFailurePrefix(handler), shown, StringComparison.Ordinal);
        if (answer == HandOverAnswer.Answers)
        {
            Assert.DoesNotContain(FileHandOver.NotConfirmed, shown, StringComparison.Ordinal);
        }
        else
        {
            Assert.Contains(FileHandOver.NotConfirmed, shown, StringComparison.Ordinal);
            Assert.DoesNotContain("downloaded", shown, StringComparison.OrdinalIgnoreCase);
        }
    }

    [Theory]
    [InlineData("DownloadFull")]
    [InlineData("DownloadRejections")]
    public async Task AnExportWhoseCallFaultsAtOnce_RecordsNothing_AndShowsTheErrorAsBefore(string handler)
    {
        using var fixture = new Fixture();
        using var progress = new ActivityProgressService();
        var (page, _) = HandOverPage(fixture, progress, handler, HandOverAnswer.FaultsAtOnce);

        await InvokePage(page, handler);

        Assert.Empty(fixture.C2Audits(HandOverAction(handler)));
        var shown = ShownText(page);
        Assert.Contains(HandOverFailurePrefix(handler) + HandOverScript.Disconnected, shown, StringComparison.Ordinal);
        Assert.DoesNotContain(FileHandOver.NotConfirmed, shown, StringComparison.Ordinal);
        Assert.False(C5Field<bool>(page, "isLoading"));
    }

    [Theory]
    [InlineData("DownloadFull")]
    [InlineData("DownloadRejections")]
    public async Task AScriptError_LeavesTheOneSentLine_AndShowsTheErrorAsBefore(string handler)
    {
        using var fixture = new Fixture();
        using var progress = new ActivityProgressService();
        var (page, _) = HandOverPage(fixture, progress, handler, HandOverAnswer.ScriptError);

        await InvokePage(page, handler);

        AssertTheSentLine(Assert.Single(fixture.C2Audits(HandOverAction(handler))), handler);
        var shown = ShownText(page);
        Assert.Contains(HandOverFailurePrefix(handler) + HandOverScript.ScriptError, shown, StringComparison.Ordinal);
        Assert.DoesNotContain(FileHandOver.NotConfirmed, shown, StringComparison.Ordinal);
        Assert.False(C5Field<bool>(page, "isLoading"));
    }
}
