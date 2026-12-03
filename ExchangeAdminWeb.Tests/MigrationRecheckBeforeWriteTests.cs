using System.Security.Claims;
using ExchangeAdminWeb.Authorization;
using ExchangeAdminWeb.Models;
using ExchangeAdminWeb.Services;
using Microsoft.AspNetCore.Authorization;
using NSubstitute;
using static ExchangeAdminWeb.Tests.MigrationStubExchange;

namespace ExchangeAdminWeb.Tests;

/// <summary>
/// The Constitution's rule for Migration's writes: the operator's permission is asked again immediately before each write
/// is sent - with the pooled connection held, by the service - and a refusal there sends nothing and is recorded as the
/// refusal it is. A run over several mailboxes or batches asks before each write and stops at a refusal: what was written
/// stands and is reported, the rest are not attempted.
/// </summary>
/// <remarks>
/// The page's own executors over the real service and <see cref="MigrationStubExchange"/>'s stand-in Exchange, an
/// authorization stand-in that grants a set number of asks, and the audit file read back. No Exchange, no directory.
/// </remarks>
public sealed class MigrationRecheckBeforeWriteTests : IDisposable
{
    private const string Alice = "alice@contoso.test";
    private const string Bob = "bob@contoso.test";
    private const string Carol = "carol@contoso.test";
    private const string Ticket = "INC0042";
    private const string Unreadable = "The groups allowed for MigrationManage could not be read.";

    private readonly MigrationStubExchange _exchange = new();
    private readonly RecordingEmail _email;
    private readonly CircuitRevocation _revocation = new();
    private int _asks;
    private int _granted = int.MaxValue;
    private bool _unreadable;

    public MigrationRecheckBeforeWriteTests() => _email = _exchange.Email();

    public void Dispose() => _exchange.Dispose();

    // Grants the first _granted asks of the permission; every later one is refused, or cannot be read.
    private RenderableMigration Page(MigrationService service)
    {
        var page = _exchange.Page(service);
        MigrationClickActor.GiveTheCircuitNoAddress(page);
        var authorization = Substitute.For<IAuthorizationService>();
        authorization.AuthorizeAsync(Arg.Any<ClaimsPrincipal>(), Arg.Any<object?>(), Arg.Any<string>())
            .Returns(_ => Task.FromResult(Interlocked.Increment(ref _asks) <= _granted
                ? AuthorizationResult.Success()
                : _unreadable
                    ? AuthorizationResult.Failed(AuthorizationFailure.Failed([new AuthorizationStoreUnreadable(Substitute.For<IAuthorizationHandler>(), Unreadable)]))
                    : AuthorizationResult.Failed()));
        Set(page, "AuthorizationService", authorization);
        Set(page, "Revocation", _revocation);
        Set(page, "Email", _email);
        Set(page, "Progress", new RecordingProgress());
        return page;
    }

    private static PermissionResult Shown(RenderableMigration page) =>
        Assert.IsAssignableFrom<PermissionResult>(Field("batchActionResult").GetValue(page));

    // What the administrator sees: the result on the rendered page, its render tree one the renderer accepts.
    private static void AssertRendered(RenderableMigration page, string expected)
    {
        Field("tabIndex").SetValue(page, 2);
        Assert.Contains(expected, page.RenderText(checkTheTree: true), StringComparison.Ordinal);
    }

    private string[] Sent(string command) =>
        _exchange.CallList().Where(call => call.StartsWith(command + " ", StringComparison.Ordinal)).ToArray();

    private static string Error(System.Text.Json.JsonElement row) => row.GetProperty("error").GetString()!;

    private static string Action(System.Text.Json.JsonElement row) => row.GetProperty("action").GetString()!;

    private Task Pause(RenderableMigration page, MigrationService service) =>
        Call(page, "ExecuteUserAction", (Func<WriteAuthority, Task<PermissionResult>>)(authority => service.StopMigrationUserAsync(Alice, authority)),
            "StopMigrationUser", Alice, Ticket);

    private static string Denied(string described) => $"Not authorized to {described}; nothing was done.";

    // ---- a mailbox's action ------------------------------------------------------------------------------------------

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AMailboxAction_WhosePermissionGoesAfterThePagesAsk_SendsNothing_AndIsRecordedAsTheRefusal(bool unreadable)
    {
        _granted = 1; // the page's ask; the service's, with the connection held, is the second
        _unreadable = unreadable;
        var service = _exchange.Service();
        var page = Page(service);

        await Pause(page, service);

        Assert.Empty(Sent("Stop-MigrationUser"));
        Assert.Equal(2, _asks);
        var expected = unreadable ? AuthorizationRecheck.UnreadableNothingWritten : Denied($"StopMigrationUser on {Alice}");
        Assert.Equal((false, expected), (Shown(page).Success, Shown(page).Message));
        var row = Assert.Single(_exchange.AuditEvents());
        Assert.Equal("StopMigrationUser_Denied", Action(row));
        Assert.Equal(unreadable ? AuthorizationRecheck.UnreadableNothingWritten : "MigrationManage authorization denied", Error(row));
        RecheckBeforeWriteHarness.AssertRefusalRow(row, WriteRefusal.AuthorizationStep, foundAtRecheck: true);
        Assert.Empty(_email.Mails);
        AssertRendered(page, expected);
    }

    // The circuit's revocation mark, set while the principal and the policy still pass: a page wired to another
    // CircuitRevocation than the one its asks read would send the write.
    [Fact]
    public async Task AMailboxAction_WhoseCircuitIsMarkedRevokedWhileItsConnectionIsTaken_SendsNothing()
    {
        _exchange.WhileConnecting = () => _revocation.TryRevoke(CircuitRevocationReason.MembershipChanged);
        var service = _exchange.Service();
        var page = Page(service);

        await Pause(page, service);

        Assert.Empty(Sent("Stop-MigrationUser"));
        var expected = Denied($"StopMigrationUser on {Alice}");
        Assert.Equal((false, expected), (Shown(page).Success, Shown(page).Message));
        var row = Assert.Single(_exchange.AuditEvents());
        Assert.Equal("StopMigrationUser_Denied", Action(row));
        RecheckBeforeWriteHarness.AssertRefusalRow(row, WriteRefusal.AuthorizationStep, foundAtRecheck: true);
        Assert.Empty(_email.Mails);
        AssertRendered(page, expected);
    }

    [Fact]
    public async Task AMailboxAction_WhosePermissionHolds_IsSent_AsBefore()
    {
        var service = _exchange.Service();
        var page = Page(service);

        await Pause(page, service);

        Assert.Equal([$"Stop-MigrationUser {Alice}"], Sent("Stop-MigrationUser"));
        Assert.Equal(2, _asks);
        Assert.True(Shown(page).Success);
        var row = Assert.Single(_exchange.AuditEvents());
        Assert.Equal("StopMigrationUser", Action(row));
        Assert.Equal("Success", row.GetProperty("result").GetString());
        Assert.Single(_email.Mails);
    }

    // ---- a bulk mailbox action ---------------------------------------------------------------------------------------

    private async Task PauseAll(RenderableMigration page, MigrationService service, params string[] mailboxes)
    {
        Field("expandedBatch").SetValue(page, "Wave_12");
        Field("batchUsers").SetValue(page, mailboxes.Select(address => new MigrationUserInfo { EmailAddress = address, Status = "Syncing" }).ToList());
        await Call(page, "ExecuteBulkMailboxAction", new MigrationUserActionPlan([.. mailboxes], []),
            (Func<string, WriteAuthority, Task<PermissionResult>>)((email, authority) => service.StopMigrationUserAsync(email, authority)),
            "StopMigrationUser", "Migration_PauseMailboxes", "Queued pause of", Ticket);
    }

    private static Dictionary<string, string> Outcomes(RenderableMigration page) =>
        Assert.IsType<Dictionary<string, string>>(Field("actionOutcomes").GetValue(page));

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ARun_WhosePermissionGoesBetweenTwoWrites_KeepsTheFirst_SendsNoMore_AndSaysSo(bool unreadable)
    {
        _granted = 2; // the run's ask and the first mailbox's
        _unreadable = unreadable;
        var service = _exchange.Service();
        var page = Page(service);

        Field("currentUser").SetValue(page, "CONTOSO\\opened-the-page");

        await PauseAll(page, service, Alice, Bob, Carol);

        Assert.Equal([$"Stop-MigrationUser {Alice}"], Sent("Stop-MigrationUser"));
        Assert.Equal(3, _asks);
        var why = unreadable ? "Authorization could not be re-checked" : "MigrationManage authorization denied";
        var expected = $"Stopped part-way: your permission to manage migrations could no longer be confirmed ({why}). Queued pause of 1, 2 not attempted of 3 mailboxes.";
        Assert.Equal((false, expected), (Shown(page).Success, Shown(page).Message));
        Assert.Equal("Queued", Outcomes(page)[Alice]);
        // Bob's row speaks of Bob's own write, never of the selection, and does not say nothing was done.
        Assert.Equal(unreadable ? $"Authorization could not be re-checked, so StopMigrationUser on {Bob} was not sent."
            : $"Not authorized to StopMigrationUser on {Bob}; it was not sent.", Outcomes(page)[Bob]);
        Assert.Equal(MigrationService.NotAttemptedAfterRefusal, Outcomes(page)[Carol]);

        var rows = _exchange.AuditEvents();
        Assert.Equal(2, rows.Count);
        Assert.Equal(("StopMigrationUser", Alice, "Success"), (Action(rows[0]), rows[0].GetProperty("target").GetString(), rows[0].GetProperty("result").GetString()));
        Assert.Equal(("StopMigrationUser_Denied", Bob), (Action(rows[1]), rows[1].GetProperty("target").GetString()));
        RecheckBeforeWriteHarness.AssertRefusalRow(rows[1], WriteRefusal.AuthorizationStep, foundAtRecheck: true);

        var mail = Assert.Single(_email.Mails);
        Assert.False(mail.Success);
        Assert.Equal(["Succeeded=1 mailbox(es)", "Not attempted=2 mailbox(es)"], mail.Rows);
        Assert.StartsWith(expected, mail.Error, StringComparison.Ordinal);
        // The account the run's ask read, not the name the page read when it opened (the record keeps the account's name).
        Assert.Equal(["operator", "operator"], rows.Select(row => row.GetProperty("user").GetString()));
        // Nothing more is read on the authority of an operator whose permission refused: the mailbox list is not reloaded.
        Assert.DoesNotContain(_exchange.CallList(), call => call.StartsWith("Get-MigrationUser", StringComparison.Ordinal));
        AssertRendered(page, expected);
    }

    [Fact]
    public async Task ARun_RefusedAtItsFirstWrite_SendsNothing_AndIsTheRefusal()
    {
        _granted = 1;
        var service = _exchange.Service();
        var page = Page(service);

        await PauseAll(page, service, Alice, Bob);

        Assert.Empty(Sent("Stop-MigrationUser"));
        var expected = Denied("StopMigrationUser on 2 mailbox(es)");
        Assert.Equal((false, expected), (Shown(page).Success, Shown(page).Message));
        Assert.Equal(MigrationService.NotAttemptedAfterRefusal, Outcomes(page)[Bob]);
        var row = Assert.Single(_exchange.AuditEvents());
        Assert.Equal(("StopMigrationUser_Denied", Alice), (Action(row), row.GetProperty("target").GetString()));
        RecheckBeforeWriteHarness.AssertRefusalRow(row, WriteRefusal.AuthorizationStep, foundAtRecheck: true);
        Assert.Empty(_email.Mails);
        AssertRendered(page, expected);
    }

    // The page loaded under another account and the run refused at its first ask: the refusal row names the account the
    // ask read, not the page-load account.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ARun_RefusedAtItsFirstAsk_IsRecordedUnderTheAccountTheAskRead(bool unreadable)
    {
        _granted = 0;
        _unreadable = unreadable;
        var service = _exchange.Service();
        var page = Page(service);
        Field("currentUser").SetValue(page, "CONTOSO\\opened-the-page");

        await PauseAll(page, service, Alice, Bob);

        Assert.Empty(Sent("Stop-MigrationUser"));
        var row = Assert.Single(_exchange.AuditEvents());
        Assert.Equal("operator", row.GetProperty("user").GetString());
    }

    [Fact]
    public async Task ARun_WhosePermissionHolds_SendsEveryWrite_AsBefore()
    {
        var service = _exchange.Service();
        var page = Page(service);

        await PauseAll(page, service, Alice, Bob);

        Assert.Equal([$"Stop-MigrationUser {Alice}", $"Stop-MigrationUser {Bob}"], Sent("Stop-MigrationUser"));
        Assert.Equal(3, _asks);
        Assert.Equal((true, "Queued pause of 2 of 2 mailboxes."), (Shown(page).Success, Shown(page).Message));
        Assert.Equal(2, _exchange.AuditEvents().Count);
        Assert.True(Assert.Single(_email.Mails).Success);
        Assert.Contains(_exchange.CallList(), call => call.StartsWith("Get-MigrationUser", StringComparison.Ordinal)); // the pane is refreshed
    }

    // ---- a bulk batch action -----------------------------------------------------------------------------------------

    private const string Wave12 = "Wave_12";
    private const string Wave13 = "Wave_13";
    private const string Wave14 = "Wave_14";

    private static Task StopAll(RenderableMigration page, MigrationService service, params string[] batches)
    {
        Field("migrationBatches").SetValue(page, batches.Select(name => new MigrationBatchInfo { BatchName = name, Status = "Syncing" }).ToList());
        return Call(page, "ExecuteBulkBatchAction", (IReadOnlyList<string>)batches, (IReadOnlyList<MigrationBatchSkip>)[],
            (Func<string, WriteAuthority, Task<PermissionResult>>)((name, authority) => service.StopMigrationBatchAsync(name, authority)),
            "StopMigrationBatch", "Migration_StopSelected", "Queued stop of", Ticket);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ABatchRun_WhosePermissionGoesBetweenTwoWrites_KeepsTheFirst_SendsNoMore_AndSaysSo(bool unreadable)
    {
        _granted = 2; // the run's ask and the first batch's
        _unreadable = unreadable;
        var service = _exchange.Service();
        var page = Page(service);
        Field("currentUser").SetValue(page, "CONTOSO\\opened-the-page");

        await StopAll(page, service, Wave12, Wave13, Wave14);

        Assert.Equal([$"Stop-MigrationBatch {Wave12}"], Sent("Stop-MigrationBatch"));
        Assert.Equal(3, _asks);
        var why = unreadable ? "Authorization could not be re-checked" : "MigrationManage authorization denied";
        var expected = $"Stopped part-way: your permission to manage migrations could no longer be confirmed ({why}). Queued stop of 1, 2 not attempted of 3 batches.";
        Assert.Equal((false, expected), (Shown(page).Success, Shown(page).Message));
        Assert.Equal("Queued", Outcomes(page)[Wave12]);
        Assert.Equal(unreadable ? $"Authorization could not be re-checked, so StopMigrationBatch on {Wave13} was not sent."
            : $"Not authorized to StopMigrationBatch on {Wave13}; it was not sent.", Outcomes(page)[Wave13]);
        Assert.Equal(MigrationService.NotAttemptedAfterRefusal, Outcomes(page)[Wave14]);

        var rows = _exchange.AuditEvents();
        Assert.Equal(2, rows.Count);
        Assert.Equal(("StopMigrationBatch", Wave12, "Success"), (Action(rows[0]), rows[0].GetProperty("target").GetString(), rows[0].GetProperty("result").GetString()));
        Assert.Equal(("StopMigrationBatch_Denied", Wave13), (Action(rows[1]), rows[1].GetProperty("target").GetString()));
        Assert.Equal(unreadable ? AuthorizationRecheck.UnreadableAfterAWrite : "MigrationManage authorization denied", Error(rows[1]));
        RecheckBeforeWriteHarness.AssertRefusalRow(rows[1], WriteRefusal.AuthorizationStep, foundAtRecheck: true);
        Assert.Equal(["operator", "operator"], rows.Select(row => row.GetProperty("user").GetString()));

        var mail = Assert.Single(_email.Mails);
        Assert.False(mail.Success);
        Assert.Equal(["Succeeded=1 batch(es)", "Not attempted=2 batch(es)"], mail.Rows);
        Assert.StartsWith(expected, mail.Error, StringComparison.Ordinal);
        // Nothing more is read on the authority of an operator whose permission refused: the batch list is not reloaded.
        Assert.DoesNotContain(_exchange.CallList(), call => call.StartsWith("Get-MigrationBatch", StringComparison.Ordinal));
        AssertRendered(page, expected);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ABatchRun_RefusedAtItsFirstWrite_SendsNothing_AndIsTheRefusal(bool unreadable)
    {
        _granted = 1; // the run's ask; the first batch's write is refused
        _unreadable = unreadable;
        var service = _exchange.Service();
        var page = Page(service);

        await StopAll(page, service, Wave12, Wave13);

        Assert.Empty(Sent("Stop-MigrationBatch"));
        var expected = unreadable ? AuthorizationRecheck.UnreadableNothingWritten : Denied("StopMigrationBatch on 2 batch(es)");
        Assert.Equal((false, expected), (Shown(page).Success, Shown(page).Message));
        Assert.Equal(MigrationService.NotAttemptedAfterRefusal, Outcomes(page)[Wave13]);
        var row = Assert.Single(_exchange.AuditEvents());
        Assert.Equal(("StopMigrationBatch_Denied", Wave12), (Action(row), row.GetProperty("target").GetString()));
        RecheckBeforeWriteHarness.AssertRefusalRow(row, WriteRefusal.AuthorizationStep, foundAtRecheck: true);
        Assert.Empty(_email.Mails);
        AssertRendered(page, expected);
    }

    [Fact]
    public async Task ABatchRun_WhoseCircuitIsMarkedRevokedWhileItsConnectionIsTaken_SendsNothing()
    {
        _exchange.WhileConnecting = () => _revocation.TryRevoke(CircuitRevocationReason.MembershipChanged);
        var service = _exchange.Service();
        var page = Page(service);

        await StopAll(page, service, Wave12, Wave13);

        Assert.Empty(Sent("Stop-MigrationBatch"));
        var expected = Denied("StopMigrationBatch on 2 batch(es)");
        Assert.Equal((false, expected), (Shown(page).Success, Shown(page).Message));
        var row = Assert.Single(_exchange.AuditEvents());
        Assert.Equal("StopMigrationBatch_Denied", Action(row));
        RecheckBeforeWriteHarness.AssertRefusalRow(row, WriteRefusal.AuthorizationStep, foundAtRecheck: true);
        Assert.Empty(_email.Mails);
        AssertRendered(page, expected);
    }

    [Fact]
    public async Task ABatchRun_WhosePermissionHolds_SendsEveryWrite_AsBefore()
    {
        var service = _exchange.Service();
        var page = Page(service);

        await StopAll(page, service, Wave12, Wave13);

        Assert.Equal([$"Stop-MigrationBatch {Wave12}", $"Stop-MigrationBatch {Wave13}"], Sent("Stop-MigrationBatch"));
        Assert.Equal(3, _asks);
        Assert.Equal((true, "Queued stop of 2 of 2 batches."), (Shown(page).Success, Shown(page).Message));
        Assert.Equal(2, _exchange.AuditEvents().Count);
        Assert.True(Assert.Single(_email.Mails).Success);
        Assert.Contains(_exchange.CallList(), call => call.StartsWith("Get-MigrationBatch", StringComparison.Ordinal)); // the list is refreshed
    }

    // A schedule whose time passes while it waits - for its ask, its connection, a retry: the time is read again
    // immediately before the command, and a past one is not sent, since Exchange takes it as "complete now".
    [Fact]
    public async Task ASchedule_WhoseTimePassesBeforeItIsSent_SendsNothing_AndSaysTheTimePassed()
    {
        var when = DateTime.UtcNow.AddMinutes(5);
        var service = _exchange.Service();
        var reads = 0;
        service.UtcNow = () => Interlocked.Increment(ref reads) == 1 ? when.AddMinutes(-5) : when.AddMinutes(1); // the first read is the page-time check
        _exchange.Batches[Wave12] = Batch(Wave12);
        var page = Page(service);
        Field("migrationBatches").SetValue(page, new List<MigrationBatchInfo> { new() { BatchName = Wave12, Status = "Syncing" } });

        await Call(page, "ExecuteBulkBatchAction", (IReadOnlyList<string>)[Wave12], (IReadOnlyList<MigrationBatchSkip>)[],
            (Func<string, WriteAuthority, Task<PermissionResult>>)((name, authority) => service.ScheduleMigrationBatchCompletionAsync(name, when, authority)),
            "ScheduleMigrationBatchCompletion", "Migration_ScheduleSelected", "Scheduled completion for", Ticket);

        Assert.Empty(Sent("Set-MigrationBatch"));
        Assert.Equal(2, _asks); // the run's ask and the batch's: the time is read after it
        Assert.Null(((System.Management.Automation.PSObject)_exchange.Batches[Wave12]!).Properties["CompleteAfter"].Value);
        Assert.Equal(MigrationService.ScheduleTimePassedBeforeSent, Outcomes(page)[Wave12]);
        AssertRendered(page, MigrationService.ScheduleTimePassedBeforeSent);
        Assert.Equal((false, "Scheduled completion for 0, 1 not attempted of 1 batches."), (Shown(page).Success, Shown(page).Message));
        var row = Assert.Single(_exchange.AuditEvents());
        Assert.Equal((false, MigrationService.ScheduleTimeStep), (row.GetProperty("mutationAttempted").GetBoolean(), row.GetProperty("refusedAt").GetString()));
    }

    // A run stopped by a refusal after a write that landed: the batch's stored reports, stale now, are discarded - with no
    // read made, so nothing is read on the stopped operator's authority.
    [Fact]
    public async Task ARun_StoppedAfterAWriteThatLanded_DiscardsTheBatchsStoredReports()
    {
        _granted = 2; // the run's ask and Alice's; Bob's is refused
        var store = new MigrationReportStore(_exchange.Environment);
        store.Write("Wave_12", Alice, "the report from before the pause", DateTime.UtcNow);
        var service = _exchange.Service();
        var page = Page(service);

        await PauseAll(page, service, Alice, Bob);

        Assert.Equal([$"Stop-MigrationUser {Alice}"], Sent("Stop-MigrationUser"));
        Assert.Null(store.TryRead("Wave_12", Alice, DateTime.UtcNow));
        Assert.DoesNotContain(_exchange.CallList(), call => call.StartsWith("Get-MigrationUser", StringComparison.Ordinal));
    }

    // A single approval stopped part-way: what it wrote stands, so the batch's stored reports go, as for one that succeeded.
    [Fact]
    public async Task AnApproval_StoppedPartWay_DiscardsTheBatchsStoredReports()
    {
        _exchange.Batches[Alice] = Batch(Alice);
        _granted = 3; // the page's ask and the first two writes'
        var store = new MigrationReportStore(_exchange.Environment);
        store.Write("Wave_12", Alice, "the report from before the approval", DateTime.UtcNow);
        var service = _exchange.Service();
        var page = Page(service);
        Field("expandedBatch").SetValue(page, "Wave_12");

        await Approve(page, service);

        Assert.Equal(ApprovalWrites(Alice).Take(2), Writes());
        Assert.Null(store.TryRead("Wave_12", Alice, DateTime.UtcNow));
    }

    // A run stopped by a refusal after a write whose answer was lost: that write is "not confirmed" - on its row, in the
    // banner's counts, the activity, the record (Undetermined) and the mail - never counted refused.
    [Fact]
    public async Task ARun_StoppedAfterAWriteWhoseAnswerWasLost_CountsItNotConfirmed()
    {
        _granted = 2; // the run's ask and Alice's; Bob's is refused
        _exchange.Failures[$"Stop-MigrationUser {Alice}"] = new TimeoutException("The operation has timed out.");
        var service = _exchange.Service();
        var page = Page(service);
        var progress = new RecordingProgress();
        Set(page, "Progress", progress);

        await PauseAll(page, service, Alice, Bob, Carol);

        Assert.Equal([$"Stop-MigrationUser {Alice}"], Sent("Stop-MigrationUser"));
        var expected = "Stopped part-way: your permission to manage migrations could no longer be confirmed (MigrationManage authorization denied). "
            + "Queued pause of 0, 1 not confirmed, 2 not attempted of 3 mailboxes.";
        Assert.Equal((false, expected), (Shown(page).Success, Shown(page).Message));
        Assert.StartsWith("Not confirmed: " + ExchangeServiceBase.AnswerNotReceived, Outcomes(page)[Alice], StringComparison.Ordinal);
        Assert.Equal((false, expected), Assert.Single(progress.Handles).Outcome);
        var rows = _exchange.AuditEvents();
        Assert.Equal(("StopMigrationUser", Alice, "Undetermined"), (Action(rows[0]), rows[0].GetProperty("target").GetString(), rows[0].GetProperty("result").GetString()));
        var mail = Assert.Single(_email.Mails);
        Assert.Equal(["Succeeded=0 mailbox(es)", "Not confirmed=1 mailbox(es)", "Not attempted=2 mailbox(es)"], mail.Rows);
        AssertRendered(page, expected);
    }

    // ---- an approval: up to seven writes in one pooled run, each asked ------------------------------------------------

    private static string[] ApprovalWrites(string address) =>
    [
        $"Set-MigrationUser -ApproveSkippedItems {address}",
        $"Set-MigrationUser -CompleteAfter {address}",
        $"Set-MigrationBatch -ApproveSkippedItems {address}",
        $"Set-MigrationBatch -CompleteAfter {address}",
        $"Set-MoveRequest -SkippedItemApprovalTime {address}",
        $"Resume-MoveRequest {address}",
        $"Complete-MigrationBatch {address}",
    ];

    private string[] Writes() =>
        _exchange.CallList().Where(call => !call.StartsWith("Get-", StringComparison.Ordinal)).ToArray();

    private Task Approve(RenderableMigration page, MigrationService service) =>
        Call(page, "ExecuteUserAction", (Func<WriteAuthority, Task<PermissionResult>>)(authority => service.ApproveMigrationUserAsync(Alice, authority)),
            "ApproveMigrationUser", Alice, Ticket);

    private static string ApprovalStopped(string address, bool unreadable, int applied) =>
        $"The approval of {address} stopped part-way: your permission to manage migrations could no longer be confirmed "
        + $"({(unreadable ? "Authorization could not be re-checked" : "MigrationManage authorization denied")}). "
        + $"Already applied: {string.Join(", ", ApprovalSteps.Take(applied))}. Not attempted: {string.Join(", ", ApprovalSteps.Skip(applied))}.";

    private static readonly string[] ApprovalSteps =
    [
        "Set-MigrationUser -ApproveSkippedItems", "Set-MigrationUser -CompleteAfter", "Set-MigrationBatch -ApproveSkippedItems",
        "Set-MigrationBatch -CompleteAfter", "Set-MoveRequest -SkippedItemApprovalTime", "Resume-MoveRequest", "Complete-MigrationBatch",
    ];

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AnApproval_WhosePermissionGoesAfterItsReads_SendsNothing_AndIsRecordedAsTheRefusal(bool unreadable)
    {
        _exchange.Batches[Alice] = Batch(Alice);
        _granted = 1; // the page's ask; the first write's, after the reads, is the second
        _unreadable = unreadable;
        var service = _exchange.Service();
        var page = Page(service);

        await Approve(page, service);

        Assert.Empty(Writes());
        Assert.Equal(2, _asks);
        var expected = unreadable ? AuthorizationRecheck.UnreadableNothingWritten : Denied($"ApproveMigrationUser on {Alice}");
        Assert.Equal((false, expected), (Shown(page).Success, Shown(page).Message));
        var row = Assert.Single(_exchange.AuditEvents());
        Assert.Equal("ApproveMigrationUser_Denied", Action(row));
        RecheckBeforeWriteHarness.AssertRefusalRow(row, WriteRefusal.AuthorizationStep, foundAtRecheck: true);
        Assert.Empty(_email.Mails);
        AssertRendered(page, expected);
    }

    // Withdrawn between two of the approval's writes: the two made stand and are named, the rest are not sent, and the
    // row and the mail say both - never the refusal's "Nothing was written".
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AnApproval_WhosePermissionGoesBetweenTwoOfItsWrites_KeepsTheFirst_SendsNoMore_AndSaysWhich(bool unreadable)
    {
        _exchange.Batches[Alice] = Batch(Alice);
        _granted = 3; // the page's ask and the first two writes'
        _unreadable = unreadable;
        var service = _exchange.Service();
        var page = Page(service);

        await Approve(page, service);

        Assert.Equal(ApprovalWrites(Alice).Take(2), Writes());
        Assert.Equal(4, _asks);
        var expected = ApprovalStopped(Alice, unreadable, applied: 2);
        Assert.Equal((false, expected), (Shown(page).Success, Shown(page).Message));
        var row = Assert.Single(_exchange.AuditEvents());
        Assert.Equal(("ApproveMigrationUser", "Failed", expected), (Action(row), row.GetProperty("result").GetString(), Error(row)));
        var mail = Assert.Single(_email.Mails);
        Assert.Equal((false, expected), (mail.Success, mail.Error));
        Assert.DoesNotContain(_exchange.CallList(), call => call.StartsWith("Get-MigrationUser", StringComparison.Ordinal)); // nothing more is read
        AssertRendered(page, expected);
    }

    [Fact]
    public async Task AnApproval_WhoseCircuitIsMarkedRevokedWhileItsConnectionIsTaken_SendsNothing()
    {
        _exchange.Batches[Alice] = Batch(Alice);
        _exchange.WhileConnecting = () => _revocation.TryRevoke(CircuitRevocationReason.MembershipChanged);
        var service = _exchange.Service();
        var page = Page(service);

        await Approve(page, service);

        Assert.Empty(Writes());
        var expected = Denied($"ApproveMigrationUser on {Alice}");
        Assert.Equal((false, expected), (Shown(page).Success, Shown(page).Message));
        RecheckBeforeWriteHarness.AssertRefusalRow(Assert.Single(_exchange.AuditEvents()), WriteRefusal.AuthorizationStep, foundAtRecheck: true);
        Assert.Empty(_email.Mails);
        AssertRendered(page, expected);
    }

    [Fact]
    public async Task AnApproval_WhosePermissionHolds_SendsEveryWrite_AsBefore()
    {
        _exchange.Batches[Alice] = Batch(Alice);
        var service = _exchange.Service();
        var page = Page(service);

        await Approve(page, service);

        Assert.Equal(ApprovalWrites(Alice), Writes());
        Assert.Equal(8, _asks); // the page's, and one before each of the seven writes
        Assert.True(Shown(page).Success, Shown(page).Message);
        Assert.Equal("ApproveMigrationUser", Action(Assert.Single(_exchange.AuditEvents())));
        Assert.True(Assert.Single(_email.Mails).Success);
    }

    // A selection's approval stopped inside its first mailbox: what that mailbox's approval wrote is reported and mailed,
    // the next mailbox is not attempted, and the run is not called a refusal that sent nothing.
    [Fact]
    public async Task ABulkApproval_StoppedInsideAMailbox_ReportsWhatItWrote_AndAttemptsNoMore()
    {
        _exchange.Batches[Alice] = Batch(Alice);
        _exchange.Batches[Bob] = Batch(Bob);
        _granted = 4; // the run's ask and Alice's first three writes'
        var service = _exchange.Service();
        var page = Page(service);
        Field("expandedBatch").SetValue(page, "Wave_12");
        Field("batchUsers").SetValue(page, new List<MigrationUserInfo>
        {
            new() { EmailAddress = Alice, Status = "NeedsApproval" }, new() { EmailAddress = Bob, Status = "NeedsApproval" },
        });

        await Call(page, "ExecuteBulkMailboxAction", new MigrationUserActionPlan([Alice, Bob], []),
            (Func<string, WriteAuthority, Task<PermissionResult>>)((email, authority) => service.ApproveMigrationUserAsync(email, authority)),
            "ApproveMigrationUser", "Migration_ApproveMailboxes", "Queued approval of", Ticket);

        Assert.Equal(ApprovalWrites(Alice).Take(3), Writes());
        var partWay = ApprovalStopped(Alice, unreadable: false, applied: 3);
        Assert.Equal(partWay, Outcomes(page)[Alice]);
        Assert.Equal(MigrationService.NotAttemptedAfterRefusal, Outcomes(page)[Bob]);
        var expected = "Stopped part-way: your permission to manage migrations could no longer be confirmed (MigrationManage authorization denied). "
            + "Queued approval of 0, 1 stopped part-way, 1 not attempted of 2 mailboxes.";
        Assert.Equal((false, expected), (Shown(page).Success, Shown(page).Message));
        var row = Assert.Single(_exchange.AuditEvents());
        Assert.Equal(("ApproveMigrationUser", Alice, partWay), (Action(row), row.GetProperty("target").GetString(), Error(row)));
        var mail = Assert.Single(_email.Mails);
        Assert.False(mail.Success);
        Assert.Contains(partWay, mail.Error, StringComparison.Ordinal);
        Assert.DoesNotContain(_exchange.CallList(), call => call.StartsWith($"Get-MigrationBatch {Bob}", StringComparison.Ordinal));
        AssertRendered(page, expected);
    }

    // The same rule for a single batch's action (reached by no control of the page today).
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ABatchAction_WhosePermissionGoesAfterThePagesAsk_SendsNothing_AndIsRecordedAsTheRefusal(bool unreadable)
    {
        _granted = 1;
        _unreadable = unreadable;
        var service = _exchange.Service();
        var page = Page(service);

        await Call(page, "ExecuteBatchAction", (Func<WriteAuthority, Task<PermissionResult>>)(authority => service.StopMigrationBatchAsync(Wave12, authority)),
            "StopMigrationBatch", Wave12, Ticket);

        Assert.Empty(Sent("Stop-MigrationBatch"));
        Assert.Equal(2, _asks);
        var expected = unreadable ? AuthorizationRecheck.UnreadableNothingWritten : Denied($"StopMigrationBatch on {Wave12}");
        Assert.Equal((false, expected), (Shown(page).Success, Shown(page).Message));
        var row = Assert.Single(_exchange.AuditEvents());
        Assert.Equal("StopMigrationBatch_Denied", Action(row));
        RecheckBeforeWriteHarness.AssertRefusalRow(row, WriteRefusal.AuthorizationStep, foundAtRecheck: true);
        Assert.Empty(_email.Mails);
    }
}
