using ExchangeAdminWeb.Services;
using Microsoft.JSInterop;
using Microsoft.JSInterop.Infrastructure;

namespace ExchangeAdminWeb.Tests;

/// <summary>
/// The shared file hand-over: the caller's audit line is written once the call to the browser is issued, before its
/// answer is awaited, and exactly once; no answer is reported, not thrown; a fault as the call is made writes nothing
/// and is thrown on; a script error is thrown on after the line.
/// </summary>
public sealed class FileHandOverTests
{
    private static async Task<(bool? Answered, Exception? Thrown, int Recorded, bool RecordedBeforeAnswer, HandOverScript Js)> Send(HandOverAnswer answer)
    {
        var js = new HandOverScript(answer);
        var recorded = 0;
        js.AnswerWhen = () => Volatile.Read(ref recorded) == 1;
        bool? answered = null;
        var thrown = await Record.ExceptionAsync(async () =>
            answered = await FileHandOver.SendAsync(js, "export.csv", "text/csv", "AAAA", () => Interlocked.Increment(ref recorded)));
        return (answered, thrown, recorded, js.HeldAtAnswer == true, js);
    }

    [Fact]
    public async Task AnAnsweredHandOver_RecordsOnceBeforeTheAnswer_AndReportsTheAnswer()
    {
        var (answered, thrown, recorded, before, js) = await Send(HandOverAnswer.Answers);

        Assert.Null(thrown);
        Assert.True(answered);
        Assert.Equal(1, recorded);
        Assert.True(before);
        var call = Assert.Single(js.Calls);
        Assert.Equal("downloadFile", call.Identifier);
        Assert.Equal(["export.csv", "text/csv", "AAAA"], call.Arguments);
    }

    [Fact]
    public async Task AHandOverNeverAnswered_RecordsOnceBeforeTheWaitEnds_ThrowsNothing_AndReportsNoAnswer()
    {
        var (answered, thrown, recorded, before, _) = await Send(HandOverAnswer.NeverAnswers);

        Assert.Null(thrown);
        Assert.False(answered);
        Assert.Equal(1, recorded);
        Assert.True(before);
    }

    [Fact]
    public async Task AHandOverWhoseCircuitGoesAwayWhileItWaits_IsNoAnswer()
    {
        var recorded = 0;
        var gone = new TaskCompletionSource<IJSVoidResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var pending = new PendingRuntime(gone.Task);

        var send = FileHandOver.SendAsync(pending, "export.csv", "text/csv", "AAAA", () => recorded++);
        Assert.Equal(1, recorded);
        gone.SetException(new JSDisconnectedException(HandOverScript.Disconnected));

        Assert.False(await send);
        Assert.Equal(1, recorded);
    }

    [Fact]
    public async Task AHandOverThatFaultsAtOnce_RecordsNothing_AndThrowsTheFaultOn()
    {
        var (answered, thrown, recorded, _, js) = await Send(HandOverAnswer.FaultsAtOnce);

        Assert.IsType<JSDisconnectedException>(thrown);
        Assert.Null(answered);
        Assert.Equal(0, recorded);
        Assert.Single(js.Calls);
    }

    [Fact]
    public async Task AScriptError_IsThrownOnAfterTheLine()
    {
        var (answered, thrown, recorded, before, _) = await Send(HandOverAnswer.ScriptError);

        Assert.Equal(HandOverScript.ScriptError, Assert.IsType<JSException>(thrown).Message);
        Assert.Null(answered);
        Assert.Equal(1, recorded);
        Assert.True(before);
    }

    [Fact]
    public void TheNotConfirmedSentence_SaysSentAndNotConfirmed_AndNeitherFailedNorDownloaded()
    {
        Assert.Contains("sent", FileHandOver.NotConfirmed, StringComparison.Ordinal);
        Assert.Contains("not confirmed", FileHandOver.NotConfirmed, StringComparison.Ordinal);
        Assert.DoesNotContain("fail", FileHandOver.NotConfirmed, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("download", FileHandOver.NotConfirmed, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("export", FileHandOver.NotConfirmed, StringComparison.OrdinalIgnoreCase);
    }

    private sealed class PendingRuntime(Task<IJSVoidResult> answer) : IJSRuntime
    {
        public ValueTask<TValue> InvokeAsync<TValue>(string identifier, object?[]? args) =>
            InvokeAsync<TValue>(identifier, CancellationToken.None, args);

        public ValueTask<TValue> InvokeAsync<TValue>(string identifier, CancellationToken cancellationToken, object?[]? args) =>
            new((Task<TValue>)(object)answer);
    }
}
