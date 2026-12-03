using System.Reflection;
using System.Security.Claims;
using System.Text.Json;
using ExchangeAdminWeb.Authorization;
using ExchangeAdminWeb.Models;
using ExchangeAdminWeb.Services;
using ExchangeAdminWeb.Services.Jobs;
using ExchangeAdminWeb.Services.Progress;
using ExchangeAdminWeb.Services.Storage;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.AspNetCore.Components.Rendering;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using static ExchangeAdminWeb.Tests.SubmittedValueHarness;
using TracePage = ExchangeAdminWeb.Components.Pages.MessageTrace;

namespace ExchangeAdminWeb.Tests;

/// <summary>
/// Message Analysis's one write, the detail-export job's submission: the operator's permission - the module's and
/// Trace Search beside it - is asked afresh as the last step before the job is queued, fail closed, with the circuit's
/// revocation mark read once more, and the job's authorization snapshot is taken of the operator as read at that ask,
/// never of the principal the page was opened with.
/// </summary>
/// <remarks>
/// The compiled page's handler, run by reflection over the application's own policies on real section-access and
/// enablement stores (<see cref="JobAuthorizationStores.Policies"/>) and a real job store with no runner. What the
/// operator is shown is read from the page's rendered markup.
/// </remarks>
public sealed class MessageTraceDetailSubmissionRecheckTests : IDisposable
{
    private const string Search = "MessageTraceSearch";
    private const string OtherSid = "S-1-5-21-100-200-300-4002";
    private const string Ticket = "INC0001";
    private const string TraceDenied =
        "Authorization denied. Message trace search, delivery detail and exports require the Trace Search permission.";

    private readonly TempDir _temp = new();
    private readonly JobAuthorizationStores _stores = new("MessageTrace", "MessageTrace", Search);
    private readonly BulkJobRepository _repository;
    private readonly BulkJobService _queue;
    // Logs nothing unless a test arms it (JobChangedReportingFault).
    private readonly JobChangedReportingFault _queueLog = new();
    private readonly AuditService _audit;
    private readonly CircuitRevocation _revocation = new();
    private ClaimsPrincipal _current = Operator(JobAuthorizationStores.GroupSid);

    // The circuit's client info, as the page is handed it: its own address is the one the page read when it opened.
    private readonly ClientInfoService _clientInfo = new() { IpAddress = "10.0.0.5" };

    public MessageTraceDetailSubmissionRecheckTests()
    {
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["Audit:LogRoot"] = _temp.Path }).Build();
        var log = new JsonlLogService(config, NullLogger<JsonlLogService>.Instance);
        _audit = new AuditService(log, new OperationTraceService(config, log));
        var factory = new SqliteConnectionFactory(Path.Combine(_temp.Path, "exchangeadmin-jobs.db"));
        new JobStoreMigrator(factory).Migrate();
        _repository = new BulkJobRepository(factory);
        _queue = new BulkJobService(null!, _repository, new BulkJobProcessorRegistry([]), new StubJobAuthorization(), config,
            _queueLog);
        // The job is only queued: no runner is started for it.
        typeof(BulkJobService).GetField("_pumpRunning", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(_queue, true);
    }

    public void Dispose()
    {
        _stores.Dispose();
        _temp.Dispose();
    }

    // Trace Search is taken away after the page opened: the submission is refused in the page's own words, nothing is
    // queued, and the refusal is recorded as one - nothing attempted.
    [Fact]
    public async Task TraceSearchWithdrawnAfterThePageOpened_QueuesNothing_AndRecordsTheRefusal()
    {
        var page = OpenedPage();
        _stores.Allow(Search, OtherSid);

        await Submit(page);

        Assert.Empty(_repository.GetActive());
        AssertRefused(page, TraceDenied, TraceDenied);
    }

    // The circuit carries another account at the click than the page was opened with, and the submission's first ask
    // refuses it: the refusal row names that account, not the page's; one that read no usable account says Unknown.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ARefusalAtTheFirstAsk_IsRecordedUnderTheAccountTheAskRead(bool readNoAccount)
    {
        var page = OpenedPage();
        if (readNoAccount)
        {
            _current = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.Name, "EXAMPLE\\asmith")], "Negotiate"));
        }
        else
        {
            _current = Operator(JobAuthorizationStores.GroupSid, "EXAMPLE\\asmith", OtherAccountSid);
            _stores.Allow(Search, OtherSid);
        }

        await Submit(page);

        Assert.Empty(_repository.GetActive());
        var row = Assert.Single(AuditRows());
        Assert.Equal("Failed", Text(row, "result"));
        Assert.Equal(readNoAccount ? "Unknown" : "asmith", Text(row, "user"));
    }

    // The circuit is revoked after the page opened - its principal replaced, as the membership revalidation does - and
    // the page-load principal it kept still holds everything: the submission reads the operator afresh and is refused.
    [Fact]
    public async Task TheCircuitRevokedAfterThePageOpened_QueuesNothing()
    {
        var page = OpenedPage();
        _current = new ClaimsPrincipal(new ClaimsIdentity());

        await Submit(page);

        Assert.Empty(_repository.GetActive());
        AssertRefused(page, "Authorization denied.", "Authorization denied");
    }

    // The circuit's revocation mark is set while the operator the circuit holds still passes every policy: only an ask
    // that reads the circuit's mark refuses.
    [Fact]
    public async Task TheCircuitMarkedRevoked_QueuesNothing_WhileTheOperatorStillPasses()
    {
        var page = OpenedPage();
        _revocation.TryRevoke(CircuitRevocationReason.MembershipChanged);

        await Submit(page);

        Assert.Empty(_repository.GetActive());
        AssertRefused(page, "Authorization denied.", "Authorization denied");
    }

    // The section store cannot be read at the submission: refused as a check that could not be made, never as a denial.
    [Fact]
    public async Task APermissionThatCannotBeRead_QueuesNothing_AndSaysSo()
    {
        var page = OpenedPage();
        _stores.BreakStore(enablement: false);

        await Submit(page);

        Assert.Empty(_repository.GetActive());
        AssertRefused(page, AuthorizationRecheck.UnreadableNothingWritten, AuthorizationRecheck.UnreadableNothingWritten);
    }

    // The job's snapshot is of the operator the submission's ask read: the principal the page was opened with is in no
    // group, and the one the circuit holds at the click is - the job carries the click's, and the runner accepts it.
    [Fact]
    public async Task TheJobsSnapshot_IsOfTheOperatorAsReadAtTheSubmission_NotOfThePageLoadPrincipal()
    {
        var page = OpenedPage(pageLoad: Operator(OtherSid));

        await Submit(page);

        var job = Assert.Single(_repository.GetActive());
        var snapshot = Assert.IsType<JobAuthorizationSnapshot>(JobAuthorizationSnapshot.FromJson(job.AuthSnapshotJson));
        Assert.Equal([JobAuthorizationStores.GroupSid], snapshot.AuthorizedGroups);
        Assert.Equal([JobAuthorizationStores.GroupSid], Assert.Single(snapshot.Granular!, entry => entry.Key == Search).Value);
        Assert.Null(_stores.Authorization.Check(job));
        Assert.True(Field<bool>(page, "emailJobSubmitted"));
        var row = Assert.Single(AuditRows());
        Assert.Equal("Success", Text(row, "result"));
    }

    // The circuit carries another authorized account at the click than the page was opened with: the job is owned by,
    // recorded under and - with the notify box left as the page filled it - notified to the account the submission's ask
    // read, never the page's.
    [Fact]
    public async Task AnotherAccountAtTheClick_OwnsTheJob_IsTheRecordsActor_AndIsTheDefaultRecipient()
    {
        var page = OpenedPage();
        SetField(page, "recipientTouched", false);
        _current = Operator(JobAuthorizationStores.GroupSid, "EXAMPLE\\asmith", OtherAccountSid);

        await Submit(page);

        var job = Assert.Single(_repository.GetActive());
        Assert.Equal("EXAMPLE\\asmith", job.SubmittedBy);
        Assert.Equal("EXAMPLE\\asmith", job.SubmittedByDisplay);
        var payload = JsonSerializer.Deserialize<MessageTraceDetailJobPayload>(job.PayloadJson)!;
        Assert.Equal(["asmith@contoso.test"], payload.Recipients);
        Assert.Equal("asmith@contoso.test", payload.UserEmail);

        var row = Assert.Single(AuditRows());
        Assert.Equal("Success", Text(row, "result"));
        Assert.Contains("asmith", Text(row, "user"), StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("jdoe", Text(row, "user"), StringComparison.OrdinalIgnoreCase);
    }

    // An address the operator typed is kept as typed, whoever the account at the click is.
    [Fact]
    public async Task AnotherAccountAtTheClick_KeepsTheAddressTheOperatorTyped()
    {
        var page = OpenedPage();
        _current = Operator(JobAuthorizationStores.GroupSid, "EXAMPLE\\asmith", OtherAccountSid);

        await Submit(page);

        var job = Assert.Single(_repository.GetActive());
        Assert.Equal("EXAMPLE\\asmith", job.SubmittedBy);
        var payload = JsonSerializer.Deserialize<MessageTraceDetailJobPayload>(job.PayloadJson)!;
        Assert.Equal(["jdoe@contoso.test"], payload.Recipients);
    }

    // The policies pass, and the section access the job's snapshot is taken from cannot be read at that moment: nothing is
    // queued with a snapshot that grants nothing, and the submission is refused as a check that could not be made.
    [Fact]
    public async Task ASnapshotThatCannotBeRead_QueuesNothing_AndSaysTheCheckCouldNotBeMade()
    {
        var page = OpenedPage();
        using var broken = new TempDir();
        var unreadable = new AttributeEditorHarness.SwitchableStore(TestConfigStore.Create(broken.Path)) { ReadsFail = true };
        var env = Substitute.For<Microsoft.AspNetCore.Hosting.IWebHostEnvironment>();
        env.ContentRootPath.Returns(broken.Path);
        Set(page, "SectionAccess", new SectionAccessService(new ConfigurationBuilder().Build(), NullLogger<SectionAccessService>.Instance,
            env, new ExchangeAdminWeb.Modules.ModuleCatalog(), new SectionAccessRepository(unreadable)));

        await Submit(page);

        Assert.Empty(_repository.GetActive());
        AssertRefused(page, AuthorizationRecheck.UnreadableNothingWritten, AuthorizationRecheck.UnreadableNothingWritten);
    }

    // The policies pass, and the grant is removed before the snapshot reads the section store: the snapshot holds none of
    // the operator's groups for the module, or for Trace Search beside it, so the runner would refuse the job - a refusal of
    // the operator, in the words of the permission it lacks, and nothing is queued.
    [Theory]
    [InlineData("MessageTrace")]
    [InlineData(Search)]
    public async Task AGrantRemovedBetweenThePolicyAndTheSnapshot_QueuesNothing_AndIsADenial(string removed)
    {
        var page = OpenedPage();
        using var separate = new TempDir();
        var repository = new SectionAccessRepository(TestConfigStore.Create(separate.Path));
        repository.SaveAll(new Dictionary<string, string[]>
        {
            ["MessageTrace"] = [removed == "MessageTrace" ? OtherSid : JobAuthorizationStores.GroupSid],
            [Search] = [removed == Search ? OtherSid : JobAuthorizationStores.GroupSid],
        });
        var env = Substitute.For<Microsoft.AspNetCore.Hosting.IWebHostEnvironment>();
        env.ContentRootPath.Returns(separate.Path);
        Set(page, "SectionAccess", new SectionAccessService(new ConfigurationBuilder().Build(), NullLogger<SectionAccessService>.Instance,
            env, new ExchangeAdminWeb.Modules.ModuleCatalog(), repository));

        await Submit(page);

        Assert.Empty(_repository.GetActive());
        if (removed == Search)
            AssertRefused(page, TraceDenied, TraceDenied);
        else
            AssertRefused(page, "Authorization denied.", "Authorization denied");
        Assert.Equal(JsonValueKind.True, Assert.Single(AuditRows()).GetProperty(WriteRefusal.AtRecheckKey).ValueKind);
    }

    // The job is queued, and ending the export's progress activity then throws. The fault enters at the activity handle's
    // Complete, the first call after the enqueue returned, inside the handler's try whose catch records a failed
    // submission: the queued job keeps its notice, with this submission's recipients - not the ones a previous
    // submission left - and its one record is the submission's success.
    [Fact]
    public async Task AProgressCompletionThatThrowsAfterTheJobIsQueued_LeavesTheQueuedNotice_AndNoFailedSubmissionRow()
    {
        var page = OpenedPage();
        Set(page, "Progress", new CompletionThrowingProgress());
        SetField(page, "submittedRecipientsDisplay", "earlier@contoso.test");

        await Submit(page);

        Assert.Single(_repository.GetActive());
        Assert.True(Field<bool>(page, "emailJobSubmitted"));
        Assert.Null(Field<string>(page, "detailActionError"));
        var shown = RenderedText(page);
        Assert.Contains("jdoe@contoso.test", shown, StringComparison.Ordinal);
        Assert.DoesNotContain("earlier@contoso.test", shown, StringComparison.Ordinal);
        var row = Assert.Single(AuditRows());
        Assert.Equal("Success", Text(row, "result"));
    }

    // The job is queued, and the queue's change event then fails twice over: a subscriber throws and the queue's log of it
    // throws too. The fault enters inside the queue's Enqueue, after the job's row is committed. The export is the queued
    // one - its notice shown - and its one record is the submission's success.
    [Fact]
    public async Task AChangeEventWhoseReportingThrowsAfterTheJobIsQueued_LeavesTheQueuedNotice_AndNoFailedSubmissionRow()
    {
        var page = OpenedPage();
        _queueLog.Arm(_queue);

        await Submit(page);

        Assert.Equal(1, _queueLog.Reported);
        Assert.Single(_repository.GetActive());
        Assert.True(Field<bool>(page, "emailJobSubmitted"));
        Assert.Null(Field<string>(page, "detailActionError"));
        Assert.Contains("jdoe@contoso.test", RenderedText(page), StringComparison.Ordinal);
        var row = Assert.Single(AuditRows());
        Assert.Equal("Success", Text(row, "result"));
    }

    // ---- every row of a submission names the account its first ask read, with that account's address ----

    private const string AsmithAddress = "10.0.0.41";
    private const string JdoeAddress = "10.0.0.42";

    // The circuit has no address of its own; each account has the address last seen for it.
    private void NoCircuitAddress()
    {
        _clientInfo.IpAddress = "Unknown";
        _clientInfo.StoreForUser("EXAMPLE\\asmith", AsmithAddress, "agent");
        _clientInfo.StoreForUser("EXAMPLE\\jdoe", JdoeAddress, "agent");
    }

    private void AssertTheRowNames(string user, string address)
    {
        var row = Assert.Single(AuditRows());
        Assert.Equal(user, Text(row, "user"));
        Assert.Equal(address, Text(row, "ip"));
    }

    // The page opened under jdoe and the submission clicked under asmith, who is allowed: the row names asmith and
    // carries the circuit's address, or, with none, the address last seen for asmith - never jdoe's.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AnAllowedSubmission_ClickedUnderAnotherAccount_IsRecordedUnderTheAccountThatClicked(bool noCircuitAddress)
    {
        var page = OpenedPage();
        if (noCircuitAddress)
            NoCircuitAddress();
        _current = Operator(JobAuthorizationStores.GroupSid, "EXAMPLE\\asmith", OtherAccountSid);

        await Submit(page);

        var job = Assert.Single(_repository.GetActive());
        Assert.Equal("EXAMPLE\\asmith", job.SubmittedBy);
        Assert.Equal("EXAMPLE\\asmith", job.SubmittedByDisplay);
        Assert.Equal("Success", Text(Assert.Single(AuditRows()), "result"));
        AssertTheRowNames("asmith", noCircuitAddress ? AsmithAddress : "10.0.0.5");
    }

    // With no circuit address: a submission refused at its first ask carries the address of the account that ask read; one
    // that read no account says Unknown - never the page-opener's.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ARefusalAtTheFirstAsk_WithNoCircuitAddress_CarriesTheAddressOfTheAccountTheAskRead(bool readNoAccount)
    {
        var page = OpenedPage();
        NoCircuitAddress();
        if (readNoAccount)
        {
            _current = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.Name, "EXAMPLE\\asmith")], "Negotiate"));
        }
        else
        {
            _current = Operator(JobAuthorizationStores.GroupSid, "EXAMPLE\\asmith", OtherAccountSid);
            _stores.Allow(Search, OtherSid);
        }

        await Submit(page);

        Assert.Empty(_repository.GetActive());
        AssertTheRowNames(readNoAccount ? "Unknown" : "asmith", readNoAccount ? "Unknown" : AsmithAddress);
    }

    // The send's ask refuses because the circuit came to hold another account once the first ask had read asmith: the
    // refusal is recorded under asmith, with asmith's address, and nothing is queued.
    [Fact]
    public async Task ARefusalAtTheSend_AfterTheAccountChanged_IsRecordedUnderTheAccountThatClicked()
    {
        var page = OpenedPage();
        NoCircuitAddress();
        _current = Operator(JobAuthorizationStores.GroupSid, "EXAMPLE\\asmith", OtherAccountSid);
        Set(page, "AuthorizationService", new AfterTheFirstAsk(_stores.Policies(),
            () => _current = Operator(JobAuthorizationStores.GroupSid), firstAskPolicies: 0));

        await Submit(page);

        Assert.Empty(_repository.GetActive());
        var row = Assert.Single(AuditRows());
        Assert.Equal(WriteRefusal.AccountChangedStep, Text(row, "refusedAt"));
        AssertTheRowNames("asmith", AsmithAddress);
    }

    // A signed-in account whose name throws when read, and so the ask read no name: nothing escapes the handler, and its
    // row names no account rather than the page-opener. Of the very account the page was opened under, the job is queued
    // and owned by the name the page was opened with; of another account, no name of a checked account can own the job,
    // so nothing is queued and the submission is refused as a check that could not be made. Every policy is granted by a
    // stand-in that reads nothing of the principal, since the application's own handler reads the operator's name itself,
    // inside the ask.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AnAccountWhoseNameThrows_IsOwnedByThePagesNameOnlyWhenItIsThePagesAccount(bool thePagesAccount)
    {
        var page = OpenedPage();
        _current = new ClaimsPrincipal(new NameThrowingIdentity(
            [new Claim(ClaimTypes.PrimarySid, thePagesAccount ? RecheckBeforeWriteHarness.OperatorSid : OtherAccountSid),
                new Claim(ClaimTypes.GroupSid, JobAuthorizationStores.GroupSid)]));
        var granting = Substitute.For<Microsoft.AspNetCore.Authorization.IAuthorizationService>();
        granting.AuthorizeAsync(Arg.Any<ClaimsPrincipal>(), Arg.Any<object?>(), Arg.Any<string>())
            .Returns(Task.FromResult(Microsoft.AspNetCore.Authorization.AuthorizationResult.Success()));
        Set(page, "AuthorizationService", granting);

        await Submit(page);

        AssertTheRowNames("Unknown", "10.0.0.5");
        var row = Assert.Single(AuditRows());
        if (thePagesAccount)
        {
            var job = Assert.Single(_repository.GetActive());
            Assert.Equal("EXAMPLE\\jdoe", job.SubmittedBy);
            Assert.Equal("EXAMPLE\\jdoe", job.SubmittedByDisplay);
            Assert.True(Field<bool>(page, "emailJobSubmitted"));
            Assert.Equal("Success", Text(row, "result"));
        }
        else
        {
            Assert.Empty(_repository.GetActive());
            AssertRefused(page, AuthorizationRecheck.UnreadableNothingWritten, AuthorizationRecheck.UnreadableNothingWritten);
        }
    }

    private sealed class NameThrowingIdentity(IEnumerable<Claim> claims) : ClaimsIdentity(claims, "test")
    {
        public override string? Name => throw new InvalidOperationException("the account's name could not be looked up");
    }

    /// <summary>A progress channel whose activities throw when they are completed as a success; everything else is the real channel's.</summary>
    private sealed class CompletionThrowingProgress : IActivityProgress
    {
        private readonly ActivityProgressService _inner = new();

        public IActivityHandle Begin(string moduleId, string label, ActivitySize size) => new Handle(_inner.Begin(moduleId, label, size));

        public IReadOnlyList<ProgressActivity> Active => _inner.Active;

        public bool HasActive => _inner.HasActive;

        public void Cancel(string id) => _inner.Cancel(id);

        public void CancelAll() => _inner.CancelAll();

        public event Action? Changed
        {
            add => _inner.Changed += value;
            remove => _inner.Changed -= value;
        }

        private sealed class Handle(IActivityHandle inner) : IActivityHandle
        {
            public string Id => inner.Id;

            public CancellationToken CancellationToken => inner.CancellationToken;

            public void Report(int done, string? detail = null) => inner.Report(done, detail);

            public void Step(string detail) => inner.Step(detail);

            public void Complete(bool success, string? message = null)
            {
                if (success)
                    throw new InvalidOperationException("The progress frame could not be updated.");
                inner.Complete(success, message);
            }

            public void Dispose() => inner.Dispose();
        }
    }

    private const string OtherAccountSid = "S-1-5-21-1000-2000-3000-1999";

    private void AssertRefused(TracePage page, string shown, string recorded)
    {
        Assert.False(Field<bool>(page, "emailJobSubmitted"));
        Assert.False(Field<bool>(page, "detailActionBusy"));
        Assert.Contains(shown, RenderedText(page), StringComparison.Ordinal);

        var row = Assert.Single(AuditRows());
        Assert.Equal("MessageTrace_DetailEmailJob", Text(row, "action"));
        Assert.Equal("Failed", Text(row, "result"));
        Assert.Equal(recorded, Text(row, "error"));
        Assert.Equal("Authorization", Text(row, "refusedAt"));
        Assert.True(row.TryGetProperty("mutationAttempted", out var attempted) && attempted.ValueKind == JsonValueKind.False);
        Assert.Equal(Ticket, Text(row, "ticket"));
    }

    private static ClaimsPrincipal Operator(string groupSid, string name = "EXAMPLE\\jdoe", string sid = RecheckBeforeWriteHarness.OperatorSid) =>
        new(new ClaimsIdentity(
            [new Claim(ClaimTypes.Name, name), new Claim(ClaimTypes.PrimarySid, sid), new Claim(ClaimTypes.GroupSid, groupSid)], "test"));

    /// <summary>
    /// The page as it stands once opened by <paramref name="pageLoad"/> (the signed-in operator when not given), one found
    /// message selected and the trace tab shown; the circuit holds <see cref="_current"/> at every later read.
    /// </summary>
    private TracePage OpenedPage(ClaimsPrincipal? pageLoad = null)
    {
        var page = new TracePage();
        var authState = Substitute.For<AuthenticationStateProvider>();
        authState.GetAuthenticationStateAsync().Returns(_ => Task.FromResult(new AuthenticationState(_current)));
        Set(page, "AuthStateProvider", authState);
        Set(page, "AuthorizationService", _stores.Policies());
        Set(page, "Revocation", _revocation);
        Set(page, "BulkJobs", _queue);
        Set(page, "SectionAccess", _stores.Sections);
        Set(page, "Audit", _audit);
        Set(page, "ClientInfo", _clientInfo);
        Set(page, "Progress", new ActivityProgressService());
        SetField(page, "operatorPrincipal", pageLoad ?? _current);
        SetField(page, "authChecked", true);
        SetField(page, "canTrace", true);
        SetField(page, "activeTab", "trace");
        SetField(page, "currentUser", "EXAMPLE\\jdoe");
        SetField(page, "operatorSid", RecheckBeforeWriteHarness.OperatorSid);
        SetField(page, "userEmail", "jdoe@contoso.test");
        var addresses = Substitute.For<OperatorEmailResolver>(Substitute.For<IOperatorDirectory>(), NullLogger<OperatorEmailResolver>.Instance);
        addresses.ResolveAsync(OtherAccountSid).Returns(Task.FromResult<string?>("asmith@contoso.test"));
        Set(page, "OperatorEmail", addresses);
        SetField(page, "clientIpAddress", "10.0.0.5");
        SetField(page, "ticketNumber", Ticket);
        SetField(page, "recipientInput", "jdoe@contoso.test");
        SetField(page, "recipientTouched", true);
        SetField(page, "response", new MessageTraceResponse
        {
            Results =
            [
                new MessageTraceResult
                {
                    Received = DateTime.UtcNow,
                    SenderAddress = "s@contoso.test",
                    RecipientAddress = "r@contoso.test",
                    Subject = "hi",
                    Status = "Delivered",
                    MessageId = "m1",
                    MessageTraceId = "m1-trace",
                    Backend = "ExchangeOnline",
                },
            ],
        });
        Field<HashSet<int>>(page, "selectedIndices")!.Add(0);
        return page;
    }

    private static Task Submit(TracePage page) =>
        Call(page, "EmailSelectedDetails").WaitAsync(TimeSpan.FromSeconds(60), TestContext.Current.CancellationToken);

    private List<JsonElement> AuditRows()
    {
        var folder = Path.Combine(_temp.Path, "ExchangeAdminWeb");
        if (!Directory.Exists(folder))
            return [];

        return Directory.GetFiles(folder, "exchangeadmin_*.jsonl")
            .Where(file => !Path.GetFileNameWithoutExtension(file).EndsWith("_trace", StringComparison.OrdinalIgnoreCase))
            .SelectMany(File.ReadAllLines)
            .Where(line => !string.IsNullOrWhiteSpace(line))
            .Select(line => JsonDocument.Parse(line).RootElement.Clone())
            .Where(row => row.TryGetProperty("eventType", out var type) && type.GetString() == "audit")
            .ToList();
    }

    private static string? Text(JsonElement row, string name) =>
        row.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

#pragma warning disable BL0006 // the page's render tree read back as text, the Comms10kOwnedJobsPageTests pattern
    private static string RenderedText(TracePage page)
    {
        using var builder = new RenderTreeBuilder();
        typeof(TracePage).GetMethod("BuildRenderTree", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(page, [builder]);
        // The check the renderer itself makes of a component's output: a tree left with an element open is refused.
        (typeof(RenderTreeBuilder).GetMethod("AssertTreeIsValid", BindingFlags.Instance | BindingFlags.NonPublic)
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
}
