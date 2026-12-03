using System.Management.Automation;
using System.Management.Automation.Runspaces;
using ExchangeAdminWeb.Models.AccountLockoutRemediation;
using ExchangeAdminWeb.Services;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using static ExchangeAdminWeb.Tests.RecheckBeforeWriteHarness;

namespace ExchangeAdminWeb.Tests;

/// <summary>
/// An Account Lockout Remediation execute request asks the operator's permission again as the last thing the service
/// awaits before its one remote logoff command is sent: after the target users' protection checks, their re-reads and
/// the SID reads. An operator whose permission goes in that time sends nothing and is refused as an operator without it
/// is; one whose permission cannot be read is refused in the shared piece's words; each protected user a servicer logs
/// off has its servicer grant decided again there.
/// </summary>
/// <remarks>
/// Driven through <see cref="AccountLockoutRemediationService.RunLogoffAsync"/> - the session step both logoff paths
/// reach - with the module's credential handed over, a scripted protected-principal resolver and check, the real
/// servicer decisions over a stand-in store, the SID read stood in, and a local PowerShell whose <c>Invoke-Command</c>
/// records what it is sent and reaches no machine. The page builds the permission the same way (an execute action's
/// context carries it); the page's rendering is not driven here, because both logoff paths read the directory or the
/// machines' event logs before this step and have no stand-in for it.
/// </remarks>
public sealed class AccountLockoutRemediationRecheckBeforeWriteTests : IDisposable
{
    private const string Action = "LogoffFromLockoutSources";
    private const string AccessPolicy = "AccountLockoutRemediation";
    private const string LogoffPolicy = "AccountLockoutRemediationLogoff";
    private const string ModuleId = "AccountLockoutRemediation";
    private const string AccessDenied = "You are not authorized to access account lockout remediation.";
    private const string Sid = "S-1-5-21-1000-2000-3000-1001";
    private const string RemoteLogoff = "remote: Invoke-Command";

    private readonly RecheckBeforeWriteHarness _h = new();
    private readonly GraphVaultHarness _vault = new();
    private readonly ScriptedDirectory _protection;
    private readonly AccountLockoutRemediationService _service;
    private readonly List<Runspace> _runspaces = [];
    private readonly RemoteRecorder _remote = new();

    public AccountLockoutRemediationRecheckBeforeWriteTests()
    {
        _protection = new ScriptedDirectory(_vault);
        _service = new AccountLockoutRemediationService(null!, _vault.ModuleConfig, _protection, _h.Servicers, _h.Authorization,
            _h.Audit, _h.Email, _vault.Trace, NullLogger<AccountLockoutRemediationService>.Instance)
        {
            CredentialLookup = _ => Task.FromResult<(string username, string password, string domain)?>(("svc-lockout", "not-a-secret", "CONTOSO")),
            RemoteShell = StandInRemoteShell,
            // jdoe's SID is Sid; any other user's is its own, its objectGUID read from its distinguished name.
            SidReader = (dn, _, _) =>
            {
                DuringTheSidRead?.Invoke();
                var name = dn[3..dn.IndexOf(',')];
                if (SidReadFailsFor.Contains(name))
                    throw new InvalidOperationException("The SID read failed for the stand-in.");
                return (name == "jdoe" ? Sid : $"S-1-5-21-1000-2000-3000-{2000 + name.Length}", $"guid-{name}");
            },
        };
        _remote.Sent += () => _h.Sequence.Add(RemoteLogoff);
    }

    public void Dispose()
    {
        foreach (var runspace in _runspaces)
            runspace.Dispose();
        _progress.Dispose();
        _vault.Dispose();
        _h.Dispose();
    }

    /// <summary>Run as the SID of a target user is read - the last lookup before the send: where a test withdraws.</summary>
    private Action? DuringTheSidRead { get; set; }

    public static TheoryData<bool> Withdrawals() => new() { false, true };

    // The permission goes once the users have been checked, re-read and their SIDs read - the last thing before the
    // logoff - and nothing is sent: the refusal an operator without the permission gets, marked as found at the re-check.
    [Theory]
    [MemberData(nameof(Withdrawals))]
    public async Task PermissionWithdrawnAfterTheEarlierChecks_SendsNothing_AndRecordsTheRefusal(bool byRevokingTheCircuit)
    {
        DuringTheSidRead = () => _h.Withdraw(byRevokingTheCircuit);

        var result = await Run();

        Assert.Equal(0, _remote.Count);
        Assert.False(result.Executed);
        Assert.Equal(AccessDenied, result.Message);
        var row = RefusalRow();
        Assert.Equal(AccessDenied, Text(row, "error"));
        AssertRefusalRow(row, "Authorization", foundAtRecheck: true);
    }

    // The circuit's own revocation mark is set before the send while the operator it holds still passes every policy:
    // only a service that reads the circuit's mark refuses.
    [Fact]
    public async Task TheCircuitMarkedRevokedAfterTheEarlierChecks_SendsNothing_WhileTheOperatorStillPasses()
    {
        DuringTheSidRead = _h.MarkTheCircuitRevoked;

        var result = await Run();

        Assert.Equal(0, _remote.Count);
        Assert.True(_h.Permitted);
        Assert.Equal(AccessDenied, result.Message);
        AssertRefusalRow(RefusalRow(), "Authorization", foundAtRecheck: true);
    }

    // The logoff permission alone is withdrawn: refused in its own words, recorded as before.
    [Fact]
    public async Task TheLogoffPermissionWithdrawnBeforeTheSend_IsRefusedInItsOwnWords()
    {
        DuringTheSidRead = () => _denied.Add(LogoffPolicy);

        var result = await RunWithPolicyDenials();

        Assert.Equal(0, _remote.Count);
        Assert.Equal("You are not authorized to log users off.", result.Message);
        var row = RefusalRow();
        Assert.Equal("Authorization denied before remote logoff.", Text(row, "error"));
        AssertRefusalRow(row, "Authorization", foundAtRecheck: true);
    }

    // A permission that cannot be read at the send is a refusal - nothing sent - said as unreadable, never as a denial.
    [Fact]
    public async Task APermissionThatCannotBeReadAtTheSend_IsRefused_SendsNothing_AndSaysSo()
    {
        DuringTheSidRead = () => _h.PermissionStoreUnreadable = true;

        var result = await Run();

        Assert.Equal(0, _remote.Count);
        Assert.Equal(AuthorizationRecheck.UnreadableNothingWritten, result.Message);
        var row = RefusalRow();
        Assert.Equal(AuthorizationRecheck.UnreadableNothingWritten, Text(row, "error"));
        AssertRefusalRow(row, "Authorization", foundAtRecheck: true);
    }

    // An execute request that carries no permission is refused at the send: nothing is written on an authority not stated.
    [Fact]
    public async Task AnExecuteRequestWithNoPermission_IsRefusedAtTheSend()
    {
        var result = await _service.RunLogoffAsync(Action, Map(), execute: true, Ticket, 4,
            new AccountLockoutOperatorContext(_h.CurrentOperator, Operator, "10.0.0.5"), []);

        Assert.Equal(0, _remote.Count);
        Assert.Equal(AuthorizationRecheck.UnreadableNothingWritten, result.Message);
    }

    // The order is the rule: the service's ask comes after the SID read and everything before it, and only the logoff
    // follows it.
    [Fact]
    public async Task PermissionHeldThroughout_IsAskedLast_AndTheLogoffIsSent()
    {
        var sidRead = -1;
        DuringTheSidRead = () => sidRead = _h.Sequence.Count;

        var result = await Run();

        Assert.Equal(1, _remote.Count);
        Assert.True(result.Executed);
        Assert.Equal(1, result.SessionHitCount);
        var lastAsk = _h.Sequence.FindLastIndex(step => step == $"ask {LogoffPolicy}");
        var theLogoff = _h.Sequence.IndexOf(RemoteLogoff);
        Assert.True(sidRead >= 0 && lastAsk >= sidRead && theLogoff == lastAsk + 1,
            $"the ask is not the last step before the logoff: {string.Join(" | ", _h.Sequence)}");
    }

    // A protected user's servicer grant is decided again at the send, from the servicer entry as it stands then: a grant
    // withdrawn after the check sends nothing and is that user's refusal.
    [Fact]
    public async Task AProtectedUsersServicerGrantWithdrawnBeforeTheSend_SendsNothing_AndIsThatUsersRefusal()
    {
        _protection.Protects = true;
        _h.SetServicers(ModuleId, ServicerGroup);
        DuringTheSidRead = () => _h.SetServicers(ModuleId);

        var result = await Run();

        Assert.Equal(0, _remote.Count);
        Assert.StartsWith("jdoe:", result.Message, StringComparison.Ordinal);
        AssertRefusalRow(RefusalRow(), "ProtectedPrincipalCheck", foundAtRecheck: true);
        // No row says the user was logged off: the first check's grant is not recorded as a logoff before the send.
        Assert.DoesNotContain(_h.AuditRows(), row => Text(row, "target") == "jdoe" && Text(row, "result") == "Success");
    }

    // The grant holds at the send: the logoff goes.
    [Fact]
    public async Task AProtectedUsersServicerGrantHeldAtTheSend_IsLoggedOff()
    {
        _protection.Protects = true;
        _h.SetServicers(ModuleId, ServicerGroup);

        var result = await Run();

        Assert.Equal(1, _remote.Count);
        Assert.True(result.Executed);
        // The user's row is its outcome after the command, carrying the note of the grant that held at the send.
        var row = Assert.Single(_h.AuditRows(), row => Text(row, "target") == "jdoe");
        Assert.Equal("Success", Text(row, "result"));
        Assert.Contains(ServicerGroup, row.GetProperty(ProtectedPrincipalServicing.AuditKey).GetString(), StringComparison.Ordinal);
    }

    // A servicer entry that cannot be read says nothing of the operator's grant: a check that could not be made, at the
    // guard or at the send - nothing sent, and never the protected user's refusal.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AProtectedUsersServicerEntryUnreadable_SendsNothing_AndSaysSo(bool atTheSend)
    {
        _protection.Protects = true;
        _h.SetServicers(ModuleId, ServicerGroup);
        if (atTheSend)
            DuringTheSidRead = () => _h.SectionStore.ReadsFail = true;
        else
            _h.SectionStore.ReadsFail = true;

        var result = await Run();

        Assert.Equal(0, _remote.Count);
        var unreadable = _h.AuditRows().Single(row => Text(row, "error") == AuthorizationRecheck.UnreadableNothingWritten);
        AssertRefusalRow(unreadable, "Authorization", foundAtRecheck: atTheSend);
        if (atTheSend)
        {
            Assert.Equal(AuthorizationRecheck.UnreadableNothingWritten, result.Message);
        }
        else
        {
            var row = Assert.Single(result.Rows);
            Assert.Equal("servicer-unreadable", row.Action);
            Assert.Equal(AuthorizationRecheck.UnreadableNothingWritten, row.Detail);
        }
        Assert.DoesNotContain(_h.AuditRows(), row => Text(row, "error") == "protected for the test");
    }

    // ---- a run of several users ------------------------------------------------------------------------------------

    // One user blocked by the guard - a protected user whose servicer entry cannot be read - and another logged off: the
    // blocked user's row is kept in the result, and the counts, the summary audit row and the mail count it.
    [Fact]
    public async Task AMixedRun_KeepsTheBlockedUsersRow_AndCountsIt()
    {
        _protection.ProtectedUsers = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "jdoe" };
        _h.SectionStore.ReadsFail = true;
        var result = await Sweep(new SwitchableCircuit(_h.CurrentOperator), displayName: Operator, users: ["jdoe", "asmith"]);

        Assert.Equal(1, _remote.Count);
        Assert.Equal(1, result.SessionHitCount);
        var blocked = Assert.Single(result.Rows, row => row.Action == "servicer-unreadable");
        Assert.Equal("jdoe", blocked.User);
        Assert.Equal(1, result.FailureCount);
        var summary = _h.AuditRows().Single(row => Text(row, "target") == "(multiple)" && row.TryGetProperty("failureRows", out _));
        Assert.Equal(1, summary.GetProperty("failureRows").GetInt32());
        var mailed = (IReadOnlyDictionary<string, string>)_h.Email.ReceivedCalls()
            .Single(call => call.GetMethodInfo().Name == nameof(EmailService.SendAdminNotificationAsync)).GetArguments()[5]!;
        Assert.Equal("1", mailed["Failures"]);
    }

    /// <summary>The users whose SID read fails.</summary>
    private HashSet<string> SidReadFailsFor { get; } = new(StringComparer.OrdinalIgnoreCase);

    // A protected user the SID step removes from the command is not logged off, so its servicer grant - withdrawn before
    // the send - decides nothing: the other user is logged off, and the removed user's row is kept.
    [Fact]
    public async Task AProtectedUserTheSidStepRemoved_ItsWithdrawnGrant_DoesNotCancelTheOthersLogoff()
    {
        _protection.ProtectedUsers = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "jdoe" };
        _h.SetServicers(ModuleId, ServicerGroup);
        SidReadFailsFor.Add("jdoe");
        DuringTheSidRead = () => _h.SetServicers(ModuleId);

        var result = await Sweep(new SwitchableCircuit(_h.CurrentOperator), displayName: Operator, users: ["jdoe", "asmith"]);

        Assert.Equal(1, _remote.Count);
        Assert.True(result.Executed);
        var removed = Assert.Single(result.Rows, row => row.Action == "sid-lookup-failed");
        Assert.Equal("jdoe", removed.User);
    }

    // ---- the first ask, through the shared permission --------------------------------------------------------------

    // The operation's first ask goes through the shared permission, so the operation is bound to the account it read: a
    // circuit that comes to carry another authorised account before the send sends nothing, and the refusal is recorded
    // under the account the first ask read - never the name the page captured when it loaded.
    [Fact]
    public async Task ACircuitThatCarriesAnotherAccountBeforeTheSend_SendsNothing_AndIsRecordedUnderTheFirstAsksAccount()
    {
        var circuit = new SwitchableCircuit(_h.CurrentOperator);
        DuringTheSidRead = () => circuit.Now = SignedIn("CONTOSO\\other", "S-1-5-21-1000-2000-3000-1777");

        var result = await Sweep(circuit, displayName: "page-load-name");

        Assert.Equal(0, _remote.Count);
        Assert.False(result.Executed);
        AssertRefusalRow(RefusalRow(), WriteRefusal.AccountChangedStep, foundAtRecheck: true);
        Assert.All(_h.AuditRows(), row => Assert.Equal("operator", Text(row, "user")));
        var mail = Assert.Single(_h.AdminMails());
        Assert.DoesNotContain("page-load-name", mail.Body, StringComparison.Ordinal);
    }

    // An operator without the permission at the first ask is refused before any lookup is made on their behalf, the
    // refusal recorded as nothing attempted.
    [Fact]
    public async Task AnOperatorWithoutThePermissionAtTheFirstAsk_IsRefusedBeforeAnyLookup()
    {
        var circuit = new SwitchableCircuit(_h.CurrentOperator);
        _h.Permitted = false;
        var credentialsFetched = false;
        _service.CredentialLookup = _ =>
        {
            credentialsFetched = true;
            return Task.FromResult<(string username, string password, string domain)?>(("svc-lockout", "not-a-secret", "CONTOSO"));
        };

        var result = await Sweep(circuit, displayName: Operator);

        Assert.False(credentialsFetched);
        Assert.Equal(0, _remote.Count);
        Assert.Equal(AccessDenied, result.Message);
        AssertRefusalRow(RefusalRow(), "Authorization", foundAtRecheck: false);
    }

    // The page opened under another account and the run refused at its first ask: the refusal row and the mail name the
    // account the ask read, not the page-load account; and one that read no usable account says Unknown.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ARefusalAtTheFirstAsk_IsRecordedAndMailedUnderTheAccountTheAskRead(bool readNoAccount)
    {
        var circuit = new SwitchableCircuit(_h.CurrentOperator);
        if (readNoAccount)
        {
            circuit.Now = new System.Security.Claims.ClaimsPrincipal(new System.Security.Claims.ClaimsIdentity(
                [new System.Security.Claims.Claim(System.Security.Claims.ClaimTypes.Name, "CONTOSO\\no-account-sid")], "Negotiate"));
        }
        else
        {
            _h.Permitted = false;
        }

        var result = await Sweep(circuit, displayName: "CONTOSO\\opened-the-page");

        Assert.Equal(0, _remote.Count);
        Assert.False(result.Executed);
        var expected = readNoAccount ? "Unknown" : "operator";
        Assert.Equal(expected, Text(RefusalRow(), "user"));
        var mail = Assert.Single(_h.Email.ReceivedCalls(),
            call => call.GetMethodInfo().Name == nameof(EmailService.SendAdminNotificationAsync));
        Assert.Equal(readNoAccount ? "Unknown" : Operator, (string)mail.GetArguments()[0]!);
    }

    private sealed class SwitchableCircuit(System.Security.Claims.ClaimsPrincipal initial)
    {
        public System.Security.Claims.ClaimsPrincipal Now { get; set; } = initial;

        public Microsoft.AspNetCore.Components.Authorization.AuthenticationStateProvider State()
        {
            var state = NSubstitute.Substitute.For<Microsoft.AspNetCore.Components.Authorization.AuthenticationStateProvider>();
            NSubstitute.SubstituteExtensions.Returns(state.GetAuthenticationStateAsync(),
                _ => Task.FromResult(new Microsoft.AspNetCore.Components.Authorization.AuthenticationState(Now)));
            return state;
        }
    }

    // An execute sweep of one named computer: no directory search, the users' checks and SID reads stood in.
    // The page's own first ask is made at the click, as the page makes it, and its answer handed on with the permission.
    private async Task<AccountLogoffResult> Sweep(SwitchableCircuit circuit, string displayName, string[]? users = null)
    {
        var permission = new WritePermission(circuit.State(), _h.Authorization, _h.Revocation, NullLogger.Instance, "a remote logoff")
            .Requiring(AccessPolicy, AccessDenied)
            .Requiring(LogoffPolicy, "You are not authorized to log users off.", "Authorization denied before remote logoff.");
        var firstAsk = await permission.AskOperatorAsync();
        return await _service.SweepScopedComputersAsync(
            new AccountScopedLogoffRequest(users ?? ["jdoe"], "", ["PC1.contoso.test"], true, Ticket, 4),
            new AccountLockoutOperatorContext(_h.CurrentOperator, displayName, "10.0.0.5", permission, firstAsk));
    }

    // An execute request whose permission is handed on without the page's first ask is refused before any lookup: the
    // operation is never bound on the service's own say.
    [Fact]
    public async Task AnExecuteRequestWithoutThePagesFirstAsk_IsRefusedBeforeAnyLookup()
    {
        var credentialsFetched = false;
        _service.CredentialLookup = _ =>
        {
            credentialsFetched = true;
            return Task.FromResult<(string username, string password, string domain)?>(("svc-lockout", "not-a-secret", "CONTOSO"));
        };

        var result = await _service.SweepScopedComputersAsync(
            new AccountScopedLogoffRequest(["jdoe"], "", ["PC1.contoso.test"], true, Ticket, 4),
            new AccountLockoutOperatorContext(_h.CurrentOperator, Operator, "10.0.0.5", Permission()));

        Assert.False(credentialsFetched);
        Assert.Equal(0, _remote.Count);
        Assert.Equal(AuthorizationRecheck.UnreadableNothingWritten, result.Message);
    }

    // ---- driving it ------------------------------------------------------------------------------------------------

    // ---- every row and mail of an execute click names the account its first ask read, with that account's address ----

    private readonly ExchangeAdminWeb.Services.Progress.ActivityProgressService _progress = new();

    /// <summary>
    /// The page with an execute sweep of one named computer staged, over this test's service and circuit: the click's
    /// own first ask is the page's, and the service's rows and mail are this harness's.
    /// </summary>
    private ExchangeAdminWeb.Components.Pages.AccountLockoutRemediation SweepPage()
    {
        var page = new ExchangeAdminWeb.Components.Pages.AccountLockoutRemediation();
        SetProperty(page, "RemediationService", _service);
        SetProperty(page, "AuthStateProvider", _h.AuthState);
        SetProperty(page, "AuthorizationService", _h.Authorization);
        SetProperty(page, "Revocation", _h.Revocation);
        SetProperty(page, "Logger", NullLogger<ExchangeAdminWeb.Components.Pages.AccountLockoutRemediation>.Instance);
        SetProperty(page, "ClientInfo", _h.ClientInfo);
        SetProperty(page, "Progress", _progress);
        SetField(page, "currentUser", Operator);
        SetField(page, "clientIpAddress", "10.0.0.5");
        SetField(page, "sweepUsers", "jdoe");
        SetField(page, "extraComputers", "PC1.contoso.test");
        SetField(page, "ticketNumber", Ticket);
        SetField(page, "throttleLimit", 4);
        return page;
    }

    // The page opened under one account and the execute sweep clicked under another, who is allowed: its rows and mail
    // name the account that clicked.
    [Fact]
    public async Task AnAllowedSweep_ClickedUnderAnotherAccount_IsRecordedAndMailedUnderTheAccountThatClicked()
    {
        var page = SweepPage();
        ClickActorCases.OpenedByAnotherAccount(_h, page);

        await Call(page, "ExecuteSweep");

        Assert.Equal(1, _remote.Count);
        Assert.NotEqual(0, _h.AdminNotifications());
        ClickActorCases.AssertEveryRecordNames(_h, ClickActorCases.Clicker, ClickActorCases.CircuitAddress);
    }

    // With no circuit address, each account with an address of its own: the sweep's rows, allowed or refused, carry the
    // address of the account that clicked; with no account read, Unknown, never the page-opener's.
    [Theory]
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(false, true)]
    public async Task ASweepWithNoCircuitAddress_CarriesTheAddressOfTheAccountItNames(bool allowed, bool readNoAccount)
    {
        var page = SweepPage();
        ClickActorCases.OpenedByAnotherAccount(_h, page, noCircuitAddress: true);
        if (readNoAccount)
            _h.SignInWithoutAnAccountSid();
        _h.Permitted = allowed;

        await Call(page, "ExecuteSweep");

        Assert.Equal(allowed ? 1 : 0, _remote.Count);
        ClickActorCases.AssertEveryRecordNames(_h, readNoAccount ? null : ClickActorCases.Clicker,
            readNoAccount ? "Unknown" : ClickActorCases.ClickerAddress);
    }

    // The service's ask before the logoff refuses after the circuit came to hold yet another account, or was revoked:
    // the refusal is recorded and mailed under the account that clicked, with its address.
    [Theory]
    [MemberData(nameof(Withdrawals))]
    public async Task ARefusalAtTheServicesAsk_AfterTheAccountChangedAgain_IsRecordedUnderTheAccountThatClicked(bool byRevokingTheCircuit)
    {
        var page = SweepPage();
        ClickActorCases.OpenedByAnotherAccount(_h, page, noCircuitAddress: true);
        DuringTheSidRead = byRevokingTheCircuit ? _h.RevokeTheCircuit : () => _h.SignInAs(ClickActorCases.Other, ClickActorCases.OtherSid);

        await Call(page, "ExecuteSweep");

        Assert.Equal(0, _remote.Count);
        AssertRefusalRow(RefusalRow(), byRevokingTheCircuit ? "Authorization" : WriteRefusal.AccountChangedStep, foundAtRecheck: true);
        ClickActorCases.AssertEveryRecordNames(_h, ClickActorCases.Clicker, ClickActorCases.ClickerAddress);
    }

    // A signed-in account whose name throws when read: the logoff is sent as it would have been, nothing escapes the
    // click, and its rows and mail name no account rather than the page-opener.
    [Fact]
    public async Task AnAccountWhoseNameThrows_LogsOffAsItWouldHave_AndNamesNoAccount()
    {
        var page = SweepPage();
        ClickActorCases.OpenedByAnotherAccount(_h, page);
        _h.SignInWithANameThatThrows(ClickActorCases.ClickerSid);

        await Call(page, "ExecuteSweep");

        Assert.Equal(1, _remote.Count);
        ClickActorCases.AssertEveryRecordNames(_h, null, ClickActorCases.CircuitAddress);
    }

    private readonly HashSet<string> _denied = new(StringComparer.Ordinal);

    private static Dictionary<string, string[]> Map() => new(StringComparer.OrdinalIgnoreCase) { ["PC1.contoso.test"] = ["jdoe"] };

    private WritePermission Permission() =>
        new WritePermission(_h.AuthState, _h.Authorization, _h.Revocation, NullLogger.Instance, "a remote logoff")
            .Requiring(AccessPolicy, AccessDenied)
            .Requiring(LogoffPolicy, "You are not authorized to log users off.", "Authorization denied before remote logoff.");

    private Task<AccountLogoffResult> Run() =>
        _service.RunLogoffAsync(Action, Map(), execute: true, Ticket, 4,
            new AccountLockoutOperatorContext(_h.CurrentOperator, Operator, "10.0.0.5", Permission()), []);

    // The same run with the permission asked of an authorization service that refuses the policies in _denied.
    private Task<AccountLogoffResult> RunWithPolicyDenials()
    {
        var authorization = NSubstitute.Substitute.For<Microsoft.AspNetCore.Authorization.IAuthorizationService>();
        NSubstitute.SubstituteExtensions.Returns(
            authorization.AuthorizeAsync(NSubstitute.Arg.Any<System.Security.Claims.ClaimsPrincipal>(), NSubstitute.Arg.Any<object?>(), NSubstitute.Arg.Any<string>()),
            call => Task.FromResult(_denied.Contains(call.ArgAt<string>(2))
                ? Microsoft.AspNetCore.Authorization.AuthorizationResult.Failed()
                : Microsoft.AspNetCore.Authorization.AuthorizationResult.Success()));
        var permission = new WritePermission(_h.AuthState, authorization, _h.Revocation, NullLogger.Instance, "a remote logoff")
            .Requiring(AccessPolicy, AccessDenied)
            .Requiring(LogoffPolicy, "You are not authorized to log users off.", "Authorization denied before remote logoff.");
        return _service.RunLogoffAsync(Action, Map(), execute: true, Ticket, 4,
            new AccountLockoutOperatorContext(_h.CurrentOperator, Operator, "10.0.0.5", permission), []);
    }

    private System.Text.Json.JsonElement RefusalRow() =>
        _h.AuditRows().Single(row => Text(row, "target") == "(multiple)" && row.TryGetProperty("refusedAt", out _));

    // A local session whose Invoke-Command records that it was sent and answers one logged-off session per machine.
    private PowerShell StandInRemoteShell()
    {
        var state = InitialSessionState.CreateDefault();
        state.Variables.Add(new SessionStateVariableEntry("PSModuleAutoloadingPreference", "None", "no autoloading"));
        state.Variables.Add(new SessionStateVariableEntry("Remote", _remote, "the stand-in remote"));
        state.Commands.Add(new SessionStateFunctionEntry("Invoke-Command", """
            [CmdletBinding()] param($ComputerName, $Credential, $ThrottleLimit, $ScriptBlock, $ArgumentList)
            $global:Remote.Send()
            foreach ($c in $ComputerName) {
                [pscustomobject]@{ PSComputerName = $c; User = 'jdoe'; SessionId = '2'; State = 'Active'; Action = 'logged-off'; Success = $true; Detail = '' }
            }
            """));
        var runspace = RunspaceFactory.CreateRunspace(state);
        runspace.Open();
        _runspaces.Add(runspace);
        var ps = PowerShell.Create();
        ps.Runspace = runspace;
        return ps;
    }

    /// <summary>What the stand-in remote was sent.</summary>
    public sealed class RemoteRecorder
    {
        public int Count { get; private set; }

        public event Action? Sent;

        public void Send()
        {
            Count++;
            Sent?.Invoke();
        }
    }

    /// <summary>Resolves every target to one account in the directory, and protects it when <see cref="Protects"/> says so.</summary>
    private sealed class ScriptedDirectory(GraphVaultHarness vault)
        : ProtectedPrincipalService(vault.Environment, vault.Config, vault.ModuleConfig, TestConfigStore.CreateProtectedPrincipal(vault.Root),
            vault.Delinea, NullLogger<ProtectedPrincipalService>.Instance)
    {
        public bool Protects { get; set; }

        /// <summary>When set, only these users are protected (by account name), whatever <see cref="Protects"/> says.</summary>
        public HashSet<string>? ProtectedUsers { get; set; }

        public override Task<(ResolvedDirectoryPrincipal? principal, ResolutionStatus status)> ResolveWithExchangeFallbackAsync(string identity) =>
            Task.FromResult<(ResolvedDirectoryPrincipal?, ResolutionStatus)>((new ResolvedDirectoryPrincipal(
                "AD", identity, $"{identity}@contoso.test", identity, $"{identity}@contoso.test",
                $"CN={identity},OU=Users,DC=contoso,DC=test", $"guid-{identity}", null), ResolutionStatus.Resolved));

        public override Task<ProtectedPrincipalResult> CheckAsync(ResolvedDirectoryPrincipal target) =>
            Task.FromResult((ProtectedUsers?.Contains(target.SamAccountName ?? "") ?? Protects)
                ? ProtectedPrincipalResult.Protected("protected for the test", ProtectionRule)
                : ProtectedPrincipalResult.NotProtected());
    }
}
