using System.Reflection;
using ExchangeAdminWeb.Services;
using ExchangeAdminWeb.Services.Jobs;
using Microsoft.Extensions.Logging;
using NSubstitute;
using Page = ExchangeAdminWeb.Components.Pages.Comms10k;

namespace ExchangeAdminWeb.Tests;

/// <summary>
/// A replace's submission that may have queued its job is never said, recorded or mailed as "refused before any change".
/// A submission that throws is followed by a read of the job store for the job's id: found, the job is queued and said
/// so; not found, or not readable, the outcome is not known. A throw after the submission returned leaves the queued job
/// queued. In each case the approved upload is consumed, so the same confirmation cannot queue the replace twice.
/// </summary>
/// <remarks>
/// The compiled page's <c>ExecuteReplace</c> over the real job store and runner (its worker held, as the fixture holds
/// it), with the job store's change event and the runner's own log as the places a fault enters.
/// </remarks>
public sealed partial class Comms10kRefusalTests
{
    // The fault enters after the row is committed and before the submission returns: a JobChanged subscriber throws, and
    // the runner's report of it throws too, so the exception leaves Enqueue, the shared send and the submission. The page's
    // catch around the submission reads the store and finds the job.
    [Fact]
    public async Task ASubmissionThatThrowsAfterItsJobWasCommitted_IsSaidAsQueued_AndTheSameConfirmationQueuesNothingMore()
    {
        using var fixture = new Fixture();
        var (queue, repository) = ThrowingQueue(fixture);
        queue.JobChanged += _ => throw new InvalidOperationException("A subscriber failed.");
        var page = ConfirmedPage(fixture, queue);

        await InvokeReplace(page);

        var job = Assert.Single(repository.GetActive());
        Assert.Contains(job.Id, Notice(page), StringComparison.Ordinal);
        Assert.Null(Field<object>(page, "result"));
        Assert.Empty(fixture.C2Audits("Comms10k_Replace"));
        Assert.Empty(fixture.Email.ReceivedCalls());
        Assert.Null(Field<object>(page, "confirmation"));
        Assert.False(CanReplace(page));

        await InvokeReplace(page);

        Assert.Single(repository.GetActive());
    }

    // The fault enters after the submission returned: the page's own log line that the job was submitted throws. The
    // queued job stays queued and said so; nothing is recorded or mailed as refused.
    [Fact]
    public async Task AThrowAfterTheSubmissionReturned_LeavesTheJobQueued_AndSaidSo()
    {
        using var fixture = new Fixture();
        var (queue, repository) = fixture.JobQueue();
        var page = ConfirmedPage(fixture, queue);
        typeof(Page).GetProperty("Logger", BindingFlags.NonPublic | BindingFlags.Instance)!.SetValue(page, new InformationThrowingLogger());

        await InvokeReplace(page);

        var job = Assert.Single(repository.GetActive());
        Assert.Contains(job.Id, Notice(page), StringComparison.Ordinal);
        Assert.Null(Field<object>(page, "result"));
        Assert.Empty(fixture.C2Audits("Comms10k_Replace"));
        Assert.Empty(fixture.Email.ReceivedCalls());
        Assert.Null(Field<object>(page, "confirmation"));
    }

    // The fault enters as in the first test, and the subscriber has also removed the row - a job that ran and was removed
    // already looks the same from here. The page's read finds no job: the outcome is not known. Recorded Undetermined,
    // mailed as outcome unknown, the page says to look before retrying, and no refusal is recorded or mailed.
    [Fact]
    public async Task ASubmissionThatThrows_AndWhoseJobIsNotFound_IsAnUnknownOutcome_NeverARefusal()
    {
        using var fixture = new Fixture();
        var (queue, repository) = ThrowingQueue(fixture);
        queue.JobChanged += id =>
        {
            using (var connection = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={fixture.JobsDatabase};Pooling=False"))
            {
                connection.Open();
                using var command = connection.CreateCommand();
                command.CommandText = "DELETE FROM bulk_job WHERE id = $id;";
                command.Parameters.AddWithValue("$id", id);
                command.ExecuteNonQuery();
            }
            throw new InvalidOperationException("A subscriber failed.");
        };
        var page = ConfirmedPage(fixture, queue);

        await InvokeReplace(page);

        Assert.Empty(repository.GetActive());
        Assert.Null(Notice(page));
        var shown = Assert.IsType<Comms10kUpdateResult>(Field<object>(page, "result"));
        Assert.Equal(Comms10kOutcome.CouldNotConfirm, shown.Outcome);
        Assert.StartsWith(Page.SubmissionOutcomeUnknown, shown.Message, StringComparison.Ordinal);
        Assert.Null(Field<object>(page, "confirmation"));

        var row = Assert.Single(fixture.C2Audits("Comms10k_Replace"));
        Assert.Equal("Undetermined", row.GetProperty("result").GetString());
        Assert.Equal(Comms10kOutcome.CouldNotConfirm.ToString(), row.GetProperty("Outcome").GetString());
        var mail = Assert.Single(fixture.Email.ReceivedCalls()).GetArguments();
        Assert.Equal(true, mail[7]);
        Assert.Equal(Comms10kOutcome.CouldNotConfirm.ToString(), ((IReadOnlyDictionary<string, string>)mail[5]!)["Outcome"]);
        Assert.Equal(0, fixture.C5NotificationCount);
    }

    // A refusal the submission returns - here the module disabled between the first ask and the enqueue's - is still the
    // refusal it was, with its row and its mail.
    [Fact]
    public async Task ARefusalTheSubmissionReturns_IsStillRecordedAndMailedAsRefusedBeforeAnyChange()
    {
        using var fixture = new Fixture();
        var (queue, repository) = fixture.JobQueue();
        var page = ConfirmedPage(fixture, queue);
        var asks = 0;
        var authorization = NSubstitute.Substitute.For<Microsoft.AspNetCore.Authorization.IAuthorizationService>();
        NSubstitute.SubstituteExtensions.Returns(authorization.AuthorizeAsync(NSubstitute.Arg.Any<System.Security.Claims.ClaimsPrincipal>(),
                NSubstitute.Arg.Any<object?>(), NSubstitute.Arg.Any<string>()),
            _ => Task.FromResult(Interlocked.Increment(ref asks) == 1
                ? Microsoft.AspNetCore.Authorization.AuthorizationResult.Success()
                : Microsoft.AspNetCore.Authorization.AuthorizationResult.Failed()));
        typeof(Page).GetProperty("AuthorizationService", BindingFlags.NonPublic | BindingFlags.Instance)!.SetValue(page, authorization);

        await InvokeReplace(page);

        Assert.Empty(repository.GetActive());
        Assert.Null(Notice(page));
        fixture.AssertAudit("Authorization denied.", Comms10kOutcome.RefusedBeforeAnyChange);
        fixture.AssertNotification("Authorization denied.", Comms10kOutcome.RefusedBeforeAnyChange);
    }

    /// <summary>The page with a complete, confirmed upload, its replace handed <paramref name="queue"/>.</summary>
    private static Page ConfirmedPage(Fixture fixture, BulkJobService queue)
    {
        var page = fixture.Page();
        SetField(page, "resolveResult", CompleteResolution());
        SetField(page, "confirmation", new Comms10kConfirmation([Address], "members.csv", "INC123", CompleteResolution().ResolvedMembers));
        typeof(Page).GetProperty("BulkJobs", BindingFlags.NonPublic | BindingFlags.Instance)!.SetValue(page, queue);
        Assert.True(CanReplace(page));
        return page;
    }

    /// <summary>
    /// The fixture's job store under a runner whose report of a JobChanged subscriber that threw itself throws - a log
    /// sink that failed - and whose worker is held, as the fixture's is.
    /// </summary>
    private static (BulkJobService Queue, BulkJobRepository Repository) ThrowingQueue(Fixture fixture)
    {
        var (_, repository) = fixture.JobQueue();
        var queue = new BulkJobService(null!, repository, new BulkJobProcessorRegistry([]), new StubJobAuthorization(), fixture.Config,
            new SubscriberReportThrowingLogger());
        SetField(queue, "_pumpRunning", true);
        return (queue, repository);
    }

    private static string? Notice(Page page) => Field<string>(page, "submittedNotice");

    private static T? Field<T>(object target, string name) where T : class =>
        target.GetType().GetField(name, BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(target) as T;

    private sealed class SubscriberReportThrowingLogger : ILogger<BulkJobService>
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (formatter(state, exception).Contains("JobChanged subscriber threw", StringComparison.Ordinal))
                throw new InvalidOperationException("The log sink failed.");
        }
    }

    private sealed class InformationThrowingLogger : ILogger<Page>
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (logLevel == LogLevel.Information)
                throw new InvalidOperationException("The log sink failed.");
        }
    }
}
