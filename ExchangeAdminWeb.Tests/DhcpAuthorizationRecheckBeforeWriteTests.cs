using System.Management.Automation.Runspaces;
using System.Reflection;
using ExchangeAdminWeb.Services;
using Microsoft.Extensions.Logging.Abstractions;
using static ExchangeAdminWeb.Tests.RecheckBeforeWriteHarness;
using Page = ExchangeAdminWeb.Components.Pages.DhcpAuthorization;

namespace ExchangeAdminWeb.Tests;

/// <summary>
/// A DHCP server's authorization and deauthorization ask the operator's permission again as the last thing awaited
/// before the change is issued - after the Enterprise Admin credential, the session and the domain controller's
/// discovery: an operator whose permission goes while the domain controller is being found issues nothing and is
/// refused as an operator without it is; one whose permission cannot be read then is refused in the shared piece's words.
/// </summary>
/// <remarks>
/// The compiled page's handlers, driven by reflection over the real <see cref="DhcpAuthorizationService"/>, a stand-in
/// vault, and a local runspace whose Import-Module, Get-ADDomainController, Invoke-Command and Get-DhcpServerInDC are
/// stand-in functions. No directory, no vault, no remote command.
/// </remarks>
public sealed class DhcpAuthorizationRecheckBeforeWriteTests : IDisposable
{
    private const BindingFlags PrivateInstance = BindingFlags.Instance | BindingFlags.NonPublic;
    private const string Policy = "DhcpAuthorization";
    private const string Server = "dhcp01.example.test";
    private const string Address = "10.0.0.67";
    private const string Discovery = "discover";

    private readonly RecheckBeforeWriteHarness _h = new();
    private readonly CancellableVaultCredentials _vault = new("DhcpAuthorization") { WaitsAtSecretRequest = int.MaxValue };

    public void Dispose()
    {
        _vault.Dispose();
        _h.Dispose();
    }

    /// <summary>Run while the domain controller is being discovered: where a test withdraws the permission.</summary>
    private Action? _duringDiscovery;

    /// <summary>The discovery names nobody and the domain's list holds only a read-only controller.</summary>
    private bool _noWritableController;

    public static TheoryData<string, bool> ChangesAndWithdrawals()
    {
        var data = new TheoryData<string, bool>();
        foreach (var change in new[] { "Authorize", "Deauthorize" })
        {
            data.Add(change, false);
            data.Add(change, true);
        }

        return data;
    }

    public static TheoryData<string> Changes() => new() { "Authorize", "Deauthorize" };

    [Theory]
    [MemberData(nameof(ChangesAndWithdrawals))]
    public async Task PermissionWithdrawnWhileTheDomainControllerWasFound_IssuesNothing_AndRecordsTheRefusal(string change, bool byRevokingTheCircuit)
    {
        var page = PageFor();
        _duringDiscovery = () => _h.Withdraw(byRevokingTheCircuit);

        await Run(page, change);

        Assert.Equal([$"ask {Policy}", Discovery, $"ask {Policy}"], _h.Sequence);

        var row = Assert.Single(_h.AuditRows());
        Assert.Equal($"DHCP_{change}", Text(row, "action"));
        Assert.Equal("Failed", Text(row, "result"));
        Assert.Equal($"{Server} ({Address})", Text(row, "target"));
        Assert.Equal(Ticket, Text(row, "ticket"));
        Assert.Equal("Authorization denied", Text(row, "error"));
        AssertRefusalRow(row, "Authorization", foundAtRecheck: true);

        var shown = Shown(page);
        Assert.False(shown.Success);
        Assert.Equal("Authorization denied.", shown.Message);
        Assert.Equal(0, _h.AdminNotifications());
    }

    // The circuit's own revocation mark is set while the domain controller is found, and the operator the circuit holds
    // still passes the policy: only a page and a service that read the circuit's mark refuse. Nothing is issued.
    [Theory]
    [MemberData(nameof(Changes))]
    public async Task TheCircuitMarkedRevokedWhileTheDomainControllerWasFound_IssuesNothing_WhileTheOperatorStillPasses(string change)
    {
        var page = PageFor();
        _duringDiscovery = _h.MarkTheCircuitRevoked;

        await Run(page, change);

        Assert.DoesNotContain(_h.Sequence, step => step.StartsWith("Invoke-Command", StringComparison.Ordinal));
        Assert.True(_h.Permitted);

        var row = Assert.Single(_h.AuditRows());
        Assert.Equal($"DHCP_{change}", Text(row, "action"));
        Assert.Equal("Failed", Text(row, "result"));
        Assert.Equal("Authorization denied", Text(row, "error"));
        AssertRefusalRow(row, "Authorization", foundAtRecheck: true);
        Assert.Equal("Authorization denied.", Shown(page).Message);
    }

    [Theory]
    [MemberData(nameof(ChangesAndWithdrawals))]
    public async Task APermissionThatCannotBeRead_IsRefused_IssuesNothing_AndSaysSo(string change, bool atTheServicesAsk)
    {
        var page = PageFor();
        if (atTheServicesAsk)
            _duringDiscovery = () => _h.PermissionStoreUnreadable = true;
        else
            _h.PermissionStoreUnreadable = true;

        await Run(page, change);

        Assert.DoesNotContain(_h.Sequence, step => step.StartsWith("Invoke-Command", StringComparison.Ordinal));
        var row = Assert.Single(_h.AuditRows());
        Assert.Equal($"DHCP_{change}", Text(row, "action"));
        Assert.Equal("Failed", Text(row, "result"));
        Assert.Equal(AuthorizationRecheck.UnreadableNothingWritten, Text(row, "error"));
        AssertRefusalRow(row, "Authorization", foundAtRecheck: atTheServicesAsk);
        var shown = Shown(page);
        Assert.False(shown.Success);
        Assert.Equal(AuthorizationRecheck.UnreadableNothingWritten, shown.Message);
        Assert.Equal(0, _h.AdminNotifications());
    }

    // The page opened under another account and the change refused at its first ask: the refusal row names the account the
    // ask read, not the page-load account; and one that read no usable account says Unknown.
    [Theory]
    [InlineData("Authorize", false)]
    [InlineData("Deauthorize", false)]
    [InlineData("Authorize", true)]
    [InlineData("Deauthorize", true)]
    public async Task ARefusalAtTheFirstAsk_IsRecordedUnderTheAccountTheAskRead(string change, bool readNoAccount)
    {
        var page = PageFor();
        SetField(page, "currentUser", "CONTOSO\\opened-the-page");
        if (readNoAccount)
            _h.SignInWithoutAnAccountSid();
        else
            _h.Permitted = false;

        await Run(page, change);

        var row = Assert.Single(_h.AuditRows());
        Assert.Equal($"DHCP_{change}", Text(row, "action"));
        Assert.Equal("Failed", Text(row, "result"));
        Assert.Equal(readNoAccount ? "Unknown" : "operator", Text(row, "user"));
        Assert.Equal(0, _h.AdminNotifications());
    }

    // ---- every row and mail of a change names the account its first ask read, with that account's address -----------

    // The page opened under one account and the change clicked under another, who is allowed: the row and the mail name the
    // account that clicked.
    [Theory]
    [MemberData(nameof(Changes))]
    public async Task AnAllowedChange_ClickedUnderAnotherAccount_IsRecordedAndMailedUnderTheAccountThatClicked(string change)
    {
        var page = PageFor();
        ClickActorCases.OpenedByAnotherAccount(_h, page);

        await Run(page, change);

        Assert.True(Shown(page).Success, Shown(page).Message);
        Assert.Equal(1, _h.AdminNotifications());
        ClickActorCases.AssertEveryRecordNames(_h, ClickActorCases.Clicker, ClickActorCases.CircuitAddress);
    }

    // With no circuit address, each account with an address of its own: the row, allowed or refused, carries the address
    // of the account that clicked; with no account read, Unknown, never the page-opener's.
    [Theory]
    [InlineData("Authorize", true, false)]
    [InlineData("Deauthorize", true, false)]
    [InlineData("Authorize", false, false)]
    [InlineData("Deauthorize", false, true)]
    public async Task AChangeWithNoCircuitAddress_CarriesTheAddressOfTheAccountItNames(string change, bool allowed, bool readNoAccount)
    {
        var page = PageFor();
        ClickActorCases.OpenedByAnotherAccount(_h, page, noCircuitAddress: true);
        if (readNoAccount)
            _h.SignInWithoutAnAccountSid();
        _h.Permitted = allowed;

        await Run(page, change);

        Assert.Equal(allowed, Shown(page).Success);
        ClickActorCases.AssertEveryRecordNames(_h, readNoAccount ? null : ClickActorCases.Clicker,
            readNoAccount ? "Unknown" : ClickActorCases.ClickerAddress);
    }

    // The service's ask refuses after the circuit came to hold yet another account while the domain controller was found:
    // the refusal is recorded under the account that clicked, with its address.
    [Theory]
    [MemberData(nameof(Changes))]
    public async Task ARefusalAtALaterAsk_AfterTheAccountChangedAgain_IsRecordedUnderTheAccountThatClicked(string change)
    {
        var page = PageFor();
        ClickActorCases.OpenedByAnotherAccount(_h, page, noCircuitAddress: true);
        _duringDiscovery = () => _h.SignInAs(ClickActorCases.Other, ClickActorCases.OtherSid);

        await Run(page, change);

        Assert.DoesNotContain(_h.Sequence, step => step.StartsWith("Invoke-Command", StringComparison.Ordinal));
        AssertRefusalRow(Assert.Single(_h.AuditRows()), "AccountChanged", foundAtRecheck: true);
        ClickActorCases.AssertEveryRecordNames(_h, ClickActorCases.Clicker, ClickActorCases.ClickerAddress);
    }

    // A signed-in account whose name throws when read: the change is issued as it would have been, nothing escapes the
    // handler, and its row and mail name no account rather than the page-opener.
    [Theory]
    [MemberData(nameof(Changes))]
    public async Task AnAccountWhoseNameThrows_ChangesAsItWouldHave_AndNamesNoAccount(string change)
    {
        var page = PageFor();
        ClickActorCases.OpenedByAnotherAccount(_h, page);
        _h.SignInWithANameThatThrows(ClickActorCases.ClickerSid);

        await Run(page, change);

        Assert.True(Shown(page).Success, Shown(page).Message);
        ClickActorCases.AssertEveryRecordNames(_h, null, ClickActorCases.CircuitAddress);
    }

    // The order is the rule: the domain controller is found before the service's ask, and only the change follows it.
    [Theory]
    [MemberData(nameof(Changes))]
    public async Task PermissionHeldThroughout_IsAskedLastBeforeTheChange_AndTheChangeIsIssued(string change)
    {
        var page = PageFor();

        await Run(page, change);

        var cmdlet = change == "Authorize" ? "Add" : "Remove";
        Assert.Equal(
            [$"ask {Policy}", Discovery, $"ask {Policy}", $"Invoke-Command {cmdlet} {Server},{Address}", "Get-DhcpServerInDC"],
            _h.Sequence);

        var row = Assert.Single(_h.AuditRows());
        Assert.Equal($"DHCP_{change}", Text(row, "action"));
        Assert.Equal("Success", Text(row, "result"));
        Assert.False(row.TryGetProperty("refusedAt", out _));
        Assert.True(Shown(page).Success, Shown(page).Message);
        Assert.Equal(1, _h.AdminNotifications());
    }

    // No writable domain controller: the change is refused before the service's ask and before anything is sent, and the
    // row says where it was refused and that nothing was attempted.
    [Theory]
    [MemberData(nameof(Changes))]
    public async Task NoWritableDomainController_IsRefused_SendsNothing_AndRecordsNothingAttempted(string change)
    {
        var page = PageFor();
        _noWritableController = true;

        await Run(page, change);

        Assert.Equal([$"ask {Policy}", Discovery, Discovery], _h.Sequence);
        var row = Assert.Single(_h.AuditRows());
        Assert.Equal($"DHCP_{change}", Text(row, "action"));
        Assert.Equal("Failed", Text(row, "result"));
        Assert.Equal(DhcpAuthorizationService.NoWritableControllerMessage, Text(row, "error"));
        Assert.Equal(DhcpAuthorizationService.ControllerDiscoveryStep, Text(row, "refusedAt"));
        Assert.False(row.GetProperty("mutationAttempted").GetBoolean());
        var shown = Shown(page);
        Assert.False(shown.Success);
        Assert.Equal(DhcpAuthorizationService.NoWritableControllerMessage, shown.Message);
    }

    private static DhcpOperationResult Shown(Page page) =>
        (DhcpOperationResult?)typeof(Page).GetField("operationResult", PrivateInstance)!.GetValue(page)
        ?? throw new InvalidOperationException("the page showed no result");

    private Page PageFor()
    {
        var page = new Page();
        _h.Inject(page, checksPrincipals: false);
        var service = new DhcpAuthorizationService(NullLogger<DhcpAuthorizationService>.Instance, _vault.Service, _vault.ModuleConfig)
        {
            NewRunspace = StandInRunspace,
        };
        SetProperty(page, "DhcpService", service);
        SetField(page, "ticketNumber", Ticket);
        SetField(page, "newDnsName", Server);
        SetField(page, "newIpAddress", Address);
        return page;
    }

    private static Task Run(Page page, string change) => change == "Authorize"
        ? Call(page, "AuthorizeServer")
        : Call(page, "RemoveServer", new DhcpServerEntry { DnsName = Server, IpAddress = Address });

    // A local runspace whose directory and remoting commands are stand-ins that say, in the harness's ordered record,
    // that they ran. Plain functions: nothing is imported and nothing leaves the process.
    private Runspace StandInRunspace()
    {
        var state = InitialSessionState.CreateDefault();
        state.Variables.Add(new SessionStateVariableEntry("note", (Action<string>)Note, "the test's ordered record"));
        state.Variables.Add(new SessionStateVariableEntry("PSModuleAutoloadingPreference", "None", "nothing is loaded by a command's name"));
        state.Commands.Add(new SessionStateFunctionEntry("Import-Module", "param($Name, $ErrorAction)"));
        state.Variables.Add(new SessionStateVariableEntry("noWritableController", _noWritableController, "only read-only controllers answer"));
        state.Commands.Add(new SessionStateFunctionEntry("Get-ADDomainController", """
            param($Discover, $Writable, $Service, $Filter, $Credential, $ErrorAction)
            $note.Invoke('discover')
            if ($Discover -and $Credential) { throw 'Parameter set cannot be resolved using the specified named parameters.' }
            if ($noWritableController) {
                if (-not $Discover) { [pscustomobject]@{ HostName = 'rodc01.example.test'; IsReadOnly = $true } }
                return
            }
            [pscustomobject]@{ HostName = 'dc01.example.test' }
            """));
        state.Commands.Add(new SessionStateFunctionEntry("Invoke-Command", """
            param($ComputerName, $Credential, $ScriptBlock, $ArgumentList)
            $cmdlet = if ("$ScriptBlock" -match 'Add-DhcpServerInDC') { 'Add' } elseif ("$ScriptBlock" -match 'Remove-DhcpServerInDC') { 'Remove' } else { '?' }
            $note.Invoke("Invoke-Command $cmdlet $($ArgumentList -join ',')")
            """));
        state.Commands.Add(new SessionStateFunctionEntry("Get-DhcpServerInDC", """
            param($ErrorAction)
            $note.Invoke('Get-DhcpServerInDC')
            """));
        return RunspaceFactory.CreateRunspace(state);
    }

    private void Note(string step)
    {
        _h.Sequence.Add(step);
        if (step == Discovery)
            _duringDiscovery?.Invoke();
    }
}
