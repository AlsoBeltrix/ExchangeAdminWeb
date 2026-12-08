using System.Collections;
using System.Management.Automation.Runspaces;
using System.Reflection;
using System.Text.Json;
using ExchangeAdminWeb.Models;
using ExchangeAdminWeb.Services;
using ExchangeAdminWeb.Services.Storage;
using Microsoft.AspNetCore.Components.Rendering;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Page = ExchangeAdminWeb.Components.Pages.ConferenceRooms;

namespace ExchangeAdminWeb.Tests;

/// <summary>
/// The Conference Rooms page's single-room writes ask the operator's permission immediately before each one is sent: an
/// operator whose permission is withdrawn, whose permission's store cannot be read, or whose circuit is marked revoked
/// after the page's first ask and the room's reads is refused at the write - nothing more is sent, and what was written
/// before is said.
/// </summary>
/// <remarks>
/// A real <see cref="Page"/> with its injected services set through reflection, over the real
/// <see cref="ConferenceRoomService"/> on <see cref="ExchangeWriteHarness"/> (its stand-in Exchange and directory record
/// every call), the real <see cref="ConferenceRoomBinder"/> scripted to a synced room, and the permission of
/// <see cref="RecheckBeforeWriteHarness"/>. Nothing here reaches Exchange, a directory, a vault or the network.
/// </remarks>
public sealed class ConferenceRoomRecheckBeforeWriteTests : IDisposable
{
    private const string Typed = "room1@contoso.test";
    private static readonly Guid Checked = Guid.Parse("0f0f0f0f-1111-4222-8333-444444444444");
    private const string CheckedObject = "5a5a5a5a-0000-4000-8000-000000000001";
    private const string FinderAction = "ConferenceRooms_SetMetadata";

    private readonly ExchangeWriteHarness _h = new();
    private readonly RecheckBeforeWriteHarness _r = new();

    public ConferenceRoomRecheckBeforeWriteTests()
    {
        _h.AddMailbox(Typed, Checked, recipientTypeDetails: "RoomMailbox");
        _h.DirectoryObjects[CheckedObject] = new Hashtable
        {
            ["ObjectGUID"] = Guid.Parse(CheckedObject),
            ["DistinguishedName"] = "CN=Room 1,OU=Rooms,DC=contoso,DC=test",
        };
    }

    public void Dispose()
    {
        _r.Dispose();
        _h.Dispose();
    }

    // ---- Room Finder: the first write ----

    [Theory]
    [InlineData("withdrawn")]
    [InlineData("revoked")]
    [InlineData("marked")]
    public async Task APermissionWithdrawnAfterTheRoomIsRead_RefusesSetPlace_AndSendsNothing(string how)
    {
        // The room's read is the last step before Set-Place's ask: the page's first ask has passed by then.
        _h.AtCall = command => { if (command == "Get-Mailbox") Withdraw(how); };

        var banner = await SetUpTheRoom();

        Assert.DoesNotContain("Set-Place", Sent());
        Assert.DoesNotContain("Set-ADUser", Sent());
        Assert.False(banner.Success);
        Assert.False(banner.Partial);
        Assert.Equal("Authorization denied.", banner.Message);
        var row = Assert.Single(FinderRows());
        Assert.Equal("Authorization denied.", RecheckBeforeWriteHarness.Text(row, "error"));
        RecheckBeforeWriteHarness.AssertRefusalRow(row, WriteRefusal.AuthorizationStep, foundAtRecheck: true);
        Assert.Equal(0, _r.AdminNotifications());
        Assert.Contains("Authorization denied.", RenderedText());
    }

    [Fact]
    public async Task APermissionWhoseStoreCannotBeReadAtSetPlace_RefusesIt_SayingSo()
    {
        _h.AtCall = command => { if (command == "Get-Mailbox") _r.PermissionStoreUnreadable = true; };

        var banner = await SetUpTheRoom();

        Assert.DoesNotContain("Set-Place", Sent());
        Assert.Equal(AuthorizationRecheck.UnreadableNothingWritten, banner.Message);
        var row = Assert.Single(FinderRows());
        Assert.Equal(AuthorizationRecheck.UnreadableNothingWritten, RecheckBeforeWriteHarness.Text(row, "error"));
        RecheckBeforeWriteHarness.AssertRefusalRow(row, WriteRefusal.AuthorizationStep, foundAtRecheck: true);
        Assert.Equal(0, _r.AdminNotifications());
    }

    [Fact]
    public async Task APermissionThatHolds_SendsEveryWrite()
    {
        var banner = await SetUpTheRoom();

        Assert.True(banner.Success, banner.Message);
        Assert.Equal(["Set-Place", "Set-ADUser", "Set-MailboxRegionalConfiguration", "Set-MailboxCalendarConfiguration"], Writes());
        var row = Assert.Single(FinderRows());
        Assert.Equal("Success", RecheckBeforeWriteHarness.Text(row, "result"));
        Assert.Equal(1, _r.AdminNotifications());
    }

    [Fact]
    public async Task TheFirstAsk_ReadsTheAccountItBindsTheRowTo()
    {
        // The page loaded as one name; the account the ask reads is the one the row carries.
        RecheckBeforeWriteHarness.SetField(_page.Value, "currentUser", "stale-name");

        await SetUpTheRoom();

        Assert.Equal("operator", RecheckBeforeWriteHarness.Text(Assert.Single(FinderRows()), "user"));
    }

    // ---- every row and mail of a set-up names the account its first ask read, with that account's address ----

    // The page opened under one account and the set-up clicked under another, who is allowed: the row and the mail name
    // the account that clicked.
    [Fact]
    public async Task AnAllowedSetUp_ClickedUnderAnotherAccount_IsRecordedAndMailedUnderTheAccountThatClicked()
    {
        ClickActorCases.OpenedByAnotherAccount(_r, _page.Value);

        var banner = await SetUpTheRoom();

        Assert.True(banner.Success, banner.Message);
        Assert.Equal(1, _r.AdminNotifications());
        ClickActorCases.AssertEveryRecordNames(FinderRows(), _r.Email, ClickActorCases.Clicker, ClickActorCases.CircuitAddress);
    }

    // With no circuit address, each account has its own: the row, allowed or refused, carries the address of the account
    // that clicked; with no account read, Unknown, never the page-opener's.
    [Theory]
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(false, true)]
    public async Task ASetUpWithNoCircuitAddress_CarriesTheAddressOfTheAccountItNames(bool allowed, bool readNoAccount)
    {
        ClickActorCases.OpenedByAnotherAccount(_r, _page.Value, noCircuitAddress: true);
        if (readNoAccount)
            _r.SignInWithoutAnAccountSid();
        _r.Permitted = allowed;

        var banner = await SetUpTheRoom();

        Assert.Equal(allowed, banner.Success);
        ClickActorCases.AssertEveryRecordNames(FinderRows(), _r.Email, readNoAccount ? null : ClickActorCases.Clicker,
            readNoAccount ? "Unknown" : ClickActorCases.ClickerAddress);
    }

    // Set-Place's ask refuses after the circuit came to hold yet another account while the room was read: the refusal is
    // recorded under the account that clicked, with its address.
    [Fact]
    public async Task ARefusalAtALaterAsk_AfterTheAccountChangedAgain_IsRecordedUnderTheAccountThatClicked()
    {
        ClickActorCases.OpenedByAnotherAccount(_r, _page.Value, noCircuitAddress: true);
        _h.AtCall = command => { if (command == "Get-Mailbox") _r.SignInAs(ClickActorCases.Other, ClickActorCases.OtherSid); };

        await SetUpTheRoom();

        Assert.DoesNotContain("Set-Place", Sent());
        RecheckBeforeWriteHarness.AssertRefusalRow(Assert.Single(FinderRows()), WriteRefusal.AccountChangedStep, foundAtRecheck: true);
        ClickActorCases.AssertEveryRecordNames(FinderRows(), _r.Email, ClickActorCases.Clicker, ClickActorCases.ClickerAddress);
    }

    // A signed-in account whose name throws when read: the set-up completes as it would have, nothing escapes the handler,
    // and its row and mail name no account rather than the page-opener.
    [Fact]
    public async Task AnAccountWhoseNameThrows_SetsUpAsItWouldHave_AndNamesNoAccount()
    {
        ClickActorCases.OpenedByAnotherAccount(_r, _page.Value);
        _r.SignInWithANameThatThrows(ClickActorCases.ClickerSid);

        var banner = await SetUpTheRoom();

        Assert.True(banner.Success, banner.Message);
        ClickActorCases.AssertEveryRecordNames(FinderRows(), _r.Email, null, ClickActorCases.CircuitAddress);
    }

    // Opened under one account with no circuit address, a set-up completed under another: a ticket refusal made
    // afterwards, before any check, names the account that clicked, at that account's own address.
    [Fact]
    public async Task ATicketRefusalAfterASetUpUnderAnotherAccount_NamesTheClicker_AtTheClickersAddress()
    {
        ClickActorCases.OpenedByAnotherAccount(_r, _page.Value, noCircuitAddress: true);
        var banner = await SetUpTheRoom();
        Assert.True(banner.Success, banner.Message);
        var before = FinderRows().Count;

        RecheckBeforeWriteHarness.SetField(_page.Value, "ticketNumber", "");
        var refused = await SetUpTheRoom();

        Assert.False(refused.Success);
        var row = Assert.Single(FinderRows().Skip(before));
        Assert.Equal(ClickActorCases.RowUser(ClickActorCases.Clicker), RecheckBeforeWriteHarness.Text(row, "user"));
        Assert.Equal(ClickActorCases.ClickerAddress, RecheckBeforeWriteHarness.Text(row, "ip"));
    }

    // ---- Room Finder: a write after the first ----

    [Theory]
    [InlineData("Set-Place", "Set-ADUser", "Partial: Building/Capacity/Floor were set in Exchange Online. City/State/Country were not written: Not attempted: the re-check of your permission refused it (Authorization denied). Not attempted after it: the time zone and working hours.")]
    [InlineData("Set-ADUser", "Set-MailboxRegionalConfiguration", "Partial: metadata and City/State/Country were set, but the time zone and working hours were not written: Not attempted: the re-check of your permission refused it (Authorization denied).")]
    [InlineData("Set-MailboxRegionalConfiguration", "Set-MailboxCalendarConfiguration", "Partial: metadata, City/State/Country and the time zone were set, but the working hours were not written: Not attempted: the re-check of your permission refused it (Authorization denied).")]
    public async Task APermissionWithdrawnBetweenTwoWrites_KeepsTheFirst_AndSendsNotTheSecond(string written, string withheld, string said)
    {
        _h.AtCall = command => { if (command == written) _r.Permitted = false; };

        var banner = await SetUpTheRoom();

        Assert.Contains(written, Sent());
        Assert.DoesNotContain(withheld, Sent());
        Assert.False(banner.Success);
        Assert.True(banner.Partial);
        Assert.Equal(said, banner.Message);
        // Recorded as the partial it is - what was written and what was not attempted - never as a refusal that wrote nothing.
        var row = Assert.Single(FinderRows());
        Assert.Equal(said, RecheckBeforeWriteHarness.Text(row, "error"));
        Assert.Null(RecheckBeforeWriteHarness.Text(row, "refusedAt"));
        Assert.DoesNotContain("Nothing was written", said);
        var notice = Assert.Single(_r.AdminNotices());
        Assert.False(notice.Success);
        Assert.Equal(said, notice.Error);
        Assert.Contains(said, RenderedText());
    }

    [Fact]
    public async Task AStoreThatCannotBeReadBetweenTwoWrites_IsSaidAsThat()
    {
        _h.AtCall = command => { if (command == "Set-Place") _r.PermissionStoreUnreadable = true; };

        var banner = await SetUpTheRoom();

        Assert.DoesNotContain("Set-ADUser", Sent());
        Assert.True(banner.Partial);
        Assert.Contains($"City/State/Country were not written: Not attempted: {AuthorizationRecheck.Unreadable}", banner.Message);
        Assert.DoesNotContain("denied", banner.Message);
    }

    // ---- Room Finder: the room list ----

    private static readonly string List = ConferenceRoomService.BuildRoomListName("Building 1");

    [Theory]
    [InlineData("cloud list", "Add-DistributionGroupMember")]
    [InlineData("no list yet", "New-DistributionGroup")]
    [InlineData("synced list", "Set-ADGroup")]
    public async Task APermissionWithdrawnAfterTheWorkingHours_SendsNoRoomListWrite(string list, string withheld)
    {
        WithTheRoomList(list);
        _h.AtCall = command => { if (command == "Set-MailboxCalendarConfiguration") _r.Permitted = false; };

        var banner = await SetUpTheRoom();

        Assert.Contains("Set-MailboxCalendarConfiguration", Sent());
        Assert.DoesNotContain(withheld, Sent());
        Assert.DoesNotContain("Add-DistributionGroupMember", Sent());
        Assert.DoesNotContain("Set-ADGroup", Sent());
        Assert.True(banner.Partial);
        AssertThePartial(banner, $"Partial: room metadata was set, but the room was not added to room list '{List}': "
            + "Not attempted: the re-check of your permission refused it (Authorization denied).");
    }

    [Fact]
    public async Task APermissionWithdrawnAfterTheListIsCreated_SendsNotTheAdd_AndSaysTheListWasCreated()
    {
        WithTheRoomList("no list yet");
        _h.AtCall = command => { if (command == "New-DistributionGroup") _r.Permitted = false; };

        var banner = await SetUpTheRoom();

        Assert.Contains("New-DistributionGroup", Sent());
        Assert.DoesNotContain("Add-DistributionGroupMember", Sent());
        AssertThePartial(banner, $"Partial: room metadata was set and room list '{List}' was created (identity {ExchangeWriteHarness.DefaultCreatedListGuid}), but the room was not added to it: "
            + "Not attempted: the re-check of your permission refused it (Authorization denied).");
    }

    [Fact]
    public async Task AStoreThatCannotBeReadAtTheRoomListAdd_IsSaidAsThat()
    {
        WithTheRoomList("cloud list");
        _h.AtCall = command => { if (command == "Set-MailboxCalendarConfiguration") _r.PermissionStoreUnreadable = true; };

        var banner = await SetUpTheRoom();

        Assert.DoesNotContain("Add-DistributionGroupMember", Sent());
        Assert.EndsWith($"Not attempted: {AuthorizationRecheck.Unreadable}", banner.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("denied", banner.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("cloud list", "Add-DistributionGroupMember")]
    [InlineData("synced list", "Set-ADGroup")]
    public async Task APermissionThatHolds_AddsTheRoomToItsList(string list, string add)
    {
        WithTheRoomList(list);

        var banner = await SetUpTheRoom();

        Assert.True(banner.Success, banner.Message);
        Assert.Contains(add, Sent());
    }

    // No writable controller of the synced list's group's domain is located for an on-premises add the row's preflight did
    // not locate one for: the add is refused there, before its ask - a permission withdrawn while the add looks up the
    // list's group is not what the administrator is told - and what was written before stands and is said.
    [Fact]
    public async Task NoControllerLocatedForTheOnPremAdd_RefusesItBeforeItsAsk_AndSaysWhy()
    {
        // The room is on the list in Exchange when the preflight looks, so the preflight asks nothing on-premises, and off it
        // by the time of the add, which locates a controller itself.
        WithTheRoomList("synced list");
        _h.ListMembers.Add(Typed);
        _h.AtSetPlace = () => _h.ListMembers.Clear();
        _h.FailuresAfterSetPlace["Get-ADDomainController"] = "The locator is unavailable.";
        _h.AtCall = command => { if (command == "Get-ADGroup" && Sent().Contains("Set-Place")) _r.Permitted = false; };

        var banner = await SetUpTheRoom();

        Assert.Contains("Set-MailboxCalendarConfiguration", Sent());
        Assert.DoesNotContain("Set-ADGroup", Sent());
        Assert.Null(banner.RecheckRefusal);
        AssertThePartial(banner, $"Partial: room metadata was set, but the room was not added to room list '{List}': no writable domain controller of the domain "
            + $"of its on-premises group {ExchangeWriteHarness.DirectoryGroupDn(ExchangeWriteHarness.DefaultDirectoryGroupGuid)} could be located "
            + "(The locator is unavailable), so nothing was sent to add the room.");
        // The metadata this row wrote stands, so the row is partly written; nothing was in place before it.
        var row = Assert.Single(FinderRows());
        Assert.True(row.GetProperty(ConferenceRoomService.PartiallyWrittenAuditKey).GetBoolean());
        Assert.Empty(row.GetProperty(ConferenceRoomService.AlreadyInPlaceAuditKey).EnumerateArray());
    }

    // No writable controller of the synced list's group's domain is located by the room-list preflight: the row is refused
    // there, before any write and before the first ask - a permission withdrawn as the list's group is looked up is not what
    // the administrator is told - and the row records nothing written and nothing in place.
    [Fact]
    public async Task NoControllerLocatedByTheRoomListPreflight_RefusesTheRowBeforeAnyWriteOrAsk_AndSaysWhy()
    {
        // The City/State/Country preflight locates a controller of the room's domain first; the room-list preflight's
        // locate, the second, names none.
        WithTheRoomList("synced list");
        var locates = 0;
        _h.AtCall = command =>
        {
            if (command == "Get-ADGroup")
                _r.Permitted = false;
            if (command == "Get-ADDomainController" && ++locates == 2)
                _h.DomainControllers["contoso.test"] = null;
        };

        var banner = await SetUpTheRoom();

        Assert.Empty(Writes());
        Assert.DoesNotContain("Set-ADGroup", Sent());
        Assert.False(banner.Success);
        Assert.False(banner.Partial);
        Assert.Null(banner.RecheckRefusal);
        var said = $"Room list '{List}' is synchronized from on-premises, and no writable domain controller of the domain of its on-premises group "
            + $"{ExchangeWriteHarness.DirectoryGroupDn(ExchangeWriteHarness.DefaultDirectoryGroupGuid)} could be located (the locator named no domain controller), "
            + "so the room cannot be added to it. Nothing was written.";
        Assert.Equal(2, locates);
        Assert.Equal(said, banner.Message);
        var row = Assert.Single(FinderRows());
        Assert.Equal(said, RecheckBeforeWriteHarness.Text(row, "error"));
        Assert.False(row.GetProperty(ConferenceRoomService.PartiallyWrittenAuditKey).GetBoolean());
        Assert.Empty(row.GetProperty(ConferenceRoomService.AlreadyInPlaceAuditKey).EnumerateArray());
        Assert.Contains(said, RenderedText());
    }

    private void WithTheRoomList(string list)
    {
        RecheckBeforeWriteHarness.SetField(_page.Value, "building", "Building 1");
        if (list == "no list yet")
        {
            _h.MissingLists.Add(List);
            _h.MissingLists.Add(ConferenceRoomService.BuildLegacyRoomListName("Building 1"));
        }
        else if (list == "synced list")
        {
            _h.ListSyncState[List] = true;
        }
    }

    private void AssertThePartial(RoomOperationResult banner, string said)
    {
        Assert.False(banner.Success);
        Assert.True(banner.Partial);
        Assert.Equal(said, banner.Message);
        var row = Assert.Single(FinderRows());
        Assert.Equal(said, RecheckBeforeWriteHarness.Text(row, "error"));
        Assert.Null(RecheckBeforeWriteHarness.Text(row, "refusedAt"));
        var notice = Assert.Single(_r.AdminNotices());
        Assert.Equal(said, notice.Error);
        Assert.Contains(said, RenderedText());
    }

    // ---- Room Finder: a reply lost ----
    // Each Exchange Online send of the apply read by the rule Room Type's writes are read by: sent and not answered, it is
    // not confirmed - its own outcome in the step list, the row filed Undetermined, the mail NOT CONFIRMED - and nothing
    // after it is sent; a refusal still reads failed; a read-back the flow already makes that shows the write makes it done.

    private const string LostReply = "The request was canceled due to the configured HttpClient.Timeout of 100 seconds elapsing.";
    private const string NotKnown = "Exchange's answer to the command was not received (The request was canceled due to the configured HttpClient.Timeout of 100 seconds elapsing).";

    public static TheoryData<string, string, string, string> LostSends => new()
    {
        { "Set-Place", "Set-Place", "Set-ADUser",
            $"Not confirmed: whether Building/Capacity/Floor were set in Exchange Online is not known: {NotKnown} Read back, the room's place does not show the values sent."
            + $" Not attempted after it: City/State/Country, the time zone and working hours, adding the room to room list '{List}'. Check the room in Exchange Online before re-running." },
        { "Set-MailboxRegionalConfiguration", "Set-Timezone/WorkDays", "Set-MailboxCalendarConfiguration",
            $"Partial: metadata and City/State/Country were set, but whether the time zone was set is not known: {NotKnown} Read back, the room's time zone is not the one sent."
            + $" Not attempted after it: the working hours, adding the room to room list '{List}'. Check the room in Exchange Online before re-running." },
        { "Set-MailboxCalendarConfiguration", "Set-Timezone/WorkDays", "Add-DistributionGroupMember",
            $"Partial: metadata, City/State/Country and the time zone were set, but whether the working hours were set is not known: {NotKnown}"
            + $" Not attempted after it: adding the room to room list '{List}'. Check the room in Exchange Online before re-running." },
        { "New-DistributionGroup", $"Create room list '{List}'", "Add-DistributionGroupMember",
            $"Partial: room metadata was set, but whether room list '{List}' was created is not known: {NotKnown} The room was not added to it. Check the room in Exchange Online before re-running." },
        { "Add-DistributionGroupMember", $"Add to '{List}'", "Set-ADGroup",
            $"Partial: room metadata was set, but whether the room was added to room list '{List}' is not known: {NotKnown} Read again, the list did not show the room. Check the room in Exchange Online before re-running." },
    };

    [Theory]
    [MemberData(nameof(LostSends))]
    public async Task ASendWhoseReplyIsLost_IsNotConfirmed_InTheSteps_TheBanner_TheRecordAndTheMail(string send, string stage, string notSentAfter, string said)
    {
        WithTheRoomList(send == "New-DistributionGroup" ? "no list yet" : "cloud list");
        _h.Failures[send] = new TaskCanceledException(LostReply);

        var banner = await SetUpTheRoom();

        Assert.Single(_h.CallsTo(send));
        Assert.DoesNotContain(notSentAfter, Sent());
        Assert.False(banner.Success);
        Assert.True(banner.Undetermined);
        Assert.Equal(send != "Set-Place", banner.Partial);
        Assert.Equal(said, banner.Message);
        Assert.DoesNotContain("failed", banner.Message, StringComparison.OrdinalIgnoreCase);
        // Its own outcome in the step list: neither done nor failed.
        var step = Assert.Single(banner.Steps, s => s.NotConfirmed);
        Assert.Equal(stage, step.Stage);
        Assert.False(step.Success);
        Assert.StartsWith($"Not confirmed: {send} was sent, and {NotKnown}", step.Error, StringComparison.Ordinal);
        Assert.DoesNotContain(banner.Steps, s => !s.Success && !s.NotConfirmed);
        var row = Assert.Single(FinderRows());
        Assert.Equal("Undetermined", RecheckBeforeWriteHarness.Text(row, "result"));
        Assert.Equal(said, RecheckBeforeWriteHarness.Text(row, "error"));
        var mail = Assert.Single(_r.AdminMails());
        Assert.Contains("NOT CONFIRMED", mail.Subject, StringComparison.Ordinal);
        Assert.Equal(said, Assert.Single(_r.AdminNotices()).Error);
        var rendered = RenderedText();
        Assert.Contains(said, rendered);
        Assert.Contains($"? {stage}", System.Text.RegularExpressions.Regex.Replace(rendered, @"\s+", " "));
        Assert.Contains("This step was sent and its outcome could not be confirmed - check the room before re-running.", RenderedTitles());
    }

#pragma warning disable BL0006 // the render tree is read as the renderer reads it
    // The hover tips (title attributes) the page renders.
    private List<string> RenderedTitles()
    {
        using var builder = new RenderTreeBuilder();
        typeof(Page).GetMethod("BuildRenderTree", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(_page.Value, [builder]);
        var frames = builder.GetFrames();
        return frames.Array.Take(frames.Count)
            .Where(frame => frame.FrameType == Microsoft.AspNetCore.Components.RenderTree.RenderTreeFrameType.Attribute && frame.AttributeName == "title")
            .Select(frame => frame.AttributeValue?.ToString() ?? "")
            .ToList();
    }
#pragma warning restore BL0006

    [Theory]
    [InlineData("Set-Place", "Set-ADUser")]
    [InlineData("Set-MailboxRegionalConfiguration", "Set-MailboxCalendarConfiguration")]
    [InlineData("Set-MailboxCalendarConfiguration", "Add-DistributionGroupMember")]
    [InlineData("New-DistributionGroup", "Add-DistributionGroupMember")]
    [InlineData("Add-DistributionGroupMember", "Set-ADGroup")]
    public async Task ASendExchangeOnlineRefuses_StillReadsFailed(string send, string notSentAfter)
    {
        WithTheRoomList(send == "New-DistributionGroup" ? "no list yet" : "cloud list");
        // The create's "already exists" keeps the meaning the row gives it: a failure, and no add after it.
        _h.Failures[send] = send == "New-DistributionGroup"
            ? ExchangeWriteHarness.Refused($"The name '{List}' already exists.", System.Management.Automation.ErrorCategory.ResourceExists)
            : ExchangeWriteHarness.Refused("The stand-in refuses the change.");

        var banner = await SetUpTheRoom();

        Assert.Single(_h.CallsTo(send));
        Assert.DoesNotContain(notSentAfter, Sent());
        Assert.False(banner.Success);
        Assert.False(banner.Undetermined);
        Assert.DoesNotContain(banner.Steps, s => s.NotConfirmed);
        Assert.DoesNotContain("not known", banner.Message, StringComparison.Ordinal);
        Assert.Equal("Failed", RecheckBeforeWriteHarness.Text(Assert.Single(FinderRows()), "result"));
        // Refused at Set-Place, nothing was written: FAILED. Refused after Set-Place wrote the metadata: PARTIAL.
        Assert.Contains(send == "Set-Place" ? " - FAILED - " : " - PARTIAL - ", Assert.Single(_r.AdminMails()).Subject, StringComparison.Ordinal);
    }

    // Exchange Online's own "already a member" names the room by its address and the list by its name, where the add sent
    // their GUIDs; the shared rule reads a refusal that names objects the command did not send as an outcome not known.
    private static readonly string AlreadyAMember = $"The recipient \"{Typed}\" is already a member of the group \"{List}\".";

    [Fact]
    public async Task ACloudAddAnsweredAlreadyAMember_OnAListThatReadAgainDoesNotHoldTheRoom_IsNotConfirmed()
    {
        WithTheRoomList("cloud list");
        _h.Failures["Add-DistributionGroupMember"] = ExchangeWriteHarness.Refused(AlreadyAMember, System.Management.Automation.ErrorCategory.ResourceExists);

        var banner = await SetUpTheRoom();

        var said = $"Partial: room metadata was set, but whether the room was added to room list '{List}' is not known: "
            + $"the command failed with an error that does not show whether it took effect ({AlreadyAMember.TrimEnd('.')}). "
            + "Read again, the list did not show the room. Check the room in Exchange Online before re-running.";
        Assert.False(banner.Success);
        Assert.True(banner.Partial);
        Assert.True(banner.Undetermined);
        Assert.Equal(said, banner.Message);
        var step = Assert.Single(banner.Steps, s => s.NotConfirmed);
        Assert.Equal($"Add to '{List}'", step.Stage);
        Assert.DoesNotContain(banner.Steps, s => s.Stage == $"Already in '{List}'");
        var row = Assert.Single(FinderRows());
        Assert.Equal("Undetermined", RecheckBeforeWriteHarness.Text(row, "result"));
        Assert.Contains("NOT CONFIRMED", Assert.Single(_r.AdminMails()).Subject, StringComparison.Ordinal);
        Assert.Contains(said, RenderedText());
    }

    [Fact]
    public async Task ACloudAddAnsweredAlreadyAMember_OnAListThatReadAgainHoldsTheRoom_IsAlreadyIn()
    {
        WithTheRoomList("cloud list");
        _h.AtCall = command => { if (command == "Add-DistributionGroupMember") _h.ListMembers.Add(Typed); };
        _h.Failures["Add-DistributionGroupMember"] = ExchangeWriteHarness.Refused(AlreadyAMember, System.Management.Automation.ErrorCategory.ResourceExists);

        var banner = await SetUpTheRoom();

        Assert.True(banner.Success, banner.Message);
        Assert.False(banner.Undetermined);
        var step = Assert.Single(banner.Steps, s => s.Stage == $"Already in '{List}'");
        Assert.True(step.Success);
        Assert.DoesNotContain(banner.Steps, s => s.NotConfirmed);
        Assert.Equal("Success", RecheckBeforeWriteHarness.Text(Assert.Single(FinderRows()), "result"));
        Assert.Contains("SUCCESS", Assert.Single(_r.AdminMails()).Subject, StringComparison.Ordinal);
        // The membership was found, not made: the success says so in the result's message (a job's row keeps it), the
        // audit row's closed list and the mail's own row - and stays a success.
        Assert.Equal(step.Error, banner.AlreadyInPlace);
        Assert.EndsWith($" {step.Error}", banner.Message, StringComparison.Ordinal);
        var row = Assert.Single(FinderRows());
        Assert.Equal([ConferenceRoomService.RoomListMembershipInPlace],
            row.GetProperty(ConferenceRoomService.AlreadyInPlaceAuditKey).EnumerateArray().Select(e => e.GetString()));
        var details = (IReadOnlyDictionary<string, string>)Assert.Single(_r.Email.ReceivedCalls(),
            c => c.GetMethodInfo().Name == nameof(EmailService.SendAdminNotificationAsync)).GetArguments()[5]!;
        Assert.Equal(step.Error, details[ConferenceRoomService.AlreadyInPlaceNotificationRow]);
    }

    [Fact]
    public async Task ACreateAnsweredThatTheNameIsInUse_InExchangeOnlinesWords_StillReadsFailed()
    {
        // *Assumption, not probed:* Exchange Online's wording for a name already taken, quoting the name the create sent.
        WithTheRoomList("no list yet");
        var inUse = $"The name \"{List}\" is already being used. Please try another name.";
        _h.Failures["New-DistributionGroup"] = ExchangeWriteHarness.Refused(inUse, System.Management.Automation.ErrorCategory.ResourceExists);

        var banner = await SetUpTheRoom();

        Assert.DoesNotContain("Add-DistributionGroupMember", Sent());
        Assert.False(banner.Success);
        Assert.True(banner.Partial);
        Assert.False(banner.Undetermined);
        Assert.Equal($"Partial: room metadata was set, but adding the room to its room list failed: {inUse} Re-run this row after fixing the cause.", banner.Message);
        Assert.DoesNotContain(banner.Steps, s => s.NotConfirmed);
        Assert.Contains(banner.Steps, s => !s.Success && s.Stage == "Add to room list");
        Assert.Equal("Failed", RecheckBeforeWriteHarness.Text(Assert.Single(FinderRows()), "result"));
        // The metadata was written before the create was refused: PARTIAL.
        Assert.Contains(" - PARTIAL - ", Assert.Single(_r.AdminMails()).Subject, StringComparison.Ordinal);
    }

    // Set-Place's read-back confirms only what the place reports, compared as each property's type: a Building the answer
    // omits does not confirm a clear, a floor typed "02" is the floor 2 reported, and a reported null confirms a clear.
    [Theory]
    [InlineData("building omitted", false)]
    [InlineData("floor as a number", true)]
    [InlineData("building null", true)]
    public async Task ASetPlaceWhoseReplyIsLost_IsConfirmedOnlyByWhatThePlaceReports(string answer, bool confirmed)
    {
        _h.Failures["Set-Place"] = new TaskCanceledException(LostReply);
        if (answer == "floor as a number")
            RecheckBeforeWriteHarness.SetField(_page.Value, "floor", "02");
        _h.AtCall = command =>
        {
            if (command != "Set-Place")
                return;
            _h.ReadAnswers["Get-Place"] = answer switch
            {
                "building omitted" => new Hashtable { ["Capacity"] = 8, ["Floor"] = 2, [ExchangeWriteHarness.OmittedProperties] = new[] { "Building" } },
                "floor as a number" => new Hashtable { ["Building"] = "", ["Capacity"] = 8, ["Floor"] = 2 },
                _ => new Hashtable { ["Building"] = null, ["Capacity"] = 8, ["Floor"] = 2 },
            };
        };

        var banner = await SetUpTheRoom();

        Assert.Equal(confirmed, banner.Success);
        Assert.Equal(!confirmed, banner.Undetermined);
        if (confirmed)
        {
            Assert.Contains("Set-ADUser", Sent());
        }
        else
        {
            Assert.DoesNotContain("Set-ADUser", Sent());
            Assert.Contains("Read back, the room's place does not show the values sent.", banner.Message, StringComparison.Ordinal);
        }
    }

    // A read-back that finds the session broken says so to the pool - the flag that discards the connection - and decides
    // nothing else: the read shows nothing, so the write it followed stays not confirmed, and the run is not marked for
    // the retry that would send the write again.
    [Theory]
    [InlineData("PlaceReadBack")]
    [InlineData("TimeZoneReadBack")]
    public void AReadBackThatFindsTheSessionBroken_FlagsTheRunsConnection_AndConfirmsNothing(string readBack)
    {
        using var runspace = RunspaceFactory.CreateRunspace();
        runspace.Open();
        runspace.Close(); // the session gone: the read cannot be made on it
        using var ps = System.Management.Automation.PowerShell.Create();
        ps.Runspace = runspace;
        var run = new ExchangeServiceBase.ConnectionErrorTracker();
        object?[] arguments = readBack == "PlaceReadBack"
            ? [ps, run, Typed, "", 8, "2", "", "", ""]
            : [ps, run, Typed, "GMT Standard Time"];

        var said = (string?)typeof(ConferenceRoomService).GetMethod(readBack, BindingFlags.Static | BindingFlags.NonPublic)!.Invoke(null, arguments);

        Assert.NotNull(said);
        Assert.Contains("could not be read back", said, StringComparison.Ordinal);
        Assert.True(run.HasConnectionError);
        Assert.False(run.HasRetriablePrecheckError);
    }

    // Each write is read by its own failure: a time zone whose reply was lost and that read back as set does not make
    // Exchange's refusal of the working hours after it read as not known.
    [Fact]
    public async Task ATimeZoneLostThenConfirmed_ThenTheWorkingHoursRefused_IsAFailureOfTheWorkingHours()
    {
        _h.Failures["Set-MailboxRegionalConfiguration"] = new TaskCanceledException(LostReply);
        _h.Failures["Set-MailboxCalendarConfiguration"] = ExchangeWriteHarness.Refused("The stand-in refuses the working hours.");
        _h.AtCall = command =>
        {
            if (command == "Set-MailboxRegionalConfiguration")
                _h.ReadAnswers["Get-MailboxRegionalConfiguration"] = new Hashtable { ["TimeZone"] = "GMT Standard Time" };
        };

        var banner = await SetUpTheRoom();

        Assert.False(banner.Success);
        Assert.True(banner.Partial);
        Assert.False(banner.Undetermined);
        Assert.Equal("Partial: metadata, City/State/Country and the time zone were set, but the working hours failed: The stand-in refuses the working hours. Re-run this row after fixing the cause.", banner.Message);
        Assert.Contains(banner.Steps, s => s.Success && s.Error == $"Set-MailboxRegionalConfiguration was sent, and {NotKnown} Read back, the room's time zone is the one sent.");
        Assert.DoesNotContain(banner.Steps, s => s.NotConfirmed);
        Assert.Equal("Failed", RecheckBeforeWriteHarness.Text(Assert.Single(FinderRows()), "result"));
        // The metadata and the time zone were written before the working hours were refused: PARTIAL.
        Assert.Contains(" - PARTIAL - ", Assert.Single(_r.AdminMails()).Subject, StringComparison.Ordinal);
    }

    // Exchange Online's words for an add of a recipient that is not a room mailbox, which the row answers with advice on
    // the room's AD attributes.
    private const string NotARoomMailbox = "NonRoomMailboxAddToRoomList: the recipient isn't a room mailbox.";

    [Fact]
    public async Task AnAddWhoseReplyIsLost_WithTheNotARoomMailboxWords_IsNotConfirmed_AndGivesNoAttributeAdvice()
    {
        WithTheRoomList("cloud list");
        _h.Failures["Add-DistributionGroupMember"] = new TaskCanceledException($"{LostReply} {NotARoomMailbox}");

        var banner = await SetUpTheRoom();

        Assert.False(banner.Success);
        Assert.True(banner.Undetermined);
        Assert.False(banner.AdAttributeFixRequired);
        Assert.DoesNotContain(banner.Steps, s => s.Stage == "AD attribute check");
        Assert.StartsWith($"Partial: room metadata was set, but whether the room was added to room list '{List}' is not known: ", banner.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("msExchRemoteRecipientType", RenderedText(), StringComparison.Ordinal);
        Assert.Equal("Undetermined", RecheckBeforeWriteHarness.Text(Assert.Single(FinderRows()), "result"));
    }

    [Fact]
    public async Task AnAddWhoseReplyIsLost_OnAListThatCannotBeReadAgain_SaysThat_NotThatTheListLacksTheRoom()
    {
        WithTheRoomList("cloud list");
        _h.Failures["Add-DistributionGroupMember"] = new TaskCanceledException(LostReply);
        _h.AtCall = command =>
        {
            if (command == "Add-DistributionGroupMember")
                _h.Failures["Get-DistributionGroupMember"] = ExchangeWriteHarness.ServiceError("The stand-in cannot read the list.");
        };

        var banner = await SetUpTheRoom();

        var said = $"Partial: room metadata was set, but whether the room was added to room list '{List}' is not known: {NotKnown} "
            + "The list could not be read again, so whether it holds the room is not known. Check the room in Exchange Online before re-running.";
        Assert.True(banner.Undetermined);
        Assert.Equal(said, banner.Message);
        Assert.DoesNotContain("did not show the room", banner.Message, StringComparison.Ordinal);
        Assert.Equal(said, RecheckBeforeWriteHarness.Text(Assert.Single(FinderRows()), "error"));
        Assert.Contains(said, RenderedText());
    }

    [Fact]
    public async Task AListCreated_ThenAnAddWhoseReplyIsLost_SaysTheCreationAndItsIdentity()
    {
        WithTheRoomList("no list yet");
        _h.Failures["Add-DistributionGroupMember"] = new TaskCanceledException(LostReply);

        var banner = await SetUpTheRoom();

        var said = $"Partial: room metadata was set and room list '{List}' was created (identity {ExchangeWriteHarness.DefaultCreatedListGuid}), "
            + $"but whether the room was added to room list '{List}' is not known: {NotKnown} Read again, the list did not show the room. "
            + "Check the room in Exchange Online before re-running.";
        Assert.True(banner.Undetermined);
        Assert.Equal(said, banner.Message);
        Assert.Equal(said, RecheckBeforeWriteHarness.Text(Assert.Single(FinderRows()), "error"));
        Assert.Equal(said, Assert.Single(_r.AdminNotices()).Error);
    }

    [Fact]
    public async Task AListCreated_ThenAnAddExchangeRefuses_SaysTheCreationAndItsIdentity()
    {
        WithTheRoomList("no list yet");
        _h.Failures["Add-DistributionGroupMember"] = ExchangeWriteHarness.Refused("The stand-in refuses the change.");

        var banner = await SetUpTheRoom();

        Assert.False(banner.Undetermined);
        Assert.StartsWith($"Partial: room metadata was set and room list '{List}' was created (identity {ExchangeWriteHarness.DefaultCreatedListGuid}), "
            + "but adding the room to it failed: ", banner.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AnAddExchangeRefusesAsNotARoomMailbox_StillGivesTheAttributeAdvice()
    {
        WithTheRoomList("cloud list");
        _h.Failures["Add-DistributionGroupMember"] = ExchangeWriteHarness.Refused(NotARoomMailbox);

        var banner = await SetUpTheRoom();

        Assert.False(banner.Success);
        Assert.False(banner.Undetermined);
        Assert.True(banner.AdAttributeFixRequired);
        Assert.Contains(banner.Steps, s => s.Stage == "AD attribute check");
        Assert.Equal("Failed", RecheckBeforeWriteHarness.Text(Assert.Single(FinderRows()), "result"));
    }

    [Theory]
    [InlineData("Set-Place")]
    [InlineData("Set-MailboxRegionalConfiguration")]
    public async Task ASendWhoseReplyIsLost_AndWhoseReadBackShowsIt_IsDone(string send)
    {
        _h.Failures[send] = new TaskCanceledException(LostReply);
        // The write landed: the read the row makes of it after the lost reply answers what was sent.
        _h.AtCall = command =>
        {
            if (command != send)
                return;
            if (send == "Set-Place")
                _h.ReadAnswers["Get-Place"] = new Hashtable { ["Building"] = "", ["Capacity"] = 8, ["Floor"] = "2" };
            else
                _h.ReadAnswers["Get-MailboxRegionalConfiguration"] = new Hashtable { ["TimeZone"] = "GMT Standard Time" };
        };

        var banner = await SetUpTheRoom();

        Assert.True(banner.Success, banner.Message);
        Assert.False(banner.Undetermined);
        Assert.Equal(["Set-Place", "Set-ADUser", "Set-MailboxRegionalConfiguration", "Set-MailboxCalendarConfiguration"], Writes());
        var step = Assert.Single(banner.Steps, s => s.Error?.StartsWith($"{send} was sent, and {NotKnown} Read back, ", StringComparison.Ordinal) == true);
        Assert.True(step.Success);
        Assert.Equal("Success", RecheckBeforeWriteHarness.Text(Assert.Single(FinderRows()), "result"));
        Assert.Contains("SUCCESS", Assert.Single(_r.AdminMails()).Subject, StringComparison.Ordinal);
    }

    // ---- the harness ----

    private Lazy<Page> _page => _built ??= new Lazy<Page>(BuildPage);
    private Lazy<Page>? _built;

    private void Withdraw(string how)
    {
        if (how == "marked")
            _r.MarkTheCircuitRevoked();
        else
            _r.Withdraw(byRevokingTheCircuit: how == "revoked");
    }

    private async Task<RoomOperationResult> SetUpTheRoom()
    {
        await RecheckBeforeWriteHarness.Call(_page.Value, "SetupSingleRoom");
        return Assert.IsType<RoomOperationResult>(typeof(Page).GetField("result", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(_page.Value));
    }

    private Page BuildPage()
    {
        var page = new Page();
        _r.Inject(page, checksPrincipals: false);
        RecheckBeforeWriteHarness.SetProperty(page, "RoomService", new Service(_h, _trace));
        RecheckBeforeWriteHarness.SetProperty(page, "OpTrace", _h.Trace);
        RecheckBeforeWriteHarness.SetProperty(page, "RoomBinder", Binder());
        RecheckBeforeWriteHarness.SetField(page, "roomEmail", Typed);
        RecheckBeforeWriteHarness.SetField(page, "ticketNumber", RecheckBeforeWriteHarness.Ticket);
        RecheckBeforeWriteHarness.SetField(page, "city", "Boston");
        RecheckBeforeWriteHarness.SetField(page, "building", "");
        RecheckBeforeWriteHarness.SetField(page, "capacity", 8);
        RecheckBeforeWriteHarness.SetField(page, "floor", "2");
        RecheckBeforeWriteHarness.SetField(page, "timezone", "GMT Standard Time");
        RecheckBeforeWriteHarness.SetField(page, "authChecked", true);
        return page;
    }

    // Every command the stand-ins were sent, in order.
    private List<string> Sent() => _h.Calls.Cast<Hashtable>().Select(call => (string)call["__Command"]!).ToList();

    private static readonly string[] WriteCommands =
        ["Set-Place", "Set-ADUser", "Set-MailboxRegionalConfiguration", "Set-MailboxCalendarConfiguration"];

    private List<string> Writes() => Sent().Where(WriteCommands.Contains).ToList();

    private List<JsonElement> FinderRows() =>
        _r.AuditRows().Where(row => RecheckBeforeWriteHarness.Text(row, "action") == FinderAction).ToList();

#pragma warning disable BL0006 // the render tree is read as the renderer reads it
    private string RenderedText()
    {
        using var builder = new RenderTreeBuilder();
        typeof(Page).GetMethod("BuildRenderTree", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(_page.Value, [builder]);
        (typeof(RenderTreeBuilder).GetMethod("AssertTreeIsValid", BindingFlags.Instance | BindingFlags.NonPublic)
            ?? throw new InvalidOperationException("RenderTreeBuilder.AssertTreeIsValid not found - this test is stale"))
            .Invoke(builder, [_page.Value]);
        var frames = builder.GetFrames();
        return string.Join(" ", frames.Array.Take(frames.Count).Select(frame => frame.FrameType switch
        {
            Microsoft.AspNetCore.Components.RenderTree.RenderTreeFrameType.Text => frame.TextContent,
            Microsoft.AspNetCore.Components.RenderTree.RenderTreeFrameType.Markup => frame.MarkupContent,
            _ => "",
        }));
    }
#pragma warning restore BL0006

    // ---- what a partial says was set ----

    // With City, State and Country blank no Set-ADUser is sent, and a partial result claims none.
    [Theory]
    [InlineData("refused")]
    [InlineData("lost")]
    public async Task APartialWithNoLocationAskedFor_ClaimsNoCityStateOrCountry(string how)
    {
        RecheckBeforeWriteHarness.SetField(_page.Value, "city", "");
        if (how == "refused")
            _h.AtCall = command => { if (command == "Set-Place") _r.Permitted = false; };
        else
            _h.Failures["Set-MailboxRegionalConfiguration"] = new TaskCanceledException(LostReply);

        var banner = await SetUpTheRoom();

        Assert.DoesNotContain("Set-ADUser", Sent());
        var said = how == "refused"
            ? "Partial: metadata was set, but the time zone and working hours were not written: Not attempted: the re-check of your permission refused it (Authorization denied)."
            : $"Partial: metadata was set, but whether the time zone was set is not known: {NotKnown} Read back, the room's time zone is not the one sent."
                + " Not attempted after it: the working hours. Check the room in Exchange Online before re-running.";
        Assert.Equal(said, banner.Message);
        Assert.DoesNotContain("City/State/Country", banner.Message, StringComparison.Ordinal);
        Assert.Equal(said, RecheckBeforeWriteHarness.Text(Assert.Single(FinderRows()), "error"));
        Assert.Equal(said, Assert.Single(_r.AdminNotices()).Error);
    }

    // A Set-Place whose reply was lost and that the read-back shows is done, and the apply goes on: partial when the next
    // write is refused. But who set the values is not known, so the audit row does not say the apply wrote part, and the
    // mail lists Set-Place on a row of its own.
    [Fact]
    public async Task ASetPlaceOnlyReadBackInPlace_ThenAWriteRefused_IsPartial_ButNotRecordedAsPartlyWritten()
    {
        RecheckBeforeWriteHarness.SetField(_page.Value, "city", "");
        _h.Failures["Set-Place"] = new TaskCanceledException(LostReply);
        _h.AtCall = command =>
        {
            if (command != "Set-Place")
                return;
            _h.ReadAnswers["Get-Place"] = new Hashtable { ["Building"] = null, ["Capacity"] = 8, ["Floor"] = 2 };
            _r.Permitted = false;
        };

        var banner = await SetUpTheRoom();

        Assert.False(banner.Success);
        Assert.True(banner.Partial);
        Assert.False(banner.KnownWritten);
        Assert.Equal(["Building/Capacity/Floor (Set-Place)"], banner.InPlaceAfterLostReply);
        var row = Assert.Single(FinderRows());
        Assert.False(row.GetProperty(ConferenceRoomService.PartiallyWrittenAuditKey).GetBoolean());
        Assert.Empty(row.GetProperty(ConferenceRoomService.AlreadyInPlaceAuditKey).EnumerateArray());
        var details = (IReadOnlyDictionary<string, string>)Assert.Single(_r.Email.ReceivedCalls(),
            c => c.GetMethodInfo().Name == nameof(EmailService.SendModuleNotificationAsync)).GetArguments()[6]!;
        Assert.Equal("Building/Capacity/Floor (Set-Place)", details[ConferenceRoomService.InPlaceAfterLostReplyNotificationRow]);
    }

    // The page's job result card says what the completion notice says, rooms not attempted included.
    [Fact]
    public void AJobsResultCard_SaysItsSummaryAsTheCompletionNoticeDoes()
    {
        var job = new ExchangeAdminWeb.Services.Jobs.BulkJob
        {
            Id = "j1",
            ModuleId = "ConferenceRooms",
            JobType = ExchangeAdminWeb.Services.Jobs.ConferenceRoomJobPayload.FinderJobType,
            Status = ExchangeAdminWeb.Services.Jobs.BulkJobStatus.Cancelled,
            SubmittedBy = "jdoe",
            SubmittedIp = "10.0.0.9",
            AuthSnapshotJson = "{}",
            PayloadJson = "{}",
            SubmittedAtUtc = DateTime.UtcNow,
            StartedAtUtc = DateTime.UtcNow,
            TotalRows = 3,
            ProcessedRows = 1,
            SuccessCount = 1,
        };
        RecheckBeforeWriteHarness.SetField(_page.Value, "finderJob", job);
        RecheckBeforeWriteHarness.SetField(_page.Value, "finderRows", (IReadOnlyList<ExchangeAdminWeb.Services.Jobs.BulkJobRow>)
            [new ExchangeAdminWeb.Services.Jobs.BulkJobRow { JobId = "j1", RowIndex = 0, Target = Typed, Status = ExchangeAdminWeb.Services.Jobs.BulkJobRowStatus.Success, Message = "Done." }]);

        Assert.Contains("1 succeeded, 0 partial, 0 failed, 2 not attempted of 3 (Cancelled).", RenderedText());
    }

    // ---- the actor of an operation ----

    // An apply held at its first write while the circuit, reconnected under another account, uses a job control: that
    // click's ask reads the other account, and the apply's row, trace and mail still name the account that started it.
    [Fact]
    public async Task AJobControlClickedByAnotherAccountMidApply_DoesNotRenameTheApplysActor()
    {
        const string Intruder = @"CONTOSO\intruder";
        var reached = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new ManualResetEventSlim();
        _h.AtCall = command =>
        {
            if (command != "Set-Place")
                return;
            reached.TrySetResult();
            release.Wait(TimeSpan.FromSeconds(30));
        };

        var apply = RecheckBeforeWriteHarness.Call(_page.Value, "SetupSingleRoom");
        await reached.Task.WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken);
        typeof(RecheckBeforeWriteHarness).GetProperty(nameof(RecheckBeforeWriteHarness.CurrentOperator))!
            .SetValue(_r, RecheckBeforeWriteHarness.SignedIn(Intruder, "S-1-5-21-1000-2000-3000-1009"));
        var job = new ExchangeAdminWeb.Services.Jobs.BulkJob
        {
            Id = "j1",
            ModuleId = "ConferenceRooms",
            JobType = "SetMetadata_Bulk",
            Ticket = RecheckBeforeWriteHarness.Ticket,
            SubmittedBy = RecheckBeforeWriteHarness.Operator,
            SubmittedIp = "10.0.0.5",
            PayloadJson = "{}",
            SubmittedAtUtc = DateTime.UtcNow,
        };
        // No job store is handed to this page: the control's ask is what matters here, and its store call then fails.
        await Assert.ThrowsAnyAsync<Exception>(() => RecheckBeforeWriteHarness.Call(_page.Value, "CancelJob", job));
        release.Set();
        await apply.WaitAsync(TimeSpan.FromSeconds(60), TestContext.Current.CancellationToken);

        Assert.Contains("Set-Place", Sent());
        var row = Assert.Single(FinderRows());
        Assert.Equal("operator", RecheckBeforeWriteHarness.Text(row, "user"));
        // The apply's one notice, whichever way it was sent - a part-written apply's is a notice of a stated outcome - names
        // the apply's own operator.
        var mail = Assert.Single(_r.Email.ReceivedCalls(), call => call.GetMethodInfo().Name is nameof(EmailService.SendAdminNotificationAsync)
            or nameof(EmailService.SendModuleNotificationAsync));
        Assert.Equal(RecheckBeforeWriteHarness.Operator, mail.GetArguments()[mail.GetArguments()[4] is ModuleNoticeState ? 1 : 0]);
        // The job control's own row is the other account's.
        Assert.Equal("intruder", RecheckBeforeWriteHarness.Text(Assert.Single(_r.AuditRows(), r => RecheckBeforeWriteHarness.Text(r, "action") == "ConferenceRooms_CancelBulkJob"), "user"));
    }

    // ---- the claim after the trace ----

    // The trace step a write writes before it is sent is a file write under a lock, and may wait: a circuit revoked while
    // it is written refuses the write, which is claimed after it.
    [Theory]
    [InlineData("SetPlace", "Set-Place")]
    [InlineData("SetTimezone", "Set-MailboxRegionalConfiguration")]
    public async Task ACircuitRevokedWhileTheWritesTraceIsWritten_SendsNotTheWrite(string stage, string write)
    {
        _trace = new MarkingTrace(_h, stage, _r.MarkTheCircuitRevoked);

        var banner = await SetUpTheRoom();

        Assert.DoesNotContain(write, Sent());
        Assert.False(banner.Success);
        if (write == "Set-Place")
        {
            Assert.Empty(Writes());
            Assert.Equal("Authorization denied.", banner.Message);
            RecheckBeforeWriteHarness.AssertRefusalRow(Assert.Single(FinderRows()), WriteRefusal.AuthorizationStep, foundAtRecheck: true);
        }
        else
        {
            Assert.DoesNotContain("Set-MailboxCalendarConfiguration", Sent());
            Assert.True(banner.Partial);
            Assert.Equal("Partial: metadata and City/State/Country were set, but the time zone and working hours were not written: "
                + "Not attempted: the re-check of your permission refused it (Authorization denied).", banner.Message);
        }
    }

    private OperationTraceService? _trace;

    /// <summary>The harness's trace, marking the circuit revoked as the named step is written.</summary>
    private sealed class MarkingTrace(ExchangeWriteHarness h, string stage, Action mark) : OperationTraceService(h.Config, h.Jsonl)
    {
        public override void Step(string stage1, string result = "Success", string? backend = null, string? command = null, string? target = null,
            IReadOnlyDictionary<string, object?>? details = null, Exception? exception = null)
        {
            if (stage1 == stage)
                mark();
            base.Step(stage1, result, backend, command, target, details, exception);
        }
    }

    /// <summary>The room service with its credential and directory runspace replaced by the harness.</summary>
    private sealed class Service(ExchangeWriteHarness h, OperationTraceService? trace = null)
        : ConferenceRoomService(h.Pool, null!, h.ModuleConfig, null!, trace ?? h.Trace, h.Config, NullLogger<ConferenceRoomService>.Instance)
    {
        protected override Task<(string username, string password, string domain)?> GetModuleCredentialsAsync(string purpose, CancellationToken cancellationToken) =>
            Task.FromResult<(string username, string password, string domain)?>(("svc", "secret", "CONTOSO"));

        protected override Runspace OpenDirectoryRunspace() => h.OpenDirectoryRunspace();
    }

    /// <summary>The shared SID binder, binding the synced room to its account.</summary>
    private sealed class RoomResolvingCheck(IWebHostEnvironment env, IConfiguration config, ModuleConfigService moduleConfig,
        ProtectedPrincipalRepository repo, DelineaService delinea)
        : ProtectedPrincipalService(env, config, moduleConfig, repo, delinea, NullLogger<ProtectedPrincipalService>.Instance)
    {
        public override Task<(ResolvedDirectoryPrincipal? principal, ResolutionStatus status)> BindSyncedRecipientAsync(
            string identity, ResolvedRecipient recipient) =>
            Task.FromResult<(ResolvedDirectoryPrincipal? principal, ResolutionStatus status)>((
                new ResolvedDirectoryPrincipal("Test", "Room 1", Typed, null, Typed, null, CheckedObject, null, ExchangeGuid: Checked),
                ResolutionStatus.Resolved));
    }

    private ConferenceRoomBinder Binder()
    {
        var env = Substitute.For<IWebHostEnvironment>();
        env.ContentRootPath.Returns(_h.Dir);
        var http = Substitute.For<IHttpClientFactory>();
        http.CreateClient(Arg.Any<string>()).Returns(_ => new HttpClient());
        var extLog = new ExtendedLogService(_h.Config, env, TestConfigStore.CreateAppSettings(_h.Dir), NullLogger<ExtendedLogService>.Instance);
        var delinea = new DelineaService(http, TestVault.From(_h.Config), NullLogger<DelineaService>.Instance, extLog, _h.Trace);
        var check = new RoomResolvingCheck(env, _h.Config, _h.ModuleConfig, TestConfigStore.CreateProtectedPrincipal(_h.Dir), delinea);
        return new ConferenceRoomBinder(RoomBinderFixtures.ExchangeKnowsASyncedRoom(Checked), check, NullLogger<ConferenceRoomBinder>.Instance);
    }
}
