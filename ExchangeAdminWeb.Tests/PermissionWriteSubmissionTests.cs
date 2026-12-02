using System.Management.Automation;
using System.Text;
using ExchangeAdminWeb.Models;
using ExchangeAdminWeb.Services;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;

namespace ExchangeAdminWeb.Tests;

/// <summary>
/// aud-a76: the Mailbox Permissions and Calendar Permissions writes say when a failure came before their command was sent to
/// Exchange - a <see cref="PermissionWriteNotSubmittedException"/> - so their pages file it Failed, nothing written, and keep
/// Undetermined for a failure after the command was sent.
/// </summary>
/// <remarks>
/// The tracker itself; then the eight writes over <see cref="ExchangeWriteHarness"/> - a pool whose connect throws, a
/// <c>ConnectOnPrem</c> that throws, a remote command that fails once sent; then the bulk loops, which read a throw's message
/// alone. Nothing here reaches Exchange or a directory.
/// </remarks>
public sealed class PermissionWriteSubmissionTests : IDisposable
{
    private const string Typed = "shared";
    private const string Trustee = "jdoe@contoso.test";
    private static readonly Guid Checked = Guid.Parse("0d0d0d0d-1111-4222-8333-444444444444");

    private readonly ExchangeWriteHarness _h = new();

    public PermissionWriteSubmissionTests() => _h.AddMailbox("shared@contoso.test", Checked);

    public void Dispose() => _h.Dispose();

    /// <summary>The trustee holds an entry on the calendar, as Exchange requires of a permission that is set by itself or removed.</summary>
    private void TheTrusteeHoldsAnEntry() => _h.HoldsACalendarEntry(Trustee, BoundAccount); // under what each side's commands name them by

    // ---- the tracker ---------------------------------------------------------------------------------------------------

    [Fact]
    public async Task AThrowBeforeTheMark_IsNotSubmitted_WithItsCauseInside_InItsCausesMessage()
    {
        // A faulted step - a refused borrow as the pool hands it back - and a step that throws before it returns a task at
        // all: neither reached the mark, so neither can have written.
        var cause = new InvalidOperationException("the borrow was refused");

        var faulted = await Assert.ThrowsAsync<PermissionWriteNotSubmittedException>(
            () => new PermissionWriteSubmission().TrackAsync(() => Task.FromException<PermissionResult>(cause)));
        var thrown = await Assert.ThrowsAsync<PermissionWriteNotSubmittedException>(
            () => new PermissionWriteSubmission().TrackAsync<PermissionResult>(() => throw cause));

        Assert.All(new[] { faulted, thrown }, notSent =>
        {
            Assert.Same(cause, notSent.InnerException);
            Assert.Equal(cause.Message, notSent.Message);
        });
    }

    [Fact]
    public async Task AThrowOnceMarked_GoesOutAsItIs_AndAResultGoesThrough()
    {
        var cause = new InvalidOperationException("the session was lost during the write");
        var submission = new PermissionWriteSubmission();

        var thrown = await Assert.ThrowsAsync<InvalidOperationException>(() => submission.TrackAsync<PermissionResult>(() =>
        {
            submission.Submitting();
            throw cause;
        }));
        var result = await new PermissionWriteSubmission().TrackAsync(() => Task.FromResult(PermissionResult.Ok()));

        Assert.Same(cause, thrown);
        Assert.True(submission.Submitted);
        Assert.True(result.Success);
    }

    // ---- the eight writes ----------------------------------------------------------------------------------------------

    public static TheoryData<string> CloudWrites =>
        ["AddMailboxPermissions", "RemoveMailboxPermissions", "SetCalendarPermission", "RemoveCalendarPermission"];

    public static TheoryData<string> OnPremWrites =>
        ["AddMailboxPermissionsOnPrem", "RemoveMailboxPermissionsOnPrem", "SetCalendarPermissionOnPrem", "RemoveCalendarPermissionOnPrem"];

    /// <summary>A pool whose every connect throws <paramref name="failure"/>: no session can be had.</summary>
    private ExoConnectionPool PoolThatCannotConnect(Exception failure) =>
        new(_h.Config, _h.ModuleConfig, _h.Enablement, NullLogger<ExoConnectionPool>.Instance, _h.Trace, (_, _, _) => throw failure);

    private MailboxPermissionService MailboxService(ExoConnectionPool pool) =>
        new(pool, null!, NullLogger<MailboxPermissionService>.Instance, _h.Config, null!, _h.Trace) { ReadBackPause = _ => { } }; // no test sleeps between read-backs

    private CalendarPermissionService CalendarService(ExoConnectionPool pool) =>
        new(pool, null!, NullLogger<CalendarPermissionService>.Instance, _h.Config, null!, _h.Trace);

    private Task<PermissionResult> Cloud(string write, ExoConnectionPool pool)
    {
        var validated = ExchangeWriteHarness.Validated(Checked);
        return write switch
        {
            "AddMailboxPermissions" => MailboxService(pool).AddMailboxPermissionsAsync(Typed, validated, Trustee, fullAccess: true, sendAs: true, autoMapping: false, authority: WriteAuthorityStandIn.Allowing()),
            "RemoveMailboxPermissions" => MailboxService(pool).RemoveMailboxPermissionsAsync(Typed, validated, Trustee, fullAccess: true, sendAs: true, authority: WriteAuthorityStandIn.Allowing()),
            "SetCalendarPermission" => CalendarService(pool).SetCalendarPermissionAsync(Typed, validated, Trustee, CalendarAccessRight.Reviewer, authority: WriteAuthorityStandIn.Allowing()),
            _ => CalendarService(pool).RemoveCalendarPermissionAsync(Typed, validated, Trustee, authority: WriteAuthorityStandIn.Allowing()),
        };
    }

    /// <summary>The on-premises Mailbox Permissions writes: the harness's credential, and its session unless the connect throws.</summary>
    private sealed class OnPremMailbox(ExchangeWriteHarness h, Exception? connectFailure)
        : MailboxPermissionService(h.Pool, null!, NullLogger<MailboxPermissionService>.Instance, h.Config, null!, h.Trace)
    {
        protected override Task<(string username, string password, string domain)?> GetModuleCredentialsAsync(string purpose, CancellationToken cancellationToken) =>
            Task.FromResult<(string username, string password, string domain)?>(("svc", "secret", "CONTOSO"));

        protected override void ConnectOnPrem(PowerShell ps, string username, string password, string domain, int maxRetries = 3, CancellationToken cancellationToken = default)
        {
            if (connectFailure is not null)
                throw connectFailure;
            h.DefineOnPremSession(ps);
        }
    }

    /// <summary>The on-premises Calendar Permissions writes, as <see cref="OnPremMailbox"/>.</summary>
    private sealed class OnPremCalendar(ExchangeWriteHarness h, Exception? connectFailure)
        : CalendarPermissionService(h.Pool, null!, NullLogger<CalendarPermissionService>.Instance, h.Config, null!, h.Trace)
    {
        protected override Task<(string username, string password, string domain)?> GetModuleCredentialsAsync(string purpose, CancellationToken cancellationToken) =>
            Task.FromResult<(string username, string password, string domain)?>(("svc", "secret", "CONTOSO"));

        protected override void ConnectOnPrem(PowerShell ps, string username, string password, string domain, int maxRetries = 3, CancellationToken cancellationToken = default)
        {
            if (connectFailure is not null)
                throw connectFailure;
            h.DefineOnPremSession(ps);
        }
    }

    private Task<PermissionResult> OnPrem(string write, Exception? connectFailure = null)
    {
        var validated = ExchangeWriteHarness.Validated(Checked);
        var bound = OnPremGrantee.Bound("6b6b6b6b-eeee-4fff-8aaa-bbbbbbbbbbbb"); // the account the trustee was bound to: what each command names
        return write switch
        {
            "AddMailboxPermissionsOnPrem" => new OnPremMailbox(_h, connectFailure).AddMailboxPermissionsOnPremAsync(Typed, validated, Trustee, fullAccess: true, sendAs: true, onPremGrantee: bound, authority: WriteAuthorityStandIn.Allowing()),
            "RemoveMailboxPermissionsOnPrem" => new OnPremMailbox(_h, connectFailure).RemoveMailboxPermissionsOnPremAsync(Typed, validated, Trustee, fullAccess: true, sendAs: true, onPremGrantee: bound, authority: WriteAuthorityStandIn.Allowing()),
            "SetCalendarPermissionOnPrem" => new OnPremCalendar(_h, connectFailure).SetCalendarPermissionOnPremAsync(Typed, validated, Trustee, "Reviewer", onPremGrantee: bound, authority: WriteAuthorityStandIn.Allowing()),
            _ => new OnPremCalendar(_h, connectFailure).RemoveCalendarPermissionOnPremAsync(Typed, validated, Trustee, onPremGrantee: bound, authority: WriteAuthorityStandIn.Allowing()),
        };
    }

    [Theory]
    [MemberData(nameof(CloudWrites))]
    public async Task ACloudWriteWhoseConnectionCannotBeHad_SaysNothingWasSent(string write)
    {
        // The borrow - here its connect - is the one throw a cloud write lets out, and it comes before any command.
        var failure = new InvalidOperationException("the connect was refused");
        using var pool = PoolThatCannotConnect(failure);

        var notSent = await Assert.ThrowsAsync<PermissionWriteNotSubmittedException>(() => Cloud(write, pool));

        Assert.Same(failure, notSent.InnerException);
        Assert.Equal(failure.Message, notSent.Message);
        Assert.Empty(_h.Calls);
    }

    [Theory]
    [MemberData(nameof(OnPremWrites))]
    public async Task AnOnPremWriteWhoseConnectFails_SaysNothingWasSent(string write)
    {
        var failure = new InvalidOperationException("the on-premises session could not be opened");

        var notSent = await Assert.ThrowsAsync<PermissionWriteNotSubmittedException>(() => OnPrem(write, failure));

        Assert.Same(failure, notSent.InnerException);
        Assert.Equal(failure.Message, notSent.Message);
        Assert.Empty(_h.CallsTo("Invoke-Command"));
    }

    [Theory]
    [InlineData("SetCalendarPermissionOnPrem", "Add-MailboxFolderPermission")]
    [InlineData("RemoveCalendarPermissionOnPrem", "Remove-MailboxFolderPermission")]
    public async Task AnOnPremCalendarWrite_ExchangeRefuses_IsAFailedResult_NotAThrow(string write, string command)
    {
        // aud-a70 (12). aud-a76's case: the one Invoke-Command let out what its remote command threw, and the page filed a write
        // Exchange refused as one that could not be confirmed. Exchange answered: the write is a failed result, as Mailbox
        // Permissions' TryRightOnPrem makes one, in the command's own words. The set falls back to an add - on Exchange's
        // answer that the user holds no entry, in a command of its own (sweep item 23) - which fails too.
        _h.Failures["Set-MailboxFolderPermission"] = "There is no existing permission entry found for user: jdoe.";
        _h.Failures[command] = ExchangeWriteHarness.RefusedOnPrem("the remote command failed");

        var result = await OnPrem(write);

        Assert.False(result.Success);
        Assert.False(result.Unconfirmed);
        Assert.Equal($"Failed on {Typed} calendar (on-premises): the remote command failed.", result.Message);
        // The folder read, the Set, and for a grant its Add (sweep item 23).
        Assert.Equal(write == "SetCalendarPermissionOnPrem" ? 3 : 2, _h.CallsTo("Invoke-Command").Count);
        Assert.Single(_h.CallsTo(command));
    }

    // ---- aud-a70 (14): a write that fails once sent reads as what failed - Exchange's answer, or its session ------------------

    /// <summary>What a session that drops mid-command throws in Exchange Online: words the pool reads as a dead session.</summary>
    private const string SessionLost = "the session to Exchange Online was lost";

    /// <summary>What a session that breaks on premises says: none of the words a connection error is read by.</summary>
    private const string TransportFailure = "Processing data from remote server failed";

    [Theory]
    [InlineData("AddMailboxPermissions", "Add-RecipientPermission", "granted")]
    [InlineData("RemoveMailboxPermissions", "Remove-RecipientPermission", "removed")]
    public async Task ACloudMailboxRight_WhoseSessionFailsOnceSent_IsUnconfirmed_AndTheRightThatTookStands(string write, string command, string verb)
    {
        // TryRight filed a right whose command was sent and whose session then dropped as Failed, though its outcome is unknown.
        _h.Failures[command] = SessionLost;

        var result = await Cloud(write, _h.Pool);

        Assert.False(result.Success);
        Assert.Equal(new[] { "FullAccess" }, result.AppliedRights!);
        Assert.Equal(new[] { "SendAs" }, result.UnconfirmedRights!);
        Assert.Equal($"{char.ToUpperInvariant(verb[0])}{verb[1..]} FullAccess on {Typed}. Whether SendAs was {verb} on {Typed} could not be confirmed: {SessionLost}. Check the permissions before trying again.",
            result.Message);
        Assert.Single(_h.CallsTo(command));
    }

    [Theory]
    [InlineData("the trustee is not valid")]
    [InlineData("You must call Connect-ExchangeOnline before calling any other cmdlet.")]
    public async Task ACloudMailboxRight_ExchangeRefuses_OrThatMeetsThePreFlightError_IsFailed_AsBefore(string failure)
    {
        // Exchange's refusal is a known outcome; the pre-flight error proves no cmdlet ran. Neither is unconfirmed.
        _h.Failures["Add-RecipientPermission"] = failure == PreFlight ? failure : ExchangeWriteHarness.Refused(failure);

        var result = await Cloud("AddMailboxPermissions", _h.Pool);

        Assert.False(result.Success);
        Assert.False(result.Unconfirmed);
        Assert.StartsWith($"Partial: granted FullAccess on {Typed}. Failed: SendAs: {failure}", result.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("SetCalendarPermission")]
    [InlineData("RemoveCalendarPermission")]
    public async Task ACloudCalendarWrite_WhoseSessionFailsOnceSent_IsUnconfirmed(string write)
    {
        // RunAsync made the dropped session a failed result, filed Failed though the write may have taken.
        _h.Failures["Set-MailboxFolderPermission"] = SessionLost;
        _h.Failures["Add-MailboxFolderPermission"] = SessionLost;
        _h.Failures["Remove-MailboxFolderPermission"] = SessionLost;

        var result = await Cloud(write, _h.Pool);

        Assert.False(result.Success);
        Assert.Equal(new[] { CalendarPermissionService.CalendarRight }, result.UnconfirmedRights!);
        Assert.Contains($"could not be confirmed: {SessionLost}. Check the permissions before trying again.", result.Message, StringComparison.Ordinal);
    }

    // ---- kd-43: a cloud Calendar set adds only after Exchange answers that there is no entry to set ------------------------

    private const string NoEntry = "There is no existing permission entry found for user: jdoe@contoso.test.";
    private const string PreFlight = "You must call Connect-ExchangeOnline before calling any other cmdlet.";

    [Fact]
    public async Task ACloudCalendarSet_WhoseSessionDropsOnceSent_IsUnconfirmed_AndNoAddIsSent()
    {
        // The Set was sent and its session dropped before Exchange answered. The catch sent the Add fallback on the dead
        // session, which met the pre-flight error, and the outcome read that as "nothing ran": filed Failed.
        _h.Failures["Set-MailboxFolderPermission"] = SessionLost;
        _h.Failures["Add-MailboxFolderPermission"] = PreFlight;

        var result = await Cloud("SetCalendarPermission", _h.Pool);

        Assert.False(result.Success);
        Assert.Equal(new[] { CalendarPermissionService.CalendarRight }, result.UnconfirmedRights!);
        Assert.Contains($"could not be confirmed: {SessionLost}", result.Message, StringComparison.Ordinal);
        Assert.Single(_h.CallsTo("Set-MailboxFolderPermission"));
        Assert.Empty(_h.CallsTo("Add-MailboxFolderPermission"));
    }

    [Fact]
    public async Task ACloudCalendarSet_ThatExchangeAnswersHasNoEntry_AddsOne()
    {
        _h.Failures["Set-MailboxFolderPermission"] = NoEntry;

        var result = await Cloud("SetCalendarPermission", _h.Pool);

        Assert.True(result.Success, result.Message);
        Assert.Single(_h.CallsTo("Add-MailboxFolderPermission"));
    }

    [Fact]
    public async Task ACloudCalendarSet_ThatExchangeRefusesOtherwise_IsFailed_AndNoAddIsSent()
    {
        // Any refusal but "no entry" is the write's own answer: an Add would meet it too.
        _h.Failures["Set-MailboxFolderPermission"] = ExchangeWriteHarness.Refused("The user isn't valid for this folder.");

        var result = await Cloud("SetCalendarPermission", _h.Pool);

        Assert.False(result.Success);
        Assert.False(result.Unconfirmed);
        Assert.Empty(_h.CallsTo("Add-MailboxFolderPermission"));
        // Sweep-f item 25: said as the Set's refusal, in Exchange's words, and that nothing was added.
        Assert.StartsWith("Set-MailboxFolderPermission failed for ", result.Message, StringComparison.Ordinal);
        Assert.Contains("The user isn't valid for this folder", result.Message, StringComparison.Ordinal);
        Assert.Contains("No entry was added", result.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ACloudCalendarAdd_ExchangeRefusesAfterTheSetsNoEntry_IsSaidAsTheAddsRefusal()
    {
        _h.Failures["Set-MailboxFolderPermission"] = NoEntry;
        _h.Failures["Add-MailboxFolderPermission"] = ExchangeWriteHarness.Refused("The user isn't valid for this folder.");

        var result = await Cloud("SetCalendarPermission", _h.Pool);

        Assert.False(result.Success);
        Assert.False(result.Unconfirmed);
        Assert.StartsWith("Add-MailboxFolderPermission failed for ", result.Message, StringComparison.Ordinal);
        Assert.Contains("answered that the user holds no entry", result.Message, StringComparison.Ordinal);
        Assert.Contains("The user isn't valid for this folder", result.Message, StringComparison.Ordinal);
    }

    // Sweep-f item 25. The fallback follows the "no entry" error class in each shape it reaches the app in, not one sentence.
    [Theory]
    [InlineData("|Microsoft.Exchange.Management.StoreTasks.UserNotFoundInPermissionEntryException|There is no existing permission entry found for user: jdoe.")]
    [InlineData("|Microsoft.Exchange.Management.StoreTasks.UserNotFoundInPermissionEntryException|The operation failed.")]
    [InlineData("There is no permission entry found for user jdoe.")]
    public async Task ACloudCalendarSet_AnsweredNoEntryInAnotherShape_AddsOne(string answer)
    {
        _h.Failures["Set-MailboxFolderPermission"] = answer;

        var result = await Cloud("SetCalendarPermission", _h.Pool);

        Assert.True(result.Success, result.Message);
        Assert.Single(_h.CallsTo("Add-MailboxFolderPermission"));
    }

    private sealed class UserNotFoundInPermissionEntryException(string message) : Exception(message);

    [Fact]
    public void TheNoEntryClass_IsReadFromTheErrorRecord_AndTheExceptionType_NotOnlyTheWords()
    {
        // The identifier alone.
        var byId = new ErrorRecord(new InvalidOperationException("The operation failed."),
            "[Server=X] 1A2B,Microsoft.Exchange.Management.StoreTasks.UserNotFoundInPermissionEntryException", ErrorCategory.NotSpecified, null);
        Assert.True(CalendarPermissionService.NamesNoPermissionEntry(new RuntimeException("wrapped", null, byId)));
        // The record's exception, by its type.
        var byReason = new ErrorRecord(new UserNotFoundInPermissionEntryException("The operation failed."), "SomeId", ErrorCategory.ObjectNotFound, null);
        Assert.True(CalendarPermissionService.NamesNoPermissionEntry(new RuntimeException("wrapped", null, byReason)));
        // The exception's own type, wrapped.
        Assert.True(CalendarPermissionService.NamesNoPermissionEntry(new InvalidOperationException("wrapped", new UserNotFoundInPermissionEntryException("The operation failed."))));
        // A record whose words are elsewhere: its details.
        var byDetails = new ErrorRecord(new InvalidOperationException("The operation failed."), "SomeId", ErrorCategory.NotSpecified, null)
        {
            ErrorDetails = new ErrorDetails("There is no existing permission entry found for user: jdoe."),
        };
        Assert.True(CalendarPermissionService.NamesNoPermissionEntry(new RuntimeException("wrapped", null, byDetails)));
    }

    [Theory]
    [InlineData("by its words")] // the text names no entry, and a dead session beside it
    [InlineData("by its type")]  // the text names no entry, and the failure is a request that failed in transit
    public async Task ACloudCalendarSet_WhoseSessionDrops_IsNeverFollowedByAnAdd_WhateverItsWords(string dropped)
    {
        // The session's failure is read first: one whose words say its session was lost, or whose type shows no answer
        // came back, stops the write even when its words also name no entry - whether the Set took is unknown, and an Add
        // would be sent on a session that failed.
        _h.Failures["Set-MailboxFolderPermission"] = dropped == "by its words"
            ? $"{NoEntry} {SessionLost}"
            : (object)new HttpRequestException($"{NoEntry} The request could not be sent.");

        var result = await Cloud("SetCalendarPermission", _h.Pool);

        Assert.False(result.Success);
        Assert.True(result.Unconfirmed, result.Message);
        Assert.Single(_h.CallsTo("Set-MailboxFolderPermission"));
        Assert.Empty(_h.CallsTo("Add-MailboxFolderPermission"));
    }

    [Fact]
    public async Task ACloudCalendarSet_RefusedForNoEntry_ByTheCmdletsOwnAnswer_AddsOne_ThoughItsWordsNameASession()
    {
        // Structure first: the error names a refusal by the cmdlet, so its words - which name no entry, and speak of a
        // session too - do not hold the Add back.
        _h.Failures["Set-MailboxFolderPermission"] = ExchangeWriteHarness.Refused($"{NoEntry} No session holds the folder open.");

        var result = await Cloud("SetCalendarPermission", _h.Pool);

        Assert.True(result.Success, result.Message);
        Assert.Single(_h.CallsTo("Add-MailboxFolderPermission"));
    }

    // ---- a refusal that names an object, now that every command names its grantee by an identity bound for it ---------
    // The rule holds a refusal about an object to what the command sent. No command sends the grantee as typed: Exchange
    // Online is sent the recipient's GUID, on-premises Exchange the account's objectGUID. So a refusal that names
    // nothing, or echoes the identity it was sent, is the plain failure it is; one that names the grantee by a name -
    // Exchange's own for them, or the one the operator typed - names something the command did not send, and decides
    // nothing: the change says it could not be confirmed.

    private const string BoundAccount = "6b6b6b6b-eeee-4fff-8aaa-bbbbbbbbbbbb"; // the account OnPrem(...) hands as bound

    public static TheoryData<string, string, string, string, bool> RefusedGrantsByWhatTheRefusalNames()
    {
        var data = new TheoryData<string, string, string, string, bool>();
        foreach (var (write, command, right) in new[]
        {
            ("AddMailboxPermissions", "Add-MailboxPermission", "FullAccess"),           // Exchange Online: Full Access
            ("AddMailboxPermissions", "Add-RecipientPermission", "SendAs"),             // Exchange Online: Send As, mailbox not synced
            ("SetCalendarPermission", "Set-MailboxFolderPermission", "Calendar"),       // Exchange Online: a calendar permission
            ("AddMailboxPermissionsOnPrem", "Add-MailboxPermission", "FullAccess"),     // on-premises: Full Access
            ("AddMailboxPermissionsOnPrem", "Add-ADPermission", "SendAs"),              // on-premises: Send As, mailbox not synced
            ("SetCalendarPermissionOnPrem", "Set-MailboxFolderPermission", "Calendar"), // on-premises: a calendar permission
        })
        {
            data.Add(write, command, right, "nothing", false);
            data.Add(write, command, right, "the identity it was sent", false);
            data.Add(write, command, right, "the grantee as Exchange knows them", true);
            data.Add(write, command, right, "the grantee as typed", true);
        }

        return data;
    }

    [Theory]
    [MemberData(nameof(RefusedGrantsByWhatTheRefusalNames))]
    public async Task ARefusedGrant_IsThePlainFailure_WhenItNamesNothingOrWhatTheCommandSent_AndUnconfirmed_WhenItNamesTheGranteeByAName(
        string write, string command, string right, string names, bool unconfirmed)
    {
        var onPrem = write.EndsWith("OnPrem", StringComparison.Ordinal);
        var refusal = names switch
        {
            "nothing" => "The user isn't valid for this operation.",
            "the identity it was sent" => $"The user '{(onPrem ? BoundAccount : ExchangeWriteHarness.UndescribedRecipient(Trustee))}' isn't valid for this operation.",
            "the grantee as Exchange knows them" => "The user 'John Doe' isn't valid for this operation.",
            _ => $"The user '{Trustee}' isn't valid for this operation.",
        };
        _h.Failures[command] = onPrem ? ExchangeWriteHarness.RefusedOnPrem(refusal) : ExchangeWriteHarness.Refused(refusal);

        var result = await (onPrem ? OnPrem(write) : Cloud(write, _h.Pool));

        Assert.False(result.Success);
        Assert.Equal(unconfirmed, result.UnconfirmedRights?.Contains(right) == true);
        Assert.Contains("isn't valid for this operation", result.Message, StringComparison.Ordinal);
    }

    // ---- no normal path depends on a refusal being recognised --------------------------------------------------------
    // The flows Exchange refuses in ordinary use - a Set with no entry to set, a removal with no entry to remove - run
    // with the refusal in the one shape recorded from production: nothing but its words says what was refused.

    private static System.Management.Automation.ErrorRecord RecordedNoEntry(string named = Trustee) =>
        ExchangeWriteHarness.RecordedRefusal($"There is no existing permission entry found for user: {named}.");

    [Theory]
    [InlineData("SetCalendarPermission")]
    [InlineData("SetCalendarPermissionOnPrem")]
    public async Task ACalendarSet_AnsweredNoEntry_InTheRecordedShape_AddsOne_OnEitherSide(string write)
    {
        _h.Failures["Set-MailboxFolderPermission"] = RecordedNoEntry();

        var result = await (write.EndsWith("OnPrem", StringComparison.Ordinal) ? OnPrem(write) : Cloud(write, _h.Pool));

        Assert.True(result.Success, result.Message);
        Assert.Single(_h.CallsTo("Set-MailboxFolderPermission"));
        Assert.Single(_h.CallsTo("Add-MailboxFolderPermission"));
    }

    [Theory]
    [InlineData("RemoveCalendarPermission")]
    [InlineData("RemoveCalendarPermissionOnPrem")]
    public async Task ACalendarRemoval_AnsweredNoEntry_InTheRecordedShape_IsThePlainFailureThatSaysSo_NeverUnconfirmed(string write)
    {
        _h.Failures["Remove-MailboxFolderPermission"] = RecordedNoEntry();

        var result = await (write.EndsWith("OnPrem", StringComparison.Ordinal) ? OnPrem(write) : Cloud(write, _h.Pool));

        Assert.False(result.Success);
        Assert.False(result.Unconfirmed, result.Message);
        Assert.Contains($"There is no existing permission entry found for user: {Trustee}", result.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("could not be confirmed", result.Message, StringComparison.Ordinal);
        Assert.Single(_h.CallsTo("Remove-MailboxFolderPermission"));
        // The state Exchange reports, and nothing of how it came about: the module can send a request again by itself,
        // so the answer may follow a removal its own first send made.
        Assert.EndsWith($". Exchange reports no permission entry for {Trustee} on this calendar now.", result.Message, StringComparison.Ordinal);
        foreach (var claim in new[] { "Nothing was written", "nothing was written", "was not changed", "No change" })
            Assert.DoesNotContain(claim, result.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("RemoveCalendarPermission")]
    [InlineData("RemoveCalendarPermissionOnPrem")]
    public async Task ACalendarRemovalExchangeRefusesOtherwise_SaysNothingOfTheEntry(string write)
    {
        _h.Failures["Remove-MailboxFolderPermission"] = write.EndsWith("OnPrem", StringComparison.Ordinal)
            ? ExchangeWriteHarness.RefusedOnPrem("The folder is locked for the stand-in.")
            : ExchangeWriteHarness.Refused("The folder is locked for the stand-in.");

        var result = await (write.EndsWith("OnPrem", StringComparison.Ordinal) ? OnPrem(write) : Cloud(write, _h.Pool));

        Assert.False(result.Success);
        Assert.DoesNotContain("Exchange reports no permission entry", result.Message, StringComparison.Ordinal);
    }

    // The sentence quotes the user, by whatever name Exchange chooses: a dead session's words inside that name are a
    // name. Bare text and the recorded shape alike.
    [Theory]
    [InlineData("session.host@contoso.test", true)]
    [InlineData("Connection Team", true)]
    [InlineData("runspace-admins@contoso.test", false)]
    [InlineData("Connection Team", false)]
    public async Task ACloudCalendarSet_AnsweredNoEntry_ForAUserWhoseNameHoldsADeadSessionsWord_StillAddsOne(string named, bool recorded)
    {
        _h.Failures["Set-MailboxFolderPermission"] = recorded
            ? RecordedNoEntry(named)
            : $"There is no existing permission entry found for user: {named}.";

        var result = await Cloud("SetCalendarPermission", _h.Pool);

        Assert.True(result.Success, result.Message);
        Assert.Single(_h.CallsTo("Add-MailboxFolderPermission"));
    }

    [Fact]
    public async Task ACloudCalendarSet_AnsweredNoEntry_WithADeadSessionsWordsAfterTheSentence_IsStillNotFollowedByAnAdd()
    {
        _h.Failures["Set-MailboxFolderPermission"] = RecordedNoEntry("Connection Team. The session was closed by the remote host");

        var result = await Cloud("SetCalendarPermission", _h.Pool);

        Assert.False(result.Success);
        Assert.True(result.Unconfirmed, result.Message);
        Assert.Empty(_h.CallsTo("Add-MailboxFolderPermission"));
    }

    // The user as a command sent it is left out exactly, whatever punctuation the name holds: a full stop and a space
    // inside it do not end it. Calendar Permissions' own commands name the user by an identity bound for them - a
    // GUID, a SID - and never by a name, so the question is put to the rule itself, as a caller that sends a name
    // puts it; for a command that named the user another way, the same words are cut where a name can end.
    [Theory]
    [InlineData("Dr. Session Host", false)]
    [InlineData("Connection Team, Building 2; Floor 3 (Annex)", true)]
    public void ASetAnsweredNoEntry_ForTheUserTheCommandSent_WhateverPunctuationTheNameHolds_IsFollowedByAnAdd(string user, bool addsWhenTheNameWasNotSent)
    {
        var failure = ExchangeWriteHarness.Thrown(RecordedNoEntry(user));
        var sentTheName = new ExchangeServiceBase.ConnectionErrorTracker();
        sentTheName.NoteSent([user, "Reviewer"]);
        var sentAnIdentity = new ExchangeServiceBase.ConnectionErrorTracker();
        sentAnIdentity.NoteSent([ExchangeWriteHarness.UndescribedRecipient(user), "Reviewer"]);

        Assert.True(CalendarPermissionService.AnsweredNoPermissionEntry(failure, sentTheName));
        Assert.Equal(addsWhenTheNameWasNotSent, CalendarPermissionService.AnsweredNoPermissionEntry(failure, sentAnIdentity));
    }

    [Theory]
    [InlineData("Dr. Session Host", false)]
    [InlineData("Connection Team, Building 2; Floor 3 (Annex)", true)]
    public async Task ACloudCalendarSet_AnsweredNoEntry_ForANameExchangeEchoes_IsCutWhereANameCanEnd_SinceTheCommandSentAGuid(string named, bool adds)
    {
        // The Set names the user by the recipient's GUID, so the name in Exchange's sentence is never a value the
        // command sent: the cut decides. A comma, a semicolon or a bracket inside the name costs nothing; a full stop
        // and a space followed by a dead session's word reads as the end of the sentence, and holds the Add back - the
        // change says it could not be confirmed, and nothing is added on a session that may have failed.
        _h.Failures["Set-MailboxFolderPermission"] = RecordedNoEntry(named);

        var result = await Cloud("SetCalendarPermission", _h.Pool);

        Assert.Equal(adds, result.Success);
        Assert.Equal(!adds, result.Unconfirmed);
        Assert.Equal(ExchangeWriteHarness.UndescribedRecipient(Trustee), ExchangeWriteHarness.Bound(Assert.Single(_h.CallsTo("Set-MailboxFolderPermission")), "User")?.ToString());
        var added = _h.CallsTo("Add-MailboxFolderPermission");
        Assert.Equal(adds ? 1 : 0, added.Count);
        Assert.All(added, add => Assert.Equal(ExchangeWriteHarness.UndescribedRecipient(Trustee), ExchangeWriteHarness.Bound(add, "User")?.ToString()));
    }

    // A name Exchange echoes in another form is cut at the punctuation that can end it: a dead session's words after a
    // comma, a semicolon or a closing bracket are read, and hold the Add back.
    [Theory]
    [InlineData("Connection Team, and the session was closed by the remote host")]
    [InlineData("Connection Team; the session was closed by the remote host")]
    [InlineData("Connection Team) on a session that was closed by the remote host")]
    public async Task ACloudCalendarSet_AnsweredNoEntry_WithADeadSessionsWordsAfterTheNamesPunctuation_IsNotFollowedByAnAdd(string named)
    {
        _h.Failures["Set-MailboxFolderPermission"] = RecordedNoEntry(named);

        var result = await Cloud("SetCalendarPermission", _h.Pool);

        Assert.False(result.Success);
        Assert.True(result.Unconfirmed, result.Message);
        Assert.Empty(_h.CallsTo("Add-MailboxFolderPermission"));
    }

    // A caller that holds another name Exchange may quote the user by - the display name of a group it named by its
    // address - hands it over, and it is left out exactly, as what the command sent is. Not handed over, the name is cut
    // at its punctuation, and what follows reads as the failure's own words.
    [Theory]
    [InlineData("Dr. Session Host")]
    [InlineData("Team One, Connection Desk")]
    public void ANoEntryAnswer_QuotingANameTheCommandDidNotSend_IsRecognised_WhenTheCallerHandsThatNameOver(string echoed)
    {
        var failure = ExchangeWriteHarness.Thrown(RecordedNoEntry(echoed));
        var tracker = new ExchangeServiceBase.ConnectionErrorTracker();

        Assert.True(CalendarPermissionService.AnsweredNoPermissionEntry(failure, tracker, [echoed]));
        // No name handed over is the answer as it was read before.
        Assert.False(CalendarPermissionService.AnsweredNoPermissionEntry(failure, tracker));
        Assert.False(CalendarPermissionService.AnsweredNoPermissionEntry(failure, tracker, []));
        // And a name handed over never sends an Add past a session that failed: its words after the name are still read.
        var besideASessionThatFailed = ExchangeWriteHarness.Thrown(RecordedNoEntry($"{echoed}. The session was closed by the remote host"));
        Assert.False(CalendarPermissionService.AnsweredNoPermissionEntry(besideASessionThatFailed, tracker, [echoed]));
    }

    // A name handed over, and a value the command sent, is left out only where the no-entry sentence names the user, as the
    // whole name after its colon: a short one that is also part of a dead session's words elsewhere leaves those words
    // standing, and the Add is held back.
    [Theory]
    [InlineData("Session", "The session was closed by the remote host")]
    [InlineData("ON", "The connection was closed by the remote host")]
    [InlineData("Connection", "The connection was closed by the remote host")]
    public void ANameLeftOutOfANoEntryAnswer_IsLeftOutOnlyWhereTheSentenceNamesTheUser_SoADeadSessionsWordsElsewhereStand(string name, string dead)
    {
        var besideASessionThatFailed = ExchangeWriteHarness.Thrown(RecordedNoEntry($"{Trustee}. {dead}"));
        var sentTheName = new ExchangeServiceBase.ConnectionErrorTracker();
        sentTheName.NoteSent([name, "Reviewer"]);

        Assert.False(CalendarPermissionService.AnsweredNoPermissionEntry(besideASessionThatFailed, new ExchangeServiceBase.ConnectionErrorTracker(), [name]));
        Assert.False(CalendarPermissionService.AnsweredNoPermissionEntry(besideASessionThatFailed, sentTheName));
        // Where the sentence names the user by it, it is left out there.
        Assert.True(CalendarPermissionService.AnsweredNoPermissionEntry(ExchangeWriteHarness.Thrown(RecordedNoEntry(name)), new ExchangeServiceBase.ConnectionErrorTracker(), [name]));
    }

    // Exchange's opposite answer - to an Add, that the user already holds an entry - is read by its one sentence or its
    // error type, never beside a failure that says its session failed, and never for the no-entry answer.
    [Theory]
    [InlineData("An existing permission entry was found for user: jdoe@contoso.test.", true)]
    [InlineData("|Microsoft.Exchange.Management.StoreTasks.UserAlreadyExistsInPermissionEntryException|The operation failed.", true)]
    [InlineData("An existing permission entry was found for user: Session Host.", true)]
    [InlineData("An existing permission entry was found for user: jdoe@contoso.test. The session was closed by the remote host", false)]
    [InlineData("There is no existing permission entry found for user: jdoe@contoso.test.", false)]
    [InlineData("The user isn't valid for this folder.", false)]
    public void OnlyExchangesExistingEntryAnswer_IsAnsweredExistingPermissionEntry(string said, bool existing)
    {
        var failure = ExchangeWriteHarness.Thrown(ExchangeWriteHarness.RecordedRefusal(said));

        Assert.Equal(existing, CalendarPermissionService.AnsweredExistingPermissionEntry(failure, new ExchangeServiceBase.ConnectionErrorTracker()));
        Assert.False(CalendarPermissionService.AnsweredNoPermissionEntry(failure, new ExchangeServiceBase.ConnectionErrorTracker()) && existing);
    }

    [Theory]
    [InlineData(SessionLost, true)]
    [InlineData(PreFlight, false)]
    public async Task ACloudCalendarSetsAddFallback_ReadsItsOwnFailure(string addFailure, bool unconfirmed)
    {
        // After Exchange's "no entry": an Add whose session drops may have taken; one that meets the pre-flight error ran not
        // at all, and the Set had been refused - nothing was written.
        _h.Failures["Set-MailboxFolderPermission"] = NoEntry;
        _h.Failures["Add-MailboxFolderPermission"] = addFailure;

        var result = await Cloud("SetCalendarPermission", _h.Pool);

        Assert.False(result.Success);
        Assert.Equal(unconfirmed, result.Unconfirmed);
        Assert.Single(_h.CallsTo("Add-MailboxFolderPermission"));
    }

    [Theory]
    [InlineData("There is no existing permission entry found for user: jdoe.", true)]
    [InlineData("THERE IS NO EXISTING PERMISSION ENTRY FOUND FOR USER: JDOE.", true)]
    [InlineData("The user isn't valid for this folder.", false)]
    [InlineData("the session to Exchange Online was lost", false)]
    // Sweep-f item 25: the class by its type name or a rewording; never Add's opposite answer.
    [InlineData("|Microsoft.Exchange.Management.StoreTasks.UserNotFoundInPermissionEntryException|The operation failed.", true)]
    [InlineData("There is no permission entry found for user jdoe.", true)]
    [InlineData("An existing permission entry was found for user: jdoe.", false)]
    [InlineData("|Microsoft.Exchange.Management.StoreTasks.UserAlreadyExistsInPermissionEntryException|An existing permission entry was found for user: jdoe.", false)]
    public void OnlyExchangesNoEntryAnswer_NamesNoPermissionEntry(string message, bool named)
    {
        var failure = new InvalidOperationException("raw-text-kd43");
        failure.Data[ExchangeServiceBase.PsErrorsDataKey] = new[] { message };

        Assert.Equal(named, CalendarPermissionService.NamesNoPermissionEntry(failure));
        Assert.Equal(named, CalendarPermissionService.NamesNoPermissionEntry(new InvalidOperationException("wrapped", new InvalidOperationException(message))));
    }

    [Theory]
    [InlineData("SetCalendarPermission")]
    [InlineData("RemoveCalendarPermission")]
    public async Task ACloudCalendarWrite_ExchangeRefuses_IsFailed_AsBefore(string write)
    {
        _h.Failures["Set-MailboxFolderPermission"] = "There is no existing permission entry found for user: jdoe.";
        _h.Failures["Add-MailboxFolderPermission"] = ExchangeWriteHarness.Refused("the permission could not be added");
        _h.Failures["Remove-MailboxFolderPermission"] = ExchangeWriteHarness.Refused("There is no existing permission entry found for user: jdoe.");

        var result = await Cloud(write, _h.Pool);

        Assert.False(result.Success);
        Assert.False(result.Unconfirmed);
    }

    [Theory]
    [InlineData("AddMailboxPermissionsOnPrem", "Add-ADPermission", "granted")]
    [InlineData("RemoveMailboxPermissionsOnPrem", "Remove-ADPermission", "removed")]
    public async Task AnOnPremMailboxRight_WhoseSessionBreaksOnceSent_IsUnconfirmed(string write, string command, string verb)
    {
        // TryRightOnPrem filed every failure Failed. A remoting transport failure, whose words name no connection, is the
        // session's - its type says so.
        _h.OnPremTransportFailures[command] = TransportFailure;

        var result = await OnPrem(write);

        Assert.False(result.Success);
        Assert.Equal(new[] { "FullAccess" }, result.AppliedRights!);
        Assert.Equal(new[] { "SendAs" }, result.UnconfirmedRights!);
        Assert.Equal($"{char.ToUpperInvariant(verb[0])}{verb[1..]} FullAccess on {Typed} (on-premises). Whether SendAs was {verb} on {Typed} (on-premises) could not be confirmed: {TransportFailure}. Check the permissions before trying again.",
            result.Message);
        Assert.Single(_h.CallsTo(command));
    }

    [Theory]
    [InlineData("SetCalendarPermissionOnPrem", "Set-MailboxFolderPermission")]
    [InlineData("RemoveCalendarPermissionOnPrem", "Remove-MailboxFolderPermission")]
    public async Task AnOnPremCalendarWrite_WhoseSessionBreaksOnceSent_IsUnconfirmed(string write, string command)
    {
        TheTrusteeHoldsAnEntry();
        _h.OnPremTransportFailures[command] = TransportFailure;

        var result = await OnPrem(write);

        Assert.False(result.Success);
        Assert.Equal(new[] { CalendarPermissionService.CalendarRight }, result.UnconfirmedRights!);
        Assert.Contains($"could not be confirmed: {TransportFailure}. Check the permissions before trying again.", result.Message, StringComparison.Ordinal);
        Assert.Single(_h.CallsTo(command));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ABulkRow_WhoseWriteIsUnconfirmed_IsRecordedAsUndetermined(bool mailbox)
    {
        // The bulk loops filed a row by its success alone: a row whose outcome is unknown read as Failed there too.
        _h.Failures[mailbox ? "Add-MailboxPermission" : "Set-MailboxFolderPermission"] = SessionLost;
        _h.Failures["Add-MailboxFolderPermission"] = SessionLost;
        var resolver = ExchangeWriteHarness.ExchangeKnows(Typed, "shared@contoso.test", Checked);
        var email = Substitute.For<EmailService>(_h.Config, Substitute.For<ILogger<EmailService>>());
        _h.Forest.AddUser("jdoe", upn: Trustee, mail: Trustee, proxies: [$"SMTP:{Trustee}"]);
        var validator = _h.NothingProtectedValidator(resolver);

        var bulk = mailbox
            ? await MailboxService(_h.Pool).ProcessMailboxPermissionsCsvAsync(
                Csv("Target,User,FullAccess,SendAs,AutoMapping\n" + $"{Typed},{Trustee},True,False,False\n"), isAdd: true, validator,
                ExchangeWriteHarness.OperatorLogonName, _h.Audit, email, "10.0.0.5", "INC100", actingUser: _h.Operator, permission: WriteAuthorityStandIn.Permission(_ => true))
            : await CalendarService(_h.Pool).ProcessCalendarPermissionsCsvAsync(
                Csv("Target,User,AccessRight\n" + $"{Typed},{Trustee},Reviewer\n"), isSet: true, validator,
                ExchangeWriteHarness.OperatorLogonName, _h.Audit, email, "10.0.0.5", "INC100", actingUser: _h.Operator, permission: WriteAuthorityStandIn.Permission(_ => true));

        Assert.Equal(0, bulk.SuccessCount);
        var row = Assert.Single(_h.AuditRows(), r => r.GetProperty("action").GetString() == (mailbox ? "BulkAdd_FullAccess" : "BulkSetCalendar"));
        Assert.Equal("Undetermined", row.GetProperty("result").GetString());
        Assert.Contains("could not be confirmed", row.GetProperty("error").GetString(), StringComparison.Ordinal);
    }

    // ---- an answer that never came back names no connection or session; a refusal may name one ---------------------------

    /// <summary>
    /// How an answer is lost in REST mode: the HTTP client's own timeout, a request dropped in transit - by their types -
    /// and what the Exchange Online module says of a request that got no answer, which shows neither an answer nor a
    /// failed transport. None has the words a dead session is read by.
    /// </summary>
    public static TheoryData<string> AnswersNeverReceived =>
        ["a timeout", "a dropped request", "no answer, as the module reports it", "a timeout in the pre-flight error's words"];

    private static object LostAnswer(string how) => how switch
    {
        "a timeout" => new TaskCanceledException("The request was canceled due to the configured HttpClient.Timeout of 100 seconds elapsing."),
        "a dropped request" => new HttpRequestException("An error occurred while sending the request."),
        // The words of the one error the pool runs a command again on, on a failure whose type shows a request in flight.
        "a timeout in the pre-flight error's words" => new TaskCanceledException(PreFlight),
        _ => "A server side error has occurred because of which the operation could not be completed. Please try again after some time.",
    };

    /// <summary>Exchange's refusal of a request it processed, in words a dead session is read by.</summary>
    private const string RefusalNamingAConnection = "The connection to the server could not be completed, and the session has ended.";

    [Theory]
    [MemberData(nameof(AnswersNeverReceived))]
    public async Task ACloudCalendarSet_WhoseAnswerNeverCameBack_IsUnconfirmed_AndNoAddIsSent(string how)
    {
        _h.Failures["Set-MailboxFolderPermission"] = LostAnswer(how);

        var result = await Cloud("SetCalendarPermission", _h.Pool);

        Assert.False(result.Success);
        Assert.Equal(new[] { CalendarPermissionService.CalendarRight }, result.UnconfirmedRights!);
        Assert.StartsWith($"Whether {Trustee} was granted Reviewer on the calendar of ", result.Message, StringComparison.Ordinal);
        Assert.Contains(" could not be confirmed: ", result.Message, StringComparison.Ordinal);
        Assert.EndsWith(" Check the permissions before trying again.", result.Message, StringComparison.Ordinal);
        Assert.Single(_h.CallsTo("Set-MailboxFolderPermission"));
        Assert.Empty(_h.CallsTo("Add-MailboxFolderPermission"));
    }

    [Theory]
    [MemberData(nameof(AnswersNeverReceived))]
    public async Task ACloudCalendarRemoval_WhoseAnswerNeverCameBack_IsUnconfirmed_AndThePoolDoesNotSendItAgain(string how)
    {
        // The removal opts in to the pool's retry: a lost answer is no reason for one.
        _h.Failures["Remove-MailboxFolderPermission"] = LostAnswer(how);

        var result = await Cloud("RemoveCalendarPermission", _h.Pool);

        Assert.False(result.Success);
        Assert.Equal(new[] { CalendarPermissionService.CalendarRight }, result.UnconfirmedRights!);
        Assert.Contains(" was removed could not be confirmed: ", result.Message, StringComparison.Ordinal);
        Assert.Single(_h.CallsTo("Remove-MailboxFolderPermission"));
    }

    [Theory]
    [InlineData("SetCalendarPermission", "Set-MailboxFolderPermission")]
    [InlineData("RemoveCalendarPermission", "Remove-MailboxFolderPermission")]
    public async Task ACloudCalendarWrite_ExchangeRefusesInWordsThatNameAConnection_IsFailed_NotUnconfirmed(string write, string command)
    {
        _h.Failures[command] = ExchangeWriteHarness.Refused(RefusalNamingAConnection);

        var result = await Cloud(write, _h.Pool);

        Assert.False(result.Success);
        Assert.False(result.Unconfirmed, result.Message);
        Assert.Contains("The connection to the server could not be completed, and the session has ended", result.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("could not be confirmed", result.Message, StringComparison.Ordinal);
        Assert.Single(_h.CallsTo(command));
        Assert.Empty(_h.CallsTo("Add-MailboxFolderPermission"));
    }

    /// <summary>A cloud grant of Full Access alone: one write command, Add-MailboxPermission.</summary>
    private Task<PermissionResult> GrantFullAccess() =>
        MailboxService(_h.Pool).AddMailboxPermissionsAsync(Typed, ExchangeWriteHarness.Validated(Checked), Trustee, fullAccess: true, sendAs: false, autoMapping: false, authority: WriteAuthorityStandIn.Allowing());

    // PowerShell flagged the call as failed and left no error record: nothing says Exchange refused it, so the removal
    // is not confirmed - an unknown outcome, never a failed one.
    [Fact]
    public async Task ACloudCalendarRemoval_FlaggedWithNoErrorRecord_IsUnconfirmed_NotARefusal()
    {
        TheTrusteeHoldsAnEntry();
        _h.Flagged["Remove-MailboxFolderPermission"] = true;

        var result = await Cloud("RemoveCalendarPermission", _h.Pool);

        Assert.False(result.Success);
        Assert.Equal(new[] { CalendarPermissionService.CalendarRight }, result.UnconfirmedRights!);
        Assert.Contains(" was removed could not be confirmed: The command flagged an error but surfaced none", result.Message, StringComparison.Ordinal);
        Assert.Single(_h.CallsTo("Remove-MailboxFolderPermission"));
    }

    [Theory]
    [MemberData(nameof(AnswersNeverReceived))]
    public async Task ACloudMailboxRight_WhoseAnswerNeverCameBack_IsUnconfirmed(string how)
    {
        _h.Failures["Add-MailboxPermission"] = LostAnswer(how);

        var result = await GrantFullAccess();

        Assert.False(result.Success);
        Assert.Equal(new[] { "FullAccess" }, result.UnconfirmedRights!);
        Assert.StartsWith($"Whether FullAccess was granted on {Typed} could not be confirmed: ", result.Message, StringComparison.Ordinal);
        Assert.Single(_h.CallsTo("Add-MailboxPermission"));
    }

    [Fact]
    public async Task ACloudMailboxRight_ExchangeRefusesInWordsThatNameAConnection_IsAFailedRight_NotUnconfirmed()
    {
        _h.Failures["Add-MailboxPermission"] = ExchangeWriteHarness.Refused(RefusalNamingAConnection);

        var result = await GrantFullAccess();

        Assert.False(result.Success);
        Assert.False(result.Unconfirmed, result.Message);
        Assert.StartsWith($"Failed on {Typed}: FullAccess: The connection to the server could not be completed, and the session has ended", result.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("AddMailboxPermissionsOnPrem", "Add-MailboxPermission")]
    [InlineData("SetCalendarPermissionOnPrem", "Set-MailboxFolderPermission")]
    [InlineData("RemoveCalendarPermissionOnPrem", "Remove-MailboxFolderPermission")]
    public async Task AnOnPremWrite_OnPremisesExchangeRefusesInWordsThatNameASession_IsFailed_NotUnconfirmed(string write, string command)
    {
        _h.Failures[command] = ExchangeWriteHarness.RefusedOnPrem(RefusalNamingAConnection);

        var result = await OnPrem(write);

        Assert.False(result.Success);
        Assert.False(result.Unconfirmed, result.Message);
        Assert.Contains("The connection to the server could not be completed, and the session has ended", result.Message, StringComparison.Ordinal);
        Assert.Single(_h.CallsTo(command));
    }

    [Theory]
    [InlineData("AddMailboxPermissionsOnPrem", "Add-MailboxPermission", "FullAccess")]
    [InlineData("SetCalendarPermissionOnPrem", "Set-MailboxFolderPermission", CalendarPermissionService.CalendarRight)]
    [InlineData("RemoveCalendarPermissionOnPrem", "Remove-MailboxFolderPermission", CalendarPermissionService.CalendarRight)]
    public async Task AnOnPremWrite_ThatTimesOutOnceSent_IsUnconfirmed(string write, string command, string right)
    {
        _h.Failures[command] = new TimeoutException("The operation has timed out.");

        var result = await OnPrem(write);

        Assert.False(result.Success);
        Assert.Contains(right, result.UnconfirmedRights!);
        Assert.Contains("could not be confirmed: The operation has timed out. Check the permissions before trying again.", result.Message, StringComparison.Ordinal);
        Assert.Single(_h.CallsTo(command));
    }

    // ---- an error the far end answered with that names no refusal by the cmdlet is not a refusal --------------------------

    /// <summary>
    /// An error response that carries the service's ids and names nothing the cmdlet refused: a failure at the service's
    /// edge, which can follow a write the back end committed, and a throttling answer. The first speaks of a connection.
    /// </summary>
    private static System.Management.Automation.ErrorRecord ServiceErrorNamingNoRefusal(string what) => what == "a throttling answer"
        ? ExchangeWriteHarness.ServiceError("Too many requests. The request was throttled, try again in 30 seconds.", ErrorCategory.ResourceUnavailable)
        : ExchangeWriteHarness.ServiceError("The server encountered an internal error: the connection to the back end could not be completed.");

    [Theory]
    [InlineData("a server-side error")]
    [InlineData("a throttling answer")]
    public async Task ACloudCalendarSet_TheServiceAnsweredWithAnErrorThatNamesNoRefusal_IsUnconfirmed_AndNoAddIsSent(string what)
    {
        _h.Failures["Set-MailboxFolderPermission"] = ServiceErrorNamingNoRefusal(what);

        var result = await Cloud("SetCalendarPermission", _h.Pool);

        Assert.False(result.Success);
        Assert.Equal(new[] { CalendarPermissionService.CalendarRight }, result.UnconfirmedRights!);
        Assert.Contains(" could not be confirmed: ", result.Message, StringComparison.Ordinal);
        Assert.Single(_h.CallsTo("Set-MailboxFolderPermission"));
        Assert.Empty(_h.CallsTo("Add-MailboxFolderPermission"));
    }

    // On a cloud-only mailbox, a right that really was granted or removed is said as that, and beside it a Send As
    // found as asked after an error is said as found - with the error, and never as granted or removed.
    [Theory]
    [InlineData("AddMailboxPermissions", "Add-RecipientPermission", true)]
    [InlineData("RemoveMailboxPermissions", "Remove-RecipientPermission", false)]
    public async Task ACloudMailboxChange_WithOneRightMade_AndSendAsFoundInPlaceAfterAnError_SaysEachForWhatItIs(string write, string command, bool grant)
    {
        if (!grant)
            _h.SendAsEntries[$"EXO|{ExchangeWriteHarness.Validated(Checked).Identity}|{Trustee}"] = true;
        _h.FailsAfterApplying[command] = ExchangeWriteHarness.Refused("The stand-in gave up waiting for its answer.");

        var result = await Cloud(write, _h.Pool);

        Assert.True(result.Success, result.Message);
        var note = MailboxPermissionService.InPlaceAfterError(grant, "The stand-in gave up waiting for its answer");
        Assert.Equal(grant
            ? $"{Trustee} has been granted FullAccess rights to {Typed}. SendAs for {Trustee} on {Typed}: {note}."
            : $"FullAccess rights removed for {Trustee} on {Typed}. SendAs for {Trustee} on {Typed}: {note}.", result.Message);
        Assert.Equal(["FullAccess", "SendAs"], result.AppliedRights);
        Assert.Equal(["FullAccess"], result.ChangedRights);
        Assert.Equal(["FullAccess"], MailboxPermissionService.RightsToTellPeopleOf(result.ChangedRights, result, grant));
        Assert.Equal(note, Assert.Single(result.SendAsSides!).Note);
    }

    [Theory]
    [InlineData("a server-side error")]
    [InlineData("a throttling answer")]
    public async Task ACloudMailboxRight_TheServiceAnsweredWithAnErrorThatNamesNoRefusal_IsUnconfirmed(string what)
    {
        _h.Failures["Add-MailboxPermission"] = ServiceErrorNamingNoRefusal(what);

        var result = await GrantFullAccess();

        Assert.False(result.Success);
        Assert.Equal(new[] { "FullAccess" }, result.UnconfirmedRights!);
        Assert.StartsWith($"Whether FullAccess was granted on {Typed} could not be confirmed: ", result.Message, StringComparison.Ordinal);
    }

    // On-premises Exchange reporting a lost answer of its own - its directory was unavailable, its call to it timed
    // out - comes back over the session as any remote error does. It names no refusal: whether the write took is unknown.
    [Theory]
    [InlineData("AddMailboxPermissionsOnPrem", "Add-MailboxPermission", "FullAccess", ErrorCategory.ResourceUnavailable)]
    [InlineData("SetCalendarPermissionOnPrem", "Set-MailboxFolderPermission", CalendarPermissionService.CalendarRight, ErrorCategory.OperationTimeout)]
    [InlineData("RemoveCalendarPermissionOnPrem", "Remove-MailboxFolderPermission", CalendarPermissionService.CalendarRight, ErrorCategory.NotSpecified)]
    public async Task AnOnPremWrite_OnPremisesExchangeReportsATransientFailureOfItsOwn_IsUnconfirmed(string write, string command, string right, ErrorCategory category)
    {
        _h.Failures[command] = ExchangeWriteHarness.ServiceError("Active Directory operation failed on DC01. The server is not operational.", category);

        var result = await OnPrem(write);

        Assert.False(result.Success);
        Assert.Contains(right, result.UnconfirmedRights!);
        Assert.Contains("could not be confirmed: Active Directory operation failed on DC01. The server is not operational. Check the permissions before trying again.",
            result.Message, StringComparison.Ordinal);
        Assert.Single(_h.CallsTo(command));
    }

    // The stand-in remote session hands a refusal back as remoting does, so the on-premises refusals above reach the
    // services the way production's do: a record of the far end on Invoke-Command's error stream, and no throw - the
    // write's Invoke-Command sets no -ErrorAction. A read's sets Stop, which throws the same record.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void TheStandInRemoteSession_HandsARefusalBackAsRemotingDoes_ARecordOfTheFarEnd_ThrownOnlyUnderStop(bool stop)
    {
        using var ps = PowerShell.Create();
        _h.DefineOnPremSession(ps);
        _h.Failures["Add-MailboxPermission"] = ExchangeWriteHarness.RefusedOnPrem("Access is denied for the stand-in.", ErrorCategory.PermissionDenied);
        ps.AddCommand("Invoke-Command")
          .AddParameter("Session", "stand-in-session")
          .AddParameter("ScriptBlock", ScriptBlock.Create("param($Identity, $User) Add-MailboxPermission -Identity $Identity -User $User -ErrorAction Stop"))
          .AddParameter("ArgumentList", new object[] { Typed, Trustee });
        if (stop)
            ps.AddParameter("ErrorAction", "Stop");

        var record = stop
            ? Assert.Throws<ActionPreferenceStopException>(() => ps.Invoke()).ErrorRecord
            : Written(ps);

        var remote = Assert.IsType<System.Management.Automation.Runspaces.RemotingErrorRecord>(record);
        Assert.IsType<RemoteException>(remote.Exception);
        Assert.Equal("Access is denied for the stand-in.", remote.Exception.Message);
        Assert.Equal(ErrorCategory.PermissionDenied, remote.CategoryInfo.Category);
        Assert.StartsWith(ExchangeWriteHarness.AnsweredErrorId, remote.FullyQualifiedErrorId, StringComparison.Ordinal);

        static System.Management.Automation.ErrorRecord Written(PowerShell ps)
        {
            ps.Invoke();
            return Assert.Single(ps.Streams.Error);
        }
    }

    // Before the send, a failure of the same kinds - a connect that times out, a request dropped while signing in - is
    // still "not sent": nothing was written, and it is never an unknown outcome.
    [Theory]
    [InlineData("AddMailboxPermissions", "a timeout")]
    [InlineData("RemoveMailboxPermissions", "a dropped request")]
    [InlineData("SetCalendarPermission", "a timeout")]
    [InlineData("RemoveCalendarPermission", "a dropped request")]
    public async Task ACloudWriteWhoseConnectTimesOutOrIsDropped_WasNeverSent_AndIsNeverUnconfirmed(string write, string how)
    {
        var failure = (Exception)LostAnswer(how);
        using var pool = PoolThatCannotConnect(failure);

        var notSent = await Assert.ThrowsAsync<PermissionWriteNotSubmittedException>(() => Cloud(write, pool));

        Assert.Same(failure, notSent.InnerException);
        Assert.Empty(_h.Calls);
        var stage = PermissionChangeFailure.StageOf(PermissionChangeFailure.TheWrite, notSent);
        Assert.Equal(PermissionChangeFailure.TheConnection, stage);
        Assert.Equal(AuditResult.Failed, PermissionChangeFailure.AuditResultOf(stage));
        Assert.StartsWith("Nothing was written: ", PermissionChangeFailure.Banner(stage, notSent), StringComparison.Ordinal);
    }

    [Theory]
    [MemberData(nameof(OnPremWrites))]
    public async Task AnOnPremWriteWhoseConnectTimesOut_WasNeverSent_AndIsNeverUnconfirmed(string write)
    {
        var failure = new TimeoutException("The operation has timed out.");

        var notSent = await Assert.ThrowsAsync<PermissionWriteNotSubmittedException>(() => OnPrem(write, failure));

        Assert.Same(failure, notSent.InnerException);
        Assert.Empty(_h.CallsTo("Invoke-Command"));
        Assert.Equal(PermissionChangeFailure.TheConnection, PermissionChangeFailure.StageOf(PermissionChangeFailure.TheWrite, notSent));
    }

    // ---- the bulk loops ------------------------------------------------------------------------------------------------

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ABulkRowWhoseWriteCannotConnect_IsRecordedAsBefore_InTheCausesOwnWords(bool mailbox)
    {
        // The bulk loops record a row's throw by its message alone, and the message of a write never sent is its cause's: the
        // row's error row and its entry read as they did before aud-a76. The row's location read comes before its write and
        // is not this test's subject: it is answered "Cloud" here, so the connection that cannot be had is the write's.
        var failure = new InvalidOperationException("the connect was refused");
        using var pool = PoolThatCannotConnect(failure);
        var resolver = ExchangeWriteHarness.ExchangeKnows(Typed, "shared@contoso.test", Checked);
        var email = Substitute.For<EmailService>(_h.Config, Substitute.For<ILogger<EmailService>>());
        // aud-a69: the trustee is someone - the directory holds their account.
        _h.Forest.AddUser("jdoe", upn: Trustee, mail: Trustee, proxies: [$"SMTP:{Trustee}"]);
        var validator = _h.NothingProtectedValidator(resolver);

        var bulk = mailbox
            ? await new MailboxLocatedInTheCloud(_h, pool).ProcessMailboxPermissionsCsvAsync(
                Csv("Target,User,FullAccess,SendAs,AutoMapping\n" + $"{Typed},{Trustee},True,False,False\n"), isAdd: true, validator,
                ExchangeWriteHarness.OperatorLogonName, _h.Audit, email, "10.0.0.5", "INC100", actingUser: _h.Operator, permission: WriteAuthorityStandIn.Permission(_ => true))
            : await new CalendarLocatedInTheCloud(_h, pool).ProcessCalendarPermissionsCsvAsync(
                Csv("Target,User,AccessRight\n" + $"{Typed},{Trustee},Reviewer\n"), isSet: true, validator,
                ExchangeWriteHarness.OperatorLogonName, _h.Audit, email, "10.0.0.5", "INC100", actingUser: _h.Operator, permission: WriteAuthorityStandIn.Permission(_ => true));

        Assert.Equal(0, bulk.SuccessCount);
        var entry = Assert.Single(bulk.Entries);
        Assert.Equal("ERROR", entry.Status);
        Assert.Equal(failure.Message, entry.Message);
        Assert.Equal($"{Typed}/{Trustee}: {failure.Message}", Assert.Single(bulk.Errors));
        var row = Assert.Single(_h.AuditRows(), r => r.GetProperty("action").GetString() == (mailbox ? "BulkAdd_Error" : "BulkSetCalendar_Error"));
        Assert.Equal("Failed", row.GetProperty("result").GetString());
        Assert.Equal(failure.Message, row.GetProperty("error").GetString());
        Assert.False(row.TryGetProperty(PermissionChangeFailure.AfterTheWriteAuditKey, out _)); // nothing had been written
    }

    // A row whose write returned and whose next step then fails, driven through the loop itself: the row stays the success
    // its write was, its later step is recorded under the row's own action with "_Error" - never the name a row that threw
    // before its write is recorded under - and the run's administrators' mail names it.
    [Theory]
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(false, true)]
    public async Task ABulkRowWrittenWhoseLaterStepFails_StaysASuccess_IsRecordedUnderItsOwnAction_AndIsInTheRunsMail(bool mailbox, bool nothingToSet)
    {
        if (nothingToSet)
        {
            // The entry is already at the level asked, and Exchange answers that nothing changed: the row's own words say so.
            _h.HoldsACalendarEntry(Trustee);
            _h.Warnings["Set-MailboxFolderPermission"] = "The command completed successfully but no settings of the folder have been modified.";
        }
        var resolver = ExchangeWriteHarness.ExchangeKnows(Typed, "shared@contoso.test", Checked);
        var email = Substitute.For<EmailService>(_h.Config, Substitute.For<ILogger<EmailService>>());
        _h.Forest.AddUser("jdoe", upn: Trustee, mail: Trustee, proxies: [$"SMTP:{Trustee}"]);
        var validator = _h.NothingProtectedValidator(resolver);
        var failure = new InvalidOperationException("the stand-in's step after the write failed");

        BulkOperationResult bulk;
        if (mailbox)
        {
            var service = new MailboxLocatedInTheCloud(_h, _h.Pool) { AfterACsvRowsWrite = () => throw failure };
            bulk = await service.ProcessMailboxPermissionsCsvAsync(
                Csv("Target,User,FullAccess,SendAs,AutoMapping\n" + $"{Typed},{Trustee},True,False,False\n"), isAdd: true, validator,
                ExchangeWriteHarness.OperatorLogonName, _h.Audit, email, "10.0.0.5", "INC100", actingUser: _h.Operator, permission: WriteAuthorityStandIn.Permission(_ => true));
        }
        else
        {
            var service = new CalendarLocatedInTheCloud(_h, _h.Pool) { AfterACsvRowsWrite = () => throw failure };
            bulk = await service.ProcessCalendarPermissionsCsvAsync(
                Csv("Target,User,AccessRight\n" + $"{Typed},{Trustee},Reviewer\n"), isSet: true, validator,
                ExchangeWriteHarness.OperatorLogonName, _h.Audit, email, "10.0.0.5", "INC100", actingUser: _h.Operator, permission: WriteAuthorityStandIn.Permission(_ => true));
        }

        var own = mailbox ? "BulkAdd_FullAccess" : "BulkSetCalendar";
        var entry = Assert.Single(bulk.Entries);
        Assert.Equal("SUCCESS", entry.Status);
        Assert.True(entry.LaterStepFailed);
        Assert.StartsWith(mailbox ? $"{Trustee} has been granted FullAccess"
            : nothingToSet ? CalendarPermissionService.NoChangeRow(Trustee, "Reviewer", Typed) : $"{Trustee} granted Reviewer permission on the calendar of ",
            entry.Message, StringComparison.Ordinal); // the row's own words first
        Assert.EndsWith($". The change was written, but {PermissionChangeFailure.AfterTheWrite} failed: {failure.Message}.", entry.Message, StringComparison.Ordinal);
        Assert.Equal(1, bulk.SuccessCount);
        Assert.Contains($"LATER STEP FAILED - data row 1: {Typed} / {Trustee} ", bulk.AdminMailDetail(), StringComparison.Ordinal);
        var rows = _h.AuditRows();
        Assert.Equal("Success", Assert.Single(rows, r => r.GetProperty("action").GetString() == own).GetProperty("result").GetString());
        var later = Assert.Single(rows, r => r.GetProperty("action").GetString() == own + PermissionChangeFailure.LaterStepRecordSuffix);
        Assert.Equal(entry.Message, later.GetProperty("error").GetString());
        // A cloud calendar row's later-step record shares its name with the record of a row that threw before its write:
        // its field tells the two apart.
        if (!mailbox)
            Assert.True(later.GetProperty(PermissionChangeFailure.AfterTheWriteAuditKey).GetBoolean());
    }

    [Fact]
    public async Task ACalendarRemovalWhoseRetryCannotBindAfterItsFirstSend_IsNoRefusalBeforeTheWrite_AndSaysTheRetryCouldNotBind()
    {
        // The first attempt sends its removal and meets the pre-flight error; the pool runs it again on a fresh connection,
        // where the mailbox can no longer be bound. Something was sent, so the change is no refusal before its write.
        _h.Failures["Remove-MailboxFolderPermission"] = PreFlight;
        var connects = 0;
        using var pool = new ExoConnectionPool(_h.Config, _h.ModuleConfig, _h.Enablement, NullLogger<ExoConnectionPool>.Instance, _h.Trace,
            (_, generation, _) =>
            {
                if (Interlocked.Increment(ref connects) > 1)
                    _h.Failures["Get-Mailbox"] = ExchangeWriteHarness.Refused("The mailbox could not be found by the stand-in.");
                var runspace = _h.OpenExchangeRunspace();
                var ps = PowerShell.Create();
                ps.Runspace = runspace;
                return new PooledRunspace(runspace, ps, generation, "stand-in");
            });

        var result = await new CalendarLocatedInTheCloud(_h, pool).RemoveCalendarPermissionAsync(Typed, ExchangeWriteHarness.Validated(Checked), Trustee,
            TestContext.Current.CancellationToken, WriteAuthorityStandIn.Allowing());

        Assert.Equal(2, connects);
        Assert.Single(_h.CallsTo("Remove-MailboxFolderPermission"));
        Assert.False(result.Success);
        Assert.Null(result.RefusedBeforeWrite); // the removal was sent: no refusal before it
        Assert.NotNull(result.WrittenGrantee); // for the grantee the first attempt named
        Assert.EndsWith(CalendarPermissionService.RetryNotBound, result.Message, StringComparison.Ordinal);
    }

    /// <summary>A pool whose first connect gives a stand-in session and whose every later connect throws <paramref name="failure"/>.</summary>
    private ExoConnectionPool PoolThatConnectsOnce(Exception failure)
    {
        var connects = 0;
        return new ExoConnectionPool(_h.Config, _h.ModuleConfig, _h.Enablement, NullLogger<ExoConnectionPool>.Instance, _h.Trace,
            (_, generation, _) =>
            {
                if (Interlocked.Increment(ref connects) > 1)
                    throw failure;
                var runspace = _h.OpenExchangeRunspace();
                var ps = PowerShell.Create();
                ps.Runspace = runspace;
                return new PooledRunspace(runspace, ps, generation, "stand-in");
            });
    }

    [Fact]
    public async Task ABulkRowThatThrowsOnceItsWriteWasSent_IsUnconfirmed_FiledUndetermined_AndOneThatThrowsBeforeIt_IsFailed_AsBefore()
    {
        // The one cloud write that throws after its command was sent: the Calendar removal, run again by the pool when its
        // session answers with the pre-flight error. Row 1's first attempt sends its command and the retry cannot connect;
        // row 2 cannot connect at all, so nothing of it was sent.
        var failure = new InvalidOperationException("the connect was refused");
        using var pool = PoolThatConnectsOnce(failure);
        _h.Failures["Remove-MailboxFolderPermission"] = PreFlight;
        var resolver = ExchangeWriteHarness.ExchangeKnows(Typed, "shared@contoso.test", Checked);
        var email = Substitute.For<EmailService>(_h.Config, Substitute.For<ILogger<EmailService>>());

        var bulk = await new CalendarLocatedInTheCloud(_h, pool).ProcessCalendarPermissionsCsvAsync(
            Csv("Target,User,AccessRight\n" + $"{Typed},{Trustee},\n{Typed},other@contoso.test,\n"), isSet: false, _h.NothingProtectedValidator(resolver),
            ExchangeWriteHarness.OperatorLogonName, _h.Audit, email, "10.0.0.5", "INC100", actingUser: _h.Operator, permission: WriteAuthorityStandIn.Permission(_ => true));

        const string unknown = "Whether the change was made could not be confirmed: the write failed: the connect was refused. Check the permissions before trying again.";
        Assert.Single(_h.CallsTo("Remove-MailboxFolderPermission"));
        Assert.Equal(0, bulk.SuccessCount);
        Assert.Equal(2, bulk.FailedCount);
        Assert.Equal(2, bulk.Entries.Count);
        Assert.Equal(("ERROR", unknown, true), (bulk.Entries[0].Status, bulk.Entries[0].Message, bulk.Entries[0].Unconfirmed));
        Assert.Equal(("ERROR", failure.Message, false), (bulk.Entries[1].Status, bulk.Entries[1].Message, bulk.Entries[1].Unconfirmed));
        Assert.True(bulk.AnyUnconfirmed);
        Assert.Contains($"UNCONFIRMED - ", bulk.AdminMailDetail(), StringComparison.Ordinal);
        Assert.Contains($"{Typed} / {Trustee} (Calendar): {unknown}", bulk.AdminMailDetail(), StringComparison.Ordinal);

        var rows = _h.AuditRows().Where(r => r.GetProperty("action").GetString() == "BulkRemoveCalendar_Error").ToList();
        Assert.Equal(2, rows.Count);
        Assert.Equal(("Undetermined", unknown), (rows[0].GetProperty("result").GetString(), rows[0].GetProperty("error").GetString()));
        Assert.Equal(("Failed", failure.Message), (rows[1].GetProperty("result").GetString(), rows[1].GetProperty("error").GetString()));
    }

    [Theory]
    [InlineData(PermissionChangeFailure.BeforeTheWrite, false, false)]
    [InlineData(PermissionChangeFailure.TheWrite, true, false)]
    [InlineData(PermissionChangeFailure.TheWrite, false, true)]
    [InlineData(PermissionChangeFailure.AfterTheWrite, false, true)]
    public void ABulkRowsThrow_IsReadAsTheSingleChangeReadsIt_SentOnlyFromTheWriteOn(string step, bool neverSent, bool sent)
    {
        var cause = new InvalidOperationException("the stand-in failed");
        Exception thrown = neverSent ? new PermissionWriteNotSubmittedException(cause) : cause;

        var (said, filedAs, wasSent, status) = PermissionChangeFailure.BulkRowThrow(step, thrown);

        Assert.Equal(sent, wasSent);
        Assert.Equal(sent ? AuditResult.Undetermined : null, filedAs);
        Assert.Equal(sent ? PermissionChangeFailure.Banner(step, thrown) : cause.Message, said);
        Assert.Equal("ERROR", status);
    }

    // ---- once the write has returned, its result is the change's: a single change and a CSV row say the same ---------

    private const string LaterStep = "the stand-in failed";
    private const string Owner = "the notice to the mailbox owner"; // the step in hand when the throw came
    private const string Unsent = "the notification to the administrators; the notice to the grantee; the notice to the mailbox owner; "
        + "the follow-up for a Send As written on one side only";

    public static TheoryData<string, string, string, bool> ResultsAWriteReturned => new()
    {
        { "written", "SUCCESS", $"{Trustee} has been granted FullAccess rights to {Typed}. The change was written, but {Owner} failed: {LaterStep}.", false },
        { "refused", "FAILED", $"Refused: nothing of it could be bound. Nothing was written. A later step also failed, {Owner}: {LaterStep}.", false },
        { "failed", "FAILED", $"Failed on {Typed}: FullAccess: Access is denied. A later step also failed, {Owner}: {LaterStep}.", false },
        { "unknown", "FAILED", $"Whether FullAccess was granted on {Typed} could not be confirmed: the session was lost. Check the permissions before trying again. A later step also failed, {Owner}: {LaterStep}.", true },
    };

    private static PermissionResult Returned(string what) => what switch
    {
        "written" => PermissionResult.Ok($"{Trustee} has been granted FullAccess rights to {Typed}"),
        "refused" => PermissionResult.Fail("Refused: nothing of it could be bound. Nothing was written."),
        "failed" => PermissionResult.Fail($"Failed on {Typed}: FullAccess: Access is denied"),
        _ => MailboxPermissionOutcome.ForGrant(Typed, Trustee, [RightOutcome.Unanswered("FullAccess", "the session was lost")]),
    };

    [Theory]
    [MemberData(nameof(ResultsAWriteReturned))]
    public void ABulkRowsThrow_OnceItsWriteHasReturned_LeavesTheRowWhatItsResultSays_AndAddsTheStepThatFailed(string what, string status, string said, bool unconfirmed)
    {
        // A row's write has returned, and a step after it throws: the row is said as its result says - never as "The
        // change was written" for a refusal - and is unconfirmed only when the write itself left it so.
        var recorded = new List<(string Said, AuditResult FiledAs)>();
        var row = PermissionChangeFailure.BulkRowLaterStep(PermissionChangeFailure.TellingTheOwner, new InvalidOperationException(LaterStep + "."), Returned(what),
            ownRecordWritten: true, people: false, followUp: false, (text, filedAs) => { recorded.Add((text, filedAs)); return JsonlWriteOutcome.Written; },
            NullLogger.Instance, Typed);

        Assert.Equal(said, row.Said);
        Assert.Equal(status, row.Status);
        Assert.Equal(unconfirmed, row.Unconfirmed); // only what the write itself left unknown
        Assert.False(row.AuditRowNotWritten);
        Assert.Equal(what == "written", row.Said.Contains("The change was written", StringComparison.Ordinal));

        // The later step's record, beside the row's own, says what the row says; it keeps an unknown outcome Undetermined.
        Assert.Equal((said, unconfirmed ? AuditResult.Undetermined : AuditResult.Failed), Assert.Single(recorded));
    }

    [Theory]
    [MemberData(nameof(ResultsAWriteReturned))]
    public async Task ASingleChangesLaterStep_SaysTheSameOfAResultInHand_AndShowsTheChangeAsWhatItsWriteReturned(string what, string status, string said, bool unconfirmed)
    {
        // The single change's handlers hand their catch the write's own result: it is the result shown - a change that
        // was written is not shown, or recorded, as one that failed.
        var written = Returned(what);
        var recorded = new List<(string Said, AuditResult FiledAs)>();
        var toldUnconfirmed = new List<string>();

        var shown = await PermissionChangeFailure.LaterStepFailedAsync(PermissionChangeFailure.TellingTheOwner, new InvalidOperationException(LaterStep), written,
            ownRecordWritten: true, people: false, followUp: false, (text, filedAs) => { recorded.Add((text, filedAs)); return JsonlWriteOutcome.Written; },
            text => { toldUnconfirmed.Add(text); return Task.CompletedTask; }, NullLogger.Instance, Typed);

        Assert.Equal(said, shown.Message);
        Assert.Equal(status == "SUCCESS", shown.Success);
        Assert.Equal(unconfirmed, shown.Unconfirmed);
        Assert.Equal(written.AppliedRights, shown.AppliedRights);
        Assert.Equal((said, unconfirmed ? AuditResult.Undetermined : AuditResult.Failed), Assert.Single(recorded));
        Assert.Empty(toldUnconfirmed); // the administrators' notification had gone before the step that failed
    }

    [Theory]
    [InlineData(PermissionChangeFailure.AfterTheWrite, Unsent)]
    [InlineData(PermissionChangeFailure.TellingTheAdministrators, Unsent)]
    [InlineData(PermissionChangeFailure.TellingTheGrantee, "the notice to the grantee; the notice to the mailbox owner; the follow-up for a Send As written on one side only")]
    [InlineData(PermissionChangeFailure.TellingTheOwner, "the notice to the mailbox owner; the follow-up for a Send As written on one side only")]
    [InlineData(PermissionChangeFailure.TheFollowUp, "the follow-up for a Send As written on one side only")]
    [InlineData(PermissionChangeFailure.Finishing, "")]
    public void AThrowAfterTheWrite_LeavesUnsentTheNoticeInHandAndThoseAfterIt_AndTheResultNamesThem(string step, string unsent)
    {
        var notSent = PermissionChangeFailure.NotSent(step, administrators: true, people: true, followUp: true);

        Assert.Equal(unsent, string.Join("; ", notSent));
        Assert.Equal($"{Trustee} has been granted FullAccess rights to {Typed}. The change was written, but {step} failed: {LaterStep}." + (unsent.Length == 0 ? "" : $" Not sent: {unsent}."),
            PermissionChangeFailure.LaterStep(step, new InvalidOperationException(LaterStep), Returned("written"), notSent).Said);

        // Only what the change owed: a CSV row has no administrators' mail of its own, a result nobody is told of owes
        // the grantee and the owner nothing, and one with no half-applied Send As owes no follow-up.
        Assert.DoesNotContain(PermissionChangeFailure.TellingTheAdministrators, PermissionChangeFailure.NotSent(step, administrators: false, people: true, followUp: true));
        Assert.All(PermissionChangeFailure.NotSent(step, administrators: true, people: false, followUp: false),
            notice => Assert.Equal(PermissionChangeFailure.TellingTheAdministrators, notice));
    }

    [Fact]
    public void AGranteeThatIsNoPersonToTell_IsOwedNoNotice_WhileTheOwnerStillIs()
    {
        // A calendar's built-in entry, a well-known principal: the owner's notice is still owed, the grantee's never was.
        var notSent = PermissionChangeFailure.NotSent(PermissionChangeFailure.AfterTheWrite, administrators: true, people: true, followUp: false, grantee: false);

        Assert.Equal([PermissionChangeFailure.TellingTheAdministrators, PermissionChangeFailure.TellingTheOwner], notSent);
    }

    [Fact]
    public void AWrittenChangesOwnWarning_StandsBeforeTheStepThatFailedAfterIt()
    {
        // A removal that left the grantee able to send says so in its own message: a later step's failure is added to it,
        // never put in its place.
        const string warned = $"SendAs rights removed for {Trustee} on {Typed}, but an inherited entry still grants it, so {Trustee} can still send as this mailbox.";

        var said = PermissionChangeFailure.LaterStep(PermissionChangeFailure.TellingTheOwner, new InvalidOperationException(LaterStep),
            PermissionResult.Ok(warned), []).Said;

        Assert.Equal($"{warned} The change was written, but {Owner} failed: {LaterStep}.", said);
    }

    [Fact]
    public void AResultsOwnWordsThatCannotBeMade_LeaveItAsTheWriteReturnedIt()
    {
        var written = PermissionResult.Ok("as returned");

        Assert.Equal("as said", PermissionChangeFailure.InItsOwnWords(written, returned => returned.WithMessage("as said")).Message);
        Assert.Same(written, PermissionChangeFailure.InItsOwnWords(written, _ => throw new InvalidOperationException("the words cannot be made")));
    }

    [Fact]
    public void WhatAnOnPremisesChangesPeopleAreToldOf_IsOneAnswer_EmptyForASendAsAlreadyInPlaceOnBothSides()
    {
        var inPlace = new PermissionResult
        {
            Success = true,
            AppliedRights = ["SendAs"],
            SendAsSides = [new SendAsSide(SendAsSide.OnPremises, SendAsSideState.Unchanged), new SendAsSide(SendAsSide.ExchangeOnline, SendAsSideState.Unchanged)],
        };
        var fullAccess = new PermissionResult { Success = true, AppliedRights = ["FullAccess"] };

        Assert.Equal("", MailboxPermissionService.PeopleToTellOf(inPlace, "SendAs", grant: true));
        Assert.Equal("FullAccess", MailboxPermissionService.PeopleToTellOf(fullAccess, "FullAccess", grant: true));
        Assert.Equal("", MailboxPermissionService.PeopleToTellOf(PermissionResult.Fail("refused"), "FullAccess", grant: true));
    }

    [Theory]
    [InlineData(PermissionChangeFailure.AfterTheWrite, true)]
    [InlineData(PermissionChangeFailure.TellingTheAdministrators, true)]
    [InlineData(PermissionChangeFailure.TellingTheGrantee, false)]
    public async Task ASingleChangeWhoseOutcomeIsUnknown_KeepsItsUnconfirmedTreatment_WhenALaterStepThrowsBeforeTheAdministratorsWereTold(string step, bool tells)
    {
        // The ordinary notification tells the administrators an unknown outcome is unconfirmed. A throw before it left
        // them untold: they are told here, and their notice is then not among those left unsent.
        var recorded = new List<(string Said, AuditResult FiledAs)>();
        var toldUnconfirmed = new List<string>();

        var shown = await PermissionChangeFailure.LaterStepFailedAsync(step, new InvalidOperationException(LaterStep), Returned("unknown"),
            ownRecordWritten: true, people: false, followUp: false, (text, filedAs) => { recorded.Add((text, filedAs)); return JsonlWriteOutcome.Written; },
            text => { toldUnconfirmed.Add(text); return Task.CompletedTask; }, NullLogger.Instance, Typed);

        Assert.True(shown.Unconfirmed);
        Assert.False(shown.Success);
        Assert.Equal(tells ? [shown.Message] : [], toldUnconfirmed);
        Assert.DoesNotContain("Not sent", shown.Message, StringComparison.Ordinal);
        Assert.Equal(AuditResult.Undetermined, Assert.Single(recorded).FiledAs);
    }

    [Theory]
    [InlineData(true, true, "", false)]
    [InlineData(false, true, " The audit row could not be written.", true)]
    [InlineData(true, false, " The record of the step that failed could not be written.", false)]
    [InlineData(false, false, " The audit row could not be written. The record of the step that failed could not be written.", true)]
    public async Task ARecordThatCouldNotBeWritten_IsNamedForWhichItWas_AndARowIsNotRecordedOnlyWhenItsOwnRecordIsMissing(bool own, bool later, string notes, bool notRecorded)
    {
        // Two records: the change's own, and the later step's. Each is named for what it is, and neither a record nor a
        // logger that throws leaves the catch.
        JsonlWriteOutcome Record(string said, AuditResult filedAs) => later ? JsonlWriteOutcome.Written : throw new InvalidOperationException("the disk is full");
        var thrown = new InvalidOperationException(LaterStep);

        var row = PermissionChangeFailure.BulkRowLaterStep(PermissionChangeFailure.Finishing, thrown, Returned("written"), own, people: true, followUp: true,
            Record, new LoggerThatThrows<MailboxPermissionService>(), Typed);
        var single = await PermissionChangeFailure.LaterStepFailedAsync(PermissionChangeFailure.Finishing, thrown, Returned("written"), own, people: true, followUp: true,
            Record, _ => Task.CompletedTask, new LoggerThatThrows<MailboxPermissionService>(), Typed);

        var said = $"{Trustee} has been granted FullAccess rights to {Typed}. The change was written, but {PermissionChangeFailure.Finishing} failed: {LaterStep}." + notes;
        Assert.Equal(said, row.Said);
        Assert.Equal(said, single.Message);
        Assert.Equal("SUCCESS", row.Status);
        Assert.True(single.Success);
        Assert.Equal(notRecorded, row.AuditRowNotWritten); // the run's administrator mail names a written row whose own record is missing
    }

    /// <summary>A logger that throws for every warning it is given: a sink that is gone.</summary>
    internal sealed class LoggerThatThrows<T> : ILogger<T>
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (logLevel == LogLevel.Warning)
                throw new InvalidOperationException("the log sink is gone");
        }
    }

    [Fact]
    public void TheGuardRoundARecord_WhoseLoggerThrows_StillAnswersThatTheRowWasNotWritten_AndLetsNothingOut()
    {
        var logger = new LoggerThatThrows<MailboxPermissionService>();
        JsonlWriteOutcome Throws() => throw new InvalidOperationException("the disk is full");

        var recorded = SelfGrantRefusalRecord.Recorded(Throws, logger, Typed, MailboxPermissionService.BulkRowRecord);
        var suffix = SelfGrantRefusalRecord.NotRecordedSuffix(Throws, logger, Typed, MailboxPermissionService.BulkRowRecord);
        var banner = SelfGrantRefusalRecord.Banner("Refused.", Throws, logger, Typed);

        Assert.False(recorded);
        Assert.Equal(" The audit row could not be written.", suffix);
        Assert.Equal("Refused. The audit row could not be written.", banner);
    }

    [Theory]
    [InlineData(true, true)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(false, false)]
    public async Task ABulkRowWhoseRecordCannotBeWritten_AndWhoseLoggerThrows_KeepsItsOwnResult_AndTheRunGoesOn(bool mailbox, bool written)
    {
        // The guard round a row's record tells a logger when the record throws. A logger that throws there is the one
        // thing that could leave the guard once the row's write has returned - and again from the catch it would land
        // in, ending the run. The guard lets neither out: each row is the row its write returned.
        const string refusal = "Access is denied for the stand-in.";
        TheTrusteeHoldsAnEntry();
        if (!written)
            _h.Failures[mailbox ? "Add-MailboxPermission" : "Set-MailboxFolderPermission"] = ExchangeWriteHarness.Refused(refusal);
        var resolver = ExchangeWriteHarness.ExchangeKnows(Typed, "shared@contoso.test", Checked);
        var email = Substitute.For<EmailService>(_h.Config, Substitute.For<ILogger<EmailService>>());
        _h.Forest.AddUser("jdoe", upn: Trustee, mail: Trustee, proxies: [$"SMTP:{Trustee}"]);
        var validator = _h.NothingProtectedValidator(resolver);
        AuditService throws = null!; // every record throws a NullReferenceException where it is written

        var bulk = mailbox
            ? await new MailboxLocatedInTheCloud(_h, _h.Pool, new LoggerThatThrows<MailboxPermissionService>()).ProcessMailboxPermissionsCsvAsync(
                Csv("Target,User,FullAccess,SendAs,AutoMapping\n" + $"{Typed},{Trustee},True,False,False\n{Typed},{Trustee},True,False,False\n"), isAdd: true, validator,
                ExchangeWriteHarness.OperatorLogonName, throws, email, "10.0.0.5", "INC100", actingUser: _h.Operator, permission: WriteAuthorityStandIn.Permission(_ => true))
            : await new CalendarLocatedInTheCloud(_h, _h.Pool, new LoggerThatThrows<CalendarPermissionService>()).ProcessCalendarPermissionsCsvAsync(
                Csv("Target,User,AccessRight\n" + $"{Typed},{Trustee},Reviewer\n{Typed},{Trustee},Reviewer\n"), isSet: true, validator,
                ExchangeWriteHarness.OperatorLogonName, throws, email, "10.0.0.5", "INC100", actingUser: _h.Operator, permission: WriteAuthorityStandIn.Permission(_ => true));

        const string notWritten = " The audit row could not be written.";
        Assert.Equal(2, _h.Writes.Count); // both rows' writes were sent, and returned
        Assert.Equal(2, bulk.Entries.Count);
        Assert.False(bulk.AnyUnconfirmed);
        Assert.All(bulk.Entries, entry =>
        {
            Assert.Equal(written ? "SUCCESS" : "FAILED", entry.Status);
            Assert.Equal(mailbox ? "FullAccess" : "Reviewer", entry.Permission);
            Assert.EndsWith(notWritten, entry.Message, StringComparison.Ordinal);
            Assert.DoesNotContain("step", entry.Message, StringComparison.Ordinal); // no step of the row failed: its record was not written, and that is said
            Assert.Equal(written, entry.AuditRowNotWritten);
            if (!written)
                Assert.Contains(refusal.TrimEnd('.'), entry.Message, StringComparison.Ordinal);
        });
        Assert.Equal(written ? (2, 0) : (0, 2), (bulk.SuccessCount, bulk.FailedCount));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AnAuditWriterThatThrows_EndsNeitherARefusedRowNorTheRun_AndEachRowSaysItsAuditRowWasNotWritten(bool mailbox)
    {
        // Three rows that never reach a write - no target, no user, and one whose write cannot connect - and a writer
        // that throws on every record. Each row's refusal stands, said with the unwritten audit row; the run completes.
        var failure = new InvalidOperationException("the connect was refused");
        using var pool = PoolThatCannotConnect(failure);
        var resolver = ExchangeWriteHarness.ExchangeKnows(Typed, "shared@contoso.test", Checked);
        var email = Substitute.For<EmailService>(_h.Config, Substitute.For<ILogger<EmailService>>());
        _h.Forest.AddUser("jdoe", upn: Trustee, mail: Trustee, proxies: [$"SMTP:{Trustee}"]);
        var validator = _h.NothingProtectedValidator(resolver);
        AuditService throws = null!; // every record throws a NullReferenceException where it is written

        var bulk = mailbox
            ? await new MailboxLocatedInTheCloud(_h, pool).ProcessMailboxPermissionsCsvAsync(
                Csv("Target,User,FullAccess,SendAs,AutoMapping\n" + $",{Trustee},True,False,False\n{Typed},,True,False,False\n{Typed},{Trustee},True,False,False\n"),
                isAdd: true, validator, ExchangeWriteHarness.OperatorLogonName, throws, email, "10.0.0.5", "INC100", actingUser: _h.Operator, permission: WriteAuthorityStandIn.Permission(_ => true))
            : await new CalendarLocatedInTheCloud(_h, pool).ProcessCalendarPermissionsCsvAsync(
                Csv("Target,User,AccessRight\n" + $",{Trustee},Reviewer\n{Typed},,Reviewer\n{Typed},{Trustee},Reviewer\n"),
                isSet: true, validator, ExchangeWriteHarness.OperatorLogonName, throws, email, "10.0.0.5", "INC100", actingUser: _h.Operator, permission: WriteAuthorityStandIn.Permission(_ => true));

        const string notWritten = " The audit row could not be written.";
        Assert.Equal(3, bulk.TotalRows);
        Assert.Equal(3, bulk.FailedCount);
        Assert.Equal(["No target specified" + notWritten, "No user specified" + notWritten, failure.Message + notWritten], bulk.Entries.Select(entry => entry.Message));
        Assert.Equal(["FAILED", "FAILED", "ERROR"], bulk.Entries.Select(entry => entry.Status));
        Assert.All(bulk.Errors, error => Assert.EndsWith(notWritten, error, StringComparison.Ordinal));
        Assert.False(bulk.AnyUnconfirmed);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ABulkRowThatSucceeds_WhoseAuditRowIsNotWritten_StaysASuccess_AndIsNamedInTheRunsAdministratorMail(bool mailbox)
    {
        var resolver = ExchangeWriteHarness.ExchangeKnows(Typed, "shared@contoso.test", Checked);
        var email = Substitute.For<EmailService>(_h.Config, Substitute.For<ILogger<EmailService>>());
        _h.Forest.AddUser("jdoe", upn: Trustee, mail: Trustee, proxies: [$"SMTP:{Trustee}"]);
        var validator = _h.NothingProtectedValidator(resolver);
        AuditService throws = null!; // every record throws a NullReferenceException where it is written

        var bulk = mailbox
            ? await MailboxService(_h.Pool).ProcessMailboxPermissionsCsvAsync(
                Csv("Target,User,FullAccess,SendAs,AutoMapping\n" + $"{Typed},{Trustee},True,False,False\n"), isAdd: true, validator,
                ExchangeWriteHarness.OperatorLogonName, throws, email, "10.0.0.5", "INC100", actingUser: _h.Operator, permission: WriteAuthorityStandIn.Permission(_ => true))
            : await CalendarService(_h.Pool).ProcessCalendarPermissionsCsvAsync(
                Csv("Target,User,AccessRight\n" + $"{Typed},{Trustee},Reviewer\n"), isSet: true, validator,
                ExchangeWriteHarness.OperatorLogonName, throws, email, "10.0.0.5", "INC100", actingUser: _h.Operator, permission: WriteAuthorityStandIn.Permission(_ => true));

        Assert.Equal(1, bulk.SuccessCount);
        Assert.Equal(0, bulk.FailedCount);
        var entry = Assert.Single(bulk.Entries);
        Assert.Equal("SUCCESS", entry.Status);
        Assert.True(entry.AuditRowNotWritten);
        Assert.EndsWith(" The audit row could not be written.", entry.Message, StringComparison.Ordinal);
        var mail = bulk.AdminMailDetail()!.Split('\n');
        Assert.Equal("1 row(s) succeeded but the audit row could not be written: the change was made and the audit log does not show it.", mail[0]);
        Assert.StartsWith("NOT RECORDED - ", mail[1], StringComparison.Ordinal);
        Assert.EndsWith($": {Typed} / {Trustee} ({(mailbox ? "FullAccess" : "Reviewer")})", mail[1], StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task TheRowNumberTheAdministratorMailGives_IsTheRowsPlaceAmongTheDataRows_NotItsLineInTheFile(bool mailbox)
    {
        // Line 1 is the header and lines 3 and 4 are blank: the second row of data is on line 5 of the file.
        var email = Substitute.For<EmailService>(_h.Config, Substitute.For<ILogger<EmailService>>());
        var validator = _h.NothingProtectedValidator(ExchangeWriteHarness.ExchangeKnows(Typed, "shared@contoso.test", Checked));

        var bulk = mailbox
            ? await MailboxService(_h.Pool).ProcessMailboxPermissionsCsvAsync(
                Csv("Target,User,FullAccess,SendAs,AutoMapping\n" + $",first@contoso.test,True,False,False\n\n\n,second@contoso.test,True,False,False\n"), isAdd: true, validator,
                ExchangeWriteHarness.OperatorLogonName, _h.Audit, email, "10.0.0.5", "INC100", actingUser: _h.Operator, permission: WriteAuthorityStandIn.Permission(_ => true))
            : await CalendarService(_h.Pool).ProcessCalendarPermissionsCsvAsync(
                Csv("Target,User,AccessRight\n" + ",first@contoso.test,Reviewer\n\n\n,second@contoso.test,Reviewer\n"), isSet: true, validator,
                ExchangeWriteHarness.OperatorLogonName, _h.Audit, email, "10.0.0.5", "INC100", actingUser: _h.Operator, permission: WriteAuthorityStandIn.Permission(_ => true));

        Assert.Equal(2, bulk.TotalRows);
        var mail = bulk.AdminMailDetail()!.Split('\n');
        Assert.StartsWith("FAILED - data row 1:  / first@contoso.test ", mail[1], StringComparison.Ordinal);
        Assert.StartsWith("FAILED - data row 2:  / second@contoso.test ", mail[2], StringComparison.Ordinal);
        Assert.Equal("A data row's number is its place among the rows of data: the header line and blank lines are not counted. It is not the line number in the file.", mail[3]);
        Assert.Equal("second@contoso.test", bulk.Entries[1].User); // and its place in the run's report, whose rows are the entries in order
    }

    /// <summary>Mailbox Permissions over <paramref name="pool"/>, its location read answered "Cloud" without asking Exchange.</summary>
    private sealed class MailboxLocatedInTheCloud(ExchangeWriteHarness h, ExoConnectionPool pool, ILogger<MailboxPermissionService>? logger = null)
        : MailboxPermissionService(pool, null!, logger ?? NullLogger<MailboxPermissionService>.Instance, h.Config, null!, h.Trace)
    {
        public override Task<string> GetMailboxLocationAsync(ValidatedMailbox? mailbox, CancellationToken cancellationToken = default) => Task.FromResult("Cloud");
    }

    /// <summary>Calendar Permissions, as <see cref="MailboxLocatedInTheCloud"/>.</summary>
    private sealed class CalendarLocatedInTheCloud(ExchangeWriteHarness h, ExoConnectionPool pool, ILogger<CalendarPermissionService>? logger = null)
        : CalendarPermissionService(pool, null!, logger ?? NullLogger<CalendarPermissionService>.Instance, h.Config, null!, h.Trace)
    {
        public override Task<string> GetMailboxLocationAsync(ValidatedMailbox? mailbox, CancellationToken cancellationToken = default) => Task.FromResult("Cloud");
    }

    private static MemoryStream Csv(string text) => new(Encoding.UTF8.GetBytes(text));
}
