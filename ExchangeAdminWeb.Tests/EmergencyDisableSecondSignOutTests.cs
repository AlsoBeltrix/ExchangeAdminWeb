using System.Net;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using ExchangeAdminWeb.Modules;
using ExchangeAdminWeb.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using static ExchangeAdminWeb.Tests.MigrationStubExchange;
using static ExchangeAdminWeb.Tests.SubmittedValueHarness;
using Page = ExchangeAdminWeb.Components.Pages.EmergencyDisable;

namespace ExchangeAdminWeb.Tests;

/// <summary>
/// An account synced from on-premises stays enabled in the cloud until the next directory sync, so the sessions revoked
/// at the disable do not cover a sign-in made in that window. The disable says so and records a second sign-out as
/// owed; the second sign-out revokes again only once the cloud shows the account disabled.
/// </summary>
/// <remarks>
/// Behaviour, end to end over stand-ins: the real service, configuration store, vault client and Graph client run over
/// <see cref="GraphVaultHarness"/>'s network, the directory steps in a local session whose cmdlets are functions
/// (<see cref="DirectoryModuleImportTests.StandIn"/>), and the mail through a substitute. Nothing reaches a directory,
/// a vault, Graph or a mail relay.
/// </remarks>
public sealed partial class EmergencyDisableSecondSignOutTests : IDisposable
{
    private const string SecurityTeam = "soc@example.test";
    private const string Administrators = "admins@example.test";
    private const string Ticket = "INC0001";
    private const string Operator = @"EXAMPLE\operator";

    private const string AccountSid = "S-1-5-21-1000000000-1000000000-1000000000-1107";
    private const string AnotherSid = "S-1-5-21-1000000000-1000000000-1000000000-2208";
    private const string CloudId = "9a3b2c1d-0e4f-4a5b-8c6d-7e8f9a0b1c2d";

    // The validated on-premises account, with the SID the directory read for it.
    private static readonly ResolvedDirectoryPrincipal Account = DirectoryModuleImportTests.Target with { ObjectSid = AccountSid };

    // The writes as the stand-in directory notes them: each addressed to the account's object GUID.
    private static readonly string DisableSent = $"Set-ADUser|{Account.ObjectGuid}|Enabled";
    private static readonly string ResetSent = $"Set-ADAccountPassword|{Account.ObjectGuid}";
    private static readonly string StampSent = $"Set-ADUser|{Account.ObjectGuid}|info";
    private static readonly string MoveSent = $"Move-ADObject|{Account.ObjectGuid}|{LockdownOu}";

    private readonly GraphVaultHarness _h = new();
    private readonly EmailService _email = Substitute.For<EmailService>(
        new ConfigurationBuilder().Build(), Substitute.For<ILogger<EmailService>>());
    private readonly List<string> _directoryCalls = [];
    private readonly List<string> _graphCalls = [];

    // Each Graph request made of one user - a read or a write - as it was addressed: the method and the path.
    private readonly List<string> _graphPaths = [];

    // The searches of users by on-premises SID, each as its query was asked; and every Graph request in the order it
    // was sent, a search as "SEARCH by SID" and the others as they are in _graphPaths.
    private readonly List<string> _sidSearches = [];
    private readonly List<string> _graphRequests = [];

    // What the search answers when it is not what a tenant holds: a status in place of a list, or a body a test gives.
    private HttpStatusCode? _sidSearchStatus;
    private string? _sidSearchBody;

    // Addresses - a user principal name or an object id - a read of one user answers 404 for, whatever the tenant holds.
    private readonly HashSet<string> _notFoundAt = new(StringComparer.OrdinalIgnoreCase);

    // The cloud account as Graph answers it. A null enabled state is a read Graph refuses.
    private bool? _cloudEnabled = true;
    private bool _synced = true;

    // When set, what each read of the account in turn answers for its enabled state (the last entry for every read
    // after it); null in it is a read Graph refuses. Unset, every read answers _cloudEnabled.
    private bool?[]? _cloudEnabledByRead;
    private int _cloudReads;

    // The read of the account, counted within a run, from which it carries another account's SID, or is no longer synced.
    private int? _anotherSidFromRead;
    private int? _notSyncedFromRead;

    // A directory sync carries the on-premises disable to the cloud the moment the revoke has been taken: every read
    // after it finds the account disabled.
    private bool _syncLandsRightAfterTheRevoke;

    // Whether Entra ID holds the account at all, and the on-premises SID it reports for it (null: none). Until a test
    // says otherwise the cloud object is what a tenant holds: one synced from this account carries this account's SID,
    // and one that is not synced - created in the cloud under the same name - carries none.
    private const string AsATenantReportsIt = "(as a tenant reports it)";
    private bool _cloudExists = true;

    // The object id of the cloud account the tenant holds under the SID and the name: another object, once a test
    // replaces it.
    private string _cloudObjectId = CloudId;

    // The cloud account's own user principal name, when it is not the on-premises account's.
    private string? _cloudUpn;

    // The on-premises account a synced cloud account is reported synced from: null, this account where it was looked
    // up; "", none reported.
    private string? _cloudSourceDn;
    private string? _cloudSid = AsATenantReportsIt;
    private string? CloudSid => _cloudSid == AsATenantReportsIt ? (_synced ? AccountSid : null) : _cloudSid;

    // What the answer carries for onPremisesSyncEnabled when it is neither true nor null: nothing ("absent"), or text.
    private string? _syncStateUnanswered;
    // What Entra ID answers the revoke: made, or - false - refused with a 403; or the status a test sets instead.
    private bool _revokeAnswers = true;
    private HttpStatusCode? _revokeStatus;
    private string? _revokeBody;

    // What Entra ID answers the cloud disable when it does not make it; unset, it is made.
    private HttpStatusCode? _cloudDisableStatus;

    // The revoke's request is taken and no answer comes back: the connection drops. Or the send fails as a test says.
    private bool _revokeConnectionDrops;
    private Exception? _revokeSendFails;

    // How many Graph token requests are answered before the token endpoint starts refusing; null answers them all.
    // Each token then lasts a second, so every Graph request asks for one.
    private int? _tokensBeforeTheEndpointRefuses;
    private int _tokenRequests;
    private bool _directoryRefusesTheDisable;
    private bool _directoryRefusesThePasswordReset;

    // A write that ends in an error once it was sent - the directory session times out. "made": the write is in
    // the directory all the same; "not made": it is not. Unset, the write answers. And whether the directory then
    // answers the read that looks for it: a read after such a write that cannot be made.
    private string? _disableEndsInAnError;
    private string? _moveEndsInAnError;
    private bool _passwordResetIsNotAnswered;

    // The reset is sent and ends in an error that names no refusal (a bare thrown string).
    private bool _passwordResetEndsInAnUnclassifiedError;

    // The previous-OU stamp ends in an error once it was sent: "made", it is in the Notes all the same; "not made", not.
    private string? _stampEndsInAnError;
    private bool _readBackCannotBeMade;

    // The directory sessions a run opens for its writes cannot be opened: the writes are never sent.
    private bool _writeSessionsCannotBeOpened;

    // Someone else moves the account while a write's ask is held (a test notes MovedMeanwhile among the directory calls):
    // from then on it is at MovedMeanwhileTo - and, when a test says so, another object holds the name it had.
    private const string MovedMeanwhile = "MovedMeanwhile";
    private const string MovedMeanwhileTo = "CN=Alex Doe,OU=Elsewhere,DC=example,DC=test";
    private bool _anotherObjectAtTheOldName;

    // While a write's ask is held the directory stops answering (DirectoryDownMeanwhile among the calls: every read of
    // the account throws an error that names no answer), or answers definitely that no object has the account's GUID
    // (DeletedMeanwhile: the AD module's not-found, ObjectNotFound).
    private const string DirectoryDownMeanwhile = "DirectoryDownMeanwhile";
    private const string DeletedMeanwhile = "DeletedMeanwhile";

    // Someone else edits the account's Notes while the stamp's ask is held (NotesEditedMeanwhile among the calls).
    private const string NotesEditedMeanwhile = "NotesEditedMeanwhile";
    private const string EditedNotes = "Edited by another administrator while the run waited.";

    // The writable controller the locator names, whether it names none, and - when set - the enabled state every
    // other controller still shows, before replication.
    private const string WriteController = "dc-write.example.test";
    private bool _noControllerLocated;
    private bool? _otherControllersShowEnabled;
    private bool _otherControllersShowWhereItWas;
    private const string TimedOut = "The operation timed out";

    // The cloud disable is in the tenant whatever Entra ID answers it, or no answer to it comes back at all; and
    // whether a read of the account after it is answered.
    private bool _cloudDisableIsMadeAllTheSame;

    // The cloud disable's connection is never made: the request provably never left.
    private bool _cloudDisableNeverConnects;
    private bool _cloudDisableConnectionDrops;
    private bool _cloudReadAfterTheDisableFails;
    private bool _cloudDisableWasSent;

    // The on-premises account as the directory answers it: its enabled state before this test's own disable is sent,
    // and whether the directory answers a read at all.
    // Until a test says otherwise it is what the cloud shows: the cloud takes its state from the directory, so an
    // account the cloud shows disabled is disabled on-premises, and one it shows enabled is enabled there.
    private bool? _enabledOnPremises;
    private bool EnabledOnPremises => _enabledOnPremises ?? _cloudEnabled != false;
    private bool _directoryCannotBeRead;

    // The lockdown OU a test configures, and the name the account has once it is moved there. And where the directory
    // holds the account when that is no longer where it was looked up: moved, by someone else, before the run.
    private const string LockdownOu = "OU=Lockdown,DC=example,DC=test";
    private const string InTheLockdownOu = "CN=Alex Doe," + LockdownOu;
    private string? _movedElsewhereTo;

    // The distinguished names the protection check was asked about, in order, and the ones it answers "protected" for.
    private readonly List<string?> _protectionAskedAt = [];
    private readonly HashSet<string> _protectedAt = new(StringComparer.OrdinalIgnoreCase);
    private ProtectedPrincipalResult _protection = ProtectedPrincipalResult.NotProtected();

    // The sAMAccountName the directory reads for the account now (null: the read does not report one), the names
    // the protection check was asked about in order, and the names it answers "protected" for.
    private string? _samNow = "adoe";

    // The user principal name the directory reads for the account now: renamed since it was looked up, once a test sets it.
    private string? _upnNow;

    // The account's Notes (info) before the run, when a test gives it some.
    private string? _notesBefore;
    private readonly List<string?> _protectionAskedSam = [];
    private readonly HashSet<string> _protectedSam = new(StringComparer.OrdinalIgnoreCase);

    // The protection check does not answer at all: it throws this.
    private Exception? _protectionThrows;

    // Whether the operator, shown a cloud account matched by name only, included it: the box is unticked on a page,
    // and these tests tick it unless one says the operator left it.
    private bool _nameOnlyMatchIncluded = true;

    // The cloud account as the stand-in tenant holds it and as a page names it.
    private const string CloudAccountNamed = "Alex Doe (cloud) <alex.doe@example.test>, created 2019-03-04";

    // What a run that wrote a cloud account matched by name only says of it: how it was matched, and who included it.
    private static readonly string MatchedAndIncluded =
        $"{CloudLookupText.MatchedByName(Account.UserPrincipalName)} {CloudLookupText.NameOnlyMatchConfirmed}";

    // The row that a sign-out is owed cannot be written: writing it throws.
    private bool _owedRowCannotBeWritten;

    // The step a run is stopped before, by an error no step of it catches; and the read of the cloud account, counted
    // within a run, from which Graph answers 200 with something that is not an account.
    private string? _stopBefore;
    private int? _notAnAccountFromRead;

    // The module's directory credential cannot be fetched: fetching it throws.
    private bool _directoryCredentialFetchThrows;

    // For each directory session a run opened, whether the audit log already held the row that the run was begun.
    private readonly List<bool> _begunAtEachDirectorySession = [];

    /// <summary>
    /// The rows a run closes with, which is what these tests count. The row that a disable was begun is written
    /// before its first write and has tests of its own; it is left out here.
    /// </summary>
    private static List<JsonElement> AuditRows(string logRoot) =>
        SubmittedValueHarness.AuditRows(logRoot).Where(row => Text(row, "action") != "EmergencyDisable_Begun").ToList();

    // The module's Graph client cannot be built: fetching it throws this.
    private Exception? _graphClientFetchThrows;

    // The group allowed to service protected accounts for this module; null allows nobody.
    private string? _servicerGroup;

    // The page's progress and authorization stand-ins, as the last page built was handed them.
    private RecordingProgress _progress = new();
    private IAuthorizationService _authorization = Substitute.For<IAuthorizationService>();

    // What the mail relay does with each notice: one address asked, one delivered - or, in a test, none.
    private NotificationDispatch _mailDispatch = new(1, 1, null);

    public EmergencyDisableSecondSignOutTests()
    {
        _h.ModuleConfig.SaveModuleConfig("EmergencyDisable", new Dictionary<string, string>
        {
            ["DelineaSecretId"] = "7",
            ["GraphDelineaSecretId"] = "42",
            ["NotifySecurityTeam"] = SecurityTeam,
        });
        _h.Network.Secrets[7] = new Dictionary<string, string>
        {
            ["Username"] = "svc-disable",
            ["Password"] = "not-a-secret",
            ["Domain"] = "EXAMPLE",
        };
        _h.Network.Secrets[42] = GraphVaultHarness.GraphApp("tenant", "app");
        _h.Network.Graph = AnswerGraph;
        _h.Network.GraphToken = () =>
        {
            if (_tokensBeforeTheEndpointRefuses is not { } answered)
                return null;
            return _tokenRequests++ < answered
                ? Json("""{"access_token":"graph-token","expires_in":1}""")
                : new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);
        };

        // Both shapes of the notice - a plain success or failure, and a stated outcome - are taken or refused alike.
        _email.AdminRecipients.Returns([Administrators]);
        _email.SendModuleNotificationAsync(
                Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string>(),
                Arg.Any<bool>(), Arg.Any<string>(), Arg.Any<IReadOnlyDictionary<string, string>>(),
                Arg.Any<string?>())
            .Returns(call => Task.FromResult(DispatchTo((string)call[0])));
        _email.SendModuleNotificationAsync(
                Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string>(),
                Arg.Any<ModuleNoticeState>(), Arg.Any<string>(), Arg.Any<IReadOnlyDictionary<string, string>>(),
                Arg.Any<string?>())
            .Returns(call => Task.FromResult(DispatchTo((string)call[0])));
    }

    // What the relay does with one copy of a notice: as a test set it for that address, any other as _mailDispatch.
    private NotificationDispatch DispatchTo(string recipients) =>
        _dispatchByAddress.TryGetValue(recipients, out var given) ? given : _mailDispatch;

    // What the relay does with a copy to one address, when a test says so for that address.
    private readonly Dictionary<string, NotificationDispatch> _dispatchByAddress = new(StringComparer.OrdinalIgnoreCase);

    // The audit rows of a run that cannot be written, by name: "closing" (a disable's), "signOut" (a sign-out's own),
    // "gap" (a notice that did not go). Writing one of them throws.
    private readonly HashSet<string> _rowsThatCannotBeWritten = [];

    // While the closing row of a disable is written, the audit log file is held open by another process's lock: the
    // real writer cannot append, and says so - it does not throw.
    private bool _closingRowFileIsHeld;

    private IDisposable HoldTheAuditLog()
    {
        _h.Log.LockWait = TimeSpan.FromMilliseconds(50);
        _h.Log.AccessRefusalGrace = TimeSpan.Zero;
        var file = Directory.GetFiles(Path.Combine(_h.Root, "ExchangeAdminWeb"), "exchangeadmin_*.jsonl")
            .Single(path => !Path.GetFileNameWithoutExtension(path).EndsWith("_trace", StringComparison.OrdinalIgnoreCase));
        return new FileStream(file, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
    }

    public void Dispose() => _h.Dispose();

    // ---- the disable -----------------------------------------------------------------------------------

    [Fact]
    public async Task ASyncedAccount_IsNotReportedComplete_TheWindowIsStated_AndTheSecondSignOutIsOwed()
    {
        var result = await DisableAsShown(Account);

        // Every step this run made worked - and the result still says the cloud is not done.
        Assert.True(result.Success);
        Assert.Equal(SecondSignOutState.Owed, result.SecondSignOut);
        var owed = Assert.Single(result.Steps, step => step.Step == "SecondSignOut");
        Assert.Equal("OWED", owed.Status);
        Assert.Equal(SecondSignOutText.Owed, owed.Detail);
        Assert.StartsWith(SecondSignOutText.Window, owed.Detail, StringComparison.Ordinal);
        // The window sentence stands after a revoke that was made, so it says nothing of what the account already had.
        Assert.Equal(
            "Until the next directory sync the cloud account stays enabled: new sign-in may remain possible, and a sign-out made before the sync does not cover a session started after it.",
            SecondSignOutText.Window);
        Assert.DoesNotContain("remain valid", SecondSignOutText.Window, StringComparison.Ordinal);
        Assert.Equal("table-warning", EmergencyDisableService.RowClassFor(owed.Status));

        // Sessions were revoked once, and the cloud account was not written.
        Assert.Equal(["POST revokeSignInSessions"], _graphCalls.Where(call => !call.StartsWith("GET ", StringComparison.Ordinal)));

        // The disable's own row carries it, and the owed sign-out has a row of its own naming the account.
        var rows = AuditRows(_h.Root);
        var disable = Assert.Single(rows, row => Text(row, "action") == "EmergencyDisable");
        Assert.Equal("Success", Text(disable, "result"));
        Assert.Equal("Owed", Text(disable, "secondSignOut"));
        var owedRow = Assert.Single(rows, row => Text(row, "action") == "EmergencyDisable_SecondSignOutOwed");
        Assert.Equal("Failed", Text(owedRow, "result"));
        Assert.Equal(Account.UserPrincipalName, Text(owedRow, "target"));
        Assert.Equal(Ticket, Text(owedRow, "ticket"));
        Assert.Equal($"Second sign-out owed for {Account.UserPrincipalName}. {SecondSignOutText.Owed}", Text(owedRow, "error"));
        Assert.Equal("Owed", Text(owedRow, "secondSignOut"));
        Assert.Equal("Revoked", Text(owedRow, "revoke"));

        // The notice went, so no row says that it did not.
        Assert.DoesNotContain(rows, row => (Text(row, "action") ?? "").EndsWith("_NotificationGap", StringComparison.Ordinal));

        // One notice, to the administrators and to the security team, and it is not sent as a success: its stated
        // outcome is that the cloud is not done and a second sign-out is owed, and it carries what to do.
        var mails = Mails();
        Assert.Equal([Administrators, SecurityTeam], mails.Select(mail => mail.Recipients));
        foreach (var mail in mails)
        {
            Assert.Equal("EmergencyDisable", mail.Action);
            Assert.Null(mail.Success);
            Assert.Equal(new ModuleNoticeState("INCOMPLETE IN THE CLOUD - SECOND SIGN-OUT OWED"), mail.State);
            Assert.Equal(Account.UserPrincipalName, mail.Details["Target UPN"]);
            Assert.StartsWith("OWED - ", mail.Details["SecondSignOut"], StringComparison.Ordinal);
            Assert.Equal(SecondSignOutText.Owed, mail.Details["What to do"]);
            Assert.Contains(SecondSignOutText.Control, mail.Details["What to do"], StringComparison.Ordinal);
            Assert.Null(mail.Error);
        }

        Assert.Equal(SecurityNotificationOutcome.Sent, result.Notification);
    }

    [Fact]
    public async Task AnAccountWhoseCloudAccountIsNotSynced_IsDisabledOnBothSidesInTheSameRun_AndIsSaidToBeMatchedByName()
    {
        // An on-premises account outside the sync, and the tenant's account under the same name, created in the cloud:
        // Entra ID reports no on-premises identifier for it.
        _synced = false;

        var result = await DisableAsShown(Account);

        Assert.True(result.Success);
        Assert.Equal(SecondSignOutState.NotNeeded, result.SecondSignOut);
        Assert.Equal(CloudLookupKind.MatchedByName, result.Cloud);
        Assert.Equal(
            ["TicketValidation", "ProtectedPrincipalCheck", "GetADCredentials", "GetGraphCredentials", "ReadPreState", "CloudAccount",
                "PersistSnapshot", "DisableAD", "ResetPassword", "LockdownMove", "DisableEntra", "RevokeEntraSessions"],
            result.Steps.Select(step => step.Step));
        Assert.DoesNotContain(result.Steps, step => (step.Detail ?? "").Contains("directory sync", StringComparison.Ordinal));

        // Both sides, in this run: the on-premises disable and reset, and the cloud revoke and disable, by object id.
        Assert.Contains(DisableSent, _directoryCalls);
        Assert.Contains(ResetSent, _directoryCalls);
        Assert.Equal(
            [$"PATCH /v1.0/users/{CloudId}", $"POST /v1.0/users/{CloudId}/revokeSignInSessions"],
            _graphPaths.Where(call => !call.StartsWith("GET ", StringComparison.Ordinal)));

        // And the run says how the cloud account was found: a row of its own, drawn as a warning, the result, the
        // audit row and the mail.
        // - and that the operator, shown the cloud account, included it: nothing but its name ties it to this one.
        const string matchedByName =
            "The cloud account was matched by its name (alex.doe@example.test), not by its sync anchor: Entra ID reports no on-premises identifier for it. "
            + "The operator was shown this cloud account and included it before the run.";
        Assert.Equal(matchedByName, MatchedAndIncluded);
        Assert.Equal(new DisableStepResult("CloudAccount", "MATCHED BY NAME", matchedByName), Assert.Single(result.Steps, step => step.Step == "CloudAccount"));
        Assert.Equal("table-warning", EmergencyDisableService.RowClassFor("MATCHED BY NAME"));
        Assert.Equal(matchedByName, result.CloudDetail);

        var row = Assert.Single(AuditRows(_h.Root));
        Assert.Equal("Success", Text(row, "result"));
        Assert.Equal("NotNeeded", Text(row, "secondSignOut"));
        Assert.Equal("MatchedByName", Text(row, "cloudAccount"));
        Assert.True(row.GetProperty("nameOnlyMatchIncludedByOperator").GetBoolean());

        // The notice is the plain success, with nothing left to do - and it carries the row.
        var mails = Mails();
        Assert.Equal([Administrators, SecurityTeam], mails.Select(mail => mail.Recipients));
        foreach (var mail in mails)
        {
            Assert.Equal("EmergencyDisable", mail.Action);
            Assert.True(mail.Success);
            Assert.Null(mail.State);
            Assert.Equal($"MATCHED BY NAME - {matchedByName}", mail.Details["CloudAccount"]);
            Assert.DoesNotContain("SecondSignOut", mail.Details.Keys);
            Assert.DoesNotContain("What to do", mail.Details.Keys);
        }
    }

    [Fact]
    public async Task ASyncedAccountEntraReportsNoOnPremisesSidFor_IsNotWritten_EvenWhenItReportsThisAccountsDistinguishedNameAsItsSource()
    {
        // Synced, Entra ID reports no onPremisesSecurityIdentifier for the object, and reports this account's
        // distinguished name as its source: a name, which another account can hold - no stable identifier ties them.
        _cloudSid = null;

        var result = await DisableAsShown(Account);

        Assert.Equal(CloudLookupKind.SourceNotEstablished, result.Cloud);
        Assert.Contains(DisableSent, _directoryCalls);
        Assert.Contains(ResetSent, _directoryCalls);

        // Nothing is written to it; its sign-out is owed by hand.
        Assert.DoesNotContain(_graphPaths, call => !call.StartsWith("GET ", StringComparison.Ordinal));
        Assert.Equal("NOT TOUCHED", Assert.Single(result.Steps, step => step.Step == "CloudAccount").Status);
        Assert.Contains("is no stable identifier", result.CloudDetail, StringComparison.Ordinal);
        Assert.Equal(SecondSignOutState.OwedByHand, result.SecondSignOut);
        Assert.True(result.IncompleteInTheCloud);

        // And Sign out again does not act on it either.
        var signOut = await SignOutAsShown(Account);

        Assert.Equal(SecondSignOutOutcome.CloudAccountNotBound, signOut.Outcome);
        Assert.DoesNotContain("POST revokeSignInSessions", _graphCalls);
    }

    [Theory]
    // Only a cloud account that is not synced is matched by name: a synced one with no SID is never written.
    [InlineData(false)]
    public void ThePage_SaysHowTheCloudAccountWasMatched_OnAFailedRunToo_AndWhatIsNotKnownOfASyncedOne(bool synced)
    {
        // Matched by name, and the password reset is refused: the run failed, and its red banner still says the match.
        _synced = synced;
        _cloudSid = null;
        _directoryRefusesThePasswordReset = true;
        var page = PageFor();

        RunWithChangeWhileSuspended(() => Call(page, "ExecuteDisable"), () => { });

        var banner = Field<(bool success, string message)?>(page, "operationResult")!.Value;
        Assert.False(banner.success);
        Assert.Contains(MatchedAndIncluded, banner.message, StringComparison.Ordinal);
        Assert.Equal(synced, banner.message.EndsWith(SecondSignOutText.SyncNotKnownForNameOnly, StringComparison.Ordinal));
    }

    [Fact]
    public async Task ACloudAccountUnderTheNameThatIsAnotherAccounts_IsNotTouched_TheOnPremisesStepsRun_AndTheRunIsIncomplete()
    {
        // The same name, and another on-premises account's SID on it. Disabled in the cloud, so a sign-out that acted
        // on it would revoke.
        _cloudSid = AnotherSid;
        _cloudEnabled = false;

        var result = await DisableAsShown(Account);

        // The on-premises steps did not wait on the cloud: the account is disabled and its password reset.
        Assert.Contains(DisableSent, _directoryCalls);
        Assert.Contains(ResetSent, _directoryCalls);
        Assert.Equal("OK", Assert.Single(result.Steps, step => step.Step == "DisableAD").Status);
        Assert.Equal("OK", Assert.Single(result.Steps, step => step.Step == "ResetPassword").Status);

        // Nothing was written in the cloud, and each cloud step says it was not made.
        Assert.Equal(["GET user"], _graphCalls);
        Assert.Equal(CloudLookupKind.NotTouched, result.Cloud);
        Assert.Equal(RevokeOutcome.NotAttempted, result.Revoke);
        Assert.Equal(
            new DisableStepResult("CloudAccount", "NOT TOUCHED", CloudLookupText.AnotherAccounts),
            Assert.Single(result.Steps, step => step.Step == "CloudAccount"));
        Assert.Equal("table-warning", EmergencyDisableService.RowClassFor("NOT TOUCHED"));
        Assert.Equal(
            new DisableStepResult("RevokeEntraSessions", "SKIPPED", $"Not made. {CloudLookupText.AnotherAccounts}"),
            Assert.Single(result.Steps, step => step.Step == "RevokeEntraSessions"));
        Assert.Equal(
            new DisableStepResult("DisableEntra", "SKIPPED", $"Not made. {CloudLookupText.AnotherAccounts}"),
            Assert.Single(result.Steps, step => step.Step == "DisableEntra"));

        // Not a success and not a failed step: incomplete, saying whose the cloud account is and what to do.
        Assert.False(result.Success);
        Assert.True(result.IncompleteInTheCloud);
        Assert.Equal(
            "INCOMPLETE: the account is disabled on-premises. The cloud account under this name carries another on-premises account's SID, "
            + "so it belongs to that account and is NOT touched. Check it in Entra ID: a cloud account that is this person's is to be "
            + "disabled and its sessions revoked there; for one that is another person's, nothing more is owed in the cloud for this account.",
            result.Error);
        // Whether a sign-out is owed for this person is not known here, and the run does not say "not needed".
        Assert.Equal(SecondSignOutState.NotKnown, result.SecondSignOut);
        Assert.False(SecondSignOutText.OwedHere(result.SecondSignOut));

        var row = Assert.Single(AuditRows(_h.Root));
        Assert.Equal("NotKnown", Text(row, "secondSignOut"));
        Assert.Equal("EmergencyDisable", Text(row, "action"));
        Assert.Equal("Failed", Text(row, "result"));
        Assert.Equal(result.Error, Text(row, "error"));
        Assert.Equal("NotTouched", Text(row, "cloudAccount"));
        Assert.Equal("NotAttempted", Text(row, "revoke"));

        // Mailed, stated as incomplete, with what to do.
        var mails = Mails();
        Assert.Equal([Administrators, SecurityTeam], mails.Select(mail => mail.Recipients));
        foreach (var mail in mails)
        {
            Assert.Equal(new ModuleNoticeState("INCOMPLETE - CLOUD ACCOUNT UNDER THIS NAME NOT TOUCHED"), mail.State);
            Assert.Equal($"NOT TOUCHED - {CloudLookupText.AnotherAccounts}", mail.Details["CloudAccount"]);
            Assert.Equal(CloudLookupText.WhatToDoNotTouched, mail.Details["What to do"]);
            Assert.Equal(result.Error, mail.Error);
        }

        // Sign out again does not act on it either, and says why.
        var signOut = await SignOutAsShown(Account);

        Assert.Equal(SecondSignOutOutcome.CloudAccountNotBound, signOut.Outcome);
        Assert.StartsWith(CloudLookupText.AnotherAccounts, signOut.Message, StringComparison.Ordinal);
        Assert.EndsWith("Nothing was sent.", signOut.Message, StringComparison.Ordinal);
        Assert.Equal(["GET user", "GET user"], _graphCalls);
        var refused = Assert.Single(AuditRows(_h.Root), r => Text(r, "action") == "EmergencyDisable_SecondSignOut_Refused");
        Assert.Equal("CloudAccountNotBound", Text(refused, "outcome"));
    }

    [Fact]
    public async Task ACloudAccountLeftUntouched_WithAnOnPremisesStepThatFailed_IsAFailure_NotAnIncompleteRun()
    {
        _cloudSid = AnotherSid;
        _directoryRefusesTheDisable = true;

        var result = await DisableAsShown(Account);

        Assert.False(result.Success);
        Assert.False(result.IncompleteInTheCloud);
        Assert.Equal("One or more steps failed. Review step details and escalate for manual follow-up.", result.Error);
        Assert.Equal(["GET user"], _graphCalls);
        Assert.All(Mails(), mail =>
        {
            Assert.False(mail.Success);
            Assert.Null(mail.State);
            Assert.Equal($"NOT TOUCHED - {CloudLookupText.AnotherAccounts}", mail.Details["CloudAccount"]);
            Assert.Equal(CloudLookupText.WhatToDoNotTouched, mail.Details["What to do"]);
        });
    }

    [Fact]
    public async Task ASyncedAccountTheCloudAlreadyShowsDisabled_HasNoWindow_AndOwesNothing()
    {
        _cloudEnabled = false;

        var result = await DisableAsShown(Account);

        Assert.True(result.Success);
        Assert.Equal(SecondSignOutState.NotNeeded, result.SecondSignOut);
        Assert.DoesNotContain(result.Steps, step => step.Step == "SecondSignOut");
        Assert.DoesNotContain(AuditRows(_h.Root), row => Text(row, "action") == "EmergencyDisable_SecondSignOutOwed");
    }

    [Fact]
    public async Task ASyncedAccountWhoseOnPremisesDisableFails_OwesNoSecondSignOut()
    {
        // The owed record says the account is disabled on-premises; on a run where it is not, it is not written.
        _directoryRefusesTheDisable = true;

        var result = await DisableAsShown(Account);

        Assert.False(result.Success);
        Assert.Equal("FAILED", Assert.Single(result.Steps, step => step.Step == "DisableAD").Status);
        Assert.Equal(SecondSignOutState.NotNeeded, result.SecondSignOut);
        Assert.DoesNotContain(result.Steps, step => step.Step == "SecondSignOut");
        Assert.DoesNotContain(AuditRows(_h.Root), row => Text(row, "action") == "EmergencyDisable_SecondSignOutOwed");

        // The notice is the plain failure: nothing is owed for an account that is not disabled.
        var mails = Mails();
        Assert.Equal([Administrators, SecurityTeam], mails.Select(mail => mail.Recipients));
        foreach (var mail in mails)
        {
            Assert.False(mail.Success);
            Assert.Null(mail.State);
            Assert.DoesNotContain("What to do", mail.Details.Keys);
        }
    }

    [Fact]
    public async Task ADisableWhoseOnPremisesDisableFailed_IsNowhereSaidToHaveDisabledTheAccount()
    {
        _directoryRefusesTheDisable = true;

        var result = await DisableAsShown(Account);

        // The skipped cloud disable does not say "Disabled via AD", and the line the security team reads does not
        // open DISABLED, beside a DisableAD row that says FAILED.
        Assert.Equal("FAILED", Assert.Single(result.Steps, step => step.Step == "DisableAD").Status);
        var skipped = Assert.Single(result.Steps, step => step.Step == "DisableEntra");
        Assert.Equal(
            "Skipped: user is synced from on-prem AD; accountEnabled is on-prem mastered. The on-premises disable was NOT made, so the "
            + "account is NOT disabled and no directory sync will disable it in Entra.",
            skipped.Detail);
        Assert.All(Mails(), mail =>
        {
            Assert.Equal(
                "NOT DISABLED ON-PREMISES - the on-premises disable FAILED. The operator did not request the lockdown move. Manual follow-up required.",
                mail.Details["Lockdown"]);
            Assert.StartsWith("FAILED", mail.Details["DisableAD"], StringComparison.Ordinal);
            Assert.DoesNotContain(mail.Details.Values, said => said.Contains("Disabled via AD", StringComparison.Ordinal));
        });
    }

    [Theory]
    [InlineData(true, true, LockdownOutcome.Moved, "DISABLED AND LOCKED DOWN - the account was moved to the lockdown OU.")]
    [InlineData(true, false, LockdownOutcome.NotRequested, "DISABLED WITHOUT LOCKDOWN - the operator did not request the lockdown move.")]
    [InlineData(false, false, LockdownOutcome.NotRequested, "NOT DISABLED ON-PREMISES - the on-premises disable FAILED. The operator did not request the lockdown move. Manual follow-up required.")]
    [InlineData(false, true, LockdownOutcome.Skipped, "NOT DISABLED ON-PREMISES - the on-premises disable FAILED, and the account was not moved to the lockdown OU. Manual follow-up required.")]
    public void TheLineTheSecurityTeamReads_SaysDisabledOnlyWhenTheOnPremisesDisableWasMade(
        bool disabledOnPremises, bool requested, LockdownOutcome outcome, string line)
    {
        Assert.Equal(line, EmergencyDisableService.LockdownSummary(requested, outcome, LockdownStampOutcome.NotAttempted, disabledOnPremises));
        Assert.Equal(disabledOnPremises, EmergencyDisableService.SyncedCloudDisableSkipped(disabledOnPremises).Contains("Disabled via AD", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("absent")]
    [InlineData("yes")]
    public async Task ASyncStateEntraDoesNotReport_IsNotReadAsCloudOnly_NothingIsWrittenInTheCloud(string answered)
    {
        // Read as cloud-only, a synced account would owe no second sign-out and be sent a write Entra rejects.
        _syncStateUnanswered = answered;

        var result = await DisableAsShown(Account);

        Assert.Equal(["GET user"], _graphCalls);
        AssertIncompleteBecauseTheCloudCouldNotBeRead(result, EmergencyDisableService.SyncStateNotReported);
    }

    // ---- the account is read by its object GUID, and followed where a move takes it --------------------

    private void ConfigureTheLockdownOu() =>
        _h.ModuleConfig.SaveModuleConfig("EmergencyDisable", new Dictionary<string, string>
        {
            ["DelineaSecretId"] = "7",
            ["GraphDelineaSecretId"] = "42",
            ["NotifySecurityTeam"] = SecurityTeam,
            ["LockdownOuDn"] = LockdownOu,
        });

    [Fact]
    public async Task OverlappingRecipientLists_GetOneMailPerAddress_AndEachAudiencesOutcomeIsOverItsWholeMembership()
    {
        // An administrator who is also on the security team, and one who is not. The one who is not does not get it.
        const string shared = "shared@example.test";
        const string adminOnly = "admin-only@example.test";
        _email.AdminRecipients.Returns([shared, adminOnly]);
        _h.ModuleConfig.SaveModuleConfig("EmergencyDisable", new Dictionary<string, string>
        {
            ["DelineaSecretId"] = "7",
            ["GraphDelineaSecretId"] = "42",
            ["NotifySecurityTeam"] = shared,
        });
        _dispatchByAddress[adminOnly] = new NotificationDispatch(1, 0, "smtp refused");

        var result = await DisableAsShown(Account);

        Assert.Equal([shared, adminOnly], Mails().Select(mail => mail.Recipients));
        Assert.Equal(SecurityNotificationOutcome.Sent, result.Notification);
        var gap = Assert.Single(AuditRows(_h.Root), row => (Text(row, "action") ?? "").EndsWith("_NotificationGap", StringComparison.Ordinal));
        Assert.Equal("administrators", Text(gap, "recipients"));
        Assert.Equal("PartiallySent", Text(gap, "notification"));

        // Every administrator on the security team, and the shared address fails: both audiences are not notified.
        _email.ClearReceivedCalls();
        _email.AdminRecipients.Returns([shared]);
        _dispatchByAddress[shared] = new NotificationDispatch(1, 0, "smtp refused");
        var before = AuditRows(_h.Root).Count;

        var both = await DisableAsShown(Account);

        Assert.Equal([shared], Mails().Select(mail => mail.Recipients));
        Assert.Equal(SecurityNotificationOutcome.Failed, both.Notification);
        Assert.Contains(AuditRows(_h.Root).Skip(before),
            row => (Text(row, "action") ?? "").EndsWith("_NotificationGap", StringComparison.Ordinal) && Text(row, "recipients") == "administrators");
    }

    [Fact]
    public async Task TheRecoverySnapshot_RecordsAnUnreadCloudAccountAsNotKnown_AndAnExcludedOneAsItWasRead()
    {
        // Graph does not answer the search: the snapshot says the state was not read, never "disabled".
        _sidSearchStatus = HttpStatusCode.ServiceUnavailable;
        var unread = await DisableAsShown(Account);
        Assert.Null(unread.Snapshot!.PreState_EntraEnabled);
        Assert.Equal("Unreadable", unread.Snapshot.PreState_EntraLookup);
        var onDisk = JsonDocument.Parse(File.ReadAllText(
            Path.Combine(_h.Root, "ExchangeAdminWeb", "snapshots", $"{unread.Snapshot.OperationId}.json"))).RootElement;
        Assert.Equal(JsonValueKind.Null, onDisk.GetProperty("preState_EntraEnabled").ValueKind);

        // A match by name only the operator left out: read enabled, and recorded as that.
        _sidSearchStatus = null;
        _synced = false;
        _nameOnlyMatchIncluded = false;
        var excluded = await DisableAsShown(Account);
        Assert.Equal(CloudLookupKind.NameOnlyNotIncluded, excluded.Cloud);
        Assert.True(excluded.Snapshot!.PreState_EntraEnabled);
        Assert.Equal("MatchedByName", excluded.Snapshot.PreState_EntraLookup);
    }

    [Theory]
    [InlineData("made", "OK", LockdownStampOutcome.Stamped)]
    [InlineData("not made", "FAILED", LockdownStampOutcome.Failed)]
    [InlineData("made, and the Notes cannot be read back", ReadBackText.NotConfirmed, LockdownStampOutcome.NotConfirmed)]
    public async Task AStampWhoseAnswerWasLost_IsReadBackBeforeItIsCalledMissing(string stamp, string status, LockdownStampOutcome outcome)
    {
        ConfigureTheLockdownOu();
        _stampEndsInAnError = stamp.StartsWith("made", StringComparison.Ordinal) ? "made" : "not made";
        _readBackCannotBeMade = stamp.Contains("cannot be read back", StringComparison.Ordinal);

        var result = await DisableAsShown(Account, lockdown: true);

        Assert.Equal("OK", Assert.Single(result.Steps, step => step.Step == "LockdownMove").Status);
        Assert.Equal(status, Assert.Single(result.Steps, step => step.Step == "LockdownStamp").Status);
        Assert.Equal(outcome.ToString(), Text(ClosingRow(), "lockdownStampOutcome"));
    }

    [Fact]
    public async Task AStampWhoseAnswerWasLost_IsNotStampedByAnIdenticalLineAnEarlierRunLeftTheSameDay()
    {
        // An earlier lockdown from the same OU today left the very line this run would write; this run's write is not made.
        ConfigureTheLockdownOu();
        _notesBefore = $"[EMERGENCY DISABLE {DateTime.UtcNow:yyyy-MM-dd}] previous OU: OU=Staff,DC=example,DC=test";
        _stampEndsInAnError = "not made";

        var result = await DisableAsShown(Account, lockdown: true);

        Assert.Equal("FAILED", Assert.Single(result.Steps, step => step.Step == "LockdownStamp").Status);
        Assert.Equal("Failed", Text(ClosingRow(), "lockdownStampOutcome"));
    }

    [Fact]
    public async Task AStampWhoseAnswerWasLost_WithNoControllerLocated_IsNotConfirmed_NeverCalledMissing()
    {
        ConfigureTheLockdownOu();
        _noControllerLocated = true;
        _stampEndsInAnError = "not made";

        var result = await DisableAsShown(Account, lockdown: true);

        var stamp = Assert.Single(result.Steps, step => step.Step == "LockdownStamp");
        Assert.Equal(ReadBackText.NotConfirmed, stamp.Status);
        Assert.Contains(ReadBackText.NoWriteController, stamp.Detail, StringComparison.Ordinal);
    }

    [Fact]
    public async Task APasswordResetThatEndsInAnErrorNamingNoRefusal_IsNotConfirmed_AndOneTheDirectoryRefused_Failed()
    {
        _passwordResetEndsInAnUnclassifiedError = true;
        var unclassified = Assert.Single((await DisableAsShown(Account)).Steps, step => step.Step == "ResetPassword");
        Assert.Equal(ReadBackText.NotConfirmed, unclassified.Status);
        Assert.Equal(
            ReadBackText.ResetNotConfirmed("The operation failed for a reason the module does not name.", answered: true),
            unclassified.Detail);

        _passwordResetEndsInAnUnclassifiedError = false;
        _directoryRefusesThePasswordReset = true;
        var refused = Assert.Single((await DisableAsShown(Account)).Steps, step => step.Step == "ResetPassword");
        Assert.Equal("FAILED", refused.Status);
    }

    [Fact]
    public async Task ADisableWhoseAnswerWasLost_IsReadBackFromTheControllerThatTookIt_NotFromAnotherThatStillShowsItDisabled()
    {
        // The write controller did not take the disable; every other controller still shows the account disabled
        // from before it was re-enabled.
        _disableEndsInAnError = "not made";
        _otherControllersShowEnabled = false;

        var result = await DisableAsShown(Account);

        var disable = Assert.Single(result.Steps, step => step.Step == "DisableAD");
        Assert.Equal("FAILED", disable.Status);
        Assert.Equal(ReadBackText.DisableNotInPlace($"{TimedOut}."), disable.Detail);
    }

    [Fact]
    public async Task TheReadBeforeTheWrites_AndSignOutAgainsRead_GoToTheControllerOfTheAccountsDomain_NotToAnotherThatShowsAStaleState()
    {
        // The account is enabled; every controller but the located one still shows it disabled.
        _otherControllersShowEnabled = false;

        var result = await DisableAsShown(Account);

        Assert.StartsWith("AD=True", Assert.Single(result.Steps, step => step.Step == "ReadPreState").Detail, StringComparison.Ordinal);

        // Sign out again for an account disabled on-premises, which every other controller still shows enabled.
        _directoryCalls.Clear();
        _enabledOnPremises = false;
        _cloudEnabled = false;
        _otherControllersShowEnabled = true;

        var signedOut = await SignOutAsShown(Account);

        // Read from the located controller it is disabled, so the sign-out is done - not "enabled on-premises".
        Assert.Equal(SecondSignOutOutcome.Done, signedOut.Outcome);
    }

    [Fact]
    public async Task ADisableWhoseAccountAnotherRunDisabledAndMovedDuringItsAsk_IsNotSent_AndTheRunStopsWithNothingWritten()
    {
        // Read enabled; while the disable's ask is held, another run disables the account and moves it. The read at the
        // disable's issue, by the account's GUID, finds it elsewhere: nothing is sent, and nothing after it.
        AuthorizationRecheck.WorkerQueuedBeforeTheClaim.Value = () =>
        {
            _directoryCalls.Add("Set-ADUser|by another run|Enabled");
            _directoryCalls.Add("Move-ADObject|by another run");
        };

        var result = await DisableAsShown(Account);

        Assert.Equal(EmergencyDisableService.NotMadeStatus, Assert.Single(result.Steps, step => step.Step == "DisableAD").Status);
        Assert.DoesNotContain(DisableSent, _directoryCalls);
        Assert.DoesNotContain("POST revokeSignInSessions", _graphCalls);
        Assert.Equal(EmergencyDisableService.ChangedInTheDirectoryStep, Text(ClosingRow(), "refusedAt"));
        Assert.Empty(Mails());

        // What this run did, and the account as its last read found it - disabled by the other run - never "still enabled".
        Assert.Equal(
            "Not made - the account changed in the directory since it was checked. Nothing was written: this run sent no disable, "
            + "and when it last read the account, before the refusal, it was already disabled on-premises.",
            result.Error);
    }

    [Fact]
    public async Task ADisableWhoseAnswerWasLost_WithNoControllerLocated_IsNotConfirmed_NeverOkOrFailed()
    {
        _disableEndsInAnError = "made";
        _noControllerLocated = true;

        var result = await DisableAsShown(Account);

        var disable = Assert.Single(result.Steps, step => step.Step == "DisableAD");
        Assert.Equal(ReadBackText.NotConfirmed, disable.Status);
        Assert.Contains(ReadBackText.NoWriteController, disable.Detail, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AMoveWhoseAnswerWasLost_IsReadBackFromTheControllerThatTookIt_AndStampedFromTheRunsOwnRecordOfWhereItWas()
    {
        // The move is made and its answer lost; a controller other than the one that took it would still show the
        // account where it was.
        ConfigureTheLockdownOu();
        _moveEndsInAnError = "made";
        _otherControllersShowWhereItWas = true;

        var result = await DisableAsShown(Account, lockdown: true);

        Assert.Equal("OK", Assert.Single(result.Steps, step => step.Step == "LockdownMove").Status);
        Assert.Contains($"Get-ADUser|{Account.ObjectGuid}", _directoryCalls);
        Assert.Contains($"Previous OU {EmergencyDisableService.ParentDnOf(result.Snapshot!.TargetDn)}",
            Assert.Single(result.Steps, step => step.Step == "LockdownStamp").Detail, StringComparison.Ordinal);
    }

    [Fact]
    public void TheDomainOfAnAccount_IsReadFromTheDomainComponentsOfItsName()
    {
        Assert.Equal("example.test", EmergencyDisableService.DomainOfDn("CN=Alex Doe,OU=Staff,DC=example,DC=test"));
        Assert.Equal("example.test", EmergencyDisableService.DomainOfDn(@"CN=Doe\, Alex, OU=Staff, DC=example, DC=test"));
        Assert.Null(EmergencyDisableService.DomainOfDn("CN=Alex Doe,OU=Staff"));
        Assert.Null(EmergencyDisableService.DomainOfDn(null));
    }

    [Fact]
    public async Task AnAccountAlreadyDisabledOnPremises_WhoseDisableIsNeverSent_StillOwesTheSignOutOfItsEnabledCloudAccount()
    {
        // Disabled on-premises before this run, its synced cloud account still enabled; this run's disable is never
        // sent and its revoke is refused. The account is disabled - not by this run - and its sessions stand.
        _enabledOnPremises = false;
        _cloudEnabled = true;
        _writeSessionsCannotBeOpened = true;
        _revokeAnswers = false;

        var result = await DisableAsShown(Account);

        Assert.Equal("FAILED", Assert.Single(result.Steps, step => step.Step == "DisableAD").Status);
        Assert.DoesNotContain(_directoryCalls, call => call.StartsWith("Set-ADUser|", StringComparison.Ordinal));
        Assert.True(result.DisabledOnPremises);
        Assert.Equal(SecondSignOutState.OwedNowAndAfterSync, result.SecondSignOut);
        Assert.StartsWith("ALREADY DISABLED ON-PREMISES", Mails()[0].Details["Lockdown"], StringComparison.Ordinal);
        Assert.DoesNotContain(result.Steps, step => (step.Detail ?? "").Contains("the account is NOT disabled", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ACloudDisableReadBackThatFoundTheAccountEnabled_KeepsASignOutOwed_WhateverTheEarlierReadingSaid()
    {
        // Not synced, read disabled before the run, re-enabled before the PATCH; the PATCH ends in a 503 and the read
        // back finds it enabled. The earlier reading said disabled: it is not what decides what is owed.
        _synced = false;
        _cloudEnabledByRead = [false, true];
        _cloudDisableStatus = HttpStatusCode.ServiceUnavailable;

        var result = await DisableAsShown(Account);

        // Found enabled by one read after a 503: what was observed, not that the disable failed.
        Assert.Equal(ReadBackText.NotConfirmed, Assert.Single(result.Steps, step => step.Step == "DisableEntra").Status);
        Assert.Contains("POST revokeSignInSessions", _graphCalls);
        Assert.Equal(SecondSignOutState.Owed, result.SecondSignOut);
        Assert.Single(AuditRows(_h.Root), row => Text(row, "action") == "EmergencyDisable_SecondSignOutOwed");
    }

    [Fact]
    public async Task ARevokeOfACloudAccountFoundByTheSid_UnderAnotherName_NamesThatAccountsOwnNameAndId()
    {
        _cloudEnabled = false;
        _cloudUpn = "a.doe@cloud.example.test";

        var result = await SignOutAsShown(Account);

        Assert.True(result.Done);
        Assert.Contains("a.doe@cloud.example.test", result.Message, StringComparison.Ordinal);
        Assert.Contains($"object id {CloudId}", result.Message, StringComparison.Ordinal);
        var row = Assert.Single(AuditRows(_h.Root), r => Text(r, "action") == "EmergencyDisable_SecondSignOut");
        Assert.Equal(CloudId, Text(row, "cloudObjectId"));
        Assert.Equal("a.doe@cloud.example.test", Text(row, "cloudUserPrincipalName"));
        Assert.All(Mails(), mail => Assert.Contains("a.doe@cloud.example.test", mail.Details["Cloud account signed out"], StringComparison.Ordinal));
        Assert.All(Mails(), mail => Assert.Contains($"object id {CloudId}", mail.Details["Revoke target"], StringComparison.Ordinal));
    }

    [Fact]
    public async Task ASignOutEntraIdRefused_NamesItsRevokeTarget_AndNeverCallsItSignedOut()
    {
        _cloudEnabled = false;
        _revokeAnswers = false;

        var result = await SignOutAsShown(Account);

        Assert.False(result.SessionsRevoked);
        Assert.NotEmpty(Mails());
        Assert.All(Mails(), mail =>
        {
            Assert.Contains($"object id {CloudId}", mail.Details["Revoke target"], StringComparison.Ordinal);
            Assert.False(mail.Details.ContainsKey("Cloud account signed out"));
        });
    }

    [Fact]
    public async Task ASignOutRevokeSentAndNotAnswered_IsRecordedAsUndetermined_NeverAsNotDone()
    {
        _cloudEnabled = false;
        _revokeConnectionDrops = true;

        var result = await SignOutAsShown(Account);

        Assert.Equal(SecondSignOutOutcome.RevokeUndetermined, result.Outcome);
        var row = Assert.Single(AuditRows(_h.Root), r => Text(r, "action") == "EmergencyDisable_SecondSignOut");
        Assert.Equal("Undetermined", Text(row, "secondSignOut"));
        Assert.Equal("Undetermined", Text(row, "result"));
        Assert.Equal("Undetermined", Text(CompletionOf(row), "result"));
    }

    /// <summary>The completion row of the trace operation an audit row was written under.</summary>
    private JsonElement CompletionOf(JsonElement row) =>
        Assert.Single(
            Directory.GetFiles(Path.Combine(_h.Root, "ExchangeAdminWeb"), "exchangeadmin_*_trace.jsonl")
                .SelectMany(File.ReadAllLines)
                .Where(line => !string.IsNullOrWhiteSpace(line))
                .Select(line => JsonDocument.Parse(line).RootElement.Clone()),
            e => Text(e, "eventType") == "operation.complete" && Text(e, "operationId") == Text(row, "operationId"));

    [Fact]
    public async Task ThePage_ForARunWhoseOnlyOpenStepIsUnconfirmed_SaysItIsNotConfirmed_NamingTheStep_NotFailed()
    {
        _passwordResetIsNotAnswered = true;
        var page = PageFor();
        RunWithChangeWhileSuspended(() => Call(page, "ExecuteDisable"), () => { });

        var result = Field<EmergencyDisableResult>(page, "disableResult")!;
        Assert.True(result.OutcomeNotConfirmed);
        Assert.Contains("ResetPassword", result.Error, StringComparison.Ordinal);
        Assert.Null(Field<(bool success, string message)?>(page, "operationResult"));
        Assert.Contains("ResetPassword", Field<string>(page, "cloudNotice"), StringComparison.Ordinal);

        var drawn = await Drawn(page);
        Assert.Contains("Not confirmed: no step failed", drawn, StringComparison.Ordinal);
        Assert.DoesNotContain("Operation failed or partially completed", drawn, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ThePage_ForAnUnconfirmedRunWhoseStampFailed_NamesTheFailedStamp_NeverSaysNoStepFailed()
    {
        // The reset is not answered, the move is made, and the stamp's write is refused: its Notes read back as they were.
        ConfigureTheLockdownOu();
        _passwordResetIsNotAnswered = true;
        _stampEndsInAnError = "not made";
        var page = PageFor();
        SetField(page, "moveToLockdownOu", true);
        RunWithChangeWhileSuspended(() => Call(page, "ExecuteDisable"), () => { });

        var result = Field<EmergencyDisableResult>(page, "disableResult")!;
        Assert.True(result.OutcomeNotConfirmed);
        Assert.Contains(result.Steps, step => step is { Step: "LockdownStamp", Status: "FAILED" });

        var drawn = await Drawn(page);
        Assert.DoesNotContain("no step failed", drawn, StringComparison.Ordinal);
        Assert.Contains("the previous-OU stamp FAILED", drawn, StringComparison.Ordinal);
    }

    [Fact]
    public void ThePage_AfterTheSignOutOwedByAnUnreadCloudIsDone_NoLongerSaysItIsOwedNow()
    {
        // The disable cannot read the cloud: its warning says a sign-out is OWED NOW.
        _sidSearchStatus = HttpStatusCode.ServiceUnavailable;
        var page = PageFor();
        RunWithChangeWhileSuspended(() => Call(page, "ExecuteDisable"), () => { });
        Assert.Contains("OWED NOW", Field<string>(page, "cloudNotice"), StringComparison.Ordinal);

        // Entra ID answers again and shows the account disabled; Sign out again is done.
        _sidSearchStatus = null;
        _cloudEnabled = false;
        SignOutAgainOn(page);

        Assert.True(Field<bool>(page, "secondSignOutDone"));
        Assert.DoesNotContain("OWED NOW", Field<string>(page, "cloudNotice") ?? "", StringComparison.Ordinal);
        Assert.Contains("is now done", Field<string>(page, "cloudNotice"), StringComparison.Ordinal);

        // The note does not credit the disable with what it may not have done on-premises.
        Assert.DoesNotContain("was disabled on-premises", Field<string>(page, "cloudNotice"), StringComparison.Ordinal);
    }

    [Fact]
    public void ThePage_AfterASignOutMadeForAnUnreadCloud_WithMoreStillOwed_NoLongerSaysToSignOutNow()
    {
        _sidSearchStatus = HttpStatusCode.ServiceUnavailable;
        var page = PageFor();
        RunWithChangeWhileSuspended(() => Call(page, "ExecuteDisable"), () => { });
        Assert.Contains("OWED NOW", Field<string>(page, "cloudNotice"), StringComparison.Ordinal);

        // Entra ID answers again; the cloud account is still enabled, so the revoke is made and a further one is owed.
        _sidSearchStatus = null;
        SignOutAgainOn(page);

        Assert.False(Field<bool>(page, "secondSignOutDone"));
        Assert.NotNull(Field<string>(page, "secondSignOutNotice"));
        Assert.DoesNotContain("OWED NOW", Field<string>(page, "cloudNotice") ?? "", StringComparison.Ordinal);
        Assert.Contains("has now been signed out", Field<string>(page, "cloudNotice"), StringComparison.Ordinal);
    }

    [Fact]
    public void ASignOutOfAnotherCloudObject_DoesNotSettleTheSignOutTheDisableLeftOwed_ForTheObjectItActedOn()
    {
        // The disable acts on cloud object A and leaves its sign-out owed now: its revoke is refused.
        _revokeAnswers = false;
        var page = PageFor();
        RunWithChangeWhileSuspended(() => Call(page, "ExecuteDisable"), () => { });
        var disable = Field<EmergencyDisableResult>(page, "disableResult")!;
        Assert.Equal(CloudId, disable.CloudObjectId);
        Assert.True(PageSaysASignOutIsOwed(page));
        var owedRow = Assert.Single(AuditRows(_h.Root), row => Text(row, "action") == "EmergencyDisable_SecondSignOutOwed");
        Assert.Equal(CloudId, Text(owedRow, "cloudObjectId"));
        Assert.Equal("tenant", Text(owedRow, "tenant"));

        // Before Sign out again, another object B carries the SID and is disabled; its sign-out is "done" - for B.
        const string another = "00000000-0000-4000-8000-0000000000bb";
        _cloudObjectId = another;
        _cloudEnabled = false;
        _enabledOnPremises = false;
        _revokeAnswers = true;
        SignOutAgainOn(page);

        Assert.Contains($"POST /v1.0/users/{another}/revokeSignInSessions", _graphPaths);
        Assert.False(Field<bool>(page, "secondSignOutDone"));
        Assert.True(PageSaysASignOutIsOwed(page));
        Assert.Contains(SecondSignOutText.AnotherObject(another, CloudId), Field<string>(page, "secondSignOutNotice"), StringComparison.Ordinal);

        // The record and the notice say the same: B's revoke is filed as one with more owed, never "Done", and the
        // sign-out owed for A is a row of its own again.
        var signOutRow = Assert.Single(AuditRows(_h.Root), row => Text(row, "action") == "EmergencyDisable_SignOutNow");
        Assert.Equal("Owed", Text(signOutRow, "secondSignOut"));
        Assert.Equal(another, Text(signOutRow, "cloudObjectId"));
        Assert.DoesNotContain(AuditRows(_h.Root), row => Text(row, "secondSignOut") == "Done");
        var stillOwed = AuditRows(_h.Root).Where(row => Text(row, "action") == "EmergencyDisable_SecondSignOutOwed").ToList();
        Assert.Equal(2, stillOwed.Count);
        Assert.Equal(CloudId, Text(stillOwed[^1], "cloudObjectId"));
        var notices = Mails().Where(mail => mail.Action == "EmergencyDisable_SignOutNow").ToList();
        Assert.NotEmpty(notices);
        Assert.All(notices, mail =>
        {
            Assert.Equal("STILL OWED", mail.Details["Second sign-out"]);
            Assert.StartsWith($"cloud object {CloudId}: STILL OWED", mail.Details["Sign-out owed for"], StringComparison.Ordinal);
        });
    }

    [Fact]
    public void AfterADisableThatMovedTheAccountToTheLockdownOu_SignOutAgain_ReadsItWhereItIsNow_AndSignsItOut()
    {
        // The disable moves the account, and its own revoke is refused: a sign-out is owed now.
        ConfigureTheLockdownOu();
        _revokeAnswers = false;
        var page = PageFor();
        SetField(page, "moveToLockdownOu", true);

        RunWithChangeWhileSuspended(() => Call(page, "ExecuteDisable"), () => { });

        var disable = Field<EmergencyDisableResult>(page, "disableResult")!;
        Assert.Equal(SecondSignOutState.OwedNowAndAfterSync, disable.SecondSignOut);
        var move = _directoryCalls.IndexOf(MoveSent);
        Assert.True(move >= 0, "The account was not moved.");

        // The run hands the account back under the name it has now, and that is what the page holds from here on.
        Assert.Equal(InTheLockdownOu, disable.Target!.DistinguishedName);
        Assert.Equal(InTheLockdownOu, Field<ResolvedDirectoryPrincipal>(page, "resolvedPrincipal")!.DistinguishedName);
        Assert.Equal(Account.ObjectGuid, Field<ResolvedDirectoryPrincipal>(page, "resolvedPrincipal")!.ObjectGuid);

        // In the window - the cloud still shows the account enabled - Sign out again, now answered.
        _revokeAnswers = true;
        _protectionAskedAt.Clear();
        var before = _directoryCalls.Count;
        SignOutAgainOn(page);

        // The check and the confirmed run each read the account once, by its object GUID.
        Assert.Equal(
            [$"Get-ADUser|{Account.ObjectGuid}", $"Get-ADUser|{Account.ObjectGuid}"],
            _directoryCalls.Skip(before).Where(call => call.StartsWith("Get-ADUser|", StringComparison.Ordinal)));

        // The on-premises state was read, by the object GUID, and found disabled: the sessions are revoked.
        var said = Field<string>(page, "secondSignOutNotice")!;
        Assert.StartsWith(SecondSignOutText.SignedOutNowStillOwed(Account.UserPrincipalName, synced: true), said, StringComparison.Ordinal);
        Assert.DoesNotContain("could not be read", said, StringComparison.Ordinal);
        Assert.Null(Field<(bool success, string message)?>(page, "operationResult"));
        Assert.Equal("POST revokeSignInSessions", _graphCalls[^1]);

        // Nothing after the move names the account by the name the move took from it.
        Assert.DoesNotContain(_directoryCalls.Skip(move + 1), call => call.EndsWith($"|{Account.DistinguishedName}", StringComparison.Ordinal));

        // And the protection check - for the check and for the confirmed run - was asked about the account where it is.
        Assert.Equal([InTheLockdownOu, InTheLockdownOu], _protectionAskedAt);
        Assert.Contains(AuditRows(_h.Root), row => Text(row, "action") == "EmergencyDisable_SignOutNow");
    }

    [Fact]
    public async Task ADisableThatMovesTheAccount_HandsItBackUnderTheNameItHasNow_AndOneThatDoesNotMoveIt_AsItWas()
    {
        ConfigureTheLockdownOu();

        var moved = await DisableAsShown(Account, lockdown: true);

        Assert.Equal(Account with { DistinguishedName = InTheLockdownOu }, moved.Target);

        var again = await DisableAsShown(moved.Target!);

        Assert.Equal(moved.Target, again.Target);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ThePage_HoldsTheAccountAsTheDisableLeftIt_UnlessALookupReplacedItWhileTheDisableRan(bool lookupLandsMeanwhile)
    {
        ConfigureTheLockdownOu();
        var page = PageFor();
        SetField(page, "moveToLockdownOu", true);
        var lookedUpMeanwhile = Account with { UserPrincipalName = "another.person@example.test" };

        RunWithChangeWhileSuspended(() => Call(page, "ExecuteDisable"), () =>
        {
            if (lookupLandsMeanwhile)
                SetField(page, "resolvedPrincipal", lookedUpMeanwhile);
        });

        Assert.Contains(MoveSent, _directoryCalls);
        Assert.Equal(
            lookupLandsMeanwhile ? lookedUpMeanwhile : Account with { DistinguishedName = InTheLockdownOu },
            Field<ResolvedDirectoryPrincipal>(page, "resolvedPrincipal"));
    }

    [Fact]
    public async Task AnAccountMovedSinceItWasLookedUp_IsDisabledWhereItIsNow_AndItsProtectionIsCheckedAgainForThere()
    {
        // Moved by someone else between the lookup and the click: the name the page holds names nothing now.
        const string elsewhere = "CN=Alex Doe,OU=Elsewhere,DC=example,DC=test";
        _movedElsewhereTo = elsewhere;

        var result = await DisableAsShown(Account);

        Assert.True(result.Success);
        Assert.Equal($"Get-ADUser|{Account.ObjectGuid}", _directoryCalls.First(call => call.StartsWith("Get-ADUser|", StringComparison.Ordinal)));
        Assert.Contains(DisableSent, _directoryCalls);
        Assert.Contains(ResetSent, _directoryCalls);
        Assert.DoesNotContain(_directoryCalls, call => call.EndsWith($"|{Account.DistinguishedName}", StringComparison.Ordinal));

        // Checked where it was looked up, and again where it is; the second check is a row that says why it was made.
        Assert.Equal([Account.DistinguishedName, elsewhere], _protectionAskedAt);
        Assert.Equal(
            [new DisableStepResult("ProtectedPrincipalCheck", "OK", null),
                new DisableStepResult("ProtectedPrincipalCheck", "OK", EmergencyDisableService.MovedSinceLookup(elsewhere))],
            result.Steps.Where(step => step.Step == "ProtectedPrincipalCheck"));
        Assert.Equal(
            $"The account has moved since it was looked up, so it was checked again where it is now: {elsewhere}.",
            EmergencyDisableService.MovedSinceLookup(elsewhere));
        Assert.Equal(elsewhere, result.Target!.DistinguishedName);
    }

    [Fact]
    public async Task AnAccountThatHasMovedToWhereItIsProtected_IsRefusedByTheDisable_BeforeAnythingIsWritten()
    {
        // Where it was looked up no rule covers it; where it is now, one does. A check on the name the page holds passes.
        const string elsewhere = "CN=Alex Doe,OU=Elsewhere,DC=example,DC=test";
        _movedElsewhereTo = elsewhere;
        _protectedAt.Add(elsewhere);
        _enabledOnPremises = false;
        var moved = EmergencyDisableService.MovedSinceLookup(elsewhere);

        var disable = await DisableAsShown(Account);

        Assert.False(disable.Success);
        Assert.Equal($"Target is a protected principal: it is in a protected OU {moved}", disable.Error);
        Assert.Equal(new DisableStepResult("ProtectedPrincipalCheck", "BLOCKED", disable.Error), disable.Steps[^1]);
        Assert.DoesNotContain(_directoryCalls, call => call.StartsWith("Set-AD", StringComparison.Ordinal));
        Assert.Empty(_graphRequests);
        var refused = Assert.Single(AuditRows(_h.Root));
        Assert.Equal("EmergencyDisable_Refused", Text(refused, "action"));
        Assert.Equal("ProtectedPrincipalCheck", Text(refused, "refusedAt"));
    }

    [Fact]
    public async Task SignOutAgain_ForAnAccountThatHasMovedToWhereItIsProtected_IsRefused_BeforeAnythingIsSent()
    {
        const string elsewhere = "CN=Alex Doe,OU=Elsewhere,DC=example,DC=test";
        _movedElsewhereTo = elsewhere;
        _protectedAt.Add(elsewhere);
        _enabledOnPremises = false;
        var moved = EmergencyDisableService.MovedSinceLookup(elsewhere);

        var signOut = await SignOutAsShown(Account);

        Assert.Equal([Account.DistinguishedName, elsewhere], _protectionAskedAt);
        Assert.Equal(SecondSignOutOutcome.Refused, signOut.Outcome);
        Assert.Equal($"Target is a protected principal: it is in a protected OU {moved} Nothing was sent.", signOut.Message);
        Assert.DoesNotContain("POST revokeSignInSessions", _graphCalls);
        var row = Assert.Single(AuditRows(_h.Root), r => Text(r, "action") == "EmergencyDisable_SecondSignOut_Refused");
        Assert.Equal("ProtectedPrincipalCheck", Text(row, "refusedAt"));
        Assert.Empty(Mails());
    }

    [Fact]
    public async Task SignOutAgain_ForAnAccountRenamedSinceItWasLookedUp_LooksForTheCloudAccountUnderTheNameItHasNow_AndSendsNothingToTheOldOnes()
    {
        // A cloud account outside the sync, found by its name. The account was renamed on-premises after it was
        // looked up: the old name's cloud account is no longer this account's, and none is under the new name.
        const string renamed = "alex.renamed@example.test";
        _synced = false;
        _enabledOnPremises = false;
        _upnNow = renamed;
        _notFoundAt.Add(renamed);

        var signOut = await SignOutAsShown(Account);

        // The directory is read first, the account checked again as it is now, and only then is Entra ID asked -
        // under the name the account has now.
        Assert.Equal(["adoe", "adoe"], _protectionAskedSam);
        Assert.Equal([$"GET /v1.0/users/{Uri.EscapeDataString(renamed)}"], _graphPaths);
        Assert.DoesNotContain("POST revokeSignInSessions", _graphCalls);
        Assert.NotEqual(SecondSignOutOutcome.Done, signOut.Outcome);
        Assert.False(signOut.SessionsRevoked);
    }

    [Theory]
    // Another account has taken the name: the object there carries another SID. Or the account is held with no SID
    // either: nothing shows that the object under the name is the one selected.
    [InlineData(AnotherSid)]
    [InlineData(null)]
    public async Task AnAccountHeldWithoutItsGuid_IsWrittenOnlyWhenTheReadUnderItsNameCarriesItsSid(string? heldSid)
    {
        var heldByName = Account with { ObjectGuid = null, ObjectSid = heldSid };

        var disable = await DisableAsShown(heldByName);

        Assert.False(disable.Success);
        Assert.Equal("ReadADPreState", disable.Steps[^1].Step);
        Assert.Equal("FAILED", disable.Steps[^1].Status);
        Assert.Contains(heldSid is null ? EmergencyDisableService.NoImmutableIdentifier : "Bound-object mismatch", disable.Error, StringComparison.Ordinal);
        Assert.DoesNotContain(_directoryCalls, call => call.StartsWith("Set-AD", StringComparison.Ordinal));
        Assert.DoesNotContain(_graphCalls, call => !call.StartsWith("GET ", StringComparison.Ordinal));

        _enabledOnPremises = false;
        var signOut = await SignOutAsShown(heldByName);
        Assert.False(signOut.SessionsRevoked);
        Assert.DoesNotContain("POST revokeSignInSessions", _graphCalls);
    }

    [Fact]
    public async Task AnAccountHeldWithoutItsGuid_AndShownByItsSid_IsWrittenAsTheObjectThatReadReturned()
    {
        var result = await DisableAsShown(Account with { ObjectGuid = null });

        Assert.True(result.Success);
        Assert.Equal(Account.ObjectGuid, result.Target!.ObjectGuid);
        Assert.Equal(Account.ObjectGuid, result.Snapshot!.TargetObjectGuid);
    }

    [Fact]
    public async Task ACloudAccountThatCarriesAnotherSid_WhenReadJustBeforeTheRevoke_IsSentNothing_AndASignOutIsOwed()
    {
        // The lookup reads it as this account's; the read after the on-premises disable finds another account's SID on it.
        _anotherSidFromRead = 2;

        var result = await DisableAsShown(Account);

        Assert.DoesNotContain("POST revokeSignInSessions", _graphCalls);
        Assert.Equal("SKIPPED", Assert.Single(result.Steps, step => step.Step == "RevokeEntraSessions").Status);
        Assert.Equal(new DisableStepResult("CloudAccount", "NOT TOUCHED", null) with { Detail = result.CloudDetail },
            Assert.Single(result.Steps, step => step.Step == "CloudAccount"));
        Assert.StartsWith("Read again just before the revoke, the cloud account", result.CloudDetail, StringComparison.Ordinal);
        Assert.False(result.Success);
        Assert.True(result.IncompleteInTheCloud);
        Assert.Equal(SecondSignOutState.OwedNow, result.SecondSignOut);
        Assert.StartsWith(CloudLookupText.OwedAfterAContradiction, Assert.Single(result.Steps, step => step.Step == "SecondSignOut").Detail, StringComparison.Ordinal);
        Assert.Single(AuditRows(_h.Root), row => Text(row, "action") == "EmergencyDisable_SecondSignOutOwed");
    }

    [Fact]
    public async Task ACloudAccountNoLongerSynced_WhenReadJustBeforeTheRevoke_IsSignedOut_NotDisabled_AndNothingSaysToWaitForASync()
    {
        _notSyncedFromRead = 2;

        var result = await DisableAsShown(Account);

        Assert.Contains("POST revokeSignInSessions", _graphCalls);
        Assert.DoesNotContain("PATCH user", _graphCalls);
        Assert.Equal(
            new DisableStepResult("DisableEntra", "NOT MADE", CloudLookupText.NoLongerSyncedAtTheRevoke),
            Assert.Single(result.Steps, step => step.Step == "DisableEntra"));
        Assert.False(result.Success);
        Assert.False(result.CloudSynced);
        Assert.Equal(SecondSignOutState.Owed, result.SecondSignOut);
        var owed = Assert.Single(result.Steps, step => step.Step == "SecondSignOut").Detail!;
        Assert.StartsWith(SecondSignOutText.NotSyncedLeftEnabled, owed, StringComparison.Ordinal);
        Assert.DoesNotContain("directory sync the cloud", owed, StringComparison.Ordinal);
        Assert.All(Mails(), mail => Assert.DoesNotContain("propagates to Entra on next directory sync", mail.Details["DisableEntra"], StringComparison.Ordinal));
    }

    [Fact]
    public async Task AnAccountWithNoGuidOnRecord_IsReadByTheNameItWasLookedUpUnder()
    {
        _enabledOnPremises = false;
        var withoutAGuid = Account with { ObjectGuid = null };

        var signOut = await SignOutAsShown(withoutAGuid);

        Assert.Equal(SecondSignOutOutcome.SignedOutNowStillOwed, signOut.Outcome);
        Assert.Equal([$"Get-ADUser|{Account.DistinguishedName}"], _directoryCalls.Where(call => call.StartsWith("Get-ADUser|", StringComparison.Ordinal)));
    }

    [Theory]
    [InlineData("CN=Alex Doe,OU=Staff,DC=example,DC=test", "CN=Alex Doe,OU=Lockdown,DC=example,DC=test")]
    [InlineData(@"CN=Doe\, Alex,OU=Staff,DC=example,DC=test", @"CN=Doe\, Alex,OU=Lockdown,DC=example,DC=test")]
    [InlineData("CN=Alex Doe", null)]
    [InlineData("", null)]
    [InlineData(null, null)]
    public void TheNameOfAMovedAccount_IsItsOwnRelativeNameUnderTheNewParent(string? dn, string? moved)
    {
        Assert.Equal(moved, EmergencyDisableService.MovedDn(dn, " OU=Lockdown,DC=example,DC=test "));
    }

    [Fact]
    public void TheAccountAsItIsNow_IsTheSameAccount_UnderWhatTheDirectoryRead_OrItselfWhenNothingDiffers_OrNoneWhenTheReadLacksWhatTheCheckNeeds()
    {
        EmergencyDisableService.OnPremisesState Read(string? dn, string? sam = "adoe", string? upn = "alex.doe@example.test", string? sid = AccountSid) =>
            new(true, dn) { SamAccountName = sam, UserPrincipalName = upn, ObjectSid = sid };

        Assert.Same(Account, EmergencyDisableService.AsItIsNow(Account, Read(Account.DistinguishedName!.ToUpperInvariant(), "ADOE")).Now);
        Assert.Equal(
            (Account with { DistinguishedName = InTheLockdownOu }, (string?)null),
            EmergencyDisableService.AsItIsNow(Account, Read(InTheLockdownOu)));
        Assert.Equal(
            (Account with { SamAccountName = "adoe-renamed", UserPrincipalName = "renamed@example.test" }, (string?)null),
            EmergencyDisableService.AsItIsNow(Account, Read(Account.DistinguishedName, "adoe-renamed", "renamed@example.test")));
        Assert.Equal(((ResolvedDirectoryPrincipal?)null, "distinguished name"), EmergencyDisableService.AsItIsNow(Account, Read(null)));
        Assert.Equal(((ResolvedDirectoryPrincipal?)null, "sAMAccountName, SID, user principal name"),
            EmergencyDisableService.AsItIsNow(Account, Read(Account.DistinguishedName, sam: null, upn: null, sid: null)));
    }

    [Fact]
    public async Task AnAccountWithNoUserPrincipalName_LookedUpByItsMailAddress_IsDisabled_ForWhatWasTypedIsNotAMissingName()
    {
        // The directory holds no user principal name for it; the lookup was by mail, and the field holds what was typed.
        var byMail = Account with { UserPrincipalName = "alex.doe@mail.example.test", UserPrincipalNameFromDirectory = false };
        _upnNow = "";

        var result = await DisableAsShown(byMail);

        Assert.DoesNotContain(result.Steps, step => step is { Step: "ProtectedPrincipalCheck", Status: "BLOCKED" });
        Assert.Equal("OK", Assert.Single(result.Steps, step => step.Step == "DisableAD").Status);

        // A name the directory did supply, and a read that has lost it, still refuses.
        Assert.Equal(((ResolvedDirectoryPrincipal?)null, "user principal name"), EmergencyDisableService.AsItIsNow(Account,
            new EmergencyDisableService.OnPremisesState(true, Account.DistinguishedName) { SamAccountName = "adoe", ObjectSid = AccountSid }));
    }

    [Fact]
    public async Task AnAccountRenamedSinceItWasLookedUp_ToANameThatIsProtected_IsRefused_BeforeAnythingIsWritten()
    {
        // Moved and renamed between the lookup and the click: the name it has now matches a protection rule by name,
        // and the name the page holds does not.
        const string elsewhere = "CN=Alex Doe,OU=Elsewhere,DC=example,DC=test";
        _movedElsewhereTo = elsewhere;
        _samNow = "adm-adoe";
        _protectedSam.Add("adm-adoe");

        var disable = await DisableAsShown(Account);

        Assert.False(disable.Success);
        Assert.Equal(["adoe", "adm-adoe"], _protectionAskedSam);
        Assert.Equal(new DisableStepResult("ProtectedPrincipalCheck", "BLOCKED", disable.Error), disable.Steps[^1]);
        Assert.StartsWith("Target is a protected principal: its name is protected", disable.Error, StringComparison.Ordinal);
        Assert.DoesNotContain(_directoryCalls, call => call.StartsWith("Set-AD", StringComparison.Ordinal));
        Assert.Empty(_graphRequests);
    }

    [Fact]
    public async Task AnAccountWhoseReadDoesNotReportItsSamAccountName_IsRefused_BeforeAnythingIsWritten_AndSignOutAgainSendsNothing()
    {
        _samNow = null;

        var disable = await DisableAsShown(Account);

        Assert.False(disable.Success);
        Assert.Equal(
            "The directory's read of the account did not report its sAMAccountName, so the protection check cannot be made on the account as it is now. Nothing was written.",
            disable.Error);
        Assert.DoesNotContain(_directoryCalls, call => call.StartsWith("Set-AD", StringComparison.Ordinal));
        Assert.Empty(_graphRequests);

        _enabledOnPremises = false;
        var signOut = await SignOutAsShown(Account);
        Assert.Equal(SecondSignOutOutcome.Refused, signOut.Outcome);
        Assert.StartsWith("The directory's read of the account did not report its sAMAccountName", signOut.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("POST revokeSignInSessions", _graphCalls);
    }

    // ---- a cloud state that cannot be read at all: the one rule -----------------------------------------

    [Fact]
    public async Task ACloudStateThatCannotBeReadAtAll_DisablesOnPremises_WritesNothingInTheCloud_AndIsIncompleteWithASignOutOwedNow()
    {
        // The search lists the account and the read of it is answered 503: nothing is known of the cloud state.
        _cloudEnabled = null;

        var result = await DisableAsShown(Account);

        AssertIncompleteBecauseTheCloudCouldNotBeRead(result, "Graph API returned 503 reading user state.");
    }

    /// <summary>
    /// Everything a disable whose cloud state could not be read says and does: the on-premises steps made, nothing sent
    /// to Graph but reads, and on every surface the same incomplete result - why, that the cloud account was not
    /// disabled or signed out, and that a sign-out is owed now, with what to do.
    /// </summary>
    private void AssertIncompleteBecauseTheCloudCouldNotBeRead(EmergencyDisableResult result, string cause)
    {
        var notRead = CloudStateUnreadableRule.NotRead(cause);
        var error = $"INCOMPLETE: the account is disabled on-premises. {notRead} {CloudStateUnreadableRule.WhatToDo}";

        // The on-premises steps ran, as for any account; nothing but reads went to Graph.
        Assert.Contains(DisableSent, _directoryCalls);
        Assert.Equal("OK", Assert.Single(result.Steps, step => step.Step == "DisableAD").Status);
        Assert.Equal("OK", Assert.Single(result.Steps, step => step.Step == "ResetPassword").Status);
        Assert.DoesNotContain(_graphCalls, call => !call.StartsWith("GET ", StringComparison.Ordinal));

        // Never a success, and never green.
        Assert.False(result.Success);
        Assert.True(result.IncompleteInTheCloud);
        Assert.Equal(error, result.Error);
        Assert.Equal(CloudLookupKind.Unreadable, result.Cloud);
        Assert.Equal(SecondSignOutState.OwedNow, result.SecondSignOut);
        Assert.Equal(new DisableStepResult("CloudAccount", "NOT READ", notRead), Assert.Single(result.Steps, step => step.Step == "CloudAccount"));
        Assert.Equal(new DisableStepResult("RevokeEntraSessions", "SKIPPED", $"Not made. {notRead}"), Assert.Single(result.Steps, step => step.Step == "RevokeEntraSessions"));
        Assert.Equal(new DisableStepResult("DisableEntra", "SKIPPED", $"Not made. {notRead}"), Assert.Single(result.Steps, step => step.Step == "DisableEntra"));
        Assert.Equal(new DisableStepResult("SecondSignOut", "OWED", CloudStateUnreadableRule.WhatToDo), result.Steps[^1]);

        // The closing row, the owed row and the notice say the same.
        var rows = AuditRows(_h.Root);
        var closing = Assert.Single(rows, row => Text(row, "action") == "EmergencyDisable");
        Assert.Equal("Failed", Text(closing, "result"));
        Assert.Equal(error, Text(closing, "error"));
        Assert.Equal("Unreadable", Text(closing, "cloudAccount"));
        Assert.Equal("OwedNow", Text(closing, "secondSignOut"));
        var owed = Assert.Single(rows, row => Text(row, "action") == "EmergencyDisable_SecondSignOutOwed");
        Assert.Equal($"Sign-out owed for {Account.UserPrincipalName}. {notRead} {CloudStateUnreadableRule.WhatToDo}", Text(owed, "error"));
        Assert.DoesNotContain(rows, row => Text(row, "action") == "EmergencyDisable_Refused");
        var mails = Mails();
        Assert.NotEmpty(mails);
        Assert.All(mails, mail =>
        {
            Assert.Equal(new ModuleNoticeState(EmergencyDisableService.CloudNotReadNotice), mail.State);
            Assert.Equal(error, mail.Error);
            Assert.Equal($"NOT READ - {notRead}", mail.Details["CloudAccount"]);
            Assert.Equal(CloudStateUnreadableRule.WhatToDo, mail.Details["What to do"]);
        });
    }

    [Fact]
    public void WhatTheRuleSays_OfACloudAccountItCouldNotRead_IsWhyAndThatNothingWasDoneThere()
    {
        Assert.Equal(
            "The cloud account could not be read (Graph API returned 503), so it was NOT disabled and its sign-in sessions were NOT revoked: "
            + "nothing was written or sent in the cloud.",
            CloudStateUnreadableRule.NotRead("Graph API returned 503."));
        Assert.Equal(CloudStateUnreadableRule.NotRead("Graph API returned 503"), CloudStateUnreadableRule.NotRead("Graph API returned 503."));
        Assert.Contains("(no answer)", CloudStateUnreadableRule.NotRead(null), StringComparison.Ordinal);
        Assert.Equal(
            "A sign-out is OWED NOW: use Sign out again once Entra ID answers, or disable the cloud account and revoke its sessions in Entra ID by hand.",
            CloudStateUnreadableRule.WhatToDo);
    }

    [Fact]
    public async Task ADisableWhoseCloudCouldNotBeRead_CanBeSignedOutAgainLater_OnceEntraIdAnswers()
    {
        _cloudEnabled = null;
        var disable = await DisableAsShown(Account);
        Assert.True(SecondSignOutText.OwedHere(disable.SecondSignOut));

        // Entra ID answers again: the account is disabled on-premises and its cloud account is still enabled.
        _cloudEnabled = true;
        _enabledOnPremises = false;
        var signOut = await SignOutAsShown(Account);

        Assert.Equal(SecondSignOutOutcome.SignedOutNowStillOwed, signOut.Outcome);
        Assert.Equal("POST revokeSignInSessions", _graphCalls[^1]);
    }

    [Fact]
    public async Task ThePage_AfterADisableWhoseCloudCouldNotBeRead_IsAWarning_NotGreen_AndOffersSignOutAgain()
    {
        _cloudEnabled = null;
        var page = PageFor();

        RunWithChangeWhileSuspended(() => Call(page, "ExecuteDisable"), () => { });

        Assert.Null(Field<(bool success, string message)?>(page, "operationResult"));
        Assert.Null(Field<string>(page, "secondSignOutNotice"));
        var notice = Field<string>(page, "cloudNotice")!;
        Assert.StartsWith("INCOMPLETE: the account is disabled on-premises. The cloud account could not be read (", notice, StringComparison.Ordinal);
        Assert.Contains(CloudStateUnreadableRule.WhatToDo, notice, StringComparison.Ordinal);
        Assert.True(PageSaysASignOutIsOwed(page));

        var html = await Drawn(page);
        Assert.Contains("Disabled on-premises. Nothing was written in the cloud.", html, StringComparison.Ordinal);
        Assert.DoesNotContain("Account disabled successfully.", html, StringComparison.Ordinal);
    }

    [Fact]
    public void TheConfirmation_ForACloudStateThatCannotBeRead_SaysTheOnPremisesStepsRunAndNothingIsDoneInTheCloud()
    {
        var unread = new CloudLookup(CloudLookupKind.Unreadable, null, "Graph API returned 503 reading user state.");

        Assert.Equal(
            ["Nothing in the cloud: the cloud account could not be read, so it will NOT be disabled or signed out, and the run will be INCOMPLETE with a sign-out owed at once"],
            CloudLookupText.WillDoInTheCloud(unread, nameOnlyMatchIncluded: false, NameOnlyMatchRule.Offered));
        var shown = CloudLookupText.Shown(unread, NameOnlyMatchRule.Offered);
        Assert.StartsWith("Cloud account: could not be read. Graph API returned 503 reading user state. ", shown, StringComparison.Ordinal);
        Assert.Contains("runs the on-premises steps and writes nothing in the cloud", shown, StringComparison.Ordinal);
        Assert.DoesNotContain("refused", shown, StringComparison.Ordinal);
    }

    // ---- the owed decision is made on the cloud state read after the on-premises disable ---------------

    [Theory]
    [InlineData(true, false, SecondSignOutState.NotNeeded)]   // a sync landed between the two reads: no window is left
    [InlineData(false, true, SecondSignOutState.Owed)]        // enabled now, whatever the earlier read said
    [InlineData(true, null, SecondSignOutState.Owed)]         // the read after the disable cannot be made: owed
    [InlineData(false, null, SecondSignOutState.Owed)]
    public async Task TheOwedDecision_IsMadeOnTheCloudStateReadAfterTheOnPremisesDisable_AndBeforeTheRevoke_AndAReadThatFailsIsOwed(
        bool before, bool? after, SecondSignOutState expected)
    {
        _cloudEnabledByRead = [before, after];

        var result = await DisableAsShown(Account);

        Assert.True(result.Success);
        Assert.Equal(expected, result.SecondSignOut);
        Assert.Equal(expected == SecondSignOutState.Owed, result.Steps.Any(step => step.Step == "SecondSignOut"));

        // The second read asks for the cloud object by its id, and it is made before the revoke: the window is shut
        // only if the cloud showed the account disabled when the revoke was made.
        Assert.Equal(["GET user", "GET user", "POST revokeSignInSessions"], _graphCalls);
        Assert.Equal($"GET /v1.0/users/{CloudId}", _graphPaths[1]);
        Assert.Contains(DisableSent, _directoryCalls);
    }

    [Fact]
    public async Task ASyncThatLandsAfterTheRevoke_LeavesTheSecondSignOutOwed()
    {
        // Enabled when the run looked and when the revoke was made; a sync disables it in the cloud straight after.
        // A read made after the revoke would find it disabled and conclude that no window was ever open.
        _syncLandsRightAfterTheRevoke = true;

        var result = await DisableAsShown(Account);

        Assert.Equal(SecondSignOutState.Owed, result.SecondSignOut);
        Assert.Equal("POST revokeSignInSessions", _graphCalls[^1]);
        Assert.False(_cloudEnabled);
    }

    [Fact]
    public async Task ACloudOnlyAccount_IsNotReadAgain_ItsStateIsWrittenByTheRunItself()
    {
        _synced = false;

        await DisableAsShown(Account);

        Assert.Equal(["GET user", "PATCH user", "POST revokeSignInSessions"], _graphCalls);
    }

    // ---- the cloud account is bound to the validated account, not named ------------------------------

    [Fact]
    public async Task TheCloudWrites_GoToTheObjectTheReadBound_ByItsId_NotToWhateverTheNameResolvesTo()
    {
        _synced = false;

        var result = await DisableAsShown(Account);

        Assert.True(result.Success);
        Assert.Equal($"GET /v1.0/users/{Uri.EscapeDataString(Account.UserPrincipalName)}", _graphPaths[0]);
        Assert.Equal(
            [$"PATCH /v1.0/users/{CloudId}", $"POST /v1.0/users/{CloudId}/revokeSignInSessions"],
            _graphPaths.Where(call => !call.StartsWith("GET ", StringComparison.Ordinal)));
    }

    [Fact]
    public async Task SignOutAgain_ForACloudAccountMatchedByName_RevokesIt_AndSaysHowItWasMatched()
    {
        // The account's cloud account, not synced and with no on-premises identifier, disabled by an earlier run.
        _synced = false;
        _cloudEnabled = false;
        var matchedByName = CloudLookupText.MatchedByName(Account.UserPrincipalName);

        // The check shows the cloud account it read and how it is matched, and sends nothing.
        var check = await Service().CheckSignOutAgainAsync(Account, Ticket, Operator, "10.0.0.1", Permission());

        Assert.Equal(SecondSignOutOutcome.AwaitingConfirmation, check.Outcome);
        Assert.EndsWith(matchedByName, check.Message, StringComparison.Ordinal);
        Assert.Equal(CloudLookupKind.MatchedByName, check.Cloud!.Kind);
        Assert.Equal(
            new CloudAccount(CloudId, false, false, "Alex Doe (cloud)", Account.UserPrincipalName, new DateTimeOffset(2019, 3, 4, 9, 30, 0, TimeSpan.Zero)),
            check.Cloud.Account);
        Assert.DoesNotContain("POST revokeSignInSessions", _graphCalls);

        // Confirmed with the account included: it is signed out, and the run says who made the match.
        var signOut = await Service().SignOutAgainAsync(
            Account, Ticket, Operator, "10.0.0.1", Permission(), CloudConfirmation.Of(check.Cloud, nameOnlyMatchIncluded: true));

        Assert.Equal(SecondSignOutOutcome.Done, signOut.Outcome);
        Assert.EndsWith(MatchedAndIncluded, signOut.Message, StringComparison.Ordinal);
        // The revoke, then the read that the account is still disabled before the sign-out is said done.
        Assert.Equal([$"POST /v1.0/users/{CloudId}/revokeSignInSessions", $"GET /v1.0/users/{CloudId}"], _graphPaths[^2..]);
        var row = Assert.Single(AuditRows(_h.Root));
        Assert.Equal("EmergencyDisable_SecondSignOut", Text(row, "action"));
        Assert.Equal("MatchedByName", Text(row, "cloudAccount"));
        Assert.All(Mails(), mail => Assert.Equal($"MATCHED BY NAME - {MatchedAndIncluded}", mail.Details["CloudAccount"]));
    }

    // ---- a cloud account matched by its name only is written only when the operator, shown it, includes it ----

    [Theory]
    [InlineData("CN=Someone Else,OU=Admins,DC=example,DC=test")]
    [InlineData("")]
    public async Task ASyncedNameOnlyMatch_WhoseSourceIsNotShownToBeThisAccount_IsNotWritten_EvenTicked_AndASignOutIsOwedByHand(string source)
    {
        // A synced cloud account under the name, with no SID reported, synced from another on-premises account - or
        // from one Entra ID does not name. The protection check was made on this account, not on that one.
        _cloudSid = null;
        _cloudSourceDn = source;
        _nameOnlyMatchIncluded = true;

        var result = await DisableAsShown(Account);

        Assert.False(result.Success);
        Assert.True(result.IncompleteInTheCloud);
        Assert.Equal(CloudLookupKind.SourceNotEstablished, result.Cloud);
        Assert.Equal(SecondSignOutState.OwedByHand, result.SecondSignOut);
        Assert.Contains(DisableSent, _directoryCalls);
        Assert.DoesNotContain(_graphPaths, call => !call.StartsWith("GET ", StringComparison.Ordinal));
        Assert.Equal("NOT TOUCHED", Assert.Single(result.Steps, step => step.Step == "CloudAccount").Status);
        Assert.Contains("could not be put to the protection check", result.Error, StringComparison.Ordinal);
        Assert.Equal(EmergencyDisableService.SourceNotEstablishedNotice, Mails()[0].State!.Label);

        var signOut = await SignOutAsShown(Account);
        Assert.Equal(SecondSignOutOutcome.CloudAccountNotBound, signOut.Outcome);
        Assert.DoesNotContain("POST revokeSignInSessions", _graphCalls);
    }

    [Fact]
    public async Task ACloudAccountMatchedByNameOnly_ThatTheOperatorDidNotInclude_IsNotWritten_AndTheRunIsIncomplete()
    {
        // An old on-premises account outside the sync, and a cloud account under the same name that may be another
        // person's: nothing but the name ties them. The box is unticked, as a page starts it.
        _synced = false;
        _nameOnlyMatchIncluded = false;

        var result = await DisableAsShown(Account);

        // The on-premises steps ran; nothing was written in the cloud.
        Assert.Contains(DisableSent, _directoryCalls);
        Assert.Contains(ResetSent, _directoryCalls);
        Assert.DoesNotContain(_graphCalls, call => !call.StartsWith("GET ", StringComparison.Ordinal));

        // Not a success: incomplete, naming the cloud account that was found and what to do about it.
        const string notIncluded =
            "A cloud account under this name was found (Alex Doe (cloud) <alex.doe@example.test>, created 2019-03-04; object id "
            + CloudId + "). Nothing ties it to this account but its name, it was not included when the run was confirmed, and it is NOT touched.";
        Assert.False(result.Success);
        Assert.True(result.IncompleteInTheCloud);
        Assert.Equal(CloudLookupKind.NameOnlyNotIncluded, result.Cloud);
        Assert.Equal(
            $"INCOMPLETE: the account is disabled on-premises. {notIncluded} If that cloud account is this person's, disable it and sign it "
            + "out in Entra ID - or look the account up again and include it.",
            result.Error);
        Assert.Equal(new DisableStepResult("CloudAccount", "NOT TOUCHED", notIncluded), Assert.Single(result.Steps, step => step.Step == "CloudAccount"));

        var row = Assert.Single(AuditRows(_h.Root));
        Assert.Equal("Failed", Text(row, "result"));
        Assert.Equal("NameOnlyNotIncluded", Text(row, "cloudAccount"));
        Assert.False(row.TryGetProperty("nameOnlyMatchIncludedByOperator", out _));
        Assert.All(Mails(), mail =>
        {
            Assert.Equal(new ModuleNoticeState("INCOMPLETE - CLOUD ACCOUNT UNDER THIS NAME NOT TOUCHED"), mail.State);
            Assert.Equal(CloudLookupText.WhatToDo(CloudLookupKind.NameOnlyNotIncluded), mail.Details["What to do"]);
        });

        // Sign out again for it, left out as well, sends nothing.
        var signOut = await SignOutAsShown(Account);

        Assert.Equal(SecondSignOutOutcome.CloudAccountNotIncluded, signOut.Outcome);
        Assert.StartsWith(notIncluded, signOut.Message, StringComparison.Ordinal);
        Assert.Contains("Nothing was sent.", signOut.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(_graphCalls, call => !call.StartsWith("GET ", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("another object under the name")]
    [InlineData("found another way")]
    [InlineData("nothing was shown")]
    public async Task TheCloudWrites_GoOnlyToTheObjectThatWasShownAndConfirmed_FoundTheSameWay(string changed)
    {
        // What the operator confirmed, and what Entra ID holds when the run writes, differ.
        _synced = false;
        var confirmed = changed switch
        {
            "another object under the name" => new CloudConfirmation(CloudLookupKind.MatchedByName, "00000000-0000-4000-8000-00000000000a", true),
            "found another way" => new CloudConfirmation(CloudLookupKind.Bound, CloudId, false),
            _ => CloudConfirmation.Nothing,
        };

        var result = await Service().DisableAsync(Account, Ticket, Operator, "10.0.0.1", Permission(), confirmed, moveToLockdownOu: false);

        // The on-premises steps ran, nothing was written in the cloud, and the run says the plan changed.
        Assert.Contains(DisableSent, _directoryCalls);
        Assert.DoesNotContain(_graphCalls, call => !call.StartsWith("GET ", StringComparison.Ordinal));
        Assert.False(result.Success);
        Assert.True(result.IncompleteInTheCloud);
        Assert.Equal(CloudLookupKind.PlanChanged, result.Cloud);
        Assert.Equal(
            "INCOMPLETE: the account is disabled on-premises. What Entra ID holds for this account is not what was shown when the run was "
            + "confirmed, so nothing is written in the cloud. Found now: a cloud account matched by its name only (" + CloudAccountNamed
            + "; object id " + CloudId + "). Look the account up again: the page shows what Entra ID holds now, and the run can be "
            + "confirmed and made again for the cloud.",
            result.Error);
        Assert.Equal("PlanChanged", Text(Assert.Single(AuditRows(_h.Root)), "cloudAccount"));
        Assert.All(Mails(), mail => Assert.Equal(
            new ModuleNoticeState("INCOMPLETE - NOTHING WRITTEN IN THE CLOUD - NOT WHAT WAS CONFIRMED"), mail.State));

        // Sign out again is held to what its check showed in the same way: it sends nothing and says so.
        _cloudEnabled = false;
        var signOut = await Service().SignOutAgainAsync(Account, Ticket, Operator, "10.0.0.1", Permission(), confirmed);

        Assert.Equal(SecondSignOutOutcome.CloudPlanChanged, signOut.Outcome);
        Assert.EndsWith("Nothing was sent. Use Sign out again once more to see what Entra ID holds now.", signOut.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(_graphCalls, call => !call.StartsWith("GET ", StringComparison.Ordinal));
    }

    [Theory]
    // what was found, what was confirmed, the rule -> what the run may do
    [InlineData(CloudLookupKind.Bound, CloudLookupKind.Bound, true, false, NameOnlyMatchRule.Offered, CloudLookupKind.Bound)]
    [InlineData(CloudLookupKind.Bound, CloudLookupKind.Bound, false, false, NameOnlyMatchRule.Offered, CloudLookupKind.PlanChanged)]
    [InlineData(CloudLookupKind.Bound, CloudLookupKind.MatchedByName, true, true, NameOnlyMatchRule.Offered, CloudLookupKind.PlanChanged)]
    [InlineData(CloudLookupKind.MatchedByName, CloudLookupKind.MatchedByName, true, true, NameOnlyMatchRule.Offered, CloudLookupKind.MatchedByName)]
    [InlineData(CloudLookupKind.MatchedByName, CloudLookupKind.MatchedByName, true, false, NameOnlyMatchRule.Offered, CloudLookupKind.NameOnlyNotIncluded)]
    [InlineData(CloudLookupKind.MatchedByName, CloudLookupKind.MatchedByName, false, true, NameOnlyMatchRule.Offered, CloudLookupKind.PlanChanged)]
    [InlineData(CloudLookupKind.MatchedByName, CloudLookupKind.Bound, true, false, NameOnlyMatchRule.Offered, CloudLookupKind.PlanChanged)]
    // The owner's other two answers, behind the same switch.
    [InlineData(CloudLookupKind.MatchedByName, CloudLookupKind.MatchedByName, true, true, NameOnlyMatchRule.NeverTouched, CloudLookupKind.NameOnlyNotIncluded)]
    [InlineData(CloudLookupKind.MatchedByName, CloudLookupKind.MatchedByName, true, false, NameOnlyMatchRule.WrittenWithoutAsking, CloudLookupKind.MatchedByName)]
    [InlineData(CloudLookupKind.MatchedByName, CloudLookupKind.MatchedByName, false, false, NameOnlyMatchRule.WrittenWithoutAsking, CloudLookupKind.PlanChanged)]
    public void WhatARunMayWriteInTheCloud_IsWhatWasShownAndConfirmed_AndANameOnlyMatchOnlyAsItsRuleSays(
        CloudLookupKind found, CloudLookupKind confirmedKind, bool sameObject, bool included, NameOnlyMatchRule rule, CloudLookupKind expected)
    {
        var account = new CloudAccount(CloudId, true, false, "Alex Doe (cloud)", "alex.doe@example.test");
        var now = new CloudLookup(found, account, found == CloudLookupKind.MatchedByName ? "matched by name." : null);
        var confirmed = new CloudConfirmation(confirmedKind, sameObject ? CloudId.ToUpperInvariant() : "00000000-0000-4000-8000-00000000000a", included);

        var held = EmergencyDisableService.HoldToWhatWasConfirmed(now, confirmed, rule);

        Assert.Equal(expected, held.Kind);

        // An account is handed on to be written only for a match the run may write, and it is the one that was found.
        Assert.Equal(expected is CloudLookupKind.Bound or CloudLookupKind.MatchedByName ? account : null, held.Account);
    }

    [Fact]
    public void TheSwitchForACloudAccountMatchedByNameOnly_IsOffered()
    {
        Assert.Equal(NameOnlyMatchRule.Offered, EmergencyDisableService.NameOnlyMatches);
    }

    [Fact]
    public void WhatWasNotShown_OrCouldNotBeRead_ConfirmsNothing_AndAStateThatCannotBeReadIsLeftToItsOwnRule()
    {
        Assert.Equal(new CloudConfirmation(CloudLookupKind.Unreadable, null, false), CloudConfirmation.Of(null, nameOnlyMatchIncluded: true));

        // A tick means something only for a match by name only.
        var bound = new CloudLookup(CloudLookupKind.Bound, new CloudAccount(CloudId, true, true), null);
        Assert.False(CloudConfirmation.Of(bound, nameOnlyMatchIncluded: true).NameOnlyMatchIncluded);

        var unreadable = new CloudLookup(CloudLookupKind.Unreadable, null, "no answer");
        Assert.Same(unreadable, EmergencyDisableService.HoldToWhatWasConfirmed(unreadable, CloudConfirmation.Nothing, NameOnlyMatchRule.Offered));
    }

    [Fact]
    public void TheConfirmation_SaysWhatWillBeDoneInTheCloudForThePlanShown_AndPromisesNothingThePlanDoesNotHold()
    {
        var notSynced = new CloudAccount(CloudId, true, false, "Alex Doe (cloud)", "alex.doe@example.test", new DateTimeOffset(2019, 3, 4, 0, 0, 0, TimeSpan.Zero));
        var synced = notSynced with { IsSynced = true };
        IReadOnlyList<string> WillDo(CloudLookup? shown, bool included = false, NameOnlyMatchRule rule = NameOnlyMatchRule.Offered) =>
            CloudLookupText.WillDoInTheCloud(shown, included, rule);
        static bool PromisesAWrite(IReadOnlyList<string> lines) =>
            lines.Any(line => line.StartsWith("Revoke", StringComparison.Ordinal) || line.StartsWith("Disable", StringComparison.Ordinal));

        // A match by this account's SID: its sessions revoked, and its disable as its sync state allows.
        Assert.Equal(
            [$"Revoke the sign-in sessions of the cloud account {CloudAccountNamed} (refresh tokens and session cookies; access already issued can last until it expires)",
                "Disable that cloud account"],
            WillDo(new CloudLookup(CloudLookupKind.Bound, notSynced, null)));
        Assert.Equal(
            "Leave its cloud disable to the next directory sync: Entra ID refuses a direct disable of a synced account",
            WillDo(new CloudLookup(CloudLookupKind.Bound, synced, null))[1]);

        // A match by name only: nothing promised until it is included.
        var byName = new CloudLookup(CloudLookupKind.MatchedByName, notSynced, "matched by name.");
        Assert.Equal(
            [$"NOT touch the cloud account {CloudAccountNamed}, matched to this account by name only: the run will be INCOMPLETE"],
            WillDo(byName));
        Assert.True(PromisesAWrite(WillDo(byName, included: true)));
        Assert.False(PromisesAWrite(WillDo(byName, included: true, NameOnlyMatchRule.NeverTouched)));
        Assert.True(PromisesAWrite(WillDo(byName, included: false, NameOnlyMatchRule.WrittenWithoutAsking)));

        // And no cloud action at all for a plan that holds none.
        CloudLookup?[] nothingToWrite =
        [
            null,
            new CloudLookup(CloudLookupKind.None, null, "none found."),
            new CloudLookup(CloudLookupKind.NotTouched, null, CloudLookupText.AnotherAccounts),
            new CloudLookup(CloudLookupKind.Unreadable, null, "no answer"),
        ];
        Assert.All(nothingToWrite, shown => Assert.False(PromisesAWrite(WillDo(shown, included: true))));
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(false, true)]
    public async Task ThePage_ShowsTheCloudAccountBeforeConfirm_AndOffersTheTickOnlyForAMatchByNameOnly_Unticked(bool synced, bool ticked)
    {
        _synced = synced;
        _nameOnlyMatchIncluded = ticked;
        var page = PageFor();
        var shown = Field<CloudLookup>(page, "cloudShown")!;

        var html = System.Net.WebUtility.HtmlDecode(await Drawn(page));

        // Which cloud account, how it was found, and what names it to a person.
        Assert.Contains(CloudLookupText.Shown(shown, NameOnlyMatchRule.Offered), html, StringComparison.Ordinal);
        Assert.Contains(CloudAccountNamed, html, StringComparison.Ordinal);
        Assert.Contains($"object id {CloudId}", html, StringComparison.Ordinal);
        Assert.Contains(synced ? "found by this account's on-premises SID" : "found by NAME ONLY", html, StringComparison.Ordinal);

        // The tick, only for a match by name only; and the confirmation lists exactly what the plan holds.
        var tick = $"Also disable and sign out the cloud account {CloudAccountNamed}, which is matched to this account by name only";
        Assert.Equal(!synced, html.Contains(tick, StringComparison.Ordinal));
        foreach (var line in CloudLookupText.WillDoInTheCloud(shown, ticked, NameOnlyMatchRule.Offered))
            Assert.Contains($"<li>{line}</li>", html, StringComparison.Ordinal);
        Assert.Equal(synced || ticked, html.Contains("<li>Revoke the sign-in sessions of the cloud account", StringComparison.Ordinal));
        Assert.Contains("and does in the cloud what is listed above and nothing else", html, StringComparison.Ordinal);

        // A page's own box starts unticked, and a new operation leaves it so.
        _ = Call(page, "ResetForm");
        Assert.False(Field<bool>(page, "includeNameOnlyMatch"));
        Assert.Null(Field<CloudLookup>(page, "cloudShown"));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ThePage_HandsTheDisableWhatWasShownAndTicked_AndAnUntickedMatchByNameOnlyIsAWarning_NotASuccess(bool ticked)
    {
        _synced = false;
        _nameOnlyMatchIncluded = ticked;
        var page = PageFor();

        RunWithChangeWhileSuspended(() => Call(page, "ExecuteDisable"), () =>
        {
            // A tick landing while the disable runs is not this run's: what was confirmed was read above the yield.
            SetField(page, "includeNameOnlyMatch", !ticked);
        });

        var banner = Field<(bool success, string message)?>(page, "operationResult");
        var wrote = _graphCalls.Any(call => !call.StartsWith("GET ", StringComparison.Ordinal));
        Assert.Equal(ticked, wrote);
        if (ticked)
        {
            Assert.True(banner!.Value.success);
            Assert.Contains(MatchedAndIncluded, banner.Value.message, StringComparison.Ordinal);
        }
        else
        {
            Assert.Null(banner);
            Assert.StartsWith("INCOMPLETE: the account is disabled on-premises. A cloud account under this name was found", Field<string>(page, "cloudNotice"), StringComparison.Ordinal);
        }
    }

    [Fact]
    public void ThePage_SignOutAgainForAMatchByNameOnly_ShowsTheCloudAccount_AndSendsNothingUntilItIsIncluded()
    {
        _synced = false;
        _cloudEnabled = false;
        var page = PageFor();

        // The check stages the confirmation with the cloud account it read, its box unticked.
        RunWithChangeWhileSuspended(() => Call(page, "CheckSignOutAgain"), () => { });

        Assert.NotNull(Field<string>(page, "signOutPlan"));
        Assert.Equal(CloudLookupKind.MatchedByName, Field<CloudLookup>(page, "signOutShown")!.Kind);
        Assert.False(Field<bool>(page, "includeNameOnlyMatchInSignOut"));

        // Confirmed without the tick - a click the disabled button did not stop - nothing is sent, and it is said.
        RunWithChangeWhileSuspended(() => Call(page, "SignOutAgain"), () => { });

        Assert.DoesNotContain("POST revokeSignInSessions", _graphCalls);
        var refused = Field<(bool success, string message)?>(page, "operationResult")!.Value;
        Assert.False(refused.success);
        Assert.Contains("it was not included when the run was confirmed, and it is NOT touched. Nothing was sent.", refused.message, StringComparison.Ordinal);

        // Checked again and included: the revoke goes to the object that was shown.
        RunWithChangeWhileSuspended(() => Call(page, "CheckSignOutAgain"), () => { });
        SetField(page, "includeNameOnlyMatchInSignOut", true);
        RunWithChangeWhileSuspended(() => Call(page, "SignOutAgain"), () => { });

        Assert.Equal([$"POST /v1.0/users/{CloudId}/revokeSignInSessions", $"GET /v1.0/users/{CloudId}"], _graphPaths[^2..]);
        Assert.True(Field<(bool success, string message)?>(page, "operationResult")!.Value.success);
    }

    [Fact]
    public async Task ACloudAccountWithNoIdentifier_IsTheAccountsOwn_WhenItIsTheObjectTheResolverBoundItTo()
    {
        _cloudSid = null;
        _synced = false;
        var boundByTheResolver = Account with { EntraObjectId = CloudId };

        var result = await DisableAsShown(boundByTheResolver);

        Assert.True(result.Success);
        Assert.Equal($"GET /v1.0/users/{CloudId}", _graphPaths[0]);
        Assert.Contains($"PATCH /v1.0/users/{CloudId}", _graphPaths);
    }

    // What a run says of an account Entra ID holds nothing for, concluded from both answers: the search by the account's
    // on-premises SID and the read by its name.
    private const string NoCloudAccountByName =
        "No cloud account was found for this account in the tenant the module's Graph credential is for (Graph Delinea Secret ID 42): "
        + "none under its on-premises SID and none under the name alex.doe@example.test. Nothing was done in the cloud. A cloud account "
        + "this person has under another name, or a deleted one, is not covered: check Entra ID.";

    [Fact]
    public async Task AConfirmationToSignOutASyncedAccount_DoesNotBecomeACloudDisable_WhenTheAccountIsNoLongerSyncedAtTheWrite()
    {
        // Shown synced: the confirmation said its cloud disable is left to the sync. At the write the same object,
        // under the same SID, is no longer synced - a run as confirmed would add a direct cloud disable.
        var service = Service();
        var confirmed = await ConfirmedAsShown(service, Account);
        _cloudSid = AccountSid;
        _synced = false;

        var result = await service.DisableAsync(Account, Ticket, Operator, "10.0.0.1", Permission(), confirmed, moveToLockdownOu: false);

        Assert.Equal(CloudLookupKind.PlanChanged, result.Cloud);
        Assert.Contains("no longer synced from on-premises, so a run would also disable it in the cloud - which was not confirmed", result.CloudDetail, StringComparison.Ordinal);
        Assert.DoesNotContain(_graphPaths, call => !call.StartsWith("GET ", StringComparison.Ordinal));
        Assert.Contains(DisableSent, _directoryCalls);
    }

    [Fact]
    public async Task ACloudObjectUnderThisAccountsSid_ThatIsNotTheObjectTheLookupBound_IsNotTouched_AndTheRunSaysWhichTwoDisagree()
    {
        const string boundElsewhere = "00000000-0000-4000-8000-0000000000b0";
        var bound = Account with { EntraObjectId = boundElsewhere };

        var result = await DisableAsShown(bound);

        Assert.Equal(CloudLookupKind.NotTouched, result.Cloud);
        Assert.Equal(CloudLookupText.IdentifiersDisagree(CloudId, boundElsewhere), result.CloudDetail);
        Assert.Contains($"object id {CloudId}", result.CloudDetail, StringComparison.Ordinal);
        Assert.Contains($"object id {boundElsewhere}", result.CloudDetail, StringComparison.Ordinal);
        Assert.DoesNotContain(_graphPaths, call => !call.StartsWith("GET ", StringComparison.Ordinal));
        Assert.Contains(DisableSent, _directoryCalls);
    }

    // ---- the cloud account is looked for by the account's on-premises SID first ------------------------

    [Fact]
    public async Task TheCloudAccount_IsFoundByTheAccountsOnPremisesSid_EvenWhenItsCloudNameDiffers()
    {
        // The synced cloud object answers to another name than the on-premises account's: a read by name finds nothing.
        _notFoundAt.Add(Account.UserPrincipalName);

        var result = await DisableAsShown(Account);

        Assert.True(result.Success);
        Assert.Equal(CloudLookupKind.Bound, result.Cloud);
        Assert.Equal(SecondSignOutState.Owed, result.SecondSignOut);

        // The search first, by the SID, among users; then the object it lists, by its id - and never the name.
        Assert.Equal(
            $"?$filter=onPremisesSecurityIdentifier eq '{AccountSid}'&$select=id,onPremisesSecurityIdentifier",
            Assert.Single(_sidSearches));
        Assert.Equal("SEARCH by SID", _graphRequests[0]);
        Assert.Equal($"GET /v1.0/users/{CloudId}", _graphRequests[1]);
        Assert.Contains($"POST /v1.0/users/{CloudId}/revokeSignInSessions", _graphRequests);
        Assert.DoesNotContain(_graphPaths, path => path.Contains(Uri.EscapeDataString(Account.UserPrincipalName), StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task TheNameIsRead_OnlyAfterTheSearchAnswersInFullThatNothingIsUnderTheSid()
    {
        // Not synced: nothing carries the account's SID, and the tenant's account under the name is read next.
        _synced = false;

        await DisableAsShown(Account);

        Assert.Equal(
            ["SEARCH by SID", $"GET /v1.0/users/{Uri.EscapeDataString(Account.UserPrincipalName)}"],
            _graphRequests.Take(2));
    }

    [Theory]
    [InlineData("429", "Graph answered 429 for the search of users by on-premises SID")]
    [InlineData("503", "Graph answered 503 for the search of users by on-premises SID")]
    [InlineData("""{"value":[],"@odata.nextLink":"https://graph.example.test/next"}""", "Graph's answer to the search of users by on-premises SID was not whole")]
    [InlineData("""{"nothing":true}""", "Graph's answer to the search of users by on-premises SID could not be read")]
    [InlineData("""{"value":[{"id":"9a3b2c1d-0e4f-4a5b-8c6d-7e8f9a0b1c2d","onPremisesSecurityIdentifier":"S-1-5-21-1000000000-1000000000-1000000000-2208"}]}""",
        "Graph answered the search of users with an entry that has no object id or is under another SID")]
    public async Task ASearchThatIsNotAnsweredInFull_IsNotNoCloudAccount_TheCloudStateIsUnreadable_AndTheNameIsNotReadInItsPlace(
        string answered, string why)
    {
        if (int.TryParse(answered, out var status))
            _sidSearchStatus = (HttpStatusCode)status;
        else
            _sidSearchBody = answered;
        _cloudEnabled = false;

        var signOut = await SignOutAsShown(Account);

        Assert.Equal(SecondSignOutOutcome.CloudStateUnreadable, signOut.Outcome);
        Assert.Equal(
            $"The cloud state of {Account.UserPrincipalName} could not be read: The search of Entra ID for this account's on-premises SID "
            + $"was not answered: {why}. Nothing was sent, so no session was ended by this run; the sign-out is still owed.",
            signOut.Message);

        var disable = await DisableAsShown(Account);

        // The on-premises steps run, and the cloud, not read, is not written.
        AssertIncompleteBecauseTheCloudCouldNotBeRead(disable, $"The search of Entra ID for this account's on-premises SID was not answered: {why}.");

        // Two searches, and nothing else: no read by name, no write.
        Assert.Equal(["SEARCH by SID", "SEARCH by SID"], _graphRequests);
    }

    [Fact]
    public async Task MoreThanOneCloudAccountUnderTheSid_IsNotWritten_TheOnPremisesStepsRun_AndTheRunIsIncomplete()
    {
        _sidSearchBody = $$"""
            {"value":[{"id":"{{CloudId}}","onPremisesSecurityIdentifier":"{{AccountSid}}"},
                      {"id":"00000000-0000-4000-8000-000000000002","onPremisesSecurityIdentifier":"{{AccountSid}}"}]}
            """;

        var result = await DisableAsShown(Account);

        Assert.Contains(DisableSent, _directoryCalls);
        Assert.Equal(["SEARCH by SID"], _graphRequests);
        Assert.Equal(CloudLookupKind.SeveralUnderTheSid, result.Cloud);
        Assert.True(result.IncompleteInTheCloud);
        Assert.Equal(
            "INCOMPLETE: the account is disabled on-premises. Entra ID holds more than one account under this account's on-premises SID, "
            + "so which is this account's cannot be said and none is touched. Find the accounts that carry this SID in Entra ID: disable "
            + "those that are this person's and revoke their sessions there.",
            result.Error);

        // The cloud steps say why they were not made - and nothing here speaks of an account "under this name".
        Assert.Equal(
            new DisableStepResult("RevokeEntraSessions", "SKIPPED", $"Not made. {CloudLookupText.MoreThanOneUnderTheSid}"),
            Assert.Single(result.Steps, step => step.Step == "RevokeEntraSessions"));
        Assert.DoesNotContain(result.Steps, step => (step.Detail ?? "").Contains("under this name", StringComparison.Ordinal));

        // Accounts under this account's own SID keep their sessions: a sign-out is owed, by hand, and it is on record -
        // in the steps, in the disable's row, in a row of its own and in the mail. The page's own button is not for it.
        const string owedByHand =
            "Several cloud accounts carry this account's on-premises SID and none was touched, so their sign-in sessions were NOT revoked. "
            + "A sign-out is OWED BY HAND: in Entra ID, disable those that are this person's and revoke their sessions - Sign out again will "
            + "not act on them.";
        Assert.Equal(SecondSignOutState.OwedByHand, result.SecondSignOut);
        Assert.False(SecondSignOutText.OwedHere(result.SecondSignOut));
        Assert.Equal(new DisableStepResult("SecondSignOut", "OWED", owedByHand), result.Steps[^1]);
        var rows = AuditRows(_h.Root);
        Assert.Equal("OwedByHand", Text(Assert.Single(rows, row => Text(row, "action") == "EmergencyDisable"), "secondSignOut"));
        var owedRow = Assert.Single(rows, row => Text(row, "action") == "EmergencyDisable_SecondSignOutOwed");
        Assert.Equal($"Sign-out owed for {Account.UserPrincipalName}. {owedByHand}", Text(owedRow, "error"));
        Assert.All(Mails(), mail =>
        {
            Assert.Equal(
                new ModuleNoticeState("INCOMPLETE - SEVERAL CLOUD ACCOUNTS CARRY THIS SID - NONE TOUCHED - SIGN-OUT OWED BY HAND"), mail.State);
            Assert.Equal(CloudLookupText.WhatToDo(CloudLookupKind.SeveralUnderTheSid), mail.Details["What to do"]);
            Assert.StartsWith("OWED - ", mail.Details["SecondSignOut"], StringComparison.Ordinal);
        });

        // Sign out again says the same, and sends nothing.
        var signOut = await SignOutAsShown(Account);

        Assert.Equal(SecondSignOutOutcome.CloudAccountNotBound, signOut.Outcome);
        Assert.StartsWith(CloudLookupText.MoreThanOneUnderTheSid, signOut.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("under this name", signOut.Message, StringComparison.Ordinal);
    }

    [Theory]
    // what was found, disabled on-premises -> what is owed when nothing was written in the cloud
    [InlineData(CloudLookupKind.None, true, SecondSignOutState.NotNeeded)]
    [InlineData(CloudLookupKind.SeveralUnderTheSid, true, SecondSignOutState.OwedByHand)]
    [InlineData(CloudLookupKind.NotTouched, true, SecondSignOutState.NotKnown)]
    [InlineData(CloudLookupKind.NameOnlyNotIncluded, true, SecondSignOutState.NotKnown)]
    [InlineData(CloudLookupKind.PlanChanged, true, SecondSignOutState.NotKnown)]
    // Not disabled on-premises: the run failed, and is made again.
    [InlineData(CloudLookupKind.SeveralUnderTheSid, false, SecondSignOutState.NotNeeded)]
    [InlineData(CloudLookupKind.NotTouched, false, SecondSignOutState.NotNeeded)]
    public void ACloudAccountThatWasFoundAndNotWritten_IsNeverRecordedAsNothingOwed(
        CloudLookupKind found, bool disabledOnPremises, SecondSignOutState owed)
    {
        Assert.Equal(owed, CloudLookupText.OwedWithNothingWritten(found, disabledOnPremises));
    }

    [Fact]
    public async Task ACloudAccountTheSearchListsAndTheReadThenDoesNotFind_IsAStateThatCouldNotBeRead_NotNoCloudAccount()
    {
        _notFoundAt.Add(CloudId);
        _cloudEnabled = false;

        var signOut = await SignOutAsShown(Account);

        Assert.Equal(SecondSignOutOutcome.CloudStateUnreadable, signOut.Outcome);
        Assert.Contains(CloudLookupText.ListedAndThenNotFound, signOut.Message, StringComparison.Ordinal);
        Assert.Equal(["SEARCH by SID", $"GET /v1.0/users/{CloudId}"], _graphRequests);
    }

    [Fact]
    public async Task AnAccountWithNoSidToSearchBy_IsLookedForByNameOnly_AndNoCloudAccountIsSaidWithThatLimit()
    {
        _cloudExists = false;
        var withoutASid = Account with { ObjectSid = null };

        // The lookup the page shows: a disable reads the SID from the directory before it looks the cloud up, so a run
        // has one to search by - or, read without one, is refused before its lookup.
        var result = await Service().LookUpCloudAccountAsync(withoutASid);

        Assert.Equal(CloudLookupKind.None, result.Kind);
        Assert.Empty(_sidSearches);
        Assert.Equal(
            "No cloud account was found under the name alex.doe@example.test in the tenant the module's Graph credential is for "
            + "(Graph Delinea Secret ID 42); it was looked for by that name only. Nothing was done in the cloud. A cloud account this "
            + "person has under another name, or a deleted one, is not covered: check Entra ID.",
            result.Detail);
        Assert.DoesNotContain("no sign-out is owed", result.Detail, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AnAccountEntraHoldsNoCloudAccountFor_IsDisabledOnPremises_AndTheRunSaysThereIsNoneAndNothingIsOwed()
    {
        // Entra ID answers, definitely, that it holds no account under the name: a 404, which is an answer.
        _cloudExists = false;

        var result = await DisableAsShown(Account);

        // The on-premises steps ran, and nothing was written in the cloud.
        Assert.Contains(DisableSent, _directoryCalls);
        Assert.Contains(ResetSent, _directoryCalls);
        Assert.Equal(["GET user"], _graphCalls);

        // A success, on-premises only, that says so: no cloud account, no sessions to revoke, nothing owed - and how it
        // was looked for.
        Assert.True(result.Success);
        Assert.Null(result.Error);
        Assert.Equal(CloudLookupKind.None, result.Cloud);
        Assert.Equal(NoCloudAccountByName, result.CloudDetail);
        Assert.Equal(SecondSignOutState.NotNeeded, result.SecondSignOut);
        Assert.Equal(RevokeOutcome.NotAttempted, result.Revoke);
        Assert.Equal(new DisableStepResult("CloudAccount", "NONE", NoCloudAccountByName), Assert.Single(result.Steps, step => step.Step == "CloudAccount"));
        Assert.Equal("table-secondary", EmergencyDisableService.RowClassFor("NONE"));
        Assert.Equal("SKIPPED", Assert.Single(result.Steps, step => step.Step == "RevokeEntraSessions").Status);
        Assert.Equal("SKIPPED", Assert.Single(result.Steps, step => step.Step == "DisableEntra").Status);
        Assert.DoesNotContain(result.Steps, step => step.Step == "SecondSignOut");

        var row = Assert.Single(AuditRows(_h.Root));
        Assert.Equal("EmergencyDisable", Text(row, "action"));
        Assert.Equal("Success", Text(row, "result"));
        Assert.Equal("None", Text(row, "cloudAccount"));
        Assert.Equal("NotAttempted", Text(row, "revoke"));
        Assert.Equal("NotNeeded", Text(row, "secondSignOut"));

        var mails = Mails();
        Assert.Equal([Administrators, SecurityTeam], mails.Select(mail => mail.Recipients));
        Assert.All(mails, mail =>
        {
            // Not a plain SUCCESS: what was done, and that no cloud account was found.
            Assert.Null(mail.Success);
            Assert.Equal(new ModuleNoticeState("DISABLED ON-PREMISES - NO CLOUD ACCOUNT FOUND"), mail.State);
            Assert.Equal($"NONE - {NoCloudAccountByName}", mail.Details["CloudAccount"]);
            Assert.DoesNotContain("What to do", mail.Details.Keys);
        });

        // What was found is not proof that this person has no cloud account, and no surface says so.
        Assert.DoesNotContain("no sign-out is owed", NoCloudAccountByName, StringComparison.Ordinal);
        Assert.Contains("is not covered: check Entra ID.", NoCloudAccountByName, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AnAccountWithNoCloudAccount_WhoseOnPremisesDisableFails_IsAFailure()
    {
        _cloudExists = false;
        _directoryRefusesTheDisable = true;

        var result = await DisableAsShown(Account);

        Assert.False(result.Success);
        Assert.Equal("One or more steps failed. Review step details and escalate for manual follow-up.", result.Error);
        Assert.Equal("Failed", Text(Assert.Single(AuditRows(_h.Root)), "result"));
    }

    [Fact]
    public async Task ThePage_AfterTheDisableOfAnAccountNoCloudAccountWasFoundFor_SaysSoInAWarning_NotAGreenSuccess()
    {
        _cloudExists = false;
        var page = PageFor();

        RunWithChangeWhileSuspended(() => Call(page, "ExecuteDisable"), () => { });

        // Not green: none was found, which is not proof that there is none.
        Assert.Null(Field<(bool success, string message)?>(page, "operationResult"));
        Assert.Equal(
            $"Account {Account.DisplayName} has been disabled on-premises. {NoCloudAccountByName} Security team notified of the disable.",
            Field<string>(page, "cloudNotice"));
        Assert.Null(Field<string>(page, "secondSignOutNotice"));

        var html = await Drawn(page);
        Assert.Contains("Disabled on-premises. No cloud account was found.", html, StringComparison.Ordinal);
        Assert.DoesNotContain("Account disabled successfully.", html, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ACloudAccountThatNoLongerExists_IsSaidAsThat_NotAsUnreadableAndStillOwed()
    {
        _cloudExists = false;

        var signOut = await SignOutAsShown(Account);

        Assert.Equal(SecondSignOutOutcome.CloudAccountNotFound, signOut.Outcome);
        Assert.Equal($"{NoCloudAccountByName} Nothing was sent.", signOut.Message);
        Assert.Equal(["GET user"], _graphCalls);
        var row = Assert.Single(AuditRows(_h.Root));
        Assert.Equal("EmergencyDisable_SecondSignOut_Refused", Text(row, "action"));
        Assert.Equal("CloudAccountNotFound", Text(row, "outcome"));
    }

    [Fact]
    public async Task TheCloudAccountTheLookupBoundTheAccountTo_ThatEntraNoLongerHolds_IsSaidAsThat()
    {
        _cloudExists = false;
        var boundByTheResolver = Account with { EntraObjectId = CloudId };

        var signOut = await SignOutAsShown(boundByTheResolver);

        Assert.Equal(SecondSignOutOutcome.CloudAccountNotFound, signOut.Outcome);
        Assert.Equal(
            "No cloud account was found for alex.doe@example.test in the tenant the module's Graph credential is for (Graph Delinea "
            + "Secret ID 42): Entra ID does not hold the object the lookup bound it to. Nothing was done in the cloud. A cloud account "
            + "this person has under another name, or a deleted one, is not covered: check Entra ID. Nothing was sent.",
            signOut.Message);
        Assert.Equal($"GET /v1.0/users/{CloudId}", Assert.Single(_graphPaths));
    }

    [Theory]
    // A SID on both sides decides it, either way, whatever object id the resolver holds.
    [InlineData(AccountSid, null, AccountSid, CloudLookupKind.Bound, null)]
    [InlineData(AccountSid, null, "s-1-5-21-1000000000-1000000000-1000000000-1107", CloudLookupKind.Bound, null)]
    [InlineData(AccountSid, null, AnotherSid, CloudLookupKind.NotTouched, CloudLookupText.AnotherAccounts)]
    [InlineData(AccountSid, CloudId, AnotherSid, CloudLookupKind.NotTouched, CloudLookupText.AnotherAccounts)]
    [InlineData(AccountSid, CloudId, AccountSid, CloudLookupKind.Bound, null)]
    // No SID on both sides. The object the resolver bound the account to is its own - found by that object id, and
    // said so; another object is not.
    [InlineData(AccountSid, CloudId, null, CloudLookupKind.Bound, CloudLookupText.BoundByObjectId)]
    [InlineData(null, CloudId, null, CloudLookupKind.Bound, CloudLookupText.BoundByObjectId)]
    [InlineData(null, CloudId, AccountSid, CloudLookupKind.Bound, CloudLookupText.BoundByObjectId)]
    [InlineData(null, "00000000-0000-4000-8000-000000000001", null, CloudLookupKind.NotTouched, CloudLookupText.NotTheBoundObject)]
    // Bound to nothing, and no on-premises identifier on the synced cloud object: the tenant's account under the name,
    // reported synced from this account's distinguished name - which is no stable identifier, so it is not written.
    [InlineData(AccountSid, null, null, CloudLookupKind.SourceNotEstablished, null)]
    [InlineData(AccountSid, null, "", CloudLookupKind.SourceNotEstablished, null)]
    [InlineData(null, null, null, CloudLookupKind.SourceNotEstablished, null)]
    // An identifier that cannot be compared is not evidence either way: not written.
    [InlineData(null, null, AccountSid, CloudLookupKind.NotTouched, CloudLookupText.NotComparable)]
    [InlineData(AccountSid, null, "not-a-sid", CloudLookupKind.NotTouched, CloudLookupText.NotComparable)]
    public void WhatTheCloudObjectIsToTheAccount_FollowsFromTheSidsAndTheObjectTheResolverBound(
        string? accountSid, string? resolverObjectId, string? cloudSid, CloudLookupKind kind, string? said)
    {
        var account = Account with { ObjectSid = accountSid, EntraObjectId = resolverObjectId };

        // A synced object, reported synced from this account where the directory holds it.
        var read = new CloudAccount(CloudId, true, true, OnPremisesDistinguishedName: Account.DistinguishedName);
        var lookup = EmergencyDisableService.ClassifyCloudObject(account, read, cloudSid);

        Assert.Equal(kind, lookup.Kind);
        Assert.Equal(kind == CloudLookupKind.SourceNotEstablished ? CloudLookupText.SourceNotEstablished(read) : said, lookup.Detail);

        // Only an account the run may write is handed on, and it is the object that was read.
        Assert.Equal(kind is CloudLookupKind.Bound or CloudLookupKind.MatchedByName, lookup.Account is not null);
        if (lookup.Account is { } cloud)
            Assert.Equal(read, cloud);

        // The confirmation says how it was matched: a SID only where a SID matched it.
        if (kind == CloudLookupKind.Bound)
            Assert.Contains(said == CloudLookupText.BoundByObjectId ? CloudLookupText.BoundByObjectId : "found by this account's on-premises SID",
                CloudLookupText.Shown(lookup, NameOnlyMatchRule.Offered), StringComparison.Ordinal);
    }

    [Theory]
    // disabled on-premises, cloud still enabled, this run's revoke confirmed
    // A cloud account left enabled is owed a sign-out once it is disabled, synced or not: no sync closes one that is not.
    [InlineData(true, true, true, SecondSignOutState.Owed)]
    [InlineData(true, false, true, SecondSignOutState.NotNeeded)]
    [InlineData(false, false, true, SecondSignOutState.NotNeeded)]
    [InlineData(false, true, true, SecondSignOutState.NotNeeded)]
    // The run's own revoke not confirmed, for an account it left disabled somewhere: owed now, and again once the
    // cloud account that was left enabled is disabled.
    [InlineData(true, true, false, SecondSignOutState.OwedNowAndAfterSync)]
    [InlineData(true, false, false, SecondSignOutState.OwedNow)]
    [InlineData(false, false, false, SecondSignOutState.OwedNow)]
    // Disabled nowhere: the run failed, and nothing is owed for an account that is not disabled.
    [InlineData(false, true, false, SecondSignOutState.NotNeeded)]
    public void WhatIsOwedAfterADisable_FollowsFromWhereTheAccountIsDisabled_AndWhetherTheRunsOwnSignOutWasMade(
        bool disabledOnPremises, bool cloudStillEnabled, bool revokeConfirmed, SecondSignOutState expected)
    {
        Assert.Equal(expected, EmergencyDisableService.DecideSecondSignOut(disabledOnPremises, cloudStillEnabled, revokeConfirmed));
    }

    [Theory]
    [InlineData(HttpStatusCode.Forbidden)]
    [InlineData(HttpStatusCode.BadRequest)]
    public async Task ACloudAccountThatIsNotSynced_WhoseCloudDisableWasNotMade_IsLeftOwed_WithWhatToDo(HttpStatusCode answered)
    {
        // Not synced, so no sync will ever disable it; this run's own cloud disable is refused. (A 5xx is not a
        // refusal: its read back is not confirmed either way, ACloudDisableThatWasSentAndNotAnsweredWithARefusal_...)
        _synced = false;
        _cloudDisableStatus = answered;
        const string owed =
            "The cloud account is not synced from on-premises and is still ENABLED: no sync will disable it, and new sign-in may remain possible. "
            + "Disable it in Entra ID, or run the disable again. A sign-out is OWED once it is disabled: look the account up on the Emergency "
            + "Disable page and use Sign out again.";

        var result = await DisableAsShown(Account);

        Assert.False(result.Success);
        Assert.Equal("FAILED", Assert.Single(result.Steps, step => step.Step == "DisableEntra").Status);
        Assert.Equal(SecondSignOutState.Owed, result.SecondSignOut);
        Assert.False(result.CloudSynced);
        Assert.Equal(new DisableStepResult("SecondSignOut", "OWED", owed), result.Steps[^1]);

        // The owed row, the mail and the page's headline agree, and none of them speaks of a sync that will not come.
        var owedRow = Assert.Single(AuditRows(_h.Root), row => Text(row, "action") == "EmergencyDisable_SecondSignOutOwed");
        Assert.Equal($"Second sign-out owed for {Account.UserPrincipalName}. {owed} {MatchedAndIncluded}", Text(owedRow, "error"));
        Assert.Equal("Owed", Text(Assert.Single(AuditRows(_h.Root), row => Text(row, "action") == "EmergencyDisable"), "secondSignOut"));
        Assert.All(Mails(), mail =>
        {
            Assert.Equal(new ModuleNoticeState("FAILED - SECOND SIGN-OUT OWED", IsFailure: true), mail.State);
            Assert.Equal(owed, mail.Details["What to do"]);
        });
        Assert.Equal(
            $"Account {Account.DisplayName} is disabled on-premises. NOT COMPLETE in the cloud: {owed}",
            SecondSignOutText.Headline(Account.DisplayName, result.SecondSignOut, result.Revoke, result.CloudSynced));
        Assert.DoesNotContain("next directory sync", owed, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ACloudAccountThisRunDisablesItself_IsDisabledFirstAndSignedOutAfter_AndADisableThatFailsDoesNotHoldTheRevokeBack(
        bool disableRefused)
    {
        // Not synced: the run disables the cloud account itself. A sign-in between a revoke and a disable that
        // followed it would keep sessions nobody revoked, so the disable goes first.
        _synced = false;
        if (disableRefused)
            _cloudDisableStatus = HttpStatusCode.Forbidden;

        var result = await DisableAsShown(Account);

        Assert.Equal(
            [$"PATCH /v1.0/users/{CloudId}", $"POST /v1.0/users/{CloudId}/revokeSignInSessions"],
            _graphRequests.Where(request => !request.StartsWith("GET ", StringComparison.Ordinal) && request != "SEARCH by SID"));
        Assert.Equal(
            ["DisableEntra", "RevokeEntraSessions"],
            result.Steps.Select(step => step.Step).Where(step => step is "DisableEntra" or "RevokeEntraSessions"));
        Assert.Equal("OK", Assert.Single(result.Steps, step => step.Step == "RevokeEntraSessions").Status);
        Assert.Equal(disableRefused ? SecondSignOutState.Owed : SecondSignOutState.NotNeeded, result.SecondSignOut);
    }

    [Fact]
    public async Task ASyncedAccount_IsSignedOut_AndItsCloudDisableIsLeftToTheSync_InThatOrder()
    {
        var result = await DisableAsShown(Account);

        Assert.Equal(
            ["RevokeEntraSessions", "DisableEntra"],
            result.Steps.Select(step => step.Step).Where(step => step is "DisableEntra" or "RevokeEntraSessions"));
        Assert.DoesNotContain("PATCH user", _graphCalls);
    }

    [Fact]
    public async Task ThePage_AfterADisableWhoseCloudDisableWasNotMade_OffersSignOutAgain_AndSaysWhatIsOwed()
    {
        _synced = false;
        _cloudDisableStatus = HttpStatusCode.Forbidden;
        var page = PageFor();

        RunWithChangeWhileSuspended(() => Call(page, "ExecuteDisable"), () => { });

        Assert.True(PageSaysASignOutIsOwed(page));
        Assert.Contains(SecondSignOutText.NotSyncedLeftEnabled, Field<string>(page, "secondSignOutNotice"), StringComparison.Ordinal);
        Assert.Single(SignOutAgainButton.Matches(await Drawn(page)));
    }

    [Theory]
    [InlineData("refused", "This run's sign-out was NOT made, so the account's refresh tokens and session cookies are still valid")]
    [InlineData("not answered", "Whether this run's sign-out was made could not be confirmed, so the account's refresh tokens and session cookies may still be valid")]
    public async Task ASyncedDisableWhoseOwnRevokeIsNotMade_SaysItsTokensAndCookiesAreStillValid_AndToSignOutAgainNow(string revoke, string said)
    {
        var outcome = revoke == "refused" ? RevokeOutcome.Refused : RevokeOutcome.Undetermined;
        _revokeAnswers = revoke != "refused";
        _revokeConnectionDrops = revoke == "not answered";
        var service = Service();

        var result = await DisableAsShown(Account, with: service);

        Assert.False(result.Success);
        Assert.Equal(SecondSignOutState.OwedNowAndAfterSync, result.SecondSignOut);
        Assert.Equal(outcome, result.Revoke);
        var what = $"{said}: look the account up on the Emergency Disable page and use Sign out again NOW, not after the sync. "
            + $"{SecondSignOutText.Window} A further sign-out is OWED once the cloud shows the account disabled.";
        Assert.Equal(what, SecondSignOutText.For(result.SecondSignOut, result.Revoke));

        // The step row, the owed row and the owed mail all say it; the page's headline too.
        Assert.Equal(new DisableStepResult("SecondSignOut", "OWED", what), result.Steps[^1]);
        var owedRow = Assert.Single(AuditRows(_h.Root), row => Text(row, "action") == "EmergencyDisable_SecondSignOutOwed");
        Assert.Equal($"Sign-out owed for {Account.UserPrincipalName}. {what}", Text(owedRow, "error"));
        Assert.Equal("OwedNowAndAfterSync", Text(owedRow, "secondSignOut"));
        Assert.Equal(outcome.ToString(), Text(owedRow, "revoke"));
        var mails = Mails();
        Assert.Equal([Administrators, SecurityTeam], mails.Select(mail => mail.Recipients));
        foreach (var mail in mails)
        {
            Assert.Equal("EmergencyDisable", mail.Action);
            Assert.Null(mail.Success);
            Assert.Equal(revoke == "refused"
                ? new ModuleNoticeState("NOT SIGNED OUT - SIGN OUT AGAIN NOW", IsFailure: true)
                : new ModuleNoticeState("SIGN-OUT NOT CONFIRMED - SIGN OUT AGAIN NOW"), mail.State);
            Assert.Equal(what, mail.Details["What to do"]);
        }
        // The headline says "NOT signed out" only when that is known: a revoke that was not answered is not confirmed.
        Assert.Equal(
            revoke == "refused"
                ? $"Account {Account.DisplayName} is disabled on-premises, and it is NOT signed out: {what}"
                : $"Account {Account.DisplayName} is disabled on-premises, and whether it was signed out is NOT confirmed: {what}",
            SecondSignOutText.Headline(Account.DisplayName, result.SecondSignOut, result.Revoke));

        // And Sign out again, used now as the texts say, is not refused until the sync: it revokes at once.
        _revokeAnswers = true;
        _revokeConnectionDrops = false;
        _graphCalls.Clear();

        var signOut = await SignOutAsShown(Account, with: service);

        Assert.Equal(SecondSignOutOutcome.SignedOutNowStillOwed, signOut.Outcome);
        Assert.Equal(["GET user", "POST revokeSignInSessions"], _graphCalls);
    }

    [Fact]
    public async Task ACloudOnlyDisableWhoseOwnRevokeIsNotMade_OwesASignOutNow_AndSpeaksOfNoSync()
    {
        _synced = false;
        _revokeAnswers = false;

        var result = await DisableAsShown(Account);

        Assert.False(result.Success);
        Assert.Equal(SecondSignOutState.OwedNow, result.SecondSignOut);
        var what = SecondSignOutText.For(result.SecondSignOut, result.Revoke);
        Assert.Equal(
            "This run's sign-out was NOT made, so the account's refresh tokens and session cookies are still valid: look the account up on the Emergency Disable page and use Sign out again NOW.",
            what);
        Assert.DoesNotContain("sync", what, StringComparison.Ordinal);
        Assert.Equal(new DisableStepResult("SecondSignOut", "OWED", what), result.Steps[^1]);
    }

    // ---- Sign out again, by the state the account is in --------------------------------------------------

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task DisabledOnPremisesWithTheCloudStillEnabled_SessionsAreRevokedNow_AndTheRunIsNeverDone(bool synced)
    {
        _synced = synced;
        _enabledOnPremises = false;

        var result = await SignOutAsShown(Account);

        Assert.Equal(SecondSignOutOutcome.SignedOutNowStillOwed, result.Outcome);
        Assert.False(result.Done);
        Assert.True(result.SessionsRevoked);
        // The cloud account that is not synced carries no on-premises identifier, and the run says it matched it by name.
        var matched = synced ? "" : $" {MatchedAndIncluded}";
        Assert.Equal(SecondSignOutText.SignedOutNowStillOwed(Account.UserPrincipalName, synced) + matched, result.Message);
        Assert.Contains(
            "Its sign-in sessions were revoked now: its refresh tokens and session cookies are invalidated; access already issued can remain usable until it expires.",
            result.Message, StringComparison.Ordinal);
        Assert.Contains("STILL OWED", result.Message, StringComparison.Ordinal);
        Assert.Equal(synced, result.Message.Contains("until the next directory sync", StringComparison.Ordinal));
        Assert.DoesNotContain("is done", result.Message, StringComparison.Ordinal);

        // The on-premises state is read from the validated account, at the time of the run; then the revoke goes to the bound object.
        Assert.Equal(["GET user", "POST revokeSignInSessions"], _graphCalls);
        Assert.Equal($"POST /v1.0/users/{CloudId}/revokeSignInSessions", _graphPaths[^1]);
        Assert.Contains($"Get-ADUser|{Account.ObjectGuid}", _directoryCalls);

        // A revoke that was made, filed under its own action; and what is still owed, in a row of its own.
        var rows = AuditRows(_h.Root);
        Assert.Equal(["EmergencyDisable_SignOutNow", "EmergencyDisable_SecondSignOutOwed"], rows.Select(row => Text(row, "action")));
        Assert.Equal("Success", Text(rows[0], "result"));
        Assert.Equal("SignedOutNowStillOwed", Text(rows[0], "outcome"));
        Assert.Equal("Owed", Text(rows[0], "secondSignOut"));
        Assert.Equal("Failed", Text(rows[1], "result"));
        Assert.Equal(result.Message, Text(rows[1], "error"));

        // The notice is not a success's: its stated outcome is that the account was signed out now and more is owed.
        var mails = Mails();
        Assert.Equal([Administrators, SecurityTeam], mails.Select(mail => mail.Recipients));
        foreach (var mail in mails)
        {
            Assert.Equal("EmergencyDisable_SignOutNow", mail.Action);
            Assert.Null(mail.Success);
            Assert.Equal(new ModuleNoticeState("SIGNED OUT NOW - A FURTHER SIGN-OUT IS STILL OWED"), mail.State);
            Assert.Equal("STILL OWED", mail.Details["Second sign-out"]);
            Assert.Equal("Enabled", mail.Details["Cloud account"]);
            Assert.Equal(result.Message, mail.Error);
        }
    }

    [Fact]
    public async Task EnabledOnPremisesAndInTheCloud_IsRefused_TheControlIsNoGeneralSignOut()
    {
        var result = await SignOutAsShown(Account);

        Assert.Equal(SecondSignOutOutcome.AccountNotDisabled, result.Outcome);
        Assert.False(result.SessionsRevoked);
        Assert.Equal(
            $"{Account.UserPrincipalName} is not disabled: it is enabled on-premises and in the cloud. Nothing was sent. Sign out again signs out an account that has been disabled; disable it first.",
            result.Message);
        Assert.Equal(["GET user"], _graphCalls);

        var row = Assert.Single(AuditRows(_h.Root));
        Assert.Equal("EmergencyDisable_SecondSignOut_Refused", Text(row, "action"));
        Assert.Equal("Failed", Text(row, "result"));
        Assert.Equal(result.Message, Text(row, "error"));
        Assert.Equal("ReadADState", Text(row, "refusedAt"));
        Assert.Equal("AccountNotDisabled", Text(row, "outcome"));
        Assert.False(row.GetProperty("mutationAttempted").GetBoolean());
        Assert.Empty(Mails());
    }

    [Fact]
    public async Task ACloudOnlyAccountThatIsEnabled_IsRefused_AndNoSyncIsSpokenOf()
    {
        // No on-premises half: the resolver bound it by its object id, and Entra ID reports no on-premises identifier.
        _synced = false;
        _cloudSid = null;
        var cloudOnly = Account with { DistinguishedName = null, ObjectGuid = null, ObjectSid = null, EntraObjectId = CloudId };

        var result = await SignOutAsShown(cloudOnly);

        // Not "disable it first": this module cannot disable it. It says what is true and where it can be disabled.
        Assert.Equal(SecondSignOutOutcome.AccountNotDisabled, result.Outcome);
        Assert.Equal(
            $"{Account.UserPrincipalName} is not disabled: its cloud account is enabled, and it has no on-premises account. Nothing was sent. "
            + "Emergency Disable cannot disable an account that exists only in the cloud: disable it in Entra ID, then use Sign out again to revoke its sessions.",
            result.Message);
        Assert.DoesNotContain("disable it first", result.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("sync", result.Message, StringComparison.Ordinal);
        Assert.Equal(["GET user"], _graphCalls);
        Assert.Empty(_directoryCalls);
        Assert.Equal("AccountNotDisabled", Text(Assert.Single(AuditRows(_h.Root)), "outcome"));
    }

    [Fact]
    public async Task TheDisableOfAnAccountThatExistsOnlyInTheCloud_IsRefused_AndSaysWhereItCanBeDisabled()
    {
        _synced = false;
        _cloudSid = null;
        var cloudOnly = Account with { DistinguishedName = null, ObjectGuid = null, ObjectSid = null, EntraObjectId = CloudId };

        var result = await DisableAsShown(cloudOnly);

        Assert.False(result.Success);
        Assert.Equal(
            "Failed to read AD pre-state: This account has no on-premises directory object. Emergency Disable cannot disable an account that "
            + "exists only in the cloud: disable it in Entra ID.",
            result.Error);
        Assert.Empty(_directoryCalls);
        Assert.Empty(_graphRequests);
        var row = Assert.Single(AuditRows(_h.Root));
        Assert.Equal("EmergencyDisable_Refused", Text(row, "action"));
        Assert.Equal("ReadADPreState", Text(row, "refusedAt"));
    }

    [Theory]
    [InlineData("the directory does not answer", "ReadADState")]
    [InlineData("the module's directory secret is missing", "GetADCredentials")]
    public async Task AnOnPremisesStateThatCannotBeRead_IsNotTakenForDisabled_NothingIsSent(string cannot, string refusedAt)
    {
        if (cannot == "the directory does not answer")
            _directoryCannotBeRead = true;
        else
            _h.Network.Secrets.Remove(7);

        var result = await SignOutAsShown(Account);

        Assert.Equal(SecondSignOutOutcome.OnPremisesStateUnreadable, result.Outcome);
        Assert.StartsWith(
            $"The cloud still shows {Account.UserPrincipalName} enabled, and its on-premises state could not be read: ", result.Message, StringComparison.Ordinal);
        Assert.EndsWith("Nothing was sent, so no session was ended by this run; the sign-out is still owed.", result.Message, StringComparison.Ordinal);
        Assert.Equal(["GET user"], _graphCalls);

        var row = Assert.Single(AuditRows(_h.Root));
        Assert.Equal("EmergencyDisable_SecondSignOut_Refused", Text(row, "action"));
        Assert.Equal(refusedAt, Text(row, "refusedAt"));
        Assert.Equal("OnPremisesStateUnreadable", Text(row, "outcome"));
        Assert.Empty(Mails());
    }

    [Fact]
    public async Task ACloudStateThatCannotBeRead_IsNotTakenForDisabled_NothingIsRevoked_AndTheSignOutStaysOwed()
    {
        _cloudEnabled = null;

        var result = await SignOutAsShown(Account);

        Assert.Equal(SecondSignOutOutcome.CloudStateUnreadable, result.Outcome);
        Assert.False(result.Done);
        Assert.StartsWith($"The cloud state of {Account.UserPrincipalName} could not be read: ", result.Message, StringComparison.Ordinal);
        Assert.EndsWith("Nothing was sent, so no session was ended by this run; the sign-out is still owed.", result.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("revoked again", result.Message, StringComparison.Ordinal);
        Assert.Equal(["GET user"], _graphCalls);

        var row = Assert.Single(AuditRows(_h.Root));
        Assert.Equal("EmergencyDisable_SecondSignOut_Refused", Text(row, "action"));
        Assert.Equal("Failed", Text(row, "result"));
        Assert.Equal(result.Message, Text(row, "error"));
        Assert.Equal("ReadEntraState", Text(row, "refusedAt"));
        Assert.Equal("CloudStateUnreadable", Text(row, "outcome"));
        Assert.Equal("NotDone", Text(row, "secondSignOut"));
        Assert.False(row.GetProperty("mutationAttempted").GetBoolean());
        Assert.Empty(Mails());
    }

    [Fact]
    public async Task OnceTheCloudShowsTheAccountDisabled_SessionsAreRevokedAgain_AuditedAndMailed()
    {
        _cloudEnabled = false;

        var result = await SignOutAsShown(Account);

        Assert.True(result.Done);
        Assert.Equal(
            $"The cloud shows {Account.UserPrincipalName} disabled and its sign-in sessions were revoked: its refresh tokens and session cookies "
            + "are invalidated; access already issued can remain usable until it expires. The sign-out is done.",
            result.Message);
        Assert.Equal(SecurityNotificationOutcome.Sent, result.Notification);
        // The read, the revoke, and the read that the account is still disabled before the sign-out is said done.
        Assert.Equal(["GET user", "POST revokeSignInSessions", "GET user"], _graphCalls);

        // "Done" is not the cloud's word alone: the on-premises account was read too, by its GUID, and is disabled - before
        // the revoke and again after it.
        Assert.Equal([$"Get-ADUser|{Account.ObjectGuid}", $"Get-ADUser|{Account.ObjectGuid}"], _directoryCalls.Where(call => call.StartsWith("Get-ADUser|", StringComparison.Ordinal)));

        var row = Assert.Single(AuditRows(_h.Root));
        Assert.Equal("EmergencyDisable_SecondSignOut", Text(row, "action"));
        Assert.Equal("Success", Text(row, "result"));
        Assert.Equal(Account.UserPrincipalName, Text(row, "target"));
        Assert.Equal("Done", Text(row, "secondSignOut"));
        Assert.False(row.TryGetProperty("refusedAt", out _));

        var mails = Mails();
        Assert.Equal([Administrators, SecurityTeam], mails.Select(mail => mail.Recipients));
        foreach (var mail in mails)
        {
            Assert.Equal("EmergencyDisable_SecondSignOut", mail.Action);
            Assert.True(mail.Success);
            Assert.Null(mail.State);
            Assert.Equal("DONE", mail.Details["Second sign-out"]);
            Assert.Equal("Disabled", mail.Details["On-premises account"]);
        }
    }

    // ---- once it has written, a disable cannot end without its closing row, its owed decision and its notice ----

    [Theory]
    // where the run is stopped by an error no step caught -> what is owed, decided on the cautious reading
    [InlineData("ResetPassword", SecondSignOutState.OwedNowAndAfterSync)]
    [InlineData("LockdownMove", SecondSignOutState.OwedNowAndAfterSync)]
    [InlineData("CloudStateBeforeTheRevoke", SecondSignOutState.OwedNowAndAfterSync)]
    [InlineData("RevokeEntraSessions", SecondSignOutState.OwedNowAndAfterSync)]
    [InlineData("DisableEntra", SecondSignOutState.Owed)]
    public async Task ADisableStoppedByAnErrorAmongItsWrites_StillFilesWhatItDid_ItsOwedDecision_AndItsNotice(
        string stoppedBefore, SecondSignOutState owed)
    {
        _stopBefore = stoppedBefore;

        var result = await DisableAsShown(Account);

        // The account is disabled - that write was made - and the run says where it stopped and that it is not done.
        Assert.Contains(DisableSent, _directoryCalls);
        Assert.False(result.Success);
        Assert.Equal(EmergencyDisableService.StoppedAmongItsWrites($"Stopped before {stoppedBefore}."), result.Error);
        Assert.Equal("OK", Assert.Single(result.Steps, step => step.Step == "DisableAD").Status);
        var stopped = Assert.Single(result.Steps, step => step.Step == "UnexpectedError");
        Assert.Equal("FAILED", stopped.Status);
        Assert.Contains($"Stopped before {stoppedBefore}.", stopped.Detail, StringComparison.Ordinal);

        // Its closing row, the owed decision with its row, and the notice are all there.
        var rows = AuditRows(_h.Root);
        var closing = Assert.Single(rows, row => Text(row, "action") == "EmergencyDisable");
        Assert.Equal("Failed", Text(closing, "result"));
        Assert.Equal(result.Error, Text(closing, "error"));
        Assert.Equal(owed, result.SecondSignOut);
        Assert.Equal(owed.ToString(), Text(closing, "secondSignOut"));
        Assert.Single(rows, row => Text(row, "action") == "EmergencyDisable_SecondSignOutOwed");
        Assert.Equal("OWED", Assert.Single(result.Steps, step => step.Step == "SecondSignOut").Status);
        var mails = Mails();
        Assert.Equal([Administrators, SecurityTeam], mails.Select(mail => mail.Recipients));
        Assert.All(mails, mail =>
        {
            Assert.StartsWith("FAILED - The run stopped on an error it did not expect", mail.Details["UnexpectedError"], StringComparison.Ordinal);
            Assert.Contains("What to do", mail.Details.Keys);
        });
        Assert.Equal(SecurityNotificationOutcome.Sent, result.Notification);
    }

    [Fact]
    public async Task AnAnswerThatIsNotAnAccount_ToTheReadBeforeTheRevoke_IsAReadThatFailed_AndTheRunGoesOn()
    {
        // The second read of the run - after the on-premises disable, before the revoke - is answered 200 with a list.
        _notAnAccountFromRead = 2;

        var result = await DisableAsShown(Account);

        // Not an error that ends the run after its writes: a read that could not be made, which leaves the sign-out owed.
        Assert.True(result.Success);
        Assert.Equal(SecondSignOutState.Owed, result.SecondSignOut);
        Assert.Equal("POST revokeSignInSessions", _graphCalls[^1]);
        Assert.Single(AuditRows(_h.Root), row => Text(row, "action") == "EmergencyDisable");
        Assert.NotEmpty(Mails());
    }

    [Fact]
    public async Task AnAnswerThatIsNotAnAccount_ToTheFirstRead_IsACloudStateThatCouldNotBeRead()
    {
        _notAnAccountFromRead = 1;

        var result = await DisableAsShown(Account);

        AssertIncompleteBecauseTheCloudCouldNotBeRead(result, "Graph API answered the read of the account with something that is not an account.");
    }

    [Fact]
    public async Task ADisableWhoseDirectoryCredentialFetchThrows_IsARecordedRefusal_AndNothingIsWritten()
    {
        _directoryCredentialFetchThrows = true;

        var result = await DisableAsShown(Account);

        Assert.False(result.Success);
        Assert.Equal("AD credentials unavailable from Delinea. Configure EmergencyDisable module's DelineaSecretId.", result.Error);
        Assert.Equal(new DisableStepResult("GetADCredentials", "FAILED", result.Error), result.Steps[^1]);
        Assert.Empty(_directoryCalls);
        var row = Assert.Single(AuditRows(_h.Root));
        Assert.Equal("EmergencyDisable_Refused", Text(row, "action"));
        Assert.Equal("GetADCredentials", Text(row, "refusedAt"));
    }

    // ---- a disable is on record before its first write ----------------------------------------------------

    [Fact]
    public async Task ADisableIsOnRecordBeforeItsFirstWrite_AndItsClosingRowCarriesTheSameOperation()
    {
        ConfigureTheLockdownOu();

        var result = await DisableAsShown(Account, lockdown: true);

        // Not yet when the run located the controller and read the account's state, and already when it opened the
        // session of its first write.
        Assert.False(_begunAtEachDirectorySession[0]);
        Assert.False(_begunAtEachDirectorySession[1]);
        Assert.True(_begunAtEachDirectorySession.Count >= 5, "the locator, the read, the disable, the reset and the move each open a session");
        Assert.All(_begunAtEachDirectorySession.Skip(2), onRecord => Assert.True(onRecord));
        Assert.Contains(DisableSent, _directoryCalls);

        // One row, saying who, for which account, under which ticket, and what was about to be done.
        var rows = SubmittedValueHarness.AuditRows(_h.Root);
        var begun = Assert.Single(rows, row => Text(row, "action") == "EmergencyDisable_Begun");
        Assert.Equal("Success", Text(begun, "result"));
        Assert.Equal(Account.UserPrincipalName, Text(begun, "target"));
        Assert.Equal(Ticket, Text(begun, "ticket"));
        Assert.Equal(
            "Disable the on-premises account and reset its password, move it to the lockdown OU; revoke the sign-in sessions of its cloud account",
            Text(begun, "aboutTo"));
        Assert.Equal("Bound", Text(begun, "cloudAccount"));

        // And which cloud object, in which tenant, is to be written, and how: a run cut off among its writes is
        // reconciled against these, in the row and in the snapshot alike.
        Assert.Equal(CloudId, Text(begun, "cloudObjectId"));
        Assert.Equal(Account.UserPrincipalName, Text(begun, "cloudUserPrincipalName"));
        Assert.False(string.IsNullOrEmpty(Text(begun, "cloudTenant")));
        Assert.Equal("revoke", Text(begun, "cloudWrites"));
        var onDisk = JsonDocument.Parse(File.ReadAllText(
            Path.Combine(_h.Root, "ExchangeAdminWeb", "snapshots", $"{result.Snapshot!.OperationId}.json"))).RootElement;
        Assert.Equal(CloudId, onDisk.GetProperty("cloudObjectId").GetString());
        Assert.Equal(Text(begun, "cloudTenant"), onDisk.GetProperty("cloudTenant").GetString());
        Assert.Equal("revoke", onDisk.GetProperty("cloudWrites").GetString());
        Assert.Equal("disable, revoke", EmergencyDisableService.CloudWritesFor(new CloudAccount(CloudId, true, IsSynced: false)));

        // The closing row carries the same operation, so a begun row with no closing one is a run that was cut off.
        var closing = Assert.Single(rows, row => Text(row, "action") == "EmergencyDisable");
        Assert.Equal(result.Snapshot!.OperationId, Text(begun, "operationId"));
        Assert.Equal(result.Snapshot.OperationId, Text(closing, "operationId"));
        Assert.Equal(["EmergencyDisable_Begun", "EmergencyDisable"], rows.Select(row => Text(row, "action")).Where(action => action is "EmergencyDisable_Begun" or "EmergencyDisable"));
    }

    [Fact]
    public async Task ARefusedDisable_WritesNothing_AndLeavesNoRowThatItWasBegun()
    {
        _protection = ProtectedPrincipalResult.Protected("listed as a protected user", "user:alex");

        var result = await DisableAsShown(Account);

        Assert.Equal(["EmergencyDisable_Refused"], SubmittedValueHarness.AuditRows(_h.Root).Select(row => Text(row, "action")));

        // Nothing was sent to Graph: the result does not say a revoke was made.
        Assert.Equal(RevokeOutcome.NotAttempted, result.Revoke);
    }

    // ---- a check or a fetch that throws in the disable is a refusal with its row, not an error with none ----

    [Fact]
    public async Task ADisableWhoseProtectionCheckThrows_IsARecordedRefusal_AndNothingIsWritten()
    {
        _protectionThrows = new InvalidOperationException("The protection store is locked.");

        var result = await DisableAsShown(Account);

        // Fail closed, and on record: the same refusal as a check that answered "could not be checked".
        Assert.False(result.Success);
        Assert.Equal("Protected principal check failed: The protection store is locked.", result.Error);
        Assert.Equal(new DisableStepResult("ProtectedPrincipalCheck", "BLOCKED", result.Error), result.Steps[^1]);
        Assert.Empty(_directoryCalls);
        Assert.Empty(_graphRequests);

        var row = Assert.Single(AuditRows(_h.Root));
        Assert.Equal("EmergencyDisable_Refused", Text(row, "action"));
        Assert.Equal("Failed", Text(row, "result"));
        Assert.Equal(result.Error, Text(row, "error"));
        Assert.Equal("ProtectedPrincipalCheck", Text(row, "refusedAt"));
        Assert.False(row.GetProperty("mutationAttempted").GetBoolean());
        Assert.Empty(Mails());
    }

    [Fact]
    public async Task ADisableWhoseGraphClientFetchThrows_DisablesOnPremises_SendsNothingToGraph_AndSaysWhereTheCredentialIsSet()
    {
        _graphClientFetchThrows = new InvalidOperationException("No HTTP client could be built.");

        var result = await DisableAsShown(Account);

        // The credential could not be had: the cloud cannot be read, by the same rule as any state that cannot be.
        const string unavailable = "Graph API credentials unavailable from Delinea. Configure EmergencyDisable module's GraphDelineaSecretId.";
        Assert.Equal(
            new DisableStepResult("GetGraphCredentials", "FAILED",
                "Graph API credentials unavailable from Delinea. Configure EmergencyDisable module's GraphDelineaSecretId. "
                + "Without it the cloud account cannot be read: the on-premises steps run and nothing is written in the cloud."),
            Assert.Single(result.Steps, step => step.Step == "GetGraphCredentials"));
        Assert.Empty(_graphRequests);
        AssertIncompleteBecauseTheCloudCouldNotBeRead(result, unavailable);
    }

    [Fact]
    public async Task SignOutAgain_WhoseGraphClientFetchThrows_IsARecordedRefusal_AsItWas()
    {
        _graphClientFetchThrows = new InvalidOperationException("No HTTP client could be built.");

        var result = await SignOutAsShown(Account);

        Assert.Equal(SecondSignOutOutcome.Refused, result.Outcome);
        var row = Assert.Single(AuditRows(_h.Root));
        Assert.Equal("EmergencyDisable_SecondSignOut_Refused", Text(row, "action"));
        Assert.Equal("GetGraphCredentials", Text(row, "refusedAt"));
    }

    // ---- a row that cannot be written does not stop what follows it, and nothing is said of a notice before it is sent

    [Fact]
    public async Task SignOutAgain_WhoseOwedRowCannotBeWritten_StillSendsItsNotice_AndSaysWhatBecameOfIt()
    {
        _enabledOnPremises = false;
        _owedRowCannotBeWritten = true;

        var result = await SignOutAsShown(Account);

        // The answer stands, the notice was sent after the row failed, and its outcome is what its dispatch came to -
        // not a "failed" set before any notice was attempted.
        Assert.Equal(SecondSignOutOutcome.SignedOutNowStillOwed, result.Outcome);
        Assert.Equal(SecurityNotificationOutcome.Sent, result.Notification);
        Assert.Equal([Administrators, SecurityTeam], Mails().Select(mail => mail.Recipients));
        Assert.Equal(["EmergencyDisable_SignOutNow"], AuditRows(_h.Root).Select(row => Text(row, "action")));
    }

    [Fact]
    public async Task ADisableWhoseOwedRowCannotBeWritten_StillReturnsItsResult_AndSendsItsNotice()
    {
        _owedRowCannotBeWritten = true;

        var result = await DisableAsShown(Account);

        Assert.True(result.Success);
        Assert.Equal(SecondSignOutState.Owed, result.SecondSignOut);
        Assert.Equal(SecurityNotificationOutcome.Sent, result.Notification);
        Assert.Equal([Administrators, SecurityTeam], Mails().Select(mail => mail.Recipients));

        // The disable's own row is there, and says what is owed in its extra.
        var row = Assert.Single(AuditRows(_h.Root));
        Assert.Equal("EmergencyDisable", Text(row, "action"));
        Assert.Equal("Owed", Text(row, "secondSignOut"));
    }

    [Fact]
    public async Task SignOutAgain_WhoseOwnRowCannotBeWritten_KeepsWhatTheRevokeAnswered_SendsItsNotice_AndSaysTheRowIsMissing()
    {
        // The revoke is answered 2xx, and the run's own audit row then cannot be written.
        _cloudEnabled = false;
        _rowsThatCannotBeWritten.Add("signOut");

        var result = await SignOutAsShown(Account);

        // Not "undetermined": the revoke was made, and the run says so, with what is missing.
        Assert.Equal(SecondSignOutOutcome.Done, result.Outcome);
        Assert.EndsWith("The audit row of this run could NOT be written: record it by hand.", result.Message, StringComparison.Ordinal);

        // The notice does not depend on the row: it went, and the result says so.
        Assert.Equal(SecurityNotificationOutcome.Sent, result.Notification);
        Assert.Equal([Administrators, SecurityTeam], Mails().Select(mail => mail.Recipients));
    }

    [Fact]
    public async Task SignOutAgain_WhoseOwnRowTheWriterDropped_KeepsWhatTheRevokeAnswered_AndSaysTheRowIsMissing_OnThePageAndInTheMail()
    {
        // A disable writes its rows; then, while Sign out again writes its own, the audit log is held open by another
        // process: the real writer cannot append, and says so - it does not throw.
        await DisableAsShown(Account);
        _email.ClearReceivedCalls();
        _cloudEnabled = false;
        _enabledOnPremises = false;
        _closingRowFileIsHeld = true;
        _rowsThatCannotBeWritten.Add("signOutFileHeld");

        var result = await SignOutAsShown(Account);

        Assert.Equal(SecondSignOutOutcome.Done, result.Outcome);
        Assert.EndsWith(EmergencyDisableService.SignOutRowNotWritten, result.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(AuditRows(_h.Root), row => Text(row, "action") == "EmergencyDisable_SecondSignOut");
        Assert.All(Mails(), mail => Assert.Equal($"FAILED - {EmergencyDisableService.SignOutRowNotWritten}", mail.Details["AuditRow"]));
        Assert.NotEmpty(Mails());
    }

    [Fact]
    public void ThePage_SaysWhetherTheNoticeWent_ForASignOutWhoseOwnRowCouldNotBeWritten()
    {
        _cloudEnabled = false;
        _rowsThatCannotBeWritten.Add("signOut");
        var page = PageFor();

        SignOutAgainOn(page);

        var banner = Field<(bool success, string message)?>(page, "operationResult")!.Value;
        Assert.True(banner.success);
        Assert.Contains("could NOT be written", banner.message, StringComparison.Ordinal);
        Assert.EndsWith("Security team notified of this sign-out.", banner.message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ADisableWhoseClosingRowCannotBeWritten_StillWritesTheOwedRow_SendsItsNotice_AndSaysTheRowIsMissing()
    {
        // The real writer, refused at its file: it says the row was not written, and throws nothing.
        _closingRowFileIsHeld = true;

        var result = await DisableAsShown(Account);

        Assert.Equal(SecondSignOutState.Owed, result.SecondSignOut);
        var missing = Assert.Single(result.Steps, step => step.Step == "AuditRow");
        Assert.Equal(new DisableStepResult("AuditRow", "FAILED", EmergencyDisableService.ClosingRowNotWritten), missing);
        Assert.All(Mails(), mail => Assert.Equal($"FAILED - {EmergencyDisableService.ClosingRowNotWritten}", mail.Details["AuditRow"]));
        Assert.DoesNotContain(AuditRows(_h.Root), row => Text(row, "action") == "EmergencyDisable");
        Assert.Equal(["EmergencyDisable_SecondSignOutOwed"], AuditRows(_h.Root).Select(row => Text(row, "action")));
        Assert.Equal([Administrators, SecurityTeam], Mails().Select(mail => mail.Recipients));
        Assert.Equal(SecurityNotificationOutcome.Sent, result.Notification);
    }

    [Fact]
    public async Task ADisableWhoseGapRowCannotBeWritten_StillReturnsItsResult()
    {
        _mailDispatch = new NotificationDispatch(1, 0, "smtp refused");
        _rowsThatCannotBeWritten.Add("gap");

        var result = await DisableAsShown(Account);

        Assert.True(result.Success);
        Assert.Equal(SecurityNotificationOutcome.Failed, result.Notification);
        Assert.DoesNotContain(AuditRows(_h.Root), row => (Text(row, "action") ?? "").EndsWith("_NotificationGap", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(0, "ADMINISTRATORS NOT NOTIFIED of the disable and the sign-out it leaves owed: sending failed.", "Failed")]
    [InlineData(1, "ADMINISTRATORS ONLY PARTIALLY NOTIFIED of the disable and the sign-out it leaves owed: some addresses did not receive it.", "PartiallySent")]
    public async Task TheAdministratorsCopyThatDidNotGo_LeavesAGapRowOfItsOwn_AsTheSecurityTeamsDoes(int delivered, string said, string recorded)
    {
        // The security team's copy goes; the administrators' does not, or not to every address: two administrators,
        // one mail each, and the first `delivered` of them receive it.
        const string secondAdministrator = "admins-2@example.test";
        _email.AdminRecipients.Returns([Administrators, secondAdministrator]);
        _dispatchByAddress[Administrators] = delivered >= 1 ? new NotificationDispatch(1, 1, null) : new NotificationDispatch(1, 0, "smtp refused");
        _dispatchByAddress[secondAdministrator] = new NotificationDispatch(1, 0, "smtp refused");

        var result = await DisableAsShown(Account);

        Assert.Equal(SecurityNotificationOutcome.Sent, result.Notification);
        var gap = Assert.Single(AuditRows(_h.Root), row => Text(row, "action") == "EmergencyDisable_NotificationGap");
        Assert.Equal("Failed", Text(gap, "result"));
        Assert.Equal(said, Text(gap, "error"));
        Assert.Equal("administrators", Text(gap, "recipients"));
        Assert.Equal(recorded, Text(gap, "notification"));
    }

    [Fact]
    public async Task NoAdministratorConfigured_IsAGapOfItsOwn_WhenTheSecurityTeamIsConfiguredAndSent()
    {
        _email.AdminRecipients.Returns(Array.Empty<string>());

        var result = await DisableAsShown(Account);

        Assert.Equal(SecurityNotificationOutcome.Sent, result.Notification);
        var gap = Assert.Single(AuditRows(_h.Root), row => Text(row, "action") == "EmergencyDisable_NotificationGap");
        Assert.Equal("administrators", Text(gap, "recipients"));
        Assert.Equal("NotConfigured", Text(gap, "notification"));
    }

    // ---- the cloud showing the account disabled is not the whole answer: the on-premises account is read -----

    [Theory]
    [InlineData(true, "the next directory sync will re-enable it in the cloud")]
    [InlineData(false, "it can still sign in on-premises (its cloud account is not synced from it, so the cloud stays disabled)")]
    public async Task TheCloudShowsTheAccountDisabled_AndItIsEnabledOnPremises_ItIsSignedOut_AndTheRunIsAWarning_NeverDone(
        bool synced, string means)
    {
        // Re-enabled on-premises since the disable - or never disabled there: the cloud's state is the last sync's word.
        _synced = synced;
        _cloudEnabled = false;
        _enabledOnPremises = true;
        var upn = Account.UserPrincipalName;
        var matched = synced ? "" : $" {CloudLookupText.MatchedByName(upn)}";

        var check = await Service().CheckSignOutAgainAsync(Account, Ticket, Operator, "10.0.0.1", Permission());

        Assert.Equal(SecondSignOutOutcome.AwaitingConfirmation, check.Outcome);
        Assert.Equal(
            $"The cloud shows {upn} disabled, but the account is ENABLED on-premises: {means}. Confirm to revoke its sign-in sessions now: "
            + $"{SecondSignOutText.WhatARevokeDoes}. That does not complete the sign-out - disable the account again, then sign it out again.{matched}",
            check.Message);
        Assert.DoesNotContain("POST revokeSignInSessions", _graphCalls);

        var result = await SignOutAsShown(Account);

        // The sessions are revoked - the cloud is disabled - and the run is not done.
        Assert.Equal(SecondSignOutOutcome.SignedOutEnabledOnPremises, result.Outcome);
        Assert.False(result.Done);
        Assert.True(result.SessionsRevoked);
        Assert.Equal(
            $"The cloud shows {upn} disabled and its sign-in sessions were revoked: {SecondSignOutText.WhatARevokeDoes}. But the account is ENABLED on-premises: {means}. "
            + $"This sign-out is NOT the last one owed: disable the account again, then sign it out again.{(synced ? "" : $" {MatchedAndIncluded}")}",
            result.Message);
        Assert.DoesNotContain("is done", result.Message, StringComparison.Ordinal);
        Assert.Equal("POST revokeSignInSessions", _graphCalls[^1]);

        // Filed as a revoke with more owed after it, and what is owed in a row of its own.
        var rows = AuditRows(_h.Root);
        Assert.Equal(["EmergencyDisable_SignOutNow", "EmergencyDisable_SecondSignOutOwed"], rows.Select(row => Text(row, "action")));
        Assert.Equal("Success", Text(rows[0], "result"));
        Assert.Equal("SignedOutEnabledOnPremises", Text(rows[0], "outcome"));
        Assert.Equal("Owed", Text(rows[0], "secondSignOut"));
        Assert.Equal("Failed", Text(rows[1], "result"));
        Assert.Equal(result.Message, Text(rows[1], "error"));

        // The notice is a failure's in colour and says what is to be done.
        var mails = Mails();
        Assert.Equal([Administrators, SecurityTeam], mails.Select(mail => mail.Recipients));
        foreach (var mail in mails)
        {
            Assert.Equal("EmergencyDisable_SignOutNow", mail.Action);
            Assert.Equal(new ModuleNoticeState("SIGNED OUT - BUT ENABLED ON-PREMISES - DISABLE IT AGAIN", IsFailure: true), mail.State);
            Assert.Equal("ENABLED", mail.Details["On-premises account"]);
            Assert.Equal("Disabled", mail.Details["Cloud account"]);
            Assert.Equal("STILL OWED", mail.Details["Second sign-out"]);
            Assert.Equal(result.Message, mail.Error);
        }
    }

    [Theory]
    [InlineData("the directory does not answer", "The server is not operational", "ReadADState")]
    [InlineData("the module's directory secret is missing", "AD credentials unavailable from Delinea. Configure EmergencyDisable module's DelineaSecretId", "GetADCredentials")]
    public async Task TheCloudShowsTheAccountDisabled_AndItsOnPremisesAccountCannotBeRead_NothingIsSent(
        string cannot, string why, string refusedAt)
    {
        // Where the account is now - and so whether it has become protected - is known only from this read: the
        // protection check judged it by the name the page holds.
        _cloudEnabled = false;
        if (cannot == "the directory does not answer")
            _directoryCannotBeRead = true;
        else
            _h.Network.Secrets.Remove(7);
        var upn = Account.UserPrincipalName;
        var said =
            $"The cloud shows {upn} disabled, and its on-premises account could not be read ({why}), so where it is now and whether it is "
            + "protected there is not known. Nothing was sent, so no session was ended by this run; the sign-out is still owed.";

        var check = await Service().CheckSignOutAgainAsync(Account, Ticket, Operator, "10.0.0.1", Permission());

        Assert.Equal(SecondSignOutOutcome.OnPremisesStateUnreadable, check.Outcome);
        Assert.Equal(said, check.Message);

        var result = await SignOutAsShown(Account);

        Assert.Equal(SecondSignOutOutcome.OnPremisesStateUnreadable, result.Outcome);
        Assert.False(result.SessionsRevoked);
        Assert.Equal(said, result.Message);
        Assert.DoesNotContain("POST revokeSignInSessions", _graphCalls);

        // Two refusals, each on record, and nobody mailed: nothing was done.
        var rows = AuditRows(_h.Root);
        Assert.Equal(["EmergencyDisable_SecondSignOut_Refused", "EmergencyDisable_SecondSignOut_Refused"], rows.Select(row => Text(row, "action")));
        Assert.All(rows, row => Assert.Equal(refusedAt, Text(row, "refusedAt")));
        Assert.Empty(Mails());
    }

    [Fact]
    public async Task ASyncedCloudAccountShownDisabled_WithNoOnPremisesAccountToRead_IsNotDeclaredDone_NothingIsSent()
    {
        // Synced, so there is an on-premises account somewhere - and none is bound to the account the page holds.
        _cloudSid = null;
        _cloudEnabled = false;
        var noOnPremisesHalf = Account with { DistinguishedName = null, ObjectGuid = null, ObjectSid = null, EntraObjectId = CloudId };

        var result = await SignOutAsShown(noOnPremisesHalf);

        Assert.Equal(SecondSignOutOutcome.OnPremisesStateUnreadable, result.Outcome);
        Assert.Equal(
            $"The cloud shows {Account.UserPrincipalName} disabled and synced from on-premises, and no on-premises account is bound to it "
            + "whose state could be read. Nothing was sent, so no session was ended by this run; the sign-out is still owed.",
            result.Message);
        Assert.DoesNotContain("POST revokeSignInSessions", _graphCalls);
    }

    [Fact]
    public async Task ACloudOnlyAccountTheCloudShowsDisabled_HasNoOnPremisesHalfToRead_AndItsSignOutIsDone()
    {
        _synced = false;
        _cloudSid = null;
        _cloudEnabled = false;
        var cloudOnly = Account with { DistinguishedName = null, ObjectGuid = null, ObjectSid = null, EntraObjectId = CloudId };

        var result = await SignOutAsShown(cloudOnly);

        Assert.True(result.Done);
        Assert.Empty(_directoryCalls);
        Assert.All(Mails(), mail => Assert.DoesNotContain("On-premises account", mail.Details.Keys));
    }

    [Fact]
    public void ThePage_AfterASignOutOfAnAccountEnabledOnPremises_ShowsAWarning_AndKeepsTheSignOutOwed()
    {
        // Signed out, and not "done": the account is enabled on-premises.
        _cloudEnabled = false;
        _enabledOnPremises = true;
        var page = PageFor();

        SignOutAgainOn(page);

        Assert.Null(Field<(bool success, string message)?>(page, "operationResult"));
        Assert.False(Field<bool>(page, "secondSignOutDone"));
        var said = Field<string>(page, "secondSignOutNotice")!;
        Assert.Contains("ENABLED on-premises", said, StringComparison.Ordinal);
        Assert.EndsWith("Security team notified of this sign-out.", said, StringComparison.Ordinal);
        Assert.Equal("POST revokeSignInSessions", _graphCalls[^1]);
    }

    [Fact]
    public async Task ARevokeGraphRefuses_IsNotDone_AndTheSignOutStaysOwed()
    {
        _cloudEnabled = false;
        _revokeAnswers = false;

        var result = await SignOutAsShown(Account);

        Assert.Equal(SecondSignOutOutcome.RevokeFailed, result.Outcome);
        Assert.False(result.Done);
        Assert.Equal(
            $"The cloud shows {Account.UserPrincipalName} disabled. Its sessions were not revoked. Entra ID refused the revoke (403). Nothing was revoked. The sign-out is still owed.",
            result.Message);

        // A revoke was sent, so this is the sign-out's own row, failed - not a refusal's.
        var row = Assert.Single(AuditRows(_h.Root));
        Assert.Equal("EmergencyDisable_SecondSignOut", Text(row, "action"));
        Assert.Equal("Failed", Text(row, "result"));
        Assert.Equal(result.Message, Text(row, "error"));
        Assert.Equal("NotDone", Text(row, "secondSignOut"));
        Assert.False(row.TryGetProperty("refusedAt", out _));
        var mails = Mails();
        Assert.Equal([Administrators, SecurityTeam], mails.Select(mail => mail.Recipients));
        foreach (var mail in mails)
        {
            Assert.False(mail.Success);
            Assert.Null(mail.State);
            Assert.Equal("STILL OWED", mail.Details["Second sign-out"]);
        }
    }

    // ---- a revoke that was sent and not answered is not one that was never sent -------------------------

    [Fact]
    public async Task ARevokeSentAndNotAnswered_IsFiledUndetermined_NotFailed_AndSaysTheSessionsMayHaveEnded()
    {
        _cloudEnabled = false;
        _revokeConnectionDrops = true;

        var result = await SignOutAsShown(Account);

        Assert.Equal(SecondSignOutOutcome.RevokeUndetermined, result.Outcome);
        Assert.False(result.Done);
        Assert.Equal(
            $"The cloud shows {Account.UserPrincipalName} disabled. Whether the sessions were revoked could not be confirmed: no answer was received (The connection was closed before an answer was received). Use Sign out again to send it again; until it is confirmed the sign-out is still owed.",
            result.Message);
        Assert.Equal(["GET user", "POST revokeSignInSessions"], _graphCalls);

        var row = Assert.Single(AuditRows(_h.Root));
        Assert.Equal("EmergencyDisable_SecondSignOut", Text(row, "action"));
        Assert.Equal("Undetermined", Text(row, "result"));
        Assert.Equal(result.Message, Text(row, "error"));
        Assert.Equal("RevokeUndetermined", Text(row, "outcome"));
        Assert.False(row.TryGetProperty("refusedAt", out _));

        // And the mail says which it was: not a failure, an outcome that is not known.
        var mails = Mails();
        Assert.Equal([Administrators, SecurityTeam], mails.Select(mail => mail.Recipients));
        foreach (var mail in mails)
        {
            Assert.Null(mail.Success);
            Assert.Equal(new ModuleNoticeState("UNDETERMINED - SIGN-OUT NOT CONFIRMED"), mail.State);
            Assert.Equal("NOT CONFIRMED", mail.Details["Second sign-out"]);
        }
    }

    [Fact]
    public async Task ARevokeThatWasNeverSent_IsARefusal_NothingWasWritten_AndNobodyIsMailed()
    {
        // The search and the read are answered; the token for the revoke is not, so the revoke never leaves.
        _cloudEnabled = false;
        _tokensBeforeTheEndpointRefuses = 2;

        var result = await SignOutAsShown(Account);

        Assert.Equal(SecondSignOutOutcome.RevokeNotSent, result.Outcome);
        Assert.StartsWith("The revoke was not sent: ", result.Message, StringComparison.Ordinal);
        Assert.EndsWith("Nothing was revoked. The sign-out is still owed.", result.Message, StringComparison.Ordinal);
        Assert.Equal(["GET user"], _graphCalls);

        var row = Assert.Single(AuditRows(_h.Root));
        Assert.Equal("EmergencyDisable_SecondSignOut_Refused", Text(row, "action"));
        Assert.Equal("Failed", Text(row, "result"));
        Assert.Equal("RevokeEntraSessions", Text(row, "refusedAt"));
        Assert.Equal("RevokeNotSent", Text(row, "outcome"));
        Assert.False(row.GetProperty("mutationAttempted").GetBoolean());
        Assert.Empty(Mails());
    }

    [Theory]
    [InlineData("not answered", "UNDETERMINED", "Undetermined", "Undetermined")]
    [InlineData("never sent", "FAILED", "NotSent", "Failed")]
    [InlineData("refused", "FAILED", "Refused", "Failed")]
    public async Task TheDisablesOwnRevoke_SaysWhichOfTheThreeItWas_AndOnlyTheUnansweredOneIsFiledUndetermined(
        string revoke, string status, string recorded, string filed)
    {
        _synced = false;
        switch (revoke)
        {
            case "not answered":
                _revokeConnectionDrops = true;
                break;
            case "never sent":
                // The search, the read and the cloud disable each get their token; the revoke's is refused.
                _tokensBeforeTheEndpointRefuses = 3;
                break;
            default:
                _revokeAnswers = false;
                break;
        }

        var result = await DisableAsShown(Account);

        Assert.False(result.Success);
        var step = Assert.Single(result.Steps, s => s.Step == "RevokeEntraSessions");
        Assert.Equal(status, step.Status);
        Assert.StartsWith(revoke switch
        {
            "not answered" => "Whether the sessions were revoked could not be confirmed: no answer was received (",
            "never sent" => "The revoke was not sent: ",
            _ => "Entra ID refused the revoke (403). Nothing was revoked.",
        }, step.Detail, StringComparison.Ordinal);
        Assert.Equal(revoke == "never sent", !_graphCalls.Contains("POST revokeSignInSessions"));

        var row = Assert.Single(AuditRows(_h.Root), r => Text(r, "action") == "EmergencyDisable");
        Assert.Equal(filed, Text(row, "result"));
        Assert.Equal(recorded, Text(row, "revoke"));
    }

    [Theory]
    // A failure of the send that shows the request never left: the name, the connection, the secure channel, the proxy.
    [InlineData(HttpRequestError.NameResolutionError, GraphWriteStage.NotSent)]
    [InlineData(HttpRequestError.ConnectionError, GraphWriteStage.NotSent)]
    [InlineData(HttpRequestError.SecureConnectionError, GraphWriteStage.NotSent)]
    [InlineData(HttpRequestError.ProxyTunnelError, GraphWriteStage.NotSent)]
    // One that does not: the request may have arrived.
    [InlineData(HttpRequestError.ResponseEnded, GraphWriteStage.Unanswered)]
    [InlineData(HttpRequestError.InvalidResponse, GraphWriteStage.Unanswered)]
    [InlineData(HttpRequestError.Unknown, GraphWriteStage.Unanswered)]
    public async Task ARevokeWhoseSendFails_IsNotSentOnlyWhenTheRequestProvablyNeverLeft(HttpRequestError error, GraphWriteStage stage)
    {
        _cloudEnabled = false;
        _revokeSendFails = new HttpRequestException(error, "The send failed.");

        var result = await SignOutAsShown(Account);

        var row = Assert.Single(AuditRows(_h.Root));
        if (stage == GraphWriteStage.NotSent)
        {
            // Nothing can have been revoked: a refusal, with its row, and nobody mailed.
            Assert.Equal(SecondSignOutOutcome.RevokeNotSent, result.Outcome);
            Assert.Equal("The revoke was not sent: The send failed. Nothing was revoked. The sign-out is still owed.", result.Message);
            Assert.Equal("EmergencyDisable_SecondSignOut_Refused", Text(row, "action"));
            Assert.False(row.GetProperty("mutationAttempted").GetBoolean());
            Assert.Empty(Mails());
        }
        else
        {
            Assert.Equal(SecondSignOutOutcome.RevokeUndetermined, result.Outcome);
            Assert.Contains("Whether the sessions were revoked could not be confirmed: no answer was received (The send failed).", result.Message, StringComparison.Ordinal);
            Assert.Equal("Undetermined", Text(row, "result"));
            Assert.NotEmpty(Mails());
        }

        Assert.Equal(stage == GraphWriteStage.NotSent, GraphTokenClient.ProvablyNotSent(_revokeSendFails));
    }

    [Theory]
    // An answered 4xx says the request was not carried out; a 5xx, or a 408, says only that the service failed.
    [InlineData(HttpStatusCode.Forbidden, RevokeOutcome.Refused, "Entra ID refused the revoke (403). Nothing was revoked.")]
    [InlineData(HttpStatusCode.TooManyRequests, RevokeOutcome.Refused, "Entra ID refused the revoke (429). Nothing was revoked.")]
    [InlineData(HttpStatusCode.InternalServerError, RevokeOutcome.Undetermined, "Whether the sessions were revoked could not be confirmed: Entra ID answered 500, which does not say whether the revoke was made.")]
    [InlineData(HttpStatusCode.BadGateway, RevokeOutcome.Undetermined, "Whether the sessions were revoked could not be confirmed: Entra ID answered 502, which does not say whether the revoke was made.")]
    [InlineData(HttpStatusCode.GatewayTimeout, RevokeOutcome.Undetermined, "Whether the sessions were revoked could not be confirmed: Entra ID answered 504, which does not say whether the revoke was made.")]
    [InlineData(HttpStatusCode.RequestTimeout, RevokeOutcome.Undetermined, "Whether the sessions were revoked could not be confirmed: Entra ID answered 408, which does not say whether the revoke was made.")]
    public async Task AnAnsweredRevoke_IsRefusedOnlyByAnAnswerThatSaysItWasNotMade(HttpStatusCode answered, RevokeOutcome outcome, string said)
    {
        Assert.Equal((outcome, said), EmergencyDisableService.ClassifyRevoke(new GraphWriteAttempt(GraphWriteStage.Answered, answered, null, null)));
        Assert.Equal(
            (RevokeOutcome.Revoked, (string?)null),
            EmergencyDisableService.ClassifyRevoke(new GraphWriteAttempt(GraphWriteStage.Answered, HttpStatusCode.OK, null, null) { Body = """{"value":true}""" }));

        // And through a run: the row is a failure's for a refusal, and filed Undetermined for an answer that does not say.
        _cloudEnabled = false;
        _revokeStatus = answered;

        var result = await SignOutAsShown(Account);

        Assert.Equal(outcome == RevokeOutcome.Refused ? SecondSignOutOutcome.RevokeFailed : SecondSignOutOutcome.RevokeUndetermined, result.Outcome);
        Assert.Contains(said, result.Message, StringComparison.Ordinal);
        Assert.Equal(outcome == RevokeOutcome.Refused ? "Failed" : "Undetermined", Text(Assert.Single(AuditRows(_h.Root)), "result"));
    }

    [Theory]
    [InlineData(HttpStatusCode.OK, """{"value":false}""")]
    [InlineData(HttpStatusCode.OK, null)]
    [InlineData(HttpStatusCode.OK, "not json")]
    [InlineData(HttpStatusCode.NoContent, null)]
    [InlineData(HttpStatusCode.Accepted, "")]
    public async Task ASuccessStatus_WithoutTheActionsAffirmativeAnswer_IsNotARevoke_AndTheSignOutStaysOwed(HttpStatusCode status, string? body)
    {
        Assert.Equal(
            (RevokeOutcome.Undetermined, SessionRevokeText.SuccessWithoutTrue((int)status)),
            EmergencyDisableService.ClassifyRevoke(new GraphWriteAttempt(GraphWriteStage.Answered, status, null, null) { Body = body }));

        // Through a run: the cloud shows the account disabled, the revoke is answered with that success - not "done".
        _cloudEnabled = false;
        _revokeStatus = status;
        _revokeBody = body;

        var result = await SignOutAsShown(Account);

        Assert.Equal(SecondSignOutOutcome.RevokeUndetermined, result.Outcome);
        Assert.False(result.Done);
        Assert.Contains(SessionRevokeText.SuccessWithoutTrue((int)status), result.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void AnUnansweredStep_IsDrawnAsAWarning_NotAsAFailure()
    {
        Assert.Equal("table-warning", EmergencyDisableService.RowClassFor("UNDETERMINED"));
        Assert.Equal("table-danger", EmergencyDisableService.RowClassFor("FAILED"));
    }

    [Fact]
    public async Task WithoutTheModulesGraphSecret_TheSignOutCannotRun_AndIsRecordedAsStillOwed()
    {
        _cloudEnabled = false;
        _h.Network.Secrets.Remove(42);

        var result = await SignOutAsShown(Account);

        Assert.Equal(SecondSignOutOutcome.Refused, result.Outcome);
        Assert.Equal(
            "Graph API credentials unavailable from Delinea. Configure EmergencyDisable module's GraphDelineaSecretId. Nothing was sent, so no session was ended by this run; the sign-out is still owed.",
            result.Message);
        Assert.Empty(_graphCalls);

        var row = Assert.Single(AuditRows(_h.Root));
        Assert.Equal("EmergencyDisable_SecondSignOut_Refused", Text(row, "action"));
        Assert.Equal("Failed", Text(row, "result"));
        Assert.Equal(result.Message, Text(row, "error"));
        Assert.Equal("GetGraphCredentials", Text(row, "refusedAt"));
    }

    [Theory]
    [InlineData("a blank ticket")]
    [InlineData("a protected account")]
    [InlineData("a protection check that fails")]
    public async Task TheSecondSignOut_IsRefusedAsTheDisableIs_BeforeAnythingIsReadOrSent(string refusal)
    {
        _cloudEnabled = false;
        var ticket = Ticket;
        switch (refusal)
        {
            case "a blank ticket":
                ticket = "  ";
                break;
            case "a protected account":
                _protection = ProtectedPrincipalResult.Protected("listed as a protected user", "user:alex");
                break;
            default:
                _protection = ProtectedPrincipalResult.Failed("the protection rules could not be read");
                break;
        }

        // An operator who is no servicer: an anonymous principal holds no group.
        var result = await Service().SignOutAgainAsync(
            Account, ticket, Operator, "10.0.0.1", EmergencyDisablePermission.Granting(new ClaimsPrincipal(new ClaimsIdentity())), CloudConfirmation.Nothing);

        Assert.Equal(SecondSignOutOutcome.Refused, result.Outcome);
        Assert.Empty(_graphCalls);
        Assert.Empty(_h.Network.SecretsRead);
        var row = Assert.Single(AuditRows(_h.Root));
        Assert.Equal("EmergencyDisable_SecondSignOut_Refused", Text(row, "action"));
        Assert.Equal(refusal == "a blank ticket" ? "TicketValidation" : "ProtectedPrincipalCheck", Text(row, "refusedAt"));
        Assert.False(row.GetProperty("mutationAttempted").GetBoolean());
        Assert.Empty(Mails());
    }

    // ---- the notices -----------------------------------------------------------------------------------

    [Theory]
    // success, what is owed, the run's own revoke, only the revoke unconfirmed -> the stated outcome, and whether it is a failure's
    [InlineData(true, SecondSignOutState.NotNeeded, RevokeOutcome.Revoked, false, null, false)]
    [InlineData(false, SecondSignOutState.NotNeeded, RevokeOutcome.Revoked, false, null, false)]
    [InlineData(true, SecondSignOutState.Owed, RevokeOutcome.Revoked, false, "INCOMPLETE IN THE CLOUD - SECOND SIGN-OUT OWED", false)]
    [InlineData(false, SecondSignOutState.Owed, RevokeOutcome.Revoked, false, "FAILED - SECOND SIGN-OUT OWED", true)]
    [InlineData(false, SecondSignOutState.OwedNow, RevokeOutcome.Refused, false, "NOT SIGNED OUT - SIGN OUT AGAIN NOW", true)]
    [InlineData(false, SecondSignOutState.OwedNowAndAfterSync, RevokeOutcome.NotSent, false, "NOT SIGNED OUT - SIGN OUT AGAIN NOW", true)]
    [InlineData(false, SecondSignOutState.OwedNowAndAfterSync, RevokeOutcome.Undetermined, true, "SIGN-OUT NOT CONFIRMED - SIGN OUT AGAIN NOW", false)]
    [InlineData(false, SecondSignOutState.NotNeeded, RevokeOutcome.Undetermined, true, "UNDETERMINED - SIGN-OUT NOT CONFIRMED", false)]
    // The revoke's answer missing AND another step failed: the notice says both, and is a failure's.
    [InlineData(false, SecondSignOutState.OwedNow, RevokeOutcome.Undetermined, false, "FAILED - SIGN-OUT NOT CONFIRMED - SIGN OUT AGAIN NOW", true)]
    [InlineData(false, SecondSignOutState.OwedNowAndAfterSync, RevokeOutcome.Undetermined, false, "FAILED - SIGN-OUT NOT CONFIRMED - SIGN OUT AGAIN NOW", true)]
    [InlineData(false, SecondSignOutState.NotNeeded, RevokeOutcome.Undetermined, false, "FAILED - SIGN-OUT NOT CONFIRMED", true)]
    [InlineData(false, SecondSignOutState.OwedNow, RevokeOutcome.Undetermined, true, "SIGN-OUT NOT CONFIRMED - SIGN OUT AGAIN NOW", false)]
    public void TheDisablesNotice_IsAPlainSuccessOrFailure_OnlyWhenThatIsTheWholeTruth(
        bool success, SecondSignOutState owed, RevokeOutcome revoke, bool revokeUnconfirmedOnly, string? stated, bool asAFailure)
    {
        var state = EmergencyDisableService.DisableNoticeState(success, owed, revoke, revokeUnconfirmedOnly);

        Assert.Equal(stated is null ? null : new ModuleNoticeState(stated, asAFailure), state);
    }

    [Fact]
    public async Task ADisableWhoseRevokeIsNotAnswered_AndWhoseAnotherStepFailed_IsMailedAsFailedAndNotConfirmed_AsThePageAndTheRowSayIt()
    {
        // The account is disabled, its password reset is refused, and the revoke is sent and not answered.
        _directoryRefusesThePasswordReset = true;
        _revokeConnectionDrops = true;

        var result = await DisableAsShown(Account);

        Assert.False(result.Success);
        Assert.Equal("One or more steps failed. Review step details and escalate for manual follow-up.", result.Error);
        Assert.Equal("FAILED", Assert.Single(result.Steps, step => step.Step == "ResetPassword").Status);
        Assert.Equal("UNDETERMINED", Assert.Single(result.Steps, step => step.Step == "RevokeEntraSessions").Status);
        Assert.Equal(SecondSignOutState.OwedNowAndAfterSync, result.SecondSignOut);

        // The row is a failure's - a step failed - and so is the notice, which says the sign-out is not confirmed too.
        Assert.Equal("Failed", Text(Assert.Single(AuditRows(_h.Root), row => Text(row, "action") == "EmergencyDisable"), "result"));
        var mails = Mails();
        Assert.Equal([Administrators, SecurityTeam], mails.Select(mail => mail.Recipients));
        Assert.All(mails, mail =>
        {
            Assert.Equal(new ModuleNoticeState("FAILED - SIGN-OUT NOT CONFIRMED - SIGN OUT AGAIN NOW", IsFailure: true), mail.State);
            Assert.Equal("One or more steps failed. Manual follow-up required.", mail.Error);
            Assert.Contains(SecondSignOutText.Control, mail.Details["What to do"], StringComparison.Ordinal);
        });
    }

    [Theory]
    // disabled on-premises, what is owed, the run's own revoke -> how the headline opens
    [InlineData(true, SecondSignOutState.Owed, RevokeOutcome.Revoked, "Account Alex Doe is disabled on-premises. NOT COMPLETE in the cloud: ")]
    [InlineData(true, SecondSignOutState.OwedNow, RevokeOutcome.Refused, "Account Alex Doe is disabled on-premises, and it is NOT signed out: ")]
    [InlineData(true, SecondSignOutState.OwedNow, RevokeOutcome.Undetermined, "Account Alex Doe is disabled on-premises, and whether it was signed out is NOT confirmed: ")]
    [InlineData(false, SecondSignOutState.OwedNow, RevokeOutcome.Refused, "Account Alex Doe is NOT disabled on-premises - its cloud account is disabled, and it is NOT signed out: ")]
    [InlineData(false, SecondSignOutState.OwedNow, RevokeOutcome.Undetermined, "Account Alex Doe is NOT disabled on-premises - its cloud account is disabled, and whether it was signed out is NOT confirmed: ")]
    public void TheHeadlineOfADisableThatLeavesASignOutOwed_SaysDisabledOnlyOfTheSideThatIs_AndNotSignedOutOnlyWhenThatIsKnown(
        bool disabledOnPremises, SecondSignOutState owed, RevokeOutcome revoke, string opens)
    {
        Assert.Equal(
            opens + SecondSignOutText.For(owed, revoke),
            SecondSignOutText.Headline("Alex Doe", owed, revoke, synced: true, disabledOnPremises));
    }

    [Fact]
    public async Task ThePage_WhoseOnPremisesDisableFailedAndWhoseCloudDisableWasMade_DoesNotSayTheAccountIsDisabledOnPremises()
    {
        // Not synced: the cloud account is disabled by the run, the on-premises disable is refused, the revoke is refused.
        _synced = false;
        _directoryRefusesTheDisable = true;
        _revokeAnswers = false;
        var page = PageFor();

        RunWithChangeWhileSuspended(() => Call(page, "ExecuteDisable"), () => { });

        var notice = Field<string>(page, "secondSignOutNotice")!;
        Assert.StartsWith("Account Alex Doe is NOT disabled on-premises - its cloud account is disabled, and it is NOT signed out: ", notice, StringComparison.Ordinal);

        // And the header promises a notice only for a run that writes: a refusal mails nobody.
        var html = await Drawn(page);
        Assert.Contains("The configured recipients are notified of every run that writes.", html, StringComparison.Ordinal);
        Assert.DoesNotContain("notified immediately", html, StringComparison.Ordinal);
    }

    [Fact]
    public async Task TheClosingRow_CarriesWhereTheAccountWas_AndTheUnconfirmedRevokeDoesNotSayEveryOtherStepWasMade()
    {
        ConfigureTheLockdownOu();
        _revokeConnectionDrops = true;

        var result = await DisableAsShown(Account, lockdown: true);

        // The location the account came from is in the audit row, as the stamp's fallback text says it is.
        var closing = Assert.Single(AuditRows(_h.Root), row => Text(row, "action") == "EmergencyDisable");
        Assert.Equal(Account.DistinguishedName, Text(closing, "targetDn"));

        Assert.Equal(
            "Whether the sign-in sessions were revoked could not be confirmed, and no step that the run's result depends on failed. "
            + "Review the step details for what each step did, and use Sign out again.",
            result.Error);
        Assert.DoesNotContain("every other step was made", result.Error, StringComparison.Ordinal);
    }

    [Fact]
    public void TheNoticeOfADisableThatLeftACloudAccountUntouched_StatesThat_InPlaceOfFailed()
    {
        var state = EmergencyDisableService.DisableNoticeState(
            success: false, SecondSignOutState.NotNeeded, RevokeOutcome.NotAttempted, revokeUnconfirmedOnly: false, incompleteInTheCloud: true);

        Assert.Equal(new ModuleNoticeState("INCOMPLETE - CLOUD ACCOUNT UNDER THIS NAME NOT TOUCHED"), state);
    }

    [Theory]
    [InlineData(SecondSignOutOutcome.Done, null, false)]
    [InlineData(SecondSignOutOutcome.RevokeFailed, null, false)]
    [InlineData(SecondSignOutOutcome.SignedOutNowStillOwed, "SIGNED OUT NOW - A FURTHER SIGN-OUT IS STILL OWED", false)]
    [InlineData(SecondSignOutOutcome.SignedOutEnabledOnPremises, "SIGNED OUT - BUT ENABLED ON-PREMISES - DISABLE IT AGAIN", true)]
    [InlineData(SecondSignOutOutcome.RevokeUndetermined, "UNDETERMINED - SIGN-OUT NOT CONFIRMED", false)]
    public void TheNoticeOfASignOut_IsNeverASuccess_WhenMoreIsOwedOrTheOutcomeIsUnknown(
        SecondSignOutOutcome outcome, string? stated, bool asAFailure)
    {
        Assert.Equal(
            stated is null ? null : new ModuleNoticeState(stated, asAFailure),
            EmergencyDisableService.SignOutNoticeState(outcome));
    }

    private static readonly IReadOnlyDictionary<string, string> NoticeDetails =
        new Dictionary<string, string> { ["Target UPN"] = "alex.doe@example.test", ["DisableAD"] = "OK" };

    /// <summary>A notice's body with its timestamp taken out, so two can be compared.</summary>
    private static string Timeless(string body) =>
        System.Text.RegularExpressions.Regex.Replace(body, @"\d{4}-\d{2}-\d{2} \d{2}:\d{2}:\d{2}", "TIMESTAMP");

    // The marks the plain notice's header carries, by code point: this file is ASCII, as every code file but the mail's own is.
    private static readonly string CheckMark = ((char)0x2713).ToString();
    private static readonly string CrossMark = ((char)0x2717).ToString();

    /// <summary>The module notice as every caller's mail was before a stated outcome existed: the shape other modules still send.</summary>
    private static string PlainNotice(bool success, string errorRow)
    {
        var colour = success ? "#28a745" : "#dc3545";
        var mark = success ? CheckMark : CrossMark;
        var status = success ? "SUCCESS" : "FAILED";
        return $$"""
            <!DOCTYPE html>
            <html>
            <head>
                <style>
                    body { font-family: Arial, sans-serif; }
                    .header { background: {{colour}}; color: white; padding: 10px; }
                    .content { padding: 20px; }
                    table { border-collapse: collapse; width: 100%; }
                    td { padding: 8px; border-bottom: 1px solid #ddd; }
                    td:first-child { font-weight: bold; width: 150px; }
                </style>
            </head>
            <body>
                <div class="header">
                    <h2>{{mark}} EmergencyDisable</h2>
                </div>
                <div class="content">
                    <table>
                        <tr><td>Ticket Number</td><td><strong>INC0001</strong></td></tr>
                        <tr><td>Action</td><td>EmergencyDisable</td></tr>
                        <tr><td>Status</td><td>{{status}}</td></tr>
                        <tr><td>Target UPN</td><td>alex.doe@example.test</td></tr>
            <tr><td>DisableAD</td><td>OK</td></tr>
                        <tr><td>Performed By</td><td>operator</td></tr>
                        <tr><td>IP Address</td><td>10.0.0.1</td></tr>
                        <tr><td>Timestamp (UTC)</td><td>TIMESTAMP</td></tr>
                        {{errorRow}}
                    </table>
                </div>
            </body>
            </html>
            """;
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ThePlainNotice_IsWhatEveryCallerSentBeforeAStatedOutcomeExisted(bool success)
    {
        var error = success ? null : "One or more steps failed.";

        var (subject, body) = EmailService.ModuleNotificationMail(
            "operator", "10.0.0.1", "EmergencyDisable", success, Ticket, NoticeDetails, error);

        Assert.Equal($"[Admin] EmergencyDisable - {(success ? "SUCCESS" : "FAILED")} - Ticket #{Ticket}", subject);
        Assert.Equal(
            PlainNotice(success, success ? "" : "<tr><td>Error</td><td style=\"color: red;\">One or more steps failed.</td></tr>"),
            Timeless(body));
    }

    [Fact]
    public void AStatedOutcome_StandsInTheSubjectTheHeaderAndTheStatusRow_WhereSuccessOrFailedStands()
    {
        const string stated = "INCOMPLETE IN THE CLOUD - SECOND SIGN-OUT OWED";

        var (subject, body) = EmailService.ModuleNotificationMail(
            "operator", "10.0.0.1", "EmergencyDisable", new ModuleNoticeState(stated), Ticket, NoticeDetails, null);

        Assert.Equal($"[Admin] EmergencyDisable - {stated} - Ticket #{Ticket}", subject);
        Assert.Contains($"<h2>! EmergencyDisable - {stated}</h2>", body, StringComparison.Ordinal);
        Assert.Contains($"<tr><td>Status</td><td>{stated}</td></tr>", body, StringComparison.Ordinal);
        Assert.Contains(".header { background: #b8860b; color: white; padding: 10px; }", body, StringComparison.Ordinal);
        Assert.DoesNotContain("SUCCESS", subject + body, StringComparison.Ordinal);
        Assert.DoesNotContain("#28a745", body, StringComparison.Ordinal);

        // Everything else is the plain notice's: the two differ in those three places and the header's colour only.
        var plain = PlainNotice(success: true, errorRow: "");
        Assert.Equal(
            plain.Replace("#28a745", "#b8860b", StringComparison.Ordinal)
                .Replace($"<h2>{CheckMark} EmergencyDisable</h2>", $"<h2>! EmergencyDisable - {stated}</h2>", StringComparison.Ordinal)
                .Replace("<td>SUCCESS</td>", $"<td>{stated}</td>", StringComparison.Ordinal),
            Timeless(body));

        // A stated outcome that is a failure's is drawn as one.
        var (_, failure) = EmailService.ModuleNotificationMail(
            "operator", "10.0.0.1", "EmergencyDisable", new ModuleNoticeState("NOT SIGNED OUT - SIGN OUT AGAIN NOW", IsFailure: true),
            Ticket, NoticeDetails, null);
        Assert.Contains(".header { background: #dc3545; color: white; padding: 10px; }", failure, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("the disable's", "EmergencyDisable_NotificationGap", "EmergencyDisable", "the disable and the sign-out it leaves owed")]
    [InlineData("a sign-out that is done", "EmergencyDisable_SecondSignOut_NotificationGap", "EmergencyDisable_SecondSignOut", "this sign-out")]
    [InlineData("a sign-out with more owed", "EmergencyDisable_SignOutNow_NotificationGap", "EmergencyDisable_SignOutNow", "this sign-out")]
    public async Task ANoticeThatIsNotSent_LeavesAGapRowOfItsOwn_NamingWhichNoticeItWas(string notice, string action, string named, string said)
    {
        _mailDispatch = new NotificationDispatch(1, 0, "smtp refused");

        SecurityNotificationOutcome outcome;
        switch (notice)
        {
            case "the disable's":
                outcome = (await DisableAsShown(Account)).Notification;
                break;
            case "a sign-out that is done":
                _cloudEnabled = false;
                outcome = (await SignOutAsShown(Account)).Notification;
                break;
            default:
                _enabledOnPremises = false;
                outcome = (await SignOutAsShown(Account)).Notification;
                break;
        }

        // Neither copy went: each leaves a gap row under the notice's own action, saying whose copy it was.
        Assert.Equal(SecurityNotificationOutcome.Failed, outcome);
        var gaps = AuditRows(_h.Root).Where(row => (Text(row, "action") ?? "").EndsWith("_NotificationGap", StringComparison.Ordinal)).ToList();
        Assert.Equal(["administrators", "securityTeam"], gaps.Select(row => Text(row, "recipients")));
        Assert.All(gaps, row => Assert.Equal(action, Text(row, "action")));
        Assert.Equal($"ADMINISTRATORS NOT NOTIFIED of {said}: sending failed.", Text(gaps[0], "error"));
        var gap = gaps[1];
        Assert.Equal(action, Text(gap, "action"));
        Assert.Equal(named, Text(gap, "notice"));
        Assert.Equal("Failed", Text(gap, "notification"));
        Assert.Equal("Failed", Text(gap, "result"));
        Assert.Equal($"SECURITY TEAM NOT NOTIFIED of {said}: sending failed. Tell them manually.", Text(gap, "error"));
    }

    [Theory]
    [InlineData(SecurityNotificationOutcome.Sent, "Security team notified of this sign-out.")]
    [InlineData(SecurityNotificationOutcome.PartiallySent, "SECURITY TEAM ONLY PARTIALLY NOTIFIED of this sign-out: some recipients did not receive it. Confirm manually.")]
    [InlineData(SecurityNotificationOutcome.NotConfigured, "SECURITY TEAM NOT NOTIFIED of this sign-out: no NotifySecurityTeam recipient is configured for this module. Tell them manually.")]
    [InlineData(SecurityNotificationOutcome.Failed, "SECURITY TEAM NOT NOTIFIED of this sign-out: sending failed. Tell them manually.")]
    [InlineData(SecurityNotificationOutcome.NotAttempted, "No notice of this sign-out was attempted.")]
    public void TheSentenceAboutANotice_NamesTheNoticeItSpeaksOf(SecurityNotificationOutcome outcome, string said)
    {
        Assert.Equal(said, SecurityNotificationText.For(outcome, SecurityNotificationText.SignOutNotice));
        Assert.Equal("the disable", SecurityNotificationText.DisableNoticeFor(SecondSignOutState.NotNeeded));
        Assert.Equal("the disable and the sign-out it leaves owed", SecurityNotificationText.DisableNoticeFor(SecondSignOutState.Owed));
        Assert.Equal("the disable and the sign-out it leaves owed", SecurityNotificationText.DisableNoticeFor(SecondSignOutState.OwedNow));
    }

    [Fact]
    public void ThePage_SaysWhichNoticeWasNotSent()
    {
        _mailDispatch = new NotificationDispatch(1, 0, "smtp refused");
        var page = PageFor();

        RunWithChangeWhileSuspended(() => Call(page, "ExecuteDisable"), () => { });

        // The page repeats what the service decided of the notice, and never states one unconditionally.
        Assert.EndsWith(
            " SECURITY TEAM NOT NOTIFIED of the disable and the sign-out it leaves owed: sending failed. Tell them manually.",
            Field<string>(page, "secondSignOutNotice"), StringComparison.Ordinal);
        Assert.DoesNotContain("Security team notified", Field<string>(page, "secondSignOutNotice"), StringComparison.Ordinal);
        Assert.DoesNotContain("has been notified", Field<string>(page, "secondSignOutNotice"), StringComparison.Ordinal);

        _cloudEnabled = false;
        SignOutAgainOn(page);

        var answer = Field<(bool success, string message)?>(page, "operationResult");
        Assert.True(answer!.Value.success);
        Assert.EndsWith(
            " SECURITY TEAM NOT NOTIFIED of this sign-out: sending failed. Tell them manually.", answer.Value.message, StringComparison.Ordinal);
    }

    // ---- Sign out again is confirmed knowing what it will do ---------------------------------------------

    [Theory]
    [InlineData("disabled in the cloud", SignOutPlanKind.CompleteTheSignOut)]
    [InlineData("disabled on-premises, the cloud still enabled", SignOutPlanKind.SignOutNowStillOwed)]
    public async Task TheCheck_ReadsTheAccountsStateAndSaysWhatConfirmingWillDo_AndSendsAndRecordsNothing(string state, SignOutPlanKind kind)
    {
        if (state == "disabled in the cloud")
            _cloudEnabled = false;
        else
            _enabledOnPremises = false;

        var check = await Service().CheckSignOutAgainAsync(Account, Ticket, Operator, "10.0.0.1", Permission());

        Assert.Equal(SecondSignOutOutcome.AwaitingConfirmation, check.Outcome);
        Assert.False(check.SessionsRevoked);
        Assert.Equal(SecondSignOutText.WillDo(kind, Account.UserPrincipalName, synced: true), check.Message);
        Assert.Equal(["GET user"], _graphCalls);
        Assert.Empty(AuditRows(_h.Root));
        Assert.Empty(Mails());
    }

    [Fact]
    public void WhatConfirmingWillDo_IsSaidForEachStateInWhichARevokeIsSent()
    {
        const string upn = "alex.doe@example.test";
        const string revoke = "its refresh tokens and session cookies are invalidated; access already issued can remain usable until it expires";
        Assert.Equal(revoke, SecondSignOutText.WhatARevokeDoes);

        Assert.Equal(
            $"The cloud shows alex.doe@example.test disabled. Confirm to revoke its sign-in sessions: {revoke}. That completes the sign-out.",
            SecondSignOutText.WillDo(SignOutPlanKind.CompleteTheSignOut, upn, synced: true));
        Assert.Equal(
            $"alex.doe@example.test is disabled on-premises and the cloud still shows it enabled. Confirm to revoke its sign-in sessions now: {revoke}. A further sign-out stays owed until the cloud shows the account disabled.",
            SecondSignOutText.WillDo(SignOutPlanKind.SignOutNowStillOwed, upn, synced: true));
        Assert.Equal(
            $"alex.doe@example.test is disabled on-premises and its cloud account, which is not synced from on-premises, is still enabled. Confirm to revoke its sign-in sessions now: {revoke}. The cloud account stays enabled, and a sign-out stays owed, until it is disabled in Entra ID.",
            SecondSignOutText.WillDo(SignOutPlanKind.SignOutNowStillOwed, upn, synced: false));
    }

    [Fact]
    public async Task NoTextOfTheModule_SaysARevokeEndsEverySession_OrThatExistingSessionsRemainValid()
    {
        // The page as it is drawn before a disable is confirmed, and as it is drawn with its instructions.
        var confirm = PageFor();
        var instructions = PageFor();
        SetField(instructions, "resolvedPrincipal", null);

        // What a revoke does is said one way. A text that says a revoke "ends every session" claims more than a revoke
        // does; one that says existing sessions "remain valid", shown after a revoke that was made, denies it.
        string[] said =
        [
            SecondSignOutText.Window,
            SecondSignOutText.Owed,
            SecondSignOutText.Done("u"),
            SecondSignOutText.SignedOutNowStillOwed("u", synced: true),
            SecondSignOutText.SignedOutNowStillOwed("u", synced: false),
            SecondSignOutText.SignedOutEnabledOnPremises("u", synced: true),
            SecondSignOutText.WillDo(SignOutPlanKind.CompleteTheSignOut, "u", synced: true),
            SecondSignOutText.WillDo(SignOutPlanKind.SignOutNowStillOwed, "u", synced: true),
            SecondSignOutText.WillDo(SignOutPlanKind.SignOutNowStillOwed, "u", synced: false),
            SecondSignOutText.WillDo(SignOutPlanKind.SignOutEnabledOnPremises, "u", synced: true),
            SecondSignOutText.For(SecondSignOutState.OwedNow, RevokeOutcome.Refused),
            SecondSignOutText.For(SecondSignOutState.OwedNowAndAfterSync, RevokeOutcome.Undetermined),
            await Drawn(confirm),
            await Drawn(instructions),
        ];

        Assert.All(said, text =>
        {
            Assert.DoesNotContain("every session", text, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("all Entra ID sessions", text, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("remain valid", text, StringComparison.OrdinalIgnoreCase);
        });

        // And every text of a revoke that was made, or is about to be, says what it does.
        Assert.All(said.Skip(2).Take(8), text => Assert.Contains(SecondSignOutText.WhatARevokeDoes, text, StringComparison.Ordinal));
    }

    [Fact]
    public async Task TheCheck_OfAnAccountARunWouldRefuse_IsThatRefusal_WithItsRow_AndStagesNothing()
    {
        // Enabled on-premises and in the cloud: there is nothing to confirm.
        var check = await Service().CheckSignOutAgainAsync(Account, Ticket, Operator, "10.0.0.1", Permission());

        Assert.Equal(SecondSignOutOutcome.AccountNotDisabled, check.Outcome);
        Assert.Equal(SecondSignOutText.NotDisabled(Account.UserPrincipalName), check.Message);
        Assert.Equal(["GET user"], _graphCalls);
        var row = Assert.Single(AuditRows(_h.Root));
        Assert.Equal("EmergencyDisable_SecondSignOut_Refused", Text(row, "action"));
        Assert.Equal("AccountNotDisabled", Text(row, "outcome"));
    }

    [Fact]
    public void ThePage_TheButtonStagesAConfirmationAndSendsNothing_CancelSendsNothing_ConfirmSends()
    {
        _cloudEnabled = false;
        var page = PageFor();
        var plan = SecondSignOutText.WillDo(SignOutPlanKind.CompleteTheSignOut, Account.UserPrincipalName, synced: true);

        // The button: the state is read, the confirmation is staged, and nothing is sent or recorded.
        RunWithChangeWhileSuspended(() => Call(page, "CheckSignOutAgain"), () => { });

        Assert.Equal(plan, Field<string>(page, "signOutPlan"));
        Assert.Null(Field<(bool success, string message)?>(page, "operationResult"));
        Assert.Equal(["GET user"], _graphCalls);
        Assert.Empty(AuditRows(_h.Root));

        // Cancel: the confirmation goes, and nothing is sent.
        typeof(Page).GetMethod("CancelSignOut", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!.Invoke(page, null);

        Assert.Null(Field<string>(page, "signOutPlan"));
        Assert.Equal(["GET user"], _graphCalls);

        // A confirm with nothing staged confirms nothing.
        var unstaged = Call(page, "SignOutAgain");

        Assert.True(unstaged.IsCompletedSuccessfully);
        Assert.Equal(["GET user"], _graphCalls);
        Assert.Empty(AuditRows(_h.Root));

        // Staged again and confirmed: the revoke is sent, and the confirmation is gone.
        RunWithChangeWhileSuspended(() => Call(page, "CheckSignOutAgain"), () => { });
        RunWithChangeWhileSuspended(() => Call(page, "SignOutAgain"), () => { });

        Assert.Equal(["GET user", "GET user", "GET user", "POST revokeSignInSessions", "GET user"], _graphCalls);
        Assert.Null(Field<string>(page, "signOutPlan"));
        Assert.True(Field<(bool success, string message)?>(page, "operationResult")!.Value.success);
        Assert.Equal("EmergencyDisable_SecondSignOut", Text(Assert.Single(AuditRows(_h.Root)), "action"));
    }

    [Fact]
    public void ThePage_AnAccountTheCheckRefuses_StagesNoConfirmation_AndSaysWhy()
    {
        var page = PageFor();

        RunWithChangeWhileSuspended(() => Call(page, "CheckSignOutAgain"), () => { });

        Assert.Null(Field<string>(page, "signOutPlan"));
        Assert.Equal(
            (false, SecondSignOutText.NotDisabled(Account.UserPrincipalName)),
            Field<(bool success, string message)?>(page, "operationResult")!.Value);
        Assert.Equal(["GET user"], _graphCalls);
    }

    // ---- the page --------------------------------------------------------------------------------------

    [Fact]
    public void ThePage_AfterASyncedAccountsDisable_ShowsNoGreenBanner_StatesTheWindow_AndOffersTheSecondSignOut()
    {
        var page = PageFor();

        RunWithChangeWhileSuspended(() => Call(page, "ExecuteDisable"), () => { });

        Assert.Null(Field<(bool success, string message)?>(page, "operationResult"));
        var notice = Field<string>(page, "secondSignOutNotice");
        Assert.Equal(
            $"Account {Account.DisplayName} is disabled on-premises. NOT COMPLETE in the cloud: {SecondSignOutText.Owed} Security team notified of the disable and the sign-out it leaves owed.",
            notice);
        Assert.Contains(SecondSignOutText.Window, notice, StringComparison.Ordinal);

        // The control, used before the sync: it signs the account out now, shows no green banner, and stays owed.
        // The button's check reads the state; the confirmed run reads it again and sends the revoke.
        _graphCalls.Clear();
        SignOutAgainOn(page);

        Assert.Null(Field<(bool success, string message)?>(page, "operationResult"));
        Assert.Equal(
            $"{SecondSignOutText.SignedOutNowStillOwed(Account.UserPrincipalName, synced: true)} Security team notified of this sign-out.",
            Field<string>(page, "secondSignOutNotice"));
        Assert.Equal(["GET user", "GET user", "POST revokeSignInSessions"], _graphCalls);
        Assert.False(Field<bool>(page, "secondSignOutDone"));

        // Once the cloud shows it disabled, the sign-out is done and the notice goes.
        _cloudEnabled = false;
        SignOutAgainOn(page);

        var answer = Field<(bool success, string message)?>(page, "operationResult");
        Assert.True(answer!.Value.success);
        Assert.Equal($"{SecondSignOutText.Done(Account.UserPrincipalName)} Security team notified of this sign-out.", answer.Value.message);
        Assert.Null(Field<string>(page, "secondSignOutNotice"));
        Assert.True(Field<bool>(page, "secondSignOutDone"));
    }

    [Fact]
    public void ThePage_AfterTheDisableOfAnAccountWhoseCloudAccountIsNotSynced_ShowsTheGreenBanner_NoWindow_AndThatItWasMatchedByName()
    {
        _synced = false;
        var page = PageFor();

        RunWithChangeWhileSuspended(() => Call(page, "ExecuteDisable"), () => { });

        var banner = Field<(bool success, string message)?>(page, "operationResult");
        Assert.True(banner!.Value.success);
        Assert.Equal(
            $"Account {Account.DisplayName} has been disabled. {MatchedAndIncluded} Security team notified of the disable.",
            banner.Value.message);
        Assert.Null(Field<string>(page, "secondSignOutNotice"));
        Assert.Null(Field<string>(page, "cloudNotice"));
    }

    [Fact]
    public async Task ThePage_AfterADisableThatLeftACloudAccountUntouched_ShowsAWarning_NeitherGreenNorRed_WithWhatToDo()
    {
        _cloudSid = AnotherSid;
        var page = PageFor();

        RunWithChangeWhileSuspended(() => Call(page, "ExecuteDisable"), () => { });

        Assert.Null(Field<(bool success, string message)?>(page, "operationResult"));
        Assert.Equal(
            $"{CloudLookupText.Incomplete(CloudLookupText.AnotherAccounts)} Security team notified of the disable.",
            Field<string>(page, "cloudNotice"));
        Assert.Contains(CloudLookupText.WhatToDoNotTouched, Field<string>(page, "cloudNotice"), StringComparison.Ordinal);

        var html = await Drawn(page);
        Assert.Contains("Disabled on-premises. Nothing was written in the cloud.", html, StringComparison.Ordinal);
        Assert.DoesNotContain("Account disabled successfully.", html, StringComparison.Ordinal);
        Assert.DoesNotContain("Operation failed or partially completed.", html, StringComparison.Ordinal);
        Assert.DoesNotMatch(SignOutAgainButton, html);

        // A new operation clears it.
        _ = Call(page, "ResetForm");
        Assert.Null(Field<string>(page, "cloudNotice"));
    }

    // ---- no exit of the write is without its audit row ---------------------------------------------------

    [Theory]
    [InlineData("CheckSignOutAgain", "EmergencyDisable_SecondSignOut_Refused")]
    [InlineData("SignOutAgain", "EmergencyDisable_SecondSignOut_Refused")]
    [InlineData("ExecuteDisable", "EmergencyDisable_Refused")]
    public void ThePagesOwnAuthorizationRefusal_IsRefusedBeforeTheService_AndRecordedAsTheServicesRefusalsAre(string handler, string action)
    {
        _cloudEnabled = false;
        var page = PageFor(authorized: false);
        SetField(page, "signOutPlan", "a confirmation staged before access was removed");

        RunWithChangeWhileSuspended(() => Call(page, handler), () => { });

        Assert.Equal((false, "Authorization denied."), Field<(bool success, string message)?>(page, "operationResult")!.Value);
        Assert.Empty(_graphCalls);
        Assert.Empty(_directoryCalls);

        var row = Assert.Single(AuditRows(_h.Root));
        Assert.Equal(action, Text(row, "action"));
        Assert.Equal("Failed", Text(row, "result"));
        Assert.Equal(Account.UserPrincipalName, Text(row, "target"));
        Assert.Equal(Ticket, Text(row, "ticket"));
        Assert.Equal("Authorization denied.", Text(row, "error"));
        Assert.Equal("Authorization", Text(row, "refusedAt"));
        Assert.False(row.GetProperty("mutationAttempted").GetBoolean());
    }

    [Theory]
    [InlineData("CheckSignOutAgain", "EmergencyDisable_SecondSignOut_Refused")]
    [InlineData("SignOutAgain", "EmergencyDisable_SecondSignOut_Refused")]
    [InlineData("ExecuteDisable", "EmergencyDisable_Refused")]
    public void AnAuthorizationCheckThatThrows_IsARecordedRefusal_NotAnErrorWithNoRow(string handler, string action)
    {
        _cloudEnabled = false;
        var page = PageFor(authorizationThrows: new InvalidOperationException("The authorization service did not answer."));
        SetField(page, "signOutPlan", "a confirmation staged before the service stopped answering");

        RunWithChangeWhileSuspended(() => Call(page, handler), () => { });

        // An ask that could not be made is said as that - never as a denial - and recorded as it is said.
        Assert.Equal(
            (false, AuthorizationRecheck.UnreadableNothingWritten), Field<(bool success, string message)?>(page, "operationResult")!.Value);
        Assert.Empty(_graphCalls);
        var row = Assert.Single(AuditRows(_h.Root));
        Assert.Equal(action, Text(row, "action"));
        Assert.Equal(AuthorizationRecheck.UnreadableNothingWritten, Text(row, "error"));
        Assert.Equal("Authorization", Text(row, "refusedAt"));
    }

    [Fact]
    public void AClickWithNoTicket_IsRefusedByTheServiceWithItsRow_NotDroppedSilentlyByThePage()
    {
        // The button is disabled without a ticket; this is the click that arrives anyway.
        _cloudEnabled = false;
        var page = PageFor();
        SetField(page, "ticketNumber", "");

        RunWithChangeWhileSuspended(() => Call(page, "CheckSignOutAgain"), () => { });

        var said = SelfGrantRefusalRecord.TicketRefused(TicketGate.RequiredMessage);
        Assert.Equal((false, said), Field<(bool success, string message)?>(page, "operationResult")!.Value);
        Assert.Empty(_graphCalls);
        var row = Assert.Single(AuditRows(_h.Root));
        Assert.Equal("EmergencyDisable_SecondSignOut_Refused", Text(row, "action"));
        Assert.Equal("TicketValidation", Text(row, "refusedAt"));
        Assert.Equal(said, Text(row, "error"));
    }

    [Fact]
    public async Task AProtectionCheckThatThrows_IsARecordedRefusal_AndNothingIsSent()
    {
        _cloudEnabled = false;
        _protectionThrows = new InvalidOperationException("The protection store is locked.");

        var result = await SignOutAsShown(Account);

        Assert.Equal(SecondSignOutOutcome.Refused, result.Outcome);
        Assert.Equal(
            $"Sign out again for {Account.UserPrincipalName} stopped on an error at ProtectedPrincipalCheck: The protection store is locked. Nothing was sent, so no session was ended by this run; the sign-out is still owed.",
            result.Message);
        Assert.Empty(_graphCalls);

        var row = Assert.Single(AuditRows(_h.Root));
        Assert.Equal("EmergencyDisable_SecondSignOut_Refused", Text(row, "action"));
        Assert.Equal("ProtectedPrincipalCheck", Text(row, "refusedAt"));
        Assert.Equal(result.Message, Text(row, "error"));
        Assert.False(row.GetProperty("mutationAttempted").GetBoolean());
        Assert.Empty(Mails());
    }

    [Fact]
    public void ASignOutDoneBeforeADisable_DoesNotMarkTheSignOutThatDisableLeavesOwedAsDone()
    {
        // An account looked up and signed out again - the cloud showed it disabled - and then, enabled once more,
        // disabled from the same page: the second run owes a sign-out of its own.
        _cloudEnabled = false;
        var page = PageFor();
        SignOutAgainOn(page);
        Assert.True(Field<bool>(page, "secondSignOutDone"));

        _cloudEnabled = true;
        RunWithChangeWhileSuspended(() => Call(page, "ExecuteDisable"), () => { });

        Assert.Equal(SecondSignOutState.Owed, Field<EmergencyDisableResult>(page, "disableResult")!.SecondSignOut);
        Assert.False(Field<bool>(page, "secondSignOutDone"));
        Assert.True(PageSaysASignOutIsOwed(page), "the disable's owed sign-out is shown as done, and its button is hidden");
        Assert.NotNull(Field<string>(page, "secondSignOutNotice"));
    }


    // ---- what the right-hand card offers, as it is drawn -------------------------------------------------

    [Fact]
    public async Task TheResultCard_OffersSignOutAgain_WhileADisableLeavesASignOutOwed_AndNotOnceItIsDone()
    {
        // A disable that owes one: the button is drawn, under the label the owed text names, and nothing says done.
        var page = PageFor();
        RunWithChangeWhileSuspended(() => Call(page, "ExecuteDisable"), () => { });

        var owed = await Drawn(page);
        Assert.Single(SignOutAgainButton.Matches(owed));
        Assert.Contains("Disabled on-premises. Not complete in the cloud.", owed, StringComparison.Ordinal);
        Assert.DoesNotContain("Second sign-out done.", owed, StringComparison.Ordinal);
        Assert.Empty(DisableButton.Matches(owed));
        Assert.Contains(SecondSignOutText.Control, SecondSignOutText.Owed, StringComparison.Ordinal);

        // Its button pressed: the card is the confirmation, saying what confirming will do, and nothing else to press but Cancel.
        RunWithChangeWhileSuspended(() => Call(page, "CheckSignOutAgain"), () => { });

        var staged = await Drawn(page);
        Assert.Single(ConfirmSignOutButton.Matches(staged));
        Assert.Contains(
            SecondSignOutText.WillDo(SignOutPlanKind.SignOutNowStillOwed, Account.UserPrincipalName, synced: true), staged, StringComparison.Ordinal);
        Assert.Empty(SignOutAgainButton.Matches(staged));

        // Confirmed before the sync: signed out now and still owed, so the button is back and nothing says done.
        RunWithChangeWhileSuspended(() => Call(page, "SignOutAgain"), () => { });

        var stillOwed = await Drawn(page);
        Assert.Single(SignOutAgainButton.Matches(stillOwed));
        Assert.Empty(ConfirmSignOutButton.Matches(stillOwed));
        Assert.DoesNotContain("Second sign-out done.", stillOwed, StringComparison.Ordinal);

        // Done, once the cloud shows the account disabled: the button goes, and the card says so.
        _cloudEnabled = false;
        SignOutAgainOn(page);

        var done = await Drawn(page);
        Assert.Empty(SignOutAgainButton.Matches(done));
        Assert.Contains("Second sign-out done.", done, StringComparison.Ordinal);
    }

    [Fact]
    public async Task TheResultCard_OffersNoSignOut_AfterADisableThatOwesNone()
    {
        _synced = false;
        var page = PageFor();
        RunWithChangeWhileSuspended(() => Call(page, "ExecuteDisable"), () => { });

        var drawn = await Drawn(page);

        Assert.Contains("Account disabled successfully.", drawn, StringComparison.Ordinal);
        Assert.Empty(SignOutAgainButton.Matches(drawn));
        Assert.DoesNotContain("Second sign-out done.", drawn, StringComparison.Ordinal);
    }

    [Fact]
    public async Task TheResultCard_OfADisableWhoseOwnSignOutWasNotMade_OffersSignOutAgain_BesideTheFailure()
    {
        _revokeAnswers = false;
        var page = PageFor();
        RunWithChangeWhileSuspended(() => Call(page, "ExecuteDisable"), () => { });

        var drawn = await Drawn(page);

        Assert.Contains("Operation failed or partially completed.", drawn, StringComparison.Ordinal);
        Assert.Single(SignOutAgainButton.Matches(drawn));
        Assert.Contains("refresh tokens and session cookies are still valid", drawn, StringComparison.Ordinal);
    }

    [Fact]
    public async Task TheConfirmCard_OffersTheDisableAndSignOutAgain_AndItsBoxPromisesNoImmediateLockOut()
    {
        // An account just looked up: nothing has run.
        var drawn = await Drawn(PageFor());

        Assert.Single(DisableButton.Matches(drawn));
        Assert.Single(SignOutAgainButton.Matches(drawn));
        Assert.Contains(
            $"I understand this disables <strong>{Account.DisplayName}</strong> on-premises at once, and does in the cloud what is listed above and nothing else",
            drawn, StringComparison.Ordinal);
        Assert.DoesNotContain("lock out", drawn, StringComparison.OrdinalIgnoreCase);
    }

    // ---- the handlers hold what was submitted, and run once -----------------------------------------------

    [Theory]
    [InlineData("CheckSignOutAgain", "Checking Alex Doe before signing out")]
    [InlineData("SignOutAgain", "Signing out Alex Doe again")]
    public void ALookupOrAKeystrokeLandingInTheYield_LeavesTheSignOutOnTheAccountAndTicketSubmitted(string handler, string label)
    {
        // The confirm finds the cloud account disabled and signs it out; the check finds an account that is not disabled
        // and refuses. Either way the run leaves one row, and it names what was submitted.
        _cloudEnabled = handler != "SignOutAgain";
        var page = PageFor();
        SetField(page, "signOutPlan", "what confirming will do");
        SetField(page, "signOutShown", Field<CloudLookup>(page, "cloudShown"));

        RunWithChangeWhileSuspended(() => Call(page, handler), () =>
        {
            // A lookup's BeginNewOperation, which clears the account and the ticket - or a keystroke in the ticket box.
            SetField(page, "resolvedPrincipal", null);
            SetField(page, "ticketNumber", "INC9999");
        });

        Assert.Equal(label, Assert.Single(_progress.Handles).Label);
        var row = Assert.Single(AuditRows(_h.Root));
        Assert.Equal(handler == "SignOutAgain" ? "EmergencyDisable_SecondSignOut" : "EmergencyDisable_SecondSignOut_Refused", Text(row, "action"));
        Assert.Equal(Account.UserPrincipalName, Text(row, "target"));
        Assert.Equal(Ticket, Text(row, "ticket"));
    }

    [Theory]
    [InlineData("CheckSignOutAgain", "SignOutAgain")]
    [InlineData("SignOutAgain", "CheckSignOutAgain")]
    public void ASecondClickWhileASignOutRuns_IsIgnored_NotRunBesideIt(string handler, string theOther)
    {
        _cloudEnabled = false;
        var page = PageFor();
        SetField(page, "signOutPlan", "what confirming will do");
        SetField(page, "signOutShown", Field<CloudLookup>(page, "cloudShown"));

        RunWithChangeWhileSuspended(() => Call(page, handler), () =>
        {
            // Clicks the browser sent before the disabled buttons rendered: the same button, and the other of the pair.
            var second = Call(page, handler);
            Assert.True(second.IsCompleted, $"a second {handler} during one started another");
            SetField(page, "signOutPlan", "what confirming will do");
            var other = Call(page, theOther);
            Assert.True(other.IsCompleted, $"{theOther} ran beside {handler}");
        });

        Assert.Single(_progress.Handles);

        // One run's asks: the page's, the service's at the protection check, and - for the confirmed run - the revoke's.
        Assert.Equal(handler == "SignOutAgain" ? 3 : 2, _authorization.ReceivedCalls().Count());
        string[] sent = handler == "SignOutAgain" ? ["GET user", "POST revokeSignInSessions", "GET user"] : ["GET user"];
        Assert.Equal(sent, _graphCalls);
    }

    [Fact]
    public async Task NewOperation_IsIgnoredWhileARunIsInFlight_AndItsButtonIsDrawnDisabledThen()
    {
        // A sign-out started from the result of a disable; New Operation is clicked while it runs.
        _cloudEnabled = false;
        var page = PageFor();
        SetField(page, "signOutPlan", "what confirming will do");
        SetField(page, "signOutShown", Field<CloudLookup>(page, "cloudShown"));
        SetField(page, "disableResult", new EmergencyDisableResult(true, null, null, []));

        RunWithChangeWhileSuspended(() => Call(page, "SignOutAgain"), () => _ = Call(page, "ResetForm"));

        // The page was not cleared under the run: the account is still there, and the run's banner is about it.
        Assert.Equal(Account, Field<ResolvedDirectoryPrincipal>(page, "resolvedPrincipal"));
        Assert.True(Field<(bool success, string message)?>(page, "operationResult")!.Value.success);

        // While a run is in flight the button is drawn disabled, as every button of the page's own is then - all but
        // the banner's dismiss, which starts nothing.
        SetField(page, "isDisabling", true);
        var whileItRuns = await Drawn(page);
        Assert.Matches(@"<button[^>]*disabled[^>]*>\s*New Operation\s*</button>", whileItRuns);
        Assert.All(
            System.Text.RegularExpressions.Regex.Matches(whileItRuns, @"<button[^>]*>").Select(match => match.Value)
                .Where(button => !button.Contains("btn-close", StringComparison.Ordinal)),
            button => Assert.Contains("disabled", button, StringComparison.Ordinal));
        SetField(page, "isDisabling", false);

        // Once nothing runs, the button does what it says.
        _ = Call(page, "ResetForm");
        Assert.Null(Field<ResolvedDirectoryPrincipal>(page, "resolvedPrincipal"));
    }

    // ---- a protected account, for an operator who may service it ------------------------------------------

    [Fact]
    public async Task AProtectedAccount_IsSignedOutForAnAuthorisedServicer_AndTheRowCarriesWhoAuthorisedIt()
    {
        const string servicerGroup = "S-1-5-21-1-2-3-4001";
        _servicerGroup = servicerGroup;
        _protection = ProtectedPrincipalResult.Protected("listed as a protected user", "user:alex");
        _cloudEnabled = false;
        var servicer = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.Role, servicerGroup)], "TestAuth"));
        var service = Service();

        // The check passes the same gate, and stages; the run signs out, and its row says who permitted it.
        var check = await service.CheckSignOutAgainAsync(Account, Ticket, Operator, "10.0.0.1", EmergencyDisablePermission.Granting(servicer));
        var result = await SignOutAsShown(Account, with: service, actingUser: servicer);

        Assert.Equal(SecondSignOutOutcome.AwaitingConfirmation, check.Outcome);
        Assert.True(result.Done);
        Assert.Equal(["GET user", "GET user", "POST revokeSignInSessions", "GET user"], _graphCalls);

        var row = Assert.Single(AuditRows(_h.Root));
        Assert.Equal("EmergencyDisable_SecondSignOut", Text(row, "action"));
        Assert.Equal("Success", Text(row, "result"));
        var note = Text(row, ProtectedPrincipalServicing.AuditKey);
        Assert.NotNull(note);
        Assert.Contains("matched rules: user:alex", note, StringComparison.Ordinal);
        Assert.Contains(servicerGroup, note, StringComparison.Ordinal);

        // The same account, for an operator in no servicer group: refused, as the disable refuses it.
        var refused = await SignOutAsShown(Account, with: service, actingUser: new ClaimsPrincipal(new ClaimsIdentity()));

        Assert.Equal(SecondSignOutOutcome.Refused, refused.Outcome);
        Assert.Equal("Target is a protected principal: listed as a protected user", refused.Message);
        Assert.Equal(["GET user", "GET user", "POST revokeSignInSessions", "GET user"], _graphCalls);
    }

    private const string WhenToSignOutAgain =
        "Use Sign out again when the result says to: at once if it says NOW, and after the next directory sync for a synced account";

    [Theory]
    [InlineData(true, "The configured recipients are notified of every run that writes.")]
    [InlineData(false, "NO security-team recipient is configured: tell the security team; configured administrators are told.")]
    public async Task ThePagesTopNote_AsItIsDrawn_IsThreeShortSentences_AndSaysWhenToSignOutAgain(bool recipientConfigured, string ending)
    {
        if (!recipientConfigured)
        {
            _h.ModuleConfig.SaveModuleConfig("EmergencyDisable", new Dictionary<string, string>
            {
                ["DelineaSecretId"] = "7",
                ["GraphDelineaSecretId"] = "42",
            });
        }

        var html = System.Net.WebUtility.HtmlDecode(await Drawn(PageFor()));

        // The note as an operator reads it, with either ending: three sentences, under 350 characters.
        var note = System.Text.RegularExpressions.Regex.Match(
            html, @"<strong>High-Impact Operation:</strong>\s*(?<said>.*?)\s*</small>", System.Text.RegularExpressions.RegexOptions.Singleline);
        Assert.True(note.Success, "The page draws no High-Impact Operation note.");
        var whole = "High-Impact Operation: " + note.Groups["said"].Value;
        Assert.True(whole.Length < 350, $"The page note is {whole.Length} characters.");
        Assert.Equal(3, whole.Split(". ").Length);
        Assert.Contains($"audited. {WhenToSignOutAgain}. ", whole, StringComparison.Ordinal);
        // A revoke is promised only for a cloud account the run includes - one left out, or unread, is not signed out.
        Assert.Contains("and revokes an included cloud account's sessions", whole, StringComparison.Ordinal);
        Assert.DoesNotContain("revokes its sessions", whole, StringComparison.Ordinal);
        Assert.EndsWith(ending, whole, StringComparison.Ordinal);
    }

    [Fact]
    public async Task TheInstructions_AsTheyAreDrawn_SayToSignOutAgainWhenTheResultSaysTo_NowAsWellAsAfterTheSync()
    {
        // Before any account is looked up the card shows the instructions.
        var page = PageFor();
        SetField(page, "resolvedPrincipal", null);

        var html = await Drawn(page);

        Assert.Contains($"5. {WhenToSignOutAgain}", html, StringComparison.Ordinal);
        Assert.DoesNotContain("sign out again after the next directory sync", html, StringComparison.Ordinal);

        // What the result says, when it says NOW, is the word the note and the instructions point at.
        Assert.Contains("NOW", SecondSignOutText.For(SecondSignOutState.OwedNow, RevokeOutcome.Refused), StringComparison.Ordinal);
        Assert.Contains("NOW", SecondSignOutText.For(SecondSignOutState.OwedNowAndAfterSync, RevokeOutcome.Undetermined), StringComparison.Ordinal);
    }

    // ---- a write that ended in an error once it was sent is read back -----------------------------------

    private JsonElement ClosingRow() => Assert.Single(AuditRows(_h.Root), row => Text(row, "action") == "EmergencyDisable");

    /// <summary>The directory call that followed a write that timed out, its session's import left out.</summary>
    private string AfterTheWriteThatTimedOut() =>
        _directoryCalls.Skip(_directoryCalls.IndexOf("Attempted") + 1).FirstOrDefault(call => !call.StartsWith("Import-Module|", StringComparison.Ordinal)) ?? "";

    [Fact]
    public async Task AnOnPremisesDisableThatEndedInAnError_AndIsFoundInPlace_IsMade_WithTheErrorKept()
    {
        // The directory session times out on the disable, and the disable is in the directory all the same.
        _disableEndsInAnError = "made";

        var result = await DisableAsShown(Account);

        Assert.Equal(
            new DisableStepResult("DisableAD", "OK", $"Found in place after an error: the account is disabled on-premises. The error: {TimedOut}."),
            Assert.Single(result.Steps, step => step.Step == "DisableAD"));
        Assert.Equal($"Get-ADUser|{Account.ObjectGuid}", AfterTheWriteThatTimedOut());

        // Made is made for all that follows from it: the run is the success it would have been, and the synced
        // cloud account, still enabled, is owed its second sign-out.
        Assert.True(result.Success);
        Assert.Equal(SecondSignOutState.Owed, result.SecondSignOut);
        Assert.Equal("Success", Text(ClosingRow(), "result"));
        Assert.All(Mails(), mail =>
        {
            Assert.StartsWith("OK - Found in place after an error: ", mail.Details["DisableAD"], StringComparison.Ordinal);
            Assert.StartsWith("DISABLED WITHOUT LOCKDOWN", mail.Details["Lockdown"], StringComparison.Ordinal);
        });
    }

    [Fact]
    public async Task AnOnPremisesDisableThatEndedInAnError_AndIsNotInPlace_Failed_AndSaysWhatTheReadShowed()
    {
        _disableEndsInAnError = "not made";

        var result = await DisableAsShown(Account);

        Assert.Equal(
            new DisableStepResult("DisableAD", "FAILED", $"{TimedOut}. Read back after the error: the account is still enabled on-premises."),
            Assert.Single(result.Steps, step => step.Step == "DisableAD"));
        Assert.Equal($"Get-ADUser|{Account.ObjectGuid}", AfterTheWriteThatTimedOut());
        Assert.False(result.Success);
        Assert.Equal(SecondSignOutState.NotNeeded, result.SecondSignOut);
        Assert.Equal("Failed", Text(ClosingRow(), "result"));
    }

    [Theory]
    [InlineData("made")]
    [InlineData("not made")]
    public async Task AnOnPremisesDisableThatEndedInAnError_AndCannotBeReadBack_IsNotConfirmed_NeitherMadeNorFailed(string inTheDirectory)
    {
        // Whichever it is in the directory, the run cannot know: the read that would say is not answered.
        ConfigureTheLockdownOu();
        _disableEndsInAnError = inTheDirectory;
        _readBackCannotBeMade = true;

        var result = await DisableAsShown(Account, lockdown: true);

        var disable = Assert.Single(result.Steps, step => step.Step == "DisableAD");
        Assert.Equal(
            new DisableStepResult("DisableAD", "NOT CONFIRMED",
                $"{TimedOut}. Whether the account was disabled on-premises is NOT confirmed: it could not be read back (The server is not operational). "
                + "Check the account on-premises, and run the disable again if it is still enabled."),
            disable);
        Assert.Equal("table-warning", EmergencyDisableService.RowClassFor(disable.Status));

        // Possibly still enabled: it is not moved to the lockdown OU, and the row says why.
        Assert.DoesNotContain(_directoryCalls, call => call.StartsWith("Move-ADObject|", StringComparison.Ordinal));
        Assert.Equal(
            new DisableStepResult("LockdownMove", "SKIPPED", "Whether the AD disable was made is not confirmed; the account was not moved."),
            Assert.Single(result.Steps, step => step.Step == "LockdownMove"));

        // Possibly disabled: the cloud account, still enabled, is owed its second sign-out, and what is owed
        // says what is not confirmed.
        Assert.Equal(SecondSignOutState.Owed, result.SecondSignOut);
        Assert.Equal($"{SecondSignOutText.Owed} {SecondSignOutText.OnPremisesDisableNotConfirmed}", result.Steps[^1].Detail);
        var owedRow = Assert.Single(AuditRows(_h.Root), row => Text(row, "action") == "EmergencyDisable_SecondSignOutOwed");
        Assert.EndsWith(SecondSignOutText.OnPremisesDisableNotConfirmed, Text(owedRow, "error"), StringComparison.Ordinal);

        // The run is not a success and not a failure that is known: nothing says the account is disabled, and
        // nothing says it is not.
        Assert.False(result.Success);
        Assert.Equal(
            "Whether these steps were made could not be confirmed: DisableAD. No step that the run's result depends on failed. "
            + "The account was NOT moved to the lockdown OU, because its disable is not confirmed. "
            + "Review the step details, check the account, and run the disable again for what is not in place.",
            result.Error);
        Assert.Equal("Undetermined", Text(ClosingRow(), "result"));
        Assert.Equal("Undetermined", Text(CompletionOf(ClosingRow()), "result"));
        Assert.All(Mails(), mail =>
        {
            Assert.Equal(new ModuleNoticeState("NOT CONFIRMED - CHECK THE ACCOUNT - SECOND SIGN-OUT OWED"), mail.State);
            Assert.Equal(
                "DISABLE NOT CONFIRMED ON-PREMISES - the on-premises disable ended in an error and the account could not be read back; "
                + "it was not moved to the lockdown OU. Check the account: manual follow-up required.",
                mail.Details["Lockdown"]);
            Assert.StartsWith("NOT CONFIRMED - ", mail.Details["DisableAD"], StringComparison.Ordinal);
            Assert.Equal(
                "SKIPPED - Skipped: user is synced from on-prem AD; accountEnabled is on-prem mastered. Whether the on-premises disable was "
                + "made is NOT confirmed, so whether the next directory sync disables the account in Entra is not known.",
                mail.Details["DisableEntra"]);
            Assert.Equal(result.Error, mail.Error);
        });
    }

    [Fact]
    public void ThePage_AfterADisableWhoseOnPremisesDisableIsNotConfirmed_SaysNeitherDisabledNorNotDisabled()
    {
        _disableEndsInAnError = "made";
        _readBackCannotBeMade = true;
        var page = PageFor();

        RunWithChangeWhileSuspended(() => Call(page, "ExecuteDisable"), () => { });

        var notice = Field<string>(page, "secondSignOutNotice")!;
        Assert.StartsWith(
            $"Whether account Alex Doe was disabled on-premises is NOT confirmed. NOT COMPLETE in the cloud: {SecondSignOutText.Owed} {SecondSignOutText.CheckOnPremises}",
            notice, StringComparison.Ordinal);
        Assert.DoesNotContain("Account Alex Doe is", notice, StringComparison.Ordinal);
        Assert.True(PageSaysASignOutIsOwed(page));
    }

    [Fact]
    public async Task ARunWithAStepThatFailed_BesideOneThatIsNotConfirmed_IsAFailure_AndSaysBoth()
    {
        _disableEndsInAnError = "made";
        _readBackCannotBeMade = true;
        _directoryRefusesThePasswordReset = true;

        var result = await DisableAsShown(Account);

        Assert.Equal("NOT CONFIRMED", Assert.Single(result.Steps, step => step.Step == "DisableAD").Status);
        Assert.Equal(new DisableStepResult("ResetPassword", "FAILED", "Access is denied."), Assert.Single(result.Steps, step => step.Step == "ResetPassword"));
        Assert.Equal(
            "One or more steps failed or were not made, and whether these were made could not be confirmed: DisableAD. "
            + "Review step details and escalate for manual follow-up.",
            result.Error);
        Assert.Equal("Failed", Text(ClosingRow(), "result"));
        Assert.All(Mails(), mail => Assert.Equal(new ModuleNoticeState("FAILED - SECOND SIGN-OUT OWED", IsFailure: true), mail.State));
    }

    [Fact]
    public async Task ALockdownMoveThatEndedInAnError_AndIsFoundInPlace_IsMade_AndItsBreadcrumbIsWritten()
    {
        ConfigureTheLockdownOu();
        _moveEndsInAnError = "made";

        var result = await DisableAsShown(Account, lockdown: true);

        Assert.Equal(
            new DisableStepResult("LockdownMove", "OK", $"Found in place after an error: the account is in {LockdownOu}. The error: {TimedOut}."),
            Assert.Single(result.Steps, step => step.Step == "LockdownMove"));
        Assert.Equal($"Get-ADUser|{Account.ObjectGuid}", AfterTheWriteThatTimedOut());

        // The move is made, so its breadcrumb is written - by the account's GUID, its name having changed - and
        // the account is handed back under the name it has now.
        Assert.Equal("OK", Assert.Single(result.Steps, step => step.Step == "LockdownStamp").Status);
        Assert.Contains(StampSent, _directoryCalls);
        Assert.True(result.Success);
        Assert.Equal(Account with { DistinguishedName = InTheLockdownOu }, result.Target);
        Assert.Equal("Moved", Text(ClosingRow(), "lockdownOutcome"));
    }

    [Fact]
    public async Task ALockdownMoveThatEndedInAnError_AndIsNotYetInPlace_IsNotConfirmed_AndSaysWhereTheAccountIs()
    {
        ConfigureTheLockdownOu();
        _moveEndsInAnError = "not made";

        var result = await DisableAsShown(Account, lockdown: true);

        // One read straight after a move whose answer was lost: the move may still finish, so "not there yet" is said
        // as what was observed, and neither made nor failed.
        Assert.Equal(
            new DisableStepResult("LockdownMove", "NOT CONFIRMED",
                $"{TimedOut}. Read back after the error: the account is not yet in the lockdown OU - it is at {Account.DistinguishedName}. "
                + "Whether it was moved is NOT confirmed: the move that was sent may still finish. "
                + "Check where the account is: outside the lockdown OU it may still be re-enabled through routine delegation."),
            Assert.Single(result.Steps, step => step.Step == "LockdownMove"));
        Assert.DoesNotContain(result.Steps, step => step.Step == "LockdownStamp");
        Assert.False(result.Success);
        Assert.Equal(Account, result.Target);
        Assert.Equal("Undetermined", Text(ClosingRow(), "result"));
        Assert.Equal("NotConfirmed", Text(ClosingRow(), "lockdownOutcome"));
    }

    [Theory]
    [InlineData("made")]
    [InlineData("not made")]
    public async Task ALockdownMoveThatEndedInAnError_AndCannotBeReadBack_IsNotConfirmed_AndTheRunIsFiledAsNotKnown(string inTheDirectory)
    {
        ConfigureTheLockdownOu();
        _moveEndsInAnError = inTheDirectory;
        _readBackCannotBeMade = true;

        var result = await DisableAsShown(Account, lockdown: true);

        Assert.Equal(
            new DisableStepResult("LockdownMove", "NOT CONFIRMED",
                $"{TimedOut}. Whether the account was moved to the lockdown OU is NOT confirmed: it could not be read back (The server is not operational). "
                + "Check where the account is: outside the lockdown OU it may still be re-enabled through routine delegation."),
            Assert.Single(result.Steps, step => step.Step == "LockdownMove"));
        Assert.DoesNotContain(result.Steps, step => step.Step == "LockdownStamp");

        // Every other step was made: the run is not a success, and not a failure that is known.
        Assert.False(result.Success);
        Assert.Equal(
            "Whether these steps were made could not be confirmed: LockdownMove. No step that the run's result depends on failed. "
            + "Review the step details, check the account, and run the disable again for what is not in place.",
            result.Error);
        var closing = ClosingRow();
        Assert.Equal("Undetermined", Text(closing, "result"));
        Assert.Equal("NotConfirmed", Text(closing, "lockdownOutcome"));
        Assert.All(Mails(), mail =>
        {
            Assert.Equal(new ModuleNoticeState("NOT CONFIRMED - CHECK THE ACCOUNT - SECOND SIGN-OUT OWED"), mail.State);
            Assert.StartsWith("DISABLED - LOCKDOWN NOT CONFIRMED - ", mail.Details["Lockdown"], StringComparison.Ordinal);
            Assert.StartsWith("NOT CONFIRMED - ", mail.Details["LockdownMove"], StringComparison.Ordinal);
            Assert.Equal(result.Error, mail.Error);
        });

        // Where the account is now is not known, so it is handed back as it was: what reads it next goes by its GUID.
        Assert.Equal(Account, result.Target);
    }

    [Fact]
    public async Task APasswordResetTheDirectoryDidNotAnswer_IsNotConfirmed_AndNothingIsReadBackForIt()
    {
        _passwordResetIsNotAnswered = true;

        var result = await DisableAsShown(Account);

        Assert.Equal(
            new DisableStepResult("ResetPassword", "NOT CONFIRMED",
                $"{TimedOut}. The directory did not answer the password reset, and a reset cannot be read back: whether the password was reset "
                + "is NOT confirmed. Run the disable again to reset it."),
            Assert.Single(result.Steps, step => step.Step == "ResetPassword"));
        Assert.NotEqual($"Get-ADUser|{Account.ObjectGuid}", AfterTheWriteThatTimedOut());
        Assert.False(result.Success);
        Assert.Equal(
            "Whether these steps were made could not be confirmed: ResetPassword. No step that the run's result depends on failed. "
            + "Review the step details, check the account, and run the disable again for what is not in place.",
            result.Error);
        Assert.Equal("Undetermined", Text(ClosingRow(), "result"));
    }

    [Fact]
    public async Task APasswordResetTheDirectoryAnsweredWithARefusal_Failed()
    {
        _directoryRefusesThePasswordReset = true;

        var result = await DisableAsShown(Account);

        Assert.Equal(new DisableStepResult("ResetPassword", "FAILED", "Access is denied."), Assert.Single(result.Steps, step => step.Step == "ResetPassword"));
        Assert.Equal("One or more steps failed. Review step details and escalate for manual follow-up.", result.Error);
        Assert.Equal("Failed", Text(ClosingRow(), "result"));
    }

    [Theory]
    // Whether no answer came back (or a 503 did), whether the disable is in the tenant all the same, and whether the
    // read that looks for it is answered.
    // One read after a lost answer is an observation, never the write's outcome: found disabled or still enabled, the
    // disable stays NOT CONFIRMED and the sign-out stays owed.
    [InlineData(true, true, true, "NOT CONFIRMED", SecondSignOutState.Owed)]
    [InlineData(false, true, true, "NOT CONFIRMED", SecondSignOutState.Owed)]
    [InlineData(true, false, true, "NOT CONFIRMED", SecondSignOutState.Owed)]
    [InlineData(false, false, true, "NOT CONFIRMED", SecondSignOutState.Owed)]
    [InlineData(true, true, false, "NOT CONFIRMED", SecondSignOutState.Owed)]
    [InlineData(false, false, false, "NOT CONFIRMED", SecondSignOutState.Owed)]
    public async Task ACloudDisableThatWasSentAndNotAnsweredWithARefusal_IsReadBackByTheObjectsId(
        bool noAnswer, bool made, bool readBackAnswered, string status, SecondSignOutState owed)
    {
        // Not synced: the run disables the cloud account itself.
        _synced = false;
        _cloudDisableConnectionDrops = noAnswer;
        if (!noAnswer)
            _cloudDisableStatus = HttpStatusCode.ServiceUnavailable;
        _cloudDisableIsMadeAllTheSame = made;
        _cloudReadAfterTheDisableFails = !readBackAnswered;

        var result = await DisableAsShown(Account);

        var error = noAnswer ? "The connection was closed before an answer was received." : "Graph PATCH disable returned 503 ServiceUnavailable.";
        var said = !readBackAnswered
            ? $"{error} Whether the cloud account was disabled is NOT confirmed: it could not be read back (Graph API returned 503 reading user state). "
                + "Check it in Entra ID, and disable it there if it is still enabled."
            : made
                ? $"{error} Read back after the error: the cloud account was found disabled. That this run disabled it is NOT confirmed: "
                    + "one read can show a state from before the write. Check it in Entra ID, and disable it there if it is enabled."
                : $"{error} Read back after the error: the cloud account was found still enabled. Whether the disable failed is NOT confirmed: "
                    + "the write that was sent may still land. Check it in Entra ID, and disable it there if it is still enabled.";
        Assert.Equal(new DisableStepResult("DisableEntra", status, said), Assert.Single(result.Steps, step => step.Step == "DisableEntra"));

        // Read back by the object's id, straight after the disable; and the revoke is sent whatever it showed.
        var disable = _graphRequests.IndexOf($"PATCH /v1.0/users/{CloudId}");
        Assert.Equal(
            [$"GET /v1.0/users/{CloudId}", $"POST /v1.0/users/{CloudId}/revokeSignInSessions"],
            _graphRequests.Skip(disable + 1));

        Assert.Equal(owed, result.SecondSignOut);
        Assert.Equal(status == "OK", result.Success);
        Assert.Equal(status switch { "OK" => "Success", "FAILED" => "Failed", _ => "Undetermined" }, Text(ClosingRow(), "result"));
        // The run's trace operation completes as its closing row is filed.
        Assert.Equal(Text(ClosingRow(), "result"), Text(CompletionOf(ClosingRow()), "result"));

        if (status == "NOT CONFIRMED")
        {
            // Owed, on the cautious reading - and the account is not said to be still enabled, which is not known.
            var whatIsOwed = result.Steps[^1].Detail!;
            Assert.StartsWith(SecondSignOutText.NotSyncedDisableNotConfirmed, whatIsOwed, StringComparison.Ordinal);
            Assert.DoesNotContain("still ENABLED", whatIsOwed, StringComparison.Ordinal);
            Assert.Equal(
                "Whether these steps were made could not be confirmed: DisableEntra. No step that the run's result depends on failed. "
                + "Review the step details, check the account, and run the disable again for what is not in place.",
                result.Error);
            Assert.All(Mails(), mail =>
                Assert.Equal(new ModuleNoticeState("NOT CONFIRMED - CHECK THE ACCOUNT - SECOND SIGN-OUT OWED"), mail.State));
            Assert.Contains(
                SecondSignOutText.NotSyncedDisableNotConfirmed,
                SecondSignOutText.Headline(Account.DisplayName, result.SecondSignOut, result.Revoke, result.CloudSynced, cloudDisableNotConfirmed: true),
                StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task TheWritesOfADisable_LandWithTheValueTheyCarry_AtTheControllerLocatedForThem()
    {
        // Not synced: the run disables the cloud account itself, and the tenant holds what its PATCH said.
        _synced = false;
        ConfigureTheLockdownOu();

        var result = await DisableAsShown(Account, lockdown: true);

        Assert.True(result.Success, result.Error);
        Assert.False(_cloudEnabled);

        // Every on-premises write went to the located controller: none landed anywhere else.
        Assert.DoesNotContain(_directoryCalls, call => call.StartsWith("Elsewhere|", StringComparison.Ordinal));
        Assert.Contains(DisableSent, _directoryCalls);
        Assert.Contains(_directoryCalls, call => call.StartsWith("Move-ADObject|", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ACloudDisableEntraIdRefused_Failed_AndIsNotReadBack()
    {
        // A 4xx says the request was not carried out: there is nothing to look for.
        _synced = false;
        _cloudDisableStatus = HttpStatusCode.Forbidden;

        var result = await DisableAsShown(Account);

        Assert.Equal(
            new DisableStepResult("DisableEntra", "FAILED", "Graph PATCH disable returned 403 Forbidden."),
            Assert.Single(result.Steps, step => step.Step == "DisableEntra"));
        var disable = _graphRequests.IndexOf($"PATCH /v1.0/users/{CloudId}");
        Assert.Equal([$"POST /v1.0/users/{CloudId}/revokeSignInSessions"], _graphRequests.Skip(disable + 1));
    }

    [Theory]
    [InlineData(SecondSignOutState.NotNeeded, "NOT CONFIRMED - CHECK THE ACCOUNT")]
    [InlineData(SecondSignOutState.Owed, "NOT CONFIRMED - CHECK THE ACCOUNT - SECOND SIGN-OUT OWED")]
    [InlineData(SecondSignOutState.OwedNow, "NOT CONFIRMED - CHECK THE ACCOUNT - SIGN OUT AGAIN NOW")]
    [InlineData(SecondSignOutState.OwedNowAndAfterSync, "NOT CONFIRMED - CHECK THE ACCOUNT - SIGN OUT AGAIN NOW")]
    public void TheNoticeOfADisableWhoseOnlyDoubtIsAStepNotConfirmed_StatesThat_AndIsNotSentAsAFailure(SecondSignOutState owed, string stated)
    {
        Assert.Equal(
            new ModuleNoticeState(stated),
            EmergencyDisableService.DisableNoticeState(
                success: false, owed, RevokeOutcome.Revoked, revokeUnconfirmedOnly: false, cloud: CloudLookupKind.Bound, stepsUnconfirmedOnly: true));
    }

    [Fact]
    public void TheLineTheSecurityTeamReads_SaysNotConfirmed_ForADisableOrAMoveThatCouldNotBeReadBack()
    {
        Assert.Equal(
            "DISABLE NOT CONFIRMED ON-PREMISES - the on-premises disable ended in an error and the account could not be read back. "
            + "The operator did not request the lockdown move. Check the account: manual follow-up required.",
            EmergencyDisableService.LockdownSummary(
                requested: false, LockdownOutcome.NotRequested, LockdownStampOutcome.NotAttempted, disabledOnPremises: false, disableNotConfirmed: true));
        Assert.Equal(
            "DISABLED - LOCKDOWN NOT CONFIRMED - the move to the lockdown OU ended in an error and where the account is could not be read back. "
            + "Outside the lockdown OU it may still be re-enabled through routine delegation. Check where it is: manual follow-up required.",
            EmergencyDisableService.LockdownSummary(requested: true, LockdownOutcome.NotConfirmed, LockdownStampOutcome.NotAttempted));
    }

    // ---- stand-ins -------------------------------------------------------------------------------------

    /// <summary>
    /// One notice as it was handed to the mail service. <see cref="Success"/> is set for a plain success or failure,
    /// <see cref="State"/> for a notice sent with a stated outcome in their place - never both.
    /// </summary>
    private sealed record Mail(
        string Recipients, string Action, bool? Success, ModuleNoticeState? State, IReadOnlyDictionary<string, string> Details, string? Error);

    private List<Mail> Mails() =>
        _email.ReceivedCalls()
            .Where(call => call.GetMethodInfo().Name == nameof(EmailService.SendModuleNotificationAsync))
            .Select(call => call.GetArguments())
            .Select(a => new Mail((string)a[0]!, (string)a[3]!, a[4] as bool?, a[4] as ModuleNoticeState,
                (IReadOnlyDictionary<string, string>)a[6]!, (string?)a[7]))
            .ToList();

    /// <summary>Graph as these tests need it: the user's state, the revoke, the cloud disable. Each call is noted.</summary>
    private HttpResponseMessage? AnswerGraph(HttpRequestMessage request)
    {
        var path = request.RequestUri!.AbsolutePath;

        // The search of users by on-premises SID. A tenant lists the object that carries the SID asked for, if it holds one.
        if (request.Method == HttpMethod.Get && path == "/v1.0/users")
        {
            var asked = Uri.UnescapeDataString(request.RequestUri.Query);
            _sidSearches.Add(asked);
            _graphRequests.Add("SEARCH by SID");
            if (_sidSearchStatus is { } notAnswered)
                return new HttpResponseMessage(notAnswered);
            if (_sidSearchBody is { } body)
                return Json(body);
            var listed = _cloudExists && CloudSid is { } carried
                && asked.Contains($"onPremisesSecurityIdentifier eq '{carried}'", StringComparison.Ordinal);
            return Json(listed
                ? $$"""{"value":[{"id":"{{_cloudObjectId}}","onPremisesSecurityIdentifier":"{{CloudSid}}"}]}"""
                : """{"value":[]}""");
        }

        _graphPaths.Add($"{request.Method} {path}");
        _graphRequests.Add($"{request.Method} {path}");

        if (request.Method == HttpMethod.Post && path.EndsWith("/revokeSignInSessions", StringComparison.Ordinal))
        {
            _graphCalls.Add("POST revokeSignInSessions");
            if (_revokeSendFails is { } failure)
                throw failure;
            if (_revokeConnectionDrops)
                throw new HttpRequestException("The connection was closed before an answer was received.");
            if (_revokeStatus is { } status)
                return _revokeBody is { } given
                    ? new HttpResponseMessage(status) { Content = new StringContent(given, Encoding.UTF8, "application/json") }
                    : new HttpResponseMessage(status);
            if (_syncLandsRightAfterTheRevoke)
                _cloudEnabled = false;
            return _revokeAnswers ? Json("""{"value":true}""") : new HttpResponseMessage(HttpStatusCode.Forbidden);
        }

        if (request.Method == HttpMethod.Patch)
        {
            _graphCalls.Add("PATCH user");
            if (_cloudDisableNeverConnects)
                throw new HttpRequestException(HttpRequestError.ConnectionError, "No connection could be made.");
            _cloudDisableWasSent = true;

            // The tenant applies the value the PATCH carries - whatever it is - when the write lands.
            using var sent = JsonDocument.Parse(request.Content!.ReadAsStringAsync().GetAwaiter().GetResult());
            var accountEnabled = sent.RootElement.GetProperty("accountEnabled").GetBoolean();
            var lands = _cloudDisableIsMadeAllTheSame
                || (!_cloudDisableConnectionDrops && (_cloudDisableStatus is null || (int)_cloudDisableStatus < 300));
            if (lands)
                _cloudEnabled = accountEnabled;
            if (_cloudDisableConnectionDrops)
                throw new HttpRequestException("The connection was closed before an answer was received.");
            return new HttpResponseMessage(_cloudDisableStatus ?? HttpStatusCode.NoContent);
        }

        _graphCalls.Add("GET user");
        _atCloudRead?.Invoke();
        if (_cloudReadAfterTheDisableFails && _cloudDisableWasSent)
            return new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);
        if (!_cloudExists || _notFoundAt.Contains(Uri.UnescapeDataString(path[(path.LastIndexOf('/') + 1)..])))
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        if (_notAnAccountFromRead is { } from && _cloudReads + 1 >= from)
        {
            _cloudReads++;
            return Json("[]");
        }
        var answered = _cloudEnabledByRead is { } byRead ? byRead[Math.Min(_cloudReads, byRead.Length - 1)] : _cloudEnabled;
        _cloudReads++;
        if (answered is not { } enabled)
            return new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);

        var user = new Dictionary<string, object?>
        {
            ["id"] = _cloudObjectId,
            ["accountEnabled"] = enabled,
            ["displayName"] = "Alex Doe (cloud)",
            ["userPrincipalName"] = _cloudUpn ?? Account.UserPrincipalName,
            ["createdDateTime"] = "2019-03-04T09:30:00Z",
        };
        // From the read a test names on, counted within a run: the object carries another account's SID, or is no
        // longer synced.
        var reportedSid = _anotherSidFromRead is { } rebound && _cloudReads >= rebound ? AnotherSid : CloudSid;
        var syncedNow = _synced && !(_notSyncedFromRead is { } stopped && _cloudReads >= stopped);
        if (reportedSid is { } reported)
            user["onPremisesSecurityIdentifier"] = reported;
        if (syncedNow && _cloudSourceDn != "")
            user["onPremisesDistinguishedName"] = _cloudSourceDn ?? Account.DistinguishedName;
        if (_syncStateUnanswered is null)
            user["onPremisesSyncEnabled"] = syncedNow ? true : null;
        else if (_syncStateUnanswered != "absent")
            user["onPremisesSyncEnabled"] = _syncStateUnanswered;
        return Json(JsonSerializer.Serialize(user));
    }

    private static HttpResponseMessage Json(string body) =>
        new(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "application/json") };

    private EmergencyDisableService Service()
    {
        // With no servicer group the store holds no ProtectedServicer row, so nobody may service a protected account.
        _sectionStore ??= new AttributeEditorHarness.SwitchableStore(TestConfigStore.Create(_h.Root));
        var sectionRows = new Services.Storage.SectionAccessRepository(_sectionStore);
        if (_servicerGroup is not null)
        {
            sectionRows.SaveAll(new Dictionary<string, string[]>
            {
                [ProtectedPrincipalServicerService.SectionKeyFor("EmergencyDisable")] = [_servicerGroup],
                ["EmergencyDisable"] = ["S-1-5-21-1-2-3-500"],
            });
        }

        var sectionAccess = new SectionAccessService(
            _h.Config, NullLogger<SectionAccessService>.Instance, _h.Environment, new ModuleCatalog(), sectionRows);

        // The stand-in directory with the account's enabled state made real: it reads enabled as the test set it, until
        // this run's own disable has been sent - which is what Sign out again reads after a disable.
        // A write that times out once it was sent: it leaves a mark the stand-in's read looks for, and throws.
        const string timesOut = $"$global:DirectoryCalls.Add('Attempted'); throw [System.TimeoutException]::new('{TimedOut}.')";
        const string disableTimesOut = "if ($PSBoundParameters.ContainsKey('Enabled')) { " + timesOut + " }";

        // The directory keeps its state per controller for writes as for reads: with a controller located, a write sent
        // anywhere else - another controller, or none named - lands there, changes nothing the located one shows, and
        // is noted as that.
        var elsewhere = _noControllerLocated ? ""
            : "if (\"$Server\" -ne '" + WriteController + "') { $global:DirectoryCalls.Add(\"Elsewhere|$Server|$Identity\"); return }";

        // The read that looks for such a write - by the account's GUID, straight after it - is not answered.
        var readBackFails = "$sinceTheWrite = @($global:DirectoryCalls | Where-Object { $_ -notlike 'Import-Module|*' }); "
            + "if ($sinceTheWrite.Count -ge 2 -and $sinceTheWrite[-2] -eq 'Attempted' -and \"$Identity\" -eq '" + Account.ObjectGuid
            + "') { throw 'The server is not operational.' }";
        var resetReplaced = _directoryRefusesThePasswordReset || _passwordResetIsNotAnswered || _passwordResetEndsInAnUnclassifiedError;
        (string Name, string Body)[] directory =
        [
            .. DirectoryModuleImportTests.DisableDirectory.Where(command =>
                command.Name is not ("Get-ADUser" or "Set-ADUser") && !(resetReplaced && command.Name == "Set-ADAccountPassword")
                && command.Name != "Move-ADObject"),
            .. resetReplaced
                ? new[]
                {
                    ("Set-ADAccountPassword", "[CmdletBinding()] param($Identity, $NewPassword, [switch] $Reset, $Credential, $Server)\n"
                        + (_passwordResetIsNotAnswered ? timesOut
                            : _passwordResetEndsInAnUnclassifiedError ? "throw 'The operation failed for a reason the module does not name.'"
                            : "$PSCmdlet.ThrowTerminatingError([System.Management.Automation.ErrorRecord]::new([System.UnauthorizedAccessException]::new('Access is denied.'), 'AccessDenied', 'PermissionDenied', $Identity))")),
                }
                : Array.Empty<(string, string)>(),
            .. _moveEndsInAnError is { } move
                ? new[]
                {
                    ("Move-ADObject", "[CmdletBinding()] param($Identity, $TargetPath, $Credential, $Server)\n" + elsewhere + "\n"
                        + (move == "made" ? "$global:DirectoryCalls.Add(\"Move-ADObject|$Identity|$TargetPath\")\n" : "") + timesOut),
                }
                : new[]
                {
                    ("Move-ADObject", "[CmdletBinding()] param($Identity, $TargetPath, $Credential, $Server)\n" + elsewhere + "\n"
                        + "$global:DirectoryCalls.Add(\"Move-ADObject|$Identity|$TargetPath\")"),
                },
            // The account is where a directory would hold it: under the name it was looked up by until it is moved - by
            // this test's own lockdown move, or already, by someone else - and under its new name after. It answers to
            // its object GUID wherever it is, and to a distinguished name only while that is its name.
            ("Get-ADUser", $$"""
                [CmdletBinding()] param($Identity, $Properties, $Credential, $Server)
                $global:DirectoryCalls.Add("Get-ADUser|$Identity")
                {{(_directoryCannotBeRead ? "throw 'The server is not operational.'" : "")}}
                {{(_notesBefore is { } notes ? "if ($null -eq $global:StampedInfo) { $global:StampedInfo = '" + notes + "' }" : "")}}
                {{(_readBackCannotBeMade ? readBackFails : "")}}
                if ($global:DirectoryCalls -contains '{{DirectoryDownMeanwhile}}') { throw 'The server is not operational.' }
                if ($global:DirectoryCalls -contains '{{DeletedMeanwhile}}') {
                    $PSCmdlet.ThrowTerminatingError([System.Management.Automation.ErrorRecord]::new(
                        [System.Management.Automation.ItemNotFoundException]::new("Cannot find an object with identity: '$Identity'."),
                        'ADIdentityNotFound', [System.Management.Automation.ErrorCategory]::ObjectNotFound, $Identity))
                }
                $moved =@($global:DirectoryCalls | Where-Object { $_ -like 'Move-ADObject|*' }).Count -gt 0
                $dn = if ($moved) { '{{InTheLockdownOu}}' } else { '{{_movedElsewhereTo ?? Account.DistinguishedName}}' }
                $disabled = @($global:DirectoryCalls | Where-Object { $_ -like 'Set-ADUser|*|Enabled' }).Count -gt 0
                {{(_readAnswersAnotherNameAfterTheDisable is { } another ? "if ($disabled) { $dn = '" + another + "' }" : "")}}
                $oldDn = $dn
                if ($global:DirectoryCalls -contains '{{MovedMeanwhile}}') { $dn = '{{MovedMeanwhileTo}}' }
                {{(_otherControllersShowWhereItWas ? "if (\"$Server\" -ne '" + WriteController + "' -and $moved -and \"$Identity\" -eq '" + Account.ObjectGuid + "') { $dn = '" + Account.DistinguishedName + "' }" : "")}}
                if ("$Identity" -ne '{{Account.ObjectGuid}}' -and "$Identity" -ne $dn) {
                    {{(_anotherObjectAtTheOldName ? "if (\"$Identity\" -eq $oldDn -and $dn -ne $oldDn) { return [pscustomobject]@{ DistinguishedName = $oldDn; ObjectGUID = [guid]'0f0e0d0c-0b0a-4908-8706-050403020100'; Enabled = $true; info = $null; SamAccountName = 'someone-else'; UserPrincipalName = 'someone.else@example.test'; SID = '" + AnotherSid + "' } }" : "")}}
                    throw "Cannot find an object with identity: '$Identity'."
                }
                $enabled = ${{(EnabledOnPremises ? "true" : "false")}} -and -not $disabled
                {{(_otherControllersShowEnabled is { } stale ? "if (\"$Server\" -ne '" + WriteController + "') { $enabled = $" + (stale ? "true" : "false") + " }" : "")}}
                $info = if ($global:DirectoryCalls -contains '{{NotesEditedMeanwhile}}') { '{{EditedNotes}}' } else { $global:StampedInfo }
                [pscustomobject]@{ DistinguishedName = $dn; ObjectGUID = [guid]'{{Account.ObjectGuid}}'; Enabled = $enabled; info = $info
                    SamAccountName = {{(_samNow is null ? "$null" : $"'{_samNow}'")}}; UserPrincipalName = '{{_upnNow ?? Account.UserPrincipalName}}'; SID = '{{AccountSid}}' }
                """),
            // The locator names one writable controller of the account's domain - or, when a test says so, none.
            ("Get-ADDomainController", $$"""
                [CmdletBinding()] param([switch] $Discover, $Service, [switch] $Writable, [switch] $ForceDiscover, $DomainName)
                {{(_noControllerLocated ? "throw 'The specified domain either does not exist or could not be contacted.'" : "")}}
                [pscustomobject]@{ HostName = '{{WriteController}}'; Domain = $DomainName }
                """),
            ("Set-ADUser", _directoryRefusesTheDisable
                ? "[CmdletBinding()] param($Identity, $Enabled, $Replace, $Credential, $Server)\nthrow 'Access is denied.'"
                : $$"""
                    [CmdletBinding()] param($Identity, $Enabled, $Replace, $Credential, $Server)
                    {{elsewhere}}
                    if ($PSBoundParameters.ContainsKey('Enabled') -and $Enabled -ne $false) { $global:DirectoryCalls.Add("Set-ADUser-Enabled|$Enabled|$Identity"); return }
                    {{(_disableEndsInAnError == "not made" ? disableTimesOut : "")}}
                    {{(_stampEndsInAnError is { } stampWrite
                        ? "if ($PSBoundParameters.ContainsKey('Replace')) { " + (stampWrite == "made" ? "$global:StampedInfo = $Replace['info']; " : "") + timesOut + " }"
                        : "if ($PSBoundParameters.ContainsKey('Replace')) { $global:StampedInfo = $Replace['info'] }")}}
                    $global:DirectoryCalls.Add("Set-ADUser|$Identity|" + $(if ($PSBoundParameters.ContainsKey('Replace')) { 'info' } else { 'Enabled' }))
                    {{(_disableEndsInAnError == "made" ? disableTimesOut : "")}}
                    """),
        ];

        return new StandInDirectoryDisable(
            () =>
            {
                // Whether the run was on record, each time it opened a directory session: the read before its writes, then the writes.
                var begun = SubmittedValueHarness.AuditRows(_h.Root).Any(row => Text(row, "action") == "EmergencyDisable_Begun");
                _begunAtEachDirectorySession.Add(begun);
                _atDirectorySession?.Invoke(begun);
                if (begun && _writeSessionsCannotBeOpened)
                    throw new InvalidOperationException("The directory session could not be opened.");
                return DirectoryModuleImportTests.StandIn(DirectoryModuleImportTests.Import.Loads, _directoryCalls, directory);
            },
            () => _owedRowCannotBeWritten,
            () => _stopBefore,
            row => _rowsThatCannotBeWritten.Contains(row),
            () => _closingRowFileIsHeld ? HoldTheAuditLog() : null,
            new ModuleCredentialService(
                _h.ModuleConfig, _directoryCredentialFetchThrows ? null! : _h.Delinea, NullLogger<ModuleCredentialService>.Instance),
            _h.ModuleConfig,
            new FixedProtection(_h, target =>
            {
                _protectionAskedAt.Add(target.DistinguishedName);
                _protectionAskedSam.Add(target.SamAccountName);
                if (_protectionThrows is { } failure)
                    throw failure;
                return _protectedAt.Contains(target.DistinguishedName ?? "")
                    ? ProtectedPrincipalResult.Protected("it is in a protected OU", "ou:protected")
                    : _protectedSam.Contains(target.SamAccountName ?? "")
                    ? ProtectedPrincipalResult.Protected("its name is protected", "sam:protected")
                    : _protection;
            }),
            new ProtectedPrincipalServicerService(sectionAccess, NullLogger<ProtectedPrincipalServicerService>.Instance),
            _h.Trace, new AuditService(_h.Log, _h.Trace), _email,
            _graphClientFetchThrows is { } fetchFailure
                ? new GraphClientFactory(_h.ModuleConfig, _h.Delinea, new NoHttpClients(fetchFailure))
                : _h.Factory,
            _h.Config)
        {
            AtStep = next => _atStep?.Invoke(next),
        };
    }

    /// <summary>Whether the page holds a sign-out as owed: what decides that the result card offers its button.</summary>
    private static bool PageSaysASignOutIsOwed(Page page) =>
        (bool)typeof(Page).GetProperty("SecondSignOutOwed", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
            .GetValue(page)!;

    /// <summary>
    /// What an operator does to sign an account out again: the button, which checks the account's state, and - when
    /// that staged a confirmation - the confirm.
    /// </summary>
    private void SignOutAgainOn(Page page)
    {
        RunWithChangeWhileSuspended(() => Call(page, "CheckSignOutAgain"), () => { });
        if (Field<string>(page, "signOutPlan") is null)
            return;

        // The operator's tick for a cloud account matched by name only, as the test says they left it.
        SetField(page, "includeNameOnlyMatchInSignOut", _nameOnlyMatchIncluded);
        RunWithChangeWhileSuspended(() => Call(page, "SignOutAgain"), () => { });
    }

    // ---- the runs as a page sends them: what was shown of the cloud is what is confirmed -----------------

    /// <summary>
    /// The cloud account as a page shows it before a run is confirmed, and what the operator then confirms: what
    /// was shown, with a match by name only included unless the test left its box unticked. The lookup's own
    /// requests are taken back out of what the test counts, so each test still sees the run's requests alone.
    /// </summary>
    private async Task<CloudConfirmation> ConfirmedAsShown(EmergencyDisableService service, ResolvedDirectoryPrincipal account)
    {
        var marks = (_graphCalls.Count, _graphPaths.Count, _graphRequests.Count, _sidSearches.Count, _cloudReads, _tokenRequests);
        var shown = await service.LookUpCloudAccountAsync(account);
        _graphCalls.RemoveRange(marks.Item1, _graphCalls.Count - marks.Item1);
        _graphPaths.RemoveRange(marks.Item2, _graphPaths.Count - marks.Item2);
        _graphRequests.RemoveRange(marks.Item3, _graphRequests.Count - marks.Item3);
        _sidSearches.RemoveRange(marks.Item4, _sidSearches.Count - marks.Item4);
        (_cloudReads, _tokenRequests) = (marks.Item5, marks.Item6);
        return CloudConfirmation.Of(shown, _nameOnlyMatchIncluded);
    }

    /// <summary>A disable as the page sends it: looked up, shown, confirmed as shown.</summary>
    private async Task<EmergencyDisableResult> DisableAsShown(
        ResolvedDirectoryPrincipal account, bool lockdown = false, EmergencyDisableService? with = null)
    {
        var service = with ?? Service();
        var confirmed = await ConfirmedAsShown(service, account);
        return await service.DisableAsync(account, Ticket, Operator, "10.0.0.1", Permission(), confirmed, lockdown);
    }

    /// <summary>The permission a page hands a run: one whose every ask passes for <paramref name="asOperator"/>.</summary>
    private static WritePermission Permission(ClaimsPrincipal? asOperator = null) => EmergencyDisablePermission.Granting(asOperator);

    // The operator the page's circuit holds, when a test replaces the signed-in one, and the circuit's revocation mark.
    private ClaimsPrincipal? _pageOperator;
    private readonly ExchangeAdminWeb.Authorization.CircuitRevocation _pageRevocation = new();

    // The page's circuit's client info: its own address is the one the page read when it opened, unless a test says otherwise.
    private readonly ClientInfoService _pageClientInfo = new() { IpAddress = "10.0.0.5" };

    /// <summary>Sign out again as the page sends its confirmed run: what the check showed is what is confirmed.</summary>
    private async Task<SecondSignOutResult> SignOutAsShown(
        ResolvedDirectoryPrincipal account, EmergencyDisableService? with = null, string ticket = Ticket, ClaimsPrincipal? actingUser = null)
    {
        var service = with ?? Service();
        var confirmed = await ConfirmedAsShown(service, account);
        return await service.SignOutAgainAsync(account, ticket, Operator, "10.0.0.1", Permission(actingUser), confirmed);
    }

    private Page PageFor(bool authorized = true, Exception? authorizationThrows = null)
    {
        var page = new DrawnPage();
        var user = new ClaimsPrincipal(new ClaimsIdentity(
            [new Claim(ClaimTypes.Name, Operator), new Claim(ClaimTypes.PrimarySid, EmergencyDisablePermission.OperatorSid)], "Negotiate"));
        var auth = Substitute.For<AuthenticationStateProvider>();
        auth.GetAuthenticationStateAsync().Returns(_ => Task.FromResult(new AuthenticationState(_pageOperator ?? user)));
        _authorization = Substitute.For<IAuthorizationService>();
        _authorization.AuthorizeAsync(Arg.Any<ClaimsPrincipal>(), Arg.Any<object?>(), Arg.Any<string>())
            .Returns(_ => authorizationThrows is null
                ? Task.FromResult(authorized ? AuthorizationResult.Success() : AuthorizationResult.Failed())
                : throw authorizationThrows);
        _progress = new RecordingProgress();

        Set(page, "DisableService", Service());
        Set(page, "Progress", _progress);
        Set(page, "AuthStateProvider", auth);
        Set(page, "AuthorizationService", _authorization);
        Set(page, "Logger", NullLogger<Page>.Instance);
        Set(page, "ModuleConfig", _h.ModuleConfig);
        Set(page, "Revocation", _pageRevocation);
        Set(page, "ClientInfo", _pageClientInfo);
        SetField(page, "authChecked", true);
        SetField(page, "currentUser", Operator);
        SetField(page, "clientIpAddress", "10.0.0.5");
        SetField(page, "resolvedPrincipal", Account);
        SetField(page, "confirmed", true);
        SetField(page, "ticketNumber", Ticket);

        // The page as its lookup leaves it: the cloud account looked up and shown, and the box for a match by name
        // only as the test says the operator left it.
        var marks = (_graphCalls.Count, _graphPaths.Count, _graphRequests.Count, _sidSearches.Count, _cloudReads, _tokenRequests);
        SetField(page, "cloudShown", Service().LookUpCloudAccountAsync(Account).GetAwaiter().GetResult());
        _graphCalls.RemoveRange(marks.Item1, _graphCalls.Count - marks.Item1);
        _graphPaths.RemoveRange(marks.Item2, _graphPaths.Count - marks.Item2);
        _graphRequests.RemoveRange(marks.Item3, _graphRequests.Count - marks.Item3);
        _sidSearches.RemoveRange(marks.Item4, _sidSearches.Count - marks.Item4);
        (_cloudReads, _tokenRequests) = (marks.Item5, marks.Item6);
        SetField(page, "includeNameOnlyMatch", _nameOnlyMatchIncluded);
        return page;
    }

    /// <summary>The page, drawing nothing for a renderer and its real markup on request.</summary>
    private sealed class DrawnPage : Page
    {
        protected override void BuildRenderTree(Microsoft.AspNetCore.Components.Rendering.RenderTreeBuilder builder)
        {
        }

        public void Markup(Microsoft.AspNetCore.Components.Rendering.RenderTreeBuilder builder) => base.BuildRenderTree(builder);
    }

#pragma warning disable BL0006 // the page's compiled render tree is read directly, as ResultBannerTests reads it
    /// <summary>The page as it would be drawn in the state it is in: its HTML, child components as empty tags.</summary>
    private static async Task<string> Drawn(Page page)
    {
        using var renderer = new ResultBannerTests.QuietRenderer();
        return await ResultBannerTests.Html(renderer, ((DrawnPage)page).Markup);
    }
#pragma warning restore BL0006

    private static readonly System.Text.RegularExpressions.Regex SignOutAgainButton =
        new(@"<button[^>]*>\s*Sign out again\s*</button>");

    private static readonly System.Text.RegularExpressions.Regex ConfirmSignOutButton =
        new(@"<button[^>]*>\s*Confirm sign-out\s*</button>");

    private static readonly System.Text.RegularExpressions.Regex DisableButton =
        new(@"<button[^>]*>\s*Disable Account Now\s*</button>");

    /// <summary>
    /// The service with only its directory session replaced by a local one - and, when a test says so, with the row
    /// that a sign-out is owed failing to be written.
    /// </summary>
    private sealed class StandInDirectoryDisable(
        Func<System.Management.Automation.Runspaces.Runspace> open, Func<bool> owedRowCannotBeWritten, Func<string?> stopBefore,
        Func<string, bool> rowCannotBeWritten, Func<IDisposable?> atTheClosingRow,
        ModuleCredentialService credentials, ModuleConfigService moduleConfig, ProtectedPrincipalService protection,
        ProtectedPrincipalServicerService servicers, OperationTraceService trace, AuditService audit, EmailService email,
        GraphClientFactory graphClients, IConfiguration config)
        : EmergencyDisableService(credentials, moduleConfig, protection, servicers, trace, audit, email, graphClients, config,
            NullLogger<EmergencyDisableService>.Instance)
    {
        internal override System.Management.Automation.Runspaces.Runspace CreateDirectoryRunspace() => open();

        /// <summary>Run at each step boundary, with the step about to run: where a test withdraws the operator's permission.</summary>
        public Action<string>? AtStep { get; init; }

        internal override void BetweenSteps(string next)
        {
            AtStep?.Invoke(next);
            if (next == stopBefore())
                throw new InvalidOperationException($"Stopped before {next}.");
        }

        internal override JsonlWriteOutcome LogAudit(
            ResolvedDirectoryPrincipal target, string performedBy, string ip, string ticket, bool success, List<DisableStepResult> steps,
            string? errorDetail, string? servicedNote, bool lockdownRequested, LockdownOutcome lockdownOutcome,
            LockdownStampOutcome lockdownStampOutcome, SecondSignOutState secondSignOut, RevokeOutcome revoke, AuditResult? filedAs,
            CloudLookupKind cloud, string operationId, WriteRefusal? refused = null, bool mutationAttempted = true,
            IReadOnlyList<string>? servicedNotesHeld = null)
        {
            if (rowCannotBeWritten("closing"))
                throw new IOException("The audit log could not be written.");
            using var held = atTheClosingRow();
            return base.LogAudit(target, performedBy, ip, ticket, success, steps, errorDetail, servicedNote, lockdownRequested, lockdownOutcome,
                lockdownStampOutcome, secondSignOut, revoke, filedAs, cloud, operationId, refused, mutationAttempted, servicedNotesHeld);
        }

        internal override JsonlWriteOutcome LogSecondSignOut(
            ResolvedDirectoryPrincipal target, string performedBy, string ip, string ticket, SecondSignOutOutcome outcome, string message,
            string? servicedNote, string? refusedAt, AuditResult? filedAs = null, bool matchedByName = false, CloudAccount? sentTo = null,
            bool foundAtRecheck = false)
        {
            if (rowCannotBeWritten("signOut"))
                throw new IOException("The audit log could not be written.");
            using var held = rowCannotBeWritten("signOutFileHeld") ? atTheClosingRow() : null;
            return base.LogSecondSignOut(target, performedBy, ip, ticket, outcome, message, servicedNote, refusedAt, filedAs, matchedByName, sentTo,
                foundAtRecheck);
        }

        internal override void LogNotificationGap(
            ResolvedDirectoryPrincipal target, string performedBy, string ip, string ticket, SecurityNotificationOutcome outcome,
            string noticeAction, string notice, bool administrators = false)
        {
            if (rowCannotBeWritten("gap"))
                throw new IOException("The audit log could not be written.");
            base.LogNotificationGap(target, performedBy, ip, ticket, outcome, noticeAction, notice, administrators);
        }

        internal override void LogSecondSignOutOwed(
            ResolvedDirectoryPrincipal target, string performedBy, string ip, string ticket,
            SecondSignOutState state, RevokeOutcome revoke, string text, string? cloudObjectId = null, string? tenant = null)
        {
            if (owedRowCannotBeWritten())
                throw new IOException("The audit log could not be written.");
            base.LogSecondSignOutOwed(target, performedBy, ip, ticket, state, revoke, text, cloudObjectId, tenant);
        }
    }

    /// <summary>An HTTP client factory that fails: the Graph client cannot be built, so fetching it throws.</summary>
    private sealed class NoHttpClients(Exception failure) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => throw failure;
    }

    /// <summary>The protection check answers what the test says for the account as it was handed it; no directory is read.</summary>
    private sealed class FixedProtection(GraphVaultHarness h, Func<ResolvedDirectoryPrincipal, ProtectedPrincipalResult> answer)
        : ProtectedPrincipalService(h.Environment, h.Config, h.ModuleConfig, TestConfigStore.CreateProtectedPrincipal(h.Root), h.Delinea,
            NullLogger<ProtectedPrincipalService>.Instance)
    {
        public override Task<ProtectedPrincipalResult> CheckAsync(ResolvedDirectoryPrincipal target) => Task.FromResult(answer(target));
    }
}
