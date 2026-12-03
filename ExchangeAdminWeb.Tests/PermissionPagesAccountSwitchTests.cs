using System.Reflection;
using System.Security.Claims;
using System.Text;
using ExchangeAdminWeb.Components.Pages;
using ExchangeAdminWeb.Models;
using ExchangeAdminWeb.Services;
using ExchangeAdminWeb.Services.Progress;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.AspNetCore.Components.Forms;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;

namespace ExchangeAdminWeb.Tests;

/// <summary>
/// Mailbox Permissions and Calendar Permissions read the signed-in account again after the click's first ask - for the
/// single change, the on-premises confirmation and the CSV run - and hand it to the target check and the self-grant check.
/// Another account signed in by then, though it would itself pass every policy, is refused at that read with the shared
/// "account changed" refusal: nothing is validated, read or written on either account's behalf, and the single change
/// never reaches its on-premises confirmation prompt.
/// </summary>
/// <remarks>
/// Each handler is the compiled page's, driven by reflection over <see cref="ExchangeWriteHarness"/>. The fault enters at
/// the circuit's authentication state: its first read - the first ask's - is one account, every later read another. The
/// validator resolves the target through a stand-in Exchange that records every question, so "nothing validated" is that
/// stand-in never being asked. No Exchange, no directory.
/// </remarks>
public sealed class PermissionPagesAccountSwitchTests : IDisposable
{
    private const BindingFlags Members = BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public;
    private const string Target = "shared@contoso.test";
    private const string Grantee = "other@contoso.test";
    private const string Ticket = "INC100";
    private static readonly Guid TargetMailbox = Guid.Parse("0f0f0f0f-3333-4444-8555-888888888888");

    private readonly ExchangeWriteHarness _h = new();
    private readonly IIdentityResolver _exchange = ExchangeWriteHarness.ExchangeKnows(Target, Target, TargetMailbox);

    private readonly ClaimsPrincipal _first;
    private readonly ClaimsPrincipal _second;

    // The circuit's client info, as each page is handed it: no address of its own unless a test gives it one.
    private readonly ClientInfoService _clientInfo = new();

    public PermissionPagesAccountSwitchTests()
    {
        // A mailbox that lives on-premises, a grantee and two operators the directory holds: a single change that
        // validated them would pass its checks and stop at the on-premises confirmation prompt.
        _h.AddOnPremMailbox(Target, TargetMailbox);
        _h.Forest.AddUser("other", upn: Grantee, mail: Grantee, proxies: [$"SMTP:{Grantee}"]);
        _first = SelfGrantDirectoryStandIn.Principal(@"CONTOSO\first",
            _h.Forest.AddUser("first", upn: "first@contoso.test", mail: "first@contoso.test", proxies: ["SMTP:first@contoso.test"]).Sid);
        _second = SelfGrantDirectoryStandIn.Principal(@"CONTOSO\second",
            _h.Forest.AddUser("second", upn: "second@contoso.test", mail: "second@contoso.test", proxies: ["SMTP:second@contoso.test"]).Sid);
    }

    public void Dispose() => _h.Dispose();

    public static TheoryData<bool, string> EveryPath => new()
    {
        { true, "SubmitSingle" }, { true, "ExecuteOnPrem" }, { true, "ProcessBulk" },
        { false, "SubmitSingle" }, { false, "ExecuteOnPrem" }, { false, "ProcessBulk" },
    };

    [Theory]
    [MemberData(nameof(EveryPath))]
    public async Task AnotherAccountSignedInAfterTheClicksAsk_IsRefusedAsAChangedAccount_BeforeAnythingIsValidatedReadOrWritten(bool mailbox, string handler)
    {
        var page = Page(mailbox, handler);

        await (Task)page.GetType().GetMethod(handler, Members)!.Invoke(page, null)!;

        Assert.Empty(_exchange.ReceivedCalls());
        Assert.Empty(_h.Writes);
        Assert.Equal(0, _h.Connects);
        Assert.False(Field<bool>(page, "onPremConfirmPending"), "the on-premises confirmation was reached for the second account");
        Assert.False(Field<bool>(page, "isLoading"));
        var shown = Assert.IsType<PermissionResult>(Field<PermissionResult>(page, "result"));
        Assert.False(shown.Success);
        Assert.StartsWith(AuthorizationRecheck.AccountChanged, shown.Message, StringComparison.Ordinal);

        var row = Assert.Single(_h.AuditRows());
        Assert.Equal(AuthorizationRecheck.AccountChanged, row.GetProperty("error").GetString());
        Assert.Equal("Failed", row.GetProperty("result").GetString());
        // The refusal's own fields on every path, the on-premises confirmation's included: where it was refused, that
        // nothing was attempted, and that it was found at a re-check after the click's first ask had passed.
        RecheckBeforeWriteHarness.AssertRefusalRow(row, WriteRefusal.AccountChangedStep, foundAtRecheck: true);
    }

    // The control of the test above: the same single change with one account signed in throughout passes every check and
    // stops at the on-premises confirmation prompt, writing nothing - so the prompt not being reached there is the
    // account change's doing, not the fixture's.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task TheSameSingleChange_UnderOneAccountThroughout_ReachesTheOnPremisesConfirmation(bool mailbox)
    {
        var page = Page(mailbox, "SubmitSingle", readAs: _first);

        await (Task)page.GetType().GetMethod("SubmitSingle", Members)!.Invoke(page, null)!;

        Assert.True(Field<bool>(page, "onPremConfirmPending"),
            "the single change did not reach the on-premises confirmation under one account: " + Field<PermissionResult>(page, "result")?.Message);
        Assert.Empty(_h.Writes);
    }

    // The page opened under one account and the click made under another, refused at the click's first ask: the refusal
    // row names the account the ask read, not the page-load account; one that read no usable account says Unknown.
    public static TheoryData<bool, string, bool> EveryPathReadingOrNot => new()
    {
        { true, "SubmitSingle", false }, { true, "ExecuteOnPrem", false }, { true, "ProcessBulk", false },
        { false, "SubmitSingle", false }, { false, "ExecuteOnPrem", false }, { false, "ProcessBulk", false },
        { true, "SubmitSingle", true }, { false, "ProcessBulk", true },
    };

    [Theory]
    [MemberData(nameof(EveryPathReadingOrNot))]
    public async Task ARefusalAtTheClicksFirstAsk_IsRecordedUnderTheAccountTheAskRead(bool mailbox, string handler, bool readNoAccount)
    {
        var clicker = readNoAccount
            ? new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.Name, @"CONTOSO\no-account-sid")], "Negotiate"))
            : _second;
        var page = Page(mailbox, handler, readAs: clicker, allowed: false);

        await (Task)page.GetType().GetMethod(handler, Members)!.Invoke(page, null)!;

        Assert.Empty(_exchange.ReceivedCalls());
        Assert.Empty(_h.Writes);
        var row = Assert.Single(_h.AuditRows());
        Assert.Equal("Failed", row.GetProperty("result").GetString());
        Assert.Equal(readNoAccount ? "Unknown" : "second", row.GetProperty("user").GetString());
    }

    // ---- every row of a click names the account its first ask read, with that account's address ----

    // The page opened under another account, the circuit with no address of its own, each account with the address last seen
    // for it: a click refused at its first ask carries the address of the account that ask read, and one that read no
    // account says Unknown - never the page-opener's address.
    [Theory]
    [MemberData(nameof(EveryPathReadingOrNot))]
    public async Task ARefusalAtTheClicksFirstAsk_WithNoCircuitAddress_CarriesTheAddressOfTheAccountTheAskRead(bool mailbox, string handler, bool readNoAccount)
    {
        var clicker = readNoAccount
            ? new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.Name, @"CONTOSO\no-account-sid")], "Negotiate"))
            : _second;
        var page = Page(mailbox, handler, readAs: clicker, allowed: false);
        CachedAddresses(page);

        await (Task)page.GetType().GetMethod(handler, Members)!.Invoke(page, null)!;

        var row = Assert.Single(_h.AuditRows());
        Assert.Equal(readNoAccount ? "Unknown" : "second", row.GetProperty("user").GetString());
        Assert.Equal(readNoAccount ? "Unknown" : SecondAddress, row.GetProperty("ip").GetString());
    }

    // The click's later ask refuses because the circuit came to hold another account: the refusal is recorded under the
    // account that clicked - the one the first ask read - with that account's address, not the page-opener's and not the
    // account the later ask read.
    [Theory]
    [MemberData(nameof(EveryPath))]
    public async Task ARefusalAtALaterAsk_AfterTheAccountChanged_IsRecordedUnderTheAccountThatClicked(bool mailbox, string handler)
    {
        var page = Page(mailbox, handler);
        CachedAddresses(page);

        await (Task)page.GetType().GetMethod(handler, Members)!.Invoke(page, null)!;

        var row = Assert.Single(_h.AuditRows());
        RecheckBeforeWriteHarness.AssertRefusalRow(row, WriteRefusal.AccountChangedStep, foundAtRecheck: true);
        Assert.Equal("first", row.GetProperty("user").GetString());
        Assert.Equal(FirstAddress, row.GetProperty("ip").GetString());
    }

    private const string FirstAddress = "10.0.0.21";
    private const string SecondAddress = "10.0.0.22";

    // The page was opened under the page-opener; the circuit has no address of its own, and each account has the one last
    // seen for it.
    private void CachedAddresses(ComponentBase page)
    {
        SetField(page, "currentUser", ClickActorCases.Opener);
        SetField(page, "clientIpAddress", ClickActorCases.OpenerAddress);
        _clientInfo.IpAddress = "Unknown";
        _clientInfo.StoreForUser(ClickActorCases.Opener, ClickActorCases.OpenerAddress, "agent");
        _clientInfo.StoreForUser(@"CONTOSO\first", FirstAddress, "agent");
        _clientInfo.StoreForUser(@"CONTOSO\second", SecondAddress, "agent");
    }

    /// <summary>
    /// The page for <paramref name="handler"/>, its form filled as the operator left it, the circuit switching accounts
    /// after its first read - or, with <paramref name="readAs"/>, holding that principal at every read - and every policy
    /// held, or none when <paramref name="allowed"/> is false.
    /// </summary>
    private ComponentBase Page(bool mailbox, string handler, ClaimsPrincipal? readAs = null, bool allowed = true)
    {
        var reads = 0;
        var auth = Substitute.For<AuthenticationStateProvider>();
        auth.GetAuthenticationStateAsync().Returns(_ =>
            Task.FromResult(new AuthenticationState(readAs ?? (Interlocked.Increment(ref reads) == 1 ? _first : _second))));
        // Both accounts hold every policy: only the account binding can refuse the second.
        var authorization = Substitute.For<IAuthorizationService>();
        authorization.AuthorizeAsync(Arg.Any<ClaimsPrincipal>(), Arg.Any<object?>(), Arg.Any<string>())
            .Returns(allowed ? AuthorizationResult.Success() : AuthorizationResult.Failed());

        ComponentBase page = mailbox ? new MailboxPermissions() : new CalendarPermissions();
        Set(page, "AuthStateProvider", auth);
        Set(page, "AuthorizationService", authorization);
        Set(page, "Revocation", new ExchangeAdminWeb.Authorization.CircuitRevocation());
        Set(page, "Tickets", new TicketGate(new ServiceNowService(_h.Config, NullLogger<ServiceNowService>.Instance, Substitute.For<IHttpClientFactory>())));
        Set(page, "Validator", _h.NothingProtectedValidator(_exchange));
        Set(page, "Audit", _h.Audit);
        Set(page, "Email", Substitute.For<EmailService>(_h.Config, Substitute.For<ILogger<EmailService>>()));
        Set(page, "ClientInfo", _clientInfo);
        Set(page, "Logger", mailbox ? NullLogger<MailboxPermissions>.Instance : NullLogger<CalendarPermissions>.Instance);
        Set(page, "Progress", new ActivityProgressService());
        // An on-premises Exchange server is configured and its session is the harness's, so a single change under one
        // account can locate the on-premises mailbox and reach its confirmation prompt.
        if (mailbox)
            Set(page, "MailboxService", new PermissionPagesSelfGrantTests.OnPremMailboxService(_h, config: _h.ConfigWithOnPremExchange()));
        else
            Set(page, "CalendarService", new PermissionPagesSelfGrantTests.OnPremCalendarService(_h, config: _h.ConfigWithOnPremExchange()));
        SetField(page, "currentUser", @"CONTOSO\first");
        SetField(page, "authChecked", true); // the page's own check passed when it opened; the click is what is driven
        SetField(page, "clientIpAddress", "10.0.0.5");
        SetField(page, "tabIndex", 0);

        switch (handler)
        {
            case "SubmitSingle":
                SetField(page, "targetMailbox", Target);
                SetField(page, "affectedUser", Grantee);
                SetField(page, "ticketNumber", Ticket);
                if (mailbox)
                {
                    SetField(page, "grantFullAccess", true);
                    SetField(page, "grantSendAs", false);
                }
                else
                {
                    SetField(page, "accessRight", CalendarAccessRight.Reviewer);
                }
                break;
            case "ExecuteOnPrem":
                SetField(page, "onPremTarget", Target);
                SetField(page, "onPremUser", Grantee);
                SetField(page, "onPremTicket", Ticket);
                if (mailbox)
                    SetField(page, "onPremFullAccess", true);
                else
                    SetField(page, "onPremAccessRight", CalendarAccessRight.Reviewer);
                break;
            default:
                var csv = mailbox
                    ? $"Target,User,FullAccess,SendAs,AutoMapping\n{Target},{Grantee},True,False,False\n"
                    : $"Target,User,AccessRight\n{Target},{Grantee},Reviewer\n";
                var file = Substitute.For<IBrowserFile>();
                file.Name.Returns("rows.csv");
                file.OpenReadStream(Arg.Any<long>(), Arg.Any<CancellationToken>()).Returns(_ => new MemoryStream(Encoding.UTF8.GetBytes(csv)));
                SetField(page, mailbox ? "bulkIsAdd" : "bulkIsSet", true);
                SetField(page, "bulkTicketNumber", Ticket);
                SetField(page, "csvFile", file);
                break;
        }

        return page;
    }

    private static void Set(object page, string property, object? value) =>
        page.GetType().GetProperty(property, Members)!.SetValue(page, value);

    private static void SetField(object page, string field, object? value) =>
        page.GetType().GetField(field, Members)!.SetValue(page, value);

    private static T? Field<T>(object page, string field) =>
        (T?)page.GetType().GetField(field, Members)!.GetValue(page);
}
