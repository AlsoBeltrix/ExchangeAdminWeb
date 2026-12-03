using System.Collections;
using System.Security.Claims;
using System.Text.Json;
using ExchangeAdminWeb.Models;
using ExchangeAdminWeb.Services;
using static ExchangeAdminWeb.Tests.MigrationStubExchange;

namespace ExchangeAdminWeb.Tests;

/// <summary>
/// A create is up to three writes: New-MigrationBatch, then Start-MigrationBatch and Set-MigrationBatch -CompleteAfter
/// when asked for. A write that fails after the batch was created leaves a batch behind, so the create is partial -
/// naming the batch, saying it exists and what it has not done - and never the plain failure of a create that made
/// nothing. A write whose answer never came back is undetermined, never a success and never "nothing happened".
/// </summary>
/// <remarks>
/// The real service over <see cref="MigrationStubExchange"/> and the page's own create handlers. No Exchange.
/// </remarks>
public sealed class MigrationBatchCreateOutcomeTests : IDisposable
{
    private const string First = "first.mailbox@contoso.test";
    private const string Second = "second.mailbox@contoso.test";
    private const string BatchName = "Wave-1";
    private const string Ticket = "INC0001";

    // Exchange's own refusal: none of the words a dead session is read by.
    private const string Refusal = "the batch has no endpoint it can start from";

    // A failure once the command was sent, in words that name a session: an error that names no refusal, so Exchange may
    // have accepted the write. Its words are not read: it is told as an error that shows no outcome, not as a lost answer.
    private const string Dropped = "The remote session was closed before the response arrived";

    // The two things an unknown outcome is said to come of. Only a failure whose structure shows a lost answer is the first.
    private const string NotReceived = "Exchange's answer to the command was not received";
    private const string ShowsNoOutcome = "the command failed with an error that does not show whether it took effect";

    // The page's marks before a result: the warning sign of a create that left a batch behind or is unknown (U+26A0), and
    // the cross of one that made nothing (U+2717). By code point: this file is pure ASCII.
    private static readonly string Warned = ((char)0x26A0).ToString();
    private static readonly string RefusedMark = ((char)0x2717).ToString();

    private static readonly ClaimsPrincipal Operator = new(new ClaimsIdentity([new Claim(ClaimTypes.Name, "CONTOSO\\operator")], "test"));

    private readonly MigrationStubExchange _exchange = new();

    public MigrationBatchCreateOutcomeTests()
    {
        _exchange.Protection = new Hashtable { ["*"] = "clear" };
    }

    public void Dispose() => _exchange.Dispose();

    private Task<PermissionResult> Create(bool autoStart = true, bool autoComplete = false) =>
        _exchange.Service().CreateMigrationBatchAsync(MigrationDirection.ToCloud, [First, Second], BatchName, autoStart, autoComplete, Operator, GrantedCreate());

    // The read every create makes first: whether a batch already goes by its name.
    private static readonly string NameCheck = $"Get-MigrationBatch {BatchName}";

    // What a create whose own outcome is unknown says, the minute it was sent written as <when> (WithoutTheMinute): how
    // to tell whether a batch found under the name is this one, and what to do only if it is.
    private static string UnknownCreate(string because, string reason, string neverSent, string ifThisOne, int mailboxes = 2, bool nameWasFree = true) =>
        $"Whether migration batch '{BatchName}' was created could not be confirmed: {because} ({reason}).{neverSent}"
        + (nameWasFree ? " No batch of that name existed when it was checked just before the create was sent." : "")
        + " Look for it in Migration Status before creating it again. "
        + $"A batch listed under that name is this one only if it was created at about <when> UTC, the time of this attempt, and holds the {mailboxes} mailbox(es) of this attempt; "
        + "one that was already there before this attempt is not this one, and must not be started or deleted on the strength of this message. "
        + $"If it is this one, {ifThisOne}";

    private static string WithoutTheMinute(string message) =>
        System.Text.RegularExpressions.Regex.Replace(message, @"at about \d{4}-\d{2}-\d{2} \d{2}:\d{2} UTC,", "at about <when> UTC,");

    // The time a test's clock gives an attempt, and the minute a message then names.
    private static readonly DateTime Attempt = new(2026, 3, 4, 5, 6, 40, DateTimeKind.Utc);
    private const string AttemptMinute = "2026-03-04 05:06";

    // How to tell a batch found under the name is the one an attempt made at Attempt created.
    private static string HowToTell(string holding) =>
        $"A batch listed under that name is this one only if it was created at about {AttemptMinute} UTC, the time of this attempt, and holds {holding}; "
        + "one that was already there before this attempt is not this one, and must not be started or deleted on the strength of this message.";

    // ---- the service: what a create that stops part-way reports ----------------------------------

    [Fact]
    public async Task ABatchCreatedButNotStarted_IsPartial_NamesTheBatch_AndEveryMailboxInIt()
    {
        _exchange.Failures["Start-MigrationBatch"] = Refused(Refusal);

        var result = await Create(autoStart: true, autoComplete: true);

        Assert.False(result.Success);
        Assert.Equal(MigrationService.BatchCreateOutcome.Partial, MigrationService.CreateOutcomeOf(result));
        Assert.Equal($"Partial: migration batch '{BatchName}' was created with 2 mailbox(es) but NOT started: {Refusal}. "
            + "The batch exists and has not started. Auto-complete was not set, so it will not complete by itself. "
            + "Start it from Migration Status with Resume, or delete it there. Do not create it again.", result.Message);
        Assert.Equal(["Created"], result.AppliedRights);
        Assert.False(result.Unconfirmed);
        Assert.Contains($"Batch Name: {BatchName}", result.Detail, StringComparison.Ordinal);
        Assert.Contains($"Users: {First}, {Second}", result.Detail, StringComparison.Ordinal);
        // The write after the one that failed is not sent.
        Assert.Equal([NameCheck, "New-MigrationBatch", $"Start-MigrationBatch {_exchange.BatchGuidOf(BatchName)}"], _exchange.CallList());
    }

    [Fact]
    public async Task AStartWhoseAnswerNeverCameBack_IsUndetermined_NeverASuccess_NeverNothingHappened()
    {
        _exchange.Failures["Start-MigrationBatch"] = Dropped;

        var result = await Create(autoStart: true);

        Assert.False(result.Success);
        Assert.True(result.Unconfirmed);
        Assert.Equal(MigrationService.BatchCreateOutcome.Undetermined, MigrationService.CreateOutcomeOf(result));
        Assert.Equal($"Migration batch '{BatchName}' was created with 2 mailbox(es), but whether it started could not be confirmed: "
            + $"{ShowsNoOutcome} ({Dropped}). The batch exists. "
            + "Check its status in Migration Status and start it there with Resume if it has not started. Do not create it again.", result.Message);
        Assert.Equal(["Created"], result.AppliedRights);
        Assert.Equal(["Started"], result.UnconfirmedRights);
        Assert.Contains($"Users: {First}, {Second}", result.Detail, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(true, "Partial: migration batch 'Wave-1' was created with 2 mailbox(es) and told to start, but auto-complete was NOT set: the batch has no endpoint it can start from. The batch exists and will not complete by itself. Complete it from Migration Status once it has synced. Do not create it again.")]
    [InlineData(false, "Partial: migration batch 'Wave-1' was created with 2 mailbox(es), but auto-complete was NOT set: the batch has no endpoint it can start from. The batch exists and has not been started and will not complete by itself. Complete it from Migration Status once it has synced. Do not create it again.")]
    public async Task ABatchCreatedWhoseAutoCompleteCouldNotBeSet_IsPartial(bool autoStart, string message)
    {
        _exchange.Failures["Set-MigrationBatch -CompleteAfter"] = Refused(Refusal);

        var result = await Create(autoStart, autoComplete: true);

        Assert.False(result.Success);
        Assert.Equal(MigrationService.BatchCreateOutcome.Partial, MigrationService.CreateOutcomeOf(result));
        Assert.Equal(message, result.Message);
        string[] accepted = autoStart ? ["Created", "Started"] : ["Created"];
        Assert.Equal(accepted, result.AppliedRights);
    }

    [Fact]
    public async Task AnAutoCompleteWhoseAnswerNeverCameBack_IsUndetermined()
    {
        _exchange.Failures["Set-MigrationBatch -CompleteAfter"] = Dropped;

        var result = await Create(autoStart: true, autoComplete: true);

        Assert.Equal(MigrationService.BatchCreateOutcome.Undetermined, MigrationService.CreateOutcomeOf(result));
        Assert.StartsWith($"Migration batch '{BatchName}' was created with 2 mailbox(es) and told to start, but whether auto-complete was set could not be confirmed: ", result.Message, StringComparison.Ordinal);
        Assert.Equal(["AutoCompleteSet"], result.UnconfirmedRights);
    }

    // A failure that proves no command ran - the module's own check that it is connected - is Exchange's "no", not a
    // lost answer: the batch exists and was not started, which is partial, never undetermined.
    [Fact]
    public async Task AStartThatFailsBeforeAnyCommandRan_IsPartial_NotUndetermined()
    {
        const string precheck = "You must call the Connect-ExchangeOnline cmdlet before calling any other cmdlets.";
        _exchange.Failures["Start-MigrationBatch"] = precheck;

        var result = await Create(autoStart: true);

        Assert.Equal(MigrationService.BatchCreateOutcome.Partial, MigrationService.CreateOutcomeOf(result));
        Assert.False(result.Unconfirmed);
        Assert.StartsWith($"Partial: migration batch '{BatchName}' was created with 2 mailbox(es) but NOT started: {precheck.TrimEnd('.')}. The batch exists and has not started.", result.Message, StringComparison.Ordinal);
        Assert.Equal(["Created"], result.AppliedRights);
    }

    // Exchange refused the create itself: no batch exists, and the failure is the plain one it always was.
    [Fact]
    public async Task ACreateExchangeRefused_IsAPlainFailure_AndSendsNothingAfterIt()
    {
        _exchange.Failures["New-MigrationBatch"] = Refused(Refusal);

        var result = await Create(autoStart: true, autoComplete: true);

        Assert.False(result.Success);
        Assert.Equal(MigrationService.BatchCreateOutcome.Failed, MigrationService.CreateOutcomeOf(result));
        Assert.Equal(Refusal, result.Message);
        Assert.Null(result.AppliedRights);
        Assert.Equal([NameCheck, "New-MigrationBatch"], _exchange.CallList());
    }

    // The create's own answer is lost, so nothing after it was sent: a batch that was created has none of what was
    // ticked. The message says which of the ticked options were never sent, and - only if a batch found under the name
    // is this one - to do only those: never to start a batch nobody asked to have started.
    [Theory]
    [InlineData(true, true,
        " Auto-start and auto-complete were never sent, so a batch that was created has not started and will not complete by itself.",
        "start it there with Resume and complete it there once it has synced, or delete it.")]
    [InlineData(true, false,
        " Auto-start was never sent, so a batch that was created has not started.",
        "start it there with Resume, or delete it.")]
    [InlineData(false, true,
        " Auto-complete was never sent, so a batch that was created will not complete by itself.",
        "complete it there once it has synced, or delete it.")]
    [InlineData(false, false,
        "",
        "it needs nothing more: do not create it again.")]
    public async Task ACreateWhoseAnswerNeverCameBack_IsUndetermined_SaysWhatWasNeverSent_AndWhatToDoIfTheBatchFoundIsThisOne(
        bool autoStart, bool autoComplete, string neverSent, string ifThisOne)
    {
        _exchange.Failures["New-MigrationBatch"] = Dropped;

        var result = await Create(autoStart, autoComplete);

        Assert.False(result.Success);
        Assert.Equal(MigrationService.BatchCreateOutcome.Undetermined, MigrationService.CreateOutcomeOf(result));
        Assert.Equal(UnknownCreate(ShowsNoOutcome, Dropped, neverSent, ifThisOne), WithoutTheMinute(result.Message));
        if (!autoStart)
            Assert.DoesNotContain("start it there", result.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(["Created"], result.UnconfirmedRights);
        Assert.Equal([NameCheck, "New-MigrationBatch"], _exchange.CallList());
    }

    // ---- the batch's name, read before anything is sent ------------------------------------------

    // A batch already goes by the name: it is somebody else's - the page defaults the name to the address and takes typed
    // ones, a wave's name reused. The create is refused before anything is sent, naming it; nothing rests on Exchange's
    // refusal of the create being recognised, because the create is never sent.
    [Theory]
    [InlineData("Synced", "status Synced")]
    [InlineData(null, "no status reported")]
    public async Task ABatchNameAlreadyTaken_IsRefusedBeforeAnythingIsSent_NamingTheBatchThatHoldsIt(string? status, string reported)
    {
        _exchange.Batches[BatchName] = Batch(BatchName, status: status);

        var result = await Create(autoStart: true, autoComplete: true);

        Assert.False(result.Success);
        // Not the failure of a create Exchange was sent: the result itself says a check stopped it before any write.
        Assert.Equal(MigrationService.BatchCreateOutcome.NotSent, MigrationService.CreateOutcomeOf(result));
        Assert.Equal(MigrationService.BatchNameCheckStep, result.RefusedBeforeWrite);
        Assert.False(result.Unconfirmed);
        Assert.Equal(Taken(reported), result.Message);
        // The read, and nothing after it: the batch that was there is not created over, started or set to complete.
        Assert.Equal([NameCheck], _exchange.CallList());
        Assert.Null(((System.Management.Automation.PSObject)_exchange.Batches[BatchName]!).Properties["CompleteAfter"].Value);
    }

    // What a create is told when a batch already goes by its name.
    // It says what is known - it was there before this attempt, and nothing was sent - and never that it is not the
    // operator's: after an earlier attempt whose answer was lost, it may be the batch that attempt made.
    private static string Taken(string reported) =>
        $"A migration batch named '{BatchName}' was already there before this attempt ({reported}), and nothing was sent to Exchange. "
        + "If an earlier attempt of yours under this name could not be confirmed, that batch may be the one it made: "
        + "check it in Migration Status by its creation time and its mailboxes. Otherwise choose another batch name.";

    [Fact]
    public void ATakenName_IsNotSaidToBeSomebodyElses()
    {
        Assert.Equal(Taken("status Synced"), MigrationService.BatchNameTaken(BatchName, "status Synced"));
        Assert.DoesNotContain("not this one", MigrationService.BatchNameTaken(BatchName, "status Synced"), StringComparison.OrdinalIgnoreCase);
    }

    // The mark that nothing was sent is the result's own, and the exclusions re-wrap carries it: a taken name with a
    // protected mailbox left out is still a create stopped before any write.
    [Fact]
    public async Task ABatchNameAlreadyTaken_WithAnExcludedMailbox_IsStillACreateStoppedBeforeAnyWrite()
    {
        _exchange.Protection = new Hashtable { ["*"] = "clear", [Second] = "protected" };
        _exchange.Batches[BatchName] = Batch(BatchName);

        var result = await Create(autoStart: true);

        Assert.Equal(MigrationService.BatchCreateOutcome.NotSent, MigrationService.CreateOutcomeOf(result));
        Assert.Equal(MigrationService.BatchNameCheckStep, result.RefusedBeforeWrite);
        Assert.StartsWith($"{Second} - ", Assert.Single(result.ExcludedTargets!), StringComparison.Ordinal);
        Assert.Equal([NameCheck], _exchange.CallList());
    }

    // At the page, as the module records, mails and shows every refusal before a write: the banner is the refusal with
    // the cross of a create that made nothing; the record says nothing was attempted and names the step that refused;
    // the mail says what was asked for and that nothing was applied - single and bulk.
    [Theory]
    [InlineData("CreateSingleMigrationBatch")]
    [InlineData("CreateMigrationBatch")]
    public async Task ABatchNameAlreadyTaken_IsShownRecordedAndMailedAsARefusalBeforeAnyWrite(string handler)
    {
        _exchange.Batches[BatchName] = Batch(BatchName, status: "Completed");
        var (page, email, progress) = Page(handler, autoStart: true, autoComplete: true);

        await Call(page, handler);

        var refusal = Taken("status Completed");
        Assert.Equal([NameCheck], _exchange.CallList());
        Assert.Contains($"{RefusedMark} {refusal}", page.RenderText(), StringComparison.Ordinal);
        Assert.DoesNotContain(Warned, page.RenderText(), StringComparison.Ordinal);

        var row = BatchRow();
        Assert.Equal("Failed", row.GetProperty("result").GetString());
        Assert.Equal(refusal, row.GetProperty("error").GetString());
        Assert.False(row.GetProperty("mutationAttempted").GetBoolean());
        Assert.Equal("BatchNameCheck", row.GetProperty("refusedAt").GetString());
        Assert.False(row.TryGetProperty("outcome", out _));

        var mail = Assert.Single(email.Mails);
        Assert.Equal(("CreateMigrationBatch_ToCloud", false, Ticket, refusal), (mail.Action, mail.Success, mail.Ticket, mail.Error));
        Assert.Equal(
            [$"Batch={BatchName}", handler == "CreateSingleMigrationBatch" ? $"Mailbox={First}" : "Mailboxes=1 users",
                "Options requested=AutoStart:True AutoComplete:True", "Applied=Nothing: nothing was sent to Exchange"],
            mail.Rows);
        Assert.Equal((false, refusal), Assert.Single(progress.Handles).Outcome);
    }

    // The name is free: Exchange answered that it holds no such batch, and the create goes on.
    [Fact]
    public async Task ABatchNameThatIsFree_GoesOnToTheCreate()
    {
        var result = await Create(autoStart: false);

        Assert.True(result.Success, result.Message);
        Assert.Equal($"Migration batch '{BatchName}' created successfully with 2 user(s). Please monitor it in the portal.", result.Message);
        Assert.Equal([NameCheck, "New-MigrationBatch"], _exchange.CallList());
    }

    // The name could not be read: that is not "free". The create is not stopped by it, and whatever the create comes to
    // says the name was not checked - a success, a create Exchange refused, and a create whose own outcome is unknown,
    // which then does not say the name was free either.
    [Theory]
    [InlineData("accepted")]
    [InlineData("refused")]
    [InlineData("unknown")]
    public async Task ABatchNameThatCouldNotBeRead_DoesNotStopTheCreate_AndItsResultSaysTheNameWasNotChecked(string theCreateIs)
    {
        const string busy = "the service is too busy to answer";
        const string notChecked = $" Whether a batch named '{BatchName}' already existed could not be checked before the create was sent: {busy}.";
        _exchange.Failures[NameCheck] = ServiceError(busy);
        if (theCreateIs == "refused")
            _exchange.Failures["New-MigrationBatch"] = Refused(Refusal);
        if (theCreateIs == "unknown")
            _exchange.Failures["New-MigrationBatch"] = ServiceError("the operation could not be completed");

        var result = await Create(autoStart: true);

        switch (theCreateIs)
        {
            case "accepted":
                Assert.True(result.Success, result.Message);
                Assert.Equal($"Migration batch '{BatchName}' with 2 user(s) is in progress. Please monitor it in the portal.{notChecked}", result.Message);
                Assert.Equal([NameCheck, "New-MigrationBatch", $"Start-MigrationBatch {_exchange.BatchGuidOf(BatchName)}"], _exchange.CallList());
                break;
            case "refused":
                Assert.Equal(MigrationService.BatchCreateOutcome.Failed, MigrationService.CreateOutcomeOf(result));
                Assert.Equal($"{Refusal}.{notChecked}", result.Message);
                Assert.Equal([NameCheck, "New-MigrationBatch"], _exchange.CallList());
                break;
            default:
                Assert.Equal(MigrationService.BatchCreateOutcome.Undetermined, MigrationService.CreateOutcomeOf(result));
                Assert.Equal(
                    UnknownCreate(ShowsNoOutcome, "the operation could not be completed", " Auto-start was never sent, so a batch that was created has not started.",
                        "start it there with Resume, or delete it.", nameWasFree: false) + notChecked,
                    WithoutTheMinute(result.Message));
                Assert.DoesNotContain("No batch of that name existed", result.Message, StringComparison.Ordinal);
                Assert.Equal([NameCheck, "New-MigrationBatch"], _exchange.CallList());
                break;
        }
    }

    // "No such batch" in the shapes Exchange's answer has: the stand-in's default (an id naming the not-found type),
    // PowerShell's own category, and the one recorded from production - bare text, written and rethrown, that names no
    // type. Each is about the name asked, so the name is free: the create goes on with no note, and one whose own
    // outcome is then unknown says the name was free.
    [Theory]
    [InlineData("an id naming the type")]
    [InlineData("the not-found category")]
    [InlineData("the shape recorded from production")]
    public async Task NoSuchBatch_AboutTheNameAsked_IsTheNameFree_InEveryShapeItHas(string shape)
    {
        _exchange.NotFound = shape switch
        {
            "the not-found category" => NotFoundByCategory,
            "the shape recorded from production" => NotFoundAsBareText,
            _ => NotFoundByIdentifier,
        };
        _exchange.Failures["New-MigrationBatch"] = ServiceError("the operation could not be completed");

        var result = await Create(autoStart: false);

        Assert.Equal(MigrationService.BatchCreateOutcome.Undetermined, MigrationService.CreateOutcomeOf(result));
        Assert.Contains(" No batch of that name existed when it was checked just before the create was sent.", result.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("could not be checked", result.Message, StringComparison.Ordinal);
        Assert.Equal([NameCheck, "New-MigrationBatch"], _exchange.CallList());
    }

    // A not-found that names something else - by its sentence, in the recorded shape, or by its target under the
    // not-found category - says nothing of the name asked. It is not "free": the name was not checked, and the create
    // that goes on says so and does not say the name was free.
    [Theory]
    [InlineData("its sentence names another object", "||The operation couldn't be performed because object 'Hybrid-Endpoint' couldn't be found on 'AB1PR01MB0001.PROD.OUTLOOK.COM'")]
    [InlineData("its target is another object", "No object Hybrid-Endpoint exists")]
    [InlineData("it quotes another object", "The migration endpoint 'Hybrid-Endpoint' does not exist")]
    public async Task ANotFoundThatNamesSomethingElse_IsNotTheNameFree_AndTheNameIsNotChecked(string how, string why)
    {
        _exchange.NotFound = how switch
        {
            "its target is another object" => _ => NotFoundByCategory("Hybrid-Endpoint"),
            // The not-found category, no target, and words that quote the other object.
            "it quotes another object" => _ => new System.Management.Automation.ErrorRecord(
                new InvalidOperationException("The migration endpoint 'Hybrid-Endpoint' does not exist."), "StubLookup", System.Management.Automation.ErrorCategory.ObjectNotFound, null),
            _ => NotFoundNaming("Hybrid-Endpoint"),
        };
        _exchange.Failures["New-MigrationBatch"] = ServiceError("the operation could not be completed");

        var result = await Create(autoStart: false);

        Assert.Equal(MigrationService.BatchCreateOutcome.Undetermined, MigrationService.CreateOutcomeOf(result));
        Assert.DoesNotContain("No batch of that name existed", result.Message, StringComparison.Ordinal);
        Assert.EndsWith($" Whether a batch named '{BatchName}' already existed could not be checked before the create was sent: {why}.", result.Message, StringComparison.Ordinal);
        Assert.Equal([NameCheck, "New-MigrationBatch"], _exchange.CallList());
    }

    // An error about something else, in the shape recorded from production: it names no refusal and shows no failed
    // session, so the create goes on - and the name was not checked.
    [Fact]
    public async Task AReadRefusedInTheShapeRecordedFromProduction_IsNotTheNameFree_AndTheNameIsNotChecked()
    {
        _exchange.Failures[NameCheck] = RecordedRefusal("The migration service is busy with another request");

        var result = await Create(autoStart: false);

        Assert.True(result.Success, result.Message);
        Assert.EndsWith($" Whether a batch named '{BatchName}' already existed could not be checked before the create was sent: ||The migration service is busy with another request.",
            result.Message, StringComparison.Ordinal);
        Assert.Equal([NameCheck, "New-MigrationBatch"], _exchange.CallList());
    }

    // Exchange returned a batch for the name asked that does not carry it - a wildcard, an identity it resolved to
    // something else. Nothing is known of the name: not taken, not free, but not checked, with that said.
    [Fact]
    public async Task ABatchReturnedThatDoesNotCarryTheName_IsNotTaken_AndTheNameIsNotChecked()
    {
        _exchange.Batches[BatchName] = Batch("Wave-10");

        var result = await Create(autoStart: false);

        Assert.True(result.Success, result.Message);
        Assert.Equal($"Migration batch '{BatchName}' created successfully with 2 user(s). Please monitor it in the portal. "
            + $"Whether a batch named '{BatchName}' already existed could not be checked before the create was sent: "
            + $"Exchange answered with 1 batch(es), none of them named '{BatchName}'.", result.Message);
        Assert.Equal([NameCheck, "New-MigrationBatch"], _exchange.CallList());
    }

    // The name is compared as text, ignoring case.
    [Fact]
    public async Task ABatchReturnedUnderTheNameInAnotherCase_IsTaken()
    {
        _exchange.Batches[BatchName] = Batch(BatchName.ToUpperInvariant());

        var result = await Create();

        Assert.Equal(MigrationService.BatchCreateOutcome.NotSent, MigrationService.CreateOutcomeOf(result));
        Assert.Equal([NameCheck], _exchange.CallList());
    }

    // A read Exchange refused outright, on a session that still answers, is a read not made like any other error that
    // came back: the create goes on, and says the name was not checked.
    [Fact]
    public async Task ABatchNameReadExchangeRefused_LetsTheCreateGoOn_AndItsResultSaysTheNameWasNotChecked()
    {
        _exchange.Failures[NameCheck] = Refused("the caller may not read migration batches");

        var result = await Create(autoStart: false);

        Assert.True(result.Success, result.Message);
        Assert.Equal($"Migration batch '{BatchName}' created successfully with 2 user(s). Please monitor it in the portal. "
            + $"Whether a batch named '{BatchName}' already existed could not be checked before the create was sent: the caller may not read migration batches.", result.Message);
        Assert.Equal([NameCheck, "New-MigrationBatch"], _exchange.CallList());
    }

    // The read failed in a way that shows its session failed or its answer never came back - a timeout, a request
    // dropped in transit, the module's own word that the session is not connected: a create is not sent on that
    // session. Nothing was sent, and it is said, and marked on the result, as that.
    [Theory]
    [InlineData("a timeout", "The request was canceled due to the configured HttpClient.Timeout of 100 seconds elapsing")]
    [InlineData("a dropped request", "An error occurred while sending the request")]
    [InlineData("a session not connected", "You must call the Connect-ExchangeOnline cmdlet before calling any other cmdlets")]
    public async Task ABatchNameReadThatShowsTheSessionFailed_StopsTheCreate_WithNothingSent(string how, string why)
    {
        _exchange.Failures[NameCheck] = how switch
        {
            "a session not connected" => "You must call the Connect-ExchangeOnline cmdlet before calling any other cmdlets.",
            _ => LostAnswer(how),
        };

        var result = await Create(autoStart: true, autoComplete: true);

        Assert.False(result.Success);
        Assert.Equal(MigrationService.BatchCreateOutcome.NotSent, MigrationService.CreateOutcomeOf(result));
        Assert.Equal(MigrationService.BatchNameCheckStep, result.RefusedBeforeWrite);
        Assert.Equal($"Exchange could not be reached to check the batch name, so nothing was sent: {why}. Try again.", result.Message);
        Assert.Equal([NameCheck], _exchange.CallList());
    }

    // An error that came back is a read not made, whatever words it carries: a batch named after an address holding
    // "connection" or "session", or an error that says a session closed, does not stop the create on every retry.
    [Theory]
    [InlineData("connection.desk@contoso.test could not be read: the stand-in failed")]
    [InlineData(Dropped)]
    public async Task ABatchNameReadAnsweredInWordsThatNameASession_LetsTheCreateGoOn_AndItsResultSaysTheNameWasNotChecked(string error)
    {
        _exchange.Failures[NameCheck] = error;

        var result = await Create(autoStart: false);

        Assert.True(result.Success, result.Message);
        Assert.EndsWith($"Whether a batch named '{BatchName}' already existed could not be checked before the create was sent: {error.TrimEnd('.')}.", result.Message);
        Assert.Equal([NameCheck, "New-MigrationBatch"], _exchange.CallList());
    }

    // At the page, as a taken name is: the red refusal, the record of a refusal before any write, the mail's "nothing
    // was sent" row.
    [Fact]
    public async Task ABatchNameReadThatShowsTheSessionFailed_IsShownRecordedAndMailedAsARefusalBeforeAnyWrite()
    {
        _exchange.Failures[NameCheck] = LostAnswer("a dropped request");
        var (page, email, _) = Page("CreateMigrationBatch", autoStart: true);

        await Call(page, "CreateMigrationBatch");

        const string stopped = "Exchange could not be reached to check the batch name, so nothing was sent: An error occurred while sending the request. Try again.";
        Assert.Equal([NameCheck], _exchange.CallList());
        Assert.Contains($"{RefusedMark} {stopped}", page.RenderText(), StringComparison.Ordinal);
        var row = BatchRow();
        Assert.Equal(("Failed", stopped), (row.GetProperty("result").GetString(), row.GetProperty("error").GetString()));
        Assert.False(row.GetProperty("mutationAttempted").GetBoolean());
        Assert.Equal("BatchNameCheck", row.GetProperty("refusedAt").GetString());
        Assert.Equal([$"Batch={BatchName}", "Mailboxes=1 users", "Options requested=AutoStart:True AutoComplete:False", "Applied=Nothing: nothing was sent to Exchange"],
            Assert.Single(email.Mails).Rows);
    }

    // A create whose own outcome is unknown never says a batch found under its name "is the batch that was asked for":
    // the name does not make it so. It says how to tell - its creation time against this attempt, which it names to the
    // minute, and the mailboxes in it - and that one which was already there is not to be started or deleted on this
    // message's say-so.
    [Theory]
    [InlineData(true, true)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(false, false)]
    public async Task AnUnknownCreate_SaysHowToTellABatchFoundUnderItsNameIsThisOne_AndNeverThatItIs(bool autoStart, bool autoComplete)
    {
        _exchange.Failures["New-MigrationBatch"] = ServiceError("the operation could not be completed");
        // A clock that moves ten minutes on at each reading, and keeps what had been sent when it was first read.
        var service = _exchange.Service();
        string[]? sentWhenRead = null;
        var readings = 0;
        service.UtcNow = () =>
        {
            sentWhenRead ??= _exchange.CallList();
            return Attempt.AddMinutes(10 * readings++);
        };

        var result = await service.CreateMigrationBatchAsync(MigrationDirection.ToCloud, [First, Second], BatchName, autoStart, autoComplete, Operator, GrantedCreate());

        Assert.Equal(MigrationService.BatchCreateOutcome.Undetermined, MigrationService.CreateOutcomeOf(result));
        Assert.DoesNotContain("is the batch that was asked for", result.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("if it is listed", result.Message, StringComparison.Ordinal);
        Assert.Contains("No batch of that name existed when it was checked just before the create was sent.", result.Message, StringComparison.Ordinal);
        Assert.Contains($"{HowToTell("the 2 mailbox(es) of this attempt")} If it is this one, ", result.Message, StringComparison.Ordinal);

        // The minute named is the clock's first reading, and that reading was made before the create was sent: only
        // the name check had gone out. A time taken after the failure would be a later reading, with the create sent.
        Assert.NotNull(sentWhenRead);
        Assert.Equal([NameCheck], sentWhenRead);
    }

    // The plain failure carried the failed write's further error lines as its Detail. The result that replaces it keeps
    // them, after the batch's own lines. Exchange REFUSED the start, in two error records of its own.
    [Fact]
    public async Task APartialCreate_KeepsTheFurtherLinesExchangeWrote()
    {
        const string further = "the endpoint's certificate expired last week";
        _exchange.Failures["Start-MigrationBatch"] = new object[] { Refused(Refusal), Refused(further) };

        var result = await Create(autoStart: true);

        Assert.Equal(MigrationService.BatchCreateOutcome.Partial, MigrationService.CreateOutcomeOf(result));
        Assert.Contains($"but NOT started: {Refusal}.", result.Message, StringComparison.Ordinal);
        Assert.Contains($"Batch Name: {BatchName}", result.Detail, StringComparison.Ordinal);
        Assert.EndsWith($"\n\nExchange also reported:\n{further}", result.Detail, StringComparison.Ordinal);
    }

    // An answer that never came back, as it does in REST mode: the HTTP client's own timeout, a request dropped in
    // transit, and what the module says of a request that got no answer. None speaks of a connection or a session.
    private static object LostAnswer(string how) => how switch
    {
        "a timeout" => new TaskCanceledException("The request was canceled due to the configured HttpClient.Timeout of 100 seconds elapsing."),
        "a dropped request" => new HttpRequestException("An error occurred while sending the request."),
        _ => "A server side error has occurred because of which the operation could not be completed. Please try again after some time.",
    };

    // What each is told as: the two whose type shows a failed transport as an answer that was not received; the module's
    // own report, an error record like any other, as an error that shows no outcome.
    private static string Because(string how) => how is "a timeout" or "a dropped request" ? NotReceived : ShowsNoOutcome;

    [Theory]
    [InlineData("a timeout", "The request was canceled due to the configured HttpClient.Timeout of 100 seconds elapsing")]
    [InlineData("a dropped request", "An error occurred while sending the request")]
    [InlineData("no answer, as the module reports it", "A server side error has occurred because of which the operation could not be completed. Please try again after some time")]
    public async Task ACreateWhoseAnswerWasLost_WithNoWordOfAConnection_IsUndetermined_SaysToLookFirst_AndIsNotSentAgain(string how, string reason)
    {
        _exchange.Failures["New-MigrationBatch"] = LostAnswer(how);

        var result = await Create(autoStart: true);

        Assert.False(result.Success);
        Assert.Equal(MigrationService.BatchCreateOutcome.Undetermined, MigrationService.CreateOutcomeOf(result));
        // Auto-start was ticked and auto-complete was not: the message says the one that was never sent, and what to do
        // if the batch found is this one.
        Assert.Equal(
            UnknownCreate(Because(how), reason, " Auto-start was never sent, so a batch that was created has not started.", "start it there with Resume, or delete it."),
            WithoutTheMinute(result.Message));
        Assert.Equal(["Created"], result.UnconfirmedRights);
        Assert.Equal([NameCheck, "New-MigrationBatch"], _exchange.CallList());
    }

    [Theory]
    [InlineData("a timeout")]
    [InlineData("a dropped request")]
    [InlineData("no answer, as the module reports it")]
    public async Task AStartWhoseAnswerWasLost_WithNoWordOfAConnection_IsUndetermined_AndTheBatchIsSaidToExist(string how)
    {
        _exchange.Failures["Start-MigrationBatch"] = LostAnswer(how);

        var result = await Create(autoStart: true, autoComplete: true);

        Assert.Equal(MigrationService.BatchCreateOutcome.Undetermined, MigrationService.CreateOutcomeOf(result));
        Assert.StartsWith($"Migration batch '{BatchName}' was created with 2 mailbox(es), but whether it started could not be confirmed: {Because(how)} (",
            result.Message, StringComparison.Ordinal);
        Assert.Equal(["Created"], result.AppliedRights);
        Assert.Equal(["Started"], result.UnconfirmedRights);
        // Neither sent again nor followed by the next write.
        Assert.Equal([NameCheck, "New-MigrationBatch", $"Start-MigrationBatch {_exchange.BatchGuidOf(BatchName)}"], _exchange.CallList());
    }

    // Exchange's refusal of a request it processed, in words a dead session is read by: still a refusal.
    [Fact]
    public async Task ACreateExchangeRefused_InWordsThatNameAConnection_IsAPlainFailure_NotUndetermined()
    {
        const string refusal = "The connection to the server could not be completed, and the session has ended";
        _exchange.Failures["New-MigrationBatch"] = Refused(refusal);

        var result = await Create(autoStart: true, autoComplete: true);

        Assert.False(result.Success);
        Assert.False(result.Unconfirmed);
        Assert.Equal(MigrationService.BatchCreateOutcome.Failed, MigrationService.CreateOutcomeOf(result));
        Assert.Equal(refusal, result.Message);
        Assert.Equal([NameCheck, "New-MigrationBatch"], _exchange.CallList());
    }

    // The one shape a refusal has been recorded in from production names no refusal but in its words: the rule reads it
    // as an error that shows no outcome. A start Exchange refused that way is told as not confirmed - never as started.
    [Fact]
    public async Task AStartRefused_InTheShapeRecordedFromProduction_IsUndetermined_ToldAsAnErrorThatShowsNoOutcome()
    {
        _exchange.Failures["Start-MigrationBatch"] = RecordedRefusal(Refusal);

        var result = await Create(autoStart: true);

        Assert.Equal(MigrationService.BatchCreateOutcome.Undetermined, MigrationService.CreateOutcomeOf(result));
        Assert.StartsWith($"Migration batch '{BatchName}' was created with 2 mailbox(es), but whether it started could not be confirmed: {ShowsNoOutcome} (||{Refusal}). The batch exists.",
            result.Message, StringComparison.Ordinal);
        Assert.Equal(["Started"], result.UnconfirmedRights);
    }

    [Fact]
    public async Task AStartExchangeRefused_InWordsThatNameAConnection_IsPartial_NotUndetermined()
    {
        _exchange.Failures["Start-MigrationBatch"] = Refused("The connection to the server could not be completed, and the session has ended");

        var result = await Create(autoStart: true);

        Assert.Equal(MigrationService.BatchCreateOutcome.Partial, MigrationService.CreateOutcomeOf(result));
        Assert.False(result.Unconfirmed);
        Assert.StartsWith($"Partial: migration batch '{BatchName}' was created with 2 mailbox(es) but NOT started: The connection to the server could not be completed, and the session has ended. ",
            result.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ACreateWhoseEveryWriteWasAccepted_IsTheSuccessItWas()
    {
        var result = await Create(autoStart: true, autoComplete: true);

        Assert.True(result.Success, result.Message);
        Assert.Equal(MigrationService.BatchCreateOutcome.Created, MigrationService.CreateOutcomeOf(result));
        Assert.Equal($"Migration batch '{BatchName}' with 2 user(s) is in progress. Please monitor it in the portal.", result.Message);
        Assert.Null(result.AppliedRights);
        Assert.Equal([NameCheck, "New-MigrationBatch", $"Start-MigrationBatch {_exchange.BatchGuidOf(BatchName)}", $"Set-MigrationBatch -CompleteAfter {_exchange.BatchGuidOf(BatchName)}"], _exchange.CallList());
    }

    // Per mailbox: the one the protection check excluded is named as excluded, the one in the batch as in the batch that
    // exists and has not started.
    [Fact]
    public async Task APartialCreate_WithAnExcludedMailbox_NamesEachMailboxForWhatBecameOfIt()
    {
        _exchange.Protection = new Hashtable { ["*"] = "clear", [Second] = "protected" };
        _exchange.Failures["Start-MigrationBatch"] = Refused(Refusal);

        var result = await Create(autoStart: true);

        Assert.Equal(MigrationService.BatchCreateOutcome.Partial, MigrationService.CreateOutcomeOf(result));
        Assert.StartsWith($"Partial: migration batch '{BatchName}' was created with 1 mailbox(es) but NOT started: ", result.Message, StringComparison.Ordinal);
        Assert.Contains($"Users: {First}", result.Detail, StringComparison.Ordinal);
        Assert.DoesNotContain($"Users: {First}, {Second}", result.Detail, StringComparison.Ordinal);
        Assert.StartsWith($"{Second} - ", Assert.Single(result.ExcludedTargets!), StringComparison.Ordinal);
    }

    // ---- the page: the banner, the record, the mail ----------------------------------------------

    [Theory]
    [InlineData("CreateSingleMigrationBatch")]
    [InlineData("CreateMigrationBatch")]
    public async Task APartialCreate_IsShownRecordedAndMailedAsPartial(string handler)
    {
        _exchange.Failures["Start-MigrationBatch"] = Refused(Refusal);
        var (page, email, progress) = Page(handler, autoStart: true, autoComplete: true);

        await Call(page, handler);

        var result = Result(page, handler);
        Assert.False(result.Success);
        var text = page.RenderText();
        Assert.Contains($"{Warned} Partial: migration batch '{BatchName}' was created with 1 mailbox(es) but NOT started: {Refusal}.", text, StringComparison.Ordinal);
        Assert.Contains("The batch exists and has not started.", text, StringComparison.Ordinal);

        var row = BatchRow();
        Assert.Equal("Failed", row.GetProperty("result").GetString());
        Assert.Equal(BatchName, row.GetProperty("batchName").GetString());
        Assert.Equal("Partial", row.GetProperty("outcome").GetString());
        Assert.Equal(["Created"], row.GetProperty("stepsDone").EnumerateArray().Select(step => step.GetString()));
        Assert.StartsWith($"Partial: migration batch '{BatchName}' was created", row.GetProperty("error").GetString(), StringComparison.Ordinal);

        var mail = Assert.Single(email.Mails);
        Assert.Equal(("CreateMigrationBatch_ToCloud_PARTIAL", false, Ticket), (mail.Action, mail.Success, mail.Ticket));
        Assert.Equal(result.Message, mail.Error);

        // What was ticked and what became of it, in all three: the options as ticked, alone, would read as applied.
        const string applied = "Batch: created; AutoStart: requested, NOT applied; AutoComplete: requested, NOT applied";
        Assert.Equal(handler == "CreateSingleMigrationBatch"
            ? [$"Batch={BatchName}", $"Mailbox={First}", "Options requested=AutoStart:True AutoComplete:True", $"Applied={applied}"]
            : new[] { $"Batch={BatchName}", "Mailboxes=1 users, in a batch that exists and is not as requested", "Options requested=AutoStart:True AutoComplete:True", $"Applied={applied}" },
            mail.Rows);
        Assert.Equal((true, true), (row.GetProperty("autoStart").GetBoolean(), row.GetProperty("autoComplete").GetBoolean()));
        Assert.Equal(("created", "requested, NOT applied", "requested, NOT applied"),
            (row.GetProperty("batchCreated").GetString(), row.GetProperty("autoStartOutcome").GetString(), row.GetProperty("autoCompleteOutcome").GetString()));
        Assert.Contains("Batch: created\nAuto-Start: requested, NOT applied\nAuto-Complete: requested, NOT applied", result.Detail!.ReplaceLineEndings("\n"), StringComparison.Ordinal);
        Assert.DoesNotContain("Auto-Start: True", result.Detail, StringComparison.Ordinal);

        Assert.Equal((false, result.Message), Assert.Single(progress.Handles).Outcome);
    }

    // What the bulk mail says its mailboxes are in is what is known, and no more: a later write Exchange refused, a
    // later write whose answer was lost, the create's own answer lost - and a bare count for a create that succeeded or
    // made nothing.
    [Fact]
    public void TheBulkMailsCount_SaysOnlyWhatIsKnownOfTheBatch()
    {
        static PermissionResult Stopped(string[] done, string[]? unconfirmed) =>
            new() { Success = false, Message = "stopped", AppliedRights = done, UnconfirmedRights = unconfirmed };

        Assert.Equal("3 users, in a batch that exists and is not as requested", MigrationService.CreateMailboxesText(Stopped(["Created"], null), 3));
        Assert.Equal("3 users, in a batch that exists; whether it is as requested is not confirmed", MigrationService.CreateMailboxesText(Stopped(["Created"], ["Started"]), 3));
        Assert.Equal("3 users, in a batch that exists; whether it is as requested is not confirmed", MigrationService.CreateMailboxesText(Stopped(["Created", "Started"], ["AutoCompleteSet"]), 3));
        Assert.Equal("3 users, in a batch whose creation is not confirmed", MigrationService.CreateMailboxesText(Stopped([], ["Created"]), 3));
        Assert.Equal("3 users", MigrationService.CreateMailboxesText(PermissionResult.Ok("created"), 3));
        Assert.Equal("3 users", MigrationService.CreateMailboxesText(PermissionResult.Fail("refused"), 3));
    }

    // A create that succeeded says its options as it always did: they were applied.
    [Fact]
    public async Task ACreateThatSucceeded_SaysItsOptionsAsItAlwaysDid()
    {
        var (page, email, _) = Page("CreateMigrationBatch", autoStart: true, autoComplete: true);

        await Call(page, "CreateMigrationBatch");

        var result = Result(page, "CreateMigrationBatch");
        Assert.True(result.Success, result.Message);
        Assert.Equal([$"Batch={BatchName}", "Mailboxes=1 users", "Options=AutoStart:True AutoComplete:True"], Assert.Single(email.Mails).Rows);
        Assert.Contains("Auto-Start: True\nAuto-Complete: True", result.Detail!.ReplaceLineEndings("\n"), StringComparison.Ordinal);
        var row = BatchRow();
        Assert.False(row.TryGetProperty("autoStartOutcome", out _));
        Assert.False(row.TryGetProperty("batchCreated", out _));
    }

    [Theory]
    [InlineData("CreateSingleMigrationBatch")]
    [InlineData("CreateMigrationBatch")]
    public async Task ACreateWhoseStartIsUnknown_IsShownRecordedAndMailedAsUndetermined(string handler)
    {
        _exchange.Failures["Start-MigrationBatch"] = Dropped;
        var (page, email, progress) = Page(handler, autoStart: true);

        await Call(page, handler);

        var result = Result(page, handler);
        Assert.False(result.Success);
        Assert.Contains($"{Warned} Migration batch '{BatchName}' was created with 1 mailbox(es), but whether it started could not be confirmed", page.RenderText(), StringComparison.Ordinal);

        var row = BatchRow();
        Assert.Equal("Undetermined", row.GetProperty("result").GetString());
        Assert.Equal("Undetermined", row.GetProperty("outcome").GetString());
        Assert.Equal(["Started"], row.GetProperty("stepsUnconfirmed").EnumerateArray().Select(step => step.GetString()));
        Assert.Equal(result.Message, row.GetProperty("error").GetString());

        var mail = Assert.Single(email.Mails);
        Assert.Equal(("CreateMigrationBatch_ToCloud_UNCONFIRMED", false), (mail.Action, mail.Success));
        Assert.Equal(result.Message, mail.Error);
        Assert.Contains("Options requested=AutoStart:True AutoComplete:False", mail.Rows);
        Assert.Contains("Applied=Batch: created; AutoStart: requested, NOT confirmed; AutoComplete: not requested", mail.Rows);
        // Only an answer was lost: the batch may be exactly as requested, and the bulk mail's count does not say it is not.
        if (handler == "CreateMigrationBatch")
            Assert.Contains("Mailboxes=1 users, in a batch that exists; whether it is as requested is not confirmed", mail.Rows);
        Assert.Equal(("created", "requested, NOT confirmed", "not requested"),
            (row.GetProperty("batchCreated").GetString(), row.GetProperty("autoStartOutcome").GetString(), row.GetProperty("autoCompleteOutcome").GetString()));
        Assert.Contains("Batch: created\nAuto-Start: requested, NOT confirmed\nAuto-Complete: not requested", result.Detail!.ReplaceLineEndings("\n"), StringComparison.Ordinal);

        Assert.Equal((false, result.Message), Assert.Single(progress.Handles).Outcome);
    }

    [Theory]
    [InlineData("CreateSingleMigrationBatch")]
    [InlineData("CreateMigrationBatch")]
    public async Task ACreateExchangeRefused_IsShownRecordedAndMailedAsThePlainFailureItIs(string handler)
    {
        _exchange.Failures["New-MigrationBatch"] = Refused(Refusal);
        var (page, email, _) = Page(handler, autoStart: true);

        await Call(page, handler);

        Assert.Contains($"{RefusedMark} {Refusal}", page.RenderText(), StringComparison.Ordinal);
        var row = BatchRow();
        Assert.Equal("Failed", row.GetProperty("result").GetString());
        Assert.False(row.TryGetProperty("outcome", out _));
        // The create was sent: its record is not a refusal before a write, and its mail has no "nothing was sent" row.
        Assert.False(row.TryGetProperty("mutationAttempted", out _));
        Assert.False(row.TryGetProperty("refusedAt", out _));
        var mail = Assert.Single(email.Mails);
        Assert.Equal("CreateMigrationBatch_ToCloud", mail.Action);
        Assert.Contains("Options=AutoStart:True AutoComplete:False", mail.Rows);
        Assert.DoesNotContain(mail.Rows, line => line.StartsWith("Applied=", StringComparison.Ordinal));
    }

    // The create's own answer lost, at the page: filed Undetermined with nothing done and the create itself unconfirmed,
    // and the mailboxes counted as in a batch whose creation is not confirmed.
    [Theory]
    [InlineData("CreateSingleMigrationBatch")]
    [InlineData("CreateMigrationBatch")]
    public async Task ACreateWhoseOwnAnswerIsLost_IsShownRecordedAndMailedAsUndetermined_WithNothingDone(string handler)
    {
        _exchange.Failures["New-MigrationBatch"] = Dropped;
        var (page, email, progress) = Page(handler, autoStart: true);

        await Call(page, handler);

        var result = Result(page, handler);
        Assert.False(result.Success);
        Assert.Contains($"{Warned} Whether migration batch '{BatchName}' was created could not be confirmed", page.RenderText(), StringComparison.Ordinal);

        var row = BatchRow();
        Assert.Equal("Undetermined", row.GetProperty("result").GetString());
        Assert.Equal("Undetermined", row.GetProperty("outcome").GetString());
        Assert.Empty(row.GetProperty("stepsDone").EnumerateArray());
        Assert.Equal(["Created"], row.GetProperty("stepsUnconfirmed").EnumerateArray().Select(step => step.GetString()));
        Assert.Equal(("NOT confirmed created", "requested, NOT applied", "not requested"),
            (row.GetProperty("batchCreated").GetString(), row.GetProperty("autoStartOutcome").GetString(), row.GetProperty("autoCompleteOutcome").GetString()));
        Assert.Equal(result.Message, row.GetProperty("error").GetString());

        var mail = Assert.Single(email.Mails);
        Assert.Equal(("CreateMigrationBatch_ToCloud_UNCONFIRMED", false), (mail.Action, mail.Success));
        const string applied = "Applied=Batch: NOT confirmed created; AutoStart: requested, NOT applied; AutoComplete: not requested";
        Assert.Equal(handler == "CreateSingleMigrationBatch"
            ? [$"Batch={BatchName}", $"Mailbox={First}", "Options requested=AutoStart:True AutoComplete:False", applied]
            : new[] { $"Batch={BatchName}", "Mailboxes=1 users, in a batch whose creation is not confirmed", "Options requested=AutoStart:True AutoComplete:False", applied },
            mail.Rows);

        Assert.Equal((false, result.Message), Assert.Single(progress.Handles).Outcome);
    }

    // ---- a create that throws before anything is sent --------------------------------------------

    // The pool cannot sign in: the create's call throws before any write. The banner is the cause's own words, as it
    // was; the attempt is recorded and mailed, as a batch or mailbox action's throw is.
    [Theory]
    [InlineData("CreateSingleMigrationBatch")]
    [InlineData("CreateMigrationBatch")]
    public async Task ACreateThatThrowsBeforeAnythingIsSent_IsRecordedAndMailed_AsNothingWritten(string handler)
    {
        const string cause = "the Exchange Online sign-in could not be completed";
        var (page, email, progress) = Page(handler, autoStart: true, connects: false);

        await Call(page, handler);

        var result = Result(page, handler);
        Assert.False(result.Success);
        Assert.Equal(cause, result.Message);
        Assert.Empty(_exchange.CallList());

        const string error = $"Nothing was written: the create failed before anything was sent to Exchange: {cause}.";
        var row = BatchRow();
        Assert.Equal("Failed", row.GetProperty("result").GetString());
        Assert.Equal(BatchName, row.GetProperty("batchName").GetString());
        Assert.Equal(error, row.GetProperty("error").GetString());
        Assert.False(row.GetProperty("mutationAttempted").GetBoolean());

        var mail = Assert.Single(email.Mails);
        Assert.Equal(("CreateMigrationBatch_ToCloud", false, Ticket, error), (mail.Action, mail.Success, mail.Ticket, mail.Error));
        Assert.Equal(
            [$"Batch={BatchName}", handler == "CreateSingleMigrationBatch" ? $"Mailbox={First}" : "Mailboxes=1 users",
                "Options requested=AutoStart:True AutoComplete:False", "Applied=Nothing: nothing was sent to Exchange"],
            mail.Rows);

        Assert.Equal((false, cause), Assert.Single(progress.Handles).Outcome);
    }

    // ---- a create that throws once a write may have been sent ------------------------------------

    // A log that fails when an error is written to it. The service's own writes never throw out of it - each failure
    // is made a result where it happens - so this is what does: the write fails, the service logs that, the log fails.
    private sealed class FailingLog : Microsoft.Extensions.Logging.ILogger<MigrationService>
    {
        public const string Failure = "the log could not be written";

        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => null;

        public bool IsEnabled(Microsoft.Extensions.Logging.LogLevel logLevel) => true;

        public void Log<TState>(Microsoft.Extensions.Logging.LogLevel logLevel, Microsoft.Extensions.Logging.EventId eventId, TState state,
            Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (logLevel == Microsoft.Extensions.Logging.LogLevel.Error)
                throw new InvalidOperationException(Failure + ".");
        }
    }

    // The create's call throws AFTER New-MigrationBatch was sent. The handler's catch used to show a plain red failure
    // while the record was filed Undetermined. The page now says what the record says: a warning, that the outcome is
    // not known, with what was ticked and that none of it is confirmed - in the banner, the record and the mail.
    [Theory]
    [InlineData("CreateSingleMigrationBatch")]
    [InlineData("CreateMigrationBatch")]
    public async Task ACreateThatThrowsOnceAWriteMayHaveBeenSent_IsShownRecordedAndMailedAsUndetermined(string handler)
    {
        _exchange.Failures["New-MigrationBatch"] = Refused(Refusal);
        var (page, email, progress) = Page(handler, autoStart: true, logger: new FailingLog(), clock: () => Attempt);

        await Call(page, handler);

        // The write was sent, and the throw is the log's: nothing was sent after it.
        Assert.Equal([NameCheck, "New-MigrationBatch"], _exchange.CallList());

        // The same time and count the other unknown-create messages give: the minute the create was sent, the mailboxes
        // it was sent with, and that the name was free when it was checked.
        var result = Result(page, handler);
        var message = $"Whether migration batch '{BatchName}' was created, and how far the create got, could not be confirmed: {FailingLog.Failure}. "
            + "No batch of that name existed when it was checked just before the create was sent. "
            + $"Look for it in Migration Status before creating it again. {HowToTell("the 1 mailbox(es) of this attempt")} "
            + "If it is this one, check it against what was asked for - started - and put right what is missing, or delete it.";
        Assert.False(result.Success);
        Assert.Equal(message, result.Message);
        Assert.Equal(MigrationService.BatchCreateOutcome.Undetermined, MigrationService.CreateOutcomeOf(result));
        Assert.Contains($"{Warned} {message}", page.RenderText(), StringComparison.Ordinal);
        Assert.DoesNotContain(RefusedMark, page.RenderText(), StringComparison.Ordinal);

        var row = BatchRow();
        Assert.Equal("Undetermined", row.GetProperty("result").GetString());
        Assert.Equal("Undetermined", row.GetProperty("outcome").GetString());
        Assert.Equal(message, row.GetProperty("error").GetString());
        Assert.Empty(row.GetProperty("stepsDone").EnumerateArray());
        Assert.Equal(["Created", "Started"], row.GetProperty("stepsUnconfirmed").EnumerateArray().Select(step => step.GetString()));
        Assert.Equal(("NOT confirmed created", "requested, NOT confirmed", "not requested"),
            (row.GetProperty("batchCreated").GetString(), row.GetProperty("autoStartOutcome").GetString(), row.GetProperty("autoCompleteOutcome").GetString()));

        var mail = Assert.Single(email.Mails);
        Assert.Equal(("CreateMigrationBatch_ToCloud_UNCONFIRMED", false, Ticket, message), (mail.Action, mail.Success, mail.Ticket, mail.Error));
        const string applied = "Applied=Batch: NOT confirmed created; AutoStart: requested, NOT confirmed; AutoComplete: not requested";
        Assert.Equal(handler == "CreateSingleMigrationBatch"
            ? [$"Batch={BatchName}", $"Mailbox={First}", "Options requested=AutoStart:True AutoComplete:False", applied]
            : new[] { $"Batch={BatchName}", "Mailboxes=1 users, in a batch whose creation is not confirmed", "Options requested=AutoStart:True AutoComplete:False", applied },
            mail.Rows);

        Assert.Equal((false, message), Assert.Single(progress.Handles).Outcome);
    }

    // The throw comes after a create Exchange CONFIRMED and a start it refused. What the create recorded stays: the
    // batch is created - never "NOT confirmed created" - and only what came after it is unconfirmed.
    [Theory]
    [InlineData("CreateSingleMigrationBatch")]
    [InlineData("CreateMigrationBatch")]
    public async Task AThrowAfterAConfirmedCreate_KeepsTheBatchCreated_AndLeavesOnlyTheRestUnconfirmed(string handler)
    {
        _exchange.Failures["Start-MigrationBatch"] = Refused(Refusal);
        var (page, email, _) = Page(handler, autoStart: true, autoComplete: true, logger: new FailingLog());

        await Call(page, handler);

        Assert.Equal([NameCheck, "New-MigrationBatch", $"Start-MigrationBatch {_exchange.BatchGuidOf(BatchName)}"], _exchange.CallList());
        var result = Result(page, handler);
        const string message = $"Migration batch '{BatchName}' was created with 1 mailbox(es), but how far the create got after that could not be confirmed: {FailingLog.Failure}. "
            + "The batch exists. Check it in Migration Status against what was asked for - started, and set to complete by itself - and put right what is missing. Do not create it again.";
        Assert.Equal(message, result.Message);
        Assert.Contains($"{Warned} {message}", page.RenderText(), StringComparison.Ordinal);
        Assert.Contains($"Users: {First}", result.Detail, StringComparison.Ordinal);

        var row = BatchRow();
        Assert.Equal(("Undetermined", "Undetermined"), (row.GetProperty("result").GetString(), row.GetProperty("outcome").GetString()));
        Assert.Equal(["Created"], row.GetProperty("stepsDone").EnumerateArray().Select(step => step.GetString()));
        Assert.Equal(["Started", "AutoCompleteSet"], row.GetProperty("stepsUnconfirmed").EnumerateArray().Select(step => step.GetString()));
        Assert.Equal(("created", "requested, NOT confirmed", "requested, NOT confirmed"),
            (row.GetProperty("batchCreated").GetString(), row.GetProperty("autoStartOutcome").GetString(), row.GetProperty("autoCompleteOutcome").GetString()));

        var mail = Assert.Single(email.Mails);
        Assert.Contains("Applied=Batch: created; AutoStart: requested, NOT confirmed; AutoComplete: requested, NOT confirmed", mail.Rows);
        if (handler == "CreateMigrationBatch")
            Assert.Contains("Mailboxes=1 users, in a batch that exists; whether it is as requested is not confirmed", mail.Rows);
    }

    // An exclusion is never silent, a throw or not: a bulk create of two with one protected mailbox left out, whose
    // call throws once sent, still files the exclusion, says it in the mail, and counts the one mailbox that was sent.
    [Fact]
    public async Task AThrowOnceSent_KeepsTheExclusions_AndCountsWhatWasSent()
    {
        _exchange.Protection = new Hashtable { ["*"] = "clear", [Second] = "protected" };
        _exchange.Failures["New-MigrationBatch"] = Refused(Refusal);
        var (page, email, _) = Page("CreateMigrationBatch", autoStart: false, logger: new FailingLog(), clock: () => Attempt);
        Field("bulkResult").SetValue(page, new MigrationBatchResult
        {
            BatchName = "wave",
            Success = true,
            TotalUsers = 2,
            EligibleUsers = 2,
            EligibilityResults =
            [
                new MigrationEligibilityResult { EmailAddress = First, Status = MigrationStatus.Eligible },
                new MigrationEligibilityResult { EmailAddress = Second, Status = MigrationStatus.Eligible },
            ],
        });

        await Call(page, "CreateMigrationBatch");

        var result = Result(page, "CreateMigrationBatch");
        Assert.Equal(MigrationService.BatchCreateOutcome.Undetermined, MigrationService.CreateOutcomeOf(result));
        Assert.StartsWith($"{Second} - ", Assert.Single(result.ExcludedTargets!), StringComparison.Ordinal);
        Assert.Contains(HowToTell("the 1 mailbox(es) of this attempt"), result.Message, StringComparison.Ordinal);

        var excluded = Assert.Single(_exchange.AuditEvents(), e => e.GetProperty("action").GetString() == "CreateMigrationBatch_ToCloud_ProtectedExclusion");
        Assert.StartsWith($"{Second} - ", excluded.GetProperty("target").GetString(), StringComparison.Ordinal);

        var mail = Assert.Single(email.Mails);
        Assert.Contains("Mailboxes=1 users, in a batch whose creation is not confirmed", mail.Rows);
        Assert.Contains(mail.Rows, line => line.StartsWith("Options requested=AutoStart:False AutoComplete:False | EXCLUDED (not migrated): ", StringComparison.Ordinal)
            && line.Contains(Second, StringComparison.Ordinal));
    }

    // What a throw once sent leaves is what the create recorded: the steps it recorded as accepted stay done, the rest
    // that was asked for is unconfirmed, and a create every step of which was accepted is the success it was.
    [Fact]
    public void AThrowOnceSent_SaysWhatTheCreateRecorded()
    {
        static MigrationService.BatchCreateProgress Recorded(params MigrationService.BatchCreateStep[] done)
        {
            var progress = new MigrationService.BatchCreateProgress { SentAtUtc = Attempt };
            progress.Done.AddRange(done);
            return progress;
        }

        var thrown = new InvalidOperationException("the pipeline was torn down.");

        var nothing = MigrationService.CreateThrewOnceSent(thrown, BatchName, autoStart: true, autoComplete: false, Recorded(), mailboxes: 3);
        Assert.Equal($"Whether migration batch '{BatchName}' was created, and how far the create got, could not be confirmed: the pipeline was torn down. "
            + $"Look for it in Migration Status before creating it again. {HowToTell("the 3 mailbox(es) of this attempt")} "
            + "If it is this one, check it against what was asked for - started - and put right what is missing, or delete it.", nothing.Message);
        Assert.Empty(nothing.AppliedRights!);
        Assert.Equal(["Created", "Started"], nothing.UnconfirmedRights);

        var created = MigrationService.CreateThrewOnceSent(thrown, BatchName, autoStart: true, autoComplete: true,
            Recorded(MigrationService.BatchCreateStep.Created, MigrationService.BatchCreateStep.Started), mailboxes: 3);
        Assert.Equal($"Migration batch '{BatchName}' was created with 3 mailbox(es) and told to start, but how far the create got after that could not be confirmed: the pipeline was torn down. "
            + "The batch exists. Check it in Migration Status against what was asked for - set to complete by itself - and put right what is missing. Do not create it again.", created.Message);
        Assert.Equal(["Created", "Started"], created.AppliedRights);
        Assert.Equal(["AutoCompleteSet"], created.UnconfirmedRights);
        Assert.Equal(MigrationService.BatchCreateOutcome.Undetermined, MigrationService.CreateOutcomeOf(created));

        var everything = MigrationService.CreateThrewOnceSent(thrown, BatchName, autoStart: true, autoComplete: false,
            Recorded(MigrationService.BatchCreateStep.Created, MigrationService.BatchCreateStep.Started), mailboxes: 3, createdMessage: () => "The batch is in progress.");
        Assert.True(everything.Success);
        Assert.Equal("The batch is in progress. Exchange accepted every write; the create's call then failed (the pipeline was torn down). The batch exists: do not create it again.", everything.Message);
    }

    // With nothing recorded - the page's own catch has no record of the create's steps - what is asked to be checked is
    // what was ticked, and each ticked option is unconfirmed beside the batch itself.
    [Theory]
    [InlineData(true, true, " - started, and set to complete by itself -", new[] { "Created", "Started", "AutoCompleteSet" })]
    [InlineData(false, true, " - set to complete by itself -", new[] { "Created", "AutoCompleteSet" })]
    [InlineData(false, false, "", new[] { "Created" })]
    public void AThrowOnceAWriteMayHaveBeenSent_LeavesTheBatchAndEachTickedOptionUnconfirmed(bool autoStart, bool autoComplete, string askedFor, string[] unconfirmed)
    {
        var result = MigrationService.CreateThrewOnceSent(new InvalidOperationException("the pipeline was torn down."), BatchName, autoStart, autoComplete);

        Assert.Equal($"Whether migration batch '{BatchName}' was created, and how far the create got, could not be confirmed: the pipeline was torn down. "
            + "Look for it in Migration Status before creating it again. "
            + "A batch listed under that name is this one only if it was created at the time of this attempt and holds the mailboxes of this attempt; "
            + "one that was already there before this attempt is not this one, and must not be started or deleted on the strength of this message. "
            + $"If it is this one, check it against what was asked for{askedFor} and put right what is missing, or delete it.", result.Message);
        Assert.Empty(result.AppliedRights!);
        Assert.Equal(unconfirmed, result.UnconfirmedRights);
    }

    // A throw before anything was sent is "nothing was written", in the cause's own words.
    [Fact]
    public void AThrowBeforeAnythingWasSent_IsRecordedAsNothingWritten()
    {
        var notSent = MigrationService.CreateNeverSentRecord(new PermissionWriteNotSubmittedException(new InvalidOperationException("no connection could be had.")));

        Assert.Equal("Nothing was written: the create failed before anything was sent to Exchange: no connection could be had.", notSent);
    }

    // The service says which it is: a throw before New-MigrationBatch is sent leaves as "not submitted".
    [Fact]
    public async Task TheService_SaysAThrowBeforeAnyWrite_WasNeverSent()
    {
        var service = _exchange.Service(connects: false);

        await Assert.ThrowsAsync<PermissionWriteNotSubmittedException>(() =>
            service.CreateMigrationBatchAsync(MigrationDirection.ToCloud, [First], BatchName, autoStart: true, autoComplete: false, Operator, GrantedCreate()));
    }

    private JsonElement BatchRow() =>
        Assert.Single(_exchange.AuditEvents(), e => e.GetProperty("category").GetString() == "MigrationBatch");

    private static PermissionResult Result(RenderableMigration page, string handler) =>
        Assert.IsType<PermissionResult>(Field(handler == "CreateSingleMigrationBatch" ? "singleCreateResult" : "createResult").GetValue(page));

    // The page with one eligible mailbox checked, on the tab the handler belongs to, its options set.
    private (RenderableMigration Page, RecordingEmail Email, RecordingProgress Progress) Page(string handler, bool autoStart, bool autoComplete = false, bool connects = true,
        Microsoft.Extensions.Logging.ILogger<MigrationService>? logger = null, Func<DateTime>? clock = null)
    {
        var email = _exchange.Email();
        var progress = new RecordingProgress();
        var service = _exchange.Service(connects, logger);
        if (clock is not null)
            service.UtcNow = clock;
        var page = _exchange.Page(service);
        MigrationClickActor.GiveTheCircuitNoAddress(page);
        Set(page, "Email", email);
        Set(page, "Progress", progress);
        var eligible = new MigrationEligibilityResult { EmailAddress = First, Status = MigrationStatus.Eligible };
        if (handler == "CreateSingleMigrationBatch")
        {
            Field("tabIndex").SetValue(page, 0);
            Field("singleResult").SetValue(page, eligible);
            Field("singleTicketNumber").SetValue(page, Ticket);
            Field("singleMigrationDirection").SetValue(page, MigrationDirection.ToCloud);
            Field("singleBatchName").SetValue(page, BatchName);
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
                TotalUsers = 1,
                EligibleUsers = 1,
                EligibilityResults = [eligible],
            });
            Field("bulkTicketNumber").SetValue(page, Ticket);
            Field("migrationDirection").SetValue(page, MigrationDirection.ToCloud);
            Field("bulkBatchName").SetValue(page, BatchName);
            Field("bulkAutoStart").SetValue(page, autoStart);
            Field("bulkAutoComplete").SetValue(page, autoComplete);
        }

        return (page, email, progress);
    }
}
