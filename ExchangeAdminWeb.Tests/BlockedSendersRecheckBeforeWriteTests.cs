using System.Reflection;
using System.Security.Claims;
using System.Text.Json;
using ExchangeAdminWeb.Models;
using ExchangeAdminWeb.Modules;
using ExchangeAdminWeb.Services;
using ExchangeAdminWeb.Services.Progress;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.AspNetCore.Components.Rendering;
using Microsoft.AspNetCore.Components.RenderTree;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Page = ExchangeAdminWeb.Components.Pages.BlockedSenders;

namespace ExchangeAdminWeb.Tests;

#pragma warning disable BL0006 // the minimal handler renderer below, the EventLogUndoRefusalTests pattern

/// <summary>
/// The unblock permission is asked again after the protected-principal gate, and by the service itself with its
/// pooled connection held, as the last thing awaited before the command - and again when the pool retries on a fresh
/// connection. An operator whose permission is withdrawn while the gate runs, or while the service waits for its
/// connection, sends no unblock and is refused as an operator without the permission is.
/// </summary>
/// <remarks>
/// The compiled page's ConfirmUnblock, driven by reflection with its services set. The gate is the real
/// <see cref="BlockedSenderProtectionGate"/> over a scripted protected-principal service that protects nobody and
/// says when it was asked; the unblock runs on the real service and pool over the stub cmdlets
/// (<see cref="MigrationStubExchange"/>). No Exchange, no directory.
/// </remarks>
public sealed class BlockedSendersRecheckBeforeWriteTests : IDisposable
{
    private const BindingFlags PrivateInstance = BindingFlags.Instance | BindingFlags.NonPublic;
    private const string Sender = "spam@fabrikam.test";
    private const string Ticket = "INC0001";

    private readonly MigrationStubExchange _exchange = new();
    private readonly HandlerRenderer _renderer = new();
    private readonly EmailService _email = Substitute.For<EmailService>(new ConfigurationBuilder().Build(), NullLogger<EmailService>.Instance);
    private readonly string _directory = Path.Combine(Path.GetTempPath(), "eaw-recheck-" + Guid.NewGuid().ToString("N"));

    private const string UnblockPolicy = "BlockedSendersUnblock";

    private const string PrecheckFailure = "You must call Connect-ExchangeOnline before calling any other cmdlet.";

    /// <summary>What the handler asked, in the order it asked: the policy of each permission check, "protection", and "connect".</summary>
    private readonly List<string> _asked = [];
    private bool _mayUnblock = true;

    private const string ServicerSid = "S-1-5-21-1000-2000-3000-2222";
    private const string OtherServicerSid = "S-1-5-21-1000-2000-3000-3333";

    /// <summary>
    /// The operator the circuit holds now: the signed-in operator, a member of both servicer groups, until the circuit
    /// is revoked.
    /// </summary>
    private ClaimsPrincipal _operator = new(new ClaimsIdentity(
        [new Claim(ClaimTypes.Name, "CONTOSO\\operator"), new Claim(ClaimTypes.PrimarySid, RecheckBeforeWriteHarness.OperatorSid),
            new Claim(ClaimTypes.Role, ServicerSid), new Claim(ClaimTypes.Role, OtherServicerSid)],
        "Negotiate"));

    /// <summary>Whether the protection rules protect the sender.</summary>
    private bool _senderIsProtected;

    /// <summary>The circuit's revocation mark, as the page is handed it.</summary>
    private readonly ExchangeAdminWeb.Authorization.CircuitRevocation _revocation = new();

    /// <summary>
    /// Sets the module's servicer entry in the section-access store, as an administrator editing it does: the groups
    /// that may service a protected sender from now on, none when none is given.
    /// </summary>
    private void SetServicers(params string[] groups) =>
        new ExchangeAdminWeb.Services.Storage.SectionAccessRepository(TestConfigStore.Create(_directory)).SaveAll(
            new Dictionary<string, string[]>
            {
                ["BlockedSenders"] = ["S-1-5-21-1000-2000-3000-1111"],
                [ProtectedPrincipalServicerService.SectionKeyFor("BlockedSenders")] = groups,
            });

    public BlockedSendersRecheckBeforeWriteTests() => Directory.CreateDirectory(_directory);

    public void Dispose()
    {
        _renderer.Dispose();
        _exchange.Dispose();
        try { Directory.Delete(_directory, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    /// <summary>
    /// The operator stops being allowed, one of the two ways it happens: the permission is taken away, or the circuit is
    /// revoked - its authentication state replaced with an anonymous principal, the permission itself untouched - which
    /// only an ask that reads the operator afresh can see.
    /// </summary>
    private void Withdraw(bool byRevokingTheCircuit)
    {
        if (byRevokingTheCircuit)
            _operator = new ClaimsPrincipal(new ClaimsIdentity());
        else
            _mayUnblock = false;
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PermissionWithdrawnWhileTheProtectionGateRan_SendsNoUnblock_AndRecordsTheRefusal(bool byRevokingTheCircuit)
    {
        using var progress = new ActivityProgressService();
        var page = UnblockPage(progress, duringTheProtectionCheck: () => Withdraw(byRevokingTheCircuit));

        await ConfirmUnblock(page);

        Assert.False(UnblockWasSent(), "an operator whose permission was withdrawn during the protection check unblocked the sender");
        Assert.Equal([UnblockPolicy, "protection", UnblockPolicy], _asked);
        AssertThePermissionRefusal(page, progress);
    }

    // The service's own ask. The page's two asks have passed; the permission goes while the service waits for its
    // Exchange Online connection, which is opened here as the service borrows it.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PermissionWithdrawnWhileTheServiceWaitedForItsConnection_SendsNoUnblock_AndRecordsTheRefusal(bool byRevokingTheCircuit)
    {
        using var progress = new ActivityProgressService();
        var page = UnblockPage(progress, whileConnecting: _ => Withdraw(byRevokingTheCircuit));

        await ConfirmUnblock(page);

        Assert.False(UnblockWasSent(), "an operator whose permission was withdrawn while the connection was opened unblocked the sender");
        Assert.Equal([UnblockPolicy, "protection", UnblockPolicy, "connect", UnblockPolicy], _asked);
        AssertThePermissionRefusal(page, progress);
    }

    // The circuit is marked revoked before its principal is replaced. In that window the operator it holds is still
    // the one who signed in and would pass the policy; the mark alone refuses, before any policy is asked.
    [Fact]
    public async Task TheCircuitMarkedRevokedWhileTheServiceWaitedForItsConnection_SendsNoUnblock_ThoughItsOperatorWouldStillPass()
    {
        using var progress = new ActivityProgressService();
        var page = UnblockPage(progress, whileConnecting: _ =>
            _revocation.TryRevoke(ExchangeAdminWeb.Authorization.CircuitRevocationReason.MembershipChanged));

        await ConfirmUnblock(page);

        Assert.False(UnblockWasSent(), "an unblock was sent on a circuit marked revoked");
        Assert.True(_operator.Identity?.IsAuthenticated);
        Assert.True(_mayUnblock);
        Assert.Equal([UnblockPolicy, "protection", UnblockPolicy, "connect"], _asked);
        AssertThePermissionRefusal(page, progress);
    }

    // The pool finds the connection it lent dead before the command ran, discards it and runs the call once more on a
    // fresh one. The permission is asked again there: gone meanwhile, the second attempt sends nothing.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PermissionWithdrawnBeforeThePoolsRetry_IsAskedAgainOnTheFreshConnection_AndSendsNoSecondUnblock(bool byRevokingTheCircuit)
    {
        using var progress = new ActivityProgressService();
        _exchange.Failures["Remove-BlockedSenderAddress"] = PrecheckFailure;
        var page = UnblockPage(progress, whileConnecting: connect =>
        {
            if (connect != 2)
                return;

            // The retry's connection: it would answer, and the operator may no longer ask.
            _exchange.Failures.Remove("Remove-BlockedSenderAddress");
            Withdraw(byRevokingTheCircuit);
        });

        await ConfirmUnblock(page);

        // One command, the first attempt's, which the dead session refused before it ran.
        Assert.Equal(1, UnblocksSent());
        Assert.Equal([UnblockPolicy, "protection", UnblockPolicy, "connect", UnblockPolicy, "connect", UnblockPolicy], _asked);
        AssertThePermissionRefusal(page, progress);
    }

    [Fact]
    public async Task PermissionHeldThroughThePoolsRetry_IsAskedAgainOnTheFreshConnection_AndTheUnblockIsSent()
    {
        using var progress = new ActivityProgressService();
        _exchange.Failures["Remove-BlockedSenderAddress"] = PrecheckFailure;
        var page = UnblockPage(progress, whileConnecting: connect =>
        {
            if (connect == 2)
                _exchange.Failures.Remove("Remove-BlockedSenderAddress");
        });

        await ConfirmUnblock(page);

        Assert.Equal(2, UnblocksSent());
        Assert.Equal([UnblockPolicy, "protection", UnblockPolicy, "connect", UnblockPolicy, "connect", UnblockPolicy], _asked);
        var row = Assert.Single(_exchange.AuditEvents(), r => Text(r, "category") == "BlockedSenders" && Text(r, "action") != "ListBlockedSenders");
        Assert.Equal("UnblockSender", Text(row, "action"));
        Assert.Equal("Success", Text(row, "result"));
    }

    // The order is the rule: the connection is held before the last ask, and only the command follows it.
    [Fact]
    public async Task PermissionHeldThroughout_IsAskedLastWithTheConnectionHeld_AndTheUnblockIsSent()
    {
        using var progress = new ActivityProgressService();
        var page = UnblockPage(progress);

        await ConfirmUnblock(page);

        Assert.Equal([UnblockPolicy, "protection", UnblockPolicy, "connect", UnblockPolicy], _asked);
        Assert.True(UnblockWasSent(), "an operator who kept the permission did not unblock the sender");

        var row = Assert.Single(_exchange.AuditEvents(), r => Text(r, "category") == "BlockedSenders" && Text(r, "action") != "ListBlockedSenders");
        Assert.Equal("UnblockSender", Text(row, "action"));
        Assert.Equal("Success", Text(row, "result"));
        Assert.Equal(Sender, Text(row, "target"));
    }

    // The unblock's trace operation ends once its write, audit row and mail are done. The list refresh that follows a
    // successful unblock runs after it, so no trace record the refresh writes - the pool's steps as it borrows a
    // connection for the list read - carries the unblock's operation id, and the unblock's own records still end with
    // its completion.
    [Fact]
    public async Task TheListRefreshAfterASuccessfulUnblock_IsNotTracedUnderTheUnblocksOperation()
    {
        using var progress = new ActivityProgressService();
        var page = UnblockPage(progress);

        await ConfirmUnblock(page);

        Assert.True(UnblockWasSent(), "an operator who kept the permission did not unblock the sender");
        var unblock = Assert.Single(_exchange.AuditEvents(), r => Text(r, "action") == "UnblockSender");
        Assert.Equal("Success", Text(unblock, "result"));
        var unblockId = Text(unblock, "operationId");
        Assert.False(string.IsNullOrEmpty(unblockId));

        // The refresh ran: the stand-in Exchange has no list command, so the read it made is shown as failed.
        Assert.StartsWith("Could not load blocked senders",
            (string?)typeof(Page).GetField("loadError", PrivateInstance)!.GetValue(page) ?? "");

        var traced = _exchange.TraceEvents().Where(e => Text(e, "operationId") == unblockId).ToList();
        Assert.Contains(traced, e => Text(e, "stage") == "BackendWrite" && Text(e, "command") == "Remove-BlockedSenderAddress");
        // The unblock's own records, in order: its write's pool borrow, its completion, and the audit row it writes after
        // it. A second borrow - the refresh's - would follow here.
        Assert.Equal(
            ["Start", "Reauthorized", "BackendWrite", "ExoPoolSlotRequested", "ExoPoolSlotAcquired", "ExoConnectionReturned", "Complete", "AuditWritten"],
            traced.Select(e => Text(e, "stage")));
        Assert.Equal("Success", Text(Assert.Single(traced, e => Text(e, "eventType") == "operation.complete"), "result"));
    }

    [Fact]
    public async Task APermissionThatCannotBeReadBeforeTheWrite_SendsNoUnblock_AndRecordsTheRefusal()
    {
        using var progress = new ActivityProgressService();
        var page = UnblockPage(progress, askThatThrows: 2);

        await ConfirmUnblock(page);

        // The page's asks are the shared ask too: one that cannot be made is a refusal in its words, not a failed preflight.
        Assert.False(UnblockWasSent(), "an unblock was sent although the permission could not be read before the write");
        AssertThePermissionRefusal(page, progress,
            shown: AuthorizationRecheck.UnreadableNothingWritten, recorded: AuthorizationRecheck.UnreadableNothingWritten);
    }

    // The page opened under another account and the unblock refused at its first ask: the refusal row names the account
    // the ask read, not the page-load account.
    [Fact]
    public async Task ARefusalAtTheFirstAsk_IsRecordedUnderTheAccountTheAskRead()
    {
        using var progress = new ActivityProgressService();
        var page = UnblockPage(progress);
        SetField(page, "currentUser", "CONTOSO\\opened-the-page");
        _mayUnblock = false;

        await ConfirmUnblock(page);

        Assert.False(UnblockWasSent(), "an operator refused at the first ask unblocked the sender");
        AssertThePermissionRefusal(page, progress, foundAtRecheck: false);
        var row = Assert.Single(_exchange.AuditEvents(), r => Text(r, "category") == "BlockedSenders");
        Assert.Equal("operator", Text(row, "user"));
    }

    // A first ask that could not establish the account it read names none: the row says Unknown, never the page-load account.
    [Fact]
    public async Task ARefusalAtTheFirstAsk_ThatReadNoAccount_IsRecordedUnderUnknown()
    {
        using var progress = new ActivityProgressService();
        var page = UnblockPage(progress);
        SetField(page, "currentUser", "CONTOSO\\opened-the-page");
        _operator = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.Name, "CONTOSO\\no-account-sid")], "Negotiate"));

        await ConfirmUnblock(page);

        Assert.False(UnblockWasSent(), "an operator with no account was let unblock the sender");
        var row = Assert.Single(_exchange.AuditEvents(), r => Text(r, "category") == "BlockedSenders");
        Assert.Equal("UnblockSender_Denied", Text(row, "action"));
        Assert.Equal("Unknown", Text(row, "user"));
    }

    // ---- every row and mail of a click names the account its first ask read, with that account's address -----------

    private const string ClickerSid = "S-1-5-21-1000-2000-3000-4004";

    /// <summary>The unblock's own row: not the list refresh that follows a success.</summary>
    private JsonElement UnblockRow() =>
        Assert.Single(_exchange.AuditEvents(), r => Text(r, "category") == "BlockedSenders" && Text(r, "action") != "ListBlockedSenders");

    /// <summary>The row of the list read: the refresh after a successful unblock, or the page's own load.</summary>
    private JsonElement ListRow() =>
        Assert.Single(_exchange.AuditEvents(), r => Text(r, "action") == "ListBlockedSenders");

    // The page opened under one account and the unblock clicked under another, who is allowed: the row and the mail of
    // the unblock, and the row of the list refresh the unblock causes, name the account that clicked.
    [Fact]
    public async Task AnAllowedUnblock_ClickedUnderAnotherAccount_IsRecordedAndMailedUnderTheAccountThatClicked()
    {
        using var progress = new ActivityProgressService();
        _exchange.Behaviour["BlockedSenderListAnswers"] = true;
        var page = UnblockPage(progress);
        SetField(page, "currentUser", "CONTOSO\\opened-the-page");
        _operator = RecheckBeforeWriteHarness.SignedIn("CONTOSO\\clicked", ClickerSid);

        await ConfirmUnblock(page);

        Assert.True(UnblockWasSent(), "an allowed unblock was not sent");
        var row = UnblockRow();
        Assert.Equal("Success", Text(row, "result"));
        Assert.Equal("clicked", Text(row, "user"));
        var list = ListRow();
        Assert.Equal("Success", Text(list, "result"));
        Assert.Equal("clicked", Text(list, "user"));
        var mail = Assert.Single(_email.ReceivedCalls(), c => c.GetMethodInfo().Name == nameof(EmailService.SendAdminNotificationAsync));
        Assert.Equal("CONTOSO\\clicked", mail.GetArguments()[0]);
    }

    // The list read the administrator asks for (Refresh, or the page's own load) is no click's write: its row keeps the
    // account and address the page knows.
    [Fact]
    public async Task AListReadTheAdministratorAsksFor_IsRecordedUnderThePagesOwnAccountAndAddress()
    {
        using var progress = new ActivityProgressService();
        _exchange.Behaviour["BlockedSenderListAnswers"] = true;
        var page = UnblockPage(progress);
        _clientInfo.IpAddress = "Unknown";
        SetField(page, "currentUser", "CONTOSO\\opened-the-page");
        SetField(page, "clientIpAddress", "10.0.0.7");
        _operator = RecheckBeforeWriteHarness.SignedIn("CONTOSO\\clicked", ClickerSid);

        await _renderer.Dispatcher.InvokeAsync(() =>
            (Task)typeof(Page).GetMethod("LoadBlockedSenders", PrivateInstance)!.Invoke(page, null)!);

        var list = ListRow();
        Assert.Equal("opened-the-page", Text(list, "user"));
        Assert.Equal("10.0.0.7", Text(list, "ip"));
    }

    // With no circuit address, each of the two accounts with an address of its own: the unblock's row and mail, allowed or
    // refused, carry the address of the account that clicked; with no account read, Unknown, never the page-opener's.
    [Theory]
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(false, true)]
    public async Task AClickWithNoCircuitAddress_CarriesTheAddressOfTheAccountItNames(bool allowed, bool readNoAccount)
    {
        using var progress = new ActivityProgressService();
        _exchange.Behaviour["BlockedSenderListAnswers"] = true;
        var page = UnblockPage(progress);
        _clientInfo.IpAddress = "Unknown";
        _clientInfo.StoreForUser("CONTOSO\\opened-the-page", "10.0.0.7", "agent");
        _clientInfo.StoreForUser("CONTOSO\\clicked", "10.0.0.8", "agent");
        SetField(page, "currentUser", "CONTOSO\\opened-the-page");
        SetField(page, "clientIpAddress", "10.0.0.7");
        _operator = readNoAccount
            ? new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.Name, "CONTOSO\\clicked")], "Negotiate"))
            : RecheckBeforeWriteHarness.SignedIn("CONTOSO\\clicked", ClickerSid);
        _mayUnblock = allowed;

        await ConfirmUnblock(page);

        Assert.Equal(allowed, UnblockWasSent());
        var expected = readNoAccount ? "Unknown" : "10.0.0.8";
        Assert.Equal(expected, Text(UnblockRow(), "ip"));
        if (allowed)
        {
            var mail = Assert.Single(_email.ReceivedCalls(), c => c.GetMethodInfo().Name == nameof(EmailService.SendAdminNotificationAsync));
            Assert.Equal(expected, mail.GetArguments()[1]);
            var list = ListRow();
            Assert.Equal(readNoAccount ? "Unknown" : "clicked", Text(list, "user"));
            Assert.Equal(expected, Text(list, "ip"));
        }
        else
        {
            Assert.DoesNotContain(_exchange.AuditEvents(), r => Text(r, "action") == "ListBlockedSenders");
        }
    }

    // A later ask of the same click refuses after the circuit came to hold yet another account: the refusal row names the
    // account that clicked, with its address.
    [Fact]
    public async Task ARefusalAtALaterAsk_AfterTheAccountChangedAgain_IsRecordedUnderTheAccountThatClicked()
    {
        using var progress = new ActivityProgressService();
        var page = UnblockPage(progress, duringTheProtectionCheck: () =>
        {
            _operator = RecheckBeforeWriteHarness.SignedIn("CONTOSO\\someone-else", "S-1-5-21-1000-2000-3000-5005");
            _mayUnblock = false;
        });
        _clientInfo.IpAddress = "Unknown";
        _clientInfo.StoreForUser("CONTOSO\\clicked", "10.0.0.8", "agent");
        _clientInfo.StoreForUser("CONTOSO\\someone-else", "10.0.0.9", "agent");
        SetField(page, "currentUser", "CONTOSO\\opened-the-page");
        _operator = RecheckBeforeWriteHarness.SignedIn("CONTOSO\\clicked", ClickerSid);

        await ConfirmUnblock(page);

        Assert.False(UnblockWasSent(), "an unblock was sent after the account changed");
        var row = UnblockRow();
        Assert.Equal("UnblockSender_Denied", Text(row, "action"));
        RecheckBeforeWriteHarness.AssertRefusalRow(row, "AccountChanged", foundAtRecheck: true);
        Assert.Equal("clicked", Text(row, "user"));
        Assert.Equal("10.0.0.8", Text(row, "ip"));
    }

    // A signed-in account whose name throws when read: the unblock completes as it would have, nothing escapes the
    // handler, and its row names no account rather than the page-opener.
    [Fact]
    public async Task AnAccountWhoseNameThrows_UnblocksAsItWouldHave_AndTheRowNamesNoAccount()
    {
        using var progress = new ActivityProgressService();
        var page = UnblockPage(progress);
        SetField(page, "currentUser", "CONTOSO\\opened-the-page");
        _operator = RecheckBeforeWriteHarness.SignedInWithANameThatThrows(ClickerSid);

        await ConfirmUnblock(page);

        Assert.True(UnblockWasSent(), "an allowed unblock was not sent");
        var row = UnblockRow();
        Assert.Equal("Success", Text(row, "result"));
        Assert.Equal("Unknown", Text(row, "user"));
        Assert.False((bool)typeof(Page).GetField("isLoading", PrivateInstance)!.GetValue(page)!);
    }

    // ---- a protected sender, unblocked only by an operator who may service it ------------------------------------

    // The grant that let the unblock begin is an entry in the section-access store, read at every evaluation. An
    // administrator who removes it while the unblock waits for its connection has withdrawn it: the unblock is not sent.
    [Fact]
    public async Task TheServicerEntryRemovedWhileTheServiceWaitedForItsConnection_SendsNoUnblock_AndRecordsTheProtectedRefusal()
    {
        using var progress = new ActivityProgressService();
        _senderIsProtected = true;
        SetServicers(ServicerSid);
        var page = UnblockPage(progress, whileConnecting: _ => SetServicers());

        await ConfirmUnblock(page);

        Assert.False(UnblockWasSent(), "a protected sender was unblocked after the operator's servicer grant was removed");
        AssertThePermissionRefusal(page, progress,
            shown: BlockedSenderProtectionGate.ProtectedMessage,
            recorded: "Protected principal - matched rules: User: spam@fabrikam.test",
            refusedAt: "ProtectedPrincipalCheck");
    }

    // The same refusal found by the protection gate when the unblock begins - nobody may service the sender: the same
    // row and the same sentence, without the field that says it was found at the re-check. This page announces no
    // refusal, wherever it is found.
    [Fact]
    public async Task AProtectedSenderNobodyMayService_IsRefusedWhenTheUnblockBegins_RecordedTheSameWay()
    {
        using var progress = new ActivityProgressService();
        _senderIsProtected = true;
        SetServicers();
        var page = UnblockPage(progress);

        await ConfirmUnblock(page);

        Assert.False(UnblockWasSent(), "a protected sender nobody may service was unblocked");
        Assert.Equal([UnblockPolicy, "protection"], _asked);
        AssertThePermissionRefusal(page, progress,
            shown: BlockedSenderProtectionGate.ProtectedMessage,
            recorded: "Protected principal - matched rules: User: spam@fabrikam.test",
            refusedAt: "ProtectedPrincipalCheck",
            foundAtRecheck: false);
    }

    // Still serviced when the command is sent, but by another entry than the one that held at the page's check: the
    // row names the grant of the last ask.
    [Fact]
    public async Task TheServicerEntryChangedWhileTheServiceWaited_IsUnblocked_AndTheRowNamesTheGrantThatHeldAtTheLastAsk()
    {
        using var progress = new ActivityProgressService();
        _senderIsProtected = true;
        SetServicers(ServicerSid);
        var page = UnblockPage(progress, whileConnecting: _ => SetServicers(OtherServicerSid));

        await ConfirmUnblock(page);

        Assert.True(UnblockWasSent(), "a protected sender its operator may service was not unblocked");
        var row = Assert.Single(_exchange.AuditEvents(), r => Text(r, "category") == "BlockedSenders" && Text(r, "action") != "ListBlockedSenders");
        Assert.Equal("Success", Text(row, "result"));
        Assert.Equal(
            $"Protected principal serviced by an authorised operator - matched rules: User: spam@fabrikam.test; authorised by {OtherServicerSid}",
            Text(row, "protectedPrincipalServiced"));
    }

    // The service's ask is the shared re-check: a permission that cannot be read there refuses, in its words.
    [Fact]
    public async Task APermissionThatCannotBeReadAtTheServicesAsk_SendsNoUnblock_AndRecordsTheRefusal()
    {
        using var progress = new ActivityProgressService();
        var page = UnblockPage(progress, askThatThrows: 3);

        await ConfirmUnblock(page);

        Assert.False(UnblockWasSent(), "an unblock was sent although the permission could not be read with the connection held");
        AssertThePermissionRefusal(page, progress,
            shown: AuthorizationRecheck.UnreadableNothingWritten, recorded: AuthorizationRecheck.UnreadableNothingWritten);
    }

    // The service on its own: the re-check is its last step, and refused, withheld or failing it sends nothing. The
    // connection it held goes back to the pool as it came, and the next unblock uses it.
    [Theory]
    [InlineData("refused")]
    [InlineData("none")]
    [InlineData("throws")]
    public async Task AnUnblockWhoseRecheckDoesNotAllowIt_SendsNothing_ThrowsTheRefusal_AndGivesItsConnectionBack(string recheck)
    {
        var connects = 0;
        var service = new BlockedSenderService(_exchange.Pool(beforeConnect: () => Interlocked.Increment(ref connects)), null!,
            NullLogger<BlockedSenderService>.Instance, _exchange.Trace);
        var authority = recheck switch
        {
            "refused" => WriteAuthorityStandIn.Refusing(),
            "throws" => WriteAuthorityStandIn.Throwing(),
            _ => null,
        };

        var refused = await Assert.ThrowsAsync<BlockedSenderUnblockRefusedException>(
            () => service.UnblockSenderAsync(Sender, "", authority, TestContext.Current.CancellationToken));

        Assert.False(UnblockWasSent(), "an unblock was sent although its re-check did not allow it");
        Assert.Equal(recheck == "refused" ? "Authorization denied." : AuthorizationRecheck.UnreadableNothingWritten, refused.Refusal.Message);
        Assert.Equal(Sender, refused.Address);

        var next = await service.UnblockSenderAsync(Sender, "", WriteAuthorityStandIn.Allowing(), TestContext.Current.CancellationToken);
        Assert.True(next.Success, next.Message);
        Assert.Equal(1, connects);
    }

    /// <summary>Nothing was sent: the refusal an operator without the permission gets - one row, the banner, the page free again.</summary>
    private void AssertThePermissionRefusal(Page page, ActivityProgressService progress,
        string shown = "Authorization denied. You do not have permission to unblock senders.",
        string recorded = "Authorization denied (BlockedSendersUnblock).",
        string refusedAt = "Authorization",
        bool foundAtRecheck = true)
    {
        var row = Assert.Single(_exchange.AuditEvents(), r => Text(r, "category") == "BlockedSenders");
        Assert.Equal("UnblockSender_Denied", Text(row, "action"));
        Assert.Equal("Failed", Text(row, "result"));
        Assert.Equal(Sender, Text(row, "target"));
        Assert.Equal(Ticket, Text(row, "ticket"));
        Assert.Equal(recorded, Text(row, "error"));
        // What refused, that nothing was attempted, and - for one found after the first check passed - that it was
        // found at the re-check.
        RecheckBeforeWriteHarness.AssertRefusalRow(row, refusedAt, foundAtRecheck);

        var result = (PermissionResult)typeof(Page).GetField("result", PrivateInstance)!.GetValue(page)!;
        Assert.False(result.Success);
        Assert.Equal(shown, result.Message);
        Assert.False((bool)typeof(Page).GetField("isLoading", PrivateInstance)!.GetValue(page)!);
        Assert.Empty(progress.Active);
        Assert.Empty(_email.ReceivedCalls());
    }

    private bool UnblockWasSent() => UnblocksSent() > 0;

    private int UnblocksSent() =>
        _exchange.CallList().Count(call => call.StartsWith("Remove-BlockedSenderAddress", StringComparison.Ordinal));

    private static string? Text(JsonElement row, string name) =>
        row.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private Task ConfirmUnblock(Page page) =>
        _renderer.Dispatcher.InvokeAsync(() =>
            (Task)typeof(Page).GetMethod("ConfirmUnblock", PrivateInstance)!.Invoke(page, null)!);

    /// <summary>
    /// A render handle for StateHasChanged, which a successful unblock reaches through its list refresh. The
    /// page renders nothing here - its markup needs services the handler does not.
    /// </summary>
    private sealed class QuietPage : Page
    {
        protected override void BuildRenderTree(RenderTreeBuilder builder)
        {
        }
    }

    private sealed class HandlerRenderer() : Renderer(new ServiceCollection().BuildServiceProvider(), NullLoggerFactory.Instance)
    {
        public override Dispatcher Dispatcher { get; } = Dispatcher.CreateDefault();

        public void Attach(IComponent component) => AssignRootComponentId(component);

        protected override Task UpdateDisplayAsync(in RenderBatch batch) => Task.CompletedTask;

        protected override void HandleException(Exception exception) => throw exception;
    }

    /// <summary>
    /// Resolves the sender without a directory, says when the gate asked it about the sender, and protects it when
    /// <paramref name="protects"/> says so.
    /// </summary>
    private sealed class ScriptedProtection(IWebHostEnvironment environment, IConfiguration config, ModuleConfigService moduleConfig,
        ExchangeAdminWeb.Services.Storage.ProtectedPrincipalRepository repository, DelineaService delinea, Action asked, Func<bool> protects)
        : ProtectedPrincipalService(environment, config, moduleConfig, repository, delinea, NullLogger<ProtectedPrincipalService>.Instance)
    {
        public override bool HasCentralConfig => true;

        // A rule must exist, or the gate allows without asking the directory anything.
        public override (ProtectedPrincipalConfig? config, string[] legacyExclusions, string? error) LoadEffectiveConfig() =>
            (new ProtectedPrincipalConfig { Users = ["someone.else@fabrikam.test"] }, [], null);

        public override Task<(ResolvedDirectoryPrincipal? principal, ResolutionStatus status)> ResolveWithExchangeFallbackAsync(string identity)
        {
            asked();
            return Task.FromResult<(ResolvedDirectoryPrincipal?, ResolutionStatus)>((
                new ResolvedDirectoryPrincipal("Test", identity, identity, "spam", identity, "CN=spam,DC=fabrikam,DC=test", "guid", null),
                ResolutionStatus.Resolved));
        }

        public override Task<ProtectedPrincipalResult> CheckAsync(ResolvedDirectoryPrincipal target) =>
            Task.FromResult(protects()
                ? ProtectedPrincipalResult.Protected("protected for test", $"User: {target.UserPrincipalName}")
                : ProtectedPrincipalResult.NotProtected());
    }

    private BlockedSenderProtectionGate Gate(Action asked)
    {
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Delinea:SecretServerUrl"] = "https://secrets.invalid",
            ["Audit:LogRoot"] = _directory,
        }).Build();
        var environment = _exchange.Environment;
        var moduleConfig = new ModuleConfigService(new ModuleCatalog(), environment,
            TestConfigStore.CreateModuleConfig(_directory), NullLogger<ModuleConfigService>.Instance);
        var http = Substitute.For<IHttpClientFactory>();
        http.CreateClient(Arg.Any<string>()).Returns(new HttpClient());
        var log = new JsonlLogService(config, NullLogger<JsonlLogService>.Instance);
        var delinea = new DelineaService(http, TestVault.From(config), NullLogger<DelineaService>.Instance,
            new ExtendedLogService(config, environment, TestConfigStore.CreateAppSettings(_directory), NullLogger<ExtendedLogService>.Instance),
            new OperationTraceService(config, log));
        var sectionAccess = new SectionAccessService(config, NullLogger<SectionAccessService>.Instance, environment,
            new ModuleCatalog(), new ExchangeAdminWeb.Services.Storage.SectionAccessRepository(TestConfigStore.Create(_directory)));

        return new BlockedSenderProtectionGate(
            new ScriptedProtection(environment, config, moduleConfig, TestConfigStore.CreateProtectedPrincipal(_directory), delinea, asked,
                () => _senderIsProtected),
            new ProtectedPrincipalServicerService(sectionAccess, NullLogger<ProtectedPrincipalServicerService>.Instance),
            NullLogger<BlockedSenderProtectionGate>.Instance);
    }

    /// <summary>The page with its confirm row open for <see cref="Sender"/>, its services set by hand.</summary>
    /// <param name="duringTheProtectionCheck">Run while the gate asks about the sender: where a test withdraws the permission.</param>
    /// <param name="askThatThrows">Which ask of the permission, counted from one, cannot be read.</param>
    /// <param name="whileConnecting">
    /// Run as the pool opens each Exchange Online connection, with its number counted from one: the service is waiting
    /// for its connection then, its command not yet built.
    /// </param>
    private Page UnblockPage(ActivityProgressService progress, Action? duringTheProtectionCheck = null, int? askThatThrows = null,
        Action<int>? whileConnecting = null)
    {
        var page = new QuietPage();
        _renderer.Dispatcher.InvokeAsync(() => _renderer.Attach(page)).GetAwaiter().GetResult();

        // The circuit's operator as it stands at each read, and an authorization service that answers for the principal
        // it is handed: a check made on a principal captured before the circuit was revoked would still pass here.
        var auth = Substitute.For<AuthenticationStateProvider>();
        auth.GetAuthenticationStateAsync().Returns(_ => Task.FromResult(new AuthenticationState(_operator)));
        var authorization = Substitute.For<IAuthorizationService>();
        authorization.AuthorizeAsync(Arg.Any<ClaimsPrincipal>(), Arg.Any<object?>(), Arg.Any<string>())
            .Returns(call =>
            {
                lock (_asked)
                    _asked.Add(call.ArgAt<string>(2));
                if (_asked.Count(a => a == UnblockPolicy) == askThatThrows)
                    throw new InvalidOperationException("the section access store could not be read");
                var holds = _mayUnblock && call.ArgAt<ClaimsPrincipal>(0).Identity?.IsAuthenticated == true;
                return Task.FromResult(holds ? AuthorizationResult.Success() : AuthorizationResult.Failed());
            });

        var connects = 0;
        var pool = _exchange.Pool(beforeConnect: () =>
        {
            lock (_asked)
                _asked.Add("connect");
            whileConnecting?.Invoke(Interlocked.Increment(ref connects));
        });
        Set(page, "BlockedSenderSvc", new BlockedSenderService(pool, null!, NullLogger<BlockedSenderService>.Instance, _exchange.Trace));
        Set(page, "Email", _email);
        Set(page, "Progress", progress);
        Set(page, "ProtectionGate", Gate(() =>
        {
            _asked.Add("protection");
            duringTheProtectionCheck?.Invoke();
        }));
        Set(page, "Audit", _exchange.Audit);
        Set(page, "AuthStateProvider", auth);
        Set(page, "AuthorizationService", authorization);
        Set(page, "Revocation", _revocation);
        Set(page, "Tickets", new TicketGate(TestServiceNow.Dormant()));
        Set(page, "OperationTrace", _exchange.Trace);
        Set(page, "Logger", NullLogger<Page>.Instance);
        Set(page, "ClientInfo", _clientInfo);
        SetField(page, "currentUser", "CONTOSO\\operator");
        SetField(page, "clientIpAddress", "10.0.0.5");
        SetField(page, "confirmAddress", Sender);
        SetField(page, "ticketNumber", Ticket);
        return page;
    }

    /// <summary>The circuit's client info: its own address is the one the page read when it opened, unless a test says otherwise.</summary>
    private readonly ClientInfoService _clientInfo = new() { IpAddress = "10.0.0.5" };

    private static void Set(Page page, string property, object? value) =>
        typeof(Page).GetProperty(property, PrivateInstance)!.SetValue(page, value);

    private static void SetField(Page page, string field, object? value) =>
        typeof(Page).GetField(field, PrivateInstance)!.SetValue(page, value);
}
#pragma warning restore BL0006
