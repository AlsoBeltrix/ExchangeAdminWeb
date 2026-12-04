using System.Collections;
using System.Management.Automation.Runspaces;
using System.Reflection;
using System.Security.Claims;
using ExchangeAdminWeb.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.AspNetCore.Components.Rendering;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using static ExchangeAdminWeb.Tests.RecheckBeforeWriteHarness;
using Page = ExchangeAdminWeb.Components.Pages.LicensingUpdates;

namespace ExchangeAdminWeb.Tests;

/// <summary>
/// Each account a Licensing Updates run writes asks the operator's permission again as the last thing the service
/// awaits before that account's write is sent: after the protection check, the location of a writable controller of
/// the account's domain and the account's re-read there. An operator whose permission goes in that time writes nothing
/// more: the run stops, and says what was written and what was not attempted. One whose permission cannot be read is
/// refused in the shared piece's words; a protected account's servicer grant is decided again there. The write is
/// addressed by the account's objectGUID and read back by it on the same controller: a row counts as updated only when
/// the read-back shows the value.
/// </summary>
/// <remarks>
/// The compiled page's apply handler, driven by reflection over the real <see cref="LicensingUpdatesService"/> apply
/// path, with the module's credential handed over, a scripted protection check, the real servicer decisions over a
/// stand-in store and a local PowerShell session standing in for the directory (the controller locator, the account's
/// re-read, the write and the read-back). What the administrator is shown is read from the page's rendered markup, and
/// the renderer's own check of the tree is made. No directory, no vault, no mail.
/// </remarks>
public sealed class LicensingUpdatesRecheckBeforeWriteTests : IDisposable
{
    private const string Policy = "LicensingUpdates";
    private const string License = "E3";
    private const string ProtectedRefusal = "Protected principal.";

    private static readonly (string Upn, string Dn, Guid Guid)[] People =
    [
        ("alice@contoso.test", "CN=Alice,OU=Users,DC=contoso,DC=test", Guid.Parse("5a5a5a5a-0000-4000-8000-000000000001")),
        ("bob@contoso.test", "CN=Bob,OU=Users,DC=contoso,DC=test", Guid.Parse("5a5a5a5a-0000-4000-8000-000000000002")),
        ("carol@contoso.test", "CN=Carol,OU=Users,DC=contoso,DC=test", Guid.Parse("5a5a5a5a-0000-4000-8000-000000000003")),
    ];

    private readonly RecheckBeforeWriteHarness _h = new();
    private readonly TempDir _temp = new();
    private readonly StandInDirectory _dir = new();
    private readonly StandInLicensing _service;

    public LicensingUpdatesRecheckBeforeWriteTests()
    {
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["Audit:LogRoot"] = _temp.Path }).Build();
        var trace = new OperationTraceService(config, new JsonlLogService(config, NullLogger<JsonlLogService>.Instance));
        _service = new StandInLicensing(_h.Protection, _h.Servicers, trace, _h.Audit, _dir);
        foreach (var person in People)
            _dir.Accounts.Add(new StandInDirectory.Account { Dn = person.Dn, Guid = person.Guid, Value = "E1" });
        _dir.Seen += _h.Sequence.Add;
    }

    public void Dispose()
    {
        _h.Dispose();
        _temp.Dispose();
    }

    /// <summary>A permission whose every ask passes, for a test of the apply sequence itself.</summary>
    internal static WritePermission Granting()
    {
        var authState = Substitute.For<AuthenticationStateProvider>();
        authState.GetAuthenticationStateAsync().Returns(Task.FromResult(new AuthenticationState(
            new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.Name, Operator), new Claim(ClaimTypes.PrimarySid, OperatorSid)], "Negotiate")))));
        var authorization = Substitute.For<IAuthorizationService>();
        authorization.AuthorizeAsync(Arg.Any<ClaimsPrincipal>(), Arg.Any<object?>(), Arg.Any<string>())
            .Returns(Task.FromResult(AuthorizationResult.Success()));
        return new WritePermission(authState, authorization, new ExchangeAdminWeb.Authorization.CircuitRevocation(),
            NullLogger.Instance, "a licence attribute write").Requiring(Policy, "Authorization denied.", "Authorization denied");
    }

    public static TheoryData<bool> Withdrawals() => new() { false, true };

    // ---- one account -----------------------------------------------------------------------------------------------

    // The permission goes once the account has been checked, its controller located and the account re-read there - the
    // last thing before the write - and nothing is written: the refusal an operator without the permission gets, marked
    // as found at the re-check, on the rendered page, with no mail.
    [Theory]
    [MemberData(nameof(Withdrawals))]
    public async Task PermissionWithdrawnAfterTheEarlierChecks_WritesNothing_AndRecordsTheRefusal(bool byRevokingTheCircuit)
    {
        var page = PageFor(1);
        AtTheReRead(1, () => _h.Withdraw(byRevokingTheCircuit));

        await Call(page, "RunApply");

        Assert.DoesNotContain(StandInDirectory.WriteCall, _dir.Calls);
        Assert.Equal("E1", _dir.ValueOf(0));
        Assert.Equal(2, _h.Asked.Count(asked => asked == Policy));
        var row = Assert.Single(_h.AuditRows());
        Assert.Equal("LicensingUpdates_Update", Text(row, "action"));
        Assert.Equal("Failed", Text(row, "result"));
        Assert.Equal("Authorization denied", Text(row, "error"));
        AssertRefusalRow(row, "Authorization", foundAtRecheck: true);
        Assert.Contains("Authorization denied.", RenderedText(page), StringComparison.Ordinal);
        Assert.Equal(0, _h.AdminNotifications());
    }

    // The circuit's own revocation mark is set before the write while the operator it holds still passes every policy:
    // only a page and a service that read the circuit's mark refuse.
    [Fact]
    public async Task TheCircuitMarkedRevokedAfterTheEarlierChecks_WritesNothing_WhileTheOperatorStillPasses()
    {
        var page = PageFor(1);
        AtTheReRead(1, _h.MarkTheCircuitRevoked);

        await Call(page, "RunApply");

        Assert.DoesNotContain(StandInDirectory.WriteCall, _dir.Calls);
        Assert.True(_h.Permitted);
        var row = Assert.Single(_h.AuditRows());
        Assert.Equal("Authorization denied", Text(row, "error"));
        AssertRefusalRow(row, "Authorization", foundAtRecheck: true);
        Assert.Contains("Authorization denied.", RenderedText(page), StringComparison.Ordinal);
        Assert.Equal(0, _h.AdminNotifications());
    }

    // A permission that cannot be read is a refusal - nothing written - said as unreadable, never as a denial: at the
    // page's own ask, before anything is looked up, or at the service's, before the write.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task APermissionThatCannotBeRead_IsRefused_WritesNothing_AndSaysSo(bool atTheServicesAsk)
    {
        var page = PageFor(1);
        if (atTheServicesAsk)
            AtTheReRead(1, () => _h.PermissionStoreUnreadable = true);
        else
            _h.PermissionStoreUnreadable = true;

        await Call(page, "RunApply");

        Assert.DoesNotContain(StandInDirectory.WriteCall, _dir.Calls);
        if (!atTheServicesAsk)
            Assert.Empty(_dir.Calls);
        var row = Assert.Single(_h.AuditRows());
        Assert.Equal(AuthorizationRecheck.UnreadableNothingWritten, Text(row, "error"));
        AssertRefusalRow(row, "Authorization", foundAtRecheck: atTheServicesAsk);
        var shown = RenderedText(page);
        Assert.Contains(AuthorizationRecheck.UnreadableNothingWritten, shown, StringComparison.Ordinal);
        Assert.DoesNotContain("Authorization denied", shown, StringComparison.Ordinal);
        Assert.Equal(0, _h.AdminNotifications());
    }

    // An operator without the permission at the page's own ask is refused before any account is checked or read, and the
    // refusal is recorded under the run's per-row action.
    [Fact]
    public async Task AnOperatorWithoutThePermission_IsRefusedBeforeAnyLookup_AndTheRefusalIsRecorded()
    {
        var page = PageFor(2);
        _h.Permitted = false;

        await Call(page, "RunApply");

        Assert.Empty(_dir.Calls);
        var row = Assert.Single(_h.AuditRows());
        Assert.Equal("LicensingUpdates_Update", Text(row, "action"));
        Assert.Equal("(bulk) 2 rows", Text(row, "target"));
        Assert.Equal("Authorization denied", Text(row, "error"));
        AssertRefusalRow(row, "Authorization", foundAtRecheck: false);
        Assert.Contains("Authorization denied.", RenderedText(page), StringComparison.Ordinal);
        Assert.Equal(0, _h.AdminNotifications());
    }

    // The page opened under another account and the run refused at its first ask: the refusal row names the account the
    // ask read, not the page-load account; and one that read no usable account says Unknown.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ARefusalAtTheFirstAsk_IsRecordedUnderTheAccountTheAskRead(bool readNoAccount)
    {
        var page = PageFor(2);
        SetField(page, "currentUser", "CONTOSO\\opened-the-page");
        if (readNoAccount)
            _h.SignInWithoutAnAccountSid();
        else
            _h.Permitted = false;

        await Call(page, "RunApply");

        Assert.Empty(_dir.Calls);
        var row = Assert.Single(_h.AuditRows());
        Assert.Equal("LicensingUpdates_Update", Text(row, "action"));
        Assert.Equal(readNoAccount ? "Unknown" : "operator", Text(row, "user"));
        Assert.Equal(0, _h.AdminNotifications());
    }

    // The order is the rule: the service's ask comes after the account's re-read and everything before it, and only the
    // write follows it. The write goes, by the account's objectGUID, and is confirmed by the read-back.
    [Fact]
    public async Task PermissionHeldThroughout_IsAskedLast_AndTheWriteIsSent()
    {
        var page = PageFor(1);

        await Call(page, "RunApply");

        var lastAsk = _h.Sequence.FindLastIndex(step => step == $"ask {Policy}");
        var reRead = _h.Sequence.IndexOf(StandInDirectory.ReReadCall);
        var theWrite = _h.Sequence.IndexOf(StandInDirectory.WriteCall);
        Assert.True(reRead >= 0 && lastAsk > reRead && theWrite == lastAsk + 1,
            $"the ask is not the last step before the write: {string.Join(" | ", _h.Sequence)}");
        Assert.Equal(People[0].Guid.ToString(), Assert.Single(_dir.WrittenIdentities));
        Assert.Equal(License, _dir.ValueOf(0));

        var row = Assert.Single(_h.AuditRows());
        Assert.Equal("Success", Text(row, "result"));
        var shown = RenderedText(page);
        Assert.Contains("Completed: 1 updated", shown, StringComparison.Ordinal);
        Assert.Contains("directory sync", shown, StringComparison.Ordinal);
        var mail = Assert.Single(_h.AdminNotices());
        Assert.True(mail.Success);
    }

    // A protected account's servicer grant is decided again at the send, from the servicer entry as it stands then: a
    // grant withdrawn after the check writes nothing and is that account's refusal - the run goes on to the next.
    [Fact]
    public async Task AProtectedAccountsServicerGrantWithdrawnBeforeTheSend_WritesNothing_AndIsThatAccountsRefusal()
    {
        _h.UserIsProtected = true;
        _h.SetServicers(Policy, ServicerGroup);
        var page = PageFor(2);
        var activities = WatchTheActivity(page);
        AtTheReRead(1, () => _h.SetServicers(Policy));

        await Call(page, "RunApply");

        Assert.DoesNotContain(StandInDirectory.WriteCall, _dir.Calls);
        Assert.Equal(2, _dir.Calls.Count(call => call == StandInDirectory.ReReadCall));
        var rows = _h.AuditRows();
        Assert.Equal(2, rows.Count);
        foreach (var row in rows)
        {
            Assert.Equal(ProtectedRefusal, Text(row, "error"));
            AssertRefusalRow(row, "ProtectedPrincipalCheck", foundAtRecheck: true);
        }
        Assert.DoesNotContain(rows, row => Text(row, "target")!.Contains(LicensingUpdatesService.NotAttemptedStatus, StringComparison.Ordinal));
        var shown = RenderedText(page);
        Assert.Contains(ProtectedRefusal, shown, StringComparison.Ordinal);
        // Every write was refused: the run is no success - not on the page, not in the activity, not in the mail.
        Assert.Contains("2 protected account(s) refused before the write", shown, StringComparison.Ordinal);
        Assert.DoesNotContain("Completed:", shown, StringComparison.Ordinal);
        Assert.Equal([false], activities);
        var mail = Assert.Single(_h.AdminNotices());
        Assert.False(mail.Success);
        Assert.Contains("refused before the write", mail.Error, StringComparison.Ordinal);
    }

    // The outcome each activity the page begins is completed with.
    private static List<bool> WatchTheActivity(Page page)
    {
        var outcomes = new List<bool>();
        var progress = Substitute.For<ExchangeAdminWeb.Services.Progress.IActivityProgress>();
        progress.Begin(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<ExchangeAdminWeb.Services.Progress.ActivitySize>())
            .Returns(_ =>
            {
                var handle = Substitute.For<ExchangeAdminWeb.Services.Progress.IActivityHandle>();
                handle.When(h => h.Complete(Arg.Any<bool>(), Arg.Any<string?>())).Do(call => outcomes.Add(call.ArgAt<bool>(0)));
                return handle;
            });
        SetProperty(page, "Progress", progress);
        return outcomes;
    }

    // The grant holds at the send: the write goes, and its row carries the note of the grant that held there.
    [Fact]
    public async Task AProtectedAccountsServicerGrantHeldAtTheSend_WritesAndRecordsTheGrant()
    {
        _h.UserIsProtected = true;
        _h.SetServicers(Policy, ServicerGroup);
        var page = PageFor(1);

        await Call(page, "RunApply");

        Assert.Equal(License, _dir.ValueOf(0));
        var row = Assert.Single(_h.AuditRows());
        Assert.Equal("Success", Text(row, "result"));
        Assert.Contains(ServicerGroup, row.GetRawText(), StringComparison.Ordinal);
    }

    // A servicer entry that cannot be read says nothing of the operator's grant: a check that could not be made, nothing
    // written, never the protected account's refusal - at the first check, or at the send - and it stops the run.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AProtectedAccountsServicerEntryUnreadable_WritesNothing_AndSaysSo(bool atTheSend)
    {
        _h.UserIsProtected = true;
        _h.SetServicers(Policy, ServicerGroup);
        var page = PageFor(2);
        if (atTheSend)
            AtTheReRead(1, () => _h.SectionStore.ReadsFail = true);
        else
            _h.SectionStore.ReadsFail = true;

        await Call(page, "RunApply");

        Assert.DoesNotContain(StandInDirectory.WriteCall, _dir.Calls);
        var rows = _h.AuditRows();
        var refused = rows.Single(row => Text(row, "target")!.Contains($"[{LicensingUpdatesService.RefusedStatus}]", StringComparison.Ordinal));
        Assert.Equal(AuthorizationRecheck.UnreadableNothingWritten, Text(refused, "error"));
        AssertRefusalRow(refused, "Authorization", foundAtRecheck: atTheSend);
        Assert.Single(rows, row => Text(row, "target")!.Contains($"[{LicensingUpdatesService.NotAttemptedStatus}]", StringComparison.Ordinal));
        var shown = RenderedText(page);
        Assert.Contains(AuthorizationRecheck.UnreadableNothingWritten, shown, StringComparison.Ordinal);
        Assert.DoesNotContain(ProtectedRefusal, shown, StringComparison.Ordinal);
        Assert.Equal(0, _h.AdminNotifications());
    }

    // ---- a run of several accounts ---------------------------------------------------------------------------------

    // The permission goes between two accounts' writes: the first stands and is reported, the second is refused at the
    // service's ask and not written, the third is not attempted, and the page, the rows and the mail say what was written
    // and what was not - never that nothing was.
    [Fact]
    public async Task ARunWhosePermissionGoesBetweenTwoWrites_StopsThere_AndSaysWhatWasWritten()
    {
        var page = PageFor(3);
        AtTheReRead(2, () => _h.Permitted = false);

        await Call(page, "RunApply");

        Assert.Equal(1, _dir.Calls.Count(call => call == StandInDirectory.WriteCall));
        Assert.Equal(License, _dir.ValueOf(0));
        Assert.Equal("E1", _dir.ValueOf(1));
        Assert.Equal("E1", _dir.ValueOf(2));

        var rows = _h.AuditRows();
        Assert.Equal(3, rows.Count);
        Assert.Equal("Success", Text(rows[0], "result"));
        AssertRefusalRow(rows[1], "Authorization", foundAtRecheck: true);
        Assert.Contains($"[{LicensingUpdatesService.NotAttemptedStatus}]", Text(rows[2], "target"), StringComparison.Ordinal);
        Assert.False(rows[2].GetProperty("mutationAttempted").GetBoolean());

        var shown = RenderedText(page);
        Assert.Contains("Stopped part-way", shown, StringComparison.Ordinal);
        Assert.Contains("1 of 3 account(s) updated; 1 refused, 1 not attempted", shown, StringComparison.Ordinal);
        Assert.Contains(LicensingUpdatesService.NotAttemptedAfterRefusal, shown, StringComparison.Ordinal);
        Assert.DoesNotContain("Nothing was written", shown, StringComparison.Ordinal);
        Assert.DoesNotContain("directory sync", shown, StringComparison.Ordinal);
        var mail = Assert.Single(_h.AdminNotices());
        Assert.False(mail.Success);
        Assert.StartsWith("Stopped part-way", mail.Error, StringComparison.Ordinal);
        Assert.Contains("1 refused, 1 not attempted", mail.Error, StringComparison.Ordinal);
        Assert.DoesNotContain("Nothing was written", mail.Error, StringComparison.Ordinal);
    }

    // Refused at the first account's write: nothing was written, and the run is the refusal - recorded, not mailed.
    [Fact]
    public async Task ARunWhosePermissionGoesBeforeTheFirstWrite_WritesNothing_AndIsTheRefusal()
    {
        var page = PageFor(3);
        AtTheReRead(1, () => _h.PermissionStoreUnreadable = true);

        await Call(page, "RunApply");

        Assert.DoesNotContain(StandInDirectory.WriteCall, _dir.Calls);
        var rows = _h.AuditRows();
        AssertRefusalRow(rows[0], "Authorization", foundAtRecheck: true);
        Assert.Equal(2, rows.Count(row => Text(row, "target")!.Contains($"[{LicensingUpdatesService.NotAttemptedStatus}]", StringComparison.Ordinal)));
        Assert.Contains(AuthorizationRecheck.UnreadableNothingWritten, RenderedText(page), StringComparison.Ordinal);
        Assert.Equal(0, _h.AdminNotifications());
    }

    // ---- bound to the account's objectGUID, read back on one controller --------------------------------------------

    // The account is renamed after its re-read and its old name given to another account: the write by the objectGUID
    // reaches the account that was checked, never the one that now holds its name.
    [Fact]
    public async Task AnAccountRenamedAndItsNameReusedBeforeTheWrite_IsWrittenByItsObjectGuid()
    {
        var page = PageFor(1);
        var intruder = new StandInDirectory.Account { Dn = People[0].Dn, Guid = Guid.Parse("5a5a5a5a-0000-4000-8000-0000000000ee"), Value = "E1" };
        AtTheReRead(1, () =>
        {
            _dir.Accounts[0].Dn = "CN=Alice Renamed,OU=Users,DC=contoso,DC=test";
            _dir.Accounts.Add(intruder);
        });

        await Call(page, "RunApply");

        Assert.Equal(License, _dir.ValueOf(0));
        Assert.Equal("E1", intruder.Value);
        Assert.Equal("Success", Text(Assert.Single(_h.AuditRows()), "result"));
    }

    // An account moved after its protection check - into another container, a protected one among them - is refused when
    // it is read again by its objectGUID before the write: its earlier clearance is not carried to where it is now. The
    // refusal says nothing was written, its row records nothing attempted, and the run goes on to the next account.
    [Fact]
    public async Task AnAccountMovedSinceItsProtectionCheck_IsRefused_AndTheRunGoesOn()
    {
        var page = PageFor(2);
        var located = 0;
        _dir.Seen += call =>
        {
            if (call == StandInDirectory.LocateCall && ++located == 1)
                _dir.Accounts[0].Dn = "CN=Alice,OU=Protected,DC=contoso,DC=test";
        };

        await Call(page, "RunApply");

        Assert.Equal([People[1].Guid.ToString()], _dir.WrittenIdentities);
        Assert.Equal("E1", _dir.ValueOf(0));
        Assert.Equal(License, _dir.ValueOf(1));
        var rows = _h.AuditRows();
        Assert.Equal(2, rows.Count);
        Assert.Equal("Failed", Text(rows[0], "result"));
        Assert.Equal(LicensingUpdatesService.ChangedSinceChecked, Text(rows[0], "error"));
        Assert.Equal(GroupManagementService.ChangedSinceCheckedStep, Text(rows[0], "refusedAt"));
        Assert.False(rows[0].GetProperty("mutationAttempted").GetBoolean());
        Assert.Equal("Success", Text(rows[1], "result"));
        Assert.Contains("changed in the directory since it was checked; nothing was written", RenderedText(page), StringComparison.Ordinal);
    }

    // A write that returns cleanly and does not take: the read-back by the objectGUID does not show the value, so the row
    // is not confirmed and the run is no success - no sync sentence.
    [Fact]
    public async Task AWriteTheReadBackDoesNotShow_IsNotConfirmed_AndTheRunFails()
    {
        var page = PageFor(1);
        _dir.WritesDropped = true;

        await Call(page, "RunApply");

        // Not known is its own outcome: the row Undetermined, the table "Not confirmed", the mail an outcome not known.
        var row = Assert.Single(_h.AuditRows());
        Assert.Equal("Undetermined", Text(row, "result"));
        Assert.Contains($"[{LicensingUpdatesService.NotConfirmedStatus}]", Text(row, "target"), StringComparison.Ordinal);
        var shown = RenderedText(page);
        Assert.Matches(@"\b1\s+not confirmed", shown);
        Assert.Matches(@"\b0\s+failed", shown);
        Assert.Matches(@"Not confirmed\s+E1", shown); // the row's status cell, before its previous value
        Assert.DoesNotContain(" NotConfirmed ", shown, StringComparison.Ordinal);
        Assert.DoesNotContain("directory sync", shown, StringComparison.Ordinal);
        Assert.False(Assert.Single(_h.AdminNotices()).Success);
        Assert.Contains(StatusRow("NOT CONFIRMED"), Assert.Single(_h.AdminMails()).Body, StringComparison.Ordinal);
        // The run's trace operation completes as not confirmed, not as failed.
        Assert.Equal("Undetermined", Text(RunCompletion(), "result"));
    }

    // A run with a failed account beside one not confirmed is a failure: the not-confirmed row stays Undetermined, the mail
    // says failed, never an outcome not known.
    [Fact]
    public async Task AFailedAccountBesideOneNotConfirmed_IsMailedAsAFailure()
    {
        var page = PageFor(2);
        _dir.WritesDropped = true;
        _dir.Accounts.RemoveAt(1);
        _dir.Accounts.Add(new StandInDirectory.Account { Dn = People[1].Dn, Guid = Guid.Parse("5a5a5a5a-0000-4000-8000-0000000000aa"), Value = "E1" });

        await Call(page, "RunApply");

        var rows = _h.AuditRows();
        Assert.Equal("Undetermined", Text(rows[0], "result"));
        Assert.Equal("Failed", Text(rows[1], "result"));
        var mail = Assert.Single(_h.AdminMails());
        Assert.DoesNotContain(StatusRow("NOT CONFIRMED"), mail.Body, StringComparison.Ordinal);
        Assert.Contains("1 row(s) failed and 1 could not be confirmed", RenderedText(page), StringComparison.Ordinal);
        Assert.Equal("Failed", Text(RunCompletion(), "result"));
    }

    // An account that cannot be read back after its write says nothing of the value: not confirmed, never updated.
    [Fact]
    public async Task AnAccountUnreadableAtTheReadBack_IsNotConfirmed()
    {
        var page = PageFor(1);
        _dir.Seen += call =>
        {
            if (call == StandInDirectory.WriteCall)
                _dir.ReadBacksFail = true;
        };

        await Call(page, "RunApply");

        var row = Assert.Single(_h.AuditRows());
        Assert.Equal("Undetermined", Text(row, "result"));
        Assert.Contains("could not be read back", RenderedText(page), StringComparison.Ordinal);
    }

    // The write and its read-back go to the one controller located, never to the domain's name: a read answered by a
    // controller the write has not reached yet would call a write that worked not confirmed.
    [Fact]
    public async Task TheWriteAndItsReadBack_GoToTheOneLocatedController()
    {
        var page = PageFor(2);
        _dir.OtherControllersLag = true;

        await Call(page, "RunApply");

        Assert.All(_h.AuditRows(), row => Assert.Equal("Success", Text(row, "result")));
        Assert.Equal([StandInDirectory.Controller, StandInDirectory.Controller], _dir.WriteServers);
        Assert.Equal([StandInDirectory.Controller, StandInDirectory.Controller], _dir.ReadBackServers);
    }

    // No writable controller of the account's domain can be located: the row is refused before anything is written, and
    // says so - never written blind.
    [Fact]
    public async Task NoControllerLocated_TheRowIsRefused_AndNothingIsWritten()
    {
        var page = PageFor(1);
        _dir.ControllerLocatable = false;

        await Call(page, "RunApply");

        Assert.DoesNotContain(StandInDirectory.WriteCall, _dir.Calls);
        Assert.DoesNotContain(StandInDirectory.ReReadCall, _dir.Calls);
        var row = Assert.Single(_h.AuditRows());
        Assert.Equal("Failed", Text(row, "result"));
        var shown = RenderedText(page);
        Assert.Contains("No writable domain controller of the account's domain could be located", shown, StringComparison.Ordinal);
        Assert.Contains("Nothing was written.", shown, StringComparison.Ordinal);
    }

    // ---- every row and mail of a run names the account its first ask read, with that account's address -------------

    // The page opened under one account and the run clicked under another, who is allowed: every account's row and the
    // administrators' mail name the account that clicked.
    [Fact]
    public async Task AnAllowedRun_ClickedUnderAnotherAccount_IsRecordedAndMailedUnderTheAccountThatClicked()
    {
        var page = PageFor(2);
        ClickActorCases.OpenedByAnotherAccount(_h, page);

        await Call(page, "RunApply");

        Assert.Equal(2, _dir.Calls.Count(call => call == StandInDirectory.WriteCall));
        Assert.Equal(1, _h.AdminNotifications());
        ClickActorCases.AssertEveryRecordNames(_h, ClickActorCases.Clicker, ClickActorCases.CircuitAddress);
    }

    // With no circuit address, each account with an address of its own: the run's rows, allowed or refused, carry the
    // address of the account that clicked; with no account read, Unknown, never the page-opener's.
    [Theory]
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(false, true)]
    public async Task ARunWithNoCircuitAddress_CarriesTheAddressOfTheAccountItNames(bool allowed, bool readNoAccount)
    {
        var page = PageFor(2);
        ClickActorCases.OpenedByAnotherAccount(_h, page, noCircuitAddress: true);
        if (readNoAccount)
            _h.SignInWithoutAnAccountSid();
        _h.Permitted = allowed;

        await Call(page, "RunApply");

        Assert.Equal(allowed, _dir.Calls.Contains(StandInDirectory.WriteCall));
        ClickActorCases.AssertEveryRecordNames(_h, readNoAccount ? null : ClickActorCases.Clicker,
            readNoAccount ? "Unknown" : ClickActorCases.ClickerAddress);
    }

    // The service's ask before the second account's write refuses after the circuit came to hold yet another account,
    // or was revoked: the first account's row and the refusal both name the account that clicked, with its address.
    [Theory]
    [MemberData(nameof(Withdrawals))]
    public async Task ARefusalAtALaterAsk_AfterTheAccountChangedAgain_IsRecordedUnderTheAccountThatClicked(bool byRevokingTheCircuit)
    {
        var page = PageFor(2);
        ClickActorCases.OpenedByAnotherAccount(_h, page, noCircuitAddress: true);
        AtTheReRead(2, byRevokingTheCircuit ? _h.RevokeTheCircuit : () => _h.SignInAs(ClickActorCases.Other, ClickActorCases.OtherSid));

        await Call(page, "RunApply");

        Assert.Equal(1, _dir.Calls.Count(call => call == StandInDirectory.WriteCall));
        var refused = _h.AuditRows().Single(row => Text(row, "result") == "Failed");
        AssertRefusalRow(refused, byRevokingTheCircuit ? "Authorization" : WriteRefusal.AccountChangedStep, foundAtRecheck: true);
        ClickActorCases.AssertEveryRecordNames(_h, ClickActorCases.Clicker, ClickActorCases.ClickerAddress);
    }

    // A signed-in account whose name throws when read: the run writes as it would have, nothing escapes the handler, and
    // its rows and mail name no account rather than the page-opener.
    [Fact]
    public async Task AnAccountWhoseNameThrows_WritesAsItWouldHave_AndNamesNoAccount()
    {
        var page = PageFor(2);
        ClickActorCases.OpenedByAnotherAccount(_h, page);
        _h.SignInWithANameThatThrows(ClickActorCases.ClickerSid);

        await Call(page, "RunApply");

        Assert.Equal(2, _dir.Calls.Count(call => call == StandInDirectory.WriteCall));
        Assert.Equal(1, _h.AdminNotifications());
        ClickActorCases.AssertEveryRecordNames(_h, null, ClickActorCases.CircuitAddress);
    }

    // ---- the page --------------------------------------------------------------------------------------------------

    // Runs once, at the n-th re-read of an account.
    private void AtTheReRead(int n, Action action)
    {
        var reads = 0;
        _dir.Seen += call =>
        {
            if (call == StandInDirectory.ReReadCall && ++reads == n)
                action();
        };
    }

    private Page PageFor(int accounts)
    {
        var page = new Page();
        _h.Inject(page, checksPrincipals: false);
        SetProperty(page, "LicenseService", _service);
        SetField(page, "authChecked", true);
        SetField(page, "ticketNumber", Ticket);
        SetField(page, "previewResult", new LicensePreviewResult(true, null, License, People.Take(accounts)
            .Select(person => new LicensePreviewRow(person.Upn,
                new ResolvedDirectoryPrincipal("AD", person.Upn, person.Upn, null, person.Upn, person.Dn, person.Guid.ToString(), null),
                "E1", License, null))
            .ToList()));
        return page;
    }

#pragma warning disable BL0006 // the page's render tree read back as text, the Comms10kOwnedJobsPageTests pattern
    // The page's text, and the string attributes it hands its components (the result banner's message among them).
    /// <summary>The completion row of the run's trace operation, which the service writes beside its own temp root.</summary>
    private System.Text.Json.JsonElement RunCompletion() =>
        Assert.Single(Directory.GetFiles(Path.Combine(_temp.Path, "ExchangeAdminWeb"), "exchangeadmin_*_trace.jsonl")
            .SelectMany(File.ReadAllLines)
            .Where(line => !string.IsNullOrWhiteSpace(line))
            .Select(line => System.Text.Json.JsonDocument.Parse(line).RootElement.Clone()),
            e => Text(e, "eventType") == "operation.complete" && Text(e, "action") == "BulkApply");

    private static string RenderedText(Page page)
    {
        using var builder = new RenderTreeBuilder();
        typeof(Page).GetMethod("BuildRenderTree", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(page, [builder]);
        // The check the renderer itself makes of a component's output: a tree left with an element open is refused.
        (typeof(RenderTreeBuilder).GetMethod("AssertTreeIsValid", BindingFlags.Instance | BindingFlags.NonPublic)
            ?? throw new InvalidOperationException("RenderTreeBuilder.AssertTreeIsValid not found - this test is stale"))
            .Invoke(builder, [page]);
        var frames = builder.GetFrames();
        return string.Join(" ", frames.Array.Take(frames.Count).Select(frame => frame.FrameType switch
        {
            Microsoft.AspNetCore.Components.RenderTree.RenderTreeFrameType.Text => frame.TextContent,
            Microsoft.AspNetCore.Components.RenderTree.RenderTreeFrameType.Markup => frame.MarkupContent,
            Microsoft.AspNetCore.Components.RenderTree.RenderTreeFrameType.Attribute => frame.AttributeValue as string ?? "",
            _ => "",
        }));
    }
#pragma warning restore BL0006

    // ---- the stand-ins ---------------------------------------------------------------------------------------------

    /// <summary>
    /// The directory a local session reads and writes: one writable controller its locator names, and the accounts, each
    /// known by its objectGUID and its current distinguished name. Each call is announced as it is taken.
    /// </summary>
    private sealed class StandInDirectory
    {
        public const string Controller = "dc1.contoso.test";
        public const string LocateCall = "directory: locate a writable controller";
        public const string ReReadCall = "directory: re-read the account";
        public const string WriteCall = "directory: write the attribute";
        public const string ReadBackCall = "directory: read back the account";

        private readonly object _lock = new();

        public sealed class Account
        {
            public required string Dn { get; set; }
            public required Guid Guid { get; init; }
            public string? Value { get; set; }
            public string? ValueBeforeTheRun { get; set; }
        }

        public List<Account> Accounts { get; } = [];

        public bool ControllerLocatable { get; set; } = true;

        /// <summary>A write returns cleanly and changes nothing.</summary>
        public bool WritesDropped { get; set; }

        public bool ReadBacksFail { get; set; }

        /// <summary>A read not sent to <see cref="Controller"/> is answered by one the run's writes have not reached.</summary>
        public bool OtherControllersLag { get; set; }

        public List<string> Calls { get; } = [];

        public List<string> WrittenIdentities { get; } = [];

        public List<string?> WriteServers { get; } = [];

        public List<string?> ReadBackServers { get; } = [];

        public event Action<string>? Seen;

        public string? ValueOf(int index) => Accounts[index].Value;

        private void Record(string call)
        {
            lock (_lock)
                Calls.Add(call);
            Seen?.Invoke(call);
        }

        public string? Locate(string domain, bool writable)
        {
            Record(LocateCall);
            return ControllerLocatable && writable && domain == "contoso.test" ? Controller : null;
        }

        // The re-read asks for the distinguished name; the read-back does not. Both go by objectGUID. Null for no such account.
        public Hashtable? Read(string identity, string? server, bool reRead)
        {
            Account? account = Guid.TryParse(identity, out var guid)
                ? Accounts.FirstOrDefault(a => a.Guid == guid)
                : Accounts.FirstOrDefault(a => string.Equals(a.Dn, identity, StringComparison.OrdinalIgnoreCase));
            if (reRead)
            {
                // Announced once it has answered: what a test does at the re-read happens after it, before the ask.
                var answered = account is null ? null : Answer(account, server);
                Record(ReReadCall);
                return answered;
            }

            Record(ReadBackCall);
            lock (_lock)
                ReadBackServers.Add(server);
            if (ReadBacksFail)
                return null;
            return account is null ? null : Answer(account, server);
        }

        private Hashtable Answer(Account account, string? server)
        {
            var value = OtherControllersLag && server != Controller ? account.ValueBeforeTheRun ?? "E1" : account.Value;
            return new Hashtable { ["DistinguishedName"] = account.Dn, ["ObjectGUID"] = account.Guid, ["extensionAttribute11"] = value };
        }

        public string? Write(string identity, string? server, string? value)
        {
            Record(WriteCall);
            lock (_lock)
            {
                WrittenIdentities.Add(identity);
                WriteServers.Add(server);
            }
            if (WritesDropped)
                return null;
            var account = Guid.TryParse(identity, out var guid)
                ? Accounts.FirstOrDefault(a => a.Guid == guid)
                : Accounts.FirstOrDefault(a => string.Equals(a.Dn, identity, StringComparison.OrdinalIgnoreCase));
            if (account is null)
                return $"Cannot find an object with identity: '{identity}' (stand-in).";
            account.ValueBeforeTheRun ??= account.Value;
            account.Value = value;
            return null;
        }

        public Runspace Session()
        {
            var state = InitialSessionState.CreateDefault();
            state.Variables.Add(new SessionStateVariableEntry("PSModuleAutoloadingPreference", "None", "no autoloading"));
            state.Variables.Add(new SessionStateVariableEntry("Dir", this, "the stand-in directory"));
            state.Commands.Add(new SessionStateFunctionEntry("Import-Module", "[CmdletBinding()] param($Name)"));
            state.Commands.Add(new SessionStateFunctionEntry("Get-ADDomainController", """
                [CmdletBinding()] param([switch]$Discover, $Service, [switch]$Writable, [switch]$ForceDiscover, $DomainName)
                $hostName = $global:Dir.Locate("$DomainName", [bool]$Writable)
                if ($hostName) { [pscustomobject]@{ HostName = $hostName; Domain = "$DomainName" } }
                else { Write-Error "No writable domain controller answered for $DomainName (stand-in)." }
                """));
            state.Commands.Add(new SessionStateFunctionEntry("Get-ADUser", """
                [CmdletBinding()] param($Identity, $Properties, $Credential, $Server)
                $found = $global:Dir.Read("$Identity", "$Server", [bool]($Properties -contains 'DistinguishedName'))
                if ($found) { [pscustomobject]$found }
                else { Write-Error "Cannot find an object with identity: '$Identity' (stand-in)." }
                """));
            state.Commands.Add(new SessionStateFunctionEntry("Set-ADUser", """
                [CmdletBinding()] param($Identity, $Replace, $Credential, $Server)
                $failure = $global:Dir.Write("$Identity", "$Server", $Replace['extensionAttribute11'])
                if ($failure) { Write-Error $failure }
                """));
            return RunspaceFactory.CreateRunspace(state);
        }
    }

    /// <summary>The real apply path, with the module's credential handed over and the session opened on the stand-in directory.</summary>
    private sealed class StandInLicensing(
        ProtectedPrincipalService protection, ProtectedPrincipalServicerService servicers, OperationTraceService trace, AuditService audit,
        StandInDirectory dir)
        : LicensingUpdatesService(null!, null!, protection, servicers, trace, audit, NullLogger<LicensingUpdatesService>.Instance)
    {
        internal override Runspace CreateDirectoryRunspace() => dir.Session();

        internal override Task<(string username, string password, string domain)?> GetApplyCredentialsAsync() =>
            Task.FromResult<(string username, string password, string domain)?>(("svc-licensing", "not-a-secret", "CONTOSO"));
    }
}
