using System.Collections.Concurrent;

namespace ExchangeAdminWeb.Tests;

/// <summary>
/// A synchronization context that holds every continuation posted to it until the test runs it, on the test's own
/// thread - as a circuit's dispatcher does while it is busy with something else. A call started on it resumes here
/// after each await, and only when the test lets it.
/// </summary>
internal sealed class HeldContinuations : SynchronizationContext
{
    private static readonly TimeSpan Watchdog = TimeSpan.FromSeconds(30);

    private readonly BlockingCollection<(SendOrPostCallback Callback, object? State)> _posted = new();
    private (SendOrPostCallback Callback, object? State)? _held;

    public override void Post(SendOrPostCallback d, object? state) => _posted.Add((d, state));

    public override void Send(SendOrPostCallback d, object? state) =>
        throw new NotSupportedException("A held context runs nothing synchronously for another thread.");

    public override SynchronizationContext CreateCopy() => this;

    /// <summary>Starts <paramref name="call"/> on this context: its first part runs now, on the test's thread.</summary>
    public Task<T> Start<T>(Func<Task<T>> call)
    {
        var previous = Current;
        SetSynchronizationContext(this);
        try
        {
            return call();
        }
        finally
        {
            SetSynchronizationContext(previous);
        }
    }

    /// <summary>
    /// Runs what the call posts until <paramref name="decided"/> has been set - an ask that has made its decision and is
    /// held from answering until <paramref name="release"/> is set, so its caller is already waiting on it - then
    /// releases it and holds the continuation its answer posts: the call is then stopped where it resumes after the
    /// ask, until <see cref="RunToEnd{T}"/>. An answer can only come after the caller waits, so it is always posted.
    /// </summary>
    public void RunUntilHeldAfter(ManualResetEventSlim decided, ManualResetEventSlim release)
    {
        var deadline = DateTime.UtcNow + Watchdog;
        while (!decided.IsSet)
        {
            if (DateTime.UtcNow > deadline)
                throw new TimeoutException("The ask was never decided.");
            if (_posted.TryTake(out var next, TimeSpan.FromMilliseconds(20)))
                Run(next);
        }

        release.Set();
        _held = Take();
    }

    /// <summary>Runs the held continuation and everything posted after it until the call has ended; its result.</summary>
    public T RunToEnd<T>(Task<T> call)
    {
        if (_held is { } held)
        {
            _held = null;
            Run(held);
        }

        var deadline = DateTime.UtcNow + Watchdog;
        while (!call.IsCompleted)
        {
            if (DateTime.UtcNow > deadline)
                throw new TimeoutException("The call did not end.");
            if (_posted.TryTake(out var next, TimeSpan.FromMilliseconds(50)))
                Run(next);
        }

        return call.GetAwaiter().GetResult();
    }

    private (SendOrPostCallback Callback, object? State) Take() =>
        _posted.TryTake(out var next, Watchdog) ? next : throw new TimeoutException("Nothing was posted.");

    private void Run((SendOrPostCallback Callback, object? State) posted)
    {
        var previous = Current;
        SetSynchronizationContext(this);
        try
        {
            posted.Callback(posted.State);
        }
        finally
        {
            SetSynchronizationContext(previous);
        }
    }
}
