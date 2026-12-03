using System.Collections;
using ExchangeAdminWeb.Authorization;
using ExchangeAdminWeb.Models;
using ExchangeAdminWeb.Services;
using NSubstitute;
using static ExchangeAdminWeb.Tests.MigrationStubExchange;

namespace ExchangeAdminWeb.Tests;

/// <summary>
/// Every audit row and administrator mail a Migration click writes names the account the click's first ask read and
/// carries that account's address: the circuit's own, or, when it has none, the address last seen for that account. A
/// later ask of the same click that refuses names the account that clicked, and a name read from the signed-in identity
/// after the ask is never relied on.
/// </summary>
/// <remarks>
/// The page's own handlers - a single and a bulk create, a mailbox action and a bulk mailbox action - over the real
/// service and <see cref="MigrationStubExchange"/>'s stand-in Exchange, and the audit file read back. No Exchange, no
/// directory.
/// </remarks>
public sealed class MigrationClickActorTests : IDisposable
{
    private const string Alice = "alice@contoso.test";
    private const string Bob = "bob@contoso.test";
    private const string Ticket = "INC0042";
    private const string Wave = "Wave-1";

    private const string SingleCreate = "CreateSingleMigrationBatch";
    private const string BulkCreate = "CreateMigrationBatch";
    private const string UserAction = "ExecuteUserAction";
    private const string BulkMailboxAction = "ExecuteBulkMailboxAction";
    private const string BatchAction = "ExecuteBatchAction";
    private const string Batch12 = "Wave_12";

    private readonly MigrationStubExchange _exchange = new();
    private readonly MigrationClickActor _actor = new();

    // Runs once a mailbox of a bulk action has been written, with that mailbox: where a test changes the account the
    // circuit holds between two of the run's asks.
    private Action<string>? _afterWriting;

    public MigrationClickActorTests() => _exchange.Protection = new Hashtable { ["*"] = "clear" };

    public void Dispose() => _exchange.Dispose();

    private static bool IsCreate(string click) => click is SingleCreate or BulkCreate;

    // The page opened under another account, with the click's inputs in place. A refused click is refused by the policy
    // its first ask reads.
    private RenderableMigration OpenedPage(MigrationService service, string click, bool allowed = true, bool noCircuitAddress = false)
    {
        var page = _exchange.Page(service, allowed ? null : IsCreate(click) ? "MigrationCreate" : "MigrationManage");
        Set(page, "Progress", new RecordingProgress());
        _actor.OpenedByAnotherAccount(page, noCircuitAddress);

        var eligible = (click == SingleCreate ? new[] { Alice } : [Alice, Bob])
            .Select(address => new MigrationEligibilityResult { EmailAddress = address, Status = MigrationStatus.Eligible }).ToList();
        if (click == SingleCreate)
        {
            Field("tabIndex").SetValue(page, 0);
            Field("singleResult").SetValue(page, eligible[0]);
            Field("singleTicketNumber").SetValue(page, Ticket);
            Field("singleMigrationDirection").SetValue(page, MigrationDirection.ToCloud);
            Field("singleBatchName").SetValue(page, Wave);
        }
        else if (click == BulkCreate)
        {
            Field("tabIndex").SetValue(page, 1);
            Field("bulkResult").SetValue(page, new MigrationBatchResult
            {
                BatchName = "wave",
                Success = true,
                TotalUsers = eligible.Count,
                EligibleUsers = eligible.Count,
                EligibilityResults = eligible,
            });
            Field("bulkTicketNumber").SetValue(page, Ticket);
            Field("migrationDirection").SetValue(page, MigrationDirection.ToCloud);
            Field("bulkBatchName").SetValue(page, Wave);
        }
        else if (click == BatchAction)
        {
            _exchange.Batches[Batch12] = Batch(Batch12);
        }
        else if (click == BulkMailboxAction)
        {
            Field("expandedBatch").SetValue(page, "Wave_12");
            Field("batchUsers").SetValue(page, new List<MigrationUserInfo>
            {
                new() { EmailAddress = Alice, Status = "Syncing" }, new() { EmailAddress = Bob, Status = "Syncing" },
            });
        }

        return page;
    }

    private Task Click(RenderableMigration page, MigrationService service, string click) => click switch
    {
        SingleCreate or BulkCreate => Call(page, click),
        UserAction => Call(page, UserAction,
            (Func<WriteAuthority, Task<PermissionResult>>)(authority => service.StopMigrationUserAsync(Alice, authority)),
            "StopMigrationUser", Alice, Ticket),
        BatchAction => Call(page, BatchAction,
            (Func<WriteAuthority, Task<PermissionResult>>)(authority => service.StopMigrationBatchAsync(Batch12, authority)),
            "StopMigrationBatch", Batch12, Ticket),
        _ => Call(page, BulkMailboxAction, new MigrationUserActionPlan([Alice, Bob], []),
            (Func<string, WriteAuthority, Task<PermissionResult>>)(async (email, authority) =>
            {
                var result = await service.StopMigrationUserAsync(email, authority);
                _afterWriting?.Invoke(email);
                return result;
            }),
            "StopMigrationUser", "Migration_PauseMailboxes", "Queued pause of", Ticket),
    };

    private static PermissionResult Shown(RenderableMigration page, string click) =>
        Assert.IsType<PermissionResult>(Field(click switch
        {
            SingleCreate => "singleCreateResult",
            BulkCreate => "createResult",
            _ => "batchActionResult",
        }).GetValue(page));

    private string[] Writes() =>
        _exchange.CallList().Where(call => call.StartsWith("New-MigrationBatch", StringComparison.Ordinal)
            || call.StartsWith("Stop-MigrationUser", StringComparison.Ordinal)
            || call.StartsWith("Stop-MigrationBatch", StringComparison.Ordinal)).ToArray();

    private int Mails() => _actor.Email.ReceivedCalls().Count(call => call.GetMethodInfo().Name == nameof(EmailService.SendAdminNotificationAsync));

    private void AssertEveryRecordNames(string? account, string address) =>
        ClickActorCases.AssertEveryRecordNames(_exchange.AuditEvents(), _actor.Email, account, address);

    // The page opened under one account and the click made under another, who is allowed: every row and mail names the
    // account that clicked.
    [Theory]
    [InlineData(SingleCreate)]
    [InlineData(BulkCreate)]
    [InlineData(UserAction)]
    [InlineData(BulkMailboxAction)]
    [InlineData(BatchAction)]
    public async Task AnAllowedClick_UnderAnotherAccount_IsRecordedAndMailedUnderTheAccountThatClicked(string click)
    {
        var service = _exchange.Service();
        var page = OpenedPage(service, click);

        await Click(page, service, click);

        Assert.True(Shown(page, click).Success, Shown(page, click).Message);
        Assert.NotEmpty(Writes());
        Assert.True(Mails() > 0, "the click mailed no one");
        AssertEveryRecordNames(ClickActorCases.Clicker, ClickActorCases.CircuitAddress);
    }

    // With no circuit address, each account has its own: the click's rows and mails, allowed or refused, carry the address
    // of the account that clicked, not the page-opener's.
    [Theory]
    [InlineData(SingleCreate, true)]
    [InlineData(SingleCreate, false)]
    [InlineData(BulkCreate, true)]
    [InlineData(BulkCreate, false)]
    [InlineData(UserAction, true)]
    [InlineData(UserAction, false)]
    [InlineData(BulkMailboxAction, true)]
    [InlineData(BulkMailboxAction, false)]
    [InlineData(BatchAction, true)]
    [InlineData(BatchAction, false)]
    public async Task AClickWithNoCircuitAddress_CarriesTheAddressOfTheAccountThatClicked(string click, bool allowed)
    {
        var service = _exchange.Service();
        var page = OpenedPage(service, click, allowed, noCircuitAddress: true);

        await Click(page, service, click);

        Assert.Equal(allowed, Shown(page, click).Success);
        Assert.Equal(allowed, Writes().Length > 0);
        AssertEveryRecordNames(ClickActorCases.Clicker, ClickActorCases.ClickerAddress);
    }

    // With no circuit address and no account read by the first ask: the refusal is recorded as Unknown, with no address -
    // never the page-opener's.
    [Theory]
    [InlineData(SingleCreate)]
    [InlineData(BulkCreate)]
    [InlineData(UserAction)]
    [InlineData(BulkMailboxAction)]
    public async Task AClickWhoseAskReadNoAccount_IsRecordedAsUnknown_WithNoAccountsAddress(string click)
    {
        var service = _exchange.Service();
        var page = OpenedPage(service, click, noCircuitAddress: true);
        _actor.SignInWithoutAnAccountSid();

        await Click(page, service, click);

        Assert.False(Shown(page, click).Success);
        Assert.Empty(Writes());
        AssertEveryRecordNames(null, "Unknown");
    }

    // The ask immediately before the write refuses because the circuit came to hold yet another account once the first
    // ask had read the clicker: the refusal is recorded under the account that clicked, with its address.
    [Theory]
    [InlineData(SingleCreate)]
    [InlineData(BulkCreate)]
    [InlineData(UserAction)]
    public async Task ARefusalAtTheAskBeforeTheWrite_AfterTheAccountChangedAgain_IsRecordedUnderTheAccountThatClicked(string click)
    {
        var service = _exchange.Service();
        var page = OpenedPage(service, click, noCircuitAddress: true);
        _exchange.WhileConnecting = _actor.SignInTheOtherAccount;

        await Click(page, service, click);

        Assert.Empty(Writes());
        var row = Assert.Single(_exchange.AuditEvents());
        RecheckBeforeWriteHarness.AssertRefusalRow(row, WriteRefusal.AccountChangedStep, foundAtRecheck: true);
        AssertEveryRecordNames(ClickActorCases.Clicker, ClickActorCases.ClickerAddress);
    }

    // A bulk mailbox action whose second mailbox's ask refuses - the circuit came to hold another account, or its
    // revocation mark was set, once the first mailbox was written: the first mailbox's row, the refusal's row and the run's mail all name the
    // account that clicked, with its address.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ABulkRunStoppedByALaterAsk_IsRecordedAndMailedUnderTheAccountThatClicked(bool revoked)
    {
        var service = _exchange.Service();
        var page = OpenedPage(service, BulkMailboxAction, noCircuitAddress: true);
        var revocation = new CircuitRevocation();
        Set(page, "Revocation", revocation);
        _afterWriting = email =>
        {
            if (email != Alice) return;
            if (revoked) revocation.TryRevoke(CircuitRevocationReason.MembershipChanged);
            else _actor.SignInTheOtherAccount();
        };

        await Click(page, service, BulkMailboxAction);

        Assert.Equal([$"Stop-MigrationUser {Alice}"], Writes());
        var rows = _exchange.AuditEvents();
        Assert.Equal(2, rows.Count);
        Assert.Equal("StopMigrationUser_Denied", RecheckBeforeWriteHarness.Text(rows[1], "action"));
        if (!revoked)
            RecheckBeforeWriteHarness.AssertRefusalRow(rows[1], WriteRefusal.AccountChangedStep, foundAtRecheck: true);
        Assert.Equal(1, Mails());
        AssertEveryRecordNames(ClickActorCases.Clicker, ClickActorCases.ClickerAddress);
    }

    // A signed-in account whose name throws when read: the click completes as it would have, nothing escapes the handler,
    // and its rows and mails name no account rather than the page-opener.
    [Theory]
    [InlineData(SingleCreate)]
    [InlineData(BulkCreate)]
    [InlineData(UserAction)]
    [InlineData(BulkMailboxAction)]
    public async Task AnAccountWhoseNameThrows_ClicksAsItWouldHave_AndNamesNoAccount(string click)
    {
        var service = _exchange.Service();
        var page = OpenedPage(service, click);
        _actor.SignInWithANameThatThrows();

        await Click(page, service, click);

        Assert.True(Shown(page, click).Success, Shown(page, click).Message);
        Assert.NotEmpty(Writes());
        AssertEveryRecordNames(null, ClickActorCases.CircuitAddress);
    }

    // Opened under one account with no circuit address, a mailbox action completed under another: a ticket refusal made
    // afterwards, before any check, names the account that clicked, at that account's own address.
    [Fact]
    public async Task ATicketRefusalAfterAClickUnderAnotherAccount_NamesTheClicker_AtTheClickersAddress()
    {
        var service = _exchange.Service();
        var page = OpenedPage(service, UserAction, noCircuitAddress: true);
        await Click(page, service, UserAction);
        Assert.True(Shown(page, UserAction).Success, Shown(page, UserAction).Message);
        var before = _exchange.AuditEvents().Count;

        await Call(page, UserAction,
            (Func<WriteAuthority, Task<PermissionResult>>)(authority => service.StopMigrationUserAsync(Bob, authority)),
            "StopMigrationUser", Bob, "");

        Assert.False(Shown(page, UserAction).Success);
        var later = _exchange.AuditEvents().Skip(before).ToList();
        Assert.NotEmpty(later);
        foreach (var row in later)
        {
            Assert.Equal(ClickActorCases.RowUser(ClickActorCases.Clicker), RecheckBeforeWriteHarness.Text(row, "user"));
            Assert.Equal(ClickActorCases.ClickerAddress, RecheckBeforeWriteHarness.Text(row, "ip"));
        }
    }
}
