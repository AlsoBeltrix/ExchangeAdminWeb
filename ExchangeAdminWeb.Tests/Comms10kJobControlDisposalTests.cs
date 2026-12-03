using System.Security.Claims;
using ExchangeAdminWeb.Services.Jobs;
using ExchangeAdminWeb.Services.Progress;
using Microsoft.AspNetCore.Authorization;
using NSubstitute;
using Page = ExchangeAdminWeb.Components.Pages.Comms10k;

namespace ExchangeAdminWeb.Tests;

/// <summary>
/// A cancel or a deletion that reaches the job store's send is recorded whatever becomes of the page: the page disposed
/// while the send's ask is pending - an operator navigating away inside the circuit - still writes the control's row,
/// naming the operator, for the job the store changed and for a write the ask refused alike.
/// </summary>
/// <remarks>
/// The fault enters at the authorization service: its second answer - the send's own ask, after the click's first - is
/// given only once the page has been disposed. The real job store; no Exchange, no directory.
/// </remarks>
public sealed partial class Comms10kRefusalTests
{
    [Theory]
    [InlineData(false, true)]
    [InlineData(true, true)]
    [InlineData(false, false)]
    [InlineData(true, false)]
    public async Task AJobControlWhosePageIsDisposedDuringTheSendsAsk_IsStillRecorded_NamingTheOperator(bool delete, bool holds)
    {
        using var fixture = new Fixture();
        using var progress = new ActivityProgressService();
        var (page, repository) = C5Page(fixture, progress);
        var id = delete ? "own-finished" : "own-active";
        repository.Insert(C5Job(id, delete ? BulkJobStatus.Completed : BulkJobStatus.Queued));
        var asks = 0;
        var authorization = Substitute.For<IAuthorizationService>();
        authorization.AuthorizeAsync(Arg.Any<ClaimsPrincipal>(), Arg.Any<object?>(), Arg.Any<string>()).Returns(_ =>
        {
            if (Interlocked.Increment(ref asks) == 1)
                return Task.FromResult(AuthorizationResult.Success());
            page.Dispose();
            return Task.FromResult(holds ? AuthorizationResult.Success() : AuthorizationResult.Failed());
        });
        SetPageProperty(page, "AuthorizationService", authorization);

        await C5Invoke(page, "ChangeOwnedJob", id, delete);

        Assert.Equal(2, asks);
        if (holds && delete)
            Assert.Null(repository.Get(id));
        else if (holds)
            Assert.Equal(BulkJobStatus.Cancelled, repository.Get(id)!.Status);
        else
            Assert.Equal(delete ? BulkJobStatus.Completed : BulkJobStatus.Queued, repository.Get(id)!.Status);

        var row = Assert.Single(fixture.C5ControlAudits());
        Assert.Equal(delete ? "Comms10k_DeleteJob" : "Comms10k_CancelJob", row.GetProperty("action").GetString());
        Assert.Equal(holds ? "Success" : "Failed", row.GetProperty("result").GetString());
        Assert.Equal(C5Owner, row.GetProperty("Actor").GetString());
        Assert.Equal(id, row.GetProperty("RequestedJobId").GetString());
        if (!holds)
            Assert.Equal("Authorization", row.GetProperty("refusedAt").GetString());
    }

    // The store deletes the job, and the queue's change event then fails twice over: a subscriber throws and the queue's
    // log of it throws too. The fault enters inside the queue's DeleteOwnedJob, after the row is gone. The deletion is
    // answered as done, shown as done, and its control row says the job was deleted.
    [Fact]
    public async Task ADeletionWhoseChangeEventReportingThrowsAfterTheRowIsGone_IsRecordedAsDeleted()
    {
        using var fixture = new Fixture();
        using var progress = new ActivityProgressService();
        var (page, _) = C5Page(fixture, progress);
        var fault = new JobChangedReportingFault();
        var (queue, repository) = fixture.JobQueue(fault);
        SetPageProperty(page, "BulkJobs", queue);
        repository.Insert(C5Job("own-finished", BulkJobStatus.Completed));
        var authorization = Substitute.For<IAuthorizationService>();
        authorization.AuthorizeAsync(Arg.Any<ClaimsPrincipal>(), Arg.Any<object?>(), Arg.Any<string>())
            .Returns(Task.FromResult(AuthorizationResult.Success()));
        SetPageProperty(page, "AuthorizationService", authorization);
        fault.Arm(queue);

        await C5Invoke(page, "ChangeOwnedJob", "own-finished", true);

        Assert.Equal(1, fault.Reported);
        Assert.Null(repository.Get("own-finished"));
        Assert.Contains("Job record deleted.", C5RenderText(page), StringComparison.Ordinal);
        var row = Assert.Single(fixture.C5ControlAudits());
        Assert.Equal("Comms10k_DeleteJob", row.GetProperty("action").GetString());
        Assert.Equal("Success", row.GetProperty("result").GetString());
        Assert.Equal("Accepted", row.GetProperty("ControlResult").GetString());
    }
}
