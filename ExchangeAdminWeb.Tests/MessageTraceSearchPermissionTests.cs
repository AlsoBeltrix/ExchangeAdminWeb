using System.Reflection;
using System.Security.Claims;
using System.Text.Json;
using System.Text.RegularExpressions;
using ExchangeAdminWeb.Models;
using ExchangeAdminWeb.Services;
using ExchangeAdminWeb.Services.Jobs;
using ExchangeAdminWeb.Services.Storage;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.Logging.Abstractions;
using static ExchangeAdminWeb.Tests.MigrationStubExchange;
using static ExchangeAdminWeb.Tests.SubmittedValueHarness;
using ReportsPage = ExchangeAdminWeb.Components.Pages.MessageTraceReports;
using TracePage = ExchangeAdminWeb.Components.Pages.MessageTrace;

namespace ExchangeAdminWeb.Tests;

/// <summary>
/// Message Analysis is two permissions (docs/MessageTracePermissionSplit-Plan.md). The module's own opens the page and
/// analyses headers. Trace Search, held beside it, is what searches traces, reads a message's delivery detail, exports,
/// and opens Downloadable Reports. An operator holding the module's permission only is refused each of those - before
/// anything is read from Exchange, the vault, the job queue or the export folder - and so is an operator whose Trace
/// Search was taken away after the page opened, and every operator while section access cannot be read.
/// </summary>
/// <remarks>
/// Each page's compiled handler is run by reflection, signed in as the operator the test names, with the application's
/// own policies over real section-access and enablement stores answering its permission checks
/// (<see cref="JobAuthorizationStores.Policies"/>). The trace service is the real one over an Exchange Online pool that
/// cannot connect - each attempt is counted - and a stand-in vault whose every secret request times out by itself
/// (<see cref="CancellableVaultCredentials"/>), so a handler that got past its check is seen in the count and never
/// reaches Exchange or a vault. Drawn markup is read from the page's source: nothing here renders a page.
/// </remarks>
public sealed class MessageTraceSearchPermissionTests : IDisposable
{
    private const string Search = "MessageTraceSearch";
    private const string HeaderOnlySid = "S-1-5-21-100-200-300-4003";
    private const string OtherSid = "S-1-5-21-100-200-300-4002";
    private const string Ticket = "INC0001";
    private const string TraceDenied =
        "Authorization denied. Message trace search, delivery detail and exports require the Trace Search permission.";
    private const string ExportsDenied = "Authorization denied. The trace exports require the Trace Search permission.";
    private const string ExportsUnreadable = "Your permission to use the trace exports could not be checked, so nothing was read. Try again.";
    private const string Headers =
        "From: first.sender@contoso.test\r\nTo: rcpt@contoso.test\r\nSubject: Quarterly figures\r\n"
        + "Message-ID: <m1@contoso.test>\r\nDate: Tue, 27 Oct 2026 10:00:00 +0000\r\n";

    private static readonly TimeSpan Bound = TimeSpan.FromSeconds(60);
    private static readonly DateTime Submitted = new(2026, 7, 1, 9, 0, 0, DateTimeKind.Utc);

    // Both hold the module's own permission; only the first holds Trace Search.
    private static readonly ClaimsPrincipal Searcher = Operator(@"CONTOSO\searcher", JobAuthorizationStores.GroupSid);
    private static readonly ClaimsPrincipal HeaderOnly = Operator(@"CONTOSO\headers", HeaderOnlySid);

    private readonly JobAuthorizationStores _stores = new("MessageTrace", "MessageTrace", Search);
    private readonly CancellableVaultCredentials _credentials = new("MessageTrace") { TimesOut = true };
    private readonly MigrationStubExchange _exchange = new();
    private readonly RecordingProgress _progress = new();
    private readonly RecordingJs _browser = new();
    private readonly SettingsPageHarness.RecordingNavigation _navigation = new();
    private readonly TempDir _temp = new();
    private readonly RecordingPolicies _policies;
    private readonly BulkJobRepository _repository;
    private readonly BulkJobService _queue;
    private readonly MessageTraceExportStore _exportStore;
    private readonly ReadCountingListing _listing;
    private int _cloudConnects;

    public MessageTraceSearchPermissionTests()
    {
        _stores.Allow("MessageTrace", JobAuthorizationStores.GroupSid, HeaderOnlySid);
        _policies = new RecordingPolicies(_stores.Policies());

        var factory = new SqliteConnectionFactory(Path.Combine(_temp.Path, "exchangeadmin-jobs.db"));
        new JobStoreMigrator(factory).Migrate();
        _repository = new BulkJobRepository(factory);
        _queue = new BulkJobService(null!, _repository, new BulkJobProcessorRegistry([]), new StubJobAuthorization(),
            _credentials.Configuration, NullLogger<BulkJobService>.Instance);
        // A queued job stays queued: no runner is started for it.
        typeof(BulkJobService).GetField("_pumpRunning", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(_queue, true);
        _exportStore = new MessageTraceExportStore(_credentials.Configuration);
        _listing = new ReadCountingListing(_queue, _exportStore);
    }

    public void Dispose()
    {
        _exchange.Dispose();
        _credentials.Dispose();
        _stores.Dispose();
        _temp.Dispose();
    }

    // ---- the trace page's operations ----------------------------------------------------------------------------------

    public static TheoryData<string, string, string> RefusedOperations()
    {
        var data = new TheoryData<string, string, string>();
        foreach (var (handler, action) in new[]
        {
            ("RunTrace", "MessageTrace"),
            ("ToggleDetail", "MessageTrace_Detail"),
            ("ExportCsv", "MessageTrace_ExportCsv"),
            ("DownloadSelectedDetails", "MessageTrace_DetailDownload"),
            ("EmailSelectedDetails", "MessageTrace_DetailEmailJob"),
        })
        {
            foreach (var why in new[] { "module-permission-only", "search-removed-since-the-page-opened", "section-access-unreadable" })
                data.Add(handler, action, why);
        }

        return data;
    }

    [Theory]
    [MemberData(nameof(RefusedOperations))]
    public async Task ATraceOperation_IsRefusedBeforeItsWork_WithoutTraceSearch(string handler, string action, string why)
    {
        var page = await OpenTracePage(why == "module-permission-only" ? HeaderOnly : Searcher);
        Assert.Empty(_navigation.Navigations);
        if (why == "search-removed-since-the-page-opened")
            _stores.Allow(Search, OtherSid);
        else if (why == "section-access-unreadable")
            _stores.BreakStore(enablement: false);

        await Invoke(page, handler).WaitAsync(Bound, TestContext.Current.CancellationToken);

        // Nothing was read or handed over: no Exchange Online connection, no vault secret, no file, no job.
        Assert.Equal(0, Volatile.Read(ref _cloudConnects));
        Assert.Equal(0, _credentials.SecretRequests);
        Assert.Empty(_browser.FileNames);
        Assert.Empty(_repository.GetActive());
        Assert.False(Field<bool>(page, "emailJobSubmitted"));

        // The job submission asks through the shared re-check, which tells a permission that could not be read from a
        // denial: it says so, and queues nothing.
        var refused = handler == "EmailSelectedDetails" && why == "section-access-unreadable"
            ? AuthorizationRecheck.UnreadableNothingWritten
            : TraceDenied;
        Assert.Equal(refused, Shown(page, handler));
        var row = Assert.Single(_credentials.AuditRows());
        Assert.Equal(action, Text(row, "action"));
        Assert.Equal("Failed", Text(row, "result"));
        Assert.Equal(refused, Text(row, "error"));
        Assert.Equal("Authorization", Text(row, "refusedAt"));
        Assert.Equal(Ticket, Text(row, "ticket"));

        // And the page is not left busy.
        Assert.False(Field<bool>(page, "isLoading"));
        Assert.False(Field<bool>(page, "detailLoading"));
        Assert.False(Field<bool>(page, "detailActionBusy"));
    }

    [Theory]
    [InlineData("RunTrace")]
    [InlineData("ToggleDetail")]
    [InlineData("ExportCsv")]
    [InlineData("DownloadSelectedDetails")]
    [InlineData("EmailSelectedDetails")]
    public async Task ATraceOperation_RunsForAnOperatorHoldingTraceSearch(string handler)
    {
        var page = await OpenTracePage(Searcher);

        await Invoke(page, handler).WaitAsync(Bound, TestContext.Current.CancellationToken);

        Assert.NotEqual(TraceDenied, Shown(page, handler));
        Assert.DoesNotContain(_credentials.AuditRows(), row => Text(row, "refusedAt") is not null);
        switch (handler)
        {
            case "RunTrace":
            case "ToggleDetail":
                // The read went out: Exchange Online was asked for a connection, which this fixture never gives.
                Assert.True(Volatile.Read(ref _cloudConnects) > 0);
                break;
            case "ExportCsv":
            case "DownloadSelectedDetails":
                Assert.Single(_browser.FileNames);
                break;
            default:
                var job = Assert.Single(_repository.GetActive());
                var snapshot = JobAuthorizationSnapshot.FromJson(job.AuthSnapshotJson)!;
                Assert.Equal([JobAuthorizationStores.GroupSid], Assert.Single(snapshot.Granular!, entry => entry.Key == Search).Value);
                Assert.Null(_stores.Authorization.Check(job));
                break;
        }
    }

    // The gate added an await to a handler that had none, so a second click could now land inside it.
    [Fact]
    public async Task ASecondExportSubmitWhileTheFirstWaitsOnItsPermissionCheck_IsIgnored()
    {
        var page = await OpenTracePage(Searcher);
        _policies.Hold = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var first = Call(page, "EmailSelectedDetails");
        Assert.False(first.IsCompleted, "the first submit finished before a second click could land");
        var second = Call(page, "EmailSelectedDetails");
        Assert.True(second.IsCompleted, "a second click during a submit started a second submit");
        _policies.Hold.SetResult();
        await first.WaitAsync(Bound, TestContext.Current.CancellationToken);

        Assert.Single(_repository.GetActive());
    }

    // ---- what opens, and what is drawn -----------------------------------------------------------------------------------

    [Fact]
    public async Task TheModulesPermissionAlone_OpensThePage_WithoutTraceSearch()
    {
        var page = await OpenTracePage(HeaderOnly);

        Assert.Empty(_navigation.Navigations);
        Assert.True(Field<bool>(page, "authChecked"));
        Assert.False(Field<bool>(page, "canTrace"));
        Assert.Equal(["MessageTrace", Search], _policies.Asked);
    }

    // The half of the module the split must not take away: it works end to end and asks nothing of Trace Search.
    [Fact]
    public async Task TheModulesPermissionAlone_AnalysesHeaders_AndIsNotAskedForTraceSearch()
    {
        var page = await OpenTracePage(HeaderOnly);
        _policies.Asked.Clear();
        SetField(page, "headerText", Headers);

        await Call(page, "AnalyzePastedHeaders").WaitAsync(Bound, TestContext.Current.CancellationToken);

        Assert.NotNull(Field<HeaderAnalysisResult>(page, "headerAnalysis"));
        Assert.Null(Field<string>(page, "headerAnalysisError"));
        var row = Assert.Single(_credentials.AuditRows());
        Assert.Equal("MessageHeaderAnalysis", Text(row, "action"));
        Assert.Equal("Success", Text(row, "result"));
        Assert.Empty(_policies.Asked);
    }

    [Fact]
    public async Task TheModulesPermissionAlone_DoesNotOpenTheTraceTab()
    {
        var page = await OpenTracePage(HeaderOnly);

        Run(page, "ShowTraceTab");

        Assert.Equal("headers", Field<string>(page, "activeTab"));
    }

    // The second way into the trace tab: the hand-off from an analysis, which also fills the form and can run a search.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TheModulesPermissionAlone_DoesNotTakeAnAnalysisIntoTheTraceTab(bool runNow)
    {
        var page = await OpenTracePage(HeaderOnly);
        SetField(page, "headerText", Headers);
        await Call(page, "AnalyzePastedHeaders").WaitAsync(Bound, TestContext.Current.CancellationToken);
        Assert.NotNull(Field<HeaderAnalysisResult>(page, "headerAnalysis"));

        await Call(page, "UseHeaderTraceSuggestion", runNow).WaitAsync(Bound, TestContext.Current.CancellationToken);

        Assert.Equal("headers", Field<string>(page, "activeTab"));
        Assert.Equal("sender@contoso.test", Field<string>(page, "sender"));
        Assert.Equal(0, Volatile.Read(ref _cloudConnects));
        Assert.Equal("MessageHeaderAnalysis", Text(Assert.Single(_credentials.AuditRows()), "action"));
    }

    [Fact]
    public async Task TraceSearchBesideTheModulesPermission_OpensTheTraceTab_AndTheHandOffFromAnAnalysis()
    {
        var page = await OpenTracePage(Searcher);
        Assert.True(Field<bool>(page, "canTrace"));

        Run(page, "ShowTraceTab");
        Assert.Equal("trace", Field<string>(page, "activeTab"));

        Run(page, "ShowHeadersTab");
        SetField(page, "headerText", Headers);
        await Call(page, "AnalyzePastedHeaders").WaitAsync(Bound, TestContext.Current.CancellationToken);
        await Call(page, "UseHeaderTraceSuggestion", false).WaitAsync(Bound, TestContext.Current.CancellationToken);

        Assert.Equal("trace", Field<string>(page, "activeTab"));
        Assert.Equal("first.sender@contoso.test", Field<string>(page, "sender"));
    }

    [Theory]
    [InlineData(OtherSid)] // in no group either permission names
    [InlineData("S-1-5-21-100-200-300-4004")] // in a group Trace Search names, and none the module's permission does
    public async Task WithoutTheModulesPermission_ThePageDoesNotOpen_WhateverElseIsHeld(string groupSid)
    {
        _stores.Allow(Search, JobAuthorizationStores.GroupSid, "S-1-5-21-100-200-300-4004");

        var page = await OpenTracePage(Operator(@"CONTOSO\outsider", groupSid));

        Assert.Equal(["access-denied"], _navigation.Navigations);
        Assert.False(Field<bool>(page, "canTrace"));
        Assert.False(Field<bool>(page, "authChecked"));
    }

    [Fact]
    public void ThePage_AnswersBothItsRoutes_UnderTheModulesOwnPermission()
    {
        Assert.Equal(["/message-analysis", "/message-trace"],
            typeof(TracePage).GetCustomAttributes<RouteAttribute>().Select(route => route.Template).Order().ToArray());
        Assert.Equal("MessageTrace", Assert.Single(typeof(TracePage).GetCustomAttributes<AuthorizeAttribute>()).Policy);
    }

    // What is drawn is read from the page's markup: the one trace tab is the first thing inside a block that
    // opens only with canTrace.
    [Fact]
    public void TheTraceTab_IsDrawnOnlyWithTraceSearch()
    {
        var markup = TracePageMarkup();

        Assert.Single(Regex.Matches(markup, @"@onclick=""ShowTraceTab"""));
        Assert.Matches(
            new Regex(@"@if \(canTrace\)\s*\{\s*<li class=""nav-item"">\s*<button [^\r\n]*@onclick=""ShowTraceTab"""), markup);
    }

    [Fact]
    public void TheHandOffButtons_AreDrawnOnlyWithTraceSearch()
    {
        var markup = TracePageMarkup();

        Assert.Equal(2, Regex.Matches(markup, @"UseHeaderTraceSuggestion\(").Count);
        Assert.Matches(
            new Regex(@"@if \(headerAnalysis != null && canTrace\)\s*\{\s*<button [^\r\n]*UseHeaderTraceSuggestion\(false\)[^\r\n]*\s*<button [^\r\n]*UseHeaderTraceSuggestion\(true\)"),
            markup);
    }

    // The trace panel is the else of this condition, so without canTrace it is never the branch drawn, whatever
    // the active tab holds.
    [Fact]
    public void TheTracePanel_IsDrawnOnlyWithTraceSearch()
    {
        var markup = TracePageMarkup();

        Assert.Contains("@if (activeTab == \"headers\" || !canTrace)", markup, StringComparison.Ordinal);
        Assert.DoesNotContain("@if (activeTab == \"headers\")", markup, StringComparison.Ordinal);
    }

    private static string TracePageMarkup()
    {
        var page = RazorSyntax.CommentsBlanked(
            File.ReadAllText(Path.Combine(ProgressScan.RepoRoot(), "Components", "Pages", "MessageTrace.razor")));
        return page[..page.IndexOf("@code {", StringComparison.Ordinal)];
    }

    // ---- Downloadable Reports ----------------------------------------------------------------------------------------

    [Fact]
    public void DownloadableReports_IsAPageOfTraceSearch()
    {
        Assert.Equal(Search, Assert.Single(typeof(ReportsPage).GetCustomAttributes<AuthorizeAttribute>()).Policy);
    }

    [Fact]
    public async Task DownloadableReports_DoesNotOpen_ForTheModulesPermissionAlone()
    {
        SeedExportWithItsFile();
        var page = ReportsFor(HeaderOnly);

        await Call(page, "OnInitializedAsync").WaitAsync(Bound, TestContext.Current.CancellationToken);

        Assert.Equal(["access-denied"], _navigation.Navigations);
        Assert.Empty(Field<IReadOnlyList<MessageTraceExportListItem>>(page, "items")!);
    }

    [Fact]
    public async Task DownloadableReports_ListsAndServesExports_ForAnOperatorHoldingTraceSearch()
    {
        var jobId = SeedExportWithItsFile();
        var page = ReportsFor(Searcher);

        await Call(page, "OnInitializedAsync").WaitAsync(Bound, TestContext.Current.CancellationToken);
        await Call(page, "Download", jobId).WaitAsync(Bound, TestContext.Current.CancellationToken);

        Assert.Empty(_navigation.Navigations);
        Assert.Equal(jobId, Assert.Single(Field<IReadOnlyList<MessageTraceExportListItem>>(page, "items")!).JobId);
        Assert.Equal(1, _listing.Reads);
        Assert.Single(_browser.FileNames);
        Assert.Equal("Success", Text(Assert.Single(_credentials.AuditRows()), "result"));
    }

    [Theory]
    [InlineData("Download", "MessageTrace_ExportDownload", "module-permission-only")]
    [InlineData("Download", "MessageTrace_ExportDownload", "search-removed-since-the-page-opened")]
    [InlineData("Download", "MessageTrace_ExportDownload", "section-access-unreadable")]
    [InlineData("Refresh", "MessageTrace_ExportList", "module-permission-only")]
    [InlineData("Refresh", "MessageTrace_ExportList", "search-removed-since-the-page-opened")]
    [InlineData("Refresh", "MessageTrace_ExportList", "section-access-unreadable")]
    public async Task DownloadableReports_RefusesItsListAndItsDownloads_WithoutTraceSearch(string handler, string action, string why)
    {
        var jobId = SeedExportWithItsFile();
        ReportsPage page;
        if (why == "module-permission-only")
        {
            // The page never opens for this operator; the handler is reached directly.
            page = ReportsFor(HeaderOnly);
        }
        else
        {
            page = ReportsFor(Searcher);
            await Call(page, "OnInitializedAsync").WaitAsync(Bound, TestContext.Current.CancellationToken);
            Assert.Single(Field<IReadOnlyList<MessageTraceExportListItem>>(page, "items")!);
            if (why == "search-removed-since-the-page-opened")
                _stores.Allow(Search, OtherSid);
            else
                _stores.BreakStore(enablement: false);
        }

        await (handler == "Download" ? Call(page, "Download", jobId) : Call(page, "Refresh"))
            .WaitAsync(Bound, TestContext.Current.CancellationToken);

        Assert.Equal(0, _listing.Reads);
        Assert.Empty(_browser.FileNames);
        // A section access store that could not be read refuses as a check that could not be made, never as a denial.
        var refusal = why == "section-access-unreadable" ? ExportsUnreadable : ExportsDenied;
        Assert.Empty(Field<IReadOnlyList<MessageTraceExportListItem>>(page, "items")!);
        Assert.Equal(refusal, Field<string>(page, "error"));
        Assert.False(Field<bool>(page, "busy"));
        var row = Assert.Single(_credentials.AuditRows());
        Assert.Equal(action, Text(row, "action"));
        Assert.Equal("Failed", Text(row, "result"));
        Assert.Equal(refusal, Text(row, "error"));
        Assert.Equal("Authorization", Text(row, "refusedAt"));
    }

    // The store that could not be read is said as that on the rendered page, not as a denial, and the list is cleared -
    // without saying no exports have been produced, as the list was not read.
    [Theory]
    [InlineData("Download")]
    [InlineData("Refresh")]
    public async Task DownloadableReports_AStoreThatCannotBeRead_IsSaidAsThatOnTheRenderedPage(string handler)
    {
        var jobId = SeedExportWithItsFile();
        var page = ReportsFor(Searcher);
        await Call(page, "OnInitializedAsync").WaitAsync(Bound, TestContext.Current.CancellationToken);
        _stores.BreakStore(enablement: false);

        await (handler == "Download" ? Call(page, "Download", jobId) : Call(page, "Refresh"))
            .WaitAsync(Bound, TestContext.Current.CancellationToken);

        using var rendered = new RenderedPage(page, "message-analysis/reports");
        var text = rendered.Text();
        Assert.Contains(ExportsUnreadable, text, StringComparison.Ordinal);
        Assert.DoesNotContain("Authorization denied", text, StringComparison.Ordinal);
        Assert.DoesNotContain("No detail exports have been produced yet.", text, StringComparison.Ordinal);
        Assert.DoesNotContain("Jane Doe", text, StringComparison.Ordinal);
        Assert.Equal(ExportsUnreadable, Text(Assert.Single(_credentials.AuditRows()), "error"));
    }

    // A list read that found no export says so on the rendered page.
    [Fact]
    public async Task DownloadableReports_AListReadThatFindsNoExport_SaysNoneHaveBeenProduced()
    {
        var page = ReportsFor(Searcher);
        await Call(page, "OnInitializedAsync").WaitAsync(Bound, TestContext.Current.CancellationToken);

        using var rendered = new RenderedPage(page, "message-analysis/reports");
        Assert.Contains("No detail exports have been produced yet.", rendered.Text(), StringComparison.Ordinal);
    }

    // ---- Downloadable Reports: every row of a click names the account its check read ----------------------------------

    /// <summary>
    /// The reports page opened under <see cref="ClickActorCases.Opener"/> and now holding <paramref name="clicker"/>: the
    /// page's own account and address are the opener's, and the circuit's client info has, with
    /// <paramref name="noCircuitAddress"/>, no address of its own and each account the address last seen for it.
    /// </summary>
    private ReportsPage ReportsOpenedByAnotherAccount(ClaimsPrincipal clicker, bool noCircuitAddress)
    {
        var page = ReportsFor(clicker);
        var clientInfo = new ClientInfoService { IpAddress = ClickActorCases.CircuitAddress };
        ClickActorCases.OpenedByAnotherAccount(clientInfo, page, noCircuitAddress, () => { });
        Set(page, "ClientInfo", clientInfo);
        return page;
    }

    // The page opened under one account and the list or a download asked for under another: the row - an allowed
    // download, a denial, or a check whose store could not be read - names the account the check read, with the
    // circuit's address or, with none, that account's own.
    [Theory]
    [InlineData("Download", "allowed", false)]
    [InlineData("Download", "allowed", true)]
    [InlineData("Download", "denied", true)]
    [InlineData("Refresh", "denied", false)]
    [InlineData("Download", "unreadable", true)]
    [InlineData("Refresh", "unreadable", true)]
    public async Task DownloadableReports_RecordsAClickUnderTheAccountItsCheckRead(string handler, string ask, bool noCircuitAddress)
    {
        var jobId = SeedExportWithItsFile();
        var page = ReportsOpenedByAnotherAccount(
            Operator(ClickActorCases.Clicker, ask == "denied" ? HeaderOnlySid : JobAuthorizationStores.GroupSid), noCircuitAddress);
        if (ask == "unreadable")
            _stores.BreakStore(enablement: false);

        await (handler == "Download" ? Call(page, "Download", jobId) : Call(page, "Refresh"))
            .WaitAsync(Bound, TestContext.Current.CancellationToken);

        Assert.Equal(ask == "allowed" ? 1 : 0, _browser.FileNames.Count);
        var row = Assert.Single(_credentials.AuditRows());
        Assert.Equal(ask == "allowed" ? "Success" : "Failed", Text(row, "result"));
        Assert.Equal(ClickActorCases.RowUser(ClickActorCases.Clicker), Text(row, "user"));
        Assert.Equal(noCircuitAddress ? ClickActorCases.ClickerAddress : ClickActorCases.CircuitAddress, Text(row, "ip"));
    }

    // The account the check read has a name that throws when read: the row says Unknown, never the account that opened
    // the page, and the decision stands - an allowed download is still served, a denied one still refused. The policy is
    // answered by a stand-in that reads no name, so what is tested is the page's own reading of it.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task DownloadableReports_AClickWhoseAccountsNameThrows_NamesNoAccount_AndIsDecidedAsItWouldHaveBeen(bool holdsTraceSearch)
    {
        var jobId = SeedExportWithItsFile();
        var clicker = new ClaimsPrincipal(new NameThrowingIdentity(holdsTraceSearch ? JobAuthorizationStores.GroupSid : HeaderOnlySid));
        var page = ReportsOpenedByAnotherAccount(clicker, noCircuitAddress: true);
        var policy = NSubstitute.Substitute.For<IAuthorizationService>();
        NSubstitute.SubstituteExtensions.Returns(policy.AuthorizeAsync(NSubstitute.Arg.Any<ClaimsPrincipal>(), NSubstitute.Arg.Any<object?>(), Search),
            Task.FromResult(holdsTraceSearch ? AuthorizationResult.Success() : AuthorizationResult.Failed()));
        PageAuthorizationStandIn.SignIn(page, clicker, policy);

        await Call(page, "Download", jobId).WaitAsync(Bound, TestContext.Current.CancellationToken);

        Assert.Equal(holdsTraceSearch ? 1 : 0, _browser.FileNames.Count);
        Assert.Equal(holdsTraceSearch ? null : ExportsDenied, Field<string>(page, "error"));
        var row = Assert.Single(_credentials.AuditRows());
        Assert.Equal(holdsTraceSearch ? "Success" : "Failed", Text(row, "result"));
        Assert.Equal("Unknown", Text(row, "user"));
        Assert.Equal("Unknown", Text(row, "ip"));
    }

    // The check throws - the circuit's state cannot be read, the policy throws, or the real policy throws reading a name
    // that cannot be read: the list or the download is refused as a check that could not be made, nothing is read or
    // shown, the refusal is recorded, and nothing escapes the handler. A throw before any account was read is recorded
    // under Unknown, never the account that opened the page; one after, under the account read (Unknown when its name
    // throws).
    [Theory]
    [InlineData("Download", "the state")]
    [InlineData("Refresh", "the state")]
    [InlineData("Download", "the policy")]
    [InlineData("Refresh", "the policy")]
    [InlineData("Download", "the name")]
    public async Task DownloadableReports_ACheckThatThrows_Refuses_RecordsTheRefusal_AndNothingEscapes(string handler, string throws)
    {
        var jobId = SeedExportWithItsFile();
        var clicker = throws == "the name"
            ? new ClaimsPrincipal(new NameThrowingIdentity(JobAuthorizationStores.GroupSid))
            : Operator(ClickActorCases.Clicker, JobAuthorizationStores.GroupSid);

        // The page open with its export on screen, then another account at the click.
        var page = ReportsFor(Searcher);
        await Call(page, "OnInitializedAsync").WaitAsync(Bound, TestContext.Current.CancellationToken);
        Assert.Single(Field<IReadOnlyList<MessageTraceExportListItem>>(page, "items")!);
        var clientInfo = new ClientInfoService { IpAddress = ClickActorCases.CircuitAddress };
        ClickActorCases.OpenedByAnotherAccount(clientInfo, page, noCircuitAddress: true, () => { });
        Set(page, "ClientInfo", clientInfo);
        PageAuthorizationStandIn.SignIn(page, clicker, _policies);
        if (throws == "the state")
        {
            var state = NSubstitute.Substitute.For<Microsoft.AspNetCore.Components.Authorization.AuthenticationStateProvider>();
            NSubstitute.SubstituteExtensions.Returns(state.GetAuthenticationStateAsync(),
                Task.FromException<Microsoft.AspNetCore.Components.Authorization.AuthenticationState>(
                    new InvalidOperationException("the circuit's state could not be read")));
            Set(page, "AuthStateProvider", state);
        }
        else if (throws == "the policy")
        {
            var policy = NSubstitute.Substitute.For<IAuthorizationService>();
            NSubstitute.SubstituteExtensions.Returns(policy.AuthorizeAsync(NSubstitute.Arg.Any<ClaimsPrincipal>(), NSubstitute.Arg.Any<object?>(), Search),
                Task.FromException<AuthorizationResult>(new InvalidOperationException("the policy stand-in failed")));
            PageAuthorizationStandIn.SignIn(page, clicker, policy);
        }

        await (handler == "Download" ? Call(page, "Download", jobId) : Call(page, "Refresh"))
            .WaitAsync(Bound, TestContext.Current.CancellationToken);

        Assert.Equal(0, _listing.Reads);
        Assert.Empty(_browser.FileNames);
        Assert.Empty(Field<IReadOnlyList<MessageTraceExportListItem>>(page, "items")!);
        Assert.Equal(ExportsUnreadable, Field<string>(page, "error"));
        Assert.False(Field<bool>(page, "busy"));
        using (var rendered = new RenderedPage(page, "message-analysis/reports"))
        {
            var text = rendered.Text();
            Assert.DoesNotContain("Jane Doe", text, StringComparison.Ordinal);
            Assert.DoesNotContain("No detail exports have been produced yet.", text, StringComparison.Ordinal);
        }

        var row = Assert.Single(_credentials.AuditRows());
        Assert.Equal(handler == "Download" ? "MessageTrace_ExportDownload" : "MessageTrace_ExportList", Text(row, "action"));
        Assert.Equal("Failed", Text(row, "result"));
        Assert.Equal(ExportsUnreadable, Text(row, "error"));
        Assert.Equal("Authorization", Text(row, "refusedAt"));
        var (user, ip) = throws switch
        {
            "the state" => ("Unknown", "Unknown"),
            "the policy" => (ClickActorCases.RowUser(ClickActorCases.Clicker), ClickActorCases.ClickerAddress),
            _ => ("Unknown", "Unknown"),
        };
        Assert.Equal(user, Text(row, "user"));
        Assert.Equal(ip, Text(row, "ip"));
    }

    // A list read or a download whose check is still out when a later click of the page is refused is stale: when its
    // check then grants, the rendered table shows no export and no file is handed to the browser. A download read but
    // not handed over is recorded as one that did not succeed, saying why.
    [Theory]
    [InlineData("Refresh")]
    [InlineData("Download")]
    public async Task DownloadableReports_AClickWhoseCheckGrantsAfterALaterClickWasRefused_ShowsAndHandsOverNothing(string first)
    {
        var jobId = SeedExportWithItsFile();
        var page = ReportsFor(Searcher);
        var held = new TaskCompletionSource<AuthorizationResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var policy = NSubstitute.Substitute.For<IAuthorizationService>();
        NSubstitute.SubstituteExtensions.Returns(
            policy.AuthorizeAsync(NSubstitute.Arg.Any<ClaimsPrincipal>(), NSubstitute.Arg.Any<object?>(), Search),
            held.Task, Task.FromResult(AuthorizationResult.Failed()));
        PageAuthorizationStandIn.SignIn(page, Searcher, policy);

        var firstClick = first == "Download" ? Call(page, "Download", jobId) : Call(page, "Refresh");
        await Call(page, "Refresh").WaitAsync(Bound, TestContext.Current.CancellationToken);
        Assert.Equal(ExportsDenied, Field<string>(page, "error"));
        held.SetResult(AuthorizationResult.Success());
        await firstClick.WaitAsync(Bound, TestContext.Current.CancellationToken);

        Assert.Empty(Field<IReadOnlyList<MessageTraceExportListItem>>(page, "items")!);
        Assert.Empty(_browser.FileNames);
        Assert.Equal(ExportsDenied, Field<string>(page, "error"));
        using var rendered = new RenderedPage(page, "message-analysis/reports");
        var text = rendered.Text();
        Assert.DoesNotContain("Jane Doe", text, StringComparison.Ordinal);
        Assert.DoesNotContain("INC42", text, StringComparison.Ordinal);
        Assert.Contains(ExportsDenied, text, StringComparison.Ordinal);

        var rows = _credentials.AuditRows();
        Assert.DoesNotContain(rows, row => Text(row, "result") == "Success");
        Assert.Equal(first == "Download" ? 2 : 1, rows.Count);
        if (first == "Download")
        {
            var download = Assert.Single(rows, row => Text(row, "action") == "MessageTrace_ExportDownload");
            Assert.Equal("The export was not handed over: a later permission check on this page refused.", Text(download, "error"));
        }
    }

    // A refusal takes the list off the page and is shown before the account's name is read: whatever the name read does,
    // it cannot leave the earlier list on screen. The name read sees the list already gone and the refusal shown.
    [Theory]
    [InlineData("Refresh")]
    [InlineData("Download")]
    public async Task DownloadableReports_ARefusalClearsTheListBeforeTheAccountsNameIsRead(string handler)
    {
        var jobId = SeedExportWithItsFile();
        ReportsPage? page = null;
        var armed = false;
        (int Listed, string? Shown) atTheNameRead = (-1, null);
        var clicker = new ClaimsPrincipal(new ObservedNameIdentity(ClickActorCases.Clicker, () =>
        {
            // The first read of the name once the page is open is the click's.
            if (armed && page is not null && atTheNameRead.Listed < 0)
                atTheNameRead = (Field<IReadOnlyList<MessageTraceExportListItem>>(page, "items")!.Count, Field<string>(page, "error"));
        }));
        page = ReportsFor(clicker);
        var policy = NSubstitute.Substitute.For<IAuthorizationService>();
        NSubstitute.SubstituteExtensions.Returns(
            policy.AuthorizeAsync(NSubstitute.Arg.Any<ClaimsPrincipal>(), NSubstitute.Arg.Any<object?>(), Search),
            Task.FromResult(AuthorizationResult.Success()), Task.FromResult(AuthorizationResult.Success()),
            Task.FromResult(AuthorizationResult.Failed()));
        PageAuthorizationStandIn.SignIn(page, clicker, policy);
        await Call(page, "OnInitializedAsync").WaitAsync(Bound, TestContext.Current.CancellationToken);
        Assert.Single(Field<IReadOnlyList<MessageTraceExportListItem>>(page, "items")!);
        armed = true;

        await (handler == "Download" ? Call(page, "Download", jobId) : Call(page, "Refresh"))
            .WaitAsync(Bound, TestContext.Current.CancellationToken);

        Assert.Equal((0, ExportsDenied), atTheNameRead);
        Assert.Empty(_browser.FileNames);
    }

    /// <summary>A signed-in account named <paramref name="name"/>, which runs <paramref name="atRead"/> whenever its name is read.</summary>
    private sealed class ObservedNameIdentity(string name, Action atRead) : ClaimsIdentity(
        [new Claim(ClaimTypes.PrimarySid, ClickActorCases.ClickerSid)], "test")
    {
        public override string? Name
        {
            get
            {
                atRead();
                return name;
            }
        }
    }

    /// <summary>A signed-in account holding <paramref name="groupSid"/>, whose name throws when it is read.</summary>
    private sealed class NameThrowingIdentity(string groupSid) : ClaimsIdentity(
        [new Claim(ClaimTypes.PrimarySid, ClickActorCases.ClickerSid), new Claim(ClaimTypes.GroupSid, groupSid)], "test")
    {
        public override string? Name => throw new InvalidOperationException("the account's name could not be looked up");
    }

    // ---- the fixture --------------------------------------------------------------------------------------------------

    // The trace page opened afresh with its own check (MessageTrace) held, as a policy decision waiting for the directory
    // holds it: pasted headers, a filled trace form and one found message, so a handler that is not stopped analyses,
    // records or traces.
    private (TracePage Page, HeldPageVerdict Verdict, Task Opening, RenderedPage Rendered) OpenedWithTheCheckHeld()
    {
        var page = new TracePage();
        Set(page, "MsgTrace", new MessageTraceService(
            _exchange.Pool(connects: false, beforeConnect: () => Interlocked.Increment(ref _cloudConnects)), null!,
            NullLogger<MessageTraceService>.Instance, _credentials.Configuration, _credentials.Service, _credentials.Trace));
        Set(page, "HeaderAnalysis", new HeaderAnalysisService(NullLogger<HeaderAnalysisService>.Instance));
        Set(page, "Audit", _credentials.Audit);
        Set(page, "Progress", _progress);
        Set(page, "JS", _browser);
        Set(page, "ClientInfo", new ClientInfoService { IpAddress = "10.0.0.5" });
        Set(page, "BulkJobs", _queue);
        Set(page, "SectionAccess", _stores.Sections);
        // The renderer runs the page's address look-up after a render: a stand-in that finds no address, and reads no directory.
        Set(page, "OperatorEmail", NSubstitute.Substitute.For<OperatorEmailResolver>(
            NSubstitute.Substitute.For<IOperatorDirectory>(), NullLogger<OperatorEmailResolver>.Instance));
        var verdict = new HeldPageVerdict("MessageTrace");
        verdict.Inject(page, "message-analysis");
        SetField(page, "headerText", Headers);
        SetField(page, "sender", "sender@contoso.test");
        SetField(page, "ticketNumber", Ticket);
        return (page, verdict, HeldPageVerdict.Open(page), new RenderedPage(page, "message-analysis"));
    }

    // The analysis and the trace, invoked as their buttons invoke them: nothing is analysed or recorded, and Exchange is not asked.
    private async Task NothingIsDone(TracePage page)
    {
        await Call(page, "AnalyzePastedHeaders").WaitAsync(Bound, TestContext.Current.CancellationToken);
        await Call(page, "RunTrace").WaitAsync(Bound, TestContext.Current.CancellationToken);
        Assert.Null(Field<HeaderAnalysisResult>(page, "headerAnalysis"));
        Assert.Empty(_credentials.AuditRows());
        Assert.Equal(0, Volatile.Read(ref _cloudConnects));
    }

    [Fact]
    public async Task WhileThePagesCheckIsHeld_AndAfterItRefuses_NothingIsShownAnalysedRecordedOrTraced()
    {
        var (page, verdict, opening, rendered) = OpenedWithTheCheckHeld();
        using (rendered)
        {
            Assert.DoesNotContain("Header Analysis", rendered.Text(), StringComparison.Ordinal);
            await NothingIsDone(page);

            verdict.Release(granted: false);
            await opening.WaitAsync(Bound, TestContext.Current.CancellationToken);

            Assert.Equal(["access-denied"], verdict.Navigation.Visited);
            Assert.DoesNotContain("Header Analysis", rendered.Text(), StringComparison.Ordinal);
            await NothingIsDone(page);
        }
    }

    [Fact]
    public async Task WhenThePagesCheckIsGranted_TheAnalysisIsThereAndRuns()
    {
        var (page, verdict, opening, rendered) = OpenedWithTheCheckHeld();
        using (rendered)
        {
            verdict.Release(granted: true);
            await opening.WaitAsync(Bound, TestContext.Current.CancellationToken);

            Assert.Contains("Header Analysis", rendered.Text(), StringComparison.Ordinal);
            await Call(page, "AnalyzePastedHeaders").WaitAsync(Bound, TestContext.Current.CancellationToken);
            Assert.NotNull(Field<HeaderAnalysisResult>(page, "headerAnalysis"));
            Assert.Equal("MessageHeaderAnalysis", Text(Assert.Single(_credentials.AuditRows()), "action"));
        }
    }

    private static ClaimsPrincipal Operator(string name, string groupSid) => new(new ClaimsIdentity(
        [new Claim(ClaimTypes.Name, name), new Claim(ClaimTypes.PrimarySid, RecheckBeforeWriteHarness.OperatorSid), new Claim(ClaimTypes.GroupSid, groupSid)], "test"));

    /// <summary>The trace page as <paramref name="user"/> opens it, holding one found message, selected, and a filled form.</summary>
    private async Task<TracePage> OpenTracePage(ClaimsPrincipal user)
    {
        var page = new TracePage();
        PageAuthorizationStandIn.SignIn(page, user, _policies);
        Set(page, "MsgTrace", new MessageTraceService(
            _exchange.Pool(connects: false, beforeConnect: () => Interlocked.Increment(ref _cloudConnects)), null!,
            NullLogger<MessageTraceService>.Instance, _credentials.Configuration, _credentials.Service, _credentials.Trace));
        Set(page, "HeaderAnalysis", new HeaderAnalysisService(NullLogger<HeaderAnalysisService>.Instance));
        Set(page, "Audit", _credentials.Audit);
        Set(page, "Progress", _progress);
        Set(page, "JS", _browser);
        Set(page, "Navigation", _navigation);
        Set(page, "ClientInfo", new ClientInfoService { IpAddress = "10.0.0.5" });
        Set(page, "BulkJobs", _queue);
        Set(page, "SectionAccess", _stores.Sections);

        await Call(page, "OnInitializedAsync").WaitAsync(Bound, TestContext.Current.CancellationToken);

        SetField(page, "response", new MessageTraceResponse
        {
            Results =
            [
                new MessageTraceResult
                {
                    Received = DateTime.UtcNow,
                    SenderAddress = "sender@contoso.test",
                    RecipientAddress = "rcpt@contoso.test",
                    Subject = "Quarterly figures",
                    Status = "Delivered",
                    MessageId = "<m1@contoso.test>",
                    MessageTraceId = Guid.NewGuid().ToString(),
                    Backend = "ExchangeOnline",
                },
            ],
        });
        Field<HashSet<int>>(page, "selectedIndices")!.Add(0);
        SetField(page, "sender", "sender@contoso.test");
        SetField(page, "ticketNumber", Ticket);
        SetField(page, "recipientInput", "notify@contoso.test");
        SetField(page, "recipientTouched", true);
        return page;
    }

    private static Task Invoke(TracePage page, string handler) => handler == "ToggleDetail"
        ? Call(page, handler, 0, Field<MessageTraceResponse>(page, "response")!.Results[0])
        : Call(page, handler);

    /// <summary>What the page shows the operator for <paramref name="handler"/>'s outcome.</summary>
    private static string? Shown(TracePage page, string handler) => handler switch
    {
        "RunTrace" => Field<MessageTraceResponse>(page, "response")?.Error,
        "ToggleDetail" => Field<MessageTraceDetail>(page, "detail")?.Error,
        _ => Field<string>(page, "detailActionError"),
    };

    /// <summary>Runs a handler that returns nothing.</summary>
    private static void Run(TracePage page, string handler) =>
        typeof(TracePage).GetMethod(handler, BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(page, null);

    private ReportsPage ReportsFor(ClaimsPrincipal user)
    {
        var page = new ReportsPage();
        PageAuthorizationStandIn.SignIn(page, user, _policies);
        Set(page, "Exports", _listing);
        Set(page, "Audit", _credentials.Audit);
        Set(page, "Progress", _progress);
        Set(page, "JS", _browser);
        Set(page, "Navigation", _navigation);
        Set(page, "ClientInfo", new ClientInfoService { IpAddress = "10.0.0.5" });
        SetField(page, "ticketNumber", Ticket);
        return page;
    }

    /// <summary>A finished detail-export job and its file, so its row resolves as Available.</summary>
    private string SeedExportWithItsFile()
    {
        var id = Guid.NewGuid().ToString("N");
        _repository.Insert(new BulkJob
        {
            Id = id,
            ModuleId = MessageTraceDetailJobProcessor.ModuleName,
            JobType = MessageTraceDetailJobPayload.JobType,
            Status = BulkJobStatus.Completed,
            SubmittedBy = "jdoe",
            SubmittedByDisplay = "Jane Doe",
            SubmittedIp = "10.0.0.5",
            Ticket = "INC42",
            PayloadJson = JsonSerializer.Serialize(new MessageTraceDetailJobPayload
            {
                Messages =
                [
                    new MessageTraceResult
                    {
                        Received = Submitted,
                        SenderAddress = "s@contoso.test",
                        RecipientAddress = "r@contoso.test",
                        Subject = "quarterly report",
                        Status = "Delivered",
                        MessageId = "m1",
                        MessageTraceId = "m1-trace",
                        Backend = "ExchangeOnline",
                    },
                ],
                UserEmail = "user@contoso.test",
            }),
            SubmittedAtUtc = Submitted,
            TotalRows = 1,
            FinishedAtUtc = Submitted.AddMinutes(5),
        });
        Directory.CreateDirectory(_exportStore.DirectoryPath);
        File.WriteAllText(_exportStore.PathFor(id, Submitted), "Message 1 of 1\r\n");
        return id;
    }

    /// <summary>The page's listing, its file reads counted.</summary>
    private sealed class ReadCountingListing(BulkJobService jobs, MessageTraceExportStore store)
        : MessageTraceExportListing(jobs, store, NullLogger<MessageTraceExportListing>.Instance)
    {
        private int _reads;

        public int Reads => Volatile.Read(ref _reads);

        public override Task<byte[]> ReadFileAsync(string fullPath)
        {
            Interlocked.Increment(ref _reads);
            return base.ReadFileAsync(fullPath);
        }
    }

    /// <summary>The real policies, with every policy asked about recorded, and held while <see cref="Hold"/> is set.</summary>
    private sealed class RecordingPolicies(IAuthorizationService inner) : IAuthorizationService
    {
        public List<string> Asked { get; } = [];

        public TaskCompletionSource? Hold { get; set; }

        public Task<AuthorizationResult> AuthorizeAsync(ClaimsPrincipal user, object? resource, IEnumerable<IAuthorizationRequirement> requirements) =>
            inner.AuthorizeAsync(user, resource, requirements);

        public async Task<AuthorizationResult> AuthorizeAsync(ClaimsPrincipal user, object? resource, string policyName)
        {
            Asked.Add(policyName);
            if (Hold is { } hold)
                await hold.Task;
            return await inner.AuthorizeAsync(user, resource, policyName);
        }
    }
}
