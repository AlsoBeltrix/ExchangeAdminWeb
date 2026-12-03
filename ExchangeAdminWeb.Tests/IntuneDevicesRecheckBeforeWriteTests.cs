using System.Net;
using System.Reflection;
using ExchangeAdminWeb.Models;
using ExchangeAdminWeb.Services;
using NSubstitute;
using static ExchangeAdminWeb.Tests.RecheckBeforeWriteHarness;
using Page = ExchangeAdminWeb.Components.Pages.IntuneDevices;

namespace ExchangeAdminWeb.Tests;

/// <summary>
/// An Intune device action's granular policy is asked again after the protected-principal check on the device's
/// primary user, as the last thing awaited before the write: an operator whose grant is withdrawn while that check
/// runs sends nothing to Graph and is refused as an operator without the grant is.
/// </summary>
/// <remarks>
/// The compiled page's ExecuteActionAsync, driven by reflection over the real <see cref="IntuneDeviceService"/> and a
/// stand-in Graph that accepts the retire.
/// </remarks>
public sealed class IntuneDevicesRecheckBeforeWriteTests : IDisposable
{
    private const BindingFlags PrivateInstance = BindingFlags.Instance | BindingFlags.NonPublic;
    private const string Policy = "IntuneDevicesPrivileged";
    private const string DeviceId = "0f1e2d3c-4b5a-6978-8796-a5b4c3d2e1f0";
    private const string Retire = $"POST /deviceManagement/managedDevices/{DeviceId}/retire";
    private const string EntraDeviceId = "6fa60d52-1111-4222-8333-444444444444";
    private const string RemoveTheEntraObject = $"DELETE /devices(deviceId='{EntraDeviceId}')";
    private const string EntraGrantRefused =
        "Authorization denied. Removing the Entra ID device object requires the Intune Devices Entra Delete permission; "
        + "the Intune action above was unaffected.";

    private readonly RecheckBeforeWriteHarness _h = new();

    public void Dispose() => _h.Dispose();

    private static IntuneDevice Laptop() => new()
    {
        Id = DeviceId,
        DeviceName = "LAPTOP-FIN-0042",
        UserPrincipalName = "jo.doe@contoso.com",
        UserId = "6a7b8c9d-0e1f-4a2b-8c3d-4e5f60718293",
        AzureADDeviceId = EntraDeviceId,
    };

    // ---- the Entra ID half, a second write with its own permission -----------------------------------

    [Fact]
    public async Task ACircuitRevokedWhileTheIntuneWriteWasInFlight_RemovesNoEntraObject_AndSaysSo()
    {
        // The Entra half's check is of the operator as the circuit holds them when it is asked, not of the one read
        // before the Intune write: revoked while the retire was at Graph, it removes nothing.
        var device = Laptop();
        var page = PageConfirmingRetire(device, alsoRemoveTheEntraObject: true);
        _h.Graph.OnRequest = sent =>
        {
            if (sent == Retire)
                _h.RevokeTheCircuit();
        };

        await Call(page, "ExecuteActionAsync", device, IntuneDeviceAction.Retire);

        Assert.Equal([Retire], _h.Graph.Requests);

        var rows = _h.AuditRows();
        Assert.Equal("Success", Text(rows.Single(r => Text(r, "action") == "IntuneDevices_Retire"), "result"));
        var entra = rows.Single(r => Text(r, "action") == "IntuneDevices_EntraDelete");
        Assert.Equal("Failed", Text(entra, "result"));
        Assert.Equal(EntraGrantRefused, Text(entra, "error"));
        // The removal's own first ask of its own permission: a refusal, and not one found at a re-check.
        AssertRefusalRow(entra, "Authorization", foundAtRecheck: false);
        Assert.Equal(EntraGrantRefused, EntraShown(page));
    }

    // The Entra half's service ask: the grant goes while the service is getting the token for the DELETE, after the
    // page's own ask of it has passed. The object stays, and the retire that was sent keeps its own verdict.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TheEntraGrantWithdrawnWhileTheServiceGotItsToken_RemovesNoEntraObject_AndSaysSo(bool byRevokingTheCircuit)
    {
        var device = Laptop();
        var page = PageConfirmingRetire(device, alsoRemoveTheEntraObject: true);
        _h.Graph.OnTokenRequest = () =>
        {
            if (_h.Graph.Requests.Contains(Retire))
                _h.Withdraw(byRevokingTheCircuit);
        };

        await Call(page, "ExecuteActionAsync", device, IntuneDeviceAction.Retire);

        Assert.Equal([Retire], _h.Graph.Requests);
        Assert.Equal(2, _h.Graph.TokenRequests);

        var rows = _h.AuditRows();
        Assert.Equal("Success", Text(rows.Single(r => Text(r, "action") == "IntuneDevices_Retire"), "result"));
        var entra = rows.Single(r => Text(r, "action") == "IntuneDevices_EntraDelete");
        Assert.Equal("Failed", Text(entra, "result"));
        Assert.Equal(EntraGrantRefused, Text(entra, "error"));
        AssertRefusalRow(entra, "Authorization", foundAtRecheck: true);
        Assert.Equal(EntraGrantRefused, EntraShown(page));

        // The retire's notice goes; the refused removal's own is sent to nobody, as every permission refusal here is.
        var (retireAnnounced, _) = Assert.Single(_h.AdminNotices());
        Assert.True(retireAnnounced);
    }

    // An Entra grant that cannot be read removes nothing either, at the page's ask or the service's, and is said in
    // full beside the Intune action that did happen.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AnEntraGrantThatCannotBeRead_RemovesNoEntraObject_AndSaysSo(bool atTheServicesAsk)
    {
        var device = Laptop();
        var page = PageConfirmingRetire(device, alsoRemoveTheEntraObject: true);
        const string unreadable = "the section access store could not be read";
        if (atTheServicesAsk)
        {
            _h.Graph.OnTokenRequest = () =>
            {
                if (_h.Graph.Requests.Contains(Retire))
                    _h.PermissionUnreadable = unreadable;
            };
        }
        else
        {
            _h.Graph.OnRequest = sent =>
            {
                if (sent == Retire)
                    _h.PermissionUnreadable = unreadable;
            };
        }

        await Call(page, "ExecuteActionAsync", device, IntuneDeviceAction.Retire);

        Assert.Equal([Retire], _h.Graph.Requests);
        const string said = "Authorization could not be re-checked. The Entra ID device object was not removed; "
            + "the Intune action above was unaffected.";
        var entra = _h.AuditRows().Single(r => Text(r, "action") == "IntuneDevices_EntraDelete");
        Assert.Equal("Failed", Text(entra, "result"));
        Assert.Equal(said, Text(entra, "error"));
        AssertRefusalRow(entra, "Authorization", foundAtRecheck: atTheServicesAsk);
        Assert.Equal(said, EntraShown(page));

        // A check that could not be made is announced to nobody; the accepted retire's notice still goes.
        var (retireAnnounced, _) = Assert.Single(_h.AdminNotices());
        Assert.True(retireAnnounced);
    }

    // The order is the rule for the second write as for the first: its token in hand, its own grant asked, then
    // only the DELETE.
    [Fact]
    public async Task TheEntraGrantHeld_IsAskedLastWithTheTokenInHand_AndTheEntraObjectIsRemoved()
    {
        var device = Laptop();
        var page = PageConfirmingRetire(device, alsoRemoveTheEntraObject: true);

        await Call(page, "ExecuteActionAsync", device, IntuneDeviceAction.Retire);

        const string entraAsk = "ask IntuneDevicesEntraDelete";
        Assert.Equal(
            [Retire, entraAsk, StandInGraph.TokenRequest, entraAsk, RemoveTheEntraObject],
            _h.Sequence.SkipWhile(step => step != Retire));
        var entra = _h.AuditRows().Single(r => Text(r, "action") == "IntuneDevices_EntraDelete");
        Assert.Equal("Success", Text(entra, "result"));
    }

    // The retire was sent and its answer was lost: whether the device is queued is not known. Filed Undetermined with
    // the grant that held at the last ask, said as could not be confirmed, and the Entra ID removal selected beside it
    // is not sent - which the screen and the row both say.
    [Fact]
    public async Task ARetireSentWhoseAnswerWasLost_IsUndetermined_CarriesTheGrant_AndSaysTheEntraRemovalWasNotSent()
    {
        var device = Laptop();
        _h.UserIsProtected = true;
        _h.SetServicers(Module, ServicerGroup);
        var page = PageConfirmingRetire(device, alsoRemoveTheEntraObject: true);
        _h.Graph.Faults[Retire] = new HttpRequestException("The connection was reset.");

        await Call(page, "ExecuteActionAsync", device, IntuneDeviceAction.Retire);

        Assert.Equal([Retire], _h.Graph.Requests);
        var row = Assert.Single(_h.AuditRows());
        Assert.Equal("IntuneDevices_Retire", Text(row, "action"));
        Assert.Equal("Undetermined", Text(row, "result"));
        Assert.Equal(ServicedBy(ServicerGroup), Text(row, "protectedPrincipalServiced"));
        Assert.Equal(Page.EntraRemovalNotSent, Text(row, "entraRemoval"));
        var (success, message) = Shown(page);
        Assert.False(success);
        Assert.Contains("could not be confirmed", message, StringComparison.Ordinal);
        Assert.Equal(Page.EntraRemovalNotSent, EntraShown(page));

        // The administrators' mail says what the row says: not confirmed, never failed.
        var (subject, body) = Assert.Single(_h.AdminMails());
        Assert.Contains(" - NOT CONFIRMED - ", subject, StringComparison.Ordinal);
        Assert.Contains(StatusRow("NOT CONFIRMED"), body, StringComparison.Ordinal);
    }

    // The retire was accepted and the Entra ID removal beside it was sent and its answer lost: each mail says what its
    // own row says - the retire a success, the removal not confirmed.
    [Fact]
    public async Task AnEntraRemovalWhoseAnswerWasLost_IsMailedAsNotConfirmed_BesideTheRetiresSuccess()
    {
        var device = Laptop();
        var page = PageConfirmingRetire(device, alsoRemoveTheEntraObject: true);
        _h.Graph.Faults[RemoveTheEntraObject] = new HttpRequestException("The connection was reset.");

        await Call(page, "ExecuteActionAsync", device, IntuneDeviceAction.Retire);

        var rows = _h.AuditRows();
        Assert.Equal("Success", Text(rows.Single(r => Text(r, "action") == "IntuneDevices_Retire"), "result"));
        Assert.Equal("Undetermined", Text(rows.Single(r => Text(r, "action") == "IntuneDevices_EntraDelete"), "result"));
        var mails = _h.AdminMails();
        Assert.Equal(2, mails.Count);
        Assert.Contains(" - SUCCESS - ", mails[0].Subject, StringComparison.Ordinal);
        Assert.Contains(StatusRow("SUCCESS"), mails[0].Body, StringComparison.Ordinal);
        Assert.Contains("IntuneDevices_EntraDelete - NOT CONFIRMED - ", mails[1].Subject, StringComparison.Ordinal);
        Assert.Contains(StatusRow("NOT CONFIRMED"), mails[1].Body, StringComparison.Ordinal);
    }

    // A refusal whose body is of a shape Graph does not document is still Graph's refusal, and a request that could not
    // leave changed nothing: both are failures, never "could not be confirmed".
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ARefusalWithANullErrorBody_OrARetireThatNeverLeft_IsAFailure_NotUndetermined(bool refused)
    {
        var device = Laptop();
        var page = PageConfirmingRetire(device);
        if (refused)
            _h.Graph[Retire] = (HttpStatusCode.Forbidden, "{\"error\":null}");
        else
            _h.Graph.Faults[Retire] = new HttpRequestException(HttpRequestError.NameResolutionError, "No such host is known.");

        await Call(page, "ExecuteActionAsync", device, IntuneDeviceAction.Retire);

        Assert.Equal("Failed", Text(Assert.Single(_h.AuditRows()), "result"));
        var (success, message) = Shown(page);
        Assert.False(success);
        Assert.DoesNotContain("could not be confirmed", message, StringComparison.Ordinal);
    }

    // The same lost answer with "Email the user" ticked: Intune may have accepted the retire, so it is not an action that
    // changed nothing. No mail goes to the user, and the screen and the row say it was withheld for that reason.
    [Fact]
    public async Task ARetireWhoseAnswerWasLost_WithTheUserNotificationTicked_WithholdsTheMail_AndSaysWhy()
    {
        var device = Laptop();
        var page = PageConfirmingRetire(device);
        SetField(page, "notifyPrimaryUser", true);
        _h.Graph.Faults[Retire] = new HttpRequestException("The connection was reset.");

        await Call(page, "ExecuteActionAsync", device, IntuneDeviceAction.Retire);

        Assert.DoesNotContain(_h.Email.ReceivedCalls(),
            call => call.GetMethodInfo().Name == nameof(EmailService.SendDeviceActionUserNotificationAsync));
        var row = Assert.Single(_h.AuditRows());
        Assert.Equal("Undetermined", Text(row, "result"));
        Assert.Equal(Page.UserMailWithheldUnconfirmed, Text(row, "userNotification"));
        var outcomes = (System.Collections.IDictionary)typeof(Page).GetField("deviceOutcomes", PrivateInstance)!.GetValue(page)!;
        var outcome = outcomes[DeviceId]!;
        Assert.Equal(Page.UserMailWithheldUnconfirmed, (string?)outcome.GetType().GetProperty("NotificationNote")!.GetValue(outcome));
    }

    /// <summary>What the page shows for the Entra half of the device's action.</summary>
    private static string? EntraShown(Page page)
    {
        var outcomes = (System.Collections.IDictionary)typeof(Page).GetField("deviceOutcomes", PrivateInstance)!.GetValue(page)!;
        var outcome = outcomes[DeviceId]!;
        return (string?)outcome.GetType().GetProperty("EntraMessage")!.GetValue(outcome);
    }

    // The page opened under another account and the action refused at its first ask: the refusal row names the account
    // the ask read, not the page-load account; and one that read no usable account says Unknown.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ARefusalAtTheFirstAsk_IsRecordedUnderTheAccountTheAskRead(bool readNoAccount)
    {
        var device = Laptop();
        var page = PageConfirmingRetire(device);
        SetField(page, "currentUser", "CONTOSO\\opened-the-page");
        if (readNoAccount)
            _h.SignInWithoutAnAccountSid();
        else
            _h.Permitted = false;

        await Call(page, "ExecuteActionAsync", device, IntuneDeviceAction.Retire);

        Assert.Empty(_h.Graph.Requests);
        var row = Assert.Single(_h.AuditRows());
        Assert.Equal("IntuneDevices_Retire", Text(row, "action"));
        Assert.Equal(readNoAccount ? "Unknown" : "operator", Text(row, "user"));
        Assert.Equal(0, _h.AdminNotifications());
    }

    // ---- every row and mail of an action names the account its first ask read, with that account's address ----------

    // The page opened under one account and the retire with its Entra removal clicked under another, who is allowed: both
    // rows and both mails name the account that clicked.
    [Fact]
    public async Task AnAllowedAction_ClickedUnderAnotherAccount_IsRecordedAndMailedUnderTheAccountThatClicked()
    {
        var device = Laptop();
        var page = PageConfirmingRetire(device, alsoRemoveTheEntraObject: true);
        ClickActorCases.OpenedByAnotherAccount(_h, page);

        await Call(page, "ExecuteActionAsync", device, IntuneDeviceAction.Retire);

        Assert.Contains(Retire, _h.Graph.Requests);
        Assert.Contains(RemoveTheEntraObject, _h.Graph.Requests);
        Assert.Equal(2, _h.AdminNotifications());
        ClickActorCases.AssertEveryRecordNames(_h, ClickActorCases.Clicker, ClickActorCases.CircuitAddress);
    }

    // The retire is accepted under the account that clicked; the circuit then comes to hold another account, which holds
    // the Entra removal's own permission: the removal is held to the click's account, so it is refused as the account
    // changed and the Entra object stays. The screen, the rows and the mail say the two apart: the retire accepted and
    // mailed under the account that clicked, the removal refused, with its own row and no mail of its own.
    [Fact]
    public async Task AnotherAccountOnTheCircuitAfterTheIntuneWrite_RemovesNoEntraObject_AndSaysBothApart()
    {
        var device = Laptop();
        var page = PageConfirmingRetire(device, alsoRemoveTheEntraObject: true);
        ClickActorCases.OpenedByAnotherAccount(_h, page);
        _h.Graph.OnRequest = sent =>
        {
            if (sent == Retire)
                _h.SignInAs(ClickActorCases.Other, ClickActorCases.OtherSid);
        };

        await Call(page, "ExecuteActionAsync", device, IntuneDeviceAction.Retire);

        Assert.Equal([Retire], _h.Graph.Requests);
        const string said = AuthorizationRecheck.AccountChanged
            + " The Entra ID device object was not removed; the Intune action above was unaffected.";
        var rows = _h.AuditRows();
        Assert.Equal("Success", Text(rows.Single(r => Text(r, "action") == "IntuneDevices_Retire"), "result"));
        var entra = rows.Single(r => Text(r, "action") == "IntuneDevices_EntraDelete");
        Assert.Equal("Failed", Text(entra, "result"));
        Assert.Equal(said, Text(entra, "error"));
        AssertRefusalRow(entra, WriteRefusal.AccountChangedStep, foundAtRecheck: false);
        Assert.Equal(said, EntraShown(page));
        Assert.True(Shown(page).Success);
        Assert.Equal(1, _h.AdminNotifications());
        ClickActorCases.AssertEveryRecordNames(_h, ClickActorCases.Clicker, ClickActorCases.CircuitAddress);
    }

    // The action's completion log line names the account that clicked, never the account that opened the page.
    [Fact]
    public async Task TheCompletionLogLine_NamesTheAccountThatClicked()
    {
        var device = Laptop();
        var page = PageConfirmingRetire(device);
        var logger = Substitute.For<Microsoft.Extensions.Logging.ILogger<Page>>();
        SetProperty(page, "Logger", logger);
        ClickActorCases.OpenedByAnotherAccount(_h, page);

        await Call(page, "ExecuteActionAsync", device, IntuneDeviceAction.Retire);

        Assert.Contains(Retire, _h.Graph.Requests);
        var completion = logger.ReceivedCalls()
            .Where(call => call.GetMethodInfo().Name == "Log")
            .Select(call => call.GetArguments()[2]?.ToString() ?? "")
            .Single(line => line.Contains(" ran IntuneDevices_Retire against ", StringComparison.Ordinal));
        Assert.StartsWith($"User {ClickActorCases.Clicker} ran", completion, StringComparison.Ordinal);
    }

    // With no circuit address, each account with an address of its own: the rows, allowed or refused, carry the address
    // of the account that clicked; with no account read, Unknown, never the page-opener's.
    [Theory]
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(false, true)]
    public async Task AnActionWithNoCircuitAddress_CarriesTheAddressOfTheAccountItNames(bool allowed, bool readNoAccount)
    {
        var device = Laptop();
        var page = PageConfirmingRetire(device);
        ClickActorCases.OpenedByAnotherAccount(_h, page, noCircuitAddress: true);
        if (readNoAccount)
            _h.SignInWithoutAnAccountSid();
        _h.Permitted = allowed;

        await Call(page, "ExecuteActionAsync", device, IntuneDeviceAction.Retire);

        Assert.Equal(allowed, _h.Graph.Requests.Contains(Retire));
        ClickActorCases.AssertEveryRecordNames(_h, readNoAccount ? null : ClickActorCases.Clicker,
            readNoAccount ? "Unknown" : ClickActorCases.ClickerAddress);
    }

    // A later ask of the same click refuses after the circuit came to hold yet another account: the refusal is recorded
    // under the account that clicked, with its address.
    [Fact]
    public async Task ARefusalAtALaterAsk_AfterTheAccountChangedAgain_IsRecordedUnderTheAccountThatClicked()
    {
        var device = Laptop();
        var page = PageConfirmingRetire(device);
        ClickActorCases.OpenedByAnotherAccount(_h, page, noCircuitAddress: true);
        _h.DuringTheProtectionCheck = () => _h.SignInAs(ClickActorCases.Other, ClickActorCases.OtherSid);

        await Call(page, "ExecuteActionAsync", device, IntuneDeviceAction.Retire);

        Assert.DoesNotContain(Retire, _h.Graph.Requests);
        AssertRefusalRow(Assert.Single(_h.AuditRows()), "AccountChanged", foundAtRecheck: true);
        ClickActorCases.AssertEveryRecordNames(_h, ClickActorCases.Clicker, ClickActorCases.ClickerAddress);
    }

    // A signed-in account whose name throws when read: the action completes as it would have, nothing escapes the
    // handler, and its rows and mail name no account rather than the page-opener.
    [Fact]
    public async Task AnAccountWhoseNameThrows_ActsAsItWouldHave_AndNamesNoAccount()
    {
        var device = Laptop();
        var page = PageConfirmingRetire(device);
        ClickActorCases.OpenedByAnotherAccount(_h, page);
        _h.SignInWithANameThatThrows(ClickActorCases.ClickerSid);

        await Call(page, "ExecuteActionAsync", device, IntuneDeviceAction.Retire);

        Assert.Contains(Retire, _h.Graph.Requests);
        ClickActorCases.AssertEveryRecordNames(_h, null, ClickActorCases.CircuitAddress);
    }

    // Withdrawn either way: the grant taken away, or the circuit revoked - which only an ask that reads the operator
    // afresh can see.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task GrantWithdrawnWhileTheProtectionCheckRan_SendsNothing_AndRecordsTheRefusal(bool byRevokingTheCircuit)
    {
        var device = Laptop();
        var page = PageConfirmingRetire(device);
        _h.DuringTheProtectionCheck = () => _h.Withdraw(byRevokingTheCircuit);

        await Call(page, "ExecuteActionAsync", device, IntuneDeviceAction.Retire);

        Assert.Empty(_h.Graph.Requests);
        Assert.Equal([Policy, ProtectionCheck, Policy], _h.Asked);

        var row = Assert.Single(_h.AuditRows());
        Assert.Equal("IntuneDevices_Retire", Text(row, "action"));
        Assert.Equal("IntuneDevices", Text(row, "category"));
        Assert.Equal("Failed", Text(row, "result"));
        Assert.Equal($"LAPTOP-FIN-0042 ({DeviceId})", Text(row, "target"));
        Assert.Equal(Ticket, Text(row, "ticket"));
        Assert.Equal("Authorization denied - IntuneDevicesPrivileged", Text(row, "error"));
        AssertRefusalRow(row, "Authorization", foundAtRecheck: true);

        var (success, message) = Shown(page);
        Assert.False(success);
        Assert.Equal("Authorization denied. Retire requires the Intune Devices Privileged permission.", message);
        Assert.Equal(0, _h.AdminNotifications());
    }

    // The service's own ask: the grant goes while the service is getting its Graph token, after both of the page's
    // asks have passed. Nothing is sent, and the refusal is the one an operator without the grant gets.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task GrantWithdrawnWhileTheServiceGotItsToken_SendsNothing_AndRecordsTheRefusal(bool byRevokingTheCircuit)
    {
        var device = Laptop();
        var page = PageConfirmingRetire(device);
        _h.Graph.OnTokenRequest = () => _h.Withdraw(byRevokingTheCircuit);

        await Call(page, "ExecuteActionAsync", device, IntuneDeviceAction.Retire);

        Assert.Empty(_h.Graph.Requests);
        Assert.Equal(1, _h.Graph.TokenRequests);
        Assert.Equal([Policy, ProtectionCheck, Policy, Policy], _h.Asked);

        var row = Assert.Single(_h.AuditRows());
        Assert.Equal("IntuneDevices_Retire", Text(row, "action"));
        Assert.Equal("Failed", Text(row, "result"));
        Assert.Equal($"LAPTOP-FIN-0042 ({DeviceId})", Text(row, "target"));
        Assert.Equal(Ticket, Text(row, "ticket"));
        Assert.Equal("Authorization denied - IntuneDevicesPrivileged", Text(row, "error"));
        AssertRefusalRow(row, "Authorization", foundAtRecheck: true);

        var (success, message) = Shown(page);
        Assert.False(success);
        Assert.Equal("Authorization denied. Retire requires the Intune Devices Privileged permission.", message);
        Assert.Equal(0, _h.AdminNotifications());
    }

    // The circuit is marked revoked before its principal is replaced. In that window the operator it holds is still
    // the one who signed in and would pass the policy; the mark alone refuses, before any policy is asked.
    [Fact]
    public async Task TheCircuitMarkedRevokedWhileTheServiceGotItsToken_SendsNothing_ThoughItsOperatorWouldStillPass()
    {
        var device = Laptop();
        var page = PageConfirmingRetire(device);
        _h.Graph.OnTokenRequest = _h.MarkTheCircuitRevoked;

        await Call(page, "ExecuteActionAsync", device, IntuneDeviceAction.Retire);

        Assert.Empty(_h.Graph.Requests);
        Assert.True(_h.CurrentOperator.Identity?.IsAuthenticated);
        Assert.True(_h.Permitted);
        Assert.Equal([Policy, ProtectionCheck, Policy], _h.Asked);

        var row = Assert.Single(_h.AuditRows());
        Assert.Equal("Failed", Text(row, "result"));
        Assert.Equal("Authorization denied - IntuneDevicesPrivileged", Text(row, "error"));
        AssertRefusalRow(row, "Authorization", foundAtRecheck: true);
        var (success, message) = Shown(page);
        Assert.False(success);
        Assert.Equal("Authorization denied. Retire requires the Intune Devices Privileged permission.", message);
        Assert.Equal(0, _h.AdminNotifications());
    }

    // A sign-in with five minutes or less to run is renewed by the Graph client before every request it makes of its
    // own accord. Each write takes its token before its ask and is sent with that one, so even then nothing is fetched
    // between an ask and its request - the retire's, or the Entra ID removal's.
    [Fact]
    public async Task WithASignInRenewedEveryTime_NothingIsFetchedBetweenAnAskAndItsRequest()
    {
        var device = Laptop();
        var page = PageConfirmingRetire(device, alsoRemoveTheEntraObject: true);
        _h.Graph.TokenLifetimeSeconds = 60;

        await Call(page, "ExecuteActionAsync", device, IntuneDeviceAction.Retire);

        const string ask = $"ask {Policy}";
        const string entraAsk = "ask IntuneDevicesEntraDelete";
        Assert.Equal(
            [
                ask, ProtectionCheck, ask, StandInGraph.TokenRequest, ask, Retire,
                entraAsk, StandInGraph.TokenRequest, entraAsk, RemoveTheEntraObject,
            ],
            _h.Sequence);
    }

    // The order is the rule: the token is in hand before the last ask, and only the request follows it.
    [Fact]
    public async Task GrantHeldThroughout_IsAskedLastWithTheTokenInHand_AndTheRetireIsSent()
    {
        var device = Laptop();
        var page = PageConfirmingRetire(device);

        await Call(page, "ExecuteActionAsync", device, IntuneDeviceAction.Retire);

        Assert.Equal(
            [$"ask {Policy}", ProtectionCheck, $"ask {Policy}", StandInGraph.TokenRequest, $"ask {Policy}", Retire],
            _h.Sequence);

        var row = Assert.Single(_h.AuditRows());
        Assert.Equal("IntuneDevices_Retire", Text(row, "action"));
        Assert.Equal("Success", Text(row, "result"));
        Assert.True(Shown(page).Success, Shown(page).Message);
        Assert.Equal(1, _h.AdminNotifications());
    }

    // A grant that cannot be read is a refusal like any other - nothing was sent - and not a failed action: one row
    // in the shared piece's words, and no mail. Whichever ask it is: the page's two, or the service's.
    [Theory]
    [InlineData("first")]
    [InlineData("second")]
    [InlineData("service")]
    public async Task AGrantThatCannotBeRead_IsRefused_SendsNothing_AndMailsNobody(string atWhichAsk)
    {
        var device = Laptop();
        var page = PageConfirmingRetire(device);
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

        await Call(page, "ExecuteActionAsync", device, IntuneDeviceAction.Retire);

        Assert.Empty(_h.Graph.Requests);
        var row = Assert.Single(_h.AuditRows());
        Assert.Equal("IntuneDevices_Retire", Text(row, "action"));
        Assert.Equal("Failed", Text(row, "result"));
        Assert.Equal(AuthorizationRecheck.UnreadableNothingWritten, Text(row, "error"));
        AssertRefusalRow(row, "Authorization", foundAtRecheck: atWhichAsk != "first");
        var (success, message) = Shown(page);
        Assert.False(success);
        Assert.Equal(AuthorizationRecheck.UnreadableNothingWritten, message);
        Assert.Equal(0, _h.AdminNotifications());
    }

    // ---- a protected user's device, acted on only by an operator who may service that user -------------

    private const string Module = "IntuneDevices";
    private const string ProtectedRefused = "The primary user of this device is a protected principal. Retire is not permitted.";

    // The grant that let the action begin is the module's servicer entry in the section-access store, read at every
    // evaluation. An administrator who removes it while the service gets its token has withdrawn it: nothing is sent.
    // The operator, and every policy they hold, are unchanged - only an ask that decides the grant again refuses.
    [Fact]
    public async Task TheServicerEntryRemovedWhileTheServiceGotItsToken_SendsNothing_AndRecordsTheProtectedRefusal()
    {
        var device = Laptop();
        _h.UserIsProtected = true;
        _h.SetServicers(Module, ServicerGroup);
        var page = PageConfirmingRetire(device);
        _h.Graph.OnTokenRequest = () => _h.SetServicers(Module);

        await Call(page, "ExecuteActionAsync", device, IntuneDeviceAction.Retire);

        Assert.Empty(_h.Graph.Requests);
        AssertTheProtectedRefusal(page, foundAtRecheck: true);
    }

    // The same refusal found when the action begins - nobody may service the primary user: the same row, the same
    // sentence and the same notice, without the field that says it was found at the re-check.
    [Fact]
    public async Task ADeviceWhosePrimaryUserNobodyMayService_IsRefusedWhenTheActionBegins_RecordedAndAnnouncedTheSameWay()
    {
        var device = Laptop();
        _h.UserIsProtected = true;
        _h.SetServicers(Module);
        var page = PageConfirmingRetire(device);

        await Call(page, "ExecuteActionAsync", device, IntuneDeviceAction.Retire);

        Assert.Empty(_h.Graph.Requests);
        Assert.Equal([Policy, ProtectionCheck], _h.Asked);
        AssertTheProtectedRefusal(page, foundAtRecheck: false);
    }

    /// <summary>
    /// A protected primary user's refusal: one row saying what matched, that the protected-principal check refused and
    /// that nothing was attempted; the sentence the operator is shown; and one administrator notice, of a failure.
    /// </summary>
    private void AssertTheProtectedRefusal(Page page, bool foundAtRecheck)
    {
        var row = Assert.Single(_h.AuditRows());
        Assert.Equal("IntuneDevices_Retire", Text(row, "action"));
        Assert.Equal("Failed", Text(row, "result"));
        Assert.Equal($"Protected principal (directory-unresolved) - matched rules: {ProtectionRule}", Text(row, "error"));
        Assert.Null(Text(row, "protectedPrincipalServiced"));
        AssertRefusalRow(row, "ProtectedPrincipalCheck", foundAtRecheck);

        var (success, message) = Shown(page);
        Assert.False(success);
        Assert.Equal(ProtectedRefused, message);
        var (announcedSuccess, announced) = Assert.Single(_h.AdminNotices());
        Assert.False(announcedSuccess);
        Assert.Equal(message, announced);
    }

    [Fact]
    public async Task TheServicerEntryChangedWhileTheServiceGotItsToken_IsSent_AndTheRowNamesTheGrantThatHeldAtTheLastAsk()
    {
        var device = Laptop();
        _h.UserIsProtected = true;
        _h.SetServicers(Module, ServicerGroup);
        var page = PageConfirmingRetire(device);
        _h.Graph.OnTokenRequest = () => _h.SetServicers(Module, OtherServicerGroup);

        await Call(page, "ExecuteActionAsync", device, IntuneDeviceAction.Retire);

        Assert.Equal([Retire], _h.Graph.Requests);
        var row = Assert.Single(_h.AuditRows());
        Assert.Equal("Success", Text(row, "result"));
        Assert.Equal(ServicedBy(OtherServicerGroup), Text(row, "protectedPrincipalServiced"));
    }

    // The Entra ID removal is a second write of the same device: it needs the primary user's servicer grant as the
    // retire did, asked for itself. Removed once the retire has gone, the object stays and the retire keeps its verdict;
    // the refusal says both facts - the retire was accepted, the removal was refused before its request was sent - and
    // never that the retire was not permitted.
    [Fact]
    public async Task TheServicerEntryRemovedAfterTheIntuneWrite_RemovesNoEntraObject_AndSaysBothFacts()
    {
        var device = Laptop();
        _h.UserIsProtected = true;
        _h.SetServicers(Module, ServicerGroup);
        var page = PageConfirmingRetire(device, alsoRemoveTheEntraObject: true);
        _h.Graph.OnTokenRequest = () =>
        {
            // The second token is the Entra half's, fetched after its own page ask has passed.
            if (_h.Graph.Requests.Contains(Retire))
                _h.SetServicers(Module);
        };

        await Call(page, "ExecuteActionAsync", device, IntuneDeviceAction.Retire);

        Assert.Equal([Retire], _h.Graph.Requests);
        var rows = _h.AuditRows();
        var retire = rows.Single(r => Text(r, "action") == "IntuneDevices_Retire");
        Assert.Equal("Success", Text(retire, "result"));
        Assert.Equal(ServicedBy(ServicerGroup), Text(retire, "protectedPrincipalServiced"));
        var entra = rows.Single(r => Text(r, "action") == "IntuneDevices_EntraDelete");
        Assert.Equal("Failed", Text(entra, "result"));
        Assert.Equal(
            "Entra ID device removal refused before its request was sent; the retire was accepted by Intune - "
            + $"Protected principal (directory-unresolved) - matched rules: {ProtectionRule}",
            Text(entra, "error"));
        Assert.Null(Text(entra, "protectedPrincipalServiced"));
        AssertRefusalRow(entra, "ProtectedPrincipalCheck", foundAtRecheck: true);

        const string shown = "Retire was accepted by Intune. The Entra ID device object was not removed: its removal was "
            + "refused before its request was sent, because the device's primary user is a protected principal.";
        Assert.Equal(shown, EntraShown(page));
        Assert.DoesNotContain("not permitted", EntraShown(page), StringComparison.Ordinal);
        Assert.True(Shown(page).Success);

        // A protected primary user's refusal is announced, as it is wherever it is found, beside the retire's notice.
        Assert.Equal([true, false], _h.AdminNotices().Select(n => n.Success));
    }

    [Fact]
    public void TheEntraRemovalsOwnNotice_IsSentForAnythingButARefusalThatIsNotOfItsTarget()
    {
        Assert.False(Page.EntraRemovalAnnounced(null));
        Assert.True(Page.EntraRemovalAnnounced(new IntuneDeviceActionResult(true, "removed", null)));
        Assert.True(Page.EntraRemovalAnnounced(new IntuneDeviceActionResult(false, "unknown", null, OutcomeUnknown: true)));
        Assert.True(Page.EntraRemovalAnnounced(new IntuneDeviceActionResult(false, "protected", null,
            RecheckRefusal: new WriteRefusal("protected", WriteRefusal.ProtectedPrincipalStep))));
        Assert.False(Page.EntraRemovalAnnounced(new IntuneDeviceActionResult(false, "denied", null,
            RecheckRefusal: new WriteRefusal("denied", WriteRefusal.AuthorizationStep))));
    }

    /// <summary>The verdict the page shows for the device.</summary>
    private static (bool Success, string Message) Shown(Page page)
    {
        var outcomes = (System.Collections.IDictionary)typeof(Page).GetField("deviceOutcomes", PrivateInstance)!.GetValue(page)!;
        var outcome = outcomes[DeviceId]!;
        return ((bool)outcome.GetType().GetProperty("Success")!.GetValue(outcome)!,
            (string)outcome.GetType().GetProperty("Message")!.GetValue(outcome)!);
    }

    /// <summary>The page with its confirm bar open for a retire of the device, as BeginAction leaves it, and a ticket typed.</summary>
    private Page PageConfirmingRetire(IntuneDevice device, bool alsoRemoveTheEntraObject = false)
    {
        _h.Graph[Retire] = (HttpStatusCode.NoContent, "");
        _h.Graph[RemoveTheEntraObject] = (HttpStatusCode.NoContent, "");

        var page = new Page();
        _h.Inject(page);
        SetProperty(page, "IntuneDeviceService", new IntuneDeviceService(() => Task.FromResult<GraphTokenClient?>(_h.GraphClient())));
        typeof(Page).GetMethod("BeginAction", PrivateInstance)!.Invoke(page, [device, IntuneDeviceAction.Retire]);
        SetField(page, "actionTicket", Ticket);
        SetField(page, "alsoRemoveEntra", alsoRemoveTheEntraObject);
        return page;
    }
}
