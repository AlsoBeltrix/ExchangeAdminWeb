using System.Collections;
using System.Security.Claims;
using ExchangeAdminWeb.Authorization;
using ExchangeAdminWeb.Models;
using ExchangeAdminWeb.Services;
using Microsoft.AspNetCore.Authorization;
using NSubstitute;
using static ExchangeAdminWeb.Tests.MigrationStubExchange;

namespace ExchangeAdminWeb.Tests;

/// <summary>
/// The Constitution's rule for Migration's creates: a create is up to three writes in one pooled run - New-MigrationBatch,
/// then Start-MigrationBatch and Set-MigrationBatch -CompleteAfter when ticked - and the operator's permission is asked
/// again immediately before each, after the mailboxes' protection checks and the name check. A refusal before the first
/// sends nothing and is recorded as the refusal it is; one after it leaves the batch made, and the create is partial.
/// </summary>
/// <remarks>
/// The page's own create handlers over the real service and <see cref="MigrationStubExchange"/>'s stand-in Exchange, an
/// authorization stand-in that grants a set number of asks, a servicer entry in a store whose reads can be made to fail,
/// and the audit file read back. No Exchange, no directory.
/// </remarks>
public sealed class MigrationCreateRecheckBeforeWriteTests : IDisposable
{
    private const string Alice = "alice@contoso.test";
    private const string Bob = "bob@contoso.test";
    private const string Ticket = "INC0042";
    private const string Unreadable = "The groups allowed for MigrationCreate could not be read.";
    private const string Wave = "Wave-1";
    private const string SingleCreate = "CreateSingleMigrationBatch";
    private const string BulkCreate = "CreateMigrationBatch";
    private const string CreateDenied = "Not authorized to create a migration batch; nothing was done.";

    private readonly MigrationStubExchange _exchange = new();
    private readonly RecordingEmail _email;
    private readonly CircuitRevocation _revocation = new();
    private int _asks;
    private int _granted = int.MaxValue;
    private bool _unreadable;

    public MigrationCreateRecheckBeforeWriteTests()
    {
        _email = _exchange.Email();
        _exchange.Protection = new Hashtable { ["*"] = "clear" };
    }

    public void Dispose() => _exchange.Dispose();

    // Runs at each ask, with its number: where a test changes Exchange while the create waits for an answer.
    private Action<int>? _whileAsking;

    private int Asked(int ask)
    {
        _whileAsking?.Invoke(ask);
        return ask;
    }

    // The page with the mailboxes checked eligible, on the tab the handler belongs to, its options set. Its authorization
    // grants the first _granted asks; every later one is refused, or cannot be read.
    private RenderableMigration Page(MigrationService service, string handler, bool autoStart, bool autoComplete, params string[] mailboxes)
    {
        var page = _exchange.Page(service);
        MigrationClickActor.GiveTheCircuitNoAddress(page);
        var authorization = Substitute.For<IAuthorizationService>();
        authorization.AuthorizeAsync(Arg.Any<ClaimsPrincipal>(), Arg.Any<object?>(), Arg.Any<string>())
            .Returns(_ => Task.FromResult(Asked(Interlocked.Increment(ref _asks)) <= _granted
                ? AuthorizationResult.Success()
                : _unreadable
                    ? AuthorizationResult.Failed(AuthorizationFailure.Failed([new AuthorizationStoreUnreadable(Substitute.For<IAuthorizationHandler>(), Unreadable)]))
                    : AuthorizationResult.Failed()));
        Set(page, "AuthorizationService", authorization);
        Set(page, "Revocation", _revocation);
        Set(page, "Email", _email);
        Set(page, "Progress", new RecordingProgress());

        var eligible = mailboxes.Select(address => new MigrationEligibilityResult { EmailAddress = address, Status = MigrationStatus.Eligible }).ToList();
        if (handler == SingleCreate)
        {
            Field("tabIndex").SetValue(page, 0);
            Field("singleResult").SetValue(page, eligible[0]);
            Field("singleTicketNumber").SetValue(page, Ticket);
            Field("singleMigrationDirection").SetValue(page, MigrationDirection.ToCloud);
            Field("singleBatchName").SetValue(page, Wave);
            Field("singleAutoStart").SetValue(page, autoStart);
            Field("singleAutoComplete").SetValue(page, autoComplete);
        }
        else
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
            Field("bulkAutoStart").SetValue(page, autoStart);
            Field("bulkAutoComplete").SetValue(page, autoComplete);
        }

        return page;
    }

    private static PermissionResult Created(RenderableMigration page, string handler) =>
        Assert.IsType<PermissionResult>(Field(handler == SingleCreate ? "singleCreateResult" : "createResult").GetValue(page));

    // The single create takes the one checked mailbox; the bulk create all of them, in one New-MigrationBatch.
    private static string[] Mailboxes(string handler) => handler == SingleCreate ? [Alice] : [Alice, Bob];

    private string[] CreateWrites() =>
        _exchange.CallList().Where(call => call.StartsWith("New-", StringComparison.Ordinal)
            || call.StartsWith("Start-", StringComparison.Ordinal) || call.StartsWith("Set-", StringComparison.Ordinal)).ToArray();

    private static string Error(System.Text.Json.JsonElement row) => row.GetProperty("error").GetString()!;

    private static string Action(System.Text.Json.JsonElement row) => row.GetProperty("action").GetString()!;

    // What the administrator sees on the create's own tab, its render tree one the renderer accepts.
    private static void AssertRendered(RenderableMigration page, string expected) =>
        Assert.Contains(expected, page.RenderText(checkTheTree: true), StringComparison.Ordinal);

    private void AssertRefusalRow(string error, string refusedAt)
    {
        var row = Assert.Single(_exchange.AuditEvents());
        Assert.Equal(("CreateMigrationBatch_ToCloud_Denied", error), (Action(row), Error(row)));
        RecheckBeforeWriteHarness.AssertRefusalRow(row, refusedAt, foundAtRecheck: true);
    }

    // Withdrawn once the page has asked and the mailboxes' protection checks and the name check have run: the ask before
    // New-MigrationBatch refuses, nothing is sent, the refusal is the _Denied row, and nothing is mailed.
    [Theory]
    [InlineData(SingleCreate, false)]
    [InlineData(SingleCreate, true)]
    [InlineData(BulkCreate, false)]
    [InlineData(BulkCreate, true)]
    public async Task ACreate_WhosePermissionGoesAfterTheChecks_SendsNothing_AndIsRecordedAsTheRefusal(string handler, bool unreadable)
    {
        _granted = 1; // the page's ask; the one before New-MigrationBatch is the second
        _unreadable = unreadable;
        var page = Page(_exchange.Service(), handler, autoStart: true, autoComplete: false, Mailboxes(handler));

        await Call(page, handler);

        Assert.Empty(CreateWrites());
        Assert.Contains($"Get-MigrationBatch {Wave}", _exchange.CallList()); // the name check ran before the ask
        Assert.Equal(2, _asks);
        var expected = unreadable ? AuthorizationRecheck.UnreadableNothingWritten : CreateDenied;
        Assert.Equal((false, expected), (Created(page, handler).Success, Created(page, handler).Message));
        AssertRefusalRow(unreadable ? AuthorizationRecheck.UnreadableNothingWritten : "MigrationCreate authorization denied", WriteRefusal.AuthorizationStep);
        Assert.Empty(_email.Mails);
        AssertRendered(page, expected);
    }

    // A create of an excluded and an allowed mailbox refused at its ask: nothing is sent, and the exclusion the partition
    // had already decided is kept - on the result shown and as its own row beside the refusal's.
    [Fact]
    public async Task ACreateRefusedBeforeItIsSent_KeepsTheExclusionsAlreadyFound()
    {
        _exchange.Protection = new Hashtable { [Alice] = "protected", ["*"] = "clear" };
        _granted = 1; // the page's ask; the one before New-MigrationBatch is refused
        var page = Page(_exchange.Service(), BulkCreate, autoStart: false, autoComplete: false, Alice, Bob);

        await Call(page, BulkCreate);

        Assert.Empty(CreateWrites());
        var shown = Created(page, BulkCreate);
        var entry = $"{Alice} - {MigrationService.ProtectedMailboxRefusal}";
        Assert.Equal((false, CreateDenied), (shown.Success, shown.Message));
        Assert.Equal([entry], shown.ExcludedTargets);
        var rows = _exchange.AuditEvents();
        Assert.Equal(2, rows.Count);
        Assert.Equal("CreateMigrationBatch_ToCloud_Denied", Action(rows[0]));
        Assert.Equal(("CreateMigrationBatch_ToCloud_ProtectedExclusion", entry), (Action(rows[1]), rows[1].GetProperty("target").GetString()));
        Assert.Empty(_email.Mails);
        AssertRendered(page, CreateDenied);
    }

    // The circuit's revocation mark, set while the create's connection is taken and the principal and policy still pass: a
    // page wired to another CircuitRevocation than the one its asks read would send the write.
    [Theory]
    [InlineData(SingleCreate)]
    [InlineData(BulkCreate)]
    public async Task ACreate_WhoseCircuitIsMarkedRevokedWhileItsConnectionIsTaken_SendsNothing(string handler)
    {
        _exchange.WhileConnecting = () => _revocation.TryRevoke(CircuitRevocationReason.MembershipChanged);
        var page = Page(_exchange.Service(), handler, autoStart: true, autoComplete: false, Mailboxes(handler));

        await Call(page, handler);

        Assert.Empty(CreateWrites());
        Assert.Equal((false, CreateDenied), (Created(page, handler).Success, Created(page, handler).Message));
        AssertRefusalRow("MigrationCreate authorization denied", WriteRefusal.AuthorizationStep);
        Assert.Empty(_email.Mails);
        AssertRendered(page, CreateDenied);
    }

    // The circuit marked revoked while the create's payload is prepared - its time of attempt read: everything the create
    // needs is prepared before its ask, so the ask sees the mark and nothing is sent.
    [Theory]
    [InlineData(SingleCreate)]
    [InlineData(BulkCreate)]
    public async Task ACreate_WhoseCircuitIsMarkedRevokedWhileItsPayloadIsPrepared_SendsNothing(string handler)
    {
        var service = _exchange.Service();
        service.UtcNow = () =>
        {
            _revocation.TryRevoke(CircuitRevocationReason.MembershipChanged);
            return DateTime.UtcNow;
        };
        var page = Page(service, handler, autoStart: true, autoComplete: false, Mailboxes(handler));

        await Call(page, handler);

        Assert.Empty(CreateWrites());
        Assert.Equal((false, CreateDenied), (Created(page, handler).Success, Created(page, handler).Message));
        AssertRefusalRow("MigrationCreate authorization denied", WriteRefusal.AuthorizationStep);
        AssertRendered(page, CreateDenied);
    }

    // Withdrawn between New-MigrationBatch and Start-MigrationBatch: the batch exists, so the create is the partial one it
    // is - named, created, not started, auto-complete not set - recorded and mailed as that, never "Nothing was written".
    [Theory]
    [InlineData(SingleCreate, false)]
    [InlineData(SingleCreate, true)]
    [InlineData(BulkCreate, false)]
    [InlineData(BulkCreate, true)]
    public async Task ACreate_WhosePermissionGoesBetweenTheCreateAndTheStart_KeepsTheBatch_AndIsPartial(string handler, bool unreadable)
    {
        _granted = 2; // the page's ask and New-MigrationBatch's
        _unreadable = unreadable;
        var mailboxes = Mailboxes(handler);
        var page = Page(_exchange.Service(), handler, autoStart: true, autoComplete: true, mailboxes);

        await Call(page, handler);

        Assert.Equal(["New-MigrationBatch"], CreateWrites());
        Assert.Equal(3, _asks);
        var why = unreadable ? "Authorization could not be re-checked" : "MigrationCreate authorization denied";
        var expected = $"Partial: migration batch '{Wave}' was created with {mailboxes.Length} mailbox(es) but NOT started: "
            + $"your permission to create migration batches could no longer be confirmed ({why}), so it was not sent. The batch exists and has not started. "
            + "Auto-complete was not set, so it will not complete by itself. Start it from Migration Status with Resume, or delete it there. Do not create it again.";
        Assert.Equal((false, expected), (Created(page, handler).Success, Created(page, handler).Message));
        var row = Assert.Single(_exchange.AuditEvents());
        Assert.Equal(("CreateMigrationBatch_ToCloud", "Failed", expected), (Action(row), row.GetProperty("result").GetString(), Error(row)));
        Assert.Equal(("Partial", "created", "requested, NOT applied", "requested, NOT applied"),
            (row.GetProperty("outcome").GetString(), row.GetProperty("batchCreated").GetString(),
                row.GetProperty("autoStartOutcome").GetString(), row.GetProperty("autoCompleteOutcome").GetString()));
        var mail = Assert.Single(_email.Mails);
        Assert.Equal(("CreateMigrationBatch_ToCloud_PARTIAL", false, expected), (mail.Action, mail.Success, mail.Error));
        AssertRendered(page, expected);
    }

    // Withdrawn between Start-MigrationBatch and Set-MigrationBatch -CompleteAfter: created and told to start, auto-complete
    // not set - partial.
    [Fact]
    public async Task ACreate_WhosePermissionGoesBeforeTheAutoComplete_IsPartial_StartedButNotSetToComplete()
    {
        _granted = 3; // the page's ask, New-MigrationBatch's and Start-MigrationBatch's
        var page = Page(_exchange.Service(), SingleCreate, autoStart: true, autoComplete: true, Alice);

        await Call(page, SingleCreate);

        Assert.Equal(["New-MigrationBatch", $"Start-MigrationBatch {_exchange.BatchGuidOf(Wave)}"], CreateWrites());
        var expected = $"Partial: migration batch '{Wave}' was created with 1 mailbox(es) and told to start, but auto-complete was NOT set: "
            + "your permission to create migration batches could no longer be confirmed (MigrationCreate authorization denied), so it was not sent. "
            + "The batch exists and will not complete by itself. Complete it from Migration Status once it has synced. Do not create it again.";
        Assert.Equal((false, expected), (Created(page, SingleCreate).Success, Created(page, SingleCreate).Message));
        AssertRendered(page, expected);
    }

    // Held throughout: the page's ask and one before each of the three writes, each write sent.
    [Theory]
    [InlineData(SingleCreate)]
    [InlineData(BulkCreate)]
    public async Task ACreate_WhosePermissionHolds_SendsEveryWrite_AsBefore(string handler)
    {
        var page = Page(_exchange.Service(), handler, autoStart: true, autoComplete: true, Mailboxes(handler));

        await Call(page, handler);

        var made = _exchange.BatchGuidOf(Wave);
        Assert.Equal(["New-MigrationBatch", $"Start-MigrationBatch {made}", $"Set-MigrationBatch -CompleteAfter {made}"], CreateWrites());
        Assert.Equal(4, _asks);
        Assert.True(Created(page, handler).Success, Created(page, handler).Message);
        var row = Assert.Single(_exchange.AuditEvents());
        Assert.Equal(("CreateMigrationBatch_ToCloud", "Success"), (Action(row), row.GetProperty("result").GetString()));
        Assert.True(Assert.Single(_email.Mails).Success);
    }

    // The batch the create made deleted and another made under its name while the start waits for its ask: the start goes
    // to the batch the create made, by the GUID its answer gave, and the replacement is neither started nor set to complete.
    [Theory]
    [InlineData(SingleCreate)]
    [InlineData(BulkCreate)]
    public async Task ACreate_WhoseBatchIsReplacedUnderItsNameBeforeTheStart_DoesNotStartTheReplacement(string handler)
    {
        string? made = null;
        var replacement = Guid.NewGuid().ToString();
        _whileAsking = ask =>
        {
            if (ask != 3) // the start's ask: the page's, then New-MigrationBatch's
                return;
            made = _exchange.BatchGuidOf(Wave);
            _exchange.Batches[Wave] = Row(("Identity", Wave), ("BatchGuid", Guid.Parse(replacement)), ("TotalCount", 1), ("CompleteAfter", null), ("Status", "Created"));
        };
        var page = Page(_exchange.Service(), handler, autoStart: true, autoComplete: true, Mailboxes(handler));

        await Call(page, handler);

        Assert.NotNull(made);
        Assert.Equal(["New-MigrationBatch", $"Start-MigrationBatch {made}"], CreateWrites());
        Assert.DoesNotContain(_exchange.CallList(), call => call.Contains(replacement, StringComparison.OrdinalIgnoreCase) || call == $"Start-MigrationBatch {Wave}");
        Assert.Null(((System.Management.Automation.PSObject)_exchange.Batches[Wave]!).Properties["CompleteAfter"].Value);
        var shown = Created(page, handler);
        Assert.False(shown.Success, shown.Message);
        Assert.StartsWith($"Partial: migration batch '{Wave}' was created with {Mailboxes(handler).Length} mailbox(es) but NOT started: ", shown.Message, StringComparison.Ordinal);
        AssertRendered(page, shown.Message);
    }

    // An answer to the create that gives no batch GUID: the batch is made, and its options are not sent by its name - the
    // create is partial, made and its options not applied.
    [Fact]
    public async Task ACreate_WhoseAnswerGivesNoBatchGuid_IsMade_AndItsOptionsAreNotSent()
    {
        _exchange.Behaviour["CreateAnswersNothing"] = true;
        var page = Page(_exchange.Service(), SingleCreate, autoStart: true, autoComplete: true, Alice);

        await Call(page, SingleCreate);

        Assert.Equal(["New-MigrationBatch"], CreateWrites());
        Assert.Equal(2, _asks); // the page's and New-MigrationBatch's: nothing more was to be sent
        var expected = $"Partial: migration batch '{Wave}' was created with 1 mailbox(es) but NOT started: {MigrationService.NoCreatedBatchIdentity}. "
            + "The batch exists and has not started. Auto-complete was not set, so it will not complete by itself. "
            + "Start it from Migration Status with Resume, or delete it there. Do not create it again.";
        Assert.Equal((false, expected), (Created(page, SingleCreate).Success, Created(page, SingleCreate).Message));
        var row = Assert.Single(_exchange.AuditEvents());
        Assert.Equal(("Partial", "created", "requested, NOT applied", "requested, NOT applied"),
            (row.GetProperty("outcome").GetString(), row.GetProperty("batchCreated").GetString(),
                row.GetProperty("autoStartOutcome").GetString(), row.GetProperty("autoCompleteOutcome").GetString()));
        AssertRendered(page, expected);
    }

    // A protected mailbox the operator services: its grant is asked again before the create, from the servicer entry as it
    // stands then. Withdrawn once the checks ran, the create is refused for it and nothing is sent - one command covers
    // every mailbox in the batch.
    [Theory]
    [InlineData(SingleCreate)]
    [InlineData(BulkCreate)]
    public async Task ACreate_WhoseServicedMailboxsGrantGoesBeforeTheSend_SendsNothing_AndIsThatMailboxsRefusal(string handler)
    {
        _exchange.Protection = new Hashtable { [Alice] = "protected", ["*"] = "clear" };
        _exchange.SetServicers(RecheckBeforeWriteHarness.ServicerGroup);
        _exchange.WhileConnecting = () => _exchange.SetServicers();
        var page = Page(_exchange.Service(), handler, autoStart: false, autoComplete: false, Mailboxes(handler));

        await Call(page, handler);

        Assert.Empty(CreateWrites());
        var expected = $"{Alice}: {MigrationService.ProtectedMailboxRefusal} Nothing was written.";
        Assert.Equal((false, expected), (Created(page, handler).Success, Created(page, handler).Message));
        AssertRefusalRow($"Protected principal ({Alice}) - the servicer grant no longer holds", WriteRefusal.ProtectedPrincipalStep);
        Assert.Empty(_email.Mails);
        AssertRendered(page, expected);
    }

    // The control: the grant held at the send, the batch is created, and its row names the grant that held there.
    [Fact]
    public async Task ACreate_WhoseServicedMailboxsGrantHolds_IsSent_AndRecordsTheGrant()
    {
        _exchange.Protection = new Hashtable { [Alice] = "protected", ["*"] = "clear" };
        _exchange.SetServicers(RecheckBeforeWriteHarness.ServicerGroup);
        var page = Page(_exchange.Service(), SingleCreate, autoStart: false, autoComplete: false, Alice);

        await Call(page, SingleCreate);

        Assert.Equal(["New-MigrationBatch"], CreateWrites());
        Assert.True(Created(page, SingleCreate).Success, Created(page, SingleCreate).Message);
        var row = Assert.Single(_exchange.AuditEvents());
        Assert.Contains($"authorised by {RecheckBeforeWriteHarness.ServicerGroup}",
            row.GetProperty(ProtectedPrincipalServicing.AuditKey).GetString(), StringComparison.Ordinal);
    }

    // A servicer entry that cannot be read says nothing of the operator's grant. At the first check, the mailbox - known to
    // be protected - is excluded as its own kind, a protected mailbox whose servicer entry could not be read: never "could
    // not be verified as unprotected", never one the operator may not service. At the send, the create is refused in those
    // words and nothing is sent.
    [Theory]
    [InlineData(SingleCreate, false)]
    [InlineData(SingleCreate, true)]
    [InlineData(BulkCreate, false)]
    [InlineData(BulkCreate, true)]
    public async Task ACreate_WhoseServicedMailboxsEntryCannotBeRead_IsExcludedAsItsOwnKind(string handler, bool atTheSend)
    {
        _exchange.Protection = new Hashtable { [Alice] = "protected", ["*"] = "clear" };
        _exchange.SetServicers(RecheckBeforeWriteHarness.ServicerGroup);
        var page = Page(_exchange.Service(), handler, autoStart: false, autoComplete: false, Mailboxes(handler));
        if (atTheSend)
            _exchange.WhileConnecting = () => _exchange.SectionStore.ReadsFail = true;
        else
            _exchange.SectionStore.ReadsFail = true;

        await Call(page, handler);

        var shown = Created(page, handler);
        Assert.DoesNotContain("is a protected principal", shown.Message, StringComparison.Ordinal);
        if (atTheSend)
        {
            Assert.Empty(CreateWrites());
            Assert.Equal((false, AuthorizationRecheck.UnreadableNothingWritten), (shown.Success, shown.Message));
            AssertRefusalRow(AuthorizationRecheck.UnreadableNothingWritten, WriteRefusal.AuthorizationStep);
            Assert.Empty(_email.Mails);
            AssertRendered(page, AuthorizationRecheck.UnreadableNothingWritten);
            return;
        }

        var entry = $"{Alice} - {MigrationService.ServicerEntryUnreadable}";
        Assert.Equal([entry], shown.ExcludedTargets);
        Assert.Empty(shown.UnverifiedTargets ?? []); // known protected: not "could not be verified as unprotected"
        Assert.Contains(_exchange.AuditEvents(), row => Action(row) == "CreateMigrationBatch_ToCloud_ProtectedExclusion"
            && Error(row) == "Excluded - protected principal whose servicer entry could not be read, not migrated");
        Assert.DoesNotContain("can be verified as unprotected", page.RenderText(checkTheTree: true), StringComparison.Ordinal);
        Assert.Contains("check it again once the servicer entry can be read", page.RenderText(checkTheTree: true), StringComparison.Ordinal);
        if (handler == SingleCreate)
        {
            Assert.Empty(CreateWrites()); // its one mailbox excluded: nothing to create
            Assert.Contains(AuthorizationRecheck.Unreadable, shown.Message, StringComparison.Ordinal);
        }
        else
        {
            Assert.Equal(["New-MigrationBatch"], CreateWrites()); // the clear mailbox's batch
            Assert.True(shown.Success, shown.Message);
        }

        AssertRendered(page, entry);
    }
}
