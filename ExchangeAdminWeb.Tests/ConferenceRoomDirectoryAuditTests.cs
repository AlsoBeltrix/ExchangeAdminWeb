using System.Collections;
using System.Management.Automation.Runspaces;
using System.Reflection;
using System.Security.Claims;
using System.Text.Json;
using ExchangeAdminWeb.Models;
using ExchangeAdminWeb.Modules;
using ExchangeAdminWeb.Services;
using ExchangeAdminWeb.Services.Jobs;
using ExchangeAdminWeb.Services.Progress;
using ExchangeAdminWeb.Services.Storage;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Page = ExchangeAdminWeb.Components.Pages.ConferenceRooms;

namespace ExchangeAdminWeb.Tests;

/// <summary>
/// aud-a2g: a Room Finder audit row names a written directory object only when an Active Directory
/// write succeeded, and names the object the service says it wrote. Both rows used to carry
/// <c>writtenDirectoryObject</c> on every Finder apply, whatever Active Directory was or was not told.
/// </summary>
/// <remarks>
/// Both audit surfaces, driven for real, not scanned. The page: a real <see cref="Page"/> instance
/// with its injected services set through reflection (the <see cref="OutOfOfficeRequestCaptureTests"/>
/// idiom) and its single-room handler invoked. The bulk path: the real
/// <see cref="ConferenceRoomBulkProcessor"/>. Both over the real <see cref="ConferenceRoomService"/> on
/// <see cref="ExchangeWriteHarness"/>, the real <see cref="ConferenceRoomBinder"/> (its
/// resolver scripted to the synced room) and the real audit, read back from its JSONL file.
/// </remarks>
public sealed class ConferenceRoomDirectoryAuditTests : IDisposable
{
    private const string Typed = "room1@contoso.test";
    private const string Building = "Building 1";
    private static readonly Guid Checked = Guid.Parse("0f0f0f0f-1111-4222-8333-444444444444");
    private static readonly Guid Other = Guid.Parse("0f0f0f0f-5555-4666-8777-888888888888");
    private const string CheckedObject = "5a5a5a5a-0000-4000-8000-000000000001";

    // Exchange Online's refusal of a cloud add to a list synchronized from on-premises.
    private const string OnPremMastered =
        "The operation on the group failed because it's out of the current user's write scope. The action can't be "
        + "performed on the object because the object is being synchronized from your on-premises organization.";

    // A write error that is not a value already there (aud-a2n).
    private const string TimedOut = "The operation was aborted because the client side timeout limit was exceeded.";

    private readonly ExchangeWriteHarness _h = new();
    private readonly ActivityProgressService _progress = new();
    private readonly SectionAccessService _sectionAccess;

    // aud-a2o. The row the bulk surface returned - what a job's row table shows - on the last bulk apply.
    private BulkJobRowOutcome? _bulkRow;

    // aud-a2r. The email service the page was built with, so a test can read the admin notification it sent.
    private EmailService? _pageEmail;

    public ConferenceRoomDirectoryAuditTests()
    {
        _h.AddMailbox(Typed, Checked, recipientTypeDetails: "RoomMailbox");
        _h.DirectoryObjects[CheckedObject] = new Hashtable
        {
            ["ObjectGUID"] = Guid.Parse(CheckedObject),
            ["DistinguishedName"] = "CN=Room 1,OU=Rooms,DC=contoso,DC=test",
        };
        // The processor runs only for an enabled module; Exchange Online stays on for the pool.
        _h.Enablement.SaveEnablement(new Dictionary<string, bool>
        {
            [ExoConnectionPool.ConfigModuleKey] = true,
            [ConferenceRoomBulkProcessor.ModuleName] = true,
        });
        var store = TestConfigStore.Create(_h.Dir);
        new SectionAccessRepository(store).SaveAll(new Dictionary<string, string[]> { ["ConferenceRooms"] = ["AllUsers"] });
        _sectionAccess = new SectionAccessService(_h.Config, NullLogger<SectionAccessService>.Instance, Environment(),
            new ModuleCatalog(), new SectionAccessRepository(store));
    }

    public void Dispose()
    {
        _progress.Dispose();
        _h.Dispose();
    }

    // ---- the scenarios, each on both surfaces ------------------------------------------------

    [Theory]
    [InlineData("page")]
    [InlineData("bulk")]
    public async Task NoActiveDirectoryWrite_TheAuditNamesNoDirectoryObject(string surface)
    {
        // The codex trigger: a synced room (the binder bound its AD object), no City/State/Country, a
        // cloud list. Every write is Exchange's; the row names none in Active Directory.
        var row = await ApplyAndReadAudit(surface);

        Assert.Equal("Success", row.GetProperty("result").GetString());
        Assert.Equal(Checked.ToString("D"), row.GetProperty(ValidatedMailbox.AuditKey).GetString());
        Assert.Empty(_h.CallsTo("Set-ADUser"));
        Assert.Empty(_h.CallsTo("Set-ADGroup"));
        Assert.False(row.TryGetProperty(ValidatedMailbox.DirectoryAuditKey, out _), row.ToString());
    }

    [Theory]
    [InlineData("page")]
    [InlineData("bulk")]
    public async Task CityWritten_TheAuditNamesTheObjectWritten(string surface)
    {
        var row = await ApplyAndReadAudit(surface, city: "Dublin");

        Assert.Equal("Success", row.GetProperty("result").GetString());
        Assert.Equal("Success", _h.CompletionOf(row).GetProperty("result").GetString());
        Assert.Equal(CheckedObject, ExchangeWriteHarness.Bound(Assert.Single(_h.CallsTo("Set-ADUser")), "Identity"));
        Assert.Equal(CheckedObject, row.GetProperty(ValidatedMailbox.DirectoryAuditKey).GetString());
        Assert.False(row.TryGetProperty(ConferenceRoomService.AttributesConfirmedAuditKey, out _), row.ToString());
    }

    [Theory]
    [InlineData("page")]
    [InlineData("bulk")]
    public async Task ASetADUserThatFails_IsNotRecordedAsWritten(string surface)
    {
        _h.Failures["Set-ADUser"] = "Insufficient access rights to perform the operation";

        var row = await ApplyAndReadAudit(surface, city: "Dublin");

        Assert.Equal("Failed", row.GetProperty("result").GetString());
        Assert.Single(_h.CallsTo("Set-ADUser"));
        Assert.False(row.TryGetProperty(ValidatedMailbox.DirectoryAuditKey, out _), row.ToString());
        Assert.False(row.TryGetProperty(ConferenceRoomService.AttributesConfirmedAuditKey, out _), row.ToString());
    }

    [Theory]
    [InlineData("page")]
    [InlineData("bulk")]
    public async Task ACityWriteWhoseReadBackCannotBeMade_IsOutcomeUnknown_FiledUndetermined_AndLabelledUnknownInAJob(string surface)
    {
        // Set-ADUser was sent and accepted, and its read-back could not be made: whether City/State/Country are there is
        // not known. The row says so, is filed Undetermined on both surfaces, names no object written, and a job labels it
        // UNKNOWN - as a room type whose read-back could not be made goes.
        _h.AttributeReadBackFailure = "The server is not operational.";

        var row = await ApplyAndReadAudit(surface, city: "Dublin");

        Assert.Equal("Undetermined", row.GetProperty("result").GetString());
        // The apply's own trace operation completes as its row is filed, not Failed.
        Assert.Equal("Undetermined", _h.CompletionOf(row).GetProperty("result").GetString());
        Assert.Single(_h.CallsTo("Set-ADUser"));
        Assert.False(row.TryGetProperty(ValidatedMailbox.DirectoryAuditKey, out _), row.ToString());
        var said = row.GetProperty("error").GetString()!;
        Assert.StartsWith("Partial: Building/Capacity/Floor were set in Exchange Online. Whether City/State/Country were written on-premises is not known: ", said, StringComparison.Ordinal);
        Assert.Contains("The server is not operational.", said, StringComparison.Ordinal);
        Assert.EndsWith(" Check the room's City, State and Country (l, st, co) on-premises before re-running.", said, StringComparison.Ordinal);
        Assert.Empty(_h.CallsTo("Set-MailboxRegionalConfiguration"));
        if (surface == "bulk")
        {
            var outcome = Assert.IsType<BulkJobRowOutcome>(_bulkRow);
            Assert.Equal(BulkJobRowStatus.Partial, outcome.Status);
            // Set-Place was written before the City/State/Country write whose outcome is not known: the row says both.
            Assert.Equal($"{ConferenceRoomBulkProcessor.OutcomeUnknownRow} In this room: written; not confirmed. {said}", outcome.Message);
            Assert.True(ConferenceRoomBulkProcessor.IsOutcomeUnknown(new BulkJobRow { JobId = "j", RowIndex = 0, Target = Typed, Status = outcome.Status, Message = outcome.Message }));
        }
    }

    [Theory]
    [InlineData("page")]
    [InlineData("bulk")]
    public async Task ACityWriteTheReadBackDoesNotShow_IsAPartialRow_FiledFailed_NotUndetermined(string surface)
    {
        _h.SetAdUserChangesNothing = true;

        var row = await ApplyAndReadAudit(surface, city: "Dublin");

        Assert.Equal("Failed", row.GetProperty("result").GetString());
        Assert.Equal("Failed", _h.CompletionOf(row).GetProperty("result").GetString());
        Assert.StartsWith("Partial: Building/Capacity/Floor were set in Exchange Online, but City/State/Country failed: ", row.GetProperty("error").GetString(), StringComparison.Ordinal);
        if (surface == "bulk")
            Assert.False(Assert.IsType<BulkJobRowOutcome>(_bulkRow).Message!.StartsWith(ConferenceRoomBulkProcessor.OutcomeUnknownRow, StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("page")]
    [InlineData("bulk")]
    public async Task ASetADUserThatAppliedThenFailed_IsASuccess_RecordedAsConfirmed_NotAsWritten(string surface)
    {
        // aud-a2q, aud-a2n's rule on this write: Set-ADUser applied City/State/Country, then reported a timeout. The
        // read-back finds them, so the row succeeds; the audit names no written object and records the attributes
        // confirmed, with the write's error text - and a bulk row says so in its message, as its audit does.
        _h.SetAdUserFailsAfterApplying = TimedOut;

        var row = await ApplyAndReadAudit(surface, city: "Dublin");

        Assert.Equal("Success", row.GetProperty("result").GetString());
        Assert.Single(_h.CallsTo("Set-ADUser"));
        Assert.False(row.TryGetProperty(ValidatedMailbox.DirectoryAuditKey, out _), row.ToString());
        var confirmed = row.GetProperty(ConferenceRoomService.AttributesConfirmedAuditKey).GetString();
        Assert.NotNull(confirmed);
        Assert.StartsWith(ConferenceRoomService.AttributesConfirmedAfterWriteError, confirmed, StringComparison.Ordinal);
        Assert.Contains(TimedOut, confirmed, StringComparison.Ordinal);
        if (surface == "bulk")
        {
            var outcome = Assert.IsType<BulkJobRowOutcome>(_bulkRow);
            Assert.Equal(BulkJobRowStatus.Success, outcome.Status);
            Assert.Contains(confirmed, outcome.Message, StringComparison.Ordinal);
        }
    }

    [Theory]
    [InlineData("page")]
    [InlineData("bulk")]
    public async Task ASetADUserTheReadBackDoesNotShow_IsNotRecordedAsWritten(string surface)
    {
        // aud-a2p. Set-ADUser raises nothing and changes nothing: City does not read back as written, so the row
        // fails and names no written object - it used to be a success naming the room's object.
        _h.SetAdUserChangesNothing = true;

        var row = await ApplyAndReadAudit(surface, city: "Dublin");

        Assert.Equal("Failed", row.GetProperty("result").GetString());
        Assert.Single(_h.CallsTo("Set-ADUser"));
        Assert.False(row.TryGetProperty(ValidatedMailbox.DirectoryAuditKey, out _), row.ToString());
    }

    [Theory]
    [InlineData("page")]
    [InlineData("bulk")]
    public async Task AWriteThatSucceeded_IsRecordedEvenWhenALaterStepFails(string surface)
    {
        // Partial: City/State/Country reached Active Directory, then the timezone failed. The object
        // WAS written, so the failed row still names it.
        // Refused: a bare string is an outcome not known (not confirmed), not a failed step.
        _h.Failures["Set-MailboxRegionalConfiguration"] = ExchangeWriteHarness.Refused("The time zone could not be set.");

        var row = await ApplyAndReadAudit(surface, city: "Dublin");

        Assert.Equal("Failed", row.GetProperty("result").GetString());
        Assert.Single(_h.CallsTo("Set-ADUser"));
        Assert.Equal(CheckedObject, row.GetProperty(ValidatedMailbox.DirectoryAuditKey).GetString());
    }

    [Theory]
    [InlineData("page")]
    [InlineData("bulk")]
    public async Task TheOnPremRoomListAdd_IsRecordedAsWritten(string surface)
    {
        _h.ListSyncState[ConferenceRoomService.BuildRoomListName(Building)] = true;
        _h.Failures["Add-DistributionGroupMember"] = OnPremMastered;

        var row = await ApplyAndReadAudit(surface);

        Assert.Equal("Success", row.GetProperty("result").GetString());
        Assert.Equal("CN=Room 1,OU=Rooms,DC=contoso,DC=test", ExchangeWriteHarness.AddedMember(Assert.Single(_h.CallsTo("Set-ADGroup"))));
        Assert.Equal(CheckedObject, row.GetProperty(ValidatedMailbox.DirectoryAuditKey).GetString());
        Assert.False(row.TryGetProperty(ConferenceRoomService.MembershipConfirmedAuditKey, out _), row.ToString());
    }

    // A queued job's room goes through the same room-list preflight and on-premises add: with a writable controller of the
    // group's domain located before the writes, the preflight's membership read and the add's membership read, write and
    // read-back all go to it; with none, the row is refused in its preflight, nothing is written, and the job's row and its
    // audit say why, with nothing recorded as written or in place.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AJobsRoom_IsAddedToItsOnPremList_ThroughTheOneLocatedController_OrNotAtAll(bool located)
    {
        const string Controller = "dc7.contoso.test";
        _h.ListSyncState[ConferenceRoomService.BuildRoomListName(Building)] = true;
        _h.Failures["Add-DistributionGroupMember"] = OnPremMastered;
        if (located)
            _h.DomainControllers["contoso.test"] = Controller;
        else
            _h.Failures["Get-ADDomainController"] = "The locator is unavailable.";

        var row = await ApplyAndReadAudit("bulk");

        var outcome = Assert.IsType<BulkJobRowOutcome>(_bulkRow);
        var calls = _h.Calls.Cast<Hashtable>().ToList();
        var locate = Assert.Single(Enumerable.Range(0, calls.Count), i => (string)calls[i]["__Command"]! == "Get-ADDomainController");
        var add = calls.Skip(locate + 1).Where(c => ((string)c["__Command"]!).Contains("-AD", StringComparison.Ordinal)).ToList();
        var setPlace = calls.FindIndex(c => (string)c["__Command"]! == "Set-Place");
        if (located)
        {
            Assert.True(locate < setPlace, $"located at {locate}, Set-Place at {setPlace}");
            Assert.Equal("Success", row.GetProperty("result").GetString());
            Assert.Equal(BulkJobRowStatus.Success, outcome.Status);
            // The preflight's membership read, then the add's membership read, its write and its read-back: all on it.
            var membershipCalls = add.Where(c => (string)c["__Command"]! == "Set-ADGroup"
                || (ExchangeWriteHarness.Bound(c, "Properties") is IEnumerable properties && properties.Cast<object>().Any(p => p?.ToString() == "member"))).ToList();
            Assert.Equal(["Get-ADGroup", "Get-ADGroup", "Set-ADGroup", "Get-ADGroup"], membershipCalls.Select(c => (string)c["__Command"]!));
            Assert.All(membershipCalls, c => Assert.Equal(Controller, ExchangeWriteHarness.Bound(c, "Server")));
            Assert.Equal(CheckedObject, row.GetProperty(ValidatedMailbox.DirectoryAuditKey).GetString());
            return;
        }
        Assert.Equal(-1, setPlace);
        Assert.Empty(_h.Writes);
        Assert.Empty(_h.CallsTo("Set-ADGroup"));
        Assert.Equal("Failed", row.GetProperty("result").GetString());
        Assert.Equal(BulkJobRowStatus.Failed, outcome.Status);
        var said = $"Room list '{ConferenceRoomService.BuildRoomListName(Building)}' is synchronized from on-premises, and no writable domain controller of the domain of its on-premises group "
            + $"{ExchangeWriteHarness.DirectoryGroupDn(ExchangeWriteHarness.DefaultDirectoryGroupGuid)} could be located (The locator is unavailable), "
            + "so the room cannot be added to it. Nothing was written.";
        Assert.Contains(said, outcome.Message, StringComparison.Ordinal);
        Assert.Equal(said, row.GetProperty("error").GetString());
        Assert.False(outcome.Message!.StartsWith(ConferenceRoomBulkProcessor.OutcomeUnknownRow, StringComparison.Ordinal));
        Assert.False(row.TryGetProperty(ValidatedMailbox.DirectoryAuditKey, out _), row.ToString());
        Assert.False(row.TryGetProperty(ConferenceRoomService.MembershipConfirmedAuditKey, out _), row.ToString());
        Assert.False(row.GetProperty(ConferenceRoomService.PartiallyWrittenAuditKey).GetBoolean());
        Assert.Empty(row.GetProperty(ConferenceRoomService.AlreadyInPlaceAuditKey).EnumerateArray());
    }

    [Theory]
    [InlineData("page")]
    [InlineData("bulk")]
    public async Task ARoomAlreadyOnItsOnPremList_IsNotRecordedAsWritten(string surface)
    {
        // The on-prem add's idempotency check finds the room already a member - its DN on the group's
        // member attribute (aud-a2i) - and writes nothing.
        _h.ListSyncState[ConferenceRoomService.BuildRoomListName(Building)] = true;
        _h.Failures["Add-DistributionGroupMember"] = OnPremMastered;
        _h.DirectoryGroupMembers.Add("CN=Room 1,OU=Rooms,DC=contoso,DC=test");

        var row = await ApplyAndReadAudit(surface);

        Assert.Equal("Success", row.GetProperty("result").GetString());
        Assert.Empty(_h.CallsTo("Set-ADGroup"));
        Assert.False(row.TryGetProperty(ValidatedMailbox.DirectoryAuditKey, out _), row.ToString());
        // The membership the group already held is recorded as already in place, in the audit's closed list.
        Assert.Equal([ConferenceRoomService.RoomListMembershipInPlace],
            row.GetProperty(ConferenceRoomService.AlreadyInPlaceAuditKey).EnumerateArray().Select(e => e.GetString()));
    }

    // The on-premises no-op is said in the result's message - which a job's row keeps - in words about the membership,
    // not as "nothing was written" after the metadata write.
    [Fact]
    public void ANoOpMembership_IsSaidAsAMembershipThatNeededNoChange()
    {
        Assert.Equal("Already in on-prem room list 'L': no membership change was needed.",
            ConferenceRoomService.BuildOnPremRoomListNotWrittenMessage("L", confirmedAfterWrite: false));
        Assert.Equal("Already in room list 'L': no membership change was needed.", ConferenceRoomService.BuildRoomListAlreadyInMessage("L"));
    }

    [Theory]
    [InlineData("page")]
    [InlineData("bulk")]
    public async Task AnOnPremAddTheReadBackDoesNotShow_IsNotRecordedAsWritten(string surface)
    {
        // aud-a2l. Set-ADGroup raises nothing and changes nothing: the read-back does not find the room, so
        // the row is a failure and names no written object - it used to be a success naming the room.
        _h.ListSyncState[ConferenceRoomService.BuildRoomListName(Building)] = true;
        _h.Failures["Add-DistributionGroupMember"] = OnPremMastered;
        _h.SetAdGroupChangesNothing = true;

        var row = await ApplyAndReadAudit(surface);

        Assert.Equal("Failed", row.GetProperty("result").GetString());
        Assert.Single(_h.CallsTo("Set-ADGroup"));
        Assert.False(row.TryGetProperty(ValidatedMailbox.DirectoryAuditKey, out _), row.ToString());
    }

    [Theory]
    [InlineData("page", true)]
    [InlineData("page", false)]
    [InlineData("bulk", true)]
    [InlineData("bulk", false)]
    public async Task AnOnPremAddRefusedAsAValueAlreadyThere_IsNeverRecordedAsWritten(string surface, bool theRoomIsThere)
    {
        // aud-a2l's race, and aud-a2n's folded-in item 1. The write is refused as a value already there: a
        // success when the read-back finds the room (another actor's add landed first), a failure when it does
        // not - and in neither is the room recorded as written, this row's write having been refused (aud-a2g:
        // name only what a write produced). The success records the confirmed membership instead.
        _h.ListSyncState[ConferenceRoomService.BuildRoomListName(Building)] = true;
        _h.Failures["Add-DistributionGroupMember"] = OnPremMastered;
        if (theRoomIsThere)
            _h.AnotherAddLandsFirst = true;
        else
            _h.Failures["Set-ADGroup"] = ExchangeWriteHarness.DuplicateMemberValueError;

        var row = await ApplyAndReadAudit(surface);

        Assert.Single(_h.CallsTo("Set-ADGroup"));
        Assert.False(row.TryGetProperty(ValidatedMailbox.DirectoryAuditKey, out _), row.ToString());
        if (theRoomIsThere)
        {
            Assert.Equal("Success", row.GetProperty("result").GetString());
            Assert.StartsWith(ConferenceRoomService.ConfirmedAfterRefusal,
                row.GetProperty(ConferenceRoomService.MembershipConfirmedAuditKey).GetString(), StringComparison.Ordinal);
        }
        else
        {
            Assert.Equal("Failed", row.GetProperty("result").GetString());
            Assert.False(row.TryGetProperty(ConferenceRoomService.MembershipConfirmedAuditKey, out _), row.ToString());
        }
    }

    [Theory]
    [InlineData("page")]
    [InlineData("bulk")]
    public async Task AnOnPremAddThatAppliedThenFailed_IsASuccess_RecordedAsConfirmed_NotAsWritten(string surface)
    {
        // aud-a2n, the folded-in item 2: Set-ADGroup applied the add, then reported a timeout. The read-back
        // finds the room, so the row succeeds; the audit names no written object and records the confirmed
        // membership with the write's error text.
        _h.ListSyncState[ConferenceRoomService.BuildRoomListName(Building)] = true;
        _h.Failures["Add-DistributionGroupMember"] = OnPremMastered;
        _h.SetAdGroupFailsAfterApplying = TimedOut;

        var row = await ApplyAndReadAudit(surface);

        Assert.Equal("Success", row.GetProperty("result").GetString());
        Assert.False(row.TryGetProperty(ValidatedMailbox.DirectoryAuditKey, out _), row.ToString());
        var confirmed = row.GetProperty(ConferenceRoomService.MembershipConfirmedAuditKey).GetString();
        Assert.StartsWith(ConferenceRoomService.ConfirmedAfterWriteError, confirmed, StringComparison.Ordinal);
        Assert.Contains(TimedOut, confirmed, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("refused, the room there")]
    [InlineData("applied, then failed")]
    public async Task ABulkRowConfirmedNotWritten_SaysSoInItsMessage_AsItsAuditDoes(string write)
    {
        // aud-a2o. A bulk job shows each row's message and not its steps, where the page shows a membership the
        // read-back confirmed rather than this row's write (aud-a2n), so such a row read as any applied add. Its
        // message now carries the detail its audit records.
        _h.ListSyncState[ConferenceRoomService.BuildRoomListName(Building)] = true;
        _h.Failures["Add-DistributionGroupMember"] = OnPremMastered;
        if (write == "refused, the room there")
            _h.AnotherAddLandsFirst = true;
        else
            _h.SetAdGroupFailsAfterApplying = TimedOut;

        var row = await ApplyAndReadAudit("bulk");

        var confirmed = row.GetProperty(ConferenceRoomService.MembershipConfirmedAuditKey).GetString();
        Assert.NotNull(confirmed);
        var outcome = Assert.IsType<BulkJobRowOutcome>(_bulkRow);
        Assert.Equal(BulkJobRowStatus.Success, outcome.Status);
        Assert.Contains(confirmed, outcome.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("page")]
    [InlineData("bulk")]
    public async Task AnApplyThatThrows_IsNotRecordedAsWritten(string surface)
    {
        // Exchange answers the room's GUID with a different mailbox, so the read-back throws before
        // any write. The exception paths have no result to report a write from, and record none.
        _h.AddMailbox("other@contoso.test", Other, recipientTypeDetails: "RoomMailbox");
        _h.Mailboxes[Checked.ToString("D")] = _h.Mailboxes["other@contoso.test"];

        var row = await ApplyAndReadAudit(surface, city: "Dublin");

        Assert.Equal("Failed", row.GetProperty("result").GetString());
        Assert.Empty(_h.Writes);
        Assert.False(row.TryGetProperty(ValidatedMailbox.DirectoryAuditKey, out _), row.ToString());
    }

    [Theory]
    [InlineData("clean")]
    [InlineData("attributes")]
    [InlineData("membership")]
    [InlineData("both")]
    [InlineData("partial")]
    public async Task TheAdminNotification_CarriesWhatTheReadBackConfirmedAfterAnError_OnARowOfItsOwn(string apply)
    {
        // aud-a2r, folded in from codex's a2q review. A directory write that reported an error and was then confirmed by
        // its read-back - City/State/Country (aud-a2q), the room-list membership (aud-a2n) - was recorded so on the page,
        // the result and the audit, but the admin notification was the generic success: the page passed the row's message
        // only as the error of a failure. Each detail is now a row of the notification's own, the text the audit records,
        // never the error field; a clean apply's notification is the room alone, as before; and a partial whose
        // City/State/Country were confirmed before a later step failed carries the row beside its error, as its audit does.
        if (apply is "attributes" or "both" or "partial")
            _h.SetAdUserFailsAfterApplying = TimedOut;
        if (apply is "clean" or "membership" or "both")
        {
            _h.ListSyncState[ConferenceRoomService.BuildRoomListName(Building)] = true;
            _h.Failures["Add-DistributionGroupMember"] = OnPremMastered;
        }
        if (apply is "membership" or "both")
            _h.SetAdGroupFailsAfterApplying = TimedOut;
        if (apply == "partial")
            _h.Failures["Set-MailboxRegionalConfiguration"] = ExchangeWriteHarness.Refused("The time zone could not be set.");

        var audit = await ApplyAndReadAudit("page", city: apply == "membership" ? "" : "Dublin");
        var (success, details, error) = AdminNotification();

        var rows = new List<string> { "Room" };
        if (apply is "attributes" or "both" or "partial")
            rows.Add(ConferenceRoomService.AttributesConfirmedNotificationRow);
        if (apply is "membership" or "both")
            rows.Add(ConferenceRoomService.MembershipConfirmedNotificationRow);
        Assert.Equal(rows, details.Keys);
        Assert.Equal(Typed, details["Room"]);
        if (details.TryGetValue(ConferenceRoomService.AttributesConfirmedNotificationRow, out var attributes))
        {
            Assert.StartsWith(ConferenceRoomService.AttributesConfirmedAfterWriteError, attributes, StringComparison.Ordinal);
            Assert.Contains(TimedOut, attributes, StringComparison.Ordinal);
            Assert.Equal(audit.GetProperty(ConferenceRoomService.AttributesConfirmedAuditKey).GetString(), attributes);
        }
        if (details.TryGetValue(ConferenceRoomService.MembershipConfirmedNotificationRow, out var membership))
        {
            Assert.StartsWith(ConferenceRoomService.ConfirmedAfterWriteError, membership, StringComparison.Ordinal);
            Assert.Equal(audit.GetProperty(ConferenceRoomService.MembershipConfirmedAuditKey).GetString(), membership);
        }
        if (apply == "partial")
        {
            Assert.False(success);
            Assert.Equal("Failed", audit.GetProperty("result").GetString());
            Assert.NotNull(error);
            Assert.StartsWith("Partial: ", error, StringComparison.Ordinal);
            Assert.DoesNotContain(ConferenceRoomService.AttributesConfirmedAfterWriteError, error, StringComparison.Ordinal);
            // Written in part: the notice says PARTIAL, never FAILED.
            Assert.Contains(_pageEmail!.ReceivedCalls(), c => c.GetMethodInfo().Name == nameof(EmailService.SendModuleNotificationAsync)
                && Equals(c.GetArguments()[4], ConferenceRoomService.PartialNotice));
        }
        else
        {
            Assert.True(success);
            Assert.Equal("Success", audit.GetProperty("result").GetString());
            Assert.Null(error);
        }
    }

    // A job's row keeps the message, not the steps: a list the row created, and an add not confirmed after it, are both
    // in the row's message, the list by its name and the identity Exchange returned; and a list that could not be read
    // again is said as that.
    [Theory]
    [InlineData("created")]
    [InlineData("unreadable")]
    public async Task AJobRowWhoseAddIsNotConfirmed_SaysWhatIsKnown_InItsMessage(string apply)
    {
        var list = ConferenceRoomService.BuildRoomListName(Building);
        if (apply == "created")
        {
            _h.MissingLists.Add(list);
            _h.MissingLists.Add(ConferenceRoomService.BuildLegacyRoomListName(Building));
        }
        _h.Failures["Add-DistributionGroupMember"] = new TaskCanceledException("The request was canceled due to the configured HttpClient.Timeout of 100 seconds elapsing.");
        if (apply == "unreadable")
        {
            _h.AtCall = command =>
            {
                if (command == "Add-DistributionGroupMember")
                    _h.Failures["Get-DistributionGroupMember"] = ExchangeWriteHarness.ServiceError("The stand-in cannot read the list.");
            };
        }

        await ApplyAndReadAudit("bulk");

        var message = Assert.IsType<BulkJobRowOutcome>(_bulkRow).Message!;
        Assert.StartsWith(ConferenceRoomBulkProcessor.OutcomeUnknownRow, message, StringComparison.Ordinal);
        if (apply == "created")
            Assert.Contains($"room list '{list}' was created (identity {ExchangeWriteHarness.DefaultCreatedListGuid})", message, StringComparison.Ordinal);
        else
            Assert.Contains("The list could not be read again, so whether it holds the room is not known.", message, StringComparison.Ordinal);
    }

    // A job row with no City, State or Country asked for, whose time zone's reply is lost, claims none in its message.
    [Fact]
    public async Task AJobRowWithNoLocationAskedFor_ClaimsNoCityStateOrCountry_InItsMessage()
    {
        _h.Failures["Set-MailboxRegionalConfiguration"] = new TaskCanceledException("The request was canceled due to the configured HttpClient.Timeout of 100 seconds elapsing.");

        await ApplyAndReadAudit("bulk", city: "");

        var message = Assert.IsType<BulkJobRowOutcome>(_bulkRow).Message!;
        Assert.Contains("Partial: metadata was set, but whether the time zone was set is not known: ", message, StringComparison.Ordinal);
        Assert.DoesNotContain("City/State/Country", message, StringComparison.Ordinal);
        Assert.Empty(_h.CallsTo("Set-ADUser"));
    }

    // ---- the harness ---------------------------------------------------------------------------

    // aud-a2r. The one admin notification the page's Room Finder apply sent: its outcome, its detail rows and its error.
    private (bool Success, IReadOnlyDictionary<string, string> Details, string? Error) AdminNotification()
    {
        // The plain notice, or a notice of a stated outcome - a part-written apply's - which is never a success.
        var call = Assert.Single(_pageEmail!.ReceivedCalls(), c =>
            (c.GetMethodInfo().Name == nameof(EmailService.SendAdminNotificationAsync) && (c.GetArguments()[2] as string) == "ConferenceRooms_SetMetadata")
            || (c.GetMethodInfo().Name == nameof(EmailService.SendModuleNotificationAsync) && c.GetArguments()[4] is ModuleNoticeState
                && (c.GetArguments()[3] as string) == "ConferenceRooms_SetMetadata"));
        var arguments = call.GetArguments();
        return arguments[4] is ModuleNoticeState
            ? (false, (IReadOnlyDictionary<string, string>)arguments[6]!, (string?)arguments[7])
            : ((bool)arguments[3]!, (IReadOnlyDictionary<string, string>)arguments[5]!, (string?)arguments[6]);
    }

    private async Task<JsonElement> ApplyAndReadAudit(string surface, string city = "")
    {
        var service = new Service(_h);
        if (surface == "page")
        {
            var page = BuildPage(service, city);
            await (Task)typeof(Page).GetMethod("SetupSingleRoom", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(page, null)!;
            return Assert.Single(_h.AuditRows(), r => r.GetProperty("action").GetString() == "ConferenceRooms_SetMetadata");
        }

        var processor = new ConferenceRoomBulkProcessor(service, Binder(), _h.Trace, _h.Audit,
            Substitute.For<EmailService>(_h.Config, NullLogger<EmailService>.Instance), NullLogger<ConferenceRoomBulkProcessor>.Instance,
            Substitute.For<IBulkJobCancelRequests>(), Substitute.For<IBulkJobRows>());
        _bulkRow = await processor.ProcessRowAsync(FinderJob(city), 0, CancellationToken.None);
        return Assert.Single(_h.AuditRows(), r => r.GetProperty("action").GetString() == "ConferenceRooms_SetMetadata_Bulk");
    }

    /// <summary>The room service with its credential and directory runspace replaced by the harness.</summary>
    private sealed class Service : ConferenceRoomService
    {
        private readonly ExchangeWriteHarness _h;

        public Service(ExchangeWriteHarness h)
            : base(h.Pool, null!, h.ModuleConfig, null!, h.Trace, h.Config, NullLogger<ConferenceRoomService>.Instance) => _h = h;

        protected override Task<(string username, string password, string domain)?> GetModuleCredentialsAsync(string purpose, CancellationToken cancellationToken) =>
            Task.FromResult<(string username, string password, string domain)?>(("svc", "secret", "CONTOSO"));

        protected override Runspace OpenDirectoryRunspace() => _h.OpenDirectoryRunspace();
    }

    /// <summary>The shared SID binder, binding every synced room to the room's account.</summary>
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

    private IWebHostEnvironment Environment()
    {
        var env = Substitute.For<IWebHostEnvironment>();
        env.ContentRootPath.Returns(_h.Dir);
        return env;
    }

    private static IHttpClientFactory HttpClients()
    {
        var factory = Substitute.For<IHttpClientFactory>();
        factory.CreateClient(Arg.Any<string>()).Returns(_ => new HttpClient());
        return factory;
    }

    private ConferenceRoomBinder Binder()
    {
        var env = Environment();
        var extLog = new ExtendedLogService(_h.Config, env, TestConfigStore.CreateAppSettings(_h.Dir), NullLogger<ExtendedLogService>.Instance);
        var delinea = new DelineaService(HttpClients(), TestVault.From(_h.Config), NullLogger<DelineaService>.Instance, extLog, _h.Trace);
        var check = new RoomResolvingCheck(env, _h.Config, _h.ModuleConfig, TestConfigStore.CreateProtectedPrincipal(_h.Dir), delinea);
        return new ConferenceRoomBinder(RoomBinderFixtures.ExchangeKnowsASyncedRoom(Checked), check, NullLogger<ConferenceRoomBinder>.Instance);
    }

    private Page BuildPage(ConferenceRoomService service, string city)
    {
        var page = new Page();
        SetProperty(page, "RoomService", service);
        SetProperty(page, "Audit", _h.Audit);
        SetProperty(page, "ClientInfo", new ExchangeAdminWeb.Services.ClientInfoService { IpAddress = "10.0.0.5" });
        _pageEmail = Substitute.For<EmailService>(_h.Config, NullLogger<EmailService>.Instance);
        SetProperty(page, "Email", _pageEmail);
        SetProperty(page, "Tickets", new TicketGate(new ServiceNowService(_h.Config, NullLogger<ServiceNowService>.Instance, HttpClients())));
        SetProperty(page, "AuthStateProvider", Authentication());
        SetProperty(page, "AuthorizationService", Authorization());
        SetProperty(page, "Revocation", new ExchangeAdminWeb.Authorization.CircuitRevocation());
        SetProperty(page, "OpTrace", _h.Trace);
        SetProperty(page, "Logger", NullLogger<Page>.Instance);
        SetProperty(page, "RoomBinder", Binder());
        SetProperty(page, "Progress", _progress);

        SetField(page, "currentUser", @"CONTOSO\operator");
        SetField(page, "clientIpAddress", "10.0.0.5");
        SetField(page, "roomEmail", Typed);
        SetField(page, "ticketNumber", "INC100");
        SetField(page, "city", city);
        SetField(page, "building", Building);
        SetField(page, "capacity", 8);
        SetField(page, "floor", "2");
        SetField(page, "floorLabel", "Second");
        SetField(page, "displayDevice", "TV");
        SetField(page, "videoDevice", "Polycom");
        SetField(page, "timezone", "GMT Standard Time");
        return page;
    }

    private static BulkJob FinderJob(string city)
    {
        var row = new FinderCsvRow
        {
            Email = Typed,
            City = city,
            Building = Building,
            Capacity = 8,
            Floor = "2",
            FloorLabel = "Second",
            DisplayDeviceName = "TV",
            VideoDeviceName = "Polycom",
            TimeZone = "GMT Standard Time",
        };
        string[] groups = ["AllUsers"];
        var snapshot = new JobAuthorizationSnapshot { Section = "ConferenceRooms", RoleClaims = groups, AuthorizedGroups = groups };
        return new BulkJob
        {
            Id = "j1",
            ModuleId = "ConferenceRooms",
            JobType = ConferenceRoomJobPayload.FinderJobType,
            Status = BulkJobStatus.Running,
            SubmittedBy = "jdoe",
            SubmittedIp = "10.0.0.9",
            Ticket = "INC1",
            AuthSnapshotJson = snapshot.ToJson(),
            PayloadJson = JsonSerializer.Serialize(new ConferenceRoomJobPayload { Kind = ConferenceRoomJobPayload.FinderJobType, FinderRows = [row] }),
            SubmittedAtUtc = DateTime.UtcNow,
        };
    }

    private static AuthenticationStateProvider Authentication()
    {
        var state = new AuthenticationState(RecheckBeforeWriteHarness.SignedIn(@"CONTOSO\operator", RecheckBeforeWriteHarness.OperatorSid));
        var provider = Substitute.For<AuthenticationStateProvider>();
        provider.GetAuthenticationStateAsync().Returns(Task.FromResult(state));
        return provider;
    }

    private static IAuthorizationService Authorization()
    {
        var service = Substitute.For<IAuthorizationService>();
        service.AuthorizeAsync(Arg.Any<ClaimsPrincipal>(), Arg.Any<object?>(), Arg.Any<string>())
            .Returns(AuthorizationResult.Success());
        return service;
    }

    private static void SetProperty(Page page, string name, object value) =>
        typeof(Page).GetProperty(name, BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(page, value);

    private static void SetField(Page page, string name, object? value) =>
        typeof(Page).GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(page, value);
}
