using System.Text.Json;
using ExchangeAdminWeb.Services;
using static ExchangeAdminWeb.Tests.SubmittedValueHarness;
using Page = ExchangeAdminWeb.Components.Pages.MessageTraceReports;

namespace ExchangeAdminWeb.Tests;

/// <summary>
/// Downloadable Reports writes a download's MessageTrace_ExportDownload line when the file is sent. A browser that does
/// not answer leaves that line alone - no failure line, no error shown, the sent-not-confirmed sentence instead. A call
/// that faults as it is made leaves only the failure line it left before; a script error leaves two lines, sent then
/// failed. Over the same real listing, job store and file as the busy-guard tests beside it.
/// </summary>
public sealed partial class MessageTraceReportsDownloadBusyGuardTests
{
    private (Page Page, HandOverScript Js, string JobId) HandOverPage(HandOverAnswer answer)
    {
        var jobId = SeedExportWithItsFile();
        var page = PageFor();
        var js = new HandOverScript(answer);
        Set(page, "JS", js);
        _listing.Release.SetResult();
        return (page, js, jobId);
    }

    private static void AssertTheSentLine(JsonElement row, string jobId)
    {
        Assert.Equal("MessageTrace_ExportDownload", Text(row, "action"));
        Assert.Equal("Success", Text(row, "result"));
        Assert.Equal($"job {jobId}", Text(row, "target"));
        Assert.Equal("INC0001", Text(row, "ticket"));
        Assert.Equal("operator", Text(row, "user"));
        Assert.Equal("10.0.0.5", Text(row, "ip"));
    }

    private static void AssertTheFailureLine(JsonElement row, string jobId, string error)
    {
        Assert.Equal("MessageTrace_ExportDownload", Text(row, "action"));
        Assert.Equal("Failed", Text(row, "result"));
        Assert.Equal(error, Text(row, "error"));
        Assert.Equal($"job {jobId}", Text(row, "target"));
        Assert.Equal("INC0001", Text(row, "ticket"));
    }

    private static string Shown(Page page)
    {
        using var rendered = new RenderedPage(page, "message-analysis/reports");
        return rendered.Text();
    }

    [Theory]
    [InlineData(HandOverAnswer.Answers)]
    [InlineData(HandOverAnswer.NeverAnswers)]
    public async Task ADownloadSent_IsRecordedOnce_BeforeTheAnswer_AndNoFailure(HandOverAnswer answer)
    {
        var (page, js, jobId) = HandOverPage(answer);
        js.AnswerWhen = () => HandOverRows.Count(_logRoot) == 1;

        var run = Call(page, "Download", jobId);
        await run.WaitAsync(Bound, TestContext.Current.CancellationToken);

        Assert.True(run.IsCompletedSuccessfully);
        Assert.True(js.HeldAtAnswer, "the line was not written before the browser answered");
        Assert.Equal("downloadFile", Assert.Single(js.Calls).Identifier);
        AssertTheSentLine(Assert.Single(AuditRows(_logRoot)), jobId);
        Assert.Null(Field<string?>(page, "error"));
        Assert.False(Field<bool>(page, "busy"));
        Assert.Equal((true, answer == HandOverAnswer.Answers ? null : FileHandOver.NotConfirmed), Assert.Single(_progress.Handles).Outcome);
        var shown = Shown(page);
        if (answer == HandOverAnswer.Answers)
        {
            Assert.DoesNotContain(FileHandOver.NotConfirmed, shown, StringComparison.Ordinal);
        }
        else
        {
            Assert.Contains(FileHandOver.NotConfirmed, shown, StringComparison.Ordinal);
            Assert.DoesNotContain("failed", shown, StringComparison.OrdinalIgnoreCase);
        }
    }

    [Fact]
    public async Task ADownloadWhoseCallFaultsAtOnce_LeavesOnlyTheFailureLine()
    {
        var (page, _, jobId) = HandOverPage(HandOverAnswer.FaultsAtOnce);

        await Call(page, "Download", jobId).WaitAsync(Bound, TestContext.Current.CancellationToken);

        AssertTheFailureLine(Assert.Single(AuditRows(_logRoot)), jobId, HandOverScript.Disconnected);
        var shown = Shown(page);
        Assert.Contains(HandOverScript.Disconnected, shown, StringComparison.Ordinal);
        Assert.DoesNotContain(FileHandOver.NotConfirmed, shown, StringComparison.Ordinal);
        Assert.False(Field<bool>(page, "busy"));
    }

    [Fact]
    public async Task ADownloadAnsweredWithAScriptError_LeavesTheSentLineThenTheFailureLine()
    {
        var (page, _, jobId) = HandOverPage(HandOverAnswer.ScriptError);

        await Call(page, "Download", jobId).WaitAsync(Bound, TestContext.Current.CancellationToken);

        var rows = AuditRows(_logRoot);
        Assert.Equal(2, rows.Count);
        AssertTheSentLine(rows[0], jobId);
        AssertTheFailureLine(rows[1], jobId, HandOverScript.ScriptError);
        var shown = Shown(page);
        Assert.Contains(HandOverScript.ScriptError, shown, StringComparison.Ordinal);
        Assert.DoesNotContain(FileHandOver.NotConfirmed, shown, StringComparison.Ordinal);
        Assert.False(Field<bool>(page, "busy"));
    }
}
