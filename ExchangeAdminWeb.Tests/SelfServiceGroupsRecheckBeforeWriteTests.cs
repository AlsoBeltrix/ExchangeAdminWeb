using System.Management.Automation.Runspaces;
using System.Reflection;
using ExchangeAdminWeb.Services;
using ExchangeAdminWeb.Services.SelfServiceGroups;
using Microsoft.AspNetCore.Components.Rendering;
using Microsoft.Extensions.Logging.Abstractions;
using static ExchangeAdminWeb.Tests.RecheckBeforeWriteHarness;
using Page = ExchangeAdminWeb.Components.Pages.SelfServiceGroups;

namespace ExchangeAdminWeb.Tests;

/// <summary>
/// Each Self-Service Groups write - a member's typed add and removal, a listed member's removal, one at a time or in a
/// batch - asks the operator's permission again as the last thing the service awaits before the write is sent: after
/// the member has been resolved and put through the protection check, the session opened, the group re-read, the
/// caller's member-write right on it re-checked and the membership read. An operator whose permission goes in that time
/// writes nothing and is refused as an operator without it is; one whose permission cannot be read is refused in the
/// shared piece's words; a protected member's servicer grant is decided again there. A batch asks before each member's
/// write, and a refusal part-way stops the rest and says what was written. The write and its read-back are bound to the
/// group's objectGUID: a group renamed meanwhile is written, and a removal is believed only from a group that was read.
/// </summary>
/// <remarks>
/// The compiled page's handlers, driven by reflection over the real <see cref="SelfServiceGroupService"/> write paths,
/// with the member resolved by a stand-in, a scripted protection check, the real servicer decisions over a stand-in
/// store and a local PowerShell session standing in for the directory (its caller read, group read, DACL, membership
/// and write). What the administrator is shown is read from the page's rendered markup, and the renderer's own check
/// of the tree is made.
/// </remarks>
public sealed class SelfServiceGroupsRecheckBeforeWriteTests : IDisposable
{
    private const string Policy = "SelfServiceGroups";
    private const string CallerSid = "S-1-5-21-1000-2000-3000-1001";
    private const string GroupDn = "CN=Finance Team,OU=Groups,DC=contoso,DC=test";
    private const string RenamedGroupDn = "CN=Finance Team Renamed,OU=Groups,DC=contoso,DC=test";
    private const string ProtectedMemberRefusal = "That user is a protected account and cannot be changed here. Contact the IT Support Desk.";

    private const string RenamedMemberDn = "CN=Jo Doe Renamed,OU=Users,DC=contoso,DC=test";

    private static readonly Guid GroupGuid = Guid.Parse("7a6b5c4d-3e2f-4a0b-9c8d-7e6f5a4b3c2d");

    // A principal that takes another's name once that one is renamed.
    private static readonly Guid NameTaker = Guid.Parse("0a1b2c3d-0000-4000-8000-0000000000bb");

    private static readonly ManageableGroup Finance = new()
    {
        ObjectGuid = GroupGuid.ToString(),
        DistinguishedName = GroupDn,
        Name = "Finance Team",
        SamAccountName = "fin-team",
        GroupType = "Security (Global)",
        CanManageMembers = true,
    };

    private static readonly (string Upn, string Name, string Dn, string Guid)[] People =
    [
        ("jo.doe@contoso.test", "Jo Doe", "CN=Jo Doe,OU=Users,DC=contoso,DC=test", "0a1b2c3d-0000-4000-8000-000000000001"),
        ("al.roe@contoso.test", "Al Roe", "CN=Al Roe,OU=Users,DC=contoso,DC=test", "0a1b2c3d-0000-4000-8000-000000000002"),
        ("mo.poe@contoso.test", "Mo Poe", "CN=Mo Poe,OU=Users,DC=contoso,DC=test", "0a1b2c3d-0000-4000-8000-000000000003"),
    ];

    private readonly RecheckBeforeWriteHarness _h = new();
    private MembershipDirectoryStandIn _dir = null!;
    private StandInSelfService _service = null!;
    private readonly ExchangeAdminWeb.Services.Progress.ActivityProgressService _progress = new();

    public SelfServiceGroupsRecheckBeforeWriteTests() => UseADirectoryGranting(CallerSid);

    // The stand-in directory, whose groups grant member-write to the account sid alone. Called before the page is made.
    private void UseADirectoryGranting(string sid)
    {
        _dir = new MembershipDirectoryStandIn(sid);
        _service = new StandInSelfService(_h.Protection, _h.Servicers, _dir);
        _dir.Add(GroupGuid, GroupDn, isGroup: true);
        foreach (var person in People)
            _dir.Add(Guid.Parse(person.Guid), person.Dn);
        _dir.Seen += _h.Sequence.Add;
    }

    private static Guid Id(int person) => Guid.Parse(People[person].Guid);

    public void Dispose()
    {
        _progress.Dispose();
        _h.Dispose();
    }

    // Add and Remove are the typed control; Listed is a listed row's Remove, the path a nested group's removal takes too.
    public static TheoryData<string, bool> WritesAndWithdrawals() => new()
    {
        { "Add", false }, { "Add", true }, { "Remove", false }, { "Remove", true }, { "Listed", false }, { "Listed", true },
    };

    public static TheoryData<string> Writes() => new() { "Add", "Remove", "Listed" };

    public static TheoryData<string> Batches() => new() { "Add", "Remove" };

    // The page opened under another account and the click - one member, a listed row or a batch - refused at its first
    // ask: the refusal row names the account the ask read, not the page-load account; one that read no usable account
    // says Unknown.
    [Theory]
    [InlineData("Add", false, false)]
    [InlineData("Remove", false, false)]
    [InlineData("Listed", false, false)]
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
        // Each ask asks the module's one policy: the first is the batch's, once it has read the operator.
        var asks = 0;
        _h.OnEachAsk = () =>
        {
            if (++asks != 1)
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

    // ---- every row and notice of a click names the account its first ask read, with that account's address ---------

    public static TheoryData<string, bool> WritesSingleAndBatch() => new()
    {
        { "Add", false }, { "Remove", false }, { "Listed", false }, { "Add", true }, { "Remove", true },
    };

    // The page opened under one account and the click - one member, a listed row or a batch - made under another, who is
    // allowed by the page's policy and holds the group's member-write right in the directory: the write goes, and every
    // row, the administrators' mail and the affected member's notice name the account that clicked.
    [Theory]
    [MemberData(nameof(WritesSingleAndBatch))]
    public async Task AnAllowedWrite_ClickedUnderAnotherAccount_IsRecordedAndNoticedUnderTheAccountThatClicked(string write, bool batch)
    {
        UseADirectoryGranting(ClickActorCases.ClickerSid);
        var page = batch ? BatchPageFor(write) : PageFor(write);
        ClickActorCases.OpenedByAnotherAccount(_h, page);

        await (batch ? RunBatch(page, write) : Run(page, write));

        Assert.Equal(batch ? People.Length : 1, _dir.Calls.Count(call => call == MembershipDirectoryStandIn.WriteCall));
        Assert.Equal(1, _h.AdminNotifications());
        ClickActorCases.AssertEveryRecordNames(_h, ClickActorCases.Clicker, ClickActorCases.CircuitAddress);
        AssertEveryMemberNoticeNames(ClickActorCases.Clicker);
    }

    // Only the account that opened the page holds the group's member-write right in the directory; the account that
    // clicked is allowed by the page's policy but holds no such right: nothing is written - the right is read for the
    // account that clicked, its own SID with its own groups - and every row names the account that clicked.
    [Theory]
    [MemberData(nameof(WritesSingleAndBatch))]
    public async Task AWriteClickedUnderAnAccountWithoutTheGroupsRight_WhileThePageOpenerHoldsIt_WritesNothing(string write, bool batch)
    {
        _dir.OtherAccounts[ClickActorCases.ClickerSid] = "CN=Clicked,OU=Users,DC=contoso,DC=test";
        var page = batch ? BatchPageFor(write) : PageFor(write);
        ClickActorCases.OpenedByAnotherAccount(_h, page);

        await (batch ? RunBatch(page, write) : Run(page, write));

        Assert.DoesNotContain(MembershipDirectoryStandIn.WriteCall, _dir.Calls);
        Assert.Equal(write != "Add", _dir.HasMember(GroupGuid, Id(0)));
        var members = _h.AuditRows().Where(r => Text(r, "action") == ActionOf(write)).ToList();
        Assert.Equal(batch ? People.Length : 1, members.Count);
        Assert.All(members, row =>
        {
            Assert.Equal("Failed", Text(row, "result"));
            Assert.Equal("You are no longer permitted to manage this group's membership.", Text(row, "error"));
        });
        ClickActorCases.AssertEveryRecordNames(_h, ClickActorCases.Clicker, ClickActorCases.CircuitAddress);
        Assert.Contains("You are no longer permitted to manage this group's membership.", RenderedText(page), StringComparison.Ordinal);
    }

    // The service decides a write on one account: a caller SID that is not the acting principal's own is refused before
    // the credential, the member or the directory is read, whichever entry point is called.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TheService_RefusesACallerSidThatIsNotTheActingPrincipals_BeforeAnythingIsRead(bool listed)
    {
        var clicker = SignedIn(ClickActorCases.Clicker, ClickActorCases.ClickerSid);
        _dir.AddMember(GroupGuid, Id(0));

        var outcome = listed
            ? await _service.RemoveListedMemberAsync(CallerSid, GroupGuid.ToString(), People[0].Guid, clicker, People[0].Dn)
            : await _service.ChangeMemberAsync(CallerSid, GroupGuid.ToString(), People[0].Upn, MembershipOperation.Remove, clicker);

        Assert.False(outcome.Result.Success);
        Assert.Equal("You are no longer permitted to manage this group's membership.", outcome.Result.Message);
        Assert.Empty(_dir.Calls);
        Assert.Equal(0, _service.MemberLookups);
        Assert.True(_dir.HasMember(GroupGuid, Id(0)));
    }

    // With no circuit address, each account with an address of its own: the click's rows, allowed or refused, carry the
    // address of the account that clicked; with no account read, Unknown, never the page-opener's.
    [Theory]
    [InlineData("Add", false, true, false)]
    [InlineData("Listed", false, false, false)]
    [InlineData("Remove", true, true, false)]
    [InlineData("Add", true, false, false)]
    [InlineData("Remove", false, false, true)]
    [InlineData("Remove", true, false, true)]
    public async Task AWriteWithNoCircuitAddress_CarriesTheAddressOfTheAccountItNames(string write, bool batch, bool allowed, bool readNoAccount)
    {
        UseADirectoryGranting(ClickActorCases.ClickerSid);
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
    [InlineData("Listed", false, true)]
    [InlineData("Remove", false, false)]
    [InlineData("Add", true, false)]
    [InlineData("Remove", true, true)]
    public async Task ARefusalAtALaterAsk_AfterTheAccountChangedAgain_IsRecordedUnderTheAccountThatClicked(string write, bool batch, bool byRevokingTheCircuit)
    {
        UseADirectoryGranting(ClickActorCases.ClickerSid);
        var page = batch ? BatchPageFor(write) : PageFor(write);
        ClickActorCases.OpenedByAnotherAccount(_h, page, noCircuitAddress: true);
        Action change = byRevokingTheCircuit ? _h.RevokeTheCircuit : () => _h.SignInAs(ClickActorCases.Other, ClickActorCases.OtherSid);
        if (batch)
        {
            // Each ask asks the module's one policy: the first is the batch's, once it has read the operator.
            var asks = 0;
            _h.OnEachAsk = () =>
            {
                if (++asks == 1)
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
    // handler, and its rows, mail and notice name no account rather than the page-opener.
    [Theory]
    [MemberData(nameof(WritesSingleAndBatch))]
    public async Task AnAccountWhoseNameThrows_WritesAsItWouldHave_AndNamesNoAccount(string write, bool batch)
    {
        UseADirectoryGranting(ClickActorCases.ClickerSid);
        var page = batch ? BatchPageFor(write) : PageFor(write);
        ClickActorCases.OpenedByAnotherAccount(_h, page);
        _h.SignInWithANameThatThrows(ClickActorCases.ClickerSid);

        await (batch ? RunBatch(page, write) : Run(page, write));

        Assert.Equal(batch ? People.Length : 1, _dir.Calls.Count(call => call == MembershipDirectoryStandIn.WriteCall));
        ClickActorCases.AssertEveryRecordNames(_h, null, ClickActorCases.CircuitAddress);
        AssertEveryMemberNoticeNames("Unknown");
    }

    // A notice was sent to an affected member, and each names the account given as the one that made the change.
    private void AssertEveryMemberNoticeNames(string account)
    {
        var notices = NSubstitute.SubstituteExtensions.ReceivedCalls(_h.Email)
            .Where(call => call.GetMethodInfo().Name == nameof(EmailService.SendGroupMembershipUserNotificationAsync))
            .ToList();
        Assert.NotEmpty(notices);
        foreach (var notice in notices)
            Assert.Equal(account, notice.GetArguments()[2]);
    }

    // ---- one member ------------------------------------------------------------------------------------------------

    // The permission goes once the member has been checked, the group re-read and the membership read - the last thing
    // before the write - and nothing is written: the refusal an operator without the permission gets, marked as found at
    // the re-check, on the rendered page, with no mail.
    [Theory]
    [MemberData(nameof(WritesAndWithdrawals))]
    public async Task PermissionWithdrawnAfterTheEarlierChecks_WritesNothing_AndRecordsTheRefusal(string write, bool byRevokingTheCircuit)
    {
        var page = PageFor(write);
        AtTheMembershipRead(1, () => _h.Withdraw(byRevokingTheCircuit));

        await Run(page, write);

        Assert.DoesNotContain(MembershipDirectoryStandIn.WriteCall, _dir.Calls);
        Assert.Contains(MembershipDirectoryStandIn.DaclCall, _dir.Calls);
        Assert.Equal(2, _h.Asked.Count(asked => asked == Policy));
        var row = Assert.Single(_h.AuditRows());
        Assert.Equal(ActionOf(write), Text(row, "action"));
        Assert.Equal("Failed", Text(row, "result"));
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
        {
            Assert.Empty(_dir.Calls);
            Assert.Equal(0, _service.MemberLookups);
        }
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

        var lastAsk = _h.Sequence.FindLastIndex(step => step == $"ask {Policy}");
        var firstRead = _h.Sequence.IndexOf(MembershipDirectoryStandIn.MembershipCall);
        var theWrite = _h.Sequence.IndexOf(MembershipDirectoryStandIn.WriteCall);
        Assert.True(firstRead >= 0 && lastAsk > firstRead && theWrite == lastAsk + 1,
            $"the ask is not the last step before the write: {string.Join(" | ", _h.Sequence)}");
        Assert.Equal(GroupGuid.ToString(), _dir.WrittenIdentities.Single());
        Assert.Equal(write == "Add", _dir.HasMember(GroupGuid, Id(0)));

        var row = Assert.Single(_h.AuditRows());
        Assert.Equal("Success", Text(row, "result"));
        Assert.Contains(write == "Add" ? "The user was added to the group." : "The user was removed from the group.",
            RenderedText(page), StringComparison.Ordinal);
        Assert.Equal(1, _h.AdminNotifications());
    }

    // A protected member's servicer grant is decided again at the send, from the servicer entry as it stands then: a
    // grant withdrawn after the check writes nothing and is the protected member's refusal, announced as such.
    [Theory]
    [MemberData(nameof(Writes))]
    public async Task AProtectedMembersServicerGrantWithdrawnBeforeTheSend_WritesNothing_AndIsTheMembersRefusal(string write)
    {
        _h.UserIsProtected = true;
        _h.SetServicers(Policy, ServicerGroup);
        var page = PageFor(write);
        AtTheMembershipRead(1, () => _h.SetServicers(Policy));

        await Run(page, write);

        Assert.DoesNotContain(MembershipDirectoryStandIn.WriteCall, _dir.Calls);
        var row = Assert.Single(_h.AuditRows());
        Assert.Equal(ProtectedMemberRefusal, Text(row, "error"));
        AssertRefusalRow(row, "ProtectedPrincipalCheck", foundAtRecheck: true);
        Assert.Contains(ProtectedMemberRefusal, RenderedText(page), StringComparison.Ordinal);
        Assert.Equal(1, _h.AdminNotifications());
    }

    // The grant holds at the send: the write goes, and its row carries the note of the grant that held there.
    [Fact]
    public async Task AProtectedMembersServicerGrantHeldAtTheSend_WritesAndRecordsTheGrant()
    {
        _h.UserIsProtected = true;
        _h.SetServicers(Policy, ServicerGroup);
        var page = PageFor("Add");

        await Run(page, "Add");

        Assert.True(_dir.HasMember(GroupGuid, Id(0)));
        var row = Assert.Single(_h.AuditRows());
        Assert.Equal("Success", Text(row, "result"));
        Assert.Contains(ServicerGroup, row.GetRawText(), StringComparison.Ordinal);
    }

    // A servicer entry that cannot be read says nothing of the operator's grant: a check that could not be made, nothing
    // written, and not the protected member's refusal - at the first check, or at the send.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AProtectedMembersServicerEntryUnreadable_WritesNothing_AndSaysSo(bool atTheSend)
    {
        _h.UserIsProtected = true;
        _h.SetServicers(Policy, ServicerGroup);
        var page = PageFor("Add");
        if (atTheSend)
            AtTheMembershipRead(1, () => _h.SectionStore.ReadsFail = true);
        else
            _h.SectionStore.ReadsFail = true;

        await Run(page, "Add");

        Assert.DoesNotContain(MembershipDirectoryStandIn.WriteCall, _dir.Calls);
        var row = Assert.Single(_h.AuditRows());
        Assert.Equal(AuthorizationRecheck.UnreadableNothingWritten, Text(row, "error"));
        AssertRefusalRow(row, "Authorization", foundAtRecheck: atTheSend);
        var shown = RenderedText(page);
        Assert.Contains(AuthorizationRecheck.UnreadableNothingWritten, shown, StringComparison.Ordinal);
        Assert.DoesNotContain(ProtectedMemberRefusal, shown, StringComparison.Ordinal);
        Assert.Equal(0, _h.AdminNotifications());
    }

    // ---- a batch ---------------------------------------------------------------------------------------------------

    // The permission goes between two members' writes: the first stands and is reported, the second is refused at the
    // service's ask and not written, the third is not attempted, and the page and the batch's row and mail say what was
    // written and what was not - never that nothing was.
    [Theory]
    [MemberData(nameof(Batches))]
    public async Task ABatchWhosePermissionGoesBetweenTwoWrites_StopsThere_AndSaysWhatWasWritten(string write)
    {
        var page = BatchPageFor(write);
        // Each member's write reads the membership twice, before and after: the third read is the second member's.
        AtTheMembershipRead(3, () => _h.Permitted = false);

        await RunBatch(page, write);

        Assert.Equal(1, _dir.Calls.Count(call => call == MembershipDirectoryStandIn.WriteCall));
        Assert.Equal(write == "Add", _dir.HasMember(GroupGuid, Id(0)));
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

    // After the operator's own permission stops a batch, nothing more is read or shown on that operator's authority: the
    // member list is not read again, and the result says so.
    [Theory]
    [MemberData(nameof(Batches))]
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
    [MemberData(nameof(Batches))]
    public async Task ABatchThatRanToItsEnd_ReadsTheMemberListOnce(string write)
    {
        var page = BatchPageFor(write);

        await RunBatch(page, write);

        Assert.Equal(3, _dir.Calls.Count(call => call == MembershipDirectoryStandIn.WriteCall));
        Assert.Equal(1, _service.MemberListReads);
    }

    // Refused at the first member's write: nothing was attempted, and the batch is recorded as the refusal it is.
    [Theory]
    [MemberData(nameof(Batches))]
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
        Assert.Contains(write == "Add" ? "The user was added to the group." : "The user was removed from the group.",
            RenderedText(page), StringComparison.Ordinal);
    }

    // The group is renamed and the removal does not take: the read-back, by the group's objectGUID, finds the member
    // still there, and the removal is NOT reported as done.
    [Theory]
    [InlineData("Remove")]
    [InlineData("Listed")]
    public async Task AGroupRenamedBeforeARemovalThatDidNotTake_IsNotReportedRemoved(string write)
    {
        var page = PageFor(write);
        AtTheMembershipRead(1, () =>
        {
            _dir.Move(GroupGuid, RenamedGroupDn);
            _dir.WritesFail = true;
        });

        await Run(page, write);

        Assert.True(_dir.HasMember(GroupGuid, Id(0)));
        Assert.Equal("Failed", Text(Assert.Single(_h.AuditRows()), "result"));
        var shown = RenderedText(page);
        Assert.DoesNotContain("removed from the group", shown, StringComparison.Ordinal);
        Assert.Contains("could not be confirmed", shown, StringComparison.Ordinal);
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
        Assert.DoesNotContain(write == "Add" ? "added to the group" : "removed from the group", shown, StringComparison.Ordinal);
    }

    // A batch whose last member's write could not be read back: that member is "Not confirmed" in the outcome table and
    // its row is Undetermined, and the batch - every other member done - is recorded Undetermined and mailed as not
    // confirmed, never as failed.
    [Theory]
    [MemberData(nameof(Batches))]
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

    // The caller's member-write right is read from the group that is written. The selected group grants the caller
    // nothing; it is moved once read, and another group that does grant the caller takes its name before the access list
    // is read: the replacement's grant is not the selected group's, and nothing is written.
    [Theory]
    [MemberData(nameof(Writes))]
    public async Task TheAccessListIsReadFromTheGroupWritten_NotFromAnotherThatTookItsName(string write)
    {
        var replacement = Guid.Parse("7a6b5c4d-3e2f-4a0b-9c8d-000000000bad");
        _dir.SetGrantsCaller(GroupGuid, false);
        var page = PageFor(write);
        var moved = false;
        _dir.Seen += call =>
        {
            if (call != MembershipDirectoryStandIn.DaclCall || moved)
                return;
            moved = true;
            _dir.Move(GroupGuid, RenamedGroupDn);
            _dir.Add(replacement, GroupDn, isGroup: true, grantsCaller: true);
        };

        await Run(page, write);

        Assert.True(moved);
        Assert.DoesNotContain(MembershipDirectoryStandIn.WriteCall, _dir.Calls);
        Assert.Equal(write != "Add", _dir.HasMember(GroupGuid, Id(0)));
        Assert.Equal("Failed", Text(Assert.Single(_h.AuditRows()), "result"));
        Assert.Contains("You are no longer permitted to manage this group's membership.", RenderedText(page), StringComparison.Ordinal);
    }

    // The group is gone by the time it is read back - a removal that did not take, or an add: the read-back is one
    // observation of the group itself, so a group that is not there is "could not be confirmed", never done.
    [Theory]
    [MemberData(nameof(Writes))]
    public async Task AGroupGoneAtTheReadBack_LeavesTheChangeNotConfirmed_NeverDone(string write)
    {
        var page = PageFor(write);
        _dir.WritesFail = write != "Add";
        var written = false;
        _dir.Seen += call =>
        {
            if (call == MembershipDirectoryStandIn.WriteCall)
                written = true;
            else if (written && call == MembershipDirectoryStandIn.MembershipCall)
                _dir.SetReadable(GroupGuid, false);
        };

        await Run(page, write);

        Assert.Contains(MembershipDirectoryStandIn.WriteCall, _dir.Calls);
        Assert.NotEqual("Success", Text(Assert.Single(_h.AuditRows()), "result"));
        var shown = RenderedText(page);
        Assert.Contains("could not be confirmed", shown, StringComparison.Ordinal);
        Assert.DoesNotContain(write == "Add" ? "added to the group" : "removed from the group", shown, StringComparison.Ordinal);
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
        Assert.Contains(write == "Add" ? "The user was added to the group." : "The user was removed from the group.",
            RenderedText(page), StringComparison.Ordinal);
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
        Assert.Contains(write == "Add" ? "The user was added to the group." : "The user was removed from the group.",
            RenderedText(page), StringComparison.Ordinal);
    }

    // ---- a change inside a read: after its names were read, before it answered ---------------------------------------

    public static TheoryData<string, string> WritesAndChanges()
    {
        var data = new TheoryData<string, string>();
        foreach (var write in new[] { "Add", "Remove", "Listed" })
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
        Assert.Equal(write != "Add", _dir.HasMember(GroupGuid, Id(0)));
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
        Assert.DoesNotContain(write == "Add" ? "added to the group" : "removed from the group", shown, StringComparison.Ordinal);
    }

    public static TheoryData<string, bool> WritesAndRefusals()
    {
        var data = new TheoryData<string, bool>();
        foreach (var write in new[] { "Add", "Remove", "Listed" })
            foreach (var refused in new[] { true, false })
                data.Add(write, refused);
        return data;
    }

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
        Assert.Equal(write != "Add", _dir.HasMember(GroupGuid, Id(0)));
        Assert.Equal("Failed", Text(Assert.Single(_h.AuditRows()), "result"));
        Assert.DoesNotContain(write == "Add" ? "added to the group" : "removed from the group", RenderedText(page), StringComparison.Ordinal);
    }

    // ---- one located controller -----------------------------------------------------------------------------------

    // One writable controller of the group's domain is located from the group's first read, and every call after it -
    // the group read again, its DACL, the membership read, the write and its read-back - names that controller.
    [Theory]
    [MemberData(nameof(Writes))]
    public async Task EveryReadAndTheWrite_NameTheOneLocatedController(string write)
    {
        var page = PageFor(write);

        await Run(page, write);

        Assert.Equal("Success", Text(Assert.Single(_h.AuditRows()), "result"));
        Assert.Equal("contoso.test", _dir.Served.Single(s => s.Call == MembershipDirectoryStandIn.LocateCall).Server);
        var after = _dir.ServersAfterLocation();
        Assert.Contains(MembershipDirectoryStandIn.DaclCall, _dir.Calls);
        Assert.Contains(MembershipDirectoryStandIn.WriteCall, _dir.Calls);
        Assert.True(after.Count >= 5, $"too few calls after the location: {after.Count}");
        Assert.All(after, server => Assert.Equal(MembershipDirectoryStandIn.Controller, server));
    }

    // No writable controller can be located: refused before the group's permissions or its membership are read, and
    // nothing is written.
    [Theory]
    [MemberData(nameof(Writes))]
    public async Task NoWritableControllerLocated_IsRefusedBeforeAnythingIsReadOrWritten(string write)
    {
        _dir.LocatorFailure = "No suitable domain controller was found (stand-in).";
        var page = PageFor(write);

        await Run(page, write);

        Assert.Empty(_dir.ServersAfterLocation());
        Assert.DoesNotContain(MembershipDirectoryStandIn.DaclCall, _dir.Calls);
        Assert.DoesNotContain(MembershipDirectoryStandIn.WriteCall, _dir.Calls);
        Assert.Equal(write != "Add", _dir.HasMember(GroupGuid, Id(0)));
        var row = Assert.Single(_h.AuditRows());
        Assert.Equal("Failed", Text(row, "result"));
        AssertRefusalRow(row, GroupManagementService.ControllerLocationStep, foundAtRecheck: false);
        var shown = RenderedText(page);
        Assert.Contains("No writable domain controller of the group's domain could be located", shown, StringComparison.Ordinal);
        Assert.Contains("the membership was not read and nothing was written.", shown, StringComparison.Ordinal);
    }

    // ---- a member not where it was checked --------------------------------------------------------------------------

    public static TheoryData<string, bool> Moves()
    {
        var data = new TheoryData<string, bool>();
        foreach (var write in new[] { "Add", "Remove", "Listed" })
            foreach (var intoAnotherContainer in new[] { true, false })
                data.Add(write, intoAnotherContainer);
        return data;
    }

    // The member is moved - into a protected container, or renamed where it is - once its protection check is made and
    // before the write's preparation reads it again by objectGUID: the write would reach it on its earlier clearance, so
    // nothing is written and the refusal says why, recorded as nothing attempted.
    [Theory]
    [MemberData(nameof(Moves))]
    public async Task AMemberMovedSinceItsCheck_IsRefused_AndNothingIsWritten(string write, bool intoAnotherContainer)
    {
        var page = PageFor(write);
        var moved = false;
        _dir.Seen += call =>
        {
            if (call != MembershipDirectoryStandIn.LocateCall || moved)
                return;
            moved = true;
            _dir.Move(Id(0), intoAnotherContainer ? "CN=Jo Doe,OU=Protected,DC=contoso,DC=test" : RenamedMemberDn);
        };

        await Run(page, write);

        Assert.True(moved);
        Assert.DoesNotContain(MembershipDirectoryStandIn.WriteCall, _dir.Calls);
        Assert.Equal(write != "Add", _dir.HasMember(GroupGuid, Id(0)));
        var row = Assert.Single(_h.AuditRows());
        Assert.Equal("Failed", Text(row, "result"));
        AssertRefusalRow(row, GroupManagementService.ChangedSinceCheckedStep, foundAtRecheck: false);
        Assert.Contains("The member changed in the directory since it was checked; nothing was written; load the group again.",
            RenderedText(page), StringComparison.Ordinal);
    }

    // ---- the page --------------------------------------------------------------------------------------------------

    private static string ActionOf(string write) => write == "Add" ? "SelfServiceGroups_AddMember" : "SelfServiceGroups_RemoveMember";

    private static string BatchActionOf(string write) => write == "Add" ? "SelfServiceGroups_BulkAddMembers" : "SelfServiceGroups_BulkRemoveMembers";

    private static GroupMember Listed((string Upn, string Name, string Dn, string Guid) person) => new()
    {
        ObjectGuid = person.Guid,
        DistinguishedName = person.Dn,
        DisplayName = person.Name,
        Identity = person.Upn,
        Kind = "User",
        IsRemovable = true,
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
        if (write != "Add")
            _dir.AddMember(GroupGuid, Id(0));
        return NewPage(write == "Add" ? [] : [Listed(People[0])]);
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
                new BulkIdentityList.Line(i + 1, person.Upn), BulkIdentityList.Status.Resolved,
                new BulkIdentityList.Candidate(person.Dn, "user", person.Name, person.Name, person.Upn, null, person.Upn, person.Guid), ""))
                .ToList());
        }

        return page;
    }

    private Page NewPage(List<GroupMember> members)
    {
        var page = new Page();
        SetProperty(page, "GroupService", _service);
        SetProperty(page, "Audit", _h.Audit);
        SetProperty(page, "Email", _h.Email);
        SetProperty(page, "AuthStateProvider", _h.AuthState);
        SetProperty(page, "AuthorizationService", _h.Authorization);
        SetProperty(page, "Revocation", _h.Revocation);
        SetProperty(page, "Progress", _progress);
        SetProperty(page, "Logger", NullLogger<Page>.Instance);
        SetProperty(page, "ClientInfo", _h.ClientInfo);
        SetField(page, "currentUser", Operator);
        SetField(page, "clientIpAddress", "10.0.0.5");
        SetField(page, "authChecked", true);
        SetField(page, "callerSid", CallerSid);
        SetField(page, "selected", Finance);
        SetField(page, "groupMembers", members);
        return page;
    }

    private static Task Run(Page page, string write) => write switch
    {
        "Add" => Call(page, "ChangeMember", MembershipOperation.Add, People[0].Upn),
        "Remove" => Call(page, "ChangeMember", MembershipOperation.Remove, People[0].Upn),
        _ => Call(page, "RemoveListedMember", Listed(People[0])),
    };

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

    /// <summary>
    /// The real write paths, with the member resolved as the stand-in holds the people, the module's credential handed
    /// over and the session opened on the stand-in directory. The member list reload answers from the directory.
    /// </summary>
    private sealed class StandInSelfService(ProtectedPrincipalService protection, ProtectedPrincipalServicerService servicers, MembershipDirectoryStandIn dir)
        : SelfServiceGroupService(null!, protection, servicers, NullLogger<SelfServiceGroupService>.Instance)
    {
        private int _memberLookups;

        public int MemberLookups => _memberLookups;

        internal override Runspace CreateDirectoryRunspace() => dir.Session();

        internal override Task<ModuleCredentialLookup> LookupCredentialsAsync(string purpose) =>
            Task.FromResult(new ModuleCredentialLookup(("svc-selfservice", "not-a-secret", "CONTOSO"), ModuleCredentialFailure.None));

        internal override ResolvedDirectoryPrincipal? ResolveUserMember((string username, string password, string domain) creds, string memberIdentity) =>
            Principal(People.Single(p => p.Upn == memberIdentity));

        internal override ResolvedDirectoryPrincipal? ResolveListedMemberByGuid(
            (string username, string password, string domain) creds, string memberObjectGuid, string? memberDn) =>
            Principal(People.Single(p => p.Guid == memberObjectGuid));

        private int _memberListReads;

        public int MemberListReads => _memberListReads;

        public override Task<IReadOnlyList<GroupMember>> GetGroupMembersAsync(
            string callerSid, IReadOnlyCollection<string> callerGroupSids, IReadOnlyCollection<string> denyOnlySids, string groupObjectGuid)
        {
            Interlocked.Increment(ref _memberListReads);
            return Task.FromResult<IReadOnlyList<GroupMember>>(People.Where(p => dir.HasMember(GroupGuid, Guid.Parse(p.Guid))).Select(Listed).ToList());
        }

        private ResolvedDirectoryPrincipal Principal((string Upn, string Name, string Dn, string Guid) person)
        {
            Interlocked.Increment(ref _memberLookups);
            // The member as the directory holds it when it is resolved: by the name it has then.
            return new ResolvedDirectoryPrincipal("Test-AD", person.Name, person.Upn, null, person.Upn, dir.DnOf(Guid.Parse(person.Guid)), person.Guid, null);
        }
    }
}
