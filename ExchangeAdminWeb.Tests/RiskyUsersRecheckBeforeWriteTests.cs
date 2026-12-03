using System.Net;
using ExchangeAdminWeb.Services;
using static ExchangeAdminWeb.Tests.RecheckBeforeWriteHarness;
using Page = ExchangeAdminWeb.Components.Pages.RiskyUsers;

namespace ExchangeAdminWeb.Tests;

/// <summary>
/// The Risky Users remediate grant is asked again after the protected-principal check, as the last thing awaited
/// before the write: an operator whose grant is withdrawn while that check runs sends nothing to Graph and is refused
/// as an operator without the grant is.
/// </summary>
/// <remarks>
/// The compiled page's ExecuteActionAsync, driven by reflection over the real <see cref="RiskyUsersService"/> and a
/// stand-in Graph that accepts the dismissal.
/// </remarks>
public sealed class RiskyUsersRecheckBeforeWriteTests : IDisposable
{
    private const string Policy = "RiskyUsersRemediate";
    private const string Dismiss = "POST /identityProtection/riskyUsers/dismiss";

    private readonly RecheckBeforeWriteHarness _h = new();

    public void Dispose() => _h.Dispose();

    private static RiskyUser Jo() => new()
    {
        Id = "6a7b8c9d-0e1f-4a2b-8c3d-4e5f60718293",
        UserPrincipalName = "jo.doe@contoso.com",
        UserDisplayName = "Jo Doe",
        RiskLevel = "high",
        RiskState = "atRisk",
    };

    // The page opened under another account and the remediation refused at its first ask: the refusal row names the
    // account the ask read, not the page-load account; and one that read no usable account says Unknown.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ARefusalAtTheFirstAsk_IsRecordedUnderTheAccountTheAskRead(bool readNoAccount)
    {
        var page = PageWithATicket();
        SetField(page, "currentUser", "CONTOSO\\opened-the-page");
        if (readNoAccount)
            _h.SignInWithoutAnAccountSid();
        else
            _h.Permitted = false;

        await Call(page, "ExecuteActionAsync", Jo(), RiskyUserAction.Dismiss);

        Assert.Empty(_h.Graph.Requests);
        var row = Assert.Single(_h.AuditRows());
        Assert.Equal("Failed", Text(row, "result"));
        Assert.Equal(readNoAccount ? "Unknown" : "operator", Text(row, "user"));
        Assert.Equal(0, _h.AdminNotifications());
    }

    // ---- every row and mail of a remediation names the account its first ask read, with that account's address -------

    // The page opened under one account and the dismissal clicked under another, who is allowed: the row and the mail name
    // the account that clicked.
    [Fact]
    public async Task AnAllowedDismissal_ClickedUnderAnotherAccount_IsRecordedAndMailedUnderTheAccountThatClicked()
    {
        var page = PageWithATicket();
        ClickActorCases.OpenedByAnotherAccount(_h, page);

        await Call(page, "ExecuteActionAsync", Jo(), RiskyUserAction.Dismiss);

        Assert.Contains(Dismiss, _h.Graph.Requests);
        Assert.NotEmpty(_h.AdminNotices());
        ClickActorCases.AssertEveryRecordNames(_h, ClickActorCases.Clicker, ClickActorCases.CircuitAddress);
    }

    // The dismissal's completion line in the page's own log names the account that clicked, as its row and mail do.
    [Fact]
    public async Task AnAllowedDismissal_ClickedUnderAnotherAccount_IsLoggedUnderTheAccountThatClicked()
    {
        var page = PageWithATicket();
        var log = new CapturingPageLogger<Page>();
        SetProperty(page, "Logger", log);
        ClickActorCases.OpenedByAnotherAccount(_h, page);

        await Call(page, "ExecuteActionAsync", Jo(), RiskyUserAction.Dismiss);

        Assert.Contains(Dismiss, _h.Graph.Requests);
        Assert.Equal(ClickActorCases.Clicker, log.Single("to risky user")["Admin"]);
    }

    // With no circuit address, each account with an address of its own: the row, allowed or refused, carries the address
    // of the account that clicked; with no account read, Unknown, never the page-opener's.
    [Theory]
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(false, true)]
    public async Task ADismissalWithNoCircuitAddress_CarriesTheAddressOfTheAccountItNames(bool allowed, bool readNoAccount)
    {
        var page = PageWithATicket();
        ClickActorCases.OpenedByAnotherAccount(_h, page, noCircuitAddress: true);
        if (readNoAccount)
            _h.SignInWithoutAnAccountSid();
        _h.Permitted = allowed;

        await Call(page, "ExecuteActionAsync", Jo(), RiskyUserAction.Dismiss);

        Assert.Equal(allowed, _h.Graph.Requests.Contains(Dismiss));
        ClickActorCases.AssertEveryRecordNames(_h, readNoAccount ? null : ClickActorCases.Clicker,
            readNoAccount ? "Unknown" : ClickActorCases.ClickerAddress);
    }

    // A later ask of the same click refuses after the circuit came to hold yet another account: the refusal is recorded
    // under the account that clicked, with its address.
    [Fact]
    public async Task ARefusalAtALaterAsk_AfterTheAccountChangedAgain_IsRecordedUnderTheAccountThatClicked()
    {
        var page = PageWithATicket();
        ClickActorCases.OpenedByAnotherAccount(_h, page, noCircuitAddress: true);
        _h.DuringTheProtectionCheck = () => _h.SignInAs(ClickActorCases.Other, ClickActorCases.OtherSid);

        await Call(page, "ExecuteActionAsync", Jo(), RiskyUserAction.Dismiss);

        Assert.Empty(_h.Graph.Requests);
        AssertRefusalRow(Assert.Single(_h.AuditRows()), "AccountChanged", foundAtRecheck: true);
        ClickActorCases.AssertEveryRecordNames(_h, ClickActorCases.Clicker, ClickActorCases.ClickerAddress);
    }

    // A signed-in account whose name throws when read: the dismissal completes as it would have, nothing escapes the
    // handler, and its row and mail name no account rather than the page-opener.
    [Fact]
    public async Task AnAccountWhoseNameThrows_DismissesAsItWouldHave_AndNamesNoAccount()
    {
        var page = PageWithATicket();
        ClickActorCases.OpenedByAnotherAccount(_h, page);
        _h.SignInWithANameThatThrows(ClickActorCases.ClickerSid);

        await Call(page, "ExecuteActionAsync", Jo(), RiskyUserAction.Dismiss);

        Assert.Contains(Dismiss, _h.Graph.Requests);
        ClickActorCases.AssertEveryRecordNames(_h, null, ClickActorCases.CircuitAddress);
    }

    // Withdrawn either way: the grant taken away, or the circuit revoked - which only an ask that reads the operator
    // afresh can see.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task GrantWithdrawnWhileTheProtectionCheckRan_SendsNothing_AndRecordsTheRefusal(bool byRevokingTheCircuit)
    {
        var page = PageWithATicket();
        _h.DuringTheProtectionCheck = () => _h.Withdraw(byRevokingTheCircuit);

        await Call(page, "ExecuteActionAsync", Jo(), RiskyUserAction.Dismiss);

        Assert.Empty(_h.Graph.Requests);
        Assert.Equal([Policy, ProtectionCheck, Policy], _h.Asked);

        var row = Assert.Single(_h.AuditRows());
        Assert.Equal("RiskyUsers_Dismiss", Text(row, "action"));
        Assert.Equal("RiskyUsers", Text(row, "category"));
        Assert.Equal("Failed", Text(row, "result"));
        Assert.Equal(Jo().UserPrincipalName, Text(row, "target"));
        Assert.Equal(Ticket, Text(row, "ticket"));
        Assert.Equal("Authorization denied - RiskyUsersRemediate", Text(row, "error"));
        AssertRefusalRow(row, "Authorization", foundAtRecheck: true);

        var (success, message) = Shown(page);
        Assert.False(success);
        Assert.Equal("Authorization denied. Remediation requires the Risky Users Remediate permission.", message);
        Assert.Equal(0, _h.AdminNotifications());
    }

    // The service's own ask: the grant goes while the service is getting its Graph token, after both of the page's
    // asks have passed. Nothing is sent, and the refusal is the one an operator without the grant gets.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task GrantWithdrawnWhileTheServiceGotItsToken_SendsNothing_AndRecordsTheRefusal(bool byRevokingTheCircuit)
    {
        var page = PageWithATicket();
        _h.Graph.OnTokenRequest = () => _h.Withdraw(byRevokingTheCircuit);

        await Call(page, "ExecuteActionAsync", Jo(), RiskyUserAction.Dismiss);

        Assert.Empty(_h.Graph.Requests);
        Assert.Equal(1, _h.Graph.TokenRequests);
        Assert.Equal([Policy, ProtectionCheck, Policy, Policy], _h.Asked);

        var row = Assert.Single(_h.AuditRows());
        Assert.Equal("RiskyUsers_Dismiss", Text(row, "action"));
        Assert.Equal("Failed", Text(row, "result"));
        Assert.Equal(Jo().UserPrincipalName, Text(row, "target"));
        Assert.Equal(Ticket, Text(row, "ticket"));
        Assert.Equal("Authorization denied - RiskyUsersRemediate", Text(row, "error"));
        AssertRefusalRow(row, "Authorization", foundAtRecheck: true);

        var (success, message) = Shown(page);
        Assert.False(success);
        Assert.Equal("Authorization denied. Remediation requires the Risky Users Remediate permission.", message);
        Assert.Equal(0, _h.AdminNotifications());
    }

    // The circuit is marked revoked before its principal is replaced. In that window the operator it holds is still
    // the one who signed in and would pass the policy; the mark alone refuses, before any policy is asked.
    [Fact]
    public async Task TheCircuitMarkedRevokedWhileTheServiceGotItsToken_SendsNothing_ThoughItsOperatorWouldStillPass()
    {
        var page = PageWithATicket();
        _h.Graph.OnTokenRequest = _h.MarkTheCircuitRevoked;

        await Call(page, "ExecuteActionAsync", Jo(), RiskyUserAction.Dismiss);

        Assert.Empty(_h.Graph.Requests);
        Assert.True(_h.CurrentOperator.Identity?.IsAuthenticated);
        Assert.True(_h.Permitted);
        Assert.Equal([Policy, ProtectionCheck, Policy], _h.Asked);

        var row = Assert.Single(_h.AuditRows());
        Assert.Equal("Failed", Text(row, "result"));
        Assert.Equal("Authorization denied - RiskyUsersRemediate", Text(row, "error"));
        var (success, message) = Shown(page);
        Assert.False(success);
        Assert.Equal("Authorization denied. Remediation requires the Risky Users Remediate permission.", message);
        Assert.Equal(0, _h.AdminNotifications());
    }

    // The order is the rule: the token is in hand before the last ask, and only the request follows it.
    [Fact]
    public async Task GrantHeldThroughout_IsAskedLastWithTheTokenInHand_AndTheDismissalIsSent()
    {
        var page = PageWithATicket();

        await Call(page, "ExecuteActionAsync", Jo(), RiskyUserAction.Dismiss);

        Assert.Equal(
            [$"ask {Policy}", ProtectionCheck, $"ask {Policy}", StandInGraph.TokenRequest, $"ask {Policy}", Dismiss],
            _h.Sequence);

        var row = Assert.Single(_h.AuditRows());
        Assert.Equal("RiskyUsers_Dismiss", Text(row, "action"));
        Assert.Equal("Success", Text(row, "result"));
        Assert.True(Shown(page).Success, Shown(page).Message);
        Assert.Equal(1, _h.AdminNotifications());
    }

    // A sign-in with five minutes or less to run is renewed by the Graph client before every request it makes of its
    // own accord. The service takes its token before the ask and sends the request with that one, so even then nothing
    // is fetched between the ask and the request.
    [Fact]
    public async Task WithASignInRenewedEveryTime_NothingIsFetchedBetweenTheLastAskAndTheRequest()
    {
        var page = PageWithATicket();
        _h.Graph.TokenLifetimeSeconds = 60;

        await Call(page, "ExecuteActionAsync", Jo(), RiskyUserAction.Dismiss);

        Assert.Equal(
            [$"ask {Policy}", ProtectionCheck, $"ask {Policy}", StandInGraph.TokenRequest, $"ask {Policy}", Dismiss],
            _h.Sequence);
        Assert.True(Shown(page).Success, Shown(page).Message);
    }

    // A grant that cannot be read is a refusal like any other - nothing was sent - and not a failed action: one row
    // in the shared piece's words, and no mail. Whichever ask it is: the page's two, or the service's.
    [Theory]
    [InlineData("first")]
    [InlineData("second")]
    [InlineData("service")]
    public async Task AGrantThatCannotBeRead_IsRefused_SendsNothing_AndMailsNobody(string atWhichAsk)
    {
        var page = PageWithATicket();
        const string unreadable = "the section access store could not be read";
        switch (atWhichAsk)
        {
            case "first":
                _h.PermissionUnreadable = unreadable;
                break;
            case "second":
                _h.DuringTheProtectionCheck = () => _h.PermissionUnreadable = unreadable;
                break;
            default:
                _h.Graph.OnTokenRequest = () => _h.PermissionUnreadable = unreadable;
                break;
        }

        await Call(page, "ExecuteActionAsync", Jo(), RiskyUserAction.Dismiss);

        Assert.Empty(_h.Graph.Requests);
        var row = Assert.Single(_h.AuditRows());
        Assert.Equal("RiskyUsers_Dismiss", Text(row, "action"));
        Assert.Equal("Failed", Text(row, "result"));
        Assert.Equal(AuthorizationRecheck.UnreadableNothingWritten, Text(row, "error"));
        AssertRefusalRow(row, "Authorization", foundAtRecheck: atWhichAsk != "first");
        var (success, message) = Shown(page);
        Assert.False(success);
        Assert.Equal(AuthorizationRecheck.UnreadableNothingWritten, message);
        Assert.Equal(0, _h.AdminNotifications());
    }

    // The store that decides the grant cannot be read, and the authorization service fails the policy for that reason.
    // The operator is not told they were denied: nothing is known of their grant. Nothing is sent either way.
    [Theory]
    [InlineData("first")]
    [InlineData("second")]
    [InlineData("service")]
    public async Task AGrantWhoseStoreCannotBeRead_IsNotADenial_SendsNothing_AndSaysItCouldNotBeChecked(string atWhichAsk)
    {
        var page = PageWithATicket();
        switch (atWhichAsk)
        {
            case "first":
                _h.PermissionStoreUnreadable = true;
                break;
            case "second":
                _h.DuringTheProtectionCheck = () => _h.PermissionStoreUnreadable = true;
                break;
            default:
                _h.Graph.OnTokenRequest = () => _h.PermissionStoreUnreadable = true;
                break;
        }

        await Call(page, "ExecuteActionAsync", Jo(), RiskyUserAction.Dismiss);

        Assert.Empty(_h.Graph.Requests);
        var row = Assert.Single(_h.AuditRows());
        Assert.Equal("Failed", Text(row, "result"));
        Assert.Equal(AuthorizationRecheck.UnreadableNothingWritten, Text(row, "error"));
        var (success, message) = Shown(page);
        Assert.False(success);
        Assert.Equal("Authorization could not be re-checked. Nothing was written.", message);
        Assert.Equal(0, _h.AdminNotifications());
    }

    // ---- a protected user, remediated only by an operator who may service it ---------------------------

    private const string Module = "RiskyUsers";

    // The grant that let the action begin is the module's servicer entry in the section-access store, read at every
    // evaluation. An administrator who removes it while the service gets its token has withdrawn it: nothing is sent.
    // The operator, and every policy they hold, are unchanged - only an ask that decides the grant again refuses.
    // It is the protected user's refusal, recorded and announced as one.
    [Fact]
    public async Task TheServicerEntryRemovedWhileTheServiceGotItsToken_SendsNothing_AndRecordsTheProtectedRefusal()
    {
        _h.UserIsProtected = true;
        _h.SetServicers(Module, ServicerGroup);
        var page = PageWithATicket();
        _h.Graph.OnTokenRequest = () => _h.SetServicers(Module);

        await Call(page, "ExecuteActionAsync", Jo(), RiskyUserAction.Dismiss);

        Assert.Empty(_h.Graph.Requests);
        Assert.Equal([Policy, ProtectionCheck, Policy, Policy], _h.Asked);
        AssertTheProtectedRefusal(page, foundAtRecheck: true);
    }

    // The same refusal found when the action begins - nobody may service the user: the same row, the same sentence
    // and the same notice, without the field that says it was found at the re-check.
    [Fact]
    public async Task AProtectedUserNobodyMayService_IsRefusedWhenTheActionBegins_RecordedAndAnnouncedTheSameWay()
    {
        _h.UserIsProtected = true;
        _h.SetServicers(Module);
        var page = PageWithATicket();

        await Call(page, "ExecuteActionAsync", Jo(), RiskyUserAction.Dismiss);

        Assert.Empty(_h.Graph.Requests);
        Assert.Equal([Policy, ProtectionCheck], _h.Asked);
        AssertTheProtectedRefusal(page, foundAtRecheck: false);
    }

    // A refusal whose body is of a shape Graph does not document is still Graph's refusal, and a request that could not
    // leave - the host not resolved - changed nothing: both are failures, never "could not be confirmed".
    [Theory]
    [InlineData("403-null-error")]
    [InlineData("403-string-error")]
    [InlineData("no-such-host")]
    public async Task ARefusalOfAnyBodyShape_OrARequestThatNeverLeft_IsAFailure_NotUndetermined(string how)
    {
        var page = PageWithATicket();
        switch (how)
        {
            case "403-null-error":
                _h.Graph[Dismiss] = (System.Net.HttpStatusCode.Forbidden, "{\"error\":null}");
                break;
            case "403-string-error":
                _h.Graph[Dismiss] = (System.Net.HttpStatusCode.Forbidden, "{\"error\":\"Forbidden\"}");
                break;
            default:
                _h.Graph.Faults[Dismiss] = new HttpRequestException(HttpRequestError.NameResolutionError, "No such host is known.");
                break;
        }

        await Call(page, "ExecuteActionAsync", Jo(), RiskyUserAction.Dismiss);

        var row = Assert.Single(_h.AuditRows());
        Assert.Equal("Failed", Text(row, "result"));
        var (success, message) = Shown(page);
        Assert.False(success);
        Assert.DoesNotContain("could not be confirmed", message, StringComparison.Ordinal);
        var (subject, _) = Assert.Single(_h.AdminMails());
        Assert.Contains(" - FAILED - ", subject, StringComparison.Ordinal);
    }

    // The request was sent and its answer was lost, or Graph answered with an error that does not say whether it was
    // applied: not a failure. Filed Undetermined, said as could not be confirmed, and the row names the grant that held
    // at the last ask - the request may have been applied under it.
    [Theory]
    [InlineData("lost")]
    [InlineData("504")]
    public async Task ARemediationSentWhoseOutcomeIsNotKnown_IsUndetermined_AndCarriesTheGrant(string how)
    {
        _h.UserIsProtected = true;
        _h.SetServicers(Module, ServicerGroup);
        var page = PageWithATicket();
        if (how == "lost")
            _h.Graph.Faults[Dismiss] = new HttpRequestException("The connection was reset.");
        else
            _h.Graph[Dismiss] = (System.Net.HttpStatusCode.GatewayTimeout, "{}");

        await Call(page, "ExecuteActionAsync", Jo(), RiskyUserAction.Dismiss);

        Assert.Equal([Dismiss], _h.Graph.Requests);
        var row = Assert.Single(_h.AuditRows());
        Assert.Equal("Undetermined", Text(row, "result"));
        Assert.Equal(ServicedBy(ServicerGroup), Text(row, "protectedPrincipalServiced"));
        var (success, message) = Shown(page);
        Assert.False(success);
        Assert.StartsWith("Whether Dismiss was applied could not be confirmed", message, StringComparison.Ordinal);
        Assert.EndsWith("Check the user's current riskState before trying again.", message, StringComparison.Ordinal);

        // The administrators' mail says what the row says: not confirmed, never failed.
        var (subject, body) = Assert.Single(_h.AdminMails());
        Assert.Contains(" - NOT CONFIRMED - ", subject, StringComparison.Ordinal);
        Assert.Contains(StatusRow("NOT CONFIRMED"), body, StringComparison.Ordinal);
    }

    // What throws before the request is sent - the sign-in for it - sent nothing: a plain failure.
    [Fact]
    public async Task AFailureBeforeTheRequestIsSent_IsAFailure_WithNothingSent()
    {
        var page = PageWithATicket();
        _h.Graph.OnTokenRequest = () => throw new HttpRequestException("The sign-in endpoint could not be reached.");

        await Call(page, "ExecuteActionAsync", Jo(), RiskyUserAction.Dismiss);

        Assert.Empty(_h.Graph.Requests);
        Assert.Equal("Failed", Text(Assert.Single(_h.AuditRows()), "result"));
    }

    // A servicer entry that cannot be read, when the action begins or while the service gets its token: a check that
    // could not be made, not a protected user the operator may not service, and nobody is told of an attempt.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AServicerEntryThatCannotBeRead_SendsNothing_AndIsACheckThatCouldNotBeMade(bool atTheRecheck)
    {
        _h.UserIsProtected = true;
        _h.SetServicers(Module, ServicerGroup);
        var page = PageWithATicket();
        if (atTheRecheck)
            _h.Graph.OnTokenRequest = () => _h.SectionStore.ReadsFail = true;
        else
            _h.SectionStore.ReadsFail = true;

        await Call(page, "ExecuteActionAsync", Jo(), RiskyUserAction.Dismiss);

        Assert.Empty(_h.Graph.Requests);
        var row = Assert.Single(_h.AuditRows());
        Assert.Equal(AuthorizationRecheck.UnreadableNothingWritten, Text(row, "error"));
        AssertRefusalRow(row, WriteRefusal.AuthorizationStep, atTheRecheck);
        Assert.Equal(AuthorizationRecheck.UnreadableNothingWritten, Shown(page).Message);
        Assert.Equal(0, _h.AdminNotifications());
    }

    /// <summary>
    /// A protected user's refusal: one row saying what matched, that the protected-principal check refused and that
    /// nothing was attempted; the sentence the operator is shown; and one administrator notice, of a failure.
    /// </summary>
    private void AssertTheProtectedRefusal(Page page, bool foundAtRecheck)
    {
        var row = Assert.Single(_h.AuditRows());
        Assert.Equal("RiskyUsers_Dismiss", Text(row, "action"));
        Assert.Equal("Failed", Text(row, "result"));
        Assert.Equal($"Protected principal (directory-unresolved) - matched rules: {ProtectionRule}", Text(row, "error"));
        Assert.Null(Text(row, "protectedPrincipalServiced"));
        AssertRefusalRow(row, "ProtectedPrincipalCheck", foundAtRecheck);

        var (success, message) = Shown(page);
        Assert.False(success);
        Assert.Equal("This user is a protected principal. Risk remediation is not permitted.", message);
        var (announcedSuccess, announced) = Assert.Single(_h.AdminNotices());
        Assert.False(announcedSuccess);
        Assert.Equal(message, announced);
    }

    // Still serviced when the request is sent, but by another entry than the one that held at the page's check: the
    // row names the grant of the last ask.
    [Fact]
    public async Task TheServicerEntryChangedWhileTheServiceGotItsToken_IsSent_AndTheRowNamesTheGrantThatHeldAtTheLastAsk()
    {
        _h.UserIsProtected = true;
        _h.SetServicers(Module, ServicerGroup);
        var page = PageWithATicket();
        _h.Graph.OnTokenRequest = () => _h.SetServicers(Module, OtherServicerGroup);

        await Call(page, "ExecuteActionAsync", Jo(), RiskyUserAction.Dismiss);

        Assert.Equal([Dismiss], _h.Graph.Requests);
        var row = Assert.Single(_h.AuditRows());
        Assert.Equal("Success", Text(row, "result"));
        Assert.Equal(ServicedBy(OtherServicerGroup), Text(row, "protectedPrincipalServiced"));
    }

    /// <summary>The verdict the page shows for the user's row.</summary>
    private static (bool Success, string Message) Shown(Page page)
    {
        var outcomes = (System.Collections.IDictionary)typeof(Page)
            .GetField("rowOutcomes", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!.GetValue(page)!;
        var outcome = outcomes[Jo().Id]!;
        return ((bool)outcome.GetType().GetProperty("Success")!.GetValue(outcome)!,
            (string)outcome.GetType().GetProperty("Message")!.GetValue(outcome)!);
    }

    private Page PageWithATicket()
    {
        _h.Graph[Dismiss] = (HttpStatusCode.NoContent, "");

        var page = new Page();
        _h.Inject(page);
        SetProperty(page, "RiskyUsersService", new RiskyUsersService(() => Task.FromResult<GraphTokenClient?>(_h.GraphClient())));
        SetField(page, "actionTicket", Ticket);
        return page;
    }
}
