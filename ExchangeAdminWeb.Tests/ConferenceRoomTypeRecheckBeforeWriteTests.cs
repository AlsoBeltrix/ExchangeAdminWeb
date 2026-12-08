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
/// The Conference Rooms page's single-room Room Type apply asks the operator's permission immediately before each write
/// it sends - every Exchange Online write of its pooled run, and a synced room's mail tip on-premises and its tag on the
/// room's AD account: an operator whose permission is withdrawn, whose permission's store cannot be read, or whose circuit
/// is marked revoked after the page's first ask and the room's reads is refused at the write - nothing more is sent, and
/// what was written before is said.
/// </summary>
/// <remarks>
/// A real <see cref="Page"/> with its injected services set through reflection, over the real
/// <see cref="ConferenceRoomService"/> on <see cref="ExchangeWriteHarness"/> (its stand-in Exchange Online, on-premises
/// Exchange and directory record every call), the real <see cref="ConferenceRoomBinder"/> scripted to the room, and the
/// permission of <see cref="RecheckBeforeWriteHarness"/>. Nothing here reaches Exchange, a directory, a vault or the
/// network.
/// </remarks>
public sealed class ConferenceRoomTypeRecheckBeforeWriteTests : IDisposable
{
    private const string Typed = "room1@contoso.test";
    private static readonly Guid Checked = Guid.Parse("0f0f0f0f-1111-4222-8333-444444444444");
    private const string CheckedObject = "5a5a5a5a-0000-4000-8000-000000000001";
    private const string TypeAction = "ConferenceRooms_SetType";

    private readonly ExchangeWriteHarness _h = new();
    private readonly RecheckBeforeWriteHarness _r = new();

    public ConferenceRoomTypeRecheckBeforeWriteTests()
    {
        _h.AddMailbox(Typed, Checked, recipientTypeDetails: "RoomMailbox");
        _h.DirectoryObjects[CheckedObject] = new Hashtable
        {
            ["ObjectGUID"] = Guid.Parse(CheckedObject),
            ["DistinguishedName"] = "CN=Room 1,OU=Rooms,DC=contoso,DC=test",
        };
        // The room as on-premises Exchange holds it: a remote mailbox under its account's objectGUID, with no mail tip.
        _h.AddRemoteMailbox(CheckedObject);
        _h.ModuleConfig.SaveModuleConfig("ConferenceRooms",
            ConferenceRoomService.RequiredGroupConfigKeys.ToDictionary(k => k, k => k.ToLowerInvariant() + "@contoso.test"));
    }

    public void Dispose()
    {
        _r.Dispose();
        _h.Dispose();
    }

    // ---- the first write ----

    [Theory]
    [InlineData("withdrawn")]
    [InlineData("revoked")]
    [InlineData("marked")]
    public async Task APermissionWithdrawnAfterTheRoomIsRead_RefusesTheFirstWrite_AndSendsNothing(string how)
    {
        // The calendar folder's read is the apply's last read but the arbiter's: the page's first ask has passed by then.
        _h.AtCall = command => { if (command == "Get-MailboxFolderStatistics") Withdraw(how); };

        var banner = await ApplyTheType(synced: false);

        Assert.Empty(_h.Writes);
        Assert.False(banner.Success);
        Assert.False(banner.Partial);
        Assert.Equal("Authorization denied.", banner.Message);
        var row = Assert.Single(TypeRows());
        Assert.Equal("Authorization denied.", RecheckBeforeWriteHarness.Text(row, "error"));
        RecheckBeforeWriteHarness.AssertRefusalRow(row, WriteRefusal.AuthorizationStep, foundAtRecheck: true);
        Assert.Equal(0, _r.AdminNotifications());
        Assert.Contains("Authorization denied.", RenderedText());
        AssertPartiallyWritten(false);
    }

    [Fact]
    public async Task APermissionWhoseStoreCannotBeReadAtTheFirstWrite_RefusesIt_SayingSo()
    {
        _h.AtCall = command => { if (command == "Get-MailboxFolderStatistics") _r.PermissionStoreUnreadable = true; };

        var banner = await ApplyTheType(synced: true);

        Assert.Empty(_h.Writes);
        Assert.Equal(AuthorizationRecheck.UnreadableNothingWritten, banner.Message);
        var row = Assert.Single(TypeRows());
        Assert.Equal(AuthorizationRecheck.UnreadableNothingWritten, RecheckBeforeWriteHarness.Text(row, "error"));
        RecheckBeforeWriteHarness.AssertRefusalRow(row, WriteRefusal.AuthorizationStep, foundAtRecheck: true);
        Assert.Equal(0, _r.AdminNotifications());
    }

    [Fact]
    public async Task APermissionWithdrawnBeforeTheFirstRemoval_RefusesIt_AndRemovesNothing()
    {
        _h.AtCall = command => { if (command == "Get-MailboxFolderPermission") _r.Permitted = false; };

        var banner = await ApplyTheType(synced: false, removeExisting: true);

        Assert.Empty(_h.Writes);
        Assert.Equal("Authorization denied.", banner.Message);
        RecheckBeforeWriteHarness.AssertRefusalRow(Assert.Single(TypeRows()), WriteRefusal.AuthorizationStep, foundAtRecheck: true);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task APermissionThatHolds_SendsEveryWrite(bool synced)
    {
        var banner = await ApplyTheType(synced, type: "Video");

        Assert.True(banner.Success, banner.Message);
        Assert.Contains("Set-CalendarProcessing", _h.Writes);
        Assert.Contains("Set-MailboxCalendarConfiguration", _h.Writes);
        if (synced)
        {
            Assert.Contains("Set-RemoteMailbox", _h.Writes);
            Assert.Contains("Set-ADUser", _h.Writes);
        }
        else
        {
            Assert.Contains("Set-Mailbox", _h.Writes);
        }
        Assert.Equal("Success", RecheckBeforeWriteHarness.Text(MainRow(), "result"));
        Assert.Equal(1, _r.AdminNotifications());
        AssertPartiallyWritten(false);
    }

    // ---- a write whose outcome is not known ----

    [Fact]
    public async Task APermissionWhoseAddIsAnsweredThatItExists_AndWhoseReadBackFails_IsShownNotConfirmed_NotFailed()
    {
        const string Coordinators = "execconfcoordinatorsgroup@contoso.test";
        _h.FolderPermissionRefusals[$"Add-MailboxFolderPermission|{Coordinators}"] =
            ExchangeWriteHarness.RecordedRefusal($"An existing permission entry was found for user: {Coordinators}.");
        _h.FolderPermissionRefusals[$"Get-MailboxFolderPermission|{Coordinators}"] = new HttpRequestException("The read was not answered.");

        var banner = await ApplyTheType(synced: false);

        Assert.True(banner.Undetermined, banner.Message);
        var permission = Assert.Single(banner.Steps, s => s.Stage == $"Permission: {Coordinators} -> Editor");
        Assert.True(permission.NotConfirmed);
        Assert.True(Assert.Single(banner.Steps, s => s.Stage.StartsWith("Stopped at ", StringComparison.Ordinal)).NotConfirmed);
        // What the administrator sees: the "?" mark on both, never the failure mark.
        var rendered = System.Text.RegularExpressions.Regex.Replace(RenderedText(), @"\s+", " ");
        Assert.Contains($"? Permission: {Coordinators} -> Editor", rendered, StringComparison.Ordinal);
        Assert.Contains("? Stopped at the calendar permissions", rendered, StringComparison.Ordinal);
        Assert.DoesNotContain($"x Permission: {Coordinators}", rendered, StringComparison.Ordinal);
        Assert.DoesNotContain("x Stopped at", rendered, StringComparison.Ordinal);
    }

    // ---- a mail tip clearing whose outcome is not known ----

    [Fact]
    public async Task AMailTipClearingNotAnswered_IsShownNotConfirmed_NotFailed()
    {
        // The room holds the mail tip of a type that has one; a type with none clears it, in a Set-Mailbox of its own
        // after the tag's, and that second Set-Mailbox's reply is lost.
        ((Hashtable)_h.Mailboxes[Checked.ToString("D")]!)["MailTip"] = "This is a video conference room.";
        var setMailbox = 0;
        _h.AtCall = command =>
        {
            if (command == "Set-Mailbox" && ++setMailbox == 2)
                _h.Failures["Set-Mailbox"] = new HttpRequestException("The request was not answered.");
        };

        var banner = await ApplyTheType(synced: false, type: "Standard");

        Assert.Equal(2, setMailbox);
        Assert.True(banner.Undetermined, banner.Message);
        var step = Assert.Single(banner.Steps, s => s.Stage == ConferenceRoomService.MailTipStage);
        Assert.False(step.Success);
        Assert.True(step.NotConfirmed);
        // What the administrator sees: the "?" mark, never the failure mark, on a tree the renderer accepts.
        var rendered = System.Text.RegularExpressions.Regex.Replace(RenderedText(), @"\s+", " ");
        Assert.Contains($"? {ConferenceRoomService.MailTipStage}", rendered, StringComparison.Ordinal);
        Assert.DoesNotContain($"x {ConferenceRoomService.MailTipStage}", rendered, StringComparison.Ordinal);
    }

    // The same on-premises: a synced room's mail tip whose write's outcome could not be read back is shown "?", never "x".
    [Fact]
    public async Task AnOnPremisesMailTipWhoseOutcomeIsNotKnown_IsShownNotConfirmed_NotFailed()
    {
        _h.MailTipReadBackFailure = "The on-premises server is not operational.";

        var banner = await ApplyTheType(synced: true, type: "Video");

        Assert.True(banner.Undetermined, banner.Message);
        var step = Assert.Single(banner.Steps, s => s.Stage.StartsWith("Mail tip on-premises (", StringComparison.Ordinal));
        Assert.False(step.Success);
        Assert.True(step.NotConfirmed);
        var rendered = System.Text.RegularExpressions.Regex.Replace(RenderedText(), @"\s+", " ");
        Assert.Contains($"? {step.Stage}", rendered, StringComparison.Ordinal);
        Assert.DoesNotContain($"x {step.Stage}", rendered, StringComparison.Ordinal);
    }

    // ---- a success that rests on what was already in place ----

    [Fact]
    public async Task ASuccessThatFoundAnEntryAlreadyGone_SaysSoInTheRowAndTheMail_AndStaysASuccess()
    {
        _h.AtCall = command => { if (command == "Remove-MailboxFolderPermission") TakeTheEntryAway("previous.editor@contoso.test"); };

        var banner = await ApplyTheType(synced: false, removeExisting: true);

        Assert.True(banner.Success, banner.Message);
        Assert.NotNull(banner.AlreadyInPlace);
        Assert.StartsWith(ConferenceRoomService.AlreadyInPlaceLead, banner.AlreadyInPlace, StringComparison.Ordinal);
        Assert.Contains(banner.AlreadyInPlace, banner.Message, StringComparison.Ordinal);
        var row = MainRow();
        Assert.Equal("Success", RecheckBeforeWriteHarness.Text(row, "result"));
        Assert.Equal([ConferenceRoomService.PermissionRemovalInPlace],
            row.GetProperty(ConferenceRoomService.AlreadyInPlaceAuditKey).EnumerateArray().Select(e => e.GetString()));
        var mail = Assert.Single(_r.AdminMails());
        Assert.Contains(" - SUCCESS - ", mail.Subject, StringComparison.Ordinal);
        var details = (IReadOnlyDictionary<string, string>)Assert.Single(_r.Email.ReceivedCalls(),
            c => c.GetMethodInfo().Name == nameof(EmailService.SendAdminNotificationAsync)).GetArguments()[5]!;
        Assert.Equal(banner.AlreadyInPlace, details[ConferenceRoomService.AlreadyInPlaceNotificationRow]);
    }

    // ---- an apply that wrote part of what it set out to ----

    // The administrators are told PARTIAL - PARTIAL - NOT CONFIRMED beside a write whose outcome is not known - never
    // FAILED, with each kind of outcome on a row of its own; the audit row keeps its result.
    [Theory]
    [InlineData("working hours refused")]
    [InlineData("a permission refused, a later one not answered")]
    [InlineData("working hours refused, synced")]
    public async Task AnApplyThatWroteSomeOfWhatItSetOutTo_IsMailedPartial_WithEachKindOfOutcomeApart(string how)
    {
        var synced = how.EndsWith("synced", StringComparison.Ordinal);
        var notKnown = how == "a permission refused, a later one not answered";
        if (notKnown)
        {
            _h.FolderPermissionRefusals["Set-MailboxFolderPermission|Anonymous"] = ExchangeWriteHarness.Refused("The stand-in refuses Anonymous.");
            _h.FolderPermissionRefusals["Set-MailboxFolderPermission|Default"] = new HttpRequestException("The request was not answered.");
            _h.FolderPermissionRefusals["Get-MailboxFolderPermission|Default"] = new HttpRequestException("The read was not answered.");
        }
        else
            _h.Failures["Set-MailboxCalendarConfiguration"] = ExchangeWriteHarness.Refused("The stand-in refuses the working hours.");

        var banner = await ApplyTheType(synced);

        Assert.True(banner.Partial, banner.Message);
        Assert.Equal(notKnown, banner.Undetermined);
        // The on-premises side's own rows carry the apply's fact too.
        AssertPartiallyWritten(true);
        if (synced)
        {
            Assert.NotEmpty(SideRows(ConferenceRoomService.RoomTypeSideWrite));
            Assert.Equal(ConferenceRoomService.PartialNotice, Assert.Single(_r.AdminNoticeStates()));
            return;
        }
        Assert.Equal(notKnown ? ConferenceRoomService.PartialNotConfirmedNotice : ConferenceRoomService.PartialNotice, Assert.Single(_r.AdminNoticeStates()));
        var mail = Assert.Single(_r.AdminMails());
        Assert.Contains(notKnown ? " - PARTIAL - NOT CONFIRMED - " : " - PARTIAL - ", mail.Subject, StringComparison.Ordinal);
        Assert.DoesNotContain("FAILED", mail.Subject, StringComparison.Ordinal);
        var notice = Assert.Single(_r.AdminNotices());
        Assert.Equal(banner.Message, notice.Error);
        var details = (IReadOnlyDictionary<string, string>)Assert.Single(_r.Email.ReceivedCalls(),
            c => c.GetMethodInfo().Name == nameof(EmailService.SendModuleNotificationAsync)).GetArguments()[6]!;
        if (notKnown)
        {
            Assert.Equal("the booking policy, the room type tag", details[ConferenceRoomService.WrittenNotificationRow]);
            Assert.Equal("the calendar permission of Default", details[ConferenceRoomService.NotConfirmedNotificationRow]);
            // The permission Exchange Online refused, and the permissions never sent, are said apart - in the mail, the
            // result sentence (the row's error) and the step the apply stopped at.
            Assert.Equal("1 of the 6 calendar permissions", details[ConferenceRoomService.FailedOrRefusedNotificationRow]);
            const string NotAttempted = " Not attempted: the other 4 calendar permission(s), the time zone, the working hours.";
            Assert.Equal(NotAttempted[" Not attempted: ".Length..^1], details[ConferenceRoomService.NotAttemptedNotificationRow]);
            Assert.Contains(" Not written: 1 of the 6 calendar permissions." + NotAttempted, banner.Message, StringComparison.Ordinal);
            Assert.EndsWith(NotAttempted, Assert.Single(banner.Steps, s => s.Stage.StartsWith("Stopped at ", StringComparison.Ordinal)).Error, StringComparison.Ordinal);
            Assert.Equal(banner.Message, RecheckBeforeWriteHarness.Text(MainRow(), "error"));
        }
        else
        {
            Assert.Equal("the booking policy, the room type tag, the calendar permissions, the time zone", details[ConferenceRoomService.WrittenNotificationRow]);
            Assert.Equal("nothing", details[ConferenceRoomService.NotConfirmedNotificationRow]);
            Assert.Equal("the working hours", details[ConferenceRoomService.FailedOrRefusedNotificationRow]);
            Assert.Equal("nothing", details[ConferenceRoomService.NotAttemptedNotificationRow]);
        }
        Assert.Equal("nothing", details[ConferenceRoomService.AlreadyInPlaceNotificationRow]);
        Assert.Equal(notKnown ? "Undetermined" : "Failed", RecheckBeforeWriteHarness.Text(MainRow(), "result"));
        AssertPartiallyWritten(true);
    }

    // Every row of the apply's action says, as a JSON boolean, whether the apply wrote part and did not complete.
    private void AssertPartiallyWritten(bool expected)
    {
        Assert.NotEmpty(TypeRows());
        Assert.All(TypeRows(), row => Assert.Equal(expected ? JsonValueKind.True : JsonValueKind.False,
            row.GetProperty(ConferenceRoomService.PartiallyWrittenAuditKey).ValueKind));
    }

    // ---- a write after the first ----

    [Theory]
    [InlineData("Set-CalendarProcessing", "Set-Mailbox",
        "Partial: the Exchange Online changes stopped at the room type tag: the re-check of your permission refused it (Authorization denied). Written before that: the booking policy. Not attempted: the room type tag, the calendar permissions, the time zone, the working hours.")]
    [InlineData("Set-Mailbox", "Set-MailboxFolderPermission",
        "Partial: the Exchange Online changes stopped at the calendar permissions: the re-check of your permission refused it (Authorization denied). Written before that: the booking policy, the room type tag. Not attempted: the calendar permissions, the time zone, the working hours.")]
    [InlineData("Set-MailboxRegionalConfiguration", "Set-MailboxCalendarConfiguration",
        "Partial: the Exchange Online changes stopped at the working hours: the re-check of your permission refused it (Authorization denied). Written before that: the booking policy, the room type tag, the calendar permissions, the time zone. Not attempted: the working hours.")]
    public async Task APermissionWithdrawnBetweenTwoWrites_KeepsTheFirst_AndSendsNotTheSecond(string written, string withheld, string said)
    {
        _h.AtCall = command => { if (command == written) _r.Permitted = false; };

        var banner = await ApplyTheType(synced: false);

        Assert.Contains(written, _h.Writes);
        Assert.DoesNotContain(withheld, _h.Writes);
        Assert.False(banner.Success);
        Assert.True(banner.Partial);
        Assert.False(banner.Undetermined);
        Assert.Equal(said, banner.Message);
        AssertRecordedAsThePartialItIs(said);
    }

    [Fact]
    public async Task APermissionWithdrawnBetweenTwoCalendarPermissions_KeepsTheFirst_AndSendsNoneAfterIt()
    {
        _h.AtCall = command => { if (command == "Set-MailboxFolderPermission") _r.Permitted = false; };

        var banner = await ApplyTheType(synced: false);

        Assert.Single(_h.Writes, write => write == "Set-MailboxFolderPermission");
        Assert.DoesNotContain("Add-MailboxFolderPermission", _h.Writes);
        Assert.DoesNotContain("Set-MailboxRegionalConfiguration", _h.Writes);
        Assert.True(banner.Partial);
        Assert.Contains(" Written before that: the booking policy, the room type tag, 1 of the ", banner.Message, StringComparison.Ordinal);
        Assert.Contains(" Not attempted: the other ", banner.Message, StringComparison.Ordinal);
        Assert.EndsWith(" calendar permission(s), the time zone, the working hours.", banner.Message, StringComparison.Ordinal);
        AssertRecordedAsThePartialItIs(banner.Message);
    }

    [Fact]
    public async Task APermissionWithdrawnBetweenTwoRemovals_KeepsTheFirst_AndSendsNoneAfterIt()
    {
        _h.FolderPermissionUsers.Add("second.editor@contoso.test");
        _h.AtCall = command => { if (command == "Remove-MailboxFolderPermission") _r.Permitted = false; };

        var banner = await ApplyTheType(synced: false, removeExisting: true);

        Assert.Equal(["Remove-MailboxFolderPermission"], _h.Writes);
        Assert.True(banner.Partial);
        Assert.Equal("Partial: the Exchange Online changes stopped at the removal of the existing calendar permissions: the re-check of your permission refused it (Authorization denied). "
            + "Written before that: the removal of 1 existing calendar permission(s). Not attempted: the removal of the other existing calendar permissions, the booking policy, "
            + "the room type tag, the calendar permissions, the time zone, the working hours.", banner.Message);
        AssertRecordedAsThePartialItIs(banner.Message);
    }

    // ---- a removal sent, whatever it came to, before a refusal ----

    private const string PreviousEditor = "previous.editor@contoso.test";

    [Fact]
    public async Task ARemovalExchangeRefused_ThenThePermissionWithdrawn_IsRecordedAsSent_AndMailed()
    {
        _h.FolderPermissionUsers.Add("second.editor@contoso.test");
        _h.FolderPermissionRefusals[$"Remove-MailboxFolderPermission|{PreviousEditor}"] = ExchangeWriteHarness.Refused("The stand-in refuses the removal.");
        _h.AtCall = command => { if (command == "Remove-MailboxFolderPermission") _r.Permitted = false; };

        var banner = await ApplyTheType(synced: false, removeExisting: true);

        Assert.Equal(["Remove-MailboxFolderPermission"], _h.Writes);
        Assert.False(banner.Success);
        Assert.Equal("The Exchange Online changes stopped at the removal of the existing calendar permissions: the re-check of your permission refused it (Authorization denied). "
            + "Not written: the removal of 1 existing calendar permission(s). Not attempted: the removal of the other existing calendar permissions, the booking policy, "
            + "the room type tag, the calendar permissions, the time zone, the working hours.", banner.Message);
        // The refusal's own words are kept in the step list.
        Assert.Contains(banner.Steps, s => !s.Success && s.Error?.Contains($"{PreviousEditor}: The stand-in refuses the removal.", StringComparison.Ordinal) == true);
        AssertRecordedAsThePartialItIs(banner.Message);
        AssertNotRecordedAsNothingSent();
        Assert.Equal("Failed", RecheckBeforeWriteHarness.Text(MainRow(), "result"));
    }

    [Fact]
    public async Task ARemovalAnsweredAlreadyGone_ThenThePermissionWithdrawn_IsRecordedAsSent_AndMailed()
    {
        _h.AtCall = command =>
        {
            if (command != "Remove-MailboxFolderPermission")
                return;
            TakeTheEntryAway(PreviousEditor);
            _r.Permitted = false;
        };

        var banner = await ApplyTheType(synced: false, removeExisting: true);

        Assert.Equal(["Remove-MailboxFolderPermission"], _h.Writes);
        Assert.False(banner.Success);
        Assert.StartsWith("The Exchange Online changes stopped at the booking policy: the re-check of your permission refused it (Authorization denied). "
            + $"Exchange answered that it is already in place: no calendar permission of {PreviousEditor} (", banner.Message, StringComparison.Ordinal);
        Assert.EndsWith(" Not attempted: the booking policy, the room type tag, the calendar permissions, the time zone, the working hours.", banner.Message, StringComparison.Ordinal);
        AssertRecordedAsThePartialItIs(banner.Message);
        AssertNotRecordedAsNothingSent();
    }

    [Fact]
    public async Task ARemovalAnsweredNoEntry_WhoseFolderCannotBeListedAgain_IsNotKnown_AndStopsTheApply()
    {
        _h.AtCall = command =>
        {
            if (command != "Remove-MailboxFolderPermission")
                return;
            TakeTheEntryAway(PreviousEditor);
            _h.Failures["Get-MailboxFolderPermission"] = ExchangeWriteHarness.ServiceError("The stand-in cannot list the folder.");
        };

        var banner = await ApplyTheType(synced: false, removeExisting: true);

        Assert.Equal(["Remove-MailboxFolderPermission"], _h.Writes);
        Assert.False(banner.Success);
        Assert.False(banner.Partial);
        Assert.True(banner.Undetermined);
        Assert.Contains("The folder could not be listed again, so whether the entry is gone is not known.", banner.Message, StringComparison.Ordinal);
        Assert.Contains($" Outcome not known: the removal of the existing calendar permission of {PreviousEditor}.", banner.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("Not written: the removal", banner.Message, StringComparison.Ordinal);
        Assert.EndsWith(" Check the room in Exchange Online before re-running.", banner.Message, StringComparison.Ordinal);
        Assert.Contains(banner.Steps, s => !s.Success && s.Error?.Contains("whether the entry is gone is not known", StringComparison.Ordinal) == true);
        var row = MainRow();
        Assert.Equal("Undetermined", RecheckBeforeWriteHarness.Text(row, "result"));
        Assert.Equal(banner.Message, RecheckBeforeWriteHarness.Text(row, "error"));
        Assert.Equal(banner.Message, Assert.Single(_r.AdminNotices()).Error);
        Assert.Contains("NOT CONFIRMED", Assert.Single(_r.AdminMails()).Subject, StringComparison.Ordinal);
    }

    // A row of an apply that sent a command is never the refusal of one that sent nothing.
    private void AssertNotRecordedAsNothingSent()
    {
        var row = MainRow();
        Assert.False(row.TryGetProperty("mutationAttempted", out var attempted) && attempted.ValueKind == JsonValueKind.False);
        Assert.Equal(1, _r.AdminNotifications());
    }

    // Takes a user's entry away from every calendar folder the stand-ins keep, as another change in Exchange would.
    private void TakeTheEntryAway(string user)
    {
        static object? Unwrapped(object? value) => value is System.Management.Automation.PSObject wrapped ? wrapped.BaseObject : value;
        foreach (var value in _h.FolderPermissionFolders.Values.Cast<object>().ToList())
        {
            var users = (IList)Unwrapped(((IDictionary)Unwrapped(value)!)["Users"])!;
            for (var i = users.Count - 1; i >= 0; i--)
            {
                if (string.Equals(Unwrapped(users[i])?.ToString(), user, StringComparison.OrdinalIgnoreCase))
                    users.RemoveAt(i);
            }
        }
    }

    [Fact]
    public async Task AStoreThatCannotBeReadBetweenTwoWrites_IsSaidAsThat()
    {
        _h.AtCall = command => { if (command == "Set-CalendarProcessing") _r.PermissionStoreUnreadable = true; };

        var banner = await ApplyTheType(synced: false);

        Assert.DoesNotContain("Set-Mailbox", _h.Writes);
        Assert.True(banner.Partial);
        Assert.Contains($"stopped at the room type tag: {AuthorizationRecheck.Unreadable} Written before that: the booking policy.", banner.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("denied", banner.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("Nothing was written", banner.Message, StringComparison.Ordinal);
    }

    // ---- a synced room's on-premises writes ----

    [Fact]
    public async Task APermissionWithdrawnAfterTheExchangeOnlineSteps_SendsNeitherTheMailTipNorTheTagOnPremises()
    {
        _h.AtCall = command => { if (command == "Set-MailboxCalendarConfiguration") _r.Permitted = false; };

        var banner = await ApplyTheType(synced: true, type: "Video");

        Assert.Contains("Set-MailboxCalendarConfiguration", _h.Writes);
        Assert.DoesNotContain("Set-RemoteMailbox", _h.Writes);
        Assert.DoesNotContain("Set-ADUser", _h.Writes);
        Assert.True(banner.Partial);
        Assert.Equal(RoomTypeOnPremState.NotAttempted, banner.OnPremMailTip!.State);
        Assert.Equal(RoomTypeOnPremState.NotAttempted, banner.OnPremRoomType!.State);
        Assert.Equal("Configured as Video in Exchange Online. "
            + "The mail tip was not written on-premises: Not attempted: the re-check of your permission refused it (Authorization denied). "
            + "The room type was not written on-premises: Not attempted: the re-check of your permission refused it (Authorization denied).", banner.Message);
        AssertRecordedAsThePartialItIs(banner.Message);
        // The tag's own row says it was not attempted, never that it was sent.
        var tag = Assert.Single(SideRows(ConferenceRoomService.RoomTypeSideWrite));
        Assert.Equal("NotAttempted", RecheckBeforeWriteHarness.Text(tag, ConferenceRoomService.SideStateAuditKey));
        Assert.False(tag.GetProperty("mutationAttempted").GetBoolean());
    }

    [Fact]
    public async Task APermissionWithdrawnBetweenTheMailTipAndTheTag_KeepsTheMailTip_AndSendsNotTheTag()
    {
        _h.AtCall = command => { if (command == "Set-RemoteMailbox") _r.Permitted = false; };

        var banner = await ApplyTheType(synced: true, type: "Video");

        Assert.Contains("Set-RemoteMailbox", _h.Writes);
        Assert.DoesNotContain("Set-ADUser", _h.Writes);
        Assert.True(banner.Partial);
        Assert.Equal(RoomTypeOnPremState.Written, banner.OnPremMailTip!.State);
        Assert.Equal(RoomTypeOnPremState.NotAttempted, banner.OnPremRoomType!.State);
        Assert.EndsWith(" The room type was not written on-premises: Not attempted: the re-check of your permission refused it (Authorization denied).", banner.Message, StringComparison.Ordinal);
        AssertRecordedAsThePartialItIs(banner.Message);
    }

    [Fact]
    public async Task AStoreThatCannotBeReadAtTheTag_RefusesIt_SayingSo()
    {
        _h.AtCall = command => { if (command == "Set-MailboxCalendarConfiguration") _r.PermissionStoreUnreadable = true; };

        var banner = await ApplyTheType(synced: true);

        Assert.DoesNotContain("Set-ADUser", _h.Writes);
        Assert.True(banner.Partial);
        Assert.EndsWith($" The room type was not written on-premises: Not attempted: {AuthorizationRecheck.Unreadable}", banner.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("denied", banner.Message, StringComparison.Ordinal);
    }

    // ---- the harness ----

    private Page? _page;

    private void Withdraw(string how)
    {
        if (how == "marked")
            _r.MarkTheCircuitRevoked();
        else
            _r.Withdraw(byRevokingTheCircuit: how == "revoked");
    }

    // A refusal after a write: recorded as the partial it is - what was written and what was not attempted - on the
    // apply's row and in the one notice, never as a refusal that wrote nothing; and shown on the page.
    private void AssertRecordedAsThePartialItIs(string said)
    {
        var row = MainRow();
        Assert.Equal(said, RecheckBeforeWriteHarness.Text(row, "error"));
        Assert.Null(RecheckBeforeWriteHarness.Text(row, "refusedAt"));
        Assert.DoesNotContain("Nothing was written", said, StringComparison.Ordinal);
        var notice = Assert.Single(_r.AdminNotices());
        Assert.False(notice.Success);
        Assert.Equal(said, notice.Error);
        Assert.Contains(said, RenderedText());
    }

    private async Task<RoomOperationResult> ApplyTheType(bool synced, string type = "Standard", bool removeExisting = false)
    {
        _page = BuildPage(synced, type, removeExisting);
        await RecheckBeforeWriteHarness.Call(_page, "SetSingleRoomType");
        return Assert.IsType<RoomOperationResult>(typeof(Page).GetField("result", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(_page));
    }

    private Page BuildPage(bool synced, string type, bool removeExisting)
    {
        var page = new Page();
        _r.Inject(page, checksPrincipals: false);
        RecheckBeforeWriteHarness.SetProperty(page, "RoomService", new Service(_h));
        RecheckBeforeWriteHarness.SetProperty(page, "OpTrace", _h.Trace);
        RecheckBeforeWriteHarness.SetProperty(page, "RoomBinder", Binder(synced));
        RecheckBeforeWriteHarness.SetField(page, "typeRoomEmail", Typed);
        RecheckBeforeWriteHarness.SetField(page, "typeTicketNumber", RecheckBeforeWriteHarness.Ticket);
        RecheckBeforeWriteHarness.SetField(page, "selectedRoomType", type);
        RecheckBeforeWriteHarness.SetField(page, "typeTimezone", "GMT Standard Time");
        RecheckBeforeWriteHarness.SetField(page, "typeRemovePerms", removeExisting);
        RecheckBeforeWriteHarness.SetField(page, "authChecked", true);
        return page;
    }

    private List<JsonElement> TypeRows() =>
        _r.AuditRows().Where(row => RecheckBeforeWriteHarness.Text(row, "action") == TypeAction).ToList();

    private JsonElement MainRow() =>
        Assert.Single(TypeRows(), row => !row.TryGetProperty(ConferenceRoomService.SideAuditKey, out _));

    private List<JsonElement> SideRows(string write) =>
        TypeRows().Where(row => RecheckBeforeWriteHarness.Text(row, ConferenceRoomService.SideWriteAuditKey) == write).ToList();

#pragma warning disable BL0006 // the render tree is read as the renderer reads it
    private string RenderedText()
    {
        using var builder = new RenderTreeBuilder();
        typeof(Page).GetMethod("BuildRenderTree", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(_page, [builder]);
        (typeof(RenderTreeBuilder).GetMethod("AssertTreeIsValid", BindingFlags.Instance | BindingFlags.NonPublic)
            ?? throw new InvalidOperationException("RenderTreeBuilder.AssertTreeIsValid not found - this test is stale"))
            .Invoke(builder, [_page]);
        var frames = builder.GetFrames();
        return string.Join(" ", frames.Array.Take(frames.Count).Select(frame => frame.FrameType switch
        {
            Microsoft.AspNetCore.Components.RenderTree.RenderTreeFrameType.Text => frame.TextContent,
            Microsoft.AspNetCore.Components.RenderTree.RenderTreeFrameType.Markup => frame.MarkupContent,
            _ => "",
        }));
    }
#pragma warning restore BL0006

    /// <summary>The room service with its credential, directory runspace and on-premises Exchange session replaced by the harness.</summary>
    private sealed class Service : ConferenceRoomService
    {
        private readonly ExchangeWriteHarness _h;

        public Service(ExchangeWriteHarness h)
            : base(h.Pool, null!, h.ModuleConfig, null!, h.Trace, h.ConfigWithOnPremExchange(), NullLogger<ConferenceRoomService>.Instance)
        {
            _h = h;
            MailTipReadBackPause = _ => { }; // no test sleeps
        }

        protected override Task<(string username, string password, string domain)?> GetModuleCredentialsAsync(string purpose, CancellationToken cancellationToken) =>
            Task.FromResult<(string username, string password, string domain)?>(("svc", "secret", "CONTOSO"));

        protected override Runspace OpenDirectoryRunspace() => _h.OpenDirectoryRunspace();

        // The on-premises Exchange session is the harness's: no remoting session is opened.
        protected override void ConnectOnPrem(System.Management.Automation.PowerShell ps, string username, string password, string domain, int maxRetries = 3, CancellationToken cancellationToken = default) =>
            _h.DefineOnPremSession(ps);
    }

    /// <summary>The shared SID binder, binding the room to its account, with the sync state the test gives it.</summary>
    private sealed class RoomResolvingCheck(IWebHostEnvironment env, IConfiguration config, ModuleConfigService moduleConfig,
        ProtectedPrincipalRepository repo, DelineaService delinea, bool synced)
        : ProtectedPrincipalService(env, config, moduleConfig, repo, delinea, NullLogger<ProtectedPrincipalService>.Instance)
    {
        public override Task<(ResolvedDirectoryPrincipal? principal, ResolutionStatus status)> BindSyncedRecipientAsync(
            string identity, ResolvedRecipient recipient) =>
            Task.FromResult<(ResolvedDirectoryPrincipal? principal, ResolutionStatus status)>((
                new ResolvedDirectoryPrincipal("Test", "Room 1", Typed, null, Typed, null, CheckedObject, null, ExchangeGuid: Checked, ExistsOnPrem: synced),
                ResolutionStatus.Resolved));
    }

    private ConferenceRoomBinder Binder(bool synced)
    {
        var env = Substitute.For<IWebHostEnvironment>();
        env.ContentRootPath.Returns(_h.Dir);
        var http = Substitute.For<IHttpClientFactory>();
        http.CreateClient(Arg.Any<string>()).Returns(_ => new HttpClient());
        var extLog = new ExtendedLogService(_h.Config, env, TestConfigStore.CreateAppSettings(_h.Dir), NullLogger<ExtendedLogService>.Instance);
        var delinea = new DelineaService(http, TestVault.From(_h.Config), NullLogger<DelineaService>.Instance, extLog, _h.Trace);
        var check = new RoomResolvingCheck(env, _h.Config, _h.ModuleConfig, TestConfigStore.CreateProtectedPrincipal(_h.Dir), delinea, synced);
        var exchange = synced ? RoomBinderFixtures.ExchangeKnowsASyncedRoom(Checked) : ExchangeKnowsACloudOnlyRoom();
        return new ConferenceRoomBinder(exchange, check, NullLogger<ConferenceRoomBinder>.Instance);
    }

    /// <summary>Exchange knowing every identity as the room mailbox, not synchronized from on-premises.</summary>
    private static IIdentityResolver ExchangeKnowsACloudOnlyRoom()
    {
        var resolver = Substitute.For<IIdentityResolver>();
        resolver.ResolveRecipientAsync(Arg.Any<string>()).Returns(call => new ResolvedRecipient(
            call.Arg<string>(), "ext-" + call.Arg<string>(), "UserMailbox", ExistsOnPrem: false, ExchangeGuid: Checked,
            RecipientTypeDetails: "RoomMailbox"));
        return resolver;
    }
}
