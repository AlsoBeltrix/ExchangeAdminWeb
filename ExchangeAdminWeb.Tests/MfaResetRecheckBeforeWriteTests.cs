using System.Net;
using System.Text.Json;
using ExchangeAdminWeb.Services;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using static ExchangeAdminWeb.Tests.RecheckBeforeWriteHarness;
using Page = ExchangeAdminWeb.Components.Pages.MfaReset;

namespace ExchangeAdminWeb.Tests;

/// <summary>
/// The MFA Reset permission is asked again after the protected-principal check, as the last thing the page awaits
/// before the reset, and by the reset itself before each method it deletes. An operator whose permission goes before
/// the first delete removes nothing and is refused as an operator without the permission is; one whose permission
/// goes between deletes stops the reset part-way, and the result, the audit row and the administrators' mail name
/// what was removed and what was not.
/// </summary>
/// <remarks>
/// The compiled page's ExecuteReset, driven by reflection over the real <see cref="MfaResetService"/> and a stand-in
/// Graph that lists three methods for the user - removed in the order phone, authenticator, email - and accepts their
/// deletes.
/// </remarks>
public sealed class MfaResetRecheckBeforeWriteTests : IDisposable
{
    private const string Policy = "MfaReset";
    private const string Target = "jo.doe@contoso.com";
    private const string ListMethods = $"GET /users/{Target}/authentication/methods";
    private const string DeleteThePhone = $"DELETE /users/{Target}/authentication/phoneMethods/m1";
    private const string DeleteTheAuthenticator = $"DELETE /users/{Target}/authentication/microsoftAuthenticatorMethods/m2";
    private const string DeleteTheEmail = $"DELETE /users/{Target}/authentication/emailMethods/m3";

    // What each method is called in the result, the row and the mail: its type, for the phone its kind, and its id.
    private const string Phone = "Phone (mobile, id m1)";
    private const string Authenticator = "MicrosoftAuthenticator (id m2)";
    private const string Email = "Email (id m3)";
    private const string Undeletable = "#microsoft.graph.platformCredentialAuthenticationMethod (id m4)";

    // What the methods' details are, which stay on the page: the phone's number, the address, the device names.
    private static readonly string[] Details = ["+1 555 0100", "555 0100", "jo@contoso.com", "Phone app", "Jos-MacBook"];

    private readonly RecheckBeforeWriteHarness _h = new();

    public void Dispose() => _h.Dispose();

    // ---- the page's own second ask, before the reset is called -------------------------------------

    // Withdrawn either way: the permission taken away, or the circuit revoked - which only an ask that reads the
    // operator afresh can see.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PermissionWithdrawnWhileTheProtectionCheckRan_RemovesNothing_AndRecordsTheRefusal(bool byRevokingTheCircuit)
    {
        var page = PageWithMethodsListed();
        _h.DuringTheProtectionCheck = () => _h.Withdraw(byRevokingTheCircuit);

        await Call(page, "ExecuteReset");

        Assert.Empty(_h.Graph.Requests);
        Assert.Equal([Policy, ProtectionCheck, Policy], _h.Asked);
        AssertThePlainRefusal(page, "Authorization denied.", "Authorization denied");
    }

    // A permission that cannot be read is a refusal like any other - nothing was removed - and not a failed reset: one
    // row in the shared piece's words, and no mail. Whichever of the page's two asks it is.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task APermissionThatCannotBeReadAtThePagesAsk_IsRefused_RemovesNothing_AndMailsNobody(bool afterTheProtectionCheck)
    {
        var page = PageWithMethodsListed();
        const string unreadable = "the section access store could not be read";
        if (afterTheProtectionCheck)
            _h.DuringTheProtectionCheck = () => _h.PermissionUnreadable = unreadable;
        else
            _h.PermissionUnreadable = unreadable;

        await Call(page, "ExecuteReset");

        Assert.Empty(_h.Graph.Requests);
        AssertThePlainRefusal(page, AuthorizationRecheck.UnreadableNothingWritten, AuthorizationRecheck.UnreadableNothingWritten,
            foundAtRecheck: afterTheProtectionCheck);
    }

    // The page opened under another account and the reset refused at its first ask: the refusal row names the account the
    // ask read, not the page-load account; and one that read no usable account says Unknown.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ARefusalAtTheFirstAsk_IsRecordedUnderTheAccountTheAskRead(bool readNoAccount)
    {
        var page = PageWithMethodsListed();
        SetField(page, "currentUser", "CONTOSO\\opened-the-page");
        if (readNoAccount)
            _h.SignInWithoutAnAccountSid();
        else
            _h.Permitted = false;

        await Call(page, "ExecuteReset");

        Assert.Empty(_h.Graph.Requests);
        var row = Assert.Single(_h.AuditRows());
        Assert.Equal("Failed", Text(row, "result"));
        Assert.Equal(readNoAccount ? "Unknown" : "operator", Text(row, "user"));
        Assert.Equal(0, _h.AdminNotifications());
    }

    // ---- every row and mail of a reset names the account its first ask read, with that account's address ------------

    // The page opened under one account and the reset clicked under another, who is allowed: the row and the mail name the
    // account that clicked.
    [Fact]
    public async Task AnAllowedReset_ClickedUnderAnotherAccount_IsRecordedAndMailedUnderTheAccountThatClicked()
    {
        var page = PageWithMethodsListed();
        ClickActorCases.OpenedByAnotherAccount(_h, page);

        await Call(page, "ExecuteReset");

        Assert.Contains(DeleteTheEmail, _h.Graph.Requests);
        Assert.Equal("Success", Text(Assert.Single(_h.AuditRows()), "result"));
        Assert.NotEmpty(_h.AdminNotices());
        ClickActorCases.AssertEveryRecordNames(_h, ClickActorCases.Clicker, ClickActorCases.CircuitAddress);
    }

    // The reset's completion line in the page's own log names the account that clicked, as its row and mail do.
    [Fact]
    public async Task AnAllowedReset_ClickedUnderAnotherAccount_IsLoggedUnderTheAccountThatClicked()
    {
        var page = PageWithMethodsListed();
        var log = new CapturingPageLogger<Page>();
        SetProperty(page, "Logger", log);
        ClickActorCases.OpenedByAnotherAccount(_h, page);

        await Call(page, "ExecuteReset");

        Assert.Contains(DeleteTheEmail, _h.Graph.Requests);
        Assert.Equal(ClickActorCases.Clicker, log.Single("reset MFA for")["Admin"]);
    }

    // With no circuit address, each account with an address of its own: the reset's row, allowed or refused, carries the
    // address of the account that clicked; with no account read, Unknown, never the page-opener's.
    [Theory]
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(false, true)]
    public async Task AResetWithNoCircuitAddress_CarriesTheAddressOfTheAccountItNames(bool allowed, bool readNoAccount)
    {
        var page = PageWithMethodsListed();
        ClickActorCases.OpenedByAnotherAccount(_h, page, noCircuitAddress: true);
        if (readNoAccount)
            _h.SignInWithoutAnAccountSid();
        _h.Permitted = allowed;

        await Call(page, "ExecuteReset");

        Assert.Equal(allowed, _h.Graph.Requests.Contains(DeleteTheEmail));
        ClickActorCases.AssertEveryRecordNames(_h, readNoAccount ? null : ClickActorCases.Clicker,
            readNoAccount ? "Unknown" : ClickActorCases.ClickerAddress);
    }

    // A later ask of the same click refuses after the circuit came to hold yet another account: the refusal is recorded
    // under the account that clicked, with its address.
    [Fact]
    public async Task ARefusalAtALaterAsk_AfterTheAccountChangedAgain_IsRecordedUnderTheAccountThatClicked()
    {
        var page = PageWithMethodsListed();
        ClickActorCases.OpenedByAnotherAccount(_h, page, noCircuitAddress: true);
        _h.DuringTheProtectionCheck = () => _h.SignInAs(ClickActorCases.Other, ClickActorCases.OtherSid);

        await Call(page, "ExecuteReset");

        Assert.Empty(_h.Graph.Requests);
        AssertRefusalRow(Assert.Single(_h.AuditRows()), "AccountChanged", foundAtRecheck: true);
        ClickActorCases.AssertEveryRecordNames(_h, ClickActorCases.Clicker, ClickActorCases.ClickerAddress);
    }

    // A signed-in account whose name throws when read: the reset completes as it would have, nothing escapes the handler,
    // and its row and mail name no account rather than the page-opener.
    [Fact]
    public async Task AnAccountWhoseNameThrows_ResetsAsItWouldHave_AndNamesNoAccount()
    {
        var page = PageWithMethodsListed();
        ClickActorCases.OpenedByAnotherAccount(_h, page);
        _h.SignInWithANameThatThrows(ClickActorCases.ClickerSid);

        await Call(page, "ExecuteReset");

        Assert.Contains(DeleteTheEmail, _h.Graph.Requests);
        Assert.Equal("Success", Text(Assert.Single(_h.AuditRows()), "result"));
        ClickActorCases.AssertEveryRecordNames(_h, null, ClickActorCases.CircuitAddress);
    }

    // ---- the reset's ask before each delete ----------------------------------------------------------

    // Each of the reset's asks reads the operator afresh too: withdrawn either way, by the permission or by the circuit.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PermissionWithdrawnWhileTheMethodsWereRead_RemovesNothing_IsThePlainRefusal_AndMailsNobody(bool byRevokingTheCircuit)
    {
        var page = PageWithMethodsListed();
        WhenGraphIsSent(ListMethods, () => _h.Withdraw(byRevokingTheCircuit));

        await Call(page, "ExecuteReset");

        // The page's two asks passed; the reset's own ask, before its first delete, refused.
        Assert.Equal([ListMethods], _h.Graph.Requests);
        Assert.Equal([Policy, ProtectionCheck, Policy, Policy], _h.Asked);
        AssertThePlainRefusal(page, "Authorization denied.", "Authorization denied");
    }

    // Withdrawn while the reset signs in to Graph, which it does once and before anything else: its first ask refuses.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PermissionWithdrawnWhileTheResetGotItsToken_RemovesNothing_IsThePlainRefusal_AndMailsNobody(bool byRevokingTheCircuit)
    {
        var page = PageWithMethodsListed();
        _h.Graph.OnTokenRequest = () => _h.Withdraw(byRevokingTheCircuit);

        await Call(page, "ExecuteReset");

        Assert.Equal([ListMethods], _h.Graph.Requests);
        Assert.Equal(1, _h.Graph.TokenRequests);
        Assert.Equal([Policy, ProtectionCheck, Policy, Policy], _h.Asked);
        AssertThePlainRefusal(page, "Authorization denied.", "Authorization denied");
    }

    // The circuit is marked revoked before its principal is replaced. In that window the operator it holds is still
    // the one who signed in and would pass the policy; the mark alone refuses, before any policy is asked.
    [Fact]
    public async Task TheCircuitMarkedRevokedWhileTheResetGotItsToken_RemovesNothing_ThoughItsOperatorWouldStillPass()
    {
        var page = PageWithMethodsListed();
        _h.Graph.OnTokenRequest = _h.MarkTheCircuitRevoked;

        await Call(page, "ExecuteReset");

        Assert.Equal([ListMethods], _h.Graph.Requests);
        Assert.True(_h.CurrentOperator.Identity?.IsAuthenticated);
        Assert.True(_h.Permitted);
        Assert.Equal([Policy, ProtectionCheck, Policy], _h.Asked);
        AssertThePlainRefusal(page, "Authorization denied.", "Authorization denied");
    }

    // Marked revoked between two deletes: the delete already sent stands, and no other follows.
    [Fact]
    public async Task TheCircuitMarkedRevokedBetweenDeletes_StopsTheReset()
    {
        var page = PageWithMethodsListed();
        WhenGraphIsSent(DeleteThePhone, _h.MarkTheCircuitRevoked);

        await Call(page, "ExecuteReset");

        Assert.Equal([ListMethods, DeleteThePhone], _h.Graph.Requests);
        Assert.Equal([Policy, ProtectionCheck, Policy, Policy], _h.Asked);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PermissionWithdrawnBetweenDeletes_StopsTheReset_NamesWhatWasRemovedAndWhatWasNot_AndMailsAdministrators(bool byRevokingTheCircuit)
    {
        var page = PageWithMethodsListed();
        WhenGraphIsSent(DeleteThePhone, () => _h.Withdraw(byRevokingTheCircuit));

        await Call(page, "ExecuteReset");

        Assert.Equal([ListMethods, DeleteThePhone], _h.Graph.Requests);
        Assert.Equal([Policy, ProtectionCheck, Policy, Policy, Policy], _h.Asked);

        const string stopped =
            "MFA reset stopped part-way: the operator's permission to reset could no longer be confirmed (Authorization denied). "
            + $"Confirmed removals: 1 of 3 method(s): {Phone}. Never attempted: {Authenticator}, {Email}.";
        AssertNotEveryMethodRemoved(page, stopped, removed: [Phone], notAttempted: [Authenticator, Email]);
    }

    [Fact]
    public async Task APermissionThatCannotBeReadBetweenDeletes_StopsTheReset_AndSaysItCouldNotBeReChecked()
    {
        var page = PageWithMethodsListed();
        WhenGraphIsSent(DeleteTheAuthenticator, () => _h.PermissionUnreadable = "the section access store could not be read");

        await Call(page, "ExecuteReset");

        Assert.Equal([ListMethods, DeleteThePhone, DeleteTheAuthenticator], _h.Graph.Requests);

        const string stopped =
            "MFA reset stopped part-way: the operator's permission to reset could no longer be confirmed (Authorization could not be re-checked). "
            + $"Confirmed removals: 2 of 3 method(s): {Phone}, {Authenticator}. Never attempted: {Email}.";
        AssertNotEveryMethodRemoved(page, stopped, removed: [Phone, Authenticator], notAttempted: [Email]);
    }

    // ---- what became of each method, group by group ------------------------------------------------

    // A delete Graph refuses and one it answers 404 are different things, and neither is a method never reached. The
    // permission then goes, so the last method is never attempted: every group in one result, each said apart.
    [Fact]
    public async Task AResetStoppedPartWay_SaysEachGroupApart_OnThePageInTheRowAndInTheMail()
    {
        var page = PageWithMethodsListed(withAMethodThatCannotBeDeleted: true);
        _h.Graph[DeleteThePhone] = (HttpStatusCode.Forbidden, """{"error":{"code":"Authorization_RequestDenied","message":"Insufficient privileges."}}""");
        _h.Graph[DeleteTheAuthenticator] = (HttpStatusCode.NotFound, "{}");
        WhenGraphIsSent(DeleteTheAuthenticator, () => _h.Permitted = false);

        await Call(page, "ExecuteReset");

        Assert.Equal([ListMethods, DeleteThePhone, DeleteTheAuthenticator], _h.Graph.Requests);
        const string stopped =
            "MFA reset stopped part-way: the operator's permission to reset could no longer be confirmed (Authorization denied). "
            + $"Confirmed removals: 0 of 4 method(s): none. Never attempted: {Email}. Refused by Graph: {Phone} (403 Forbidden). "
            + $"Already gone when its delete was sent (Graph answered 404 Not Found): {Authenticator}. "
            + $"Cannot be deleted here (no delete endpoint for this kind of method): {Undeletable}.";
        AssertNotEveryMethodRemoved(page, stopped, removed: [], notAttempted: [Email], refusedByGraph: [$"{Phone} (403 Forbidden)"],
            alreadyGone: [Authenticator], undeletable: [Undeletable], total: 4);
    }

    // ---- a protected user, reset only by an operator who may service it ----------------------------

    private const string ProtectedRefused = "This user is a protected principal. MFA reset is not permitted.";

    // The grant that let the reset begin is the module's servicer entry in the section-access store, read at every
    // evaluation. An administrator who removes it while the methods are read has withdrawn it: nothing is removed.
    // The operator, and every policy they hold, are unchanged - only an ask that decides the grant again refuses.
    [Fact]
    public async Task TheServicerEntryRemovedWhileTheMethodsWereRead_RemovesNothing_AndRecordsTheProtectedRefusal()
    {
        _h.UserIsProtected = true;
        _h.SetServicers(Policy, ServicerGroup);
        var page = PageWithMethodsListed();
        WhenGraphIsSent(ListMethods, () => _h.SetServicers(Policy));

        await Call(page, "ExecuteReset");

        Assert.Equal([ListMethods], _h.Graph.Requests);
        var row = Assert.Single(_h.AuditRows());
        Assert.Equal("Failed", Text(row, "result"));
        Assert.Equal($"Protected principal (directory-unresolved) - matched rules: {ProtectionRule}", Text(row, "error"));
        AssertRefusalRow(row, "ProtectedPrincipalCheck", foundAtRecheck: true);
        Assert.Null(Text(row, "protectedPrincipalServiced"));
        AssertTheProtectedRefusalWasShownAndAnnounced(page, row);
    }

    // The same refusal found when the reset begins - nobody may service the user: the same row, the same sentence and
    // the same notice, without the field that says it was found at the re-check.
    [Fact]
    public async Task AProtectedUserNobodyMayService_IsRefusedWhenTheResetBegins_RecordedAndAnnouncedTheSameWay()
    {
        _h.UserIsProtected = true;
        _h.SetServicers(Policy);
        var page = PageWithMethodsListed();

        await Call(page, "ExecuteReset");

        Assert.Empty(_h.Graph.Requests);
        Assert.Equal([Policy, ProtectionCheck], _h.Asked);
        var row = Assert.Single(_h.AuditRows());
        Assert.Equal("Failed", Text(row, "result"));
        Assert.Equal($"Protected principal (directory-unresolved) - matched rules: {ProtectionRule}", Text(row, "error"));
        AssertRefusalRow(row, "ProtectedPrincipalCheck", foundAtRecheck: false);
        AssertTheProtectedRefusalWasShownAndAnnounced(page, row);
    }

    // The servicer entry cannot be read, when the reset begins or at a later ask: nothing is known of the operator's
    // grant. Refused as a check that could not be made - not as a protected user the operator may not service - and
    // no administrator is told of an attempt on a protected account.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AServicerEntryThatCannotBeRead_RemovesNothing_AndIsACheckThatCouldNotBeMade(bool atTheRecheck)
    {
        _h.UserIsProtected = true;
        _h.SetServicers(Policy, ServicerGroup);
        var page = PageWithMethodsListed();
        if (atTheRecheck)
            WhenGraphIsSent(ListMethods, () => _h.SectionStore.ReadsFail = true);
        else
            _h.SectionStore.ReadsFail = true;

        await Call(page, "ExecuteReset");

        Assert.DoesNotContain(_h.Graph.Requests, request => request.StartsWith("DELETE", StringComparison.Ordinal));
        var row = Assert.Single(_h.AuditRows());
        Assert.Equal("Failed", Text(row, "result"));
        Assert.Equal(AuthorizationRecheck.UnreadableNothingWritten, Text(row, "error"));
        AssertRefusalRow(row, WriteRefusal.AuthorizationStep, foundAtRecheck: atTheRecheck);
        Assert.Equal(AuthorizationRecheck.UnreadableNothingWritten, Shown(page).Message);
        Assert.Equal(0, _h.AdminNotifications());
    }

    /// <summary>
    /// What a protected user's refusal carries wherever it was found: the kinds of method the user had, the sentence
    /// the operator is shown, and one administrator notice, of a failure.
    /// </summary>
    private void AssertTheProtectedRefusalWasShownAndAnnounced(Page page, JsonElement row)
    {
        Assert.NotEmpty(Strings(row, "methodTypes"));
        Assert.Equal(ProtectedRefused, Shown(page).Message);
        var (announcedSuccess, announced) = Assert.Single(_h.AdminNotices());
        Assert.False(announcedSuccess);
        Assert.Equal(ProtectedRefused, announced);
    }

    // Removed between two deletes: the reset stops part-way, and the row carries the note of the grant under which
    // the method that was removed was removed.
    [Fact]
    public async Task TheServicerEntryRemovedBetweenDeletes_StopsTheReset_AndTheRowNamesTheGrantTheRemovedMethodWentUnder()
    {
        _h.UserIsProtected = true;
        _h.SetServicers(Policy, ServicerGroup);
        var page = PageWithMethodsListed();
        WhenGraphIsSent(DeleteThePhone, () => _h.SetServicers(Policy));

        await Call(page, "ExecuteReset");

        Assert.Equal([ListMethods, DeleteThePhone], _h.Graph.Requests);
        const string stopped =
            "MFA reset stopped part-way: the operator's permission to reset could no longer be confirmed "
            + "(This user is a protected principal. MFA reset is not permitted). "
            + $"Confirmed removals: 1 of 3 method(s): {Phone}. Never attempted: {Authenticator}, {Email}.";
        AssertNotEveryMethodRemoved(page, stopped, removed: [Phone], notAttempted: [Authenticator, Email]);
        Assert.Equal(ServicedBy(ServicerGroup), Text(Assert.Single(_h.AuditRows()), "protectedPrincipalServiced"));
    }

    // Still serviced at every delete, by another entry from the second on: the row names the grant of the last ask.
    [Fact]
    public async Task TheServicerEntryChangedBetweenDeletes_RemovesEveryMethod_AndTheRowNamesTheGrantThatHeldAtTheLastAsk()
    {
        _h.UserIsProtected = true;
        _h.SetServicers(Policy, ServicerGroup);
        var page = PageWithMethodsListed();
        WhenGraphIsSent(DeleteThePhone, () => _h.SetServicers(Policy, OtherServicerGroup));

        await Call(page, "ExecuteReset");

        Assert.Equal([ListMethods, DeleteThePhone, DeleteTheAuthenticator, DeleteTheEmail], _h.Graph.Requests);
        var row = Assert.Single(_h.AuditRows());
        Assert.Equal("Success", Text(row, "result"));
        Assert.Equal(ServicedBy(OtherServicerGroup), Text(row, "protectedPrincipalServiced"));
    }

    // ---- a reset that throws once deletes have been sent ---------------------------------------------

    // A delete that fails with no answer may have reached Graph. The reset stops there as a part-way result with the
    // cause, and that method is listed as outcome unknown - not as never attempted, and not as still registered.
    [Fact]
    public async Task ADeleteThatThrowsMidWay_IsThePartWayResultWithTheCause_AndItsMethodIsListedAsOutcomeUnknown()
    {
        var page = PageWithMethodsListed();
        _h.Graph.Faults[DeleteTheAuthenticator] = new HttpRequestException("The connection was reset.");

        await Call(page, "ExecuteReset");

        Assert.Equal([ListMethods, DeleteThePhone, DeleteTheAuthenticator], _h.Graph.Requests);
        const string stopped =
            $"MFA reset stopped part-way: no answer came back to the delete of {Authenticator} (The connection was reset). "
            + $"{MfaResetService.CouldNotBeConfirmed} "
            + $"Confirmed removals: 1 of 3 method(s): {Phone}. "
            + $"Outcome unknown - no answer came back to its delete, so it may or may not have been removed: {Authenticator}. "
            + $"Never attempted: {Email}.";
        AssertNotEveryMethodRemoved(page, stopped, removed: [Phone], notAttempted: [Email], outcomeUnknown: [Authenticator]);
    }

    // The first delete of all is no different: it was sent, so the result is the part-way one and not a bare error.
    [Fact]
    public async Task TheFirstDeleteThrowing_IsStillThePartWayResult_WithItsMethodOutcomeUnknown()
    {
        var page = PageWithMethodsListed();
        _h.Graph.Faults[DeleteThePhone] = new TaskCanceledException("The request was canceled due to the configured HttpClient.Timeout of 100 seconds elapsing.");

        await Call(page, "ExecuteReset");

        Assert.Equal([ListMethods, DeleteThePhone], _h.Graph.Requests);
        const string stopped =
            $"MFA reset stopped part-way: no answer came back to the delete of {Phone} "
            + "(The request was canceled due to the configured HttpClient.Timeout of 100 seconds elapsing). "
            + $"{MfaResetService.CouldNotBeConfirmed} "
            + "Confirmed removals: 0 of 3 method(s): none. "
            + $"Outcome unknown - no answer came back to its delete, so it may or may not have been removed: {Phone}. "
            + $"Never attempted: {Authenticator}, {Email}.";
        AssertNotEveryMethodRemoved(page, stopped, removed: [], notAttempted: [Authenticator, Email], outcomeUnknown: [Phone]);
    }

    // The Graph sign-in running out between deletes and failing to renew: nothing was sent for the method it was
    // renewed for, so that one was never attempted, and the deletes before it stand.
    [Fact]
    public async Task ASignInThatCannotBeRenewedMidWay_IsThePartWayResultWithTheCause_AndSendsNothingMore()
    {
        var page = PageWithMethodsListed();
        _h.Graph.TokenLifetimeSeconds = 60;
        _h.Graph.OnTokenRequest = () =>
        {
            if (_h.Graph.Requests.Contains(DeleteThePhone))
                throw new HttpRequestException("login.microsoftonline.com could not be reached.");
        };

        await Call(page, "ExecuteReset");

        Assert.Equal([ListMethods, DeleteThePhone], _h.Graph.Requests);
        const string stopped =
            $"MFA reset stopped part-way: the Graph sign-in could not be renewed before the delete of {Authenticator} "
            + "(login.microsoftonline.com could not be reached). "
            + $"Confirmed removals: 1 of 3 method(s): {Phone}. Never attempted: {Authenticator}, {Email}.";
        AssertNotEveryMethodRemoved(page, stopped, removed: [Phone], notAttempted: [Authenticator, Email]);
    }

    // A sign-in with five minutes or less to run is renewed by the Graph client before every request it makes of its
    // own accord. The reset takes the token each delete is sent with before that delete's ask, so even then nothing is
    // fetched between an ask and its delete.
    [Fact]
    public async Task WithASignInRenewedEveryTime_NothingIsFetchedBetweenAnAskAndItsDelete()
    {
        var page = PageWithMethodsListed();
        _h.Graph.TokenLifetimeSeconds = 60;

        await Call(page, "ExecuteReset");

        const string ask = $"ask {Policy}";
        Assert.Equal(
            [
                ask, ProtectionCheck, ask, StandInGraph.TokenRequest, ListMethods,
                StandInGraph.TokenRequest, ask, DeleteThePhone,
                StandInGraph.TokenRequest, ask, DeleteTheAuthenticator,
                StandInGraph.TokenRequest, ask, DeleteTheEmail,
            ],
            _h.Sequence);
        Assert.True(Shown(page).Success, Shown(page).Message);
    }

    // A sign-in that fails is never an outcome unknown. The token a delete is sent with is taken before that delete's
    // ask, so a sign-in that cannot be had means its delete was not sent: whichever sign-in it is that fails, every
    // method is either removed - its delete was sent and answered - or never attempted.
    [Theory]
    [InlineData(3, new[] { Phone }, new[] { Authenticator, Email }, Authenticator)]
    [InlineData(4, new[] { Phone, Authenticator }, new[] { Email }, Email)]
    public async Task ASignInThatFailsOnceDeletesHaveBeenSent_IsNeverAnOutcomeUnknown_WhicheverSignInItIs(
        int failingSignIn, string[] removed, string[] notAttempted, string renewedFor)
    {
        var page = PageWithMethodsListed();
        _h.Graph.TokenLifetimeSeconds = 60;
        _h.Graph.OnTokenRequest = () =>
        {
            if (_h.Graph.TokenRequests == failingSignIn)
                throw new HttpRequestException("login.microsoftonline.com could not be reached.");
        };

        await Call(page, "ExecuteReset");

        // One sign-in to read the methods, then one before each delete's ask, and none after an ask.
        Assert.Equal(failingSignIn, _h.Graph.TokenRequests);
        var stopped =
            $"MFA reset stopped part-way: the Graph sign-in could not be renewed before the delete of {renewedFor} "
            + "(login.microsoftonline.com could not be reached). "
            + $"Confirmed removals: {removed.Length} of 3 method(s): {string.Join(", ", removed)}. Never attempted: {string.Join(", ", notAttempted)}.";
        AssertNotEveryMethodRemoved(page, stopped, removed, notAttempted);
    }

    // The sign-in before the first delete failing: nothing was sent, so nothing is unknown and nothing was removed.
    [Fact]
    public async Task ASignInThatFailsBeforeTheFirstDelete_SendsNoDelete_AndIsAFailedResetWithNothingUnknown()
    {
        var page = PageWithMethodsListed();
        _h.Graph.TokenLifetimeSeconds = 60;
        _h.Graph.OnTokenRequest = () =>
        {
            if (_h.Graph.TokenRequests == 2)
                throw new HttpRequestException("login.microsoftonline.com could not be reached.");
        };

        await Call(page, "ExecuteReset");

        Assert.Equal([ListMethods], _h.Graph.Requests);
        var row = Assert.Single(_h.AuditRows());
        Assert.Equal("Failed", Text(row, "result"));
        Assert.Equal("login.microsoftonline.com could not be reached.", Text(row, "error"));
        Assert.False(row.TryGetProperty("outcomeUnknownMethods", out _));
        Assert.False(Shown(page).Success);
    }

    [Theory]
    [InlineData("Phone", "mobile", "3179e48a", "Phone (mobile, id 3179e48a)")]
    [InlineData("Phone", "", "3179e48a", "Phone (id 3179e48a)")]
    [InlineData("Email", "", "3ddfcfc8", "Email (id 3ddfcfc8)")]
    public void AMethodIsNamedByItsTypeItsKindOfPhoneAndItsId_NeverByWhatItHolds(string type, string phoneType, string id, string expected)
    {
        var method = new AuthMethod { Id = id, MethodType = type, PhoneType = phoneType, Detail = "+1 555 0100" };

        Assert.Equal(expected, MfaResetService.NameOf(method));
    }

    // ---- an answer that does not say whether the delete was applied -------------------------------------------

    // A server or gateway error, or a timeout, can come back once Graph has acted on a delete as well as before: the
    // method may be gone. It is not a refusal, and the reset it leaves is one that could not be confirmed - told as
    // that, filed Undetermined, and mailed with that said - not a failed one. The reset goes on to the next method.
    [Theory]
    [InlineData(HttpStatusCode.InternalServerError, "500 InternalServerError")]
    [InlineData(HttpStatusCode.BadGateway, "502 BadGateway")]
    [InlineData(HttpStatusCode.ServiceUnavailable, "503 ServiceUnavailable")]
    [InlineData(HttpStatusCode.GatewayTimeout, "504 GatewayTimeout")]
    [InlineData(HttpStatusCode.RequestTimeout, "408 RequestTimeout")]
    public async Task ADeleteAnsweredWithAnErrorThatDoesNotSayWhetherItWasApplied_IsOutcomeUnknown_AndTheResetCouldNotBeConfirmed(
        HttpStatusCode status, string answer)
    {
        var page = PageWithMethodsListed();
        _h.Graph[DeleteTheAuthenticator] = (status, """{"error":{"code":"ServiceUnavailable","message":"The service is temporarily unavailable."}}""");

        await Call(page, "ExecuteReset");

        Assert.Equal([ListMethods, DeleteThePhone, DeleteTheAuthenticator, DeleteTheEmail], _h.Graph.Requests);
        var finished =
            $"MFA reset could not be confirmed. {MfaResetService.CouldNotBeConfirmed} "
            + $"Confirmed removals: 2 of 3 method(s): {Phone}, {Email}. "
            + "Outcome unknown - Graph's answer to its delete does not say whether it was applied, "
            + $"so it may or may not have been removed: {Authenticator} ({answer}).";
        AssertNotEveryMethodRemoved(page, finished, removed: [Phone, Email], outcomeUnknown: [$"{Authenticator} ({answer})"]);

        // Never "finished without removing every method": the method whose answer did not say may be gone.
        Assert.Equal(MfaResetOutcome.CouldNotBeConfirmed, Shown(page).Outcome);
        Assert.DoesNotContain("without removing", Shown(page).Message, StringComparison.Ordinal);

        // The mail is told the same outcome, and as it is rendered its subject and its status say NOT CONFIRMED, not FAILED.
        var mail = _h.Email.ReceivedCalls()
            .Single(call => call.GetMethodInfo().Name == nameof(EmailService.SendAdminNotificationAsync)).GetArguments();
        var details = (IReadOnlyDictionary<string, string>)mail[5]!;
        Assert.Equal("Could not be confirmed - a method may or may not have been removed", details["Outcome"]);
        Assert.Equal(true, mail[7]);
        var (subject, body) = EmailService.ModuleNotificationMail(
            (string)mail[0]!, (string)mail[1]!, (string)mail[2]!, (bool)mail[3]!, (string)mail[4]!, details, (string?)mail[6], (bool)mail[7]!);
        Assert.Equal($"[Admin] MfaReset_Execute - NOT CONFIRMED - Ticket #{mail[4]}", subject);
        Assert.Contains("<tr><td>Status</td><td>NOT CONFIRMED</td></tr>", body, StringComparison.Ordinal);
        Assert.DoesNotContain("FAILED", body, StringComparison.Ordinal);
    }

    // The reset's own log lines decide nothing: a logging provider that throws - here on the warning of a delete Graph
    // answered 202 - neither stops the reset nor replaces its result. Every delete is sent; the page, the audit row and
    // the mail carry two confirmed removals and one not confirmed.
    [Fact]
    public async Task AResetWhoseLoggerThrows_SendsEveryDelete_AndKeepsWhatBecameOfEachMethod()
    {
        var page = PageWithMethodsListed();
        _h.Graph[DeleteTheAuthenticator] = (HttpStatusCode.Accepted, "");
        SetProperty(page, "MfaService", new MfaResetService(new ThrowingServiceLogger(), _h.GraphClientsFor(Policy)));

        await Call(page, "ExecuteReset");

        Assert.Equal([ListMethods, DeleteThePhone, DeleteTheAuthenticator, DeleteTheEmail], _h.Graph.Requests);
        var finished =
            $"MFA reset could not be confirmed. {MfaResetService.CouldNotBeConfirmed} "
            + $"Confirmed removals: 2 of 3 method(s): {Phone}, {Email}. "
            + "Outcome unknown - Graph's answer to its delete does not say whether it was applied, "
            + $"so it may or may not have been removed: {Authenticator} (202 Accepted).";
        AssertNotEveryMethodRemoved(page, finished, removed: [Phone, Email], outcomeUnknown: [$"{Authenticator} (202 Accepted)"]);
        Assert.Equal(true, _h.Email.ReceivedCalls()
            .Single(call => call.GetMethodInfo().Name == nameof(EmailService.SendAdminNotificationAsync)).GetArguments()[7]);
    }

    // The reset's summary log line says the outcome the reset came to: one with a delete that may have landed is logged
    // as not confirmed, never as having left a method; one Graph refused a delete of is logged as not removed.
    [Theory]
    [InlineData(HttpStatusCode.Accepted, MfaResetOutcome.CouldNotBeConfirmed)]
    [InlineData(HttpStatusCode.Forbidden, MfaResetOutcome.NotRemoved)]
    public async Task TheResetsSummaryLogLine_SaysTheOutcomeItCameTo(HttpStatusCode authenticatorAnswer, MfaResetOutcome outcome)
    {
        var page = PageWithMethodsListed();
        _h.Graph[DeleteTheAuthenticator] = (authenticatorAnswer, "");
        var log = new CapturingPageLogger<MfaResetService>();
        SetProperty(page, "MfaService", new MfaResetService(log, _h.GraphClientsFor(Policy)));

        await Call(page, "ExecuteReset");

        Assert.Equal(outcome, Shown(page).Outcome);
        var summary = Assert.Single(log.Lines, line => line.Text.StartsWith("MFA reset for ", StringComparison.Ordinal));
        Assert.Equal(outcome, summary.Values["Outcome"]);
        Assert.DoesNotContain("did not remove", summary.Text, StringComparison.Ordinal);
    }

    /// <summary>The reset service's logger, every one of whose lines throws.</summary>
    private sealed class ThrowingServiceLogger : Microsoft.Extensions.Logging.ILogger<MfaResetService>
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(Microsoft.Extensions.Logging.LogLevel logLevel) => true;

        public void Log<TState>(Microsoft.Extensions.Logging.LogLevel logLevel, Microsoft.Extensions.Logging.EventId eventId, TState state,
            Exception? exception, Func<TState, Exception?, string> formatter) =>
            throw new InvalidOperationException("The logging provider failed.");
    }

    // A success that does not confirm the delete - Graph took the request and did not say it was applied - may or may
    // not have removed the method: it is an outcome unknown, never a confirmed removal, and the reset could not be
    // confirmed. Only 204 No Content and 200 OK confirm a delete.
    [Theory]
    [InlineData(HttpStatusCode.Accepted, "202 Accepted")]
    [InlineData(HttpStatusCode.NonAuthoritativeInformation, "203 NonAuthoritativeInformation")]
    public async Task ADeleteAnsweredWithASuccessThatDoesNotConfirmIt_IsOutcomeUnknown_NeverARemoval(HttpStatusCode status, string answer)
    {
        var page = PageWithMethodsListed();
        _h.Graph[DeleteTheAuthenticator] = (status, "");

        await Call(page, "ExecuteReset");

        Assert.Equal([ListMethods, DeleteThePhone, DeleteTheAuthenticator, DeleteTheEmail], _h.Graph.Requests);
        var finished =
            $"MFA reset could not be confirmed. {MfaResetService.CouldNotBeConfirmed} "
            + $"Confirmed removals: 2 of 3 method(s): {Phone}, {Email}. "
            + "Outcome unknown - Graph's answer to its delete does not say whether it was applied, "
            + $"so it may or may not have been removed: {Authenticator} ({answer}).";
        AssertNotEveryMethodRemoved(page, finished, removed: [Phone, Email], outcomeUnknown: [$"{Authenticator} ({answer})"]);
        Assert.Equal(MfaResetOutcome.CouldNotBeConfirmed, Shown(page).Outcome);
    }

    // An answer that does say - Graph refusing, for whatever reason, throttling included - is still a refusal, and the
    // reset it leaves is still a failed one.
    [Theory]
    [InlineData(HttpStatusCode.TooManyRequests, "429 TooManyRequests")]
    [InlineData(HttpStatusCode.Forbidden, "403 Forbidden")]
    [InlineData(HttpStatusCode.NotImplemented, "501 NotImplemented")]
    public async Task ADeleteGraphRefuses_IsStillARefusal_AndTheResetAFailedOne(HttpStatusCode status, string answer)
    {
        var page = PageWithMethodsListed();
        _h.Graph[DeleteTheAuthenticator] = (status, """{"error":{"code":"Refused","message":"The method cannot be deleted."}}""");

        await Call(page, "ExecuteReset");

        var finished =
            $"MFA reset finished without removing every method. Confirmed removals: 2 of 3 method(s): {Phone}, {Email}. "
            + $"Refused by Graph: {Authenticator} ({answer}).";
        AssertNotEveryMethodRemoved(page, finished, removed: [Phone, Email], refusedByGraph: [$"{Authenticator} ({answer})"]);
        var details = (IReadOnlyDictionary<string, string>)_h.Email.ReceivedCalls()
            .Single(call => call.GetMethodInfo().Name == nameof(EmailService.SendAdminNotificationAsync)).GetArguments()[5]!;
        Assert.False(details.ContainsKey("Outcome"));
    }

    // ---- the order the methods are removed in -------------------------------------------------------------

    // A user cannot have an alternate mobile number without a mobile one, so Graph cannot delete the mobile while the
    // alternate is there. Whatever order Graph lists them in, the alternate goes first.
    [Fact]
    public void Phones_AreRemovedAlternateMobileFirst_WhateverOrderTheyWereListedIn()
    {
        static AuthMethod APhone(string id, string kind) => new() { Id = id, MethodType = "Phone", PhoneType = kind };
        var listed = new List<AuthMethod>
        {
            new() { Id = "e1", MethodType = "Email" },
            APhone("3179e48a", "mobile"),
            APhone("e37fc753", "office"),
            APhone("b6332ec1", "alternateMobile"),
            new() { Id = "a1", MethodType = "MicrosoftAuthenticator" },
        };

        var ordered = MfaResetService.OrderForRemoval(listed);

        Assert.Equal(["b6332ec1", "3179e48a", "e37fc753", "a1", "e1"], ordered.Select(method => method.Id));
    }

    // And through the reset itself: listed mobile first, the alternate's delete is still the one sent first.
    [Fact]
    public async Task AUserWithAMobileAndAnAlternateMobile_HasTheAlternateDeletedFirst()
    {
        const string deleteTheMobile = $"DELETE /users/{Target}/authentication/phoneMethods/3179e48a";
        const string deleteTheAlternate = $"DELETE /users/{Target}/authentication/phoneMethods/b6332ec1";
        var page = PageWithMethodsListed();
        _h.Graph[ListMethods] = (HttpStatusCode.OK,
            """
            {"value":[
              {"@odata.type":"#microsoft.graph.phoneAuthenticationMethod","id":"3179e48a","phoneNumber":"+1 555 0100","phoneType":"mobile"},
              {"@odata.type":"#microsoft.graph.phoneAuthenticationMethod","id":"b6332ec1","phoneNumber":"+1 555 0101","phoneType":"alternateMobile"}
            ]}
            """);
        _h.Graph[deleteTheMobile] = (HttpStatusCode.NoContent, "");
        _h.Graph[deleteTheAlternate] = (HttpStatusCode.NoContent, "");

        await Call(page, "ExecuteReset");

        Assert.Equal([ListMethods, deleteTheAlternate, deleteTheMobile], _h.Graph.Requests);
        Assert.True(Shown(page).Success, Shown(page).Message);
    }

    // The reset that runs to its end with a delete Graph refused: the same account of it, and no longer a bare count.
    [Fact]
    public async Task AResetThatFinishesWithADeleteGraphRefused_SaysEachGroupApart_AndIsAFailedReset()
    {
        var page = PageWithMethodsListed();
        _h.Graph[DeleteTheAuthenticator] = (HttpStatusCode.BadRequest, """{"error":{"code":"BadRequest","message":"The method cannot be deleted."}}""");

        await Call(page, "ExecuteReset");

        Assert.Equal([ListMethods, DeleteThePhone, DeleteTheAuthenticator, DeleteTheEmail], _h.Graph.Requests);
        const string finished =
            $"MFA reset finished without removing every method. Confirmed removals: 2 of 3 method(s): {Phone}, {Email}. "
            + $"Refused by Graph: {Authenticator} (400 BadRequest).";
        AssertNotEveryMethodRemoved(page, finished, removed: [Phone, Email], refusedByGraph: [$"{Authenticator} (400 BadRequest)"]);
    }

    [Fact]
    public async Task PermissionHeldThroughout_IsAskedBeforeEachDelete_AndEveryMethodIsRemoved()
    {
        var page = PageWithMethodsListed();

        await Call(page, "ExecuteReset");

        Assert.Equal([ListMethods, DeleteThePhone, DeleteTheAuthenticator, DeleteTheEmail], _h.Graph.Requests);
        // The page before the lookup and again before the reset; the reset before each of its three deletes.
        Assert.Equal([Policy, ProtectionCheck, Policy, Policy, Policy, Policy], _h.Asked);

        // One Graph sign-in for the whole reset, made before its first ask: nothing but the delete follows each ask.
        const string ask = $"ask {Policy}";
        Assert.Equal(
            [
                ask, ProtectionCheck, ask, StandInGraph.TokenRequest, ListMethods,
                ask, DeleteThePhone, ask, DeleteTheAuthenticator, ask, DeleteTheEmail,
            ],
            _h.Sequence);

        var row = Assert.Single(_h.AuditRows());
        Assert.Equal("MfaReset_Execute", Text(row, "action"));
        Assert.Equal("Success", Text(row, "result"));
        Assert.Equal(3, row.GetProperty("removedCount").GetInt32());
        Assert.False(row.TryGetProperty("removedMethods", out _));
        Assert.True(Shown(page).Success, Shown(page).Message);
        Assert.True(Assert.Single(_h.AdminNotices()).Success);
    }

    [Fact]
    public async Task AResetHandedNoRecheck_Refuses_AndDeletesNothing()
    {
        ListsThreeMethods();
        var service = new MfaResetService(NullLogger<MfaResetService>.Instance, _h.GraphClientsFor(Policy));

        var result = await service.ResetAllMethodsAsync(Target, authority: null);

        Assert.Equal([ListMethods], _h.Graph.Requests);
        Assert.False(result.Success);
        Assert.True(result.RefusedBeforeAnyDelete);
        Assert.Equal(AuthorizationRecheck.UnreadableNothingWritten, result.Message);
        Assert.Equal(0, result.RemovedCount);
    }

    // ---- assertions ----------------------------------------------------------------------------------

    /// <summary>Nothing was removed: the refusal an operator without the permission gets, one row, no mail.</summary>
    private void AssertThePlainRefusal(Page page, string shownMessage, string recorded, bool foundAtRecheck = true)
    {
        var row = Assert.Single(_h.AuditRows());
        Assert.Equal("MfaReset_Execute", Text(row, "action"));
        Assert.Equal("Failed", Text(row, "result"));
        Assert.Equal(Target, Text(row, "target"));
        Assert.Equal(Ticket, Text(row, "ticket"));
        Assert.Equal(recorded, Text(row, "error"));
        Assert.False(row.TryGetProperty("removedCount", out _));
        // The refusal's own fields, as the ticket refusal on this page carries them: where, and that nothing was tried -
        // and, for one found after the reset's first check had passed, that it was found at the re-check.
        AssertRefusalRow(row, "Authorization", foundAtRecheck);

        var shown = Shown(page);
        Assert.False(shown.Success);
        Assert.Equal(shownMessage, shown.Message);
        Assert.Equal(0, _h.AdminNotifications());
    }

    /// <summary>
    /// The reset left methods behind: never a success, and the page, the row and the mail all carry the same account of
    /// it - the sentence, and in the row one field for each group.
    /// </summary>
    private void AssertNotEveryMethodRemoved(Page page, string said, string[] removed, string[]? notAttempted = null,
        string[]? refusedByGraph = null, string[]? alreadyGone = null, string[]? undeletable = null, int total = 3,
        string[]? outcomeUnknown = null)
    {
        // A reset with a method whose outcome is not known could not be confirmed: it is told and filed as that, and a
        // reset where every method's outcome is known and some were not removed is the failed reset it is.
        var notConfirmed = outcomeUnknown is { Length: > 0 };

        var shown = Shown(page);
        Assert.False(shown.Success);
        Assert.Equal(said, shown.Message);
        Assert.Equal(notConfirmed, shown.OutcomeUnknown);
        Assert.Equal(notConfirmed, said.Contains(MfaResetService.CouldNotBeConfirmed, StringComparison.Ordinal));

        var row = Assert.Single(_h.AuditRows());
        Assert.Equal("MfaReset_Execute", Text(row, "action"));
        Assert.Equal(notConfirmed ? "Undetermined" : "Failed", Text(row, "result"));
        Assert.Equal(Target, Text(row, "target"));
        Assert.Equal(said, Text(row, "error"));
        Assert.Equal(removed.Length, row.GetProperty("removedCount").GetInt32());
        Assert.Equal(total, row.GetProperty("totalMethods").GetInt32());
        Assert.Equal(removed, Strings(row, "removedMethods"));
        Assert.Equal(outcomeUnknown ?? [], Strings(row, "outcomeUnknownMethods"));
        Assert.Equal(notAttempted ?? [], Strings(row, "notAttemptedMethods"));
        Assert.Equal(refusedByGraph ?? [], Strings(row, "refusedByGraphMethods"));
        Assert.Equal(alreadyGone ?? [], Strings(row, "alreadyGoneMethods"));
        Assert.Equal(undeletable ?? [], Strings(row, "undeletableMethods"));

        // Mailed as a failed reset is: administrators must know the account is left with some methods removed.
        var (success, error) = Assert.Single(_h.AdminNotices());
        Assert.False(success);
        Assert.Equal(said, error);

        // Each method is identified, and nothing of what it holds - a number, an address, a device's name - left the page.
        foreach (var detail in Details)
        {
            Assert.DoesNotContain(detail, row.GetRawText(), StringComparison.Ordinal);
            Assert.DoesNotContain(detail, error, StringComparison.Ordinal);
        }
    }

    // ---- what follows a reset cannot turn it into a failed one ------------------------------------------------

    // A reset that removed every method stays the reset it was when what follows it throws - its outcome row cannot be
    // written (no audit writer at all stands in for one that throws), or the provider of its completion log line throws:
    // shown and mailed as removed, recorded once where a row can be written, and nothing escapes the handler.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AResetThatRemovedEveryMethod_StaysRemoved_WhenWhatFollowsItThrows(bool theRowCannotBeWritten)
    {
        var page = PageWithMethodsListed();
        if (theRowCannotBeWritten)
            SetProperty(page, "Audit", null!);
        else
            SetProperty(page, "Logger", new InformationThrowingLogger());

        await Call(page, "ExecuteReset");

        Assert.Equal([ListMethods, DeleteThePhone, DeleteTheAuthenticator, DeleteTheEmail], _h.Graph.Requests);
        var shown = Shown(page);
        Assert.True(shown.Success, shown.Message);
        Assert.Equal(MfaResetOutcome.Removed, shown.Outcome);
        var (mailedAsSuccess, mailedError) = Assert.Single(_h.AdminNotices());
        Assert.True(mailedAsSuccess);
        Assert.Null(mailedError);
        if (theRowCannotBeWritten)
            Assert.Empty(_h.AuditRows());
        else
            Assert.Equal("Success", Text(Assert.Single(_h.AuditRows()), "result"));
    }

    private sealed class InformationThrowingLogger : Microsoft.Extensions.Logging.ILogger<Page>
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(Microsoft.Extensions.Logging.LogLevel logLevel) => true;

        public void Log<TState>(Microsoft.Extensions.Logging.LogLevel logLevel, Microsoft.Extensions.Logging.EventId eventId, TState state,
            Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (logLevel == Microsoft.Extensions.Logging.LogLevel.Information)
                throw new InvalidOperationException("The logging provider failed.");
        }
    }

    // The reset lists the methods again when it runs and removes what it finds then. Three were listed at the click and
    // one is found at the run: the row's method types are of the one the reset processed, not of the three on screen.
    [Fact]
    public async Task AResetThatFindsFewerMethodsThanWereListed_RecordsTheTypesOfTheMethodsItProcessed()
    {
        var page = PageWithMethodsListed();
        _h.Graph[ListMethods] = (HttpStatusCode.OK,
            """{"value":[{"@odata.type":"#microsoft.graph.emailAuthenticationMethod","id":"m3","emailAddress":"jo@contoso.com"}]}""");

        await Call(page, "ExecuteReset");

        Assert.Equal([ListMethods, DeleteTheEmail], _h.Graph.Requests);
        var row = Assert.Single(_h.AuditRows());
        Assert.Equal("Success", Text(row, "result"));
        Assert.Equal(["Email"], Strings(row, "methodTypes"));
    }

    private static string[] Strings(JsonElement row, string name) =>
        row.GetProperty(name).EnumerateArray().Select(value => value.GetString()!).ToArray();

    private static MfaResetResult Shown(Page page) =>
        (MfaResetResult)typeof(Page).GetField("result", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!.GetValue(page)!;

    // ---- the page and its Graph ------------------------------------------------------------------------

    /// <summary>Runs <paramref name="then"/> as Graph is sent <paramref name="request"/>: where a test withdraws the permission.</summary>
    private void WhenGraphIsSent(string request, Action then) =>
        _h.Graph.OnRequest = sent =>
        {
            if (sent == request)
                then();
        };

    /// <param name="andOneThatCannotBeDeleted">A fourth method, of a kind the reset has no delete endpoint for.</param>
    private void ListsThreeMethods(bool andOneThatCannotBeDeleted = false)
    {
        var undeletable = andOneThatCannotBeDeleted
            ? """, {"@odata.type":"#microsoft.graph.platformCredentialAuthenticationMethod","id":"m4","displayName":"Jos-MacBook"}"""
            : "";
        _h.Graph[ListMethods] = (HttpStatusCode.OK,
            $$"""
            {"value":[
              {"@odata.type":"#microsoft.graph.emailAuthenticationMethod","id":"m3","emailAddress":"jo@contoso.com"},
              {"@odata.type":"#microsoft.graph.phoneAuthenticationMethod","id":"m1","phoneNumber":"+1 555 0100","phoneType":"mobile"},
              {"@odata.type":"#microsoft.graph.microsoftAuthenticatorAuthenticationMethod","id":"m2","displayName":"Phone app"}{{undeletable}}
            ]}
            """);
        _h.Graph[DeleteThePhone] = (HttpStatusCode.NoContent, "");
        _h.Graph[DeleteTheAuthenticator] = (HttpStatusCode.NoContent, "");
        _h.Graph[DeleteTheEmail] = (HttpStatusCode.NoContent, "");
    }

    /// <summary>The page with the user's methods listed, a ticket typed and the confirmation accepted.</summary>
    private Page PageWithMethodsListed(bool withAMethodThatCannotBeDeleted = false)
    {
        ListsThreeMethods(withAMethodThatCannotBeDeleted);

        var page = new Page();
        _h.Inject(page);
        SetProperty(page, "MfaService", new MfaResetService(NullLogger<MfaResetService>.Instance, _h.GraphClientsFor(Policy)));
        SetField(page, "listedUpn", Target);
        SetField(page, "ticketNumber", Ticket);
        SetField(page, "methods", new List<AuthMethod>
        {
            new() { Id = "m3", MethodType = "Email", Detail = "jo@contoso.com" },
            new() { Id = "m1", MethodType = "Phone", Detail = "+1 555 0100" },
            new() { Id = "m2", MethodType = "MicrosoftAuthenticator", Detail = "Phone app" },
        });
        SetField(page, "resetConfirmPending", true);
        return page;
    }
}
