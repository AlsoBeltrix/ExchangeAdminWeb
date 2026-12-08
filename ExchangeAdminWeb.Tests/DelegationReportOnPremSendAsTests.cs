using System.Collections.Concurrent;
using System.Management.Automation;
using System.Management.Automation.Runspaces;
using System.Net;
using ExchangeAdminWeb.Models;
using ExchangeAdminWeb.Modules;
using ExchangeAdminWeb.Services;
using ExchangeAdminWeb.Services.Storage;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using static ExchangeAdminWeb.Tests.MigrationStubExchange;
using static ExchangeAdminWeb.Tests.SubmittedValueHarness;
using Page = ExchangeAdminWeb.Components.Pages.DelegationReport;

namespace ExchangeAdminWeb.Tests;

/// <summary>
/// Hybrid slice 8, survey gap 13: the Delegation Report read Exchange Online only, so the on-premises half of a Send As
/// on a synced mailbox was invisible. It now reads the on-premises entries too - through Mailbox Permissions' own read,
/// under this module's own credential, bound to the account's objectGUID - or says why they are not shown.
/// </summary>
/// <remarks>
/// The real service over stand-ins: Exchange Online is a runspace whose cmdlets are functions (the
/// <see cref="DelegationReportCalendarFailureTests"/> harness); on-premises Exchange is a local runspace whose
/// <c>Invoke-Command</c>, <c>Get-User</c> and <c>Get-ADPermission</c> are functions; the vault is an in-process handler
/// that records which secret each request asks for. No directory, no Exchange, no vault is reached.
/// </remarks>
public sealed class DelegationReportOnPremSendAsTests : IDisposable
{
    private const string Mailbox = "synced.person@contoso.test";
    private static readonly Guid MailboxRecipient = new("0d6b2f1e-7a3c-4c58-9e21-5b4f8a7c3d90");
    private static readonly Guid MailboxGuid = new("5e8a1c3d-2b4f-4a6e-8c0d-9f7b6a5e4d32");

    /// <summary>The Exchange Online lookup the last <see cref="Build"/> gave the production binder.</summary>
    private IIdentityResolver? _resolver;
    private const int OwnSecret = 41;
    private const int MailboxPermissionsSecret = 42;

    private readonly TempDir _temp = new();
    private readonly List<ExoConnectionPool> _pools = [];
    private readonly List<ExtendedLogService> _logs = [];
    private readonly RecordingVault _vault = new();

    // The production binder's stand-ins: Exchange Online's recipient lookup, Microsoft Graph's on-premises SID, the
    // directory-read credential's fetch and the global catalog - each recording what it was asked.
    private readonly ExchangeWriteHarness _h = new();

    /// <summary>The mailbox's on-premises account in the stand-in forest, which the binder binds by the SID Graph reports.</summary>
    private readonly SelfGrantDirectoryStandIn.Entry _account;

    /// <summary>The module configuration the last <see cref="Build"/> saved this module's settings in.</summary>
    private ModuleConfigService? _moduleConfig;

    /// <summary>The account's objectGUID, as the read is bound to it.</summary>
    private string AccountGuid => _account.Guid.ToString("D");

    public DelegationReportOnPremSendAsTests()
    {
        _account = _h.Forest.AddUser("synced.person", upn: Mailbox, mail: Mailbox, proxies: [$"SMTP:{Mailbox}"]);
    }

    public void Dispose()
    {
        foreach (var pool in _pools)
            pool.Dispose();
        foreach (var log in _logs)
            log.Dispose();
        _vault.Dispose();
        _h.Dispose();
        _temp.Dispose();
    }

    [Fact]
    public async Task ASyncedMailbox_ShowsTheExchangeOnlineAndTheOnPremisesEntries_EachUnderItsOwnSide()
    {
        var service = Build(cloudTrustees: ["both.sides@contoso.test"]);
        service.AdRows.Add(Row(@"CONTOSO\both.sides"));
        service.AdRows.Add(Row(@"CONTOSO\inherited.holder", inherited: true));
        service.AdRows.Add(Row(@"CONTOSO\denied.holder", deny: true));
        service.AdRows.Add(Row(@"NT AUTHORITY\SELF"));
        service.AdRows.Add(Row(@"CONTOSO\below.only", inheritanceType: "Descendents"));
        service.AdRows.Add(Row(@"CONTOSO\other.right", extendedRight: "Receive-As"));

        var result = await service.GetMailboxDelegationAsync(Mailbox);

        Assert.Null(result.Error);
        Assert.Equal(["both.sides@contoso.test"], result.SendAs.Select(entry => entry.User).ToArray());
        Assert.Equal(OnPremSendAsState.Read, result.OnPremSendAs);
        Assert.Null(result.OnPremSendAsNote);
        Assert.Equal(
            [(@"CONTOSO\both.sides", "Allow"), (@"CONTOSO\inherited.holder", "Allow (inherited)"), (@"CONTOSO\denied.holder", "Deny")],
            result.OnPremSendAsEntries.Select(entry => (entry.User, entry.Kind)).ToArray());

        // Bound to the account's objectGUID, never to the address typed, in one session under this module's own secret.
        Assert.Equal([AccountGuid], service.AccountsRead.ToArray());
        Assert.Equal(1, service.SessionsOpened);
        Assert.Equal([OwnSecret], _vault.SecretsRequested.ToArray());
    }

    [Theory]
    [InlineData("synced")]
    [InlineData("cloud only")]
    public async Task TheMailboxIsResolvedOnce_AndBothColumnsAreReadForThatOneMailbox(string mailbox)
    {
        // Exchange Online is asked who the address is once. A mailbox with an on-premises account is then read in
        // Exchange Online by the mailbox GUID of that recipient - the one its account is bound from - so an address
        // that moves to another mailbox between the reads cannot put two mailboxes in one report.
        var service = Build(cloudTrustees: ["both.sides@contoso.test"], mailbox: mailbox);

        await service.GetMailboxDelegationAsync(Mailbox);

        await _resolver!.Received(1).ResolveRecipientAsync(Mailbox);
        var askedFor = mailbox == "synced" ? MailboxGuid.ToString("D") : Mailbox;
        Assert.Equal([askedFor, askedFor], CloudReads.ToArray());
    }

    [Fact]
    public async Task AHolderOnOneSideOnly_IsListedOnThatSideAndMissingFromTheOther()
    {
        var service = Build(cloudTrustees: ["cloud.only@contoso.test"]);
        service.AdRows.Add(Row(@"CONTOSO\onprem.only"));

        var result = await service.GetMailboxDelegationAsync(Mailbox);

        Assert.Equal(["cloud.only@contoso.test"], result.SendAs.Select(entry => entry.User).ToArray());
        Assert.Equal(OnPremSendAsState.Read, result.OnPremSendAs);
        Assert.Equal([@"CONTOSO\onprem.only"], result.OnPremSendAsEntries.Select(entry => entry.User).ToArray());
    }

    [Fact]
    public async Task TheExchangeOnlineColumn_KeepsAllowAndDeny_SoADeniedTrusteeIsNotListedAsAHolder()
    {
        var service = Build(cloudTrustees: ["both.sides@contoso.test", "denied.online@contoso.test"], cloudDenied: ["denied.online@contoso.test"]);
        service.AdRows.Add(Row(@"CONTOSO\denied.online"));

        var result = await service.GetMailboxDelegationAsync(Mailbox);

        Assert.Equal([("both.sides@contoso.test", "Allow"), ("denied.online@contoso.test", "Deny")],
            result.SendAs.Select(entry => (entry.User, entry.Kind)).ToArray());
        Assert.Equal("(not reported)", new DelegationEntry { User = "someone@contoso.test" }.Kind);

        // The page shows the mark in both columns, as the on-premises one always has.
        var markup = RazorSyntax.CommentsBlanked(File.ReadAllText(Path.Combine(ProgressScan.RepoRoot(), "Components", "Pages", "DelegationReport.razor")));
        const string MarkedRow = "<tr><td>@entry.User</td><td>@entry.Kind</td></tr>";
        Assert.Equal(2, markup.Split(MarkedRow).Length - 1);
    }

    [Fact]
    public async Task NoSecretSetForThisModule_SaysTheEntriesAreNotShown_OpensNoSession_AndTheCloudPartIsAsBefore()
    {
        // Mailbox Permissions has its secret; this module has none. It never borrows that one.
        var service = Build(cloudTrustees: ["both.sides@contoso.test"], ownSecret: null);

        var result = await service.GetMailboxDelegationAsync(Mailbox);

        Assert.Null(result.Error);
        Assert.Equal(["both.sides@contoso.test"], result.SendAs.Select(entry => entry.User).ToArray());
        Assert.Equal(OnPremSendAsState.NotConfigured, result.OnPremSendAs);
        Assert.Equal(
            "On-premises Send As entries are not shown because this module's on-premises Exchange connection is not configured.",
            result.OnPremSendAsNote);
        Assert.Empty(result.OnPremSendAsEntries);
        Assert.Equal(0, service.SessionsOpened);
        Assert.Empty(_vault.SecretsRequested);
        AssertNothingOnPremisesWasContacted();
    }

    [Fact]
    public async Task NoOnPremisesServerSet_SaysTheEntriesAreNotShown_AndOpensNoSessionAndAsksNoSecret()
    {
        var service = Build(cloudTrustees: [], serverUri: null);

        var result = await service.GetMailboxDelegationAsync(Mailbox);

        Assert.Equal(OnPremSendAsState.NotConfigured, result.OnPremSendAs);
        Assert.Equal(DelegationReportService.OnPremNotConfiguredNote, result.OnPremSendAsNote);
        Assert.Equal(0, service.SessionsOpened);
        Assert.Empty(_vault.SecretsRequested);
        AssertNothingOnPremisesWasContacted();
    }

    [Fact]
    public async Task AConfigurationThatCannotBeRead_SaysTheEntriesCouldNotBeRead_NotThatTheyAreNotConfigured_AndContactsNothing()
    {
        var service = Build(cloudTrustees: [], configReadsAnswered: 0);

        var result = await service.GetMailboxDelegationAsync(Mailbox);

        Assert.Equal(OnPremSendAsState.Unreadable, result.OnPremSendAs);
        Assert.Equal("On-premises Send As entries could not be read: the module's configuration could not be read.", result.OnPremSendAsNote);
        Assert.Equal(0, service.SessionsOpened);
        Assert.Empty(_vault.SecretsRequested);
        AssertNothingOnPremisesWasContacted();
    }

    [Fact]
    public async Task ASecretIdChangedWhileTheReportWaitsForItsSlot_IsTheOneTheSessionOpensUnder()
    {
        const int Replacement = 43;
        var service = Build(cloudTrustees: []);
        service.WhileWaitingForTheSlot = () => _moduleConfig!.SaveModuleConfig(DelegationReportService.ModuleId,
            new Dictionary<string, string> { ["DelineaSecretId"] = Replacement.ToString(System.Globalization.CultureInfo.InvariantCulture) });

        var result = await service.GetMailboxDelegationAsync(Mailbox);

        Assert.Equal(OnPremSendAsState.Read, result.OnPremSendAs);
        Assert.Equal([Replacement], _vault.SecretsRequested.ToArray());
        Assert.Equal(1, service.SessionsOpened);
    }

    [Fact]
    public async Task ASecondConfigurationReadThatFails_SaysTheEntriesCouldNotBeRead_NotThatTheyAreNotConfigured()
    {
        // The first read finds the module configured; the read the credential is fetched by fails.
        var service = Build(cloudTrustees: [], configReadsAnswered: 1);

        var result = await service.GetMailboxDelegationAsync(Mailbox);

        Assert.Equal(OnPremSendAsState.Unreadable, result.OnPremSendAs);
        Assert.Equal("On-premises Send As entries could not be read: the module's configuration could not be read.", result.OnPremSendAsNote);
        Assert.Equal(0, service.SessionsOpened);
        Assert.Empty(_vault.SecretsRequested);
    }

    [Theory]
    [InlineData("no server")]
    [InlineData("no secret")]
    public async Task AnAccountThatCannotBeBound_IsCouldNotBeRead_EvenWhenTheModuleIsNotConfigured(string unconfigured)
    {
        // Exchange Online could not be asked whether the mailbox has an on-premises account: a failure already seen is
        // said as one, never as "not configured".
        var service = Build(cloudTrustees: [], mailbox: "lookup fails",
            serverUri: unconfigured == "no server" ? null : "https://exchange.contoso.test/PowerShell/",
            ownSecret: unconfigured == "no secret" ? null : OwnSecret);

        var result = await service.GetMailboxDelegationAsync(Mailbox);

        Assert.Equal(OnPremSendAsState.Unreadable, result.OnPremSendAs);
        Assert.Equal($"On-premises Send As entries could not be read: Exchange Online could not be asked who '{Mailbox}' is.", result.OnPremSendAsNote);
        Assert.Equal(0, service.SessionsOpened);
        AssertNothingOnPremisesWasContacted();
    }

    // Neither Microsoft Graph's on-premises SID, nor the directory-read credential, nor the global catalog, nor the vault.
    private void AssertNothingOnPremisesWasContacted()
    {
        Assert.Equal(0, _h.GraphSidReads);
        Assert.Equal(0, _h.DirectoryReadFetches);
        Assert.Equal(0, _h.Forest.RunspacesHandedOut);
        Assert.Empty(_h.Forest.Searches);
        Assert.Empty(_vault.SecretsRequested);
    }

    [Fact]
    public async Task AnOnPremisesReadThatFails_SaysItCouldNotBeRead_AndWhy_NeverAnEmptyList()
    {
        var service = Build(cloudTrustees: ["both.sides@contoso.test"]);
        service.AdRows.Add(Row(@"CONTOSO\both.sides"));
        service.AdReadFailure = "The domain controller did not answer for the stand-in";

        var result = await service.GetMailboxDelegationAsync(Mailbox);

        Assert.Null(result.Error);
        Assert.Equal(OnPremSendAsState.Unreadable, result.OnPremSendAs);
        Assert.Empty(result.OnPremSendAsEntries);
        Assert.Equal("On-premises Send As entries could not be read: The domain controller did not answer for the stand-in.",
            result.OnPremSendAsNote);
    }

    [Theory]
    [InlineData(0, "on-premises Exchange answered with no account for the mailbox's objectGUID")]
    [InlineData(2, "on-premises Exchange answered with 2 accounts for the mailbox's objectGUID")]
    public async Task AnAccountReadThatAnswersWithAnythingButOneAccount_IsCouldNotBeRead_NeverNoEntries(int accounts, string why)
    {
        // Get-User answered without an error, but not with the one account: the ACL read it pipes into has nothing to say
        // of the mailbox, and its empty answer is not "no Send As entries on-premises".
        var service = Build(cloudTrustees: []);
        service.AdRows.Add(Row(@"CONTOSO\both.sides"));
        service.AccountsAnswered = accounts;

        var result = await service.GetMailboxDelegationAsync(Mailbox);

        Assert.Equal(OnPremSendAsState.Unreadable, result.OnPremSendAs);
        Assert.Empty(result.OnPremSendAsEntries);
        Assert.Equal($"On-premises Send As entries could not be read: {why}.", result.OnPremSendAsNote);
        Assert.Empty(service.AccountsRead);
    }

    [Fact]
    public async Task AnAccountThatCannotBeBound_SaysTheEntriesCouldNotBeRead_AndWhy_AndOpensNoSession()
    {
        var problem = $"the on-premises account of '{Mailbox}' could not be identified: Microsoft Graph reports no on-premises SID for it";
        var service = Build(cloudTrustees: [], mailbox: "no sid");

        var result = await service.GetMailboxDelegationAsync(Mailbox);

        Assert.Equal(OnPremSendAsState.Unreadable, result.OnPremSendAs);
        Assert.Equal($"On-premises Send As entries could not be read: {problem}.", result.OnPremSendAsNote);
        Assert.Empty(result.OnPremSendAsEntries);
        Assert.Equal(0, service.SessionsOpened);
    }

    [Fact]
    public async Task ACloudOnlyMailbox_OpensNoOnPremisesSession_AsksNoSecret_AndSaysNothingAboutOnPremises()
    {
        var service = Build(cloudTrustees: ["both.sides@contoso.test"], mailbox: "cloud only");

        var result = await service.GetMailboxDelegationAsync(Mailbox);

        Assert.Equal(["both.sides@contoso.test"], result.SendAs.Select(entry => entry.User).ToArray());
        Assert.Equal(OnPremSendAsState.NotApplicable, result.OnPremSendAs);
        Assert.Null(result.OnPremSendAsNote);
        Assert.Equal(0, service.SessionsOpened);
        Assert.Empty(_vault.SecretsRequested);
        AssertNothingOnPremisesWasContacted();
    }

    [Fact]
    public async Task TheReport_AsksExactlyTheCredentialsItsReadmeNames_ItsOwnSecret_NeverMailboxPermissions()
    {
        var service = Build(cloudTrustees: []);

        var result = await service.GetMailboxDelegationAsync(Mailbox);

        Assert.Equal(OnPremSendAsState.Read, result.OnPremSendAs);
        // The module's own on-premises Exchange secret, from the vault, and never Mailbox Permissions'.
        Assert.Equal([OwnSecret], _vault.SecretsRequested.ToArray());
        Assert.DoesNotContain(MailboxPermissionsSecret, _vault.SecretsRequested);
        // The binding's: the account's on-premises SID from Microsoft Graph (the Graph Directory Read Credential's read),
        // and the Directory Read Credential for the global catalog - Protected Principals' two, as README says.
        Assert.Equal(1, _h.GraphSidReads);
        Assert.Equal(1, _h.DirectoryReadFetches);
    }

    [Fact]
    public async Task ThePage_AuditsAReportWhoseOnPremisesEntriesCouldNotBeRead_AsNotASuccess_WithTheReason()
    {
        var service = Build(cloudTrustees: []);
        service.AdReadFailure = "The domain controller did not answer for the stand-in";
        var page = PageFor(service);
        DelegationReportPageAuthorization.Answer(page);

        await Call(page, "RunReport");

        var row = Assert.Single(AuditRows(_temp.Path));
        Assert.Equal("DelegationReport", Text(row, "action"));
        Assert.NotEqual("Success", Text(row, "result"));
        Assert.Contains("On-premises Send As entries could not be read: The domain controller did not answer for the stand-in.",
            row.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task ThePage_AsksItsPermissionOnceAtEachCheck_AndRunsTheReportWhenItHolds()
    {
        var service = Build(cloudTrustees: ["both.sides@contoso.test"]);
        var page = PageFor(service);
        var asks = DelegationReportPageAuthorization.Answer(page);

        await Call(page, "RunReport");

        Assert.Equal(1, asks.Count);
        Assert.Null(Field<DelegationReportResult>(page, "result")!.Error);
        Assert.Equal(1, service.SessionsOpened);
        Assert.Equal("Success", Text(Assert.Single(AuditRows(_temp.Path)), "result"));
    }

    [Fact]
    public async Task ThePage_RecordsAReportThatFailsBeforeItsReads_Once_AsAFailedLookupWithTheReason()
    {
        // No Exchange Online session to be had: the report throws out of the service before any read.
        const string Busy = "Exchange service is busy. Please try again shortly.";
        var service = Build(cloudTrustees: [], cloudConnectFailure: Busy);
        var page = PageFor(service);
        DelegationReportPageAuthorization.Answer(page);

        await Call(page, "RunReport");

        var shown = Field<DelegationReportResult>(page, "result")!.Error;
        Assert.NotNull(shown);
        var row = Assert.Single(AuditRows(_temp.Path));
        Assert.Equal("DelegationReport", Text(row, "action"));
        Assert.Equal(Mailbox, Text(row, "target"));
        Assert.Equal("Failed", Text(row, "result"));
        Assert.Equal(shown, Text(row, "error"));
    }

    public static TheoryData<string> RefusedAsks => ["denied", "unreadable", "throws"];

    [Theory]
    [MemberData(nameof(RefusedAsks))]
    public async Task ThePage_RefusedAtItsOwnAskWhenChecked_ReadsNothing_AndRecordsTheRefusedLookup(string ask)
    {
        // The page stays open after the module is disabled or the operator's section access is removed: its next Check
        // asks afresh, and a refusal - or an answer that could not be had - reads nothing on either side.
        var service = Build(cloudTrustees: ["both.sides@contoso.test"]);
        var page = PageFor(service);
        DelegationReportPageAuthorization.Answer(page, () => ask switch
        {
            "denied" => Task.FromResult(AuthorizationResult.Failed()),
            "unreadable" => Task.FromResult(AuthorizationResult.Failed(AuthorizationFailure.Failed(
                [new ExchangeAdminWeb.Authorization.AuthorizationStoreUnreadable(Substitute.For<IAuthorizationHandler>(),
                    "The groups allowed for DelegationReport could not be read.")]))),
            _ => Task.FromException<AuthorizationResult>(new InvalidOperationException("the authorization stand-in failed")),
        });

        await Call(page, "RunReport");

        var shown = ask == "denied" ? Page.ReportDenied : Page.PermissionUnreadable;
        Assert.Equal(shown, Field<DelegationReportResult>(page, "result")!.Error);
        Assert.Empty(CloudReads);
        Assert.Equal(0, service.SessionsOpened);
        Assert.Empty(_vault.SecretsRequested);

        var row = Assert.Single(AuditRows(_temp.Path));
        Assert.Equal("DelegationReport", Text(row, "action"));
        Assert.Equal(Mailbox, Text(row, "target"));
        Assert.NotEqual("Success", Text(row, "result"));
        Assert.Contains(shown, row.ToString(), StringComparison.Ordinal);
        Assert.Equal("Authorization", Text(row, "refusedAt"));
    }

    // ---- every row of a report names the account its ask read, with that account's address ----------------

    /// <summary>The ask's answer to the report's policy, by the case's name: allowed, denied or its store unreadable.</summary>
    private static Func<Task<AuthorizationResult>> AnswerOf(string ask) => () => Task.FromResult(ask switch
    {
        "allowed" => AuthorizationResult.Success(),
        "denied" => AuthorizationResult.Failed(),
        _ => AuthorizationResult.Failed(AuthorizationFailure.Failed(
            [new ExchangeAdminWeb.Authorization.AuthorizationStoreUnreadable(Substitute.For<IAuthorizationHandler>(),
                "The groups allowed for DelegationReport could not be read.")])),
    });

    /// <summary>
    /// The circuit's client info of a page opened under <see cref="ClickActorCases.Opener"/>: with
    /// <paramref name="noCircuitAddress"/>, no address of its own, and each account the address last seen for it.
    /// </summary>
    private static ExchangeAdminWeb.Services.ClientInfoService OpenedByTheOpener(bool noCircuitAddress)
    {
        var clientInfo = new ExchangeAdminWeb.Services.ClientInfoService
        {
            IpAddress = noCircuitAddress ? "Unknown" : ClickActorCases.CircuitAddress,
        };
        if (noCircuitAddress)
        {
            clientInfo.StoreForUser(ClickActorCases.Opener, ClickActorCases.OpenerAddress, "agent");
            clientInfo.StoreForUser(ClickActorCases.Clicker, ClickActorCases.ClickerAddress, "agent");
        }

        return clientInfo;
    }

    // The page opened under one account and the report clicked under another: the row - an allowed read, a denial, or a
    // store that could not be read - names the account the ask read, with the circuit's address or, with none, that
    // account's own. The decision is the ask's, as before.
    [Theory]
    [InlineData("allowed", false)]
    [InlineData("allowed", true)]
    [InlineData("denied", false)]
    [InlineData("denied", true)]
    [InlineData("unreadable", true)]
    public async Task AReportClickedUnderAnotherAccount_IsRecordedUnderTheAccountItsAskRead(string ask, bool noCircuitAddress)
    {
        var service = Build(cloudTrustees: ["both.sides@contoso.test"]);
        var page = PageFor(service);
        var clientInfo = OpenedByTheOpener(noCircuitAddress);
        DelegationReportPageAuthorization.Answer(page, AnswerOf(ask),
            () => Task.FromResult(new AuthenticationState(
                RecheckBeforeWriteHarness.SignedIn(ClickActorCases.Clicker, ClickActorCases.ClickerSid))),
            clientInfo);

        await Call(page, "RunReport");

        var shown = Field<DelegationReportResult>(page, "result")!.Error;
        Assert.Equal(ask switch { "allowed" => null, "denied" => Page.ReportDenied, _ => Page.PermissionUnreadable }, shown);
        Assert.Equal(ask == "allowed" ? 1 : 0, service.SessionsOpened);
        var row = Assert.Single(AuditRows(_temp.Path));
        Assert.Equal(ask == "allowed" ? "Success" : "Failed", Text(row, "result"));
        Assert.Equal(ClickActorCases.RowUser(ClickActorCases.Clicker), Text(row, "user"));
        Assert.Equal(noCircuitAddress ? ClickActorCases.ClickerAddress : ClickActorCases.CircuitAddress, Text(row, "ip"));
    }

    // The account the ask read has a name that throws when read: the row says Unknown, never the account that opened the
    // page, and the decision stands - an allowed report still runs, a denied one is still refused.
    [Theory]
    [InlineData("allowed")]
    [InlineData("denied")]
    public async Task AReportWhoseAccountsNameThrows_NamesNoAccount_AndIsDecidedAsItWouldHaveBeen(string ask)
    {
        var service = Build(cloudTrustees: ["both.sides@contoso.test"]);
        var page = PageFor(service);
        var clientInfo = OpenedByTheOpener(noCircuitAddress: true);
        DelegationReportPageAuthorization.Answer(page, AnswerOf(ask),
            () => Task.FromResult(new AuthenticationState(RecheckBeforeWriteHarness.SignedInWithANameThatThrows(ClickActorCases.ClickerSid))),
            clientInfo);

        await Call(page, "RunReport");

        Assert.Equal(ask == "allowed" ? null : Page.ReportDenied, Field<DelegationReportResult>(page, "result")!.Error);
        Assert.Equal(ask == "allowed" ? 1 : 0, service.SessionsOpened);
        var row = Assert.Single(AuditRows(_temp.Path));
        Assert.Equal(ask == "allowed" ? "Success" : "Failed", Text(row, "result"));
        Assert.Equal("Unknown", Text(row, "user"));
        Assert.Equal("Unknown", Text(row, "ip"));
    }

    // The ask throws before it read any account: refused as a check that could not be made, nothing read, and the row
    // names Unknown - never the account that opened the page - at the circuit's address, or Unknown with none.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AReportWhoseAskThrowsBeforeReadingAnAccount_IsRefused_AndRecordedUnderNoAccount(bool noCircuitAddress)
    {
        var service = Build(cloudTrustees: ["both.sides@contoso.test"]);
        var page = PageFor(service);
        var clientInfo = OpenedByTheOpener(noCircuitAddress);
        DelegationReportPageAuthorization.Answer(page, AnswerOf("allowed"),
            () => Task.FromException<AuthenticationState>(new InvalidOperationException("the circuit's state could not be read")),
            clientInfo);

        await Call(page, "RunReport");

        Assert.Equal(Page.PermissionUnreadable, Field<DelegationReportResult>(page, "result")!.Error);
        Assert.Equal(0, service.SessionsOpened);
        var row = Assert.Single(AuditRows(_temp.Path));
        Assert.Equal("Authorization", Text(row, "refusedAt"));
        Assert.Equal("Unknown", Text(row, "user"));
        Assert.Equal(noCircuitAddress ? "Unknown" : ClickActorCases.CircuitAddress, Text(row, "ip"));
    }

    // A refusal is on the page before the account's name is read: whatever the name read does, it cannot hold the
    // refusal off the page. The name read sees the refusal already shown.
    [Theory]
    [InlineData("denied")]
    [InlineData("unreadable")]
    public async Task ARefusedReport_IsShownBeforeTheAccountsNameIsRead(string ask)
    {
        var service = Build(cloudTrustees: ["both.sides@contoso.test"]);
        var page = PageFor(service);
        string? shownAtTheNameRead = "(the name was never read)";
        var reads = 0;
        var clicker = new System.Security.Claims.ClaimsPrincipal(new ObservedNameIdentity(ClickActorCases.Clicker, () =>
        {
            if (reads++ == 0)
                shownAtTheNameRead = Field<DelegationReportResult>(page, "result")?.Error;
        }));
        DelegationReportPageAuthorization.Answer(page, AnswerOf(ask),
            () => Task.FromResult(new AuthenticationState(clicker)), OpenedByTheOpener(noCircuitAddress: false));

        await Call(page, "RunReport");

        var refusal = ask == "denied" ? Page.ReportDenied : Page.PermissionUnreadable;
        Assert.Equal(refusal, shownAtTheNameRead);
        Assert.Equal(ClickActorCases.RowUser(ClickActorCases.Clicker), Text(Assert.Single(AuditRows(_temp.Path)), "user"));
    }

    /// <summary>A signed-in account named <paramref name="name"/>, which runs <paramref name="atRead"/> whenever its name is read.</summary>
    private sealed class ObservedNameIdentity(string name, Action atRead) : System.Security.Claims.ClaimsIdentity(
        [new System.Security.Claims.Claim(System.Security.Claims.ClaimTypes.PrimarySid, ClickActorCases.ClickerSid)], "test")
    {
        public override string? Name
        {
            get
            {
                atRead();
                return name;
            }
        }
    }

    private Page PageFor(DelegationReportService service)
    {
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["Audit:LogRoot"] = _temp.Path }).Build();
        var log = new JsonlLogService(config, NullLogger<JsonlLogService>.Instance);
        var page = new Page();
        Set(page, "DelegationService", service);
        Set(page, "Progress", new RecordingProgress());
        Set(page, "Audit", new AuditService(log, new OperationTraceService(config, log)));
        SetField(page, "emailAddress", Mailbox);
        return page;
    }

    /// <summary>The mailboxes the stand-in Exchange Online was asked about, by any of the report's reads, in order.</summary>
    private ConcurrentQueue<string> CloudReads { get; } = new();

    private static PSObject Row(string user, bool deny = false, bool inherited = false, string? inheritanceType = null, string extendedRight = "Send-As")
    {
        var row = new PSObject();
        row.Properties.Add(new PSNoteProperty("User", user));
        row.Properties.Add(new PSNoteProperty("Deny", deny));
        row.Properties.Add(new PSNoteProperty("IsInherited", inherited));
        row.Properties.Add(new PSNoteProperty("ExtendedRights", new[] { extendedRight }));
        if (inheritanceType is not null)
            row.Properties.Add(new PSNoteProperty("InheritanceType", inheritanceType));
        return row;
    }

    /// <param name="mailbox">
    /// What Exchange Online and Microsoft Graph say of the mailbox: "synced" (bound to <see cref="_account"/> by its SID),
    /// "no sid" (synced, Graph reports no on-premises SID), "cloud only", or "lookup fails" (Exchange Online cannot be asked).
    /// </param>
    /// <param name="configReadsAnswered">When set, the reads of this module's configuration after the first so many fail.</param>
    private StandInService Build(string[] cloudTrustees, int? ownSecret = OwnSecret,
        string? serverUri = "https://exchange.contoso.test/PowerShell/", string mailbox = "synced", int? configReadsAnswered = null,
        string[]? cloudDenied = null, string? cloudConnectFailure = null)
    {
        var settings = new Dictionary<string, string?>
        {
            ["Audit:LogRoot"] = _temp.Path,
            ["ExchangeOnline:AppId"] = "11111111-1111-1111-1111-111111111111",
            ["ExchangeOnline:Organization"] = "contoso.onmicrosoft.com",
            ["Delinea:SecretServerUrl"] = "https://vault.invalid",
            ["OperationTrace:Enabled"] = "false",
        };
        if (serverUri is not null)
            settings["OnPremExchange:ServerUri"] = serverUri;
        var config = new ConfigurationBuilder().AddInMemoryCollection(settings).Build();

        var environment = Substitute.For<IWebHostEnvironment>();
        environment.ContentRootPath.Returns(_temp.Path);
        var store = TestConfigStore.Create(_temp.Path);
        var catalog = new ModuleCatalog();
        var moduleConfig = new ModuleConfigService(catalog, environment, new ModuleConfigRepository(store), NullLogger<ModuleConfigService>.Instance);
        moduleConfig.SaveModuleConfig("MailboxPermissions", new Dictionary<string, string>
        {
            ["DelineaSecretId"] = MailboxPermissionsSecret.ToString(System.Globalization.CultureInfo.InvariantCulture),
        });
        _moduleConfig = moduleConfig;
        moduleConfig.SaveModuleConfig(DelegationReportService.ModuleId, ownSecret is { } id
            ? new Dictionary<string, string> { ["DelineaSecretId"] = id.ToString(System.Globalization.CultureInfo.InvariantCulture) }
            : []);
        var enablement = new ModuleEnablementService(catalog, environment, moduleConfig, new ModuleEnablementRepository(store), config,
            NullLogger<ModuleEnablementService>.Instance);
        enablement.SaveEnablement(new Dictionary<string, bool> { ["ExchangeOnline"] = true });

        var trace = new OperationTraceService(config, new JsonlLogService(config, NullLogger<JsonlLogService>.Instance));
        var pool = new ExoConnectionPool(config, moduleConfig, enablement, NullLogger<ExoConnectionPool>.Instance, trace, (_, generation, _) =>
        {
            if (cloudConnectFailure is not null)
                throw new InvalidOperationException(cloudConnectFailure);
            var state = InitialSessionState.CreateDefault2();
            state.Variables.Add(new SessionStateVariableEntry("CloudTrustees", cloudTrustees, null));
            state.Variables.Add(new SessionStateVariableEntry("CloudReads", CloudReads, null));
            state.Variables.Add(new SessionStateVariableEntry("CloudDenied", cloudDenied ?? [], null));
            state.Commands.Add(new SessionStateFunctionEntry("Disconnect-ExchangeOnline",
                "[CmdletBinding()] param([string] $ConnectionId, [switch] $Confirm)"));
            state.Commands.Add(new SessionStateFunctionEntry("Get-MailboxPermission", """
                [CmdletBinding()] param([string] $Identity)
                $CloudReads.Enqueue("$Identity")
                @()
                """));
            state.Commands.Add(new SessionStateFunctionEntry("Get-RecipientPermission", """
                [CmdletBinding()] param([string] $Identity)
                $CloudReads.Enqueue("$Identity")
                foreach ($trustee in $CloudTrustees) {
                    [pscustomobject]@{ Trustee = $trustee; AccessRights = 'SendAs'; AccessControlType = $(if ($CloudDenied -contains $trustee) { 'Deny' } else { 'Allow' }) }
                }
                [pscustomobject]@{ Trustee = 'NT AUTHORITY\SELF'; AccessRights = 'SendAs' }
                """));
            state.Commands.Add(new SessionStateFunctionEntry("Get-MailboxFolderStatistics", """
                [CmdletBinding()] param([string] $Identity, [string] $FolderScope)
                [pscustomobject]@{ Name = 'Calendar'; FolderType = 'Calendar' }
                """));
            state.Commands.Add(new SessionStateFunctionEntry("Get-MailboxFolderPermission", """
                [CmdletBinding()] param([string] $Identity)
                @()
                """));
            var runspace = RunspaceFactory.CreateRunspace(state);
            runspace.Open();
            var ps = System.Management.Automation.PowerShell.Create();
            ps.Runspace = runspace;
            return new PooledRunspace(runspace, ps, generation, "test-connection");
        });
        _pools.Add(pool);

        var http = Substitute.For<IHttpClientFactory>();
        http.CreateClient(Arg.Any<string>()).Returns(_ => new HttpClient(_vault, disposeHandler: false));
        var extendedLog = new ExtendedLogService(config, environment, new AppSettingRepository(store), NullLogger<ExtendedLogService>.Instance);
        _logs.Add(extendedLog);
        var delinea = new DelineaService(http, TestVault.From(config), NullLogger<DelineaService>.Instance, extendedLog, trace, _ => ("fixture-client", "fixture-key"))
        {
            CredentialWindow = TimeSpan.Zero,
        };
        // The module's configuration as the credential service reads it, over the same store: a test may make its later reads fail.
        var credentialStore = new AnswersOnlySoManyReadsStore(store);
        var credentialConfig = new ModuleConfigService(catalog, environment, new ModuleConfigRepository(credentialStore), NullLogger<ModuleConfigService>.Instance);
        if (configReadsAnswered is { } answered)
            credentialStore.AnswerOnly(answered);
        var credentials = new ModuleCredentialService(credentialConfig, delinea, NullLogger<ModuleCredentialService>.Instance);

        // The production binder over its stand-ins: Exchange Online answers for the mailbox, Graph reports the SID of the
        // account in the stand-in forest, and the directory-read credential and the catalog are the harness's.
        var resolver = ExchangeWriteHarness.ExchangeKnows("nobody@contoso.test", "nobody@contoso.test", Guid.NewGuid());
        switch (mailbox)
        {
            case "lookup fails":
                resolver.ResolveRecipientAsync(Mailbox).Returns(Task.FromException<ResolvedRecipient?>(
                    new InvalidOperationException("Exchange Online did not answer for the stand-in")));
                break;
            default:
                resolver.ResolveRecipientAsync(Mailbox).Returns(new ResolvedRecipient(Mailbox, "ext-" + Mailbox, "UserMailbox",
                    ExistsOnPrem: mailbox != "cloud only", ExchangeGuid: MailboxGuid, RecipientGuid: MailboxRecipient));
                break;
        }
        if (mailbox == "synced")
            _h.GraphSids["ext-" + Mailbox] = _account.Sid;
        else if (mailbox == "no sid")
            _h.GraphSids["ext-" + Mailbox] = null;
        _resolver = resolver;
        var validator = _h.ProtectedValidator(resolver, new ProtectedPrincipalConfig());

        return new StandInService(pool, delinea, config, credentials, trace, validator, AccountGuid);
    }

    /// <summary>The real service, its on-premises session the stand-ins': the only seams replaced are the runspace and the connect.</summary>
    private sealed class StandInService(ExoConnectionPool pool, DelineaService delinea, IConfiguration config, ModuleCredentialService credentials,
        OperationTraceService trace, PermissionValidator validator, string knownAccount)
        : DelegationReportService(pool, delinea, NullLogger<DelegationReportService>.Instance, config, credentials, trace, validator)
    {
        private int _sessionsOpened;

        /// <summary>The rows the stand-in <c>Get-ADPermission</c> answers with for the bound account.</summary>
        public List<PSObject> AdRows { get; } = [];

        /// <summary>How many accounts the stand-in <c>Get-User</c> answers with for the bound account, without an error: one unless told otherwise.</summary>
        public int AccountsAnswered { get; set; } = 1;

        /// <summary>When set, <c>Get-ADPermission</c> fails with it.</summary>
        public string? AdReadFailure { get; set; }

        /// <summary>The identities <c>Get-ADPermission</c> was piped, in order.</summary>
        public ConcurrentQueue<string> AccountsRead { get; } = new();

        public int SessionsOpened => Volatile.Read(ref _sessionsOpened);

        /// <summary>When set, runs while the report waits for its on-premises slot - before the slot is held.</summary>
        public Action? WhileWaitingForTheSlot { get; set; }

        internal override Task<T> OnPremThrottledAsync<T>(Func<Task<T>> operation)
        {
            WhileWaitingForTheSlot?.Invoke();
            return base.OnPremThrottledAsync(operation);
        }

        internal override Runspace CreateOnPremRunspace()
        {
            Interlocked.Increment(ref _sessionsOpened);
            return RunspaceFactory.CreateRunspace(InitialSessionState.CreateDefault2());
        }

        protected override void ConnectOnPrem(System.Management.Automation.PowerShell ps, string username, string password, string domain,
            int maxRetries = 3, CancellationToken cancellationToken = default)
        {
            ps.Runspace.SessionStateProxy.SetVariable("AdRows", AdRows.ToArray());
            ps.Runspace.SessionStateProxy.SetVariable("ReadFailure", AdReadFailure);
            ps.Runspace.SessionStateProxy.SetVariable("AccountsRead", AccountsRead);
            ps.Runspace.SessionStateProxy.SetVariable("KnownAccount", knownAccount);
            ps.Runspace.SessionStateProxy.SetVariable("AccountsAnswered", AccountsAnswered);
            ps.AddScript("""
                function global:Invoke-Command {
                    [CmdletBinding()] param($Session, [scriptblock] $ScriptBlock, [object[]] $ArgumentList)
                    & $ScriptBlock @ArgumentList
                }
                function global:Get-User {
                    [CmdletBinding()] param([Parameter(Position = 0)] $Identity)
                    if ("$Identity" -ne $KnownAccount) { Write-Error "The operation couldn't be performed because object '$Identity' couldn't be found on 'stand-in'."; return }
                    for ($i = 0; $i -lt $AccountsAnswered; $i++) { [pscustomobject]@{ Identity = "$Identity" } }
                }
                function global:Get-ADPermission {
                    [CmdletBinding()] param([Parameter(ValueFromPipelineByPropertyName)] $Identity, $User)
                    process {
                        $AccountsRead.Enqueue("$Identity")
                        if ($ReadFailure) { throw $ReadFailure }
                        $AdRows
                    }
                }
                function global:Remove-PSSession { param($Session) }
                $global:onpremSession = 'stand-in-session'
                """).Invoke();
            ps.Commands.Clear();
        }
    }

    /// <summary>The vault: answers the token request, and every secret request with a credential, recording the secret asked for.</summary>
    private sealed class RecordingVault : HttpMessageHandler
    {
        private readonly ConcurrentQueue<int> _secrets = new();

        public IReadOnlyList<int> SecretsRequested => [.. _secrets];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path.EndsWith("/oauth2/token", StringComparison.Ordinal))
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("""{"access_token":"test-token","expires_in":3600}""") });

            _secrets.Enqueue(int.Parse(path[(path.LastIndexOf('/') + 1)..], System.Globalization.CultureInfo.InvariantCulture));
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("""{"items":[{"fieldName":"Username","itemValue":"svc-report"},{"fieldName":"Password","itemValue":"not-a-secret"},{"fieldName":"Domain","itemValue":"CONTOSO"}]}"""),
            });
        }
    }
}
