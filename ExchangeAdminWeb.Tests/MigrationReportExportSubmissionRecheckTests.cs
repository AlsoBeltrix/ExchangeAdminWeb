using System.Reflection;
using System.Security.Claims;
using ExchangeAdminWeb.Authorization;
using ExchangeAdminWeb.Models;
using ExchangeAdminWeb.Services;
using ExchangeAdminWeb.Services.Jobs;
using ExchangeAdminWeb.Services.Progress;
using ExchangeAdminWeb.Services.Storage;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using static ExchangeAdminWeb.Tests.RecheckBeforeWriteHarness;

namespace ExchangeAdminWeb.Tests;

/// <summary>
/// Migration's report export submission: the module's permission is asked afresh as the last step before the job is
/// queued, fail closed, with the circuit's revocation mark read once more; the job's owner and its authorization snapshot
/// are of the operator as read at that ask, never of the principal the page was opened with; and a snapshot that cannot
/// be read queues nothing.
/// </summary>
/// <remarks>
/// The compiled page's handler over the application's own policies on real section-access and enablement stores
/// (<see cref="JobAuthorizationStores.Policies"/>), a real job store with no runner, and the audit file read back.
/// </remarks>
public sealed class MigrationReportExportSubmissionRecheckTests : IDisposable
{
    private const string OtherSid = "S-1-5-21-100-200-300-4002";
    private const string Batch = "Wave1-Finance";

    private readonly TempDir _temp = new();
    private readonly JobAuthorizationStores _stores = new("Migration", "MigrationCheck");
    private readonly MigrationStubExchange _exchange = new();
    private readonly BulkJobRepository _repository;
    private readonly BulkJobService _queue;
    private readonly CircuitRevocation _revocation = new();
    private ClaimsPrincipal _current = Operator("EXAMPLE\\jdoe", JobAuthorizationStores.GroupSid);

    public MigrationReportExportSubmissionRecheckTests()
    {
        var config = new ConfigurationBuilder().Build();
        var factory = new SqliteConnectionFactory(Path.Combine(_temp.Path, "exchangeadmin-jobs.db"));
        new JobStoreMigrator(factory).Migrate();
        _repository = new BulkJobRepository(factory);
        _queue = new BulkJobService(null!, _repository, new BulkJobProcessorRegistry([]), new StubJobAuthorization(), config,
            NullLogger<BulkJobService>.Instance);
        // The job is only queued: no runner starts it.
        typeof(BulkJobService).GetField("_pumpRunning", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(_queue, true);
    }

    public void Dispose()
    {
        _exchange.Dispose();
        _stores.Dispose();
        _temp.Dispose();
    }

    private static ClaimsPrincipal Operator(string name, string groupSid) => new(new ClaimsIdentity(
        [new Claim(ClaimTypes.Name, name), new Claim(ClaimTypes.PrimarySid, OperatorSid), new Claim(ClaimTypes.GroupSid, groupSid)], "test"));

    // The page as it stands once opened by pageLoad, one mailbox of the open batch ticked; the circuit holds _current at
    // every later read.
    private MigrationStubExchange.RenderableMigration OpenedPage(ClaimsPrincipal? pageLoad = null)
    {
        var page = new MigrationStubExchange.RenderableMigration();
        var authState = Substitute.For<AuthenticationStateProvider>();
        authState.GetAuthenticationStateAsync().Returns(_ => Task.FromResult(new AuthenticationState(_current)));
        MigrationStubExchange.Set(page, "AuthStateProvider", authState);
        MigrationStubExchange.Set(page, "AuthorizationService", _stores.Policies());
        MigrationStubExchange.Set(page, "Revocation", _revocation);
        MigrationStubExchange.Set(page, "BulkJobs", _queue);
        MigrationStubExchange.Set(page, "SectionAccess", _stores.Sections);
        MigrationStubExchange.Set(page, "Audit", _exchange.Audit);
        MigrationStubExchange.Set(page, "Logger", NullLogger<ExchangeAdminWeb.Components.Pages.Migration>.Instance);
        MigrationStubExchange.Set(page, "Progress", new ActivityProgressService());
        MigrationStubExchange.Field("operatorPrincipal").SetValue(page, pageLoad ?? _current);
        MigrationStubExchange.Field("currentUser").SetValue(page, (pageLoad ?? _current).Identity!.Name);
        MigrationStubExchange.Field("clientIpAddress").SetValue(page, "10.0.0.5");
        MigrationStubExchange.Field("expandedBatch").SetValue(page, Batch);
        MigrationStubExchange.Field("batchUsers").SetValue(page, new List<MigrationUserInfo> { new() { EmailAddress = "a@x.com", Status = "Synced" } });
        ((HashSet<string>)MigrationStubExchange.Field("selectedMailboxes").GetValue(page)!).Add("a@x.com");
        return page;
    }

    private static async Task Submit(MigrationStubExchange.RenderableMigration page) =>
        await MigrationStubExchange.Call(page, "StartReportExport").WaitAsync(TimeSpan.FromSeconds(60));

    private void AssertRefused(MigrationStubExchange.RenderableMigration page, string shown, string recorded)
    {
        Assert.Empty(_repository.GetActive());
        Assert.Null(MigrationStubExchange.Field("reportExportJobId").GetValue(page));
        MigrationStubExchange.Field("tabIndex").SetValue(page, 2);
        Assert.Contains(shown, page.RenderText(checkTheTree: true), StringComparison.Ordinal);

        var row = Assert.Single(_exchange.AuditEvents());
        Assert.Equal("ExportUserReports", Text(row, "action"));
        Assert.Equal("Failed", Text(row, "result"));
        Assert.Equal(recorded, Text(row, "error"));
        // The shared send marks its ask a re-check: the page's own check when it opened was the first.
        AssertRefusalRow(row, WriteRefusal.AuthorizationStep, foundAtRecheck: true);
    }

    [Fact]
    public async Task ThePermissionWithdrawnAfterThePageOpened_QueuesNothing_AndRecordsTheRefusal()
    {
        var page = OpenedPage();
        _stores.RemoveAccess();

        await Submit(page);

        AssertRefused(page, "Authorization denied.", "Authorization denied");
    }

    // The mark set while the operator the circuit holds still passes every policy: only an ask that reads it refuses.
    [Fact]
    public async Task TheCircuitMarkedRevoked_QueuesNothing_WhileTheOperatorStillPasses()
    {
        var page = OpenedPage();
        _revocation.TryRevoke(CircuitRevocationReason.MembershipChanged);

        await Submit(page);

        AssertRefused(page, "Authorization denied.", "Authorization denied");
    }

    // The section store cannot be read at the submission: refused as a check that could not be made - never a job queued
    // with no grants, never a denial.
    [Fact]
    public async Task AStoreThatCannotBeRead_QueuesNothing_AndSaysSo()
    {
        var page = OpenedPage();
        _stores.BreakStore(enablement: false);

        await Submit(page);

        AssertRefused(page, AuthorizationRecheck.UnreadableNothingWritten, AuthorizationRecheck.UnreadableNothingWritten);
    }

    // The policy check passes and the snapshot's own read of the section store then fails - a failure BETWEEN the two
    // reads: refused as a check that could not be made, never a job queued with no grants.
    [Fact]
    public async Task ASnapshotReadThatFailsAfterThePolicyPassed_QueuesNothing_AndSaysSo()
    {
        var page = OpenedPage();
        var failing = new AttributeEditorHarness.SwitchableStore(TestConfigStore.Create(_temp.Path)) { ReadsFail = true };
        // The policies read the healthy stores; the page's snapshot read is this one, which fails.
        MigrationStubExchange.Set(page, "SectionAccess", new SectionAccessService(new ConfigurationBuilder().Build(),
            NullLogger<SectionAccessService>.Instance, _exchange.Environment, new ExchangeAdminWeb.Modules.ModuleCatalog(),
            new SectionAccessRepository(failing)));

        await Submit(page);

        AssertRefused(page, AuthorizationRecheck.UnreadableNothingWritten, AuthorizationRecheck.UnreadableNothingWritten);
    }

    // The policy passes, and the grant is removed before the snapshot reads the section store: the snapshot holds none of
    // the operator's groups, so the runner would refuse the job - a refusal of the operator, and nothing is queued.
    [Fact]
    public async Task AGrantRemovedBetweenThePolicyAndTheSnapshot_QueuesNothing_AndIsADenial()
    {
        var page = OpenedPage();
        using var separate = new TempDir();
        var sections = new SectionAccessRepository(TestConfigStore.Create(separate.Path));
        sections.SaveAll(new Dictionary<string, string[]> { ["MigrationCheck"] = [OtherSid] });
        // The policies read the stores that still grant the operator's group; the page's snapshot read is this one.
        MigrationStubExchange.Set(page, "SectionAccess", new SectionAccessService(new ConfigurationBuilder().Build(),
            NullLogger<SectionAccessService>.Instance, _exchange.Environment, new ExchangeAdminWeb.Modules.ModuleCatalog(), sections));

        await Submit(page);

        AssertRefused(page, "Authorization denied.", "Authorization denied");
    }

    // The page opened under one account and the export clicked under another that is denied: the refusal row names the
    // account the send's ask read, not the page-load account; one that read no usable account says Unknown.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AnExportRefusedUnderAnotherAccount_IsRecordedUnderTheAccountTheSendsAskRead(bool readNoAccount)
    {
        var page = OpenedPage(pageLoad: Operator("EXAMPLE\\opened-the-page", JobAuthorizationStores.GroupSid));
        if (readNoAccount)
        {
            _current = new ClaimsPrincipal(new ClaimsIdentity(
                [new Claim(ClaimTypes.Name, "EXAMPLE\\asmith"), new Claim(ClaimTypes.GroupSid, JobAuthorizationStores.GroupSid)], "test"));
        }
        else
        {
            _current = Operator("EXAMPLE\\asmith", JobAuthorizationStores.GroupSid);
            _stores.RemoveAccess();
        }

        await Submit(page);

        Assert.Empty(_repository.GetActive());
        var row = Assert.Single(_exchange.AuditEvents());
        Assert.Equal("ExportUserReports", Text(row, "action"));
        Assert.Equal("Failed", Text(row, "result"));
        Assert.Equal(readNoAccount ? "Unknown" : "asmith", Text(row, "user"));
    }

    // An account the ask read that gives no usable name: the job's owner cannot come from it, and the page-load name is
    // not used in its place - refused as a check that could not be made.
    [Fact]
    public async Task AnAskedAccountWithNoName_QueuesNothing_AndIsNotGivenThePageLoadName()
    {
        var page = OpenedPage(pageLoad: Operator("EXAMPLE\\opened-the-page", JobAuthorizationStores.GroupSid));
        _current = new ClaimsPrincipal(new ClaimsIdentity(
            [new Claim(ClaimTypes.PrimarySid, OperatorSid), new Claim(ClaimTypes.GroupSid, JobAuthorizationStores.GroupSid)], "test"));

        await Submit(page);

        AssertRefused(page, AuthorizationRecheck.UnreadableNothingWritten, AuthorizationRecheck.UnreadableNothingWritten);
    }

    // An account the ask read whose name is only blanks is an account with no name: refused, and recorded as Unknown,
    // never under the blanks.
    [Fact]
    public async Task AnAskedAccountWhoseNameIsBlank_IsRecordedAsUnknown()
    {
        var page = OpenedPage(pageLoad: Operator("EXAMPLE\\opened-the-page", JobAuthorizationStores.GroupSid));
        _current = Operator("   ", JobAuthorizationStores.GroupSid);

        await Submit(page);

        AssertRefused(page, AuthorizationRecheck.UnreadableNothingWritten, AuthorizationRecheck.UnreadableNothingWritten);
        Assert.Equal("Unknown", Text(Assert.Single(_exchange.AuditEvents()), "user"));
    }

    // The job is of the operator the submission's ask read: the principal the page was opened with is in no group and
    // named otherwise; the one the circuit holds at the click is in the section's group. The job carries the click's
    // snapshot and owner, and the runner accepts it.
    [Fact]
    public async Task TheJob_IsOfTheOperatorAsReadAtTheSubmission_NotOfThePageLoadPrincipal()
    {
        var page = OpenedPage(pageLoad: Operator("EXAMPLE\\opened-the-page", OtherSid));

        await Submit(page);

        var job = Assert.Single(_repository.GetActive());
        var snapshot = Assert.IsType<JobAuthorizationSnapshot>(JobAuthorizationSnapshot.FromJson(job.AuthSnapshotJson));
        Assert.Equal([JobAuthorizationStores.GroupSid], snapshot.AuthorizedGroups);
        Assert.Null(_stores.Authorization.Check(job));
        Assert.Equal("EXAMPLE\\jdoe", job.SubmittedBy);
        Assert.Equal(job.Id, MigrationStubExchange.Field("reportExportJobId").GetValue(page));
        var row = Assert.Single(_exchange.AuditEvents());
        Assert.Equal("Success", Text(row, "result"));
        Assert.Equal("jdoe", Text(row, "user"));
    }
}
