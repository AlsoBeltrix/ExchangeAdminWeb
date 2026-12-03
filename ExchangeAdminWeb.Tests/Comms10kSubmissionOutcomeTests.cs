using System.Reflection;
using System.Security.Claims;
using ExchangeAdminWeb.Services;
using ExchangeAdminWeb.Services.Jobs;
using Microsoft.AspNetCore.Components.Authorization;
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
/// it), with the runner's test hook after the insert and the page's own log as the places a fault enters.
/// </remarks>
public sealed partial class Comms10kRefusalTests
{
    // The fault enters after the row is committed and before the submission returns: the queue's test hook run once the
    // insert has landed throws - a store whose answer was lost - so the exception leaves Enqueue, the shared send and the
    // submission. The page's catch around the submission reads the store and finds the job.
    [Fact]
    public async Task ASubmissionThatThrowsAfterItsJobWasCommitted_IsSaidAsQueued_AndTheSameConfirmationQueuesNothingMore()
    {
        using var fixture = new Fixture();
        var (queue, repository) = ThrowingQueue(fixture);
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

    // The fault enters as in the first test, and the hook has also removed the row - a job that ran and was removed
    // already looks the same from here. The page's read finds no job: the outcome is not known. Recorded Undetermined,
    // mailed as outcome unknown, the page says to look before retrying, and no refusal is recorded or mailed.
    [Fact]
    public async Task ASubmissionThatThrows_AndWhoseJobIsNotFound_IsAnUnknownOutcome_NeverARefusal()
    {
        using var fixture = new Fixture();
        var (queue, repository) = ThrowingQueue(fixture, removeTheRow: true);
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

    // What the administrator sees of an outcome that is not known, read from the rendered page. The fault enters as in the
    // test above: the queue's hook after the insert removes the row and throws, so the page's read finds no job. Before the
    // click the validation panel and a loaded member preview are drawn (so the test can see them); after it, neither is:
    // nothing says the list has not changed or to fix and re-upload the file, and the notice and the job's id are drawn.
    // With preview: a Preview that then fails - its credential read throwing at the test's stand-in vault - is said beside
    // the member list, and the notice is still drawn, with no "Nothing was changed.".
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AnUnknownOutcome_IsDrawnWithItsJobId_AndNothingOnThePageSaysTheListIsUnchanged(bool previewFailsAfterwards)
    {
        using var fixture = new Fixture();
        using var progress = new ExchangeAdminWeb.Services.Progress.ActivityProgressService();
        var (queue, _) = ThrowingQueue(fixture, removeTheRow: true);
        string? queuedId = null;
        var lose = queue.AfterTheInsert!;
        queue.AfterTheInsert = id => { queuedId = id; lose(id); };
        var page = ConfirmedPage(fixture, queue);
        SetPageProperty(page, "Comms10kService", fixture.Service);
        SetPageProperty(page, "Progress", progress);
        SetField(page, "authChecked", true);
        SetField(page, "preview", new Comms10kMemberList
        {
            GroupName = "Comms-10k",
            TotalCount = 1,
            Members = [new Comms10kMember { Email = "previewed@example.test", DisplayName = "Previewed Member" }],
        });
        var before = SubmissionRenderText(page);
        Assert.Contains("The distribution list has", before, StringComparison.Ordinal);
        Assert.Contains("previewed@example.test", before, StringComparison.Ordinal);

        await InvokeReplace(page);
        if (previewFailsAfterwards)
        {
            fixture.BeforeCredentialResponse = () => throw new HttpRequestException("The stand-in vault is unreachable.");
            await InvokePage(page, "LoadPreview");
        }

        var shown = SubmissionRenderText(page);
        Assert.NotNull(queuedId);
        Assert.Contains(Page.SubmissionOutcomeUnknown, shown, StringComparison.Ordinal);
        Assert.Contains(queuedId!, shown, StringComparison.Ordinal);
        Assert.DoesNotContain("The distribution list has", shown, StringComparison.Ordinal);
        Assert.DoesNotContain("Fix the file and re-upload", shown, StringComparison.Ordinal);
        Assert.DoesNotContain("list unchanged", shown, StringComparison.Ordinal);
        Assert.DoesNotContain("Nothing was changed.", shown, StringComparison.Ordinal);
        Assert.DoesNotContain("previewed@example.test", shown, StringComparison.Ordinal);
        if (previewFailsAfterwards)
            Assert.Contains("Could not read the member list", shown, StringComparison.Ordinal);
    }

    // The page is re-bound to a second account while the first's submission is pending: inside the enqueue, once the row
    // is committed, the queue's hook signs the circuit in as the second account and runs the page's jobs reload, which
    // binds the page's jobs to that account. With throws, the hook then throws, so the job is recovered by the page's read
    // of the store; without, the submission returns normally. Either way the job is the first account's and queued, and
    // the second account is shown no notice and no job id.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task APageReboundToAnotherAccountDuringTheSubmission_ShowsThatAccountNoNoticeOfTheJob(bool throws)
    {
        using var fixture = new Fixture();
        using var progress = new ExchangeAdminWeb.Services.Progress.ActivityProgressService();
        var (queue, repository) = fixture.JobQueue();
        var page = ConfirmedPage(fixture, queue);
        SetPageProperty(page, "Comms10kService", fixture.Service);
        SetPageProperty(page, "Progress", progress);
        SetField(page, "authChecked", true);
        var current = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.Name, "EXAMPLE\\operator"),
            new Claim(ClaimTypes.PrimarySid, C5AccountSid), new Claim(ClaimTypes.GroupSid, C5GroupSid)], "test"));
        var authState = Substitute.For<AuthenticationStateProvider>();
        authState.GetAuthenticationStateAsync().Returns(_ => Task.FromResult(new AuthenticationState(current)));
        SetPageProperty(page, "AuthStateProvider", authState);
        string? queuedId = null;
        queue.AfterTheInsert = id =>
        {
            queuedId = id;
            current = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.Name, "EXAMPLE\\second"),
                new Claim(ClaimTypes.PrimarySid, "S-1-5-21-1000-2000-3000-1999"), new Claim(ClaimTypes.GroupSid, C5GroupSid)], "test"));
            var reloaded = (Task<bool>)typeof(Page).GetMethod("LoadOwnedJobsAsync", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(page, null)!;
            Assert.True(reloaded.IsCompleted);
            Assert.Equal("EXAMPLE\\second", Field<string>(page, "jobsActor"));
            if (throws)
                throw new InvalidOperationException("The job store's answer was lost.");
        };

        await InvokeReplace(page);

        var job = Assert.Single(repository.GetActive());
        Assert.Equal(queuedId, job.Id);
        Assert.Equal("EXAMPLE\\operator", job.SubmittedBy);
        Assert.Null(Notice(page));
        var shown = SubmissionRenderText(page);
        Assert.DoesNotContain(job.Id, shown, StringComparison.Ordinal);
        Assert.DoesNotContain("Submitted.", shown, StringComparison.Ordinal);
    }

#pragma warning disable BL0006 // the render tree is read as the renderer reads it
    private static string SubmissionRenderText(Page page)
    {
        using var builder = new Microsoft.AspNetCore.Components.Rendering.RenderTreeBuilder();
        typeof(Page).GetMethod("BuildRenderTree", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(page, [builder]);
        (typeof(Microsoft.AspNetCore.Components.Rendering.RenderTreeBuilder).GetMethod("AssertTreeIsValid", BindingFlags.Instance | BindingFlags.NonPublic)
            ?? throw new InvalidOperationException("RenderTreeBuilder.AssertTreeIsValid not found - this test is stale"))
            .Invoke(builder, [page]);
        var frames = builder.GetFrames();
        return string.Join(" ", frames.Array.Take(frames.Count).Select(frame => frame.FrameType switch
        {
            Microsoft.AspNetCore.Components.RenderTree.RenderTreeFrameType.Text => frame.TextContent,
            Microsoft.AspNetCore.Components.RenderTree.RenderTreeFrameType.Markup => frame.MarkupContent,
            _ => "",
        }));
    }
#pragma warning restore BL0006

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
    /// The fixture's job store and held worker, with an enqueue that throws once its row is committed - a store whose
    /// answer was lost; with <paramref name="removeTheRow"/>, the row is removed first, as a job that already ran and was
    /// removed would be.
    /// </summary>
    private static (BulkJobService Queue, BulkJobRepository Repository) ThrowingQueue(Fixture fixture, bool removeTheRow = false)
    {
        var (queue, repository) = fixture.JobQueue();
        queue.AfterTheInsert = id =>
        {
            if (removeTheRow)
            {
                using var connection = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={fixture.JobsDatabase};Pooling=False");
                connection.Open();
                using var command = connection.CreateCommand();
                command.CommandText = "DELETE FROM bulk_job WHERE id = $id;";
                command.Parameters.AddWithValue("$id", id);
                command.ExecuteNonQuery();
            }
            throw new InvalidOperationException("The job store's answer was lost.");
        };
        return (queue, repository);
    }

    private static string? Notice(Page page) => Field<string>(page, "submittedNotice");

    private static T? Field<T>(object target, string name) where T : class =>
        target.GetType().GetField(name, BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(target) as T;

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
