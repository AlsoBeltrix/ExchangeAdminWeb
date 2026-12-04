using Microsoft.JSInterop;

namespace ExchangeAdminWeb.Tests;

/// <summary>Audit rows under a log root, read while a writer may still hold the file.</summary>
public static class HandOverRows
{
    /// <summary>The number of audit rows, or -1 when the file could not be read just now.</summary>
    public static int Count(string logRoot)
    {
        try
        {
            return SubmittedValueHarness.AuditRows(logRoot).Count;
        }
        catch (Exception ex) when (ex is IOException or System.Text.Json.JsonException)
        {
            return -1;
        }
    }

    /// <summary>Waits, up to a bound, until at least <paramref name="rows"/> audit rows have been written.</summary>
    public static async Task WaitFor(string logRoot, int rows)
    {
        var until = DateTime.UtcNow + TimeSpan.FromSeconds(10);
        while (Count(logRoot) < rows && DateTime.UtcNow < until)
            await Task.Delay(5);
        Assert.True(Count(logRoot) >= rows, $"fewer than {rows} audit row(s) were written");
    }
}

/// <summary>How a stand-in browser answers a file hand-over.</summary>
public enum HandOverAnswer
{
    /// <summary>The browser runs the script and answers.</summary>
    Answers,

    /// <summary>The call is issued and no answer ever comes: the runtime's time-out cancels it.</summary>
    NeverAnswers,

    /// <summary>The call faults as it is made (the circuit is gone for good), before anything is sent.</summary>
    FaultsAtOnce,

    /// <summary>The call is issued and the browser answers that its script failed.</summary>
    ScriptError,
}

/// <summary>
/// A script runtime for the browser's <c>downloadFile</c> function. A fault at once completes before the caller can
/// wait, as a call the runtime refuses to issue does; every other answer arrives later, as an answer that crosses the
/// connection does. When <see cref="AnswerWhen"/> is set the answer is held until it holds (or a bound passes), and
/// <see cref="HeldAtAnswer"/> says whether it did: a test sees what had happened before the answer was given.
/// </summary>
public sealed class HandOverScript(HandOverAnswer answer) : IJSRuntime
{
    public const string ScriptError = "The browser's script failed for the stand-in.";
    public const string Disconnected = "The circuit is gone for the stand-in.";
    private static readonly TimeSpan HoldBound = TimeSpan.FromSeconds(5);

    public HandOverAnswer Answer { get; set; } = answer;

    /// <summary>Each call's identifier and arguments, in order.</summary>
    public List<(string Identifier, object?[] Arguments)> Calls { get; } = [];

    /// <summary>What must hold before the answer is given (not for a fault at once).</summary>
    public Func<bool>? AnswerWhen { get; set; }

    /// <summary>Whether <see cref="AnswerWhen"/> held when the answer was given; null until then.</summary>
    public bool? HeldAtAnswer { get; private set; }

    public ValueTask<TValue> InvokeAsync<TValue>(string identifier, object?[]? args) =>
        InvokeAsync<TValue>(identifier, CancellationToken.None, args);

    public ValueTask<TValue> InvokeAsync<TValue>(string identifier, CancellationToken cancellationToken, object?[]? args)
    {
        Calls.Add((identifier, args ?? []));
        if (Answer == HandOverAnswer.FaultsAtOnce)
            return ValueTask.FromException<TValue>(new JSDisconnectedException(Disconnected));

        return new ValueTask<TValue>(Later<TValue>());
    }

    private async Task<TValue> Later<TValue>()
    {
        await Task.Delay(1).ConfigureAwait(false);
        if (AnswerWhen is { } condition)
        {
            var until = DateTime.UtcNow + HoldBound;
            while (!condition() && DateTime.UtcNow < until)
                await Task.Delay(5).ConfigureAwait(false);
            HeldAtAnswer = condition();
        }
        return Answer switch
        {
            HandOverAnswer.NeverAnswers => throw new TaskCanceledException("The JavaScript call timed out for the stand-in."),
            HandOverAnswer.ScriptError => throw new JSException(ScriptError),
            _ => default!,
        };
    }
}
