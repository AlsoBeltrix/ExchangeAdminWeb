using ExchangeAdminWeb.Services.Jobs;
using Microsoft.Extensions.Logging;

namespace ExchangeAdminWeb.Tests;

/// <summary>
/// The job queue's logger for a test of the queue's change event failing twice over: once armed on a queue, a subscriber of
/// that queue's <see cref="BulkJobService.JobChanged"/> throws, and this logger then throws as the queue reports that
/// subscriber. Unarmed it logs nothing and throws nothing, as the null logger does.
/// </summary>
/// <remarks>
/// The fault enters inside the queue's own raising of the change event, after the store's change has been committed - the
/// one place a caller's committed result (a job id, a cancel's or a deletion's answer) could be turned into an exception.
/// <see cref="Reported"/> counts the reports this logger refused, so a test can show its fault was reached.
/// </remarks>
internal sealed class JobChangedReportingFault : ILogger<BulkJobService>
{
    private int _reported;

    public bool Armed { get; private set; }

    public int Reported => Volatile.Read(ref _reported);

    public void Arm(BulkJobService queue)
    {
        Armed = true;
        queue.JobChanged += _ => throw new InvalidOperationException("A JobChanged subscriber failed.");
    }

    public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

    public bool IsEnabled(LogLevel logLevel) => true;

    public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
    {
        if (Armed && formatter(state, exception).Contains("JobChanged subscriber threw", StringComparison.Ordinal))
        {
            Interlocked.Increment(ref _reported);
            throw new InvalidOperationException("The log sink failed.");
        }
    }
}
