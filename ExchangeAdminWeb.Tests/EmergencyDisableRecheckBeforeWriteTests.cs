using System.Security.Claims;
using System.Text.Json;
using ExchangeAdminWeb.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Components.Authorization;
using NSubstitute;
using static ExchangeAdminWeb.Tests.MigrationStubExchange;
using static ExchangeAdminWeb.Tests.SubmittedValueHarness;
using Page = ExchangeAdminWeb.Components.Pages.EmergencyDisable;

namespace ExchangeAdminWeb.Tests;

/// <summary>
/// Emergency Disable's writes asked for one by one: the operator's permission is asked as the last step before each of
/// the up to six writes of a disable, and before the revoke of Sign out again. Driven through the page, with the
/// module's own stand-in directory and Graph, over a circuit the test withdraws the permission from at a chosen moment.
/// </summary>
public sealed partial class EmergencyDisableSecondSignOutTests
{
    // Where a test withdraws the permission: at a step boundary (with the step about to run), as a directory session is
    // opened (with whether the run was on record by then), or as the cloud account is read.
    private Action<string>? _atStep;
    private Action<bool>? _atDirectorySession;
    private Action? _atCloudRead;

    // The section-access store the servicer entries are read from: its reads can be made to fail.
    private AttributeEditorHarness.SwitchableStore? _sectionStore;

    // Once the on-premises disable has been sent, a read of the account answers under this distinguished name.
    private string? _readAnswersAnotherNameAfterTheDisable;

    private const string NoLongerConfirmed = "Not made - your permission to disable accounts could no longer be confirmed.";

    /// <summary>The ways an operator stops being allowed between two asks.</summary>
    public enum Withdrawal
    {
        Denied,
        CircuitMarked,
        StoreUnreadable,
        AccountChanged,
    }

    /// <summary>
    /// The page, wired to a circuit whose operator, permission and revocation mark the test controls. The operator the
    /// circuit holds is <paramref name="circuit"/>'s, unless a test replaces the account (<see cref="Withdraw"/>).
    /// </summary>
    private Page PageOverACircuit(RecheckBeforeWriteHarness circuit)
    {
        var page = PageFor();
        var authState = Substitute.For<AuthenticationStateProvider>();
        authState.GetAuthenticationStateAsync().Returns(_ => Task.FromResult(new AuthenticationState(_pageOperator ?? circuit.CurrentOperator)));
        Set(page, "AuthStateProvider", authState);
        Set(page, "AuthorizationService", circuit.Authorization);
        Set(page, "Revocation", circuit.Revocation);
        return page;
    }

    private void Withdraw(RecheckBeforeWriteHarness circuit, Withdrawal how)
    {
        switch (how)
        {
            case Withdrawal.Denied:
                circuit.Permitted = false;
                break;
            case Withdrawal.CircuitMarked:
                circuit.MarkTheCircuitRevoked();
                break;
            case Withdrawal.StoreUnreadable:
                circuit.PermissionStoreUnreadable = true;
                break;
            default:
                _pageOperator = RecheckBeforeWriteHarness.SignedIn(@"EXAMPLE\someone-else", "S-1-5-21-1000-2000-3000-4004");
                break;
        }
    }

    private static string CauseOf(Withdrawal how) => how switch
    {
        Withdrawal.StoreUnreadable => "Not made - your permission to disable accounts could not be re-checked.",
        Withdrawal.AccountChanged => "Not made - the signed-in account changed while this operation was running.",
        _ => NoLongerConfirmed,
    };

    private static string RefusedAtOf(Withdrawal how) =>
        how == Withdrawal.AccountChanged ? WriteRefusal.AccountChangedStep : WriteRefusal.AuthorizationStep;

    /// <summary>A disable of a cloud account the run disables itself, with the lockdown move: every one of its six writes.</summary>
    private Page SixWriteDisable(RecheckBeforeWriteHarness circuit)
    {
        ConfigureTheLockdownOu();
        _synced = false;
        var page = PageOverACircuit(circuit);
        SetField(page, "moveToLockdownOu", true);
        return page;
    }

    // The writes of a six-write disable in the order they are sent, each by the step a test withdraws the permission
    // before, and the directory or Graph call that is its write.
    public static TheoryData<string> StepsAfterTheFirst() => new()
    {
        "ResetPassword", "LockdownMove", "LockdownStamp", "DisableEntra", "RevokeEntraSessions",
    };

    private static readonly string[] WriteOrder = ["DisableAD", "ResetPassword", "LockdownMove", "LockdownStamp", "DisableEntra", "RevokeEntraSessions"];

    // Withdrawn between two writes: the earlier writes stand and are reported, the later are not sent and are shown not made
    // with the cause; the run closes with its row, its owed decision and its notice, as every run that wrote closes.
    [Theory]
    [MemberData(nameof(StepsAfterTheFirst))]
    public async Task PermissionWithdrawnBetweenTwoWrites_TheEarlierStand_TheLaterAreNotSent_AndTheRunClosesAsEveryRunDoes(string before)
    {
        using var circuit = new RecheckBeforeWriteHarness();
        var page = SixWriteDisable(circuit);
        _atStep = next =>
        {
            if (next == before)
                Withdraw(circuit, Withdrawal.Denied);
        };

        RunWithChangeWhileSuspended(() => Call(page, "ExecuteDisable"), () => { });

        var result = Field<EmergencyDisableResult>(page, "disableResult")!;
        var cut = Array.IndexOf(WriteOrder, before);
        foreach (var step in WriteOrder[..cut])
            Assert.Contains(result.Steps, row => row.Step == step && row.Status == "OK");
        foreach (var step in WriteOrder[cut..])
            Assert.Contains(result.Steps, row => row.Step == step && row.Status == EmergencyDisableService.NotMadeStatus && row.Detail == NoLongerConfirmed);
        Assert.False(result.Success);

        // Nothing after the refusal was sent.
        Assert.Equal(cut > Array.IndexOf(WriteOrder, "DisableEntra"), _graphCalls.Contains("PATCH user"));
        Assert.DoesNotContain("POST revokeSignInSessions", _graphCalls);
        Assert.Equal(cut > Array.IndexOf(WriteOrder, "LockdownMove"), _directoryCalls.Any(call => call.StartsWith("Move-ADObject|", StringComparison.Ordinal)));
        Assert.Equal(cut > Array.IndexOf(WriteOrder, "LockdownStamp"), _directoryCalls.Contains(StampSent));

        // The run's sign-out was not made, so a sign-out is owed now, and said so.
        Assert.Contains(result.Steps, row => row.Step == "SecondSignOut" && row.Status == "OWED");

        // The closing row: the run's own, with what refused and that it was found at the re-check - and, since writes were
        // sent, not marked as attempting nothing.
        var closing = Assert.Single(AuditRows(_h.Root), row => Text(row, "action") == "EmergencyDisable");
        Assert.Equal("Failed", Text(closing, "result"));
        Assert.Equal(WriteRefusal.AuthorizationStep, Text(closing, "refusedAt"));
        Assert.True(closing.GetProperty(WriteRefusal.AtRecheckKey).GetBoolean());
        Assert.False(closing.TryGetProperty("mutationAttempted", out var attempted) && attempted.ValueKind == JsonValueKind.False);

        // The notice: sent, it names each step not made and why, and what is owed.
        var notice = Assert.Single(Mails(), mail => mail.Recipients.Contains(SecurityTeam, StringComparison.Ordinal));
        Assert.Equal($"{EmergencyDisableService.NotMadeStatus} - {NoLongerConfirmed}", notice.Details[before]);
        Assert.Contains("stopped among its writes", notice.Error, StringComparison.Ordinal);
        Assert.True(notice.Details.ContainsKey("What to do"));

        // The page shows it: the result, red, and the step table with the rows not made.
        var drawn = await Drawn(page);
        Assert.Contains("stopped among its writes", drawn, StringComparison.Ordinal);
        Assert.Contains(NoLongerConfirmed, drawn, StringComparison.Ordinal);
    }

    // Each way the permission goes - denied, the circuit's revocation mark set while the principal still passes, the store
    // unreadable, the signed-in account replaced - stops the run at the next write, in its own words.
    [Theory]
    [InlineData(Withdrawal.Denied)]
    [InlineData(Withdrawal.CircuitMarked)]
    [InlineData(Withdrawal.StoreUnreadable)]
    [InlineData(Withdrawal.AccountChanged)]
    public void EachWayThePermissionGoes_StopsTheRunAtTheNextWrite_SaidInItsOwnWords(Withdrawal how)
    {
        using var circuit = new RecheckBeforeWriteHarness();
        var page = SixWriteDisable(circuit);
        _atStep = next =>
        {
            if (next == "LockdownMove")
                Withdraw(circuit, how);
        };

        RunWithChangeWhileSuspended(() => Call(page, "ExecuteDisable"), () => { });

        var result = Field<EmergencyDisableResult>(page, "disableResult")!;
        Assert.Contains(result.Steps, row => row is { Step: "DisableAD", Status: "OK" });
        Assert.Contains(result.Steps, row => row is { Step: "ResetPassword", Status: "OK" });
        Assert.Contains(result.Steps, row => row.Step == "LockdownMove" && row.Status == EmergencyDisableService.NotMadeStatus && row.Detail == CauseOf(how));
        Assert.DoesNotContain(_directoryCalls, call => call.StartsWith("Move-ADObject|", StringComparison.Ordinal));
        Assert.DoesNotContain(_graphCalls, call => call != "GET user");

        var closing = Assert.Single(AuditRows(_h.Root), row => Text(row, "action") == "EmergencyDisable");
        Assert.Equal(RefusedAtOf(how), Text(closing, "refusedAt"));
        Assert.Single(Mails(), mail => mail.Recipients.Contains(SecurityTeam, StringComparison.Ordinal));
        Assert.Contains(CauseOf(how), Field<(bool success, string message)?>(page, "operationResult")!.Value.message
            .Replace("The run stopped among its writes: ", "Not made - ", StringComparison.Ordinal), StringComparison.Ordinal);
    }

    // The page opened under another account and the click refused at its first ask: the refusal row names the account the
    // ask read, not the page-load account; and one that read no usable account says Unknown. For each of the three
    // handlers that make a first ask.
    [Theory]
    [InlineData("ExecuteDisable", "EmergencyDisable_Refused", false)]
    [InlineData("CheckSignOutAgain", "EmergencyDisable_SecondSignOut_Refused", false)]
    [InlineData("SignOutAgain", "EmergencyDisable_SecondSignOut_Refused", false)]
    [InlineData("ExecuteDisable", "EmergencyDisable_Refused", true)]
    [InlineData("CheckSignOutAgain", "EmergencyDisable_SecondSignOut_Refused", true)]
    [InlineData("SignOutAgain", "EmergencyDisable_SecondSignOut_Refused", true)]
    public void ARefusalAtTheFirstAsk_IsRecordedUnderTheAccountTheAskRead(string handler, string action, bool readNoAccount)
    {
        var page = PageFor(authorized: readNoAccount);
        if (readNoAccount)
            _pageOperator = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.Name, @"EXAMPLE\no-account-sid")], "Negotiate"));
        SetField(page, "currentUser", @"EXAMPLE\opened-the-page");
        if (handler == "SignOutAgain")
        {
            SetField(page, "signOutPlan", "what confirming will do");
            SetField(page, "signOutShown", Field<CloudLookup>(page, "cloudShown"));
        }

        RunWithChangeWhileSuspended(() => Call(page, handler), () => { });

        Assert.DoesNotContain(_directoryCalls, call => call.StartsWith("Set-", StringComparison.Ordinal) || call.StartsWith("Move-", StringComparison.Ordinal));
        Assert.DoesNotContain("POST revokeSignInSessions", _graphCalls);
        var row = Assert.Single(AuditRows(_h.Root));
        Assert.Equal(action, Text(row, "action"));
        RecheckBeforeWriteHarness.AssertRefusalRow(row, WriteRefusal.AuthorizationStep, foundAtRecheck: false);
        Assert.Equal(readNoAccount ? "Unknown" : "operator", Text(row, "user"));
        Assert.Empty(Mails());
    }

    // ---- every row and notice of a click names the account its first ask read, with that account's address -----------

    /// <summary>
    /// The page opened under one account, the circuit holding another now, as <see cref="ClickActorCases"/> sets them. Set
    /// here, through the page's own type: the drawn page these tests use is a subclass, whose base's fields the shared
    /// helper's lookup does not see.
    /// </summary>
    private void OpenedByAnotherAccount(Page page, bool noCircuitAddress = false)
    {
        SetField(page, "currentUser", ClickActorCases.Opener);
        SetField(page, "clientIpAddress", noCircuitAddress ? ClickActorCases.OpenerAddress : ClickActorCases.CircuitAddress);
        if (noCircuitAddress)
        {
            _pageClientInfo.IpAddress = "Unknown";
            _pageClientInfo.StoreForUser(ClickActorCases.Opener, ClickActorCases.OpenerAddress, "agent");
            _pageClientInfo.StoreForUser(ClickActorCases.Clicker, ClickActorCases.ClickerAddress, "agent");
            _pageClientInfo.StoreForUser(ClickActorCases.Other, ClickActorCases.OtherAddress, "agent");
        }

        _pageOperator = RecheckBeforeWriteHarness.SignedIn(ClickActorCases.Clicker, ClickActorCases.ClickerSid);
    }

    /// <summary>There is a row, and every row and notice of the click names the account (Unknown when null) and carries the address.</summary>
    private void AssertEveryRecordNames(string? account, string address)
    {
        var rows = AuditRows(_h.Root);
        Assert.NotEmpty(rows);
        foreach (var row in rows)
        {
            Assert.Equal(account is null ? "Unknown" : ClickActorCases.RowUser(account), Text(row, "user"));
            Assert.Equal(address, Text(row, "ip"));
        }

        foreach (var notice in _email.ReceivedCalls().Where(call => call.GetMethodInfo().Name is nameof(EmailService.SendModuleNotificationAsync)
                     or nameof(EmailService.SendAdminNotificationAsync)))
        {
            var arguments = notice.GetArguments();
            var (named, at) = notice.GetMethodInfo().Name == nameof(EmailService.SendModuleNotificationAsync) ? (1, 2) : (0, 1);
            Assert.Equal(account ?? "Unknown", arguments[named]);
            Assert.Equal(address, arguments[at]);
        }
    }

    private void StageASignOut(Page page, string handler)
    {
        if (handler != "SignOutAgain")
            return;
        SetField(page, "signOutPlan", "what confirming will do");
        SetField(page, "signOutShown", Field<CloudLookup>(page, "cloudShown"));
    }

    // The page opened under one account and each handler clicked under another, who is allowed: every row and notice
    // names the account that clicked, with the circuit's address.
    [Theory]
    [InlineData("ExecuteDisable")]
    [InlineData("CheckSignOutAgain")]
    [InlineData("SignOutAgain")]
    public void AnAllowedClick_UnderAnotherAccount_IsRecordedAndNoticedUnderTheAccountThatClicked(string handler)
    {
        var page = PageFor();
        OpenedByAnotherAccount(page);
        StageASignOut(page, handler);

        RunWithChangeWhileSuspended(() => Call(page, handler), () => { });

        if (handler == "ExecuteDisable")
        {
            Assert.True(Field<EmergencyDisableResult>(page, "disableResult")!.DisabledOnPremises);
            Assert.NotEmpty(Mails());
        }

        AssertEveryRecordNames(ClickActorCases.Clicker, ClickActorCases.CircuitAddress);
    }

    // With no circuit address, each account with an address of its own: a click, allowed or refused at its first ask,
    // carries the address of the account that clicked; with no account read, Unknown, never the page-opener's.
    [Theory]
    [InlineData("ExecuteDisable", true, false)]
    [InlineData("CheckSignOutAgain", true, false)]
    [InlineData("SignOutAgain", true, false)]
    [InlineData("ExecuteDisable", false, false)]
    [InlineData("SignOutAgain", false, true)]
    public void AClickWithNoCircuitAddress_CarriesTheAddressOfTheAccountItNames(string handler, bool allowed, bool readNoAccount)
    {
        var page = PageFor(authorized: allowed);
        OpenedByAnotherAccount(page, noCircuitAddress: true);
        if (readNoAccount)
            _pageOperator = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.Name, ClickActorCases.Clicker)], "Negotiate"));
        StageASignOut(page, handler);

        RunWithChangeWhileSuspended(() => Call(page, handler), () => { });

        Assert.Equal(allowed && handler == "ExecuteDisable", _directoryCalls.Any(call => call.StartsWith("Set-", StringComparison.Ordinal)));
        AssertEveryRecordNames(readNoAccount ? null : ClickActorCases.Clicker, readNoAccount ? "Unknown" : ClickActorCases.ClickerAddress);
    }

    // The ask before a later write of the disable refuses after the circuit came to hold yet another account, or was
    // marked revoked: the run's rows and its notice name the account that clicked, with its address.
    [Theory]
    [InlineData(Withdrawal.AccountChanged)]
    [InlineData(Withdrawal.CircuitMarked)]
    public void ARefusalAtALaterAsk_AfterTheAccountChangedAgain_IsRecordedUnderTheAccountThatClicked(Withdrawal how)
    {
        using var circuit = new RecheckBeforeWriteHarness();
        var page = SixWriteDisable(circuit);
        OpenedByAnotherAccount(page, noCircuitAddress: true);
        _atStep = next =>
        {
            if (next != "LockdownMove")
                return;
            if (how == Withdrawal.AccountChanged)
                _pageOperator = RecheckBeforeWriteHarness.SignedIn(ClickActorCases.Other, ClickActorCases.OtherSid);
            else
                Withdraw(circuit, how);
        };

        RunWithChangeWhileSuspended(() => Call(page, "ExecuteDisable"), () => { });

        var result = Field<EmergencyDisableResult>(page, "disableResult")!;
        Assert.Contains(result.Steps, row => row.Step == "LockdownMove" && row.Status == EmergencyDisableService.NotMadeStatus && row.Detail == CauseOf(how));
        var closing = Assert.Single(AuditRows(_h.Root), row => Text(row, "action") == "EmergencyDisable");
        Assert.Equal(RefusedAtOf(how), Text(closing, "refusedAt"));
        AssertEveryRecordNames(ClickActorCases.Clicker, ClickActorCases.ClickerAddress);
    }

    // A signed-in account whose name throws when read: the disable is made as it would have been, nothing escapes the
    // handler, and its rows and notices name no account rather than the page-opener.
    [Fact]
    public void AnAccountWhoseNameThrows_DisablesAsItWouldHave_AndNamesNoAccount()
    {
        var page = PageFor();
        OpenedByAnotherAccount(page);
        _pageOperator = RecheckBeforeWriteHarness.SignedInWithANameThatThrows(ClickActorCases.ClickerSid);

        RunWithChangeWhileSuspended(() => Call(page, "ExecuteDisable"), () => { });

        Assert.True(Field<EmergencyDisableResult>(page, "disableResult")!.DisabledOnPremises);
        Assert.NotEmpty(Mails());
        AssertEveryRecordNames(null, ClickActorCases.CircuitAddress);
    }

    // Withdrawn before the run goes on record: the ask before the begun row refuses. Nothing is written, no begun row is
    // left, and it is recorded and said as a disable refused before any write: its refusal row, no notice.
    [Fact]
    public async Task PermissionWithdrawnBeforeTheRunIsOnRecord_IsAPlainRefusal_NoBegunRow_NoNotice()
    {
        using var circuit = new RecheckBeforeWriteHarness();
        var page = SixWriteDisable(circuit);
        _atDirectorySession = begun =>
        {
            if (!begun)
                Withdraw(circuit, Withdrawal.Denied);
        };

        RunWithChangeWhileSuspended(() => Call(page, "ExecuteDisable"), () => { });

        Assert.DoesNotContain(_directoryCalls, call => call.StartsWith("Set-", StringComparison.Ordinal) || call.StartsWith("Move-", StringComparison.Ordinal));
        Assert.DoesNotContain("PATCH user", _graphCalls);
        Assert.DoesNotContain("POST revokeSignInSessions", _graphCalls);
        Assert.DoesNotContain(SubmittedValueHarness.AuditRows(_h.Root), row => Text(row, "action") == EmergencyDisableService.BegunAction);
        var row = Assert.Single(AuditRows(_h.Root));
        Assert.Equal("EmergencyDisable_Refused", Text(row, "action"));
        RecheckBeforeWriteHarness.AssertRefusalRow(row, WriteRefusal.AuthorizationStep, foundAtRecheck: true);
        Assert.Empty(Mails());

        Assert.Equal((false, "Authorization denied."), Field<(bool success, string message)?>(page, "operationResult")!.Value);
        Assert.Contains("Authorization denied.", await Drawn(page), StringComparison.Ordinal);
    }

    // Withdrawn after the run is on record and before its first write: the run's own closing row closes its begun row,
    // with every write not made and nothing attempted; no notice; the page says this run sent no disable, and the account's state as it last read it.
    [Theory]
    [InlineData(Withdrawal.Denied)]
    [InlineData(Withdrawal.StoreUnreadable)]
    public async Task PermissionWithdrawnAtTheFirstWrite_ClosesTheBegunRunWithNothingAttempted_AndMailsNobody(Withdrawal how)
    {
        using var circuit = new RecheckBeforeWriteHarness();
        var page = SixWriteDisable(circuit);
        _atDirectorySession = begun =>
        {
            if (begun)
                Withdraw(circuit, how);
        };

        RunWithChangeWhileSuspended(() => Call(page, "ExecuteDisable"), () => { });

        Assert.DoesNotContain(_directoryCalls, call => call.StartsWith("Set-", StringComparison.Ordinal) || call.StartsWith("Move-", StringComparison.Ordinal));
        Assert.DoesNotContain(_graphCalls, call => call != "GET user");

        var result = Field<EmergencyDisableResult>(page, "disableResult")!;
        foreach (var step in WriteOrder.Where(step => step != "LockdownStamp"))
            Assert.Contains(result.Steps, row => row.Step == step && row.Status == EmergencyDisableService.NotMadeStatus && row.Detail == CauseOf(how));

        var begunRow = Assert.Single(SubmittedValueHarness.AuditRows(_h.Root), row => Text(row, "action") == EmergencyDisableService.BegunAction);
        var closing = Assert.Single(AuditRows(_h.Root));
        Assert.Equal("EmergencyDisable", Text(closing, "action"));
        Assert.Equal(begunRow.GetProperty("operationId").GetString(), closing.GetProperty("operationId").GetString());
        RecheckBeforeWriteHarness.AssertRefusalRow(closing, WriteRefusal.AuthorizationStep, foundAtRecheck: true);
        Assert.Empty(Mails());

        var said = $"{CauseOf(how)} Nothing was written: this run sent no disable, and when it last read the account, before the refusal, it was enabled on-premises.";
        var shown = Field<(bool success, string message)?>(page, "operationResult")!.Value;
        Assert.False(shown.success);
        Assert.StartsWith(said, shown.message, StringComparison.Ordinal);
        Assert.Contains("this run sent no disable", await Drawn(page), StringComparison.Ordinal);
    }

    // The account changed in the directory between its protection check and a write: the write is not sent, and the run
    // says so, at that write, as every refusal is said.
    [Fact]
    public void TheAccountChangedInTheDirectoryBeforeAWrite_IsNotWritten_AndSaidAsThat()
    {
        using var circuit = new RecheckBeforeWriteHarness();
        _readAnswersAnotherNameAfterTheDisable = "CN=Alex Doe,OU=Elsewhere,DC=example,DC=test";
        var page = SixWriteDisable(circuit);

        RunWithChangeWhileSuspended(() => Call(page, "ExecuteDisable"), () => { });

        var result = Field<EmergencyDisableResult>(page, "disableResult")!;
        Assert.Contains(result.Steps, row => row is { Step: "DisableAD", Status: "OK" });
        Assert.Contains(result.Steps, row => row.Step == "ResetPassword" && row.Status == EmergencyDisableService.NotMadeStatus
            && row.Detail == "Not made - the account changed in the directory since it was checked.");
        Assert.DoesNotContain(_directoryCalls, call => call.StartsWith("Set-ADAccountPassword|", StringComparison.Ordinal));
        var closing = Assert.Single(AuditRows(_h.Root), row => Text(row, "action") == "EmergencyDisable");
        Assert.Equal(EmergencyDisableService.ChangedInTheDirectoryStep, Text(closing, "refusedAt"));

        // The disable was written: the refusal names the write it withheld, and never says that nothing was written.
        var refusal = Assert.Single(result.Steps, row => row.Step == EmergencyDisableService.RefusedStep).Detail!;
        Assert.Contains("the password reset was not sent, nor any write after it", refusal, StringComparison.Ordinal);
        Assert.DoesNotContain("nothing was written", refusal, StringComparison.OrdinalIgnoreCase);
        var notice = Assert.Single(Mails(), mail => mail.Recipients.Contains(SecurityTeam, StringComparison.Ordinal));
        Assert.DoesNotContain("nothing was written", notice.Details[EmergencyDisableService.RefusedStep], StringComparison.OrdinalIgnoreCase);
    }

    // Refused after the on-premises disable of a synced account: the skipped cloud disable's row says what the disable
    // came to - made, or not confirmed - never "the on-premises disable was NOT made" beside a disable that was.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void RefusedAfterTheDisable_TheSkippedCloudDisableSaysWhatTheDisableCameTo(bool disableNotConfirmed)
    {
        using var circuit = new RecheckBeforeWriteHarness();
        if (disableNotConfirmed)
        {
            _disableEndsInAnError = "made";
            _readBackCannotBeMade = true;
        }
        var page = PageOverACircuit(circuit);
        _atStep = next =>
        {
            if (next == "ResetPassword")
                Withdraw(circuit, Withdrawal.Denied);
        };

        RunWithChangeWhileSuspended(() => Call(page, "ExecuteDisable"), () => { });

        var result = Field<EmergencyDisableResult>(page, "disableResult")!;
        Assert.Equal(disableNotConfirmed ? ReadBackText.NotConfirmed : "OK", Assert.Single(result.Steps, step => step.Step == "DisableAD").Status);
        var expected = disableNotConfirmed
            ? EmergencyDisableService.SyncedCloudDisableSkipped(false, disableNotConfirmed: true)
            : EmergencyDisableService.SyncedCloudDisableSkipped(true);
        Assert.Equal(new DisableStepResult("DisableEntra", "SKIPPED", expected), Assert.Single(result.Steps, step => step.Step == "DisableEntra"));
        Assert.DoesNotContain(result.Steps, step => (step.Detail ?? "").Contains("disable was NOT made", StringComparison.Ordinal));

        var notice = Assert.Single(Mails(), mail => mail.Recipients.Contains(SecurityTeam, StringComparison.Ordinal));
        Assert.Equal($"SKIPPED - {expected}", notice.Details["DisableEntra"]);
    }

    // The four directory writes in the order they are issued, each on a worker of its own.
    private static readonly string[] DirectoryWriteOrder = ["DisableAD", "ResetPassword", "LockdownMove", "LockdownStamp"];

    public static TheoryData<string, bool> EachDirectoryWrite_WithAndWithoutAnotherObjectAtTheOldName()
    {
        var data = new TheoryData<string, bool>();
        foreach (var write in DirectoryWriteOrder)
        {
            data.Add(write, true);
            data.Add(write, false);
        }
        return data;
    }

    // The account moved by someone else while a directory write's ask is held - another object taking the name it had, or
    // nothing at it. The read at the write's issue, by the account's GUID, finds it elsewhere: that write is not sent, nor
    // is any after it - nothing is written to the name it had, nor in the cloud - and the run stops through its refusal,
    // never a FAILED step it walks past.
    [Theory]
    [MemberData(nameof(EachDirectoryWrite_WithAndWithoutAnotherObjectAtTheOldName))]
    public async Task TheAccountMovedWhileAWritesAskIsHeld_ThatWriteAndEveryLaterOneAreNotSent_AndTheRunStops(string write, bool anotherObjectAtTheOldName)
    {
        ConfigureTheLockdownOu();
        _synced = false;
        _anotherObjectAtTheOldName = anotherObjectAtTheOldName;
        var cut = Array.IndexOf(DirectoryWriteOrder, write);
        var issued = 0;
        AuthorizationRecheck.WorkerQueuedBeforeTheClaim.Value = () =>
        {
            if (issued++ == cut)
                _directoryCalls.Add(MovedMeanwhile);
        };

        var result = await DisableAsShown(Account, lockdown: true);

        var moved = _directoryCalls.IndexOf(MovedMeanwhile);
        Assert.True(moved >= 0, "The account was not moved while the ask was held.");
        Assert.DoesNotContain(_directoryCalls.Skip(moved), call => call.StartsWith("Set-", StringComparison.Ordinal) || call.StartsWith("Move-", StringComparison.Ordinal));
        foreach (var earlier in DirectoryWriteOrder[..cut])
            Assert.Equal("OK", Assert.Single(result.Steps, step => step.Step == earlier).Status);
        Assert.Equal(
            new DisableStepResult(write, EmergencyDisableService.NotMadeStatus, "Not made - the account changed in the directory since it was checked."),
            Assert.Single(result.Steps, step => step.Step == write));
        Assert.DoesNotContain(result.Steps, step => step.Status == "FAILED");
        Assert.DoesNotContain("PATCH user", _graphCalls);
        Assert.DoesNotContain("POST revokeSignInSessions", _graphCalls);

        Assert.Equal(EmergencyDisableService.ChangedInTheDirectoryStep, Text(ClosingRow(), "refusedAt"));
        Assert.False(result.Success);

        // A run that had written closes with its notice; one stopped at its first write sent nothing and mails nobody.
        Assert.Equal(cut == 0 ? 0 : 1, Mails().Count(mail => mail.Recipients.Contains(SecurityTeam, StringComparison.Ordinal)));
    }

    // Refused at the revoke, for a synced account read no longer synced just before it: what is owed is decided on that
    // read - the cloud account needs a direct disable no sync will make - never "propagates on the next sync".
    [Fact]
    public async Task RefusedAtTheRevoke_AnAccountReadNoLongerSynced_IsOwedAsOneNoSyncWillDisable()
    {
        using var circuit = new RecheckBeforeWriteHarness();
        _notSyncedFromRead = 2;
        var page = PageOverACircuit(circuit);
        _atStep = next =>
        {
            if (next == "RevokeEntraSessions")
                Withdraw(circuit, Withdrawal.Denied);
        };

        RunWithChangeWhileSuspended(() => Call(page, "ExecuteDisable"), () => { });

        var result = Field<EmergencyDisableResult>(page, "disableResult")!;
        Assert.DoesNotContain("POST revokeSignInSessions", _graphCalls);
        Assert.Equal(new DisableStepResult("DisableEntra", EmergencyDisableService.NotMadeStatus, CloudLookupText.NoLongerSyncedAtTheRevoke),
            Assert.Single(result.Steps, step => step.Step == "DisableEntra"));
        Assert.False(result.CloudSynced);
        Assert.Equal(SecondSignOutState.OwedNowAndAfterSync, result.SecondSignOut);
        Assert.Contains(SecondSignOutText.NotSyncedLeftEnabled, Assert.Single(result.Steps, step => step.Step == "SecondSignOut").Detail, StringComparison.Ordinal);
        Assert.DoesNotContain(result.Steps, step => (step.Detail ?? "").Contains("next directory sync", StringComparison.Ordinal));

        Assert.Equal(nameof(SecondSignOutState.OwedNowAndAfterSync), Text(ClosingRow(), "secondSignOut"));
        Assert.Single(AuditRows(_h.Root), row => Text(row, "action") == "EmergencyDisable_SecondSignOutOwed");
        var notice = Assert.Single(Mails(), mail => mail.Recipients.Contains(SecurityTeam, StringComparison.Ordinal));
        Assert.Contains(SecondSignOutText.NotSyncedLeftEnabled, string.Join(" ", notice.Details.Values), StringComparison.Ordinal);
        Assert.DoesNotContain("propagates to Entra on next directory sync", string.Join(" ", notice.Details.Values), StringComparison.Ordinal);

        Assert.True(PageSaysASignOutIsOwed(page));
        Assert.Matches(SignOutAgainButton, await Drawn(page));
    }

    // Refused at the revoke, for a synced account the cloud showed already disabled and whose on-premises disable failed:
    // the account is disabled somewhere and its sessions were never revoked, so a sign-out is owed now - decided on the
    // cloud state observed, never on "the cloud step is not OK".
    [Fact]
    public async Task RefusedAtTheRevoke_ACloudAccountObservedDisabled_IsStillOwedItsSignOutNow()
    {
        using var circuit = new RecheckBeforeWriteHarness();
        _cloudEnabled = false;
        _enabledOnPremises = true;
        _directoryRefusesTheDisable = true;
        var page = PageOverACircuit(circuit);
        _atStep = next =>
        {
            if (next == "RevokeEntraSessions")
                Withdraw(circuit, Withdrawal.Denied);
        };

        RunWithChangeWhileSuspended(() => Call(page, "ExecuteDisable"), () => { });

        var result = Field<EmergencyDisableResult>(page, "disableResult")!;
        Assert.Equal("FAILED", Assert.Single(result.Steps, step => step.Step == "DisableAD").Status);
        Assert.DoesNotContain("POST revokeSignInSessions", _graphCalls);
        Assert.Equal(SecondSignOutState.OwedNow, result.SecondSignOut);
        Assert.Equal("OWED", Assert.Single(result.Steps, step => step.Step == "SecondSignOut").Status);

        Assert.Equal(nameof(SecondSignOutState.OwedNow), Text(ClosingRow(), "secondSignOut"));
        Assert.Single(AuditRows(_h.Root), row => Text(row, "action") == "EmergencyDisable_SecondSignOutOwed");
        var notice = Assert.Single(Mails(), mail => mail.Recipients.Contains(SecurityTeam, StringComparison.Ordinal));
        Assert.Contains("NOW", notice.Details["SecondSignOut"], StringComparison.Ordinal);

        Assert.True(PageSaysASignOutIsOwed(page));
        Assert.Matches(SignOutAgainButton, await Drawn(page));
    }

    // Several cloud accounts carry the SID, the disable is made, and the reset is refused: the sign-out owed BY HAND is a
    // step of the run, on the page and in the notice - not only in the audit - and no button offers to settle it.
    [Fact]
    public async Task RefusedAfterTheDisable_ASignOutOwedByHand_IsShownToTheOperator()
    {
        _sidSearchBody = $$"""
            {"value":[{"id":"{{CloudId}}","onPremisesSecurityIdentifier":"{{AccountSid}}"},
                      {"id":"00000000-0000-4000-8000-000000000002","onPremisesSecurityIdentifier":"{{AccountSid}}"}]}
            """;
        using var circuit = new RecheckBeforeWriteHarness();
        var page = PageOverACircuit(circuit);
        _atStep = next =>
        {
            if (next == "ResetPassword")
                Withdraw(circuit, Withdrawal.Denied);
        };

        RunWithChangeWhileSuspended(() => Call(page, "ExecuteDisable"), () => { });

        var result = Field<EmergencyDisableResult>(page, "disableResult")!;
        Assert.Equal(SecondSignOutState.OwedByHand, result.SecondSignOut);
        Assert.Equal(new DisableStepResult("SecondSignOut", "OWED", SecondSignOutText.OwedByHand),
            Assert.Single(result.Steps, step => step.Step == "SecondSignOut"));
        Assert.Equal(nameof(SecondSignOutState.OwedByHand), Text(ClosingRow(), "secondSignOut"));
        var notice = Assert.Single(Mails(), mail => mail.Recipients.Contains(SecurityTeam, StringComparison.Ordinal));
        Assert.Equal($"OWED - {SecondSignOutText.OwedByHand}", notice.Details["SecondSignOut"]);

        Assert.StartsWith(SecondSignOutText.OwedByHand, Field<string>(page, "secondSignOutNotice"), StringComparison.Ordinal);
        var drawn = await Drawn(page);
        Assert.Contains("A sign-out is OWED BY HAND", drawn, StringComparison.Ordinal);
        Assert.DoesNotMatch(SignOutAgainButton, drawn);
    }

    // Another administrator edits the Notes while the stamp's ask is held: the stamp, built from the Notes read before,
    // is not written - the edit survives - the move stands, and the stamp and the run's closing say why.
    [Fact]
    public async Task NotesEditedWhileTheStampsAskIsHeld_AreKept_TheMoveStands_AndTheStampSaysSo()
    {
        ConfigureTheLockdownOu();
        var issued = 0;
        AuthorizationRecheck.WorkerQueuedBeforeTheClaim.Value = () =>
        {
            if (++issued == 4)
                _directoryCalls.Add(NotesEditedMeanwhile);
        };

        var result = await DisableAsShown(Account, lockdown: true);

        Assert.Contains(NotesEditedMeanwhile, _directoryCalls);
        Assert.DoesNotContain(StampSent, _directoryCalls);
        Assert.Equal("OK", Assert.Single(result.Steps, step => step.Step == "LockdownMove").Status);
        Assert.Equal(new DisableStepResult("LockdownStamp", "FAILED", EmergencyDisableService.NotesChangedWhileAsked("OU=Staff,DC=example,DC=test")),
            Assert.Single(result.Steps, step => step.Step == "LockdownStamp"));
        Assert.Equal(nameof(LockdownStampOutcome.Failed), Text(ClosingRow(), "lockdownStampOutcome"));
        var notice = Assert.Single(Mails(), mail => mail.Recipients.Contains(SecurityTeam, StringComparison.Ordinal));
        Assert.Contains("The previous OU was NOT recorded on the account", notice.Details["Lockdown"], StringComparison.Ordinal);
    }

    // A protected account whose servicer grant moves from one group to another during the run, the operator in both: the
    // closing row names the grant the last write was sent under, and both, in order - not the one held before the first.
    [Fact]
    public void TheServicerGrantMovesDuringTheRun_TheClosingRowNamesTheGrantsTheWritesHeld()
    {
        _servicerGroup = RecheckBeforeWriteHarness.ServicerGroup;
        _protection = ProtectedPrincipalResult.Protected("listed as a protected user", "user:alex");
        using var circuit = new RecheckBeforeWriteHarness();
        var page = PageOverACircuit(circuit);
        _atStep = next =>
        {
            if (next == "ResetPassword")
                new ExchangeAdminWeb.Services.Storage.SectionAccessRepository(_sectionStore!).SaveAll(new Dictionary<string, string[]>
                {
                    [ProtectedPrincipalServicerService.SectionKeyFor("EmergencyDisable")] = [RecheckBeforeWriteHarness.OtherServicerGroup],
                    ["EmergencyDisable"] = ["S-1-5-21-1-2-3-500"],
                });
        };

        RunWithChangeWhileSuspended(() => Call(page, "ExecuteDisable"), () => { });

        Assert.Contains("POST revokeSignInSessions", _graphCalls);
        var closing = ClosingRow();
        Assert.Contains(RecheckBeforeWriteHarness.OtherServicerGroup, Text(closing, ProtectedPrincipalServicing.AuditKey), StringComparison.Ordinal);
        var held = closing.GetProperty(EmergencyDisableService.ServicedNotesHeldKey).EnumerateArray().Select(note => note.GetString()!).ToList();
        Assert.Equal(2, held.Count);
        Assert.Contains(RecheckBeforeWriteHarness.ServicerGroup, held[0], StringComparison.Ordinal);
        Assert.Contains(RecheckBeforeWriteHarness.OtherServicerGroup, held[1], StringComparison.Ordinal);
    }

    // No directory write went out (their sessions could not be opened), the cloud disable's connection was never made, and
    // the revoke's ask refuses: nothing reached either directory, so the run closes as one that wrote nothing - its closing
    // row marked as attempting nothing, and no notice - not as a partial run.
    [Fact]
    public void AGraphWriteProvenNotSent_IsNotASendOfTheRun()
    {
        using var circuit = new RecheckBeforeWriteHarness();
        _synced = false;
        _writeSessionsCannotBeOpened = true;
        _cloudDisableNeverConnects = true;
        var page = PageOverACircuit(circuit);
        _atStep = next =>
        {
            if (next == "RevokeEntraSessions")
                Withdraw(circuit, Withdrawal.Denied);
        };

        RunWithChangeWhileSuspended(() => Call(page, "ExecuteDisable"), () => { });

        Assert.Contains("PATCH user", _graphCalls);
        Assert.DoesNotContain("POST revokeSignInSessions", _graphCalls);
        Assert.DoesNotContain(_directoryCalls, call => call.StartsWith("Set-", StringComparison.Ordinal));
        var closing = ClosingRow();
        Assert.False(closing.GetProperty("mutationAttempted").GetBoolean());
        Assert.Empty(Mails());
    }

    // A password reset whose answer was lost, then a refusal at the move: the closing row's detail is the refusal, and each
    // step's outcome - the reset NOT CONFIRMED among them - is in the row's own fields.
    [Fact]
    public void AResetNotConfirmed_ThenARefusalAtTheMove_TheClosingRowKeepsEveryStepsOutcome()
    {
        using var circuit = new RecheckBeforeWriteHarness();
        _passwordResetIsNotAnswered = true;
        var page = SixWriteDisable(circuit);
        _atStep = next =>
        {
            if (next == "LockdownMove")
                Withdraw(circuit, Withdrawal.Denied);
        };

        RunWithChangeWhileSuspended(() => Call(page, "ExecuteDisable"), () => { });

        var closing = ClosingRow();
        Assert.Contains("stopped among its writes", Text(closing, "error"), StringComparison.Ordinal);
        var outcomes = closing.GetProperty(EmergencyDisableService.StepOutcomesKey);
        Assert.Equal("OK", outcomes.GetProperty("DisableAD").GetString());
        Assert.Equal(ReadBackText.NotConfirmed, outcomes.GetProperty("ResetPassword").GetString());
        Assert.Equal(EmergencyDisableService.NotMadeStatus, outcomes.GetProperty("LockdownMove").GetString());
        Assert.Equal(EmergencyDisableService.NotMadeStatus, outcomes.GetProperty("RevokeEntraSessions").GetString());
    }

    // The read at a write's issue cannot be made - the directory stops answering while the ask is held: a directory that
    // cannot be reached is not an account that changed. That write is not sent and its step fails, said as not verified;
    // the run goes on as it always did, and the cloud account is still disabled and signed out, each behind its own ask.
    // The directory's definite answer that no object has the GUID is a change: the run stops there.
    [Theory]
    [InlineData("DisableAD", false)]
    [InlineData("DisableAD", true)]
    [InlineData("ResetPassword", false)]
    [InlineData("ResetPassword", true)]
    public async Task TheReadAtAWritesIssue_CannotBeMade_TheRunGoesOn_ButADefiniteNotFoundStopsIt(string write, bool definiteNotFound)
    {
        _synced = false;
        var cut = Array.IndexOf(DirectoryWriteOrder, write);
        var issued = 0;
        AuthorizationRecheck.WorkerQueuedBeforeTheClaim.Value = () =>
        {
            if (issued++ == cut)
                _directoryCalls.Add(definiteNotFound ? DeletedMeanwhile : DirectoryDownMeanwhile);
        };

        var result = await DisableAsShown(Account);

        var step = Assert.Single(result.Steps, row => row.Step == write);
        var cause = _directoryCalls.IndexOf(definiteNotFound ? DeletedMeanwhile : DirectoryDownMeanwhile);
        Assert.True(cause >= 0, "The directory did not change while the ask was held.");
        Assert.DoesNotContain(_directoryCalls.Skip(cause), call => call.StartsWith("Set-", StringComparison.Ordinal));
        Assert.False(result.Success);
        var notice = Mails().Where(mail => mail.Recipients.Contains(SecurityTeam, StringComparison.Ordinal)).ToList();

        if (definiteNotFound)
        {
            Assert.Equal(new DisableStepResult(write, EmergencyDisableService.NotMadeStatus, "Not made - the account changed in the directory since it was checked."), step);
            Assert.DoesNotContain("PATCH user", _graphCalls);
            Assert.DoesNotContain("POST revokeSignInSessions", _graphCalls);
            Assert.Equal(EmergencyDisableService.ChangedInTheDirectoryStep, Text(ClosingRow(), "refusedAt"));
            Assert.Equal(cut == 0 ? 0 : 1, notice.Count);
            return;
        }

        Assert.Equal("FAILED", step.Status);
        Assert.StartsWith("Not sent: the account could not be verified before the write", step.Detail, StringComparison.Ordinal);
        Assert.DoesNotContain(result.Steps, row => (row.Detail ?? "").Contains("changed in the directory", StringComparison.Ordinal));
        Assert.DoesNotContain(result.Steps, row => row.Status == EmergencyDisableService.NotMadeStatus);
        Assert.Contains("PATCH user", _graphCalls);
        Assert.Contains("POST revokeSignInSessions", _graphCalls);
        Assert.Equal("OK", Assert.Single(result.Steps, row => row.Step == "RevokeEntraSessions").Status);
        var closing = ClosingRow();
        Assert.Equal("Failed", Text(closing, "result"));
        Assert.Null(Text(closing, "refusedAt"));
        Assert.Equal(result.SecondSignOut.ToString(), Text(closing, "secondSignOut"));
        Assert.Single(notice);
    }

    // A protected account whose servicer entry cannot be read when the run asks: a check that could not be made, said and
    // recorded as that - never as the protected account's refusal - and nothing is written.
    [Fact]
    public void AServicerEntryThatCannotBeRead_IsACheckNotMade_NeverTheProtectedAccountsRefusal()
    {
        _servicerGroup = RecheckBeforeWriteHarness.ServicerGroup;
        _protection = ProtectedPrincipalResult.Protected("listed as a protected user", "user:alex");
        using var circuit = new RecheckBeforeWriteHarness();
        var page = PageOverACircuit(circuit);
        Service();
        _sectionStore!.ReadsFail = true;

        RunWithChangeWhileSuspended(() => Call(page, "ExecuteDisable"), () => { });

        Assert.DoesNotContain(_directoryCalls, call => call.StartsWith("Set-", StringComparison.Ordinal));
        var row = Assert.Single(AuditRows(_h.Root));
        Assert.Equal("EmergencyDisable_Refused", Text(row, "action"));
        Assert.Equal(AuthorizationRecheck.UnreadableNothingWritten, Text(row, "error"));
        Assert.Equal(WriteRefusal.AuthorizationStep, Text(row, "refusedAt"));
        Assert.Equal((false, AuthorizationRecheck.UnreadableNothingWritten), Field<(bool success, string message)?>(page, "operationResult")!.Value);
    }

    // The permission holds: all six writes go, and nothing is said of a refusal.
    [Fact]
    public void ThePermissionHolds_AllSixWritesGo()
    {
        using var circuit = new RecheckBeforeWriteHarness();
        var page = SixWriteDisable(circuit);

        RunWithChangeWhileSuspended(() => Call(page, "ExecuteDisable"), () => { });

        var result = Field<EmergencyDisableResult>(page, "disableResult")!;
        foreach (var step in WriteOrder)
            Assert.Contains(result.Steps, row => row.Step == step && row.Status == "OK");
        Assert.DoesNotContain(result.Steps, row => row.Status == EmergencyDisableService.NotMadeStatus);
        Assert.Contains("PATCH user", _graphCalls);
        Assert.Contains("POST revokeSignInSessions", _graphCalls);

        // The page's ask, the protection check's, the one before the run goes on record, and one before each write.
        Assert.Equal(9, circuit.Asked.Count(asked => asked == "EmergencyDisable"));
    }

    // Sign out again: the permission withdrawn after the state was read and before the revoke - nothing is sent, the refusal
    // is recorded as found at the re-check, the sign-out is said to be still owed, and nobody is mailed.
    [Theory]
    [InlineData(Withdrawal.Denied)]
    [InlineData(Withdrawal.CircuitMarked)]
    [InlineData(Withdrawal.StoreUnreadable)]
    public async Task SignOutAgain_PermissionWithdrawnBeforeTheRevoke_SendsNothing_AndSaysItIsStillOwed(Withdrawal how)
    {
        using var circuit = new RecheckBeforeWriteHarness();
        _cloudEnabled = false;
        var page = PageOverACircuit(circuit);
        SetField(page, "signOutPlan", "what confirming will do");
        SetField(page, "signOutShown", Field<CloudLookup>(page, "cloudShown"));

        // The confirmed run reads the account's state; the permission goes once it has.
        _atCloudRead = () => Withdraw(circuit, how);
        RunWithChangeWhileSuspended(() => Call(page, "SignOutAgain"), () => { });

        Assert.DoesNotContain("POST revokeSignInSessions", _graphCalls);
        var row = Assert.Single(AuditRows(_h.Root));
        Assert.Equal("EmergencyDisable_SecondSignOut_Refused", Text(row, "action"));
        RecheckBeforeWriteHarness.AssertRefusalRow(row, WriteRefusal.AuthorizationStep, foundAtRecheck: true);
        Assert.Empty(Mails());

        var said = Field<(bool success, string message)?>(page, "operationResult")!.Value;
        Assert.False(said.success);
        Assert.Contains("the sign-out is still owed", said.message, StringComparison.Ordinal);
        Assert.Contains(how == Withdrawal.StoreUnreadable ? AuthorizationRecheck.Unreadable : "Authorization denied", said.message, StringComparison.Ordinal);
        Assert.Contains("the sign-out is still owed", await Drawn(page), StringComparison.Ordinal);
    }

    // Sign out again for an account disabled on both sides, its cloud account re-enabled - or no longer readable - while the
    // revoke's ask is held: the revoke is made and said as made, and the sign-out is not closed on a state read before it.
    [Theory]
    [InlineData(true)]
    [InlineData(null)]
    public async Task SignOutAgain_TheAccountReEnabledWhileTheRevokesAskIsHeld_LeavesTheSignOutOwed(bool? cloudNow)
    {
        _cloudEnabled = false;
        _enabledOnPremises = false;
        var service = Service();
        var confirmed = await ConfirmedAsShown(service, Account);
        var permission = EmergencyDisablePermission.Granting(atEachAsk: () =>
        {
            // Past the read of the account's state: the ask is the revoke's.
            if (_graphRequests.Count > 0)
                _cloudEnabled = cloudNow;
        });

        var signOut = await service.SignOutAgainAsync(Account, Ticket, Operator, "10.0.0.1", permission, confirmed);

        Assert.Contains("POST revokeSignInSessions", _graphCalls);
        Assert.True(signOut.SessionsRevoked);
        Assert.Equal(SecondSignOutOutcome.SignedOutNowStillOwed, signOut.Outcome);
        Assert.Contains("so the sign-out is STILL OWED", signOut.Message, StringComparison.Ordinal);
        Assert.Contains(cloudNow is null ? "the cloud account could not be read" : "the cloud shows it enabled", signOut.Message, StringComparison.Ordinal);
        Assert.Single(AuditRows(_h.Root), row => Text(row, "action") == "EmergencyDisable_SignOutNow");
        Assert.Single(AuditRows(_h.Root), row => Text(row, "action") == "EmergencyDisable_SecondSignOutOwed");
        Assert.Equal("STILL OWED", Assert.Single(Mails(), mail => mail.Recipients.Contains(SecurityTeam, StringComparison.Ordinal)).Details["Second sign-out"]);
    }

    // And when it holds, the revoke is sent.
    [Fact]
    public void SignOutAgain_ThePermissionHolds_TheRevokeIsSent()
    {
        using var circuit = new RecheckBeforeWriteHarness();
        _cloudEnabled = false;
        var page = PageOverACircuit(circuit);
        SetField(page, "signOutPlan", "what confirming will do");
        SetField(page, "signOutShown", Field<CloudLookup>(page, "cloudShown"));

        RunWithChangeWhileSuspended(() => Call(page, "SignOutAgain"), () => { });

        Assert.Contains("POST revokeSignInSessions", _graphCalls);
    }
}
