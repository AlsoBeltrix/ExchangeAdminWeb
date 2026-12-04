using System.Reflection;
using System.Security.Claims;
using ExchangeAdminWeb.Authorization;
using ExchangeAdminWeb.Models;
using ExchangeAdminWeb.Services;
using ExchangeAdminWeb.Services.Jobs;
using ExchangeAdminWeb.Services.Storage;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.AspNetCore.Components.Rendering;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Page = ExchangeAdminWeb.Components.Pages.ConferenceRooms;

namespace ExchangeAdminWeb.Tests;

/// <summary>
/// The Conference Rooms CSV applies' job submission: the module's permission is asked afresh as the last step before the
/// job is queued, after the page's first ask, fail closed, with the circuit's revocation mark read once more; the job's
/// owner and its authorization snapshot are of the operator as read at that ask, never of the name the page was opened
/// with; and a snapshot that cannot be read queues nothing.
/// </summary>
/// <remarks>
/// The compiled page's handlers over the application's own policies on real section-access and enablement stores
/// (<see cref="JobAuthorizationStores.Policies"/>), a real job store with no runner, and the audit file read back. Nothing
/// here reaches Exchange, a directory, a vault or the network.
/// </remarks>
public sealed class ConferenceRoomJobSubmissionRecheckTests : IDisposable
{
    private const string Room = "room1@contoso.test";
    private const string Name = @"CONTOSO\operator";

    private readonly TempDir _temp = new();
    private readonly JobAuthorizationStores _stores = new("ConferenceRooms", "ConferenceRooms");
    private readonly RecheckBeforeWriteHarness _r = new();
    private readonly BulkJobRepository _repository;
    private readonly BulkJobService _queue;
    // Logs nothing unless a test arms it (JobChangedReportingFault).
    private readonly JobChangedReportingFault _queueLog = new();
    private readonly CircuitRevocation _revocation = new();
    private Page? _page;

    public ConferenceRoomJobSubmissionRecheckTests()
    {
        var factory = new SqliteConnectionFactory(Path.Combine(_temp.Path, "exchangeadmin-jobs.db"));
        new JobStoreMigrator(factory).Migrate();
        _repository = new BulkJobRepository(factory);
        _queue = new BulkJobService(null!, _repository, new BulkJobProcessorRegistry([]), new StubJobAuthorization(), new ConfigurationBuilder().Build(),
            _queueLog);
        // The job is only queued: no runner starts it.
        typeof(BulkJobService).GetField("_pumpRunning", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(_queue, true);
    }

    public void Dispose()
    {
        _r.Dispose();
        _stores.Dispose();
        _temp.Dispose();
    }

    public static TheoryData<string> Applies() => new() { "ApplyFinderCsv", "ApplyTypeCsv" };

    [Theory]
    [MemberData(nameof(Applies))]
    public async Task ThePermissionWithdrawnAfterTheFirstAsk_QueuesNothing_AndRecordsTheRefusal(string apply)
    {
        await Submit(apply, afterTheFirstAsk: _stores.RemoveAccess);

        AssertRefused(apply, "Authorization denied.");
    }

    // The mark set while the operator the circuit holds still passes every policy: only an ask that reads it refuses.
    [Theory]
    [MemberData(nameof(Applies))]
    public async Task TheCircuitMarkedRevokedAfterTheFirstAsk_QueuesNothing(string apply)
    {
        await Submit(apply, afterTheFirstAsk: () => _revocation.TryRevoke(CircuitRevocationReason.MembershipChanged));

        AssertRefused(apply, "Authorization denied.");
    }

    [Theory]
    [MemberData(nameof(Applies))]
    public async Task AStoreThatCannotBeReadAtTheSubmission_QueuesNothing_AndSaysSo(string apply)
    {
        await Submit(apply, afterTheFirstAsk: () => _stores.BreakStore(enablement: false));

        AssertRefused(apply, AuthorizationRecheck.UnreadableNothingWritten);
    }

    // The policies pass and the snapshot's own read of the section store fails: refused as a check that could not be
    // made, never a job queued with no grants.
    [Theory]
    [MemberData(nameof(Applies))]
    public async Task ASnapshotReadThatFails_QueuesNothing_AndSaysSo(string apply)
    {
        var failing = new AttributeEditorHarness.SwitchableStore(TestConfigStore.Create(_temp.Path)) { ReadsFail = true };
        var env = Substitute.For<IWebHostEnvironment>();
        env.ContentRootPath.Returns(_temp.Path);

        await Submit(apply, sections: new SectionAccessService(new ConfigurationBuilder().Build(),
            NullLogger<SectionAccessService>.Instance, env, new ExchangeAdminWeb.Modules.ModuleCatalog(), new SectionAccessRepository(failing)));

        AssertRefused(apply, AuthorizationRecheck.UnreadableNothingWritten);
    }

    // The policies pass and the grant is removed before the snapshot reads the section store: the snapshot holds none of
    // the operator's groups, so the runner would refuse every row - a refusal of the operator, and nothing is queued.
    [Theory]
    [MemberData(nameof(Applies))]
    public async Task AGrantRemovedBetweenThePolicyAndTheSnapshot_QueuesNothing_AndIsADenial(string apply)
    {
        var store = TestConfigStore.Create(_temp.Path);
        new SectionAccessRepository(store).SaveAll(new Dictionary<string, string[]> { ["ConferenceRooms"] = ["S-1-5-21-1000-2000-3000-9999"] });
        var env = Substitute.For<IWebHostEnvironment>();
        env.ContentRootPath.Returns(_temp.Path);

        await Submit(apply, sections: new SectionAccessService(new ConfigurationBuilder().Build(),
            NullLogger<SectionAccessService>.Instance, env, new ExchangeAdminWeb.Modules.ModuleCatalog(), new SectionAccessRepository(store)));

        AssertRefused(apply, "Authorization denied.");
    }

    // The page was opened under another name; the job is of the operator the submission's ask read, with that ask's
    // snapshot, which the runner accepts.
    [Theory]
    [MemberData(nameof(Applies))]
    public async Task TheJob_IsOfTheOperatorAsReadAtTheSubmission(string apply)
    {
        await Submit(apply, pageLoadName: "stale-name");

        var job = Assert.Single(_repository.GetActive());
        Assert.Equal(Name, job.SubmittedBy);
        Assert.Equal(ConferenceRoomBulkProcessor.ModuleName, job.ModuleId);
        var snapshot = Assert.IsType<JobAuthorizationSnapshot>(JobAuthorizationSnapshot.FromJson(job.AuthSnapshotJson));
        Assert.Equal([JobAuthorizationStores.GroupSid], snapshot.AuthorizedGroups);
        Assert.Null(_stores.Authorization.Check(job));
        Assert.True(Banner().Success, Banner().Message);
        Assert.Empty(_r.AuditRows());
        // The job is queued with the rooms it was submitted with, so a cancel before it starts counts them.
        Assert.True(job.TotalRows > 0);
        Assert.Equal(ConferenceRoomBulkProcessor.RoomsIn(System.Text.Json.JsonSerializer.Deserialize<ConferenceRoomJobPayload>(job.PayloadJson)!), job.TotalRows);
    }

    // The page was opened under another name and the submission refused at its first ask: the refusal row names the
    // account the ask read, not the page-load name.
    [Theory]
    [MemberData(nameof(Applies))]
    public async Task ASubmissionRefusedAtItsFirstAsk_IsRecordedUnderTheAccountTheAskRead(string apply)
    {
        _stores.RemoveAccess();

        await Submit(apply, pageLoadName: "CONTOSO\\opened-the-page");

        Assert.Empty(_repository.GetActive());
        Assert.Equal("Authorization denied.", Banner().Message);
        var row = Assert.Single(_r.AuditRows());
        RecheckBeforeWriteHarness.AssertRefusalRow(row, WriteRefusal.AuthorizationStep, foundAtRecheck: false);
        Assert.Equal("operator", RecheckBeforeWriteHarness.Text(row, "user"));
    }

    // The job is queued, and the queue's change event then fails twice over: a subscriber throws and the queue's log of it
    // throws too. The fault enters inside the queue's Enqueue, after the job's row is committed. The submission is the
    // queued one - its banner a success, the file consumed so Apply is not offered again - and no failed row is filed.
    [Theory]
    [MemberData(nameof(Applies))]
    public async Task AChangeEventWhoseReportingThrowsAfterTheJobIsQueued_LeavesTheSubmissionQueued(string apply)
    {
        _queueLog.Arm(_queue);

        await Submit(apply);

        Assert.Equal(1, _queueLog.Reported);
        Assert.Single(_repository.GetActive());
        Assert.True(Banner().Success, Banner().Message);
        Assert.Contains("as a background job", RenderedText(), StringComparison.Ordinal);
        Assert.True((bool)typeof(Page).GetField(apply == "ApplyFinderCsv" ? "finderApplied" : "typeApplied",
            BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(_page)!);
        Assert.Empty(_r.AuditRows());
    }

    // ---- a job's cancel and removal ----
    // Each is a write of the job store: asked again at the write and claimed on the continuation that issues it, so a
    // circuit marked revoked once the click's first ask has answered stops nothing and removes nothing.

    public static TheoryData<string> JobControls() => new() { "CancelJob", "RemoveJob" };

    [Theory]
    [MemberData(nameof(JobControls))]
    public async Task ACircuitMarkedRevokedAfterTheJobControlsAsk_ChangesNothing(string control)
    {
        var job = AJob(finished: control == "RemoveJob");

        await ControlTheJob(control, job, afterTheFirstAsk: () => _revocation.TryRevoke(CircuitRevocationReason.MembershipChanged));

        var stored = Assert.IsType<BulkJob>(_repository.Get(job.Id));
        Assert.Equal(control == "RemoveJob" ? BulkJobStatus.Completed : BulkJobStatus.Queued, stored.Status);
        Assert.False(Banner().Success);
        Assert.Equal("Authorization denied.", Banner().Message);
        var row = Assert.Single(_r.AuditRows());
        Assert.Equal(control == "RemoveJob" ? "ConferenceRooms_RemoveBulkJob" : "ConferenceRooms_CancelBulkJob", RecheckBeforeWriteHarness.Text(row, "action"));
        Assert.Equal(WriteRefusal.AuthorizationStep, RecheckBeforeWriteHarness.Text(row, "refusedAt"));
        Assert.Equal("Failed", RecheckBeforeWriteHarness.Text(row, "result"));
    }

    [Theory]
    [MemberData(nameof(JobControls))]
    public async Task APermissionWithdrawnAfterTheJobControlsAsk_ChangesNothing(string control)
    {
        var job = AJob(finished: control == "RemoveJob");

        await ControlTheJob(control, job, afterTheFirstAsk: _stores.RemoveAccess);

        Assert.Equal(control == "RemoveJob" ? BulkJobStatus.Completed : BulkJobStatus.Queued, _repository.Get(job.Id)!.Status);
        Assert.Equal("Authorization denied.", Banner().Message);
    }

    // The page was opened under another name and the job control refused at its first ask: the row names the account the
    // ask read, not the page-load name.
    [Theory]
    [MemberData(nameof(JobControls))]
    public async Task AJobControlRefusedAtItsFirstAsk_IsRecordedUnderTheAccountTheAskRead(string control)
    {
        var job = AJob(finished: control == "RemoveJob");
        _stores.RemoveAccess();

        await ControlTheJob(control, job, pageLoadName: "CONTOSO\\opened-the-page");

        Assert.Equal(control == "RemoveJob" ? BulkJobStatus.Completed : BulkJobStatus.Queued, _repository.Get(job.Id)!.Status);
        var row = Assert.Single(_r.AuditRows());
        Assert.Equal("Failed", RecheckBeforeWriteHarness.Text(row, "result"));
        Assert.Equal("operator", RecheckBeforeWriteHarness.Text(row, "user"));
    }

    [Theory]
    [MemberData(nameof(JobControls))]
    public async Task AJobControlWhosePermissionHolds_IsDone(string control)
    {
        var job = AJob(finished: control == "RemoveJob");

        await ControlTheJob(control, job);

        if (control == "RemoveJob")
            Assert.Null(_repository.Get(job.Id));
        else
            Assert.Equal(BulkJobStatus.Cancelled, _repository.Get(job.Id)!.Status);
        Assert.Equal("Success", RecheckBeforeWriteHarness.Text(Assert.Single(_r.AuditRows()), "result"));
    }

    private BulkJob AJob(bool finished)
    {
        var job = new BulkJob
        {
            Id = Guid.NewGuid().ToString("N"),
            ModuleId = ConferenceRoomBulkProcessor.ModuleName,
            JobType = ConferenceRoomJobPayload.FinderJobType,
            Status = BulkJobStatus.Queued,
            SubmittedBy = Name,
            SubmittedByDisplay = Name,
            SubmittedIp = "10.0.0.5",
            Ticket = RecheckBeforeWriteHarness.Ticket,
            AuthSnapshotJson = "{}",
            PayloadJson = "{}",
            SubmittedAtUtc = DateTime.UtcNow,
        };
        _repository.Insert(job);
        if (finished)
            Assert.True(_repository.TryFinish(job.Id, BulkJobStatus.Completed, null, DateTime.UtcNow, BulkJobStatus.Queued));
        return _repository.Get(job.Id)!;
    }

    private async Task ControlTheJob(string control, BulkJob job, Action? afterTheFirstAsk = null, string pageLoadName = Name)
    {
        BuildPage(afterTheFirstAsk, null, pageLoadName);
        await RecheckBeforeWriteHarness.Call(_page!, control, job).WaitAsync(TimeSpan.FromSeconds(60));
    }

    // ---- every row of a click names the account its first ask read, with that account's address ----

    private const string OperatorAddress = "10.0.0.61";

    // The page was opened under another account; the circuit has no address of its own, and each account has the address
    // last seen for it.
    private void NoCircuitAddress()
    {
        _r.ClientInfo.IpAddress = "Unknown";
        _r.ClientInfo.StoreForUser(Name, OperatorAddress, "agent");
        _r.ClientInfo.StoreForUser(ClickActorCases.Opener, ClickActorCases.OpenerAddress, "agent");
    }

    // A job control or a bulk submission refused at its first ask carries the address of the account that ask read, not the
    // page-opener's.
    [Theory]
    [InlineData("CancelJob")]
    [InlineData("RemoveJob")]
    [InlineData("ApplyFinderCsv")]
    [InlineData("ApplyTypeCsv")]
    public async Task ARefusalAtTheFirstAsk_WithNoCircuitAddress_CarriesTheAddressOfTheAccountTheAskRead(string click)
    {
        _stores.RemoveAccess();
        NoCircuitAddress();

        if (click is "CancelJob" or "RemoveJob")
            await ControlTheJob(click, AJob(finished: click == "RemoveJob"), pageLoadName: ClickActorCases.Opener);
        else
            await Submit(click, pageLoadName: ClickActorCases.Opener);

        var row = Assert.Single(_r.AuditRows());
        Assert.Equal("Failed", RecheckBeforeWriteHarness.Text(row, "result"));
        Assert.Equal("operator", RecheckBeforeWriteHarness.Text(row, "user"));
        Assert.Equal(OperatorAddress, RecheckBeforeWriteHarness.Text(row, "ip"));
    }

    // A job control that is done is recorded under the account its first ask read, with that account's address.
    [Theory]
    [MemberData(nameof(JobControls))]
    public async Task AnAllowedJobControl_WithNoCircuitAddress_CarriesTheAddressOfTheAccountThatClicked(string control)
    {
        NoCircuitAddress();

        await ControlTheJob(control, AJob(finished: control == "RemoveJob"), pageLoadName: ClickActorCases.Opener);

        var row = Assert.Single(_r.AuditRows());
        Assert.Equal("Success", RecheckBeforeWriteHarness.Text(row, "result"));
        Assert.Equal("operator", RecheckBeforeWriteHarness.Text(row, "user"));
        Assert.Equal(OperatorAddress, RecheckBeforeWriteHarness.Text(row, "ip"));
    }

    // ---- the harness ----

    private void AssertRefused(string apply, string said)
    {
        Assert.Empty(_repository.GetActive());
        Assert.False(Banner().Success);
        Assert.Equal(said, Banner().Message);
        Assert.Contains(said, RenderedText());
        var row = Assert.Single(_r.AuditRows());
        Assert.Equal(apply == "ApplyFinderCsv" ? "ConferenceRooms_SetMetadata" : "ConferenceRooms_SetType", RecheckBeforeWriteHarness.Text(row, "action"));
        Assert.Equal("(bulk)", RecheckBeforeWriteHarness.Text(row, "target"));
        Assert.Equal(said, RecheckBeforeWriteHarness.Text(row, "error"));
        RecheckBeforeWriteHarness.AssertRefusalRow(row, WriteRefusal.AuthorizationStep, foundAtRecheck: true);
    }

    private async Task Submit(string apply, Action? afterTheFirstAsk = null, SectionAccessService? sections = null, string pageLoadName = Name)
    {
        BuildPage(afterTheFirstAsk, sections, pageLoadName);
        if (apply == "ApplyFinderCsv")
        {
            RecheckBeforeWriteHarness.SetField(_page!, "csvFinderTicket", RecheckBeforeWriteHarness.Ticket);
            RecheckBeforeWriteHarness.SetField(_page!, "finderCsvData", new List<FinderCsvRow> { new() { Email = Room, Building = "Building 1", Capacity = 8 } });
            RecheckBeforeWriteHarness.SetField(_page!, "finderPreview", new List<RoomFinderPreviewRow> { new() { RowIndex = 0, Email = Room, RoomResolved = true } });
        }
        else
        {
            RecheckBeforeWriteHarness.SetField(_page!, "csvTypeTicket", RecheckBeforeWriteHarness.Ticket);
            RecheckBeforeWriteHarness.SetField(_page!, "typeCsvData", new List<TypeCsvRow> { new() { Email = Room, Type = "Standard" } });
            RecheckBeforeWriteHarness.SetField(_page!, "typePreview", new List<RoomTypePreviewRow> { new() { RowIndex = 0, Email = Room, RoomResolved = true } });
        }

        await RecheckBeforeWriteHarness.Call(_page!, apply).WaitAsync(TimeSpan.FromSeconds(60));
    }

    private void BuildPage(Action? afterTheFirstAsk, SectionAccessService? sections, string pageLoadName)
    {
        var principal = new ClaimsPrincipal(new ClaimsIdentity(
            [new Claim(ClaimTypes.Name, Name), new Claim(ClaimTypes.PrimarySid, RecheckBeforeWriteHarness.OperatorSid), new Claim(ClaimTypes.GroupSid, JobAuthorizationStores.GroupSid)], "test"));
        var authState = Substitute.For<AuthenticationStateProvider>();
        authState.GetAuthenticationStateAsync().Returns(_ => Task.FromResult(new AuthenticationState(principal)));

        _page = new Page();
        _r.Inject(_page, checksPrincipals: false);
        RecheckBeforeWriteHarness.SetProperty(_page, "AuthStateProvider", authState);
        RecheckBeforeWriteHarness.SetProperty(_page, "AuthorizationService", new AfterTheFirstAsk(_stores.Policies(), afterTheFirstAsk ?? (() => { })));
        RecheckBeforeWriteHarness.SetProperty(_page, "Revocation", _revocation);
        RecheckBeforeWriteHarness.SetProperty(_page, "BulkJobs", _queue);
        RecheckBeforeWriteHarness.SetProperty(_page, "SectionAccess", sections ?? _stores.Sections);
        RecheckBeforeWriteHarness.SetField(_page, "currentUser", pageLoadName);
        RecheckBeforeWriteHarness.SetField(_page, "authChecked", true);
    }

    private RoomOperationResult Banner() =>
        Assert.IsType<RoomOperationResult>(typeof(Page).GetField("result", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(_page));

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
