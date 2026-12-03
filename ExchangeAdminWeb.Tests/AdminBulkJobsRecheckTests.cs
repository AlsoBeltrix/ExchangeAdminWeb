using System.Reflection;
using System.Security.Claims;
using ExchangeAdminWeb.Authorization;
using ExchangeAdminWeb.Services;
using ExchangeAdminWeb.Services.Jobs;
using ExchangeAdminWeb.Services.Progress;
using ExchangeAdminWeb.Services.Storage;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.AspNetCore.Components.Rendering;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Page = ExchangeAdminWeb.Components.Pages.AdminBulkJobs;

namespace ExchangeAdminWeb.Tests;

/// <summary>
/// Admin Bulk Jobs' Cancel and Remove: each is a write of the job store, asked through the shared permission when the
/// click starts and asked again at the write, with the circuit's revocation mark read once more and the write claimed on
/// the continuation that issues it (<see cref="AuthorizationRecheck.SendAsync{T}"/>). A permission withdrawn after the
/// click's first ask, a circuit marked revoked then, or a store that can no longer be read changes nothing, is shown and
/// is recorded by what refused.
/// </summary>
/// <remarks>
/// The compiled page's handlers over the application's own policies on real section-access and enablement stores
/// (<see cref="JobAuthorizationStores.Policies"/>), a real job store with no runner, and the audit file read back. Nothing
/// here reaches Exchange, a directory, a vault or the network.
/// </remarks>
public sealed class AdminBulkJobsRecheckTests : IDisposable
{
    private const string Name = @"CONTOSO\operator";
    private const string AccessRemoved = "Your access to bulk job administration has been removed. Reload the page.";
    private readonly TempDir _temp = new();
    private readonly JobAuthorizationStores _stores = new("AdminBulkJobs", "AdminBulkJobs");
    private readonly RecheckBeforeWriteHarness _r = new();
    private readonly ActivityProgressService _progress = new();
    private readonly BulkJobRepository _repository;
    private readonly BulkJobService _jobs;
    private readonly CircuitRevocation _revocation = new();
    private Page? _page;

    public AdminBulkJobsRecheckTests()
    {
        var factory = new SqliteConnectionFactory(Path.Combine(_temp.Path, "exchangeadmin-jobs.db"));
        new JobStoreMigrator(factory).Migrate();
        _repository = new BulkJobRepository(factory);
        _jobs = new BulkJobService(null!, _repository, new BulkJobProcessorRegistry([]), new StubJobAuthorization(), new ConfigurationBuilder().Build(),
            NullLogger<BulkJobService>.Instance);
        // The job is only stored: no runner starts it.
        typeof(BulkJobService).GetField("_pumpRunning", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(_jobs, true);
    }

    public void Dispose()
    {
        _progress.Dispose();
        _r.Dispose();
        _stores.Dispose();
        _temp.Dispose();
    }

    public static TheoryData<string> JobControls() => new() { "CancelJob", "RemoveJob" };

    [Theory]
    [MemberData(nameof(JobControls))]
    public async Task APermissionWithdrawnAfterTheClicksFirstAsk_ChangesNothing_AndIsRecordedAsFoundAtTheRecheck(string control)
    {
        var job = AJob(finished: control == "RemoveJob");

        await ControlTheJob(control, job, afterTheFirstAsk: _stores.RemoveAccess);

        AssertUntouched(control, job);
        AssertRefused(control, shown: AccessRemoved, recorded: "Authorization denied.");
    }

    // The mark is set while the operator the circuit holds still passes the policy: only an ask that reads the mark refuses.
    [Theory]
    [MemberData(nameof(JobControls))]
    public async Task ACircuitMarkedRevokedAfterTheClicksFirstAsk_ChangesNothing(string control)
    {
        var job = AJob(finished: control == "RemoveJob");

        await ControlTheJob(control, job, afterTheFirstAsk: () => _revocation.TryRevoke(CircuitRevocationReason.MembershipChanged));

        AssertUntouched(control, job);
        AssertRefused(control, shown: AccessRemoved, recorded: "Authorization denied.");
    }

    [Theory]
    [MemberData(nameof(JobControls))]
    public async Task AStoreThatCannotBeReadAtTheWrite_ChangesNothing_AndSaysItCouldNotBeRechecked(string control)
    {
        var job = AJob(finished: control == "RemoveJob");

        await ControlTheJob(control, job, afterTheFirstAsk: () => _stores.BreakStore(enablement: false));

        AssertUntouched(control, job);
        AssertRefused(control, shown: AuthorizationRecheck.UnreadableNothingWritten, recorded: AuthorizationRecheck.UnreadableNothingWritten);
    }

    [Theory]
    [MemberData(nameof(JobControls))]
    public async Task AJobControlWhosePermissionHolds_IsDone_AndItsRowNamesTheAccountTheAskRead(string control)
    {
        var job = AJob(finished: control == "RemoveJob");

        // The page was opened under another name: the click's row is the operator its own ask read.
        await ControlTheJob(control, job, pageLoadName: @"CONTOSO\somebodyelse");

        if (control == "RemoveJob")
            Assert.Null(_repository.Get(job.Id));
        else
            Assert.Equal(BulkJobStatus.Cancelled, _repository.Get(job.Id)!.Status);
        var row = Assert.Single(_r.AuditRows());
        Assert.Equal("Success", RecheckBeforeWriteHarness.Text(row, "result"));
        Assert.Equal("operator", RecheckBeforeWriteHarness.Text(row, "user"));
        Assert.False(row.TryGetProperty("refusedAt", out _));
    }

    // The page was opened under another name and the click refused at its first ask: the refusal row names the account
    // the ask read, not the page-load name.
    [Theory]
    [MemberData(nameof(JobControls))]
    public async Task AJobControlRefusedAtItsFirstAsk_IsRecordedUnderTheAccountTheAskRead(string control)
    {
        var job = AJob(finished: control == "RemoveJob");
        _stores.RemoveAccess();

        await ControlTheJob(control, job, pageLoadName: @"CONTOSO\opened-the-page");

        AssertUntouched(control, job);
        var row = Assert.Single(_r.AuditRows());
        Assert.Equal("Failed", RecheckBeforeWriteHarness.Text(row, "result"));
        Assert.Equal("operator", RecheckBeforeWriteHarness.Text(row, "user"));
        RefusalRowConventionTests.AssertRefusalShape(row, WriteRefusal.AuthorizationStep, foundAtRecheck: false);
    }

    // ---- the harness ----

    private void AssertUntouched(string control, BulkJob job)
    {
        var stored = Assert.IsType<BulkJob>(_repository.Get(job.Id));
        Assert.Equal(control == "RemoveJob" ? BulkJobStatus.Completed : BulkJobStatus.Queued, stored.Status);
        Assert.False(stored.CancelRequested);
    }

    private void AssertRefused(string control, string shown, string recorded)
    {
        Assert.Equal(shown, (string?)typeof(Page).GetField("actionMessage", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(_page));
        Assert.Contains(shown, RenderedText(), StringComparison.Ordinal);
        var row = Assert.Single(_r.AuditRows());
        Assert.Equal(control == "RemoveJob" ? "AdminBulkJobs_RemoveJob" : "AdminBulkJobs_CancelJob", RecheckBeforeWriteHarness.Text(row, "action"));
        Assert.Equal("Failed", RecheckBeforeWriteHarness.Text(row, "result"));
        Assert.Equal(recorded, RecheckBeforeWriteHarness.Text(row, "error"));
        Assert.Equal("operator", RecheckBeforeWriteHarness.Text(row, "user"));
        RefusalRowConventionTests.AssertRefusalShape(row, WriteRefusal.AuthorizationStep, foundAtRecheck: true);
    }

    private BulkJob AJob(bool finished)
    {
        var job = new BulkJob
        {
            Id = Guid.NewGuid().ToString("N"),
            ModuleId = "Comms10k",
            JobType = "T",
            Status = BulkJobStatus.Queued,
            SubmittedBy = "CONTOSO\\jdoe",
            SubmittedByDisplay = "CONTOSO\\jdoe",
            SubmittedIp = "10.0.0.9",
            Ticket = RecheckBeforeWriteHarness.Ticket,
            AuthSnapshotJson = "{}",
            PayloadJson = "{}",
            SubmittedAtUtc = DateTime.UtcNow,
            TotalRows = 3,
        };
        _repository.Insert(job);
        if (finished)
            Assert.True(_repository.TryFinish(job.Id, BulkJobStatus.Completed, null, DateTime.UtcNow, BulkJobStatus.Queued));
        return _repository.Get(job.Id)!;
    }

    private async Task ControlTheJob(string control, BulkJob job, Action? afterTheFirstAsk = null, string pageLoadName = Name)
    {
        var principal = new ClaimsPrincipal(new ClaimsIdentity(
            [new Claim(ClaimTypes.Name, Name), new Claim(ClaimTypes.PrimarySid, RecheckBeforeWriteHarness.OperatorSid), new Claim(ClaimTypes.GroupSid, JobAuthorizationStores.GroupSid)], "test"));
        var authState = Substitute.For<AuthenticationStateProvider>();
        authState.GetAuthenticationStateAsync().Returns(_ => Task.FromResult(new AuthenticationState(principal)));

        _page = new Page();
        RecheckBeforeWriteHarness.SetProperty(_page, "Audit", _r.Audit);
        RecheckBeforeWriteHarness.SetProperty(_page, "AuthStateProvider", authState);
        RecheckBeforeWriteHarness.SetProperty(_page, "AuthorizationService", new AfterTheFirstAsk(_stores.Policies(), afterTheFirstAsk ?? (() => { })));
        RecheckBeforeWriteHarness.SetProperty(_page, "Revocation", _revocation);
        RecheckBeforeWriteHarness.SetProperty(_page, "BulkJobs", _jobs);
        RecheckBeforeWriteHarness.SetProperty(_page, "Progress", _progress);
        RecheckBeforeWriteHarness.SetProperty(_page, "Logger", NullLogger<Page>.Instance);
        RecheckBeforeWriteHarness.SetField(_page, "currentUser", pageLoadName);
        RecheckBeforeWriteHarness.SetField(_page, "clientIpAddress", "10.0.0.5");
        RecheckBeforeWriteHarness.SetField(_page, "authChecked", true);
        RecheckBeforeWriteHarness.SetField(_page, "authorized", true); // the page's own check passed when it opened
        await RecheckBeforeWriteHarness.Call(_page, control, job).WaitAsync(TimeSpan.FromSeconds(60));
    }

#pragma warning disable BL0006 // the render tree is read as the renderer reads it
    private string RenderedText()
    {
        using var builder = new RenderTreeBuilder();
        typeof(Page).GetMethod("BuildRenderTree", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(_page, [builder]);
        (typeof(RenderTreeBuilder).GetMethod("AssertTreeIsValid", BindingFlags.Instance | BindingFlags.NonPublic)
            ?? throw new InvalidOperationException("RenderTreeBuilder.AssertTreeIsValid not found - this test is stale"))
            .Invoke(builder, [_page]);
        var frames = builder.GetFrames();
        return string.Join(" ", frames.Array.Take(frames.Count).Select(frame => frame.FrameType switch
        {
            Microsoft.AspNetCore.Components.RenderTree.RenderTreeFrameType.Text => frame.TextContent,
            Microsoft.AspNetCore.Components.RenderTree.RenderTreeFrameType.Markup => frame.MarkupContent,
            _ => "",
        }));
    }
#pragma warning restore BL0006
}
