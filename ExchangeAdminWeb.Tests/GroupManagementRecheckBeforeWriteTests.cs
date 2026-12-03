using System.Management.Automation.Runspaces;
using System.Reflection;
using System.Security.Claims;
using ExchangeAdminWeb.Services;
using Microsoft.AspNetCore.Components.Rendering;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using static ExchangeAdminWeb.Tests.RecheckBeforeWriteHarness;
using Page = ExchangeAdminWeb.Components.Pages.GroupManagement;

namespace ExchangeAdminWeb.Tests;

/// <summary>
/// Each AD Group Management write - a member's add and removal, one at a time or in a batch - asks the operator's
/// permission again as the last thing the service awaits before the write is sent: after the member and the group have
/// been resolved and put through the protection checks, the session opened and the membership read. An operator whose
/// permission goes in that time writes nothing and is refused as an operator without it is; one whose permission cannot
/// be read is refused in the shared piece's words; a protected group's servicer grant is decided again there. A batch
/// asks before each member's write, and a refusal part-way stops the rest and says what was written. The write and its
/// read-back are bound to the group's objectGUID: a group renamed meanwhile is written, and a removal is believed only
/// from a group that was read.
/// </summary>
/// <remarks>
/// The compiled page's handlers, driven by reflection over the real <see cref="GroupManagementService"/> write paths, with
/// the member and the group resolved by stand-ins, a scripted protection check, the real servicer decisions over a
/// stand-in store and a local PowerShell session standing in for the directory. What the administrator is shown is read
/// from the page's rendered markup, and the renderer's own check of the tree is made.
/// </remarks>
public sealed class GroupManagementRecheckBeforeWriteTests : IDisposable
{
    // Each ask asks the module's permission, then the permission that writes to the directory.
    private const string Policy = "GroupManagement";
    private const string WritePolicy = "GroupManagementOnPrem";
    private const string GroupDn = "CN=Finance Team,OU=Groups,DC=contoso,DC=test";
    private const string RenamedGroupDn = "CN=Finance Team Renamed,OU=Groups,DC=contoso,DC=test";
    private const string ProtectedGroupRefusal = "This group is a protected principal and its membership cannot be changed. Operation not permitted.";

    private const string RenamedMemberDn = "CN=Jo Doe Renamed,OU=Users,DC=contoso,DC=test";

    private static readonly Guid GroupGuid = Guid.Parse("6c1f3e2a-4b5d-4e6f-8a9b-0c1d2e3f4a5b");

    // A principal that takes another's name once that one is renamed.
    private static readonly Guid NameTaker = Guid.Parse("0a1b2c3d-0000-4000-8000-0000000000bb");

    private static readonly GroupInfo Finance = new()
    {
        Name = "Finance Team",
        Email = "finance@contoso.test",
        Identity = GroupDn,
        SamAccountName = "fin-team",
        ManagedBy = "",
    };

    // The same group naming a manager, whom a change is summarised to; looking the manager up asks for this credential.
    private static readonly GroupInfo ManagedFinance = new()
    {
        Name = Finance.Name,
        Email = Finance.Email,
        Identity = Finance.Identity,
        SamAccountName = Finance.SamAccountName,
        ManagedBy = "CN=Group Owner,OU=Users,DC=contoso,DC=test",
    };

    private const string GroupManagerLookup = "on-prem AD group manager lookup";

    private static readonly (string Mail, string Name, string Dn, string Guid)[] People =
    [
        ("jo.doe@contoso.test", "Jo Doe", "CN=Jo Doe,OU=Users,DC=contoso,DC=test", "0a1b2c3d-0000-4000-8000-000000000001"),
        ("al.roe@contoso.test", "Al Roe", "CN=Al Roe,OU=Users,DC=contoso,DC=test", "0a1b2c3d-0000-4000-8000-000000000002"),
        ("mo.poe@contoso.test", "Mo Poe", "CN=Mo Poe,OU=Users,DC=contoso,DC=test", "0a1b2c3d-0000-4000-8000-000000000003"),
    ];

    // A group that can be nested: it has no mail, which is how the stand-in resolver tells a group from a user.
    private static readonly (string Mail, string Name, string Dn, string Guid) Nested =
        ("", "Ops Team", "CN=Ops Team,OU=Groups,DC=contoso,DC=test", "0a1b2c3d-0000-4000-8000-0000000000aa");

    private static readonly (string Mail, string Name, string Dn, string Guid)[] Everyone = [.. People, Nested];

    private readonly RecheckBeforeWriteHarness _h = new();
    private readonly GraphVaultHarness _vault = new();
    private readonly MembershipDirectoryStandIn _dir = new();
    private readonly StandInProtection _protection;
    private readonly StandInGroups _service;

    public GroupManagementRecheckBeforeWriteTests()
    {
        _protection = new StandInProtection(_vault);
        _service = new StandInGroups(_protection, _h.Servicers, _dir);
        _dir.Add(GroupGuid, GroupDn, isGroup: true);
        foreach (var person in Everyone)
            _dir.Add(Guid.Parse(person.Guid), person.Dn, isGroup: person.Mail.Length == 0);
        _dir.Seen += _h.Sequence.Add;
    }

    private static Guid Id(int person) => Guid.Parse(People[person].Guid);

    public void Dispose()
    {
        _h.Dispose();
        _vault.Dispose();
    }

    public static TheoryData<string, bool> WritesAndWithdrawals() => new()
    {
        { "Add", false }, { "Add", true }, { "Remove", false }, { "Remove", true },
    };

    public static TheoryData<string> Writes() => new() { "Add", "Remove" };

    // The page opened under another account and the click - one member or a batch - refused at its first ask: the
    // refusal row names the account the ask read, not the page-load account; one that read no usable account says
    // Unknown.
    [Theory]
    [InlineData("Add", false, false)]
    [InlineData("Remove", false, false)]
    [InlineData("Add", true, false)]
    [InlineData("Remove", true, false)]
    [InlineData("Add", false, true)]
    [InlineData("Add", true, true)]
    public async Task ARefusalAtTheFirstAsk_IsRecordedUnderTheAccountTheAskRead(string write, bool batch, bool readNoAccount)
    {
        var page = batch ? BatchPageFor(write) : PageFor(write);
        SetField(page, "currentUser", "CONTOSO\\opened-the-page");
        if (readNoAccount)
            _h.SignInWithoutAnAccountSid();
        else
            _h.Permitted = false;

        await (batch ? RunBatch(page, write) : Run(page, write));

        Assert.DoesNotContain(MembershipDirectoryStandIn.WriteCall, _dir.Calls);
        var row = Assert.Single(_h.AuditRows());
        Assert.Equal(batch ? BatchActionOf(write) : ActionOf(write), Text(row, "action"));
        AssertRefusalRow(row, "Authorization", foundAtRecheck: false);
        Assert.Equal(readNoAccount ? "Unknown" : "operator", Text(row, "user"));
        Assert.Equal(0, _h.AdminNotifications());
    }

    // The batch's first ask granted, and the circuit then comes to hold another account - or is revoked - before the
    // first member's ask: that refusal is a re-ask's, so the member's row is recorded as the batch's own row is, under
    // the account the batch's first ask read, never under the account read at the re-ask nor as Unknown.
    [Theory]
    [InlineData("Add", false)]
    [InlineData("Remove", false)]
    [InlineData("Add", true)]
    [InlineData("Remove", true)]
    public async Task ABatchGranted_WhoseAccountChangesBeforeTheFirstMembersAsk_RecordsBothRowsUnderTheBatchsAccount(string write, bool byRevokingTheCircuit)
    {
        var page = BatchPageFor(write);
        SetField(page, "currentUser", Operator);
        // Each ask asks two policies: the second is the batch's last, once it has read the operator.
        var asks = 0;
        _h.OnEachAsk = () =>
        {
            if (++asks != 2)
                return;
            if (byRevokingTheCircuit)
                _h.RevokeTheCircuit();
            else
                _h.SignInAs("CONTOSO\\someone-else", "S-1-5-21-1000-2000-3000-4004");
        };

        await RunBatch(page, write);

        Assert.DoesNotContain(MembershipDirectoryStandIn.WriteCall, _dir.Calls);
        var rows = _h.AuditRows();
        var member = rows.Single(r => Text(r, "action") == ActionOf(write));
        var batch = rows.Single(r => Text(r, "action") == BatchActionOf(write));
        Assert.Equal(byRevokingTheCircuit ? "Authorization" : WriteRefusal.AccountChangedStep, Text(member, "refusedAt"));
        Assert.Equal("operator", Text(member, "user"));
        Assert.Equal("operator", Text(batch, "user"));
    }

    // ---- every row and mail of a click names the account its first ask read, with that account's address -----------

    public static TheoryData<string, bool> WritesSingleAndBatch() => new()
    {
        { "Add", false }, { "Remove", false }, { "Add", true }, { "Remove", true },
    };

    // The page opened under one account and the click - one member of a managed group, or a batch - made under another,
    // who is allowed: every row, the administrators' mail and the manager's summary name the account that clicked.
    [Theory]
    [MemberData(nameof(WritesSingleAndBatch))]
    public async Task AnAllowedWrite_ClickedUnderAnotherAccount_IsRecordedAndMailedUnderTheAccountThatClicked(string write, bool batch)
    {
        var page = batch ? BatchPageFor(write) : PageFor(write);
        SetField(page, "selectedGroup", ManagedFinance);
        TheManagerHasAMailbox();
        ClickActorCases.OpenedByAnotherAccount(_h, page);

        await (batch ? RunBatch(page, write) : Run(page, write));

        Assert.Equal(batch ? People.Length : 1, _dir.Calls.Count(call => call == MembershipDirectoryStandIn.WriteCall));
        Assert.Equal(1, _h.AdminNotifications());
        ClickActorCases.AssertEveryRecordNames(_h, ClickActorCases.Clicker, ClickActorCases.CircuitAddress);
        AssertEveryManagerSummaryNames(ClickActorCases.Clicker, ClickActorCases.CircuitAddress);
    }

    // With no circuit address, each account with an address of its own: the click's rows, allowed or refused, carry the
    // address of the account that clicked; with no account read, Unknown, never the page-opener's.
    [Theory]
    [InlineData("Add", false, true, false)]
    [InlineData("Remove", false, false, false)]
    [InlineData("Add", true, true, false)]
    [InlineData("Remove", true, false, false)]
    [InlineData("Remove", false, false, true)]
    [InlineData("Add", true, false, true)]
    public async Task AWriteWithNoCircuitAddress_CarriesTheAddressOfTheAccountItNames(string write, bool batch, bool allowed, bool readNoAccount)
    {
        var page = batch ? BatchPageFor(write) : PageFor(write);
        ClickActorCases.OpenedByAnotherAccount(_h, page, noCircuitAddress: true);
        if (readNoAccount)
            _h.SignInWithoutAnAccountSid();
        _h.Permitted = allowed;

        await (batch ? RunBatch(page, write) : Run(page, write));

        Assert.Equal(allowed, _dir.Calls.Contains(MembershipDirectoryStandIn.WriteCall));
        ClickActorCases.AssertEveryRecordNames(_h, readNoAccount ? null : ClickActorCases.Clicker,
            readNoAccount ? "Unknown" : ClickActorCases.ClickerAddress);
    }

    // A later ask of the click refuses after the circuit came to hold yet another account - the service's ask before a
    // single write, or a batch member's own ask - or after the circuit was revoked: every row of the click, the batch's
    // included, names the account that clicked, with its address.
    [Theory]
    [InlineData("Add", false, false)]
    [InlineData("Remove", false, true)]
    [InlineData("Add", true, false)]
    [InlineData("Remove", true, false)]
    [InlineData("Add", true, true)]
    public async Task ARefusalAtALaterAsk_AfterTheAccountChangedAgain_IsRecordedUnderTheAccountThatClicked(string write, bool batch, bool byRevokingTheCircuit)
    {
        var page = batch ? BatchPageFor(write) : PageFor(write);
        ClickActorCases.OpenedByAnotherAccount(_h, page, noCircuitAddress: true);
        Action change = byRevokingTheCircuit ? _h.RevokeTheCircuit : () => _h.SignInAs(ClickActorCases.Other, ClickActorCases.OtherSid);
        if (batch)
        {
            // Each ask asks two policies: the second is the batch's last, once it has read the operator.
            var asks = 0;
            _h.OnEachAsk = () =>
            {
                if (++asks == 2)
                    change();
            };
        }
        else
        {
            AtTheMembershipRead(1, change);
        }

        await (batch ? RunBatch(page, write) : Run(page, write));

        Assert.DoesNotContain(MembershipDirectoryStandIn.WriteCall, _dir.Calls);
        var refused = _h.AuditRows().Single(r => Text(r, "action") == ActionOf(write));
        AssertRefusalRow(refused, byRevokingTheCircuit ? "Authorization" : WriteRefusal.AccountChangedStep, foundAtRecheck: true);
        if (batch)
            Assert.Single(_h.AuditRows(), r => Text(r, "action") == BatchActionOf(write));
        ClickActorCases.AssertEveryRecordNames(_h, ClickActorCases.Clicker, ClickActorCases.ClickerAddress);
    }

    // A signed-in account whose name throws when read: the write is made as it would have been, nothing escapes the
    // handler, and its rows and mail name no account rather than the page-opener.
    [Theory]
    [MemberData(nameof(WritesSingleAndBatch))]
    public async Task AnAccountWhoseNameThrows_WritesAsItWouldHave_AndNamesNoAccount(string write, bool batch)
    {
        var page = batch ? BatchPageFor(write) : PageFor(write);
        ClickActorCases.OpenedByAnotherAccount(_h, page);
        _h.SignInWithANameThatThrows(ClickActorCases.ClickerSid);

        await (batch ? RunBatch(page, write) : Run(page, write));

        Assert.Equal(batch ? People.Length : 1, _dir.Calls.Count(call => call == MembershipDirectoryStandIn.WriteCall));
        ClickActorCases.AssertEveryRecordNames(_h, null, ClickActorCases.CircuitAddress);
    }

    private const string ManagerMail = "group.owner@contoso.test";

    // The manager ManagedFinance names, in the directory as a user with a mailbox, so the change summary has a recipient;
    // the summary's send is taken as delivered.
    private void TheManagerHasAMailbox()
    {
        var manager = Guid.Parse("0a1b2c3d-0000-4000-8000-0000000000cc");
        _dir.Add(manager, ManagedFinance.ManagedBy);
        _dir.AddMailbox(manager, ManagerMail, "Group Owner");
        _h.Email.SendModuleNotificationAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<bool>(),
                Arg.Any<string>(), Arg.Any<IReadOnlyDictionary<string, string>>(), Arg.Any<string?>(), Arg.Any<bool>())
            .Returns(Task.FromResult(new NotificationDispatch(1, 1, null)));
    }

    // Exactly one summary went to the group's manager, and it names the account and the address given.
    private void AssertEveryManagerSummaryNames(string account, string address)
    {
        var mail = Assert.Single(NSubstitute.SubstituteExtensions.ReceivedCalls(_h.Email),
            call => call.GetMethodInfo().Name == nameof(EmailService.SendModuleNotificationAsync));
        Assert.Equal(ManagerMail, mail.GetArguments()[0]);
        Assert.Equal(account, mail.GetArguments()[1]);
        Assert.Equal(address, mail.GetArguments()[2]);
    }

    // ---- one member ------------------------------------------------------------------------------------------------

    // The permission goes once the member and the group have been checked and the membership read - the last thing
    // before the write - and nothing is written: the refusal an operator without the permission gets, marked as found
    // at the re-check, on the rendered page, with no mail.
    [Theory]
    [MemberData(nameof(WritesAndWithdrawals))]
    public async Task PermissionWithdrawnAfterTheEarlierChecks_WritesNothing_AndRecordsTheRefusal(string write, bool byRevokingTheCircuit)
    {
        var page = PageFor(write);
        AtTheMembershipRead(1, () => _h.Withdraw(byRevokingTheCircuit));

        await Run(page, write);

        Assert.DoesNotContain(MembershipDirectoryStandIn.WriteCall, _dir.Calls);
        Assert.Equal(2, _h.Asked.Count(asked => asked == Policy));
        var row = Assert.Single(_h.AuditRows());
        Assert.Equal(ActionOf(write), Text(row, "action"));
        Assert.Equal("Failed", Text(row, "result"));
        Assert.Equal(Ticket, Text(row, "ticket"));
        Assert.Equal("Authorization denied", Text(row, "error"));
        AssertRefusalRow(row, "Authorization", foundAtRecheck: true);
        Assert.Contains("Authorization denied.", RenderedText(page), StringComparison.Ordinal);
        Assert.Equal(0, _h.AdminNotifications());
    }

    // The circuit's own revocation mark is set before the write while the operator it holds still passes every policy:
    // only a page and a service that read the circuit's mark refuse.
    [Theory]
    [MemberData(nameof(Writes))]
    public async Task TheCircuitMarkedRevokedAfterTheEarlierChecks_WritesNothing_WhileTheOperatorStillPasses(string write)
    {
        var page = PageFor(write);
        AtTheMembershipRead(1, _h.MarkTheCircuitRevoked);

        await Run(page, write);

        Assert.DoesNotContain(MembershipDirectoryStandIn.WriteCall, _dir.Calls);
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
    [MemberData(nameof(WritesAndWithdrawals))]
    public async Task APermissionThatCannotBeRead_IsRefused_WritesNothing_AndSaysSo(string write, bool atTheServicesAsk)
    {
        var page = PageFor(write);
        if (atTheServicesAsk)
            AtTheMembershipRead(1, () => _h.PermissionStoreUnreadable = true);
        else
            _h.PermissionStoreUnreadable = true;

        await Run(page, write);

        Assert.DoesNotContain(MembershipDirectoryStandIn.WriteCall, _dir.Calls);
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

    // The order is the rule: the service's ask comes after the membership read and everything before it, and only the
    // write follows it. The write goes, by the group's objectGUID, and is confirmed by the read-back.
    [Theory]
    [MemberData(nameof(Writes))]
    public async Task PermissionHeldThroughout_IsAskedLast_AndTheWriteIsSent(string write)
    {
        var page = PageFor(write);

        await Run(page, write);

        var lastAsk = _h.Sequence.FindLastIndex(step => step == $"ask {WritePolicy}");
        var firstRead = _h.Sequence.IndexOf(MembershipDirectoryStandIn.MembershipCall);
        var theWrite = _h.Sequence.IndexOf(MembershipDirectoryStandIn.WriteCall);
        Assert.True(firstRead >= 0 && lastAsk > firstRead && theWrite == lastAsk + 1,
            $"the ask is not the last step before the write: {string.Join(" | ", _h.Sequence)}");
        Assert.Equal(GroupGuid.ToString(), _dir.WrittenIdentities.Single());
        Assert.Equal(write == "Add", _dir.HasMember(GroupGuid, Id(0)));

        var row = Assert.Single(_h.AuditRows());
        Assert.Equal("Success", Text(row, "result"));
        Assert.Contains(write == "Add" ? "added to" : "removed from", RenderedText(page), StringComparison.Ordinal);
        Assert.Equal(1, _h.AdminNotifications());
    }

    // A protected group's servicer grant is decided again at the send, from the servicer entry as it stands then: a
    // grant withdrawn after the check writes nothing and is the protected group's refusal, announced as such.
    [Theory]
    [MemberData(nameof(Writes))]
    public async Task AProtectedGroupsServicerGrantWithdrawnBeforeTheSend_WritesNothing_AndIsTheGroupsRefusal(string write)
    {
        _protection.GroupProtected = true;
        _h.SetServicers("GroupManagement", ServicerGroup);
        var page = PageFor(write);
        AtTheMembershipRead(1, () => _h.SetServicers("GroupManagement"));

        await Run(page, write);

        Assert.DoesNotContain(MembershipDirectoryStandIn.WriteCall, _dir.Calls);
        var row = Assert.Single(_h.AuditRows());
        Assert.Equal(ProtectedGroupRefusal, Text(row, "error"));
        AssertRefusalRow(row, "ProtectedPrincipalCheck", foundAtRecheck: true);
        Assert.Contains(ProtectedGroupRefusal, RenderedText(page), StringComparison.Ordinal);
        Assert.Equal(1, _h.AdminNotifications());
    }

    // A servicer entry that cannot be read at the send says nothing of the operator's grant: a check that could not be
    // made, nothing written, and not the protected group's refusal.
    [Theory]
    [MemberData(nameof(Writes))]
    public async Task AProtectedGroupsServicerEntryUnreadableAtTheSend_WritesNothing_AndSaysSo(string write)
    {
        _protection.GroupProtected = true;
        _h.SetServicers("GroupManagement", ServicerGroup);
        var page = PageFor(write);
        AtTheMembershipRead(1, () => _h.SectionStore.ReadsFail = true);

        await Run(page, write);

        Assert.DoesNotContain(MembershipDirectoryStandIn.WriteCall, _dir.Calls);
        var row = Assert.Single(_h.AuditRows());
        Assert.Equal(AuthorizationRecheck.UnreadableNothingWritten, Text(row, "error"));
        AssertRefusalRow(row, "Authorization", foundAtRecheck: true);
        Assert.Contains(AuthorizationRecheck.UnreadableNothingWritten, RenderedText(page), StringComparison.Ordinal);
        Assert.Equal(0, _h.AdminNotifications());
    }

    // ---- a batch ---------------------------------------------------------------------------------------------------

    // The permission goes between two members' writes: the first stands and is reported, the second is refused at the
    // service's ask and not written, the third is not attempted, and the page and the batch's row and mail say what was
    // written and what was not - never that nothing was.
    [Theory]
    [MemberData(nameof(Writes))]
    public async Task ABatchWhosePermissionGoesBetweenTwoWrites_StopsThere_AndSaysWhatWasWritten(string write)
    {
        var page = BatchPageFor(write);
        // Each member's write reads the membership twice, before and after: the third read is the second member's.
        AtTheMembershipRead(3, () => _h.Permitted = false);

        await RunBatch(page, write);

        Assert.Equal(1, _dir.Calls.Count(call => call == MembershipDirectoryStandIn.WriteCall));
        Assert.Equal(write == "Add", _dir.HasMember(GroupGuid, Id(0)));
        // The second member is as it was: not added, or still there.
        Assert.Equal(write == "Remove", _dir.HasMember(GroupGuid, Id(1)));

        var rows = _h.AuditRows();
        var batch = rows.Single(r => Text(r, "action") == BatchActionOf(write));
        var detail = Text(batch, "error")!;
        Assert.StartsWith("Stopped part-way", detail, StringComparison.Ordinal);
        Assert.Contains($"1 of 3 member(s) {(write == "Add" ? "added" : "removed")}", detail, StringComparison.Ordinal);
        // The member it stopped at is counted as refused, apart from the one after it, which was not attempted.
        Assert.Contains("1 refused, 1 not attempted", detail, StringComparison.Ordinal);
        Assert.DoesNotContain("Nothing was written", detail, StringComparison.Ordinal);
        var refused = rows.Single(r => Text(r, "action") == ActionOf(write) && Text(r, "result") == "Failed");
        AssertRefusalRow(refused, "Authorization", foundAtRecheck: true);

        var shown = RenderedText(page);
        Assert.Contains("Stopped part-way", shown, StringComparison.Ordinal);
        Assert.Contains("1 refused, 1 not attempted", shown, StringComparison.Ordinal);
        Assert.Contains("Not attempted - the batch stopped", shown, StringComparison.Ordinal);
        var mail = Assert.Single(_h.AdminNotices());
        Assert.False(mail.Success);
        Assert.StartsWith("Stopped part-way", mail.Error, StringComparison.Ordinal);
        Assert.Contains("1 refused, 1 not attempted", mail.Error, StringComparison.Ordinal);
    }

    // After the operator's own permission stops a batch - withdrawn, or the signed-in account changed - nothing more is
    // read or shown on that operator's authority: the member list is not read again, and the result says so.
    [Theory]
    [MemberData(nameof(Writes))]
    public async Task ABatchStoppedByThePermission_DoesNotReadTheMemberListAgain(string write)
    {
        var page = BatchPageFor(write);
        AtTheMembershipRead(3, () => _h.Permitted = false);

        await RunBatch(page, write);

        Assert.Equal(1, _dir.Calls.Count(call => call == MembershipDirectoryStandIn.WriteCall));
        Assert.Equal(0, _service.MemberListReads);
        Assert.Contains("The member list was not refreshed.", RenderedText(page), StringComparison.Ordinal);
    }

    // A batch that ran to its end reads the member list once, as before.
    [Theory]
    [MemberData(nameof(Writes))]
    public async Task ABatchThatRanToItsEnd_ReadsTheMemberListOnce(string write)
    {
        var page = BatchPageFor(write);

        await RunBatch(page, write);

        Assert.Equal(3, _dir.Calls.Count(call => call == MembershipDirectoryStandIn.WriteCall));
        Assert.Equal(1, _service.MemberListReads);
    }

    // Refused at the first member's write: nothing was attempted, and the batch is recorded as the refusal it is.
    [Theory]
    [MemberData(nameof(Writes))]
    public async Task ABatchWhosePermissionGoesBeforeTheFirstWrite_WritesNothing_AndIsRecordedAsTheRefusal(string write)
    {
        var page = BatchPageFor(write);
        AtTheMembershipRead(1, () => _h.PermissionStoreUnreadable = true);

        await RunBatch(page, write);

        Assert.DoesNotContain(MembershipDirectoryStandIn.WriteCall, _dir.Calls);
        var batch = _h.AuditRows().Single(r => Text(r, "action") == BatchActionOf(write));
        Assert.Equal(AuthorizationRecheck.UnreadableNothingWritten, Text(batch, "error"));
        AssertRefusalRow(batch, "Authorization", foundAtRecheck: true);
        Assert.Contains(AuthorizationRecheck.UnreadableNothingWritten, RenderedText(page), StringComparison.Ordinal);
        Assert.Equal(0, _h.AdminNotifications());
    }

    // The group is moved once the batch's first member is written, and another group takes its name: the batch bound
    // its group by objectGUID before the first member, so every later member is written to that group, and the one that
    // took its name is not touched.
    [Theory]
    [MemberData(nameof(Writes))]
    public async Task ABatchsGroupMovedWithItsNameTakenAfterTheFirstMember_EveryMemberIsWrittenToTheGroupBound(string write)
    {
        var replacement = Guid.Parse("6c1f3e2a-4b5d-4e6f-8a9b-00000000beef");
        var page = BatchPageFor(write);
        var moved = false;
        _dir.Seen += call =>
        {
            if (call != MembershipDirectoryStandIn.WriteCall || moved)
                return;
            moved = true;
            _dir.Move(GroupGuid, RenamedGroupDn);
            _dir.Add(replacement, GroupDn, isGroup: true);
        };

        await RunBatch(page, write);

        Assert.True(moved);
        Assert.Equal(3, _dir.WrittenIdentities.Count);
        Assert.All(_dir.WrittenIdentities, identity => Assert.Equal(GroupGuid.ToString(), identity));
        foreach (var person in People)
        {
            Assert.Equal(write == "Add", _dir.HasMember(GroupGuid, Guid.Parse(person.Guid)));
            Assert.False(_dir.HasMember(replacement, Guid.Parse(person.Guid)));
        }
    }

    // ---- bound to the group's objectGUID ---------------------------------------------------------------------------

    // The group is renamed between the membership read and the write: the write by its objectGUID still reaches it, and
    // a removal reported as done is one the directory shows done.
    [Theory]
    [MemberData(nameof(Writes))]
    public async Task AGroupRenamedBeforeTheWrite_IsWrittenByItsObjectGuid_AndTheResultIsWhatTheDirectoryShows(string write)
    {
        var page = PageFor(write);
        AtTheMembershipRead(1, () => _dir.Move(GroupGuid, RenamedGroupDn));

        await Run(page, write);

        Assert.Equal(write == "Add", _dir.HasMember(GroupGuid, Id(0)));
        Assert.Equal("Success", Text(Assert.Single(_h.AuditRows()), "result"));
        Assert.Contains(write == "Add" ? "added to" : "removed from", RenderedText(page), StringComparison.Ordinal);
    }

    // The group is renamed and the removal does not take: the read-back, by the group's objectGUID, finds the member
    // still there, and the removal is NOT reported as done.
    [Fact]
    public async Task AGroupRenamedBeforeARemovalThatDidNotTake_IsNotReportedRemoved()
    {
        var page = PageFor("Remove");
        AtTheMembershipRead(1, () =>
        {
            _dir.Move(GroupGuid, RenamedGroupDn);
            _dir.WritesFail = true;
        });

        await Run(page, "Remove");

        Assert.True(_dir.HasMember(GroupGuid, Id(0)));
        Assert.Equal("Failed", Text(Assert.Single(_h.AuditRows()), "result"));
        var shown = RenderedText(page);
        Assert.DoesNotContain("removed from", shown, StringComparison.Ordinal);
        Assert.Contains("Remove failed", shown, StringComparison.Ordinal);
    }

    // Another administrator makes the same change as this operation's write is sent, and the directory refuses this write
    // for it: the read-back shows the membership as asked, so it is said as confirmed, with this write's error beside it on
    // the page and in the record - but not as this operation's change, so no change summary goes to the group's manager.
    [Theory]
    [MemberData(nameof(Writes))]
    public async Task AWriteThatErred_WhileTheReadBackShowsTheStateAsked_IsConfirmed_ButNotClaimedAsAChange(string write)
    {
        var page = PageFor(write);
        SetField(page, "selectedGroup", ManagedFinance);
        _dir.Seen += call =>
        {
            if (call != MembershipDirectoryStandIn.WriteCall)
                return;
            _dir.WritesFail = true;
            if (write == "Add")
                _dir.AddMember(GroupGuid, Id(0));
            else
                _dir.RemoveMember(GroupGuid, Id(0));
        };

        await Run(page, write);

        Assert.Equal(write == "Add", _dir.HasMember(GroupGuid, Id(0)));
        var row = Assert.Single(_h.AuditRows(), r => Text(r, "action") == ActionOf(write));
        Assert.Equal("Success", Text(row, "result"));
        // The error as PowerShell raised it, which puts its own words in front of the directory's.
        const string directoryError = "The server is unwilling to process the request (stand-in).";
        Assert.Contains(directoryError, Text(row, "writeDiagnostic"), StringComparison.Ordinal);
        var shown = RenderedText(page);
        Assert.Contains(write == "Add" ? "is confirmed a member of" : "is confirmed not a member of", shown, StringComparison.Ordinal);
        Assert.Contains("but this operation's write reported an error:", shown, StringComparison.Ordinal);
        Assert.Contains(directoryError, shown, StringComparison.Ordinal);
        Assert.DoesNotContain(write == "Add" ? "added to" : "removed from", shown, StringComparison.Ordinal);
        Assert.DoesNotContain(GroupManagerLookup, _service.CredentialPurposes);
    }

    // The control for the test above: the same group, an ordinary change - the group's manager is looked up to be told.
    [Theory]
    [MemberData(nameof(Writes))]
    public async Task AnOrdinaryChange_LooksUpTheGroupsManagerToTell(string write)
    {
        var page = PageFor(write);
        SetField(page, "selectedGroup", ManagedFinance);

        await Run(page, write);

        Assert.Equal("Success", Text(Assert.Single(_h.AuditRows(), r => Text(r, "action") == ActionOf(write)), "result"));
        Assert.Contains(GroupManagerLookup, _service.CredentialPurposes);
    }

    // A group that cannot be read at the read-back says nothing of the member: the change is not confirmed, never done.
    [Theory]
    [MemberData(nameof(Writes))]
    public async Task AGroupUnreadableAtTheReadBack_LeavesTheChangeNotConfirmed(string write)
    {
        var page = PageFor(write);
        _dir.Seen += call =>
        {
            if (call == MembershipDirectoryStandIn.WriteCall)
                _dir.SetReadable(GroupGuid, false);
        };

        await Run(page, write);

        // Not known is its own outcome: recorded Undetermined and mailed as not confirmed, never as failed.
        Assert.Equal("Undetermined", Text(Assert.Single(_h.AuditRows()), "result"));
        Assert.Contains("NOT CONFIRMED", Assert.Single(_h.AdminMails()).Subject, StringComparison.Ordinal);
        var shown = RenderedText(page);
        Assert.Contains("could not be confirmed", shown, StringComparison.Ordinal);
        Assert.DoesNotContain(write == "Add" ? "added to" : "removed from", shown, StringComparison.Ordinal);
    }

    // A batch whose last member's write could not be read back: that member is "Not confirmed" in the outcome table and
    // its row is Undetermined, and the batch - every other member done - is recorded Undetermined and mailed as not
    // confirmed, never as failed.
    [Theory]
    [MemberData(nameof(Writes))]
    public async Task ABatchWhoseLastWriteCannotBeReadBack_IsNotConfirmed_NeverFailed(string write)
    {
        var page = BatchPageFor(write);
        var writes = 0;
        var vanish = false;
        _dir.Seen += call =>
        {
            if (call == MembershipDirectoryStandIn.WriteCall && ++writes == 3)
                vanish = true;
            else if (vanish && call == MembershipDirectoryStandIn.MembershipCall)
                _dir.SetReadable(GroupGuid, false);
        };

        await RunBatch(page, write);

        var rows = _h.AuditRows();
        var members = rows.Where(r => Text(r, "action") == ActionOf(write)).ToList();
        Assert.Equal(["Success", "Success", "Undetermined"], members.Select(r => Text(r, "result")));
        Assert.Equal("Undetermined", Text(rows.Single(r => Text(r, "action") == BatchActionOf(write)), "result"));
        Assert.Contains("NOT CONFIRMED", Assert.Single(_h.AdminMails()).Subject, StringComparison.Ordinal);
        var shown = RenderedText(page);
        Assert.Contains("Not confirmed", shown, StringComparison.Ordinal);
        Assert.DoesNotContain("Not done", shown, StringComparison.Ordinal);
    }

    // ---- the member bound by its objectGUID --------------------------------------------------------------------------

    // The member is renamed while the write waits for the operator's permission: the link written and the one read back
    // name the member checked by its objectGUID, and the result is what the directory shows - never a removal reported
    // done while the member is still there.
    [Theory]
    [MemberData(nameof(Writes))]
    public async Task AMemberRenamedBeforeTheWrite_IsWrittenAndReadBackByItsObjectGuid(string write)
    {
        var page = PageFor(write);
        AtTheMembershipRead(1, () => _dir.Move(Id(0), RenamedMemberDn));

        await Run(page, write);

        Assert.Equal($"<GUID={Id(0)}>", _dir.WrittenMembers.Single());
        Assert.Equal(write == "Add", _dir.HasMember(GroupGuid, Id(0)));
        Assert.Equal("Success", Text(Assert.Single(_h.AuditRows()), "result"));
        Assert.Contains(write == "Add" ? "added to" : "removed from", RenderedText(page), StringComparison.Ordinal);
    }

    // Another principal takes the member's name while the write waits: the member checked is the one changed, and the
    // principal that took its name is neither written nor read back in its place.
    [Theory]
    [MemberData(nameof(Writes))]
    public async Task AMembersNameTakenByAnotherBeforeTheWrite_TheMemberCheckedIsTheOneChanged(string write)
    {
        var page = PageFor(write);
        AtTheMembershipRead(1, () =>
        {
            _dir.Move(Id(0), RenamedMemberDn);
            _dir.Add(NameTaker, People[0].Dn);
        });

        await Run(page, write);

        Assert.Equal(write == "Add", _dir.HasMember(GroupGuid, Id(0)));
        Assert.False(_dir.HasMember(GroupGuid, NameTaker));
        Assert.Equal("Success", Text(Assert.Single(_h.AuditRows()), "result"));
        Assert.Contains(write == "Add" ? "added to" : "removed from", RenderedText(page), StringComparison.Ordinal);
    }

    // ---- a batch add writes the account its preview showed ----------------------------------------------------------

    // After the list was resolved, the first previewed member moves and another account takes its old name. Its row is
    // refused - neither account is added - and the rows after it go on.
    [Fact]
    public async Task ABatchAdd_APreviewedMemberMovedAndItsNameTaken_AddsNeitherAccount_AndTheRestGoOn()
    {
        var page = BatchPageFor("Add");
        _dir.Move(Id(0), RenamedMemberDn);
        _dir.Add(NameTaker, People[0].Dn);

        await RunBatch(page, "Add");

        Assert.False(_dir.HasMember(GroupGuid, NameTaker));
        Assert.False(_dir.HasMember(GroupGuid, Id(0)));
        Assert.True(_dir.HasMember(GroupGuid, Id(1)));
        Assert.True(_dir.HasMember(GroupGuid, Id(2)));
        var members = _h.AuditRows().Where(r => Text(r, "action") == "GroupManagement_AddMember").ToList();
        Assert.Equal(["Failed", "Success", "Success"], members.Select(r => Text(r, "result")));
        AssertRefusalRow(members[0], GroupManagementService.ChangedSinceCheckedStep, foundAtRecheck: false);
        Assert.Contains("The member changed in the directory since it was checked; nothing was written; resolve the list again.",
            RenderedText(page), StringComparison.Ordinal);
    }

    // The previewed members are where the preview showed them: each is added.
    [Fact]
    public async Task ABatchAdd_PreviewedMembersUnchanged_AreAdded()
    {
        var page = BatchPageFor("Add");

        await RunBatch(page, "Add");

        Assert.All(People, person => Assert.True(_dir.HasMember(GroupGuid, Guid.Parse(person.Guid))));
        var members = _h.AuditRows().Where(r => Text(r, "action") == "GroupManagement_AddMember").ToList();
        Assert.Equal(["Success", "Success", "Success"], members.Select(r => Text(r, "result")));
    }

    // ---- a group or member not where it was checked ------------------------------------------------------------------

    public static TheoryData<string, string, bool> Moves()
    {
        var data = new TheoryData<string, string, bool>();
        foreach (var write in new[] { "Add", "Remove" })
            foreach (var what in new[] { "group", "member" })
                foreach (var intoAnotherContainer in new[] { true, false })
                    data.Add(write, what, intoAnotherContainer);
        return data;
    }

    // The group or the member is moved - into a protected container, or renamed where it is - once its checks are made
    // and before the write's preparation reads it again by objectGUID: the write would reach it on its earlier clearance,
    // so nothing is written and the refusal says why, recorded as nothing attempted.
    [Theory]
    [MemberData(nameof(Moves))]
    public async Task AGroupOrMemberMovedSinceItsChecks_IsRefused_AndNothingIsWritten(string write, string what, bool intoAnotherContainer)
    {
        var page = PageFor(write);
        var moved = false;
        _dir.Seen += call =>
        {
            if (call != MembershipDirectoryStandIn.LocateCall || moved)
                return;
            moved = true;
            if (what == "group")
                _dir.Move(GroupGuid, intoAnotherContainer ? "CN=Finance Team,OU=Protected,DC=contoso,DC=test" : RenamedGroupDn);
            else
                _dir.Move(Id(0), intoAnotherContainer ? "CN=Jo Doe,OU=Protected,DC=contoso,DC=test" : RenamedMemberDn);
        };

        await Run(page, write);

        Assert.True(moved);
        Assert.DoesNotContain(MembershipDirectoryStandIn.WriteCall, _dir.Calls);
        Assert.Equal(write == "Remove", _dir.HasMember(GroupGuid, Id(0)));
        var row = Assert.Single(_h.AuditRows());
        Assert.Equal("Failed", Text(row, "result"));
        AssertRefusalRow(row, GroupManagementService.ChangedSinceCheckedStep, foundAtRecheck: false);
        Assert.Contains($"The {what} changed in the directory since it was checked; nothing was written; load the group again.",
            RenderedText(page), StringComparison.Ordinal);
    }

    // ---- the nesting cycle, asked of the group written ----------------------------------------------------------------

    // The group being edited already sits inside the group being added, and is renamed before the cycle probe: the probe
    // asks about the group by its objectGUID - the identity the write goes by - and the add is refused as a cycle.
    [Fact]
    public async Task ATargetRenamedBeforeTheCycleProbe_IsStillFoundInsideTheCandidate_AndTheAddIsRefused()
    {
        _dir.Contains(Guid.Parse(Nested.Guid), GroupGuid);
        var page = NewPage([]);
        AtTheMembershipRead(1, () => _dir.Move(GroupGuid, RenamedGroupDn));
        SetField(page, "newMember", Nested.Name);
        SetField(page, "newMemberSelection", new ADSearchResult(Nested.Name, Nested.Dn, null, null, null, "group", ObjectGuid: Nested.Guid));

        await Call(page, "AddMember");

        Assert.Contains(MembershipDirectoryStandIn.CycleCall, _dir.Calls);
        Assert.DoesNotContain(MembershipDirectoryStandIn.WriteCall, _dir.Calls);
        Assert.False(_dir.HasMember(GroupGuid, Guid.Parse(Nested.Guid)));
        Assert.Equal("Failed", Text(Assert.Single(_h.AuditRows()), "result"));
        Assert.Contains("would create a membership cycle", RenderedText(page), StringComparison.Ordinal);
    }

    // The group picked to be added is the group being edited: refused before anything is sent, and its row carries the
    // refusal fields, so a search for refusedAt finds it.
    [Fact]
    public async Task AGroupAddedToItself_IsRefusedBeforeAnyWrite_AndRecordedAsARefusal()
    {
        var page = NewPage([]);
        SetField(page, "newMember", Finance.Name);
        SetField(page, "newMemberSelection", new ADSearchResult(Finance.Name, GroupDn, null, null, null, "group", ObjectGuid: GroupGuid.ToString()));

        await Call(page, "AddMember");

        Assert.DoesNotContain(MembershipDirectoryStandIn.WriteCall, _dir.Calls);
        var row = Assert.Single(_h.AuditRows());
        Assert.Equal("Failed", Text(row, "result"));
        AssertRefusalRow(row, GroupManagementService.SelfNestingStep, foundAtRecheck: false);
        Assert.Contains("Refused: a group cannot be nested inside itself.", RenderedText(page), StringComparison.Ordinal);
    }

    // ---- a change inside a read: after its names were read, before it answered ---------------------------------------

    public static TheoryData<string, string> WritesAndChanges()
    {
        var data = new TheoryData<string, string>();
        foreach (var write in new[] { "Add", "Remove" })
            foreach (var change in new[] { "member renamed", "member's name taken", "group renamed" })
                data.Add(write, change);
        return data;
    }

    private void Change(string change)
    {
        if (change == "group renamed")
        {
            _dir.Move(GroupGuid, RenamedGroupDn);
            return;
        }
        _dir.Move(Id(0), RenamedMemberDn);
        if (change == "member's name taken")
            _dir.Add(NameTaker, People[0].Dn);
    }

    // The member or the group changes inside the membership read before the write - after the read named them by the
    // names they had, before it answered: the answer says nothing of them, so nothing is written and the refusal says so,
    // recorded as nothing attempted - never "already a member" or "not a member".
    [Theory]
    [MemberData(nameof(WritesAndChanges))]
    public async Task AChangeInsideTheMembershipReadBeforeTheWrite_IsRefused_AndNothingIsWritten(string write, string change)
    {
        var page = PageFor(write);
        InsideTheMembershipRead(1, () => Change(change));

        await Run(page, write);

        Assert.DoesNotContain(MembershipDirectoryStandIn.WriteCall, _dir.Calls);
        Assert.Equal(write == "Remove", _dir.HasMember(GroupGuid, Id(0)));
        var row = Assert.Single(_h.AuditRows());
        Assert.Equal("Failed", Text(row, "result"));
        AssertRefusalRow(row, GroupManagementService.MembershipUnreadStep, foundAtRecheck: false);
        var shown = RenderedText(page);
        Assert.Contains("The group's membership could not be read, so nothing was written; load the group again.", shown, StringComparison.Ordinal);
        Assert.DoesNotContain("already a member", shown, StringComparison.Ordinal);
        Assert.DoesNotContain("not a member", shown, StringComparison.Ordinal);
    }

    // The member or the group changes inside the read-back: the change is "could not be confirmed", never done.
    [Theory]
    [MemberData(nameof(WritesAndChanges))]
    public async Task AChangeInsideTheReadBack_LeavesTheChangeNotConfirmed(string write, string change)
    {
        var page = PageFor(write);
        InsideTheMembershipRead(2, () => Change(change));

        await Run(page, write);

        Assert.Contains(MembershipDirectoryStandIn.WriteCall, _dir.Calls);
        Assert.Equal("Undetermined", Text(Assert.Single(_h.AuditRows()), "result"));
        var shown = RenderedText(page);
        Assert.Contains("could not be confirmed", shown, StringComparison.Ordinal);
        Assert.DoesNotContain(write == "Add" ? "added to" : "removed from", shown, StringComparison.Ordinal);
    }

    // The group being added is renamed while the cycle probe is asked, after the probe named it: the probe's answer says
    // nothing of it, so the add - which would close a cycle - is refused as a nesting check that could not be made.
    [Fact]
    public async Task ACandidateRenamedInsideTheCycleProbe_IsRefused_AndNothingIsWritten()
    {
        _dir.Contains(Guid.Parse(Nested.Guid), GroupGuid);
        var page = NewPage([]);
        _dir.Seen += call =>
        {
            if (call == MembershipDirectoryStandIn.CycleCall)
                _dir.Move(Guid.Parse(Nested.Guid), "CN=Ops Team Renamed,OU=Groups,DC=contoso,DC=test");
        };
        SetField(page, "newMember", Nested.Name);
        SetField(page, "newMemberSelection", new ADSearchResult(Nested.Name, Nested.Dn, null, null, null, "group", ObjectGuid: Nested.Guid));

        await Call(page, "AddMember");

        Assert.Contains(MembershipDirectoryStandIn.CycleCall, _dir.Calls);
        Assert.DoesNotContain(MembershipDirectoryStandIn.WriteCall, _dir.Calls);
        Assert.False(_dir.HasMember(GroupGuid, Guid.Parse(Nested.Guid)));
        Assert.Equal("Failed", Text(Assert.Single(_h.AuditRows()), "result"));
        Assert.Contains(GroupManagementService.CandidateUnreadForCycle, RenderedText(page), StringComparison.Ordinal);
    }

    // The group being added cannot be read when the cycle probe is to be asked: the probe cannot name it, so the add is
    // refused, said plainly, and nothing is written.
    [Fact]
    public async Task ACandidateUnreadableAtTheCycleProbe_IsRefused_AndNothingIsWritten()
    {
        var page = NewPage([]);
        // After the membership read has answered, the next object read is that read's own re-read of the candidate; the
        // one after it is the read that names the candidate for the probe.
        var answered = false;
        var readsAfter = 0;
        _dir.Answered += call => answered |= call == MembershipDirectoryStandIn.MembershipCall;
        _dir.Seen += call =>
        {
            if (answered && call == MembershipDirectoryStandIn.ObjectReadCall && ++readsAfter == 2)
                _dir.SetReadable(Guid.Parse(Nested.Guid), false);
        };
        SetField(page, "newMember", Nested.Name);
        SetField(page, "newMemberSelection", new ADSearchResult(Nested.Name, Nested.Dn, null, null, null, "group", ObjectGuid: Nested.Guid));

        await Call(page, "AddMember");

        Assert.Equal(2, readsAfter);
        Assert.DoesNotContain(MembershipDirectoryStandIn.CycleCall, _dir.Calls);
        Assert.DoesNotContain(MembershipDirectoryStandIn.WriteCall, _dir.Calls);
        Assert.Equal("Failed", Text(Assert.Single(_h.AuditRows()), "result"));
        Assert.Contains(GroupManagementService.CandidateUnreadForCycle, RenderedText(page), StringComparison.Ordinal);
    }

    public static TheoryData<string, bool> WritesAndRefusals() => new()
    {
        { "Add", true }, { "Add", false }, { "Remove", true }, { "Remove", false },
    };

    // A controller that does not honour the member named by its objectGUID in the write - it refuses the value, or takes
    // the write and changes nothing: the read-back finds the membership as it was, so the change is failed, never done.
    [Theory]
    [MemberData(nameof(WritesAndRefusals))]
    public async Task AWriteWhoseMemberValueIsNotHonoured_IsNeverDone(string write, bool refused)
    {
        var page = PageFor(write);
        _dir.AlternativeMemberValueRefused = refused;

        await Run(page, write);

        Assert.Contains(MembershipDirectoryStandIn.WriteCall, _dir.Calls);
        Assert.Equal(write == "Remove", _dir.HasMember(GroupGuid, Id(0)));
        Assert.Equal("Failed", Text(Assert.Single(_h.AuditRows()), "result"));
        Assert.DoesNotContain(write == "Add" ? "added to" : "removed from", RenderedText(page), StringComparison.Ordinal);
    }

    // The group is gone by the time it is read back - a removal that did not take, or an add: the read-back is one
    // observation of the group itself, so a group that is not there is "could not be confirmed", never "removed" or
    // "already absent".
    [Theory]
    [MemberData(nameof(Writes))]
    public async Task AGroupGoneAtTheReadBack_LeavesTheChangeNotConfirmed_NeverDone(string write)
    {
        var page = PageFor(write);
        _dir.WritesFail = write == "Remove";
        VanishAtTheReadBack();

        await Run(page, write);

        Assert.Contains(MembershipDirectoryStandIn.WriteCall, _dir.Calls);
        Assert.NotEqual("Success", Text(Assert.Single(_h.AuditRows()), "result"));
        var shown = RenderedText(page);
        Assert.Contains("could not be confirmed", shown, StringComparison.Ordinal);
        Assert.DoesNotContain(write == "Add" ? "added to" : "removed from", shown, StringComparison.Ordinal);
        Assert.DoesNotContain("not a member", shown, StringComparison.Ordinal);
    }

    // The group becomes unreadable at the first membership read after the write.
    private void VanishAtTheReadBack()
    {
        var written = false;
        _dir.Seen += call =>
        {
            if (call == MembershipDirectoryStandIn.WriteCall)
                written = true;
            else if (written && call == MembershipDirectoryStandIn.MembershipCall)
                _dir.SetReadable(GroupGuid, false);
        };
    }

    // ---- one located controller -----------------------------------------------------------------------------------

    // One writable controller of the group's domain is located, and every call after it - the membership read, the
    // write and its read-back - names that controller.
    [Theory]
    [MemberData(nameof(Writes))]
    public async Task EveryReadAndTheWrite_NameTheOneLocatedController(string write)
    {
        var page = PageFor(write);

        await Run(page, write);

        Assert.Equal("Success", Text(Assert.Single(_h.AuditRows()), "result"));
        Assert.Equal("contoso.test", _dir.Served.Single(s => s.Call == MembershipDirectoryStandIn.LocateCall).Server);
        var after = _dir.ServersAfterLocation();
        Assert.Contains(MembershipDirectoryStandIn.WriteCall, _dir.Calls);
        Assert.True(after.Count >= 3, $"too few calls after the location: {after.Count}");
        Assert.All(after, server => Assert.Equal(MembershipDirectoryStandIn.Controller, server));
    }

    // No writable controller can be located: the operation is refused before anything is read or written, and says so.
    [Theory]
    [MemberData(nameof(Writes))]
    public async Task NoWritableControllerLocated_IsRefusedBeforeAnythingIsReadOrWritten(string write)
    {
        _dir.LocatorFailure = "No suitable domain controller was found (stand-in).";
        var page = PageFor(write);

        await Run(page, write);

        Assert.Contains(MembershipDirectoryStandIn.LocateCall, _dir.Calls);
        Assert.Empty(_dir.ServersAfterLocation());
        Assert.DoesNotContain(MembershipDirectoryStandIn.WriteCall, _dir.Calls);
        Assert.Equal(write == "Remove", _dir.HasMember(GroupGuid, Id(0)));
        var row = Assert.Single(_h.AuditRows());
        Assert.Equal("Failed", Text(row, "result"));
        AssertRefusalRow(row, GroupManagementService.ControllerLocationStep, foundAtRecheck: false);
        var shown = RenderedText(page);
        Assert.Contains("No writable domain controller of the group's domain could be located", shown, StringComparison.Ordinal);
        Assert.Contains("the membership was not read and nothing was written.", shown, StringComparison.Ordinal);
    }

    // ---- the page --------------------------------------------------------------------------------------------------

    private static string ActionOf(string write) => write == "Add" ? "GroupManagement_AddMember" : "GroupManagement_RemoveMember";

    private static string BatchActionOf(string write) => write == "Add" ? "GroupManagement_BulkAddMembers" : "GroupManagement_BulkRemoveMembers";

    private static GroupMemberInfo Listed((string Mail, string Name, string Dn, string Guid) person) => new()
    {
        DisplayName = person.Name,
        Email = person.Mail,
        RecipientType = "User",
        MemberKind = "User",
        ObjectGuid = person.Guid,
        DistinguishedName = person.Dn,
    };

    // Runs once, as soon as the n-th read of the membership has been answered - its search, and the read of the member
    // again that ends it.
    private void AtTheMembershipRead(int n, Action action)
    {
        var reads = 0;
        var searched = false;
        _dir.Answered += call =>
        {
            if (searched && call == MembershipDirectoryStandIn.ObjectReadCall)
            {
                searched = false;
                action();
            }
            else if (call == MembershipDirectoryStandIn.MembershipCall && ++reads == n)
                searched = true;
        };
    }

    // Runs once, inside the n-th read of the membership: after the names it uses were read, before it is answered.
    private void InsideTheMembershipRead(int n, Action action)
    {
        var reads = 0;
        _dir.Seen += call =>
        {
            if (call == MembershipDirectoryStandIn.MembershipCall && ++reads == n)
                action();
        };
    }

    private Page PageFor(string write)
    {
        if (write == "Remove")
            _dir.AddMember(GroupGuid, Id(0));
        return NewPage(write == "Remove" ? [Listed(People[0])] : []);
    }

    private Page BatchPageFor(string write)
    {
        if (write == "Remove")
        {
            foreach (var person in People)
                _dir.AddMember(GroupGuid, Guid.Parse(person.Guid));
        }

        var page = NewPage(write == "Remove" ? People.Select(Listed).ToList() : []);
        if (write == "Remove")
        {
            var selected = (HashSet<string>)typeof(Page).GetField("selectedGuids", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(page)!;
            foreach (var person in People)
                selected.Add(person.Guid);
        }
        else
        {
            SetField(page, "resolution", People.Select((person, i) => new BulkIdentityList.Resolution(
                new BulkIdentityList.Line(i + 1, person.Mail), BulkIdentityList.Status.Resolved,
                new BulkIdentityList.Candidate(person.Dn, "user", person.Name, person.Name, person.Mail, null, person.Mail, person.Guid), ""))
                .ToList());
        }

        return page;
    }

    private Page NewPage(List<GroupMemberInfo> members)
    {
        var page = new Page();
        _h.Inject(page, checksPrincipals: false);
        SetProperty(page, "GroupService", _service);
        SetField(page, "authChecked", true);
        SetField(page, "canManageOnPrem", true);
        SetField(page, "selectedGroup", Finance);
        SetField(page, "targetProtection", new TargetProtectionCheck(false, null, null));
        SetField(page, "memberList", new GroupMemberList { GroupName = Finance.Name, Members = members });
        SetField(page, "ticketNumber", Ticket);
        return page;
    }

    private static Task Run(Page page, string write)
    {
        if (write == "Add")
        {
            SetField(page, "newMember", People[0].Mail);
            return Call(page, "AddMember");
        }

        return Call(page, "RemoveMember", Listed(People[0]));
    }

    private static Task RunBatch(Page page, string write) =>
        Call(page, write == "Add" ? "AddResolvedAsync" : "RemoveSelectedAsync");

#pragma warning disable BL0006 // the page's render tree read back as text, the Comms10kOwnedJobsPageTests pattern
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
            _ => "",
        }));
    }
#pragma warning restore BL0006

    // ---- the stand-ins ---------------------------------------------------------------------------------------------

    /// <summary>Protects the member or the group when told to; resolves nothing by the typed identity.</summary>
    private sealed class StandInProtection(GraphVaultHarness vault)
        : ProtectedPrincipalService(vault.Environment, vault.Config, vault.ModuleConfig, TestConfigStore.CreateProtectedPrincipal(vault.Root),
            vault.Delinea, NullLogger<ProtectedPrincipalService>.Instance)
    {
        public bool GroupProtected { get; set; }

        public override Task<(ResolvedDirectoryPrincipal? principal, ResolutionStatus status)> ResolveWithExchangeFallbackAsync(string identity) =>
            Task.FromResult<(ResolvedDirectoryPrincipal?, ResolutionStatus)>((null, ResolutionStatus.NotFound));

        public override Task<ProtectedPrincipalResult> CheckAsync(ResolvedDirectoryPrincipal target) =>
            Task.FromResult(ProtectedPrincipalResult.NotProtected());

        public override Task<ProtectedPrincipalResult> CheckWriteTargetAsync(ResolvedDirectoryPrincipal target) =>
            Task.FromResult(GroupProtected
                ? ProtectedPrincipalResult.Protected("protected for the test", "Target: protected group")
                : ProtectedPrincipalResult.NotProtected());
    }

    /// <summary>
    /// The real write paths, with the member and the group resolved as the stand-in directory holds them and the session
    /// opened on it. The member list reload answers from the directory.
    /// </summary>
    private sealed class StandInGroups(ProtectedPrincipalService protection, ProtectedPrincipalServicerService servicers, MembershipDirectoryStandIn dir)
        : GroupManagementService(null!, protection, servicers, NullLogger<GroupManagementService>.Instance)
    {
        internal override Runspace CreateDirectoryRunspace() => dir.Session();

        // What each credential was asked for, in order.
        public System.Collections.Concurrent.ConcurrentQueue<string> CredentialPurposes { get; } = new();

        internal override Task<(string username, string password, string domain)?> GetCredentialsAsync(string purpose)
        {
            CredentialPurposes.Enqueue(purpose);
            return Task.FromResult<(string username, string password, string domain)?>(("svc-groups", "not-a-secret", "CONTOSO"));
        }

        // The member as the directory holds it when it is resolved, as the real resolver reads it: by the objectGUID when one
        // is given, else by the distinguished name held - whichever object has it then - else by the typed address.
        internal override ResolvedMember ResolveMemberForWrite(
            (string username, string password, string domain) creds, string memberIdentity, string? memberDn, string? memberObjectGuid)
        {
            var key = !string.IsNullOrWhiteSpace(memberObjectGuid) ? memberObjectGuid : memberDn;
            if (string.IsNullOrWhiteSpace(key))
                key = Everyone.Single(p => p.Mail == memberIdentity).Guid;
            var read = dir.Read(key);
            if (read is null)
                return ResolvedMember.Failed($"'{memberIdentity}' could not be resolved. Reload the list or select the entry again.");
            var guid = (string)read["ObjectGUID"]!;
            var person = Everyone.FirstOrDefault(p => p.Guid == guid);
            var name = person.Name ?? (string)read["Name"]!;
            return new(new ResolvedDirectoryPrincipal("Test-AD", name, person.Mail ?? "", null, person.Mail, (string)read["DistinguishedName"]!, guid, null),
                IsGroup: (string)read["ObjectClass"]! == "group", Error: null);
        }

        // The group as resolved before the write: whichever object holds the name it is resolved by then.
        internal override ResolvedMember ResolveGroupForWrite((string username, string password, string domain) creds, string? samAccountName, string groupIdentity) =>
            GroupAsRead(dir.Read(groupIdentity));

        // A batch's group, bound once: the object with that objectGUID, wherever it is then.
        internal override ResolvedMember ResolveBoundGroupForWrite((string username, string password, string domain) creds, Guid groupObjectGuid, string groupIdentity) =>
            GroupAsRead(dir.Read(groupObjectGuid.ToString()));

        private static ResolvedMember GroupAsRead(System.Collections.Hashtable? read) => read is null
            ? ResolvedMember.Failed("AD group not found (stand-in).")
            : new(new ResolvedDirectoryPrincipal("Test-AD", Finance.Name, string.Empty, Finance.SamAccountName, Finance.Email,
                (string)read["DistinguishedName"]!, (string)read["ObjectGUID"]!, null), IsGroup: true, Error: null);

        private int _memberListReads;

        public int MemberListReads => _memberListReads;

        public override Task<GroupMemberList> GetMembersAsync(string groupIdentity, ClaimsPrincipal? actingUser, string? samAccountName = null, Guid? groupObjectGuid = null)
        {
            Interlocked.Increment(ref _memberListReads);
            return Task.FromResult(new GroupMemberList
            {
                GroupName = Finance.Name,
                Members = People.Where(p => dir.HasMember(GroupGuid, Guid.Parse(p.Guid))).Select(Listed).ToList(),
            });
        }
    }
}
