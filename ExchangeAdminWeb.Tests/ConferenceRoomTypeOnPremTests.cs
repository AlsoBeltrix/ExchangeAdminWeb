using System.Collections;
using System.Management.Automation;
using System.Management.Automation.Runspaces;
using System.Text.Json;
using ExchangeAdminWeb.Models;
using ExchangeAdminWeb.Services;
using Microsoft.Extensions.Logging.Abstractions;

namespace ExchangeAdminWeb.Tests;

/// <summary>
/// Conference Rooms, Room Type: the room type tag of a room synchronized from on-premises is written on the room's
/// Active Directory account (extensionAttribute9, the attribute behind CustomAttribute9), by the objectGUID the room
/// binder bound, and read back; a room that is not synced is written in Exchange Online as before.
/// </summary>
/// <remarks>
/// Everything here stops at stand-ins: the Exchange pool's connect seam and the service's directory runspace are the
/// harness's, and the module credential is the test's. The typed string is an alias of a DIFFERENT room in Exchange, and
/// the stand-in directory answers only by objectGUID, so a write handed the typed string lands nowhere.
/// </remarks>
public sealed class ConferenceRoomTypeOnPremTests : IDisposable
{
    private const string Typed = "boardroom";
    private static readonly Guid Checked = Guid.Parse("0f0f0f0f-1111-4222-8333-444444444444");
    private static readonly Guid Other = Guid.Parse("0f0f0f0f-5555-4666-8777-888888888888");
    private const string CheckedObject = "5a5a5a5a-0000-4000-8000-000000000001";
    private const string Another = "7a7a7a7a-0000-4000-8000-000000000002";
    private const string RoomDomain = "contoso.test";
    private static readonly string RoomController = ExchangeWriteHarness.DomainController(RoomDomain);
    private const string Tag = ConferenceRoomService.RoomTypeAttribute;
    private static readonly string SyncNote = $"The room type was written on-premises, read back from {ExchangeWriteHarness.DomainController("contoso.test")}, and will show in Exchange Online after the organization's next directory synchronization, where there is one.";
    private readonly ExchangeWriteHarness _h = new();

    public ConferenceRoomTypeOnPremTests()
    {
        _h.AddMailbox("room1@contoso.test", Checked, recipientTypeDetails: "RoomMailbox");
        _h.AddMailbox("execroom@contoso.test", Other, recipientTypeDetails: "RoomMailbox", aliases: Typed);
        _h.DirectoryObjects[CheckedObject] = new Hashtable
        {
            ["ObjectGUID"] = Guid.Parse(CheckedObject),
            ["DistinguishedName"] = "CN=Room 1,OU=Rooms,DC=contoso,DC=test",
        };
        // The room as on-premises Exchange holds it: a remote mailbox under its account's objectGUID, with no mail tip.
        _h.AddRemoteMailbox(CheckedObject);
        var groups = ConferenceRoomService.RequiredGroupConfigKeys.ToDictionary(k => k, k => k.ToLowerInvariant() + "@contoso.test");
        _h.ModuleConfig.SaveModuleConfig("ConferenceRooms", groups);
    }

    public void Dispose() => _h.Dispose();

    /// <summary>
    /// The room service with its credential, its directory runspace and its on-premises Exchange session replaced by the
    /// harness: no vault, no directory and no remoting session is reached.
    /// </summary>
    private sealed class Service : ConferenceRoomService
    {
        private readonly ExchangeWriteHarness _h;

        public Service(ExchangeWriteHarness h, string? onPremServerUri = ExchangeWriteHarness.OnPremServerUri)
            : base(h.Pool, null!, h.ModuleConfig, null!, h.Trace, h.ConfigWithOnPremExchange(onPremServerUri), NullLogger<ConferenceRoomService>.Instance)
        {
            _h = h;
            MailTipReadBackPause = Pauses.Add; // no test sleeps: the wait between two read-backs is recorded instead
        }

        public int CredentialRequests;
        public bool NoCredential;
        public int DirectoryRunspaces;

        /// <summary>How many on-premises Exchange sessions were opened.</summary>
        public int OnPremSessions;

        public List<TimeSpan> Pauses { get; } = [];

        protected override Task<(string username, string password, string domain)?> GetModuleCredentialsAsync(string purpose, CancellationToken cancellationToken)
        {
            CredentialRequests++;
            return Task.FromResult<(string username, string password, string domain)?>(NoCredential ? null : ("svc", "secret", "CONTOSO"));
        }

        protected override Runspace OpenDirectoryRunspace()
        {
            DirectoryRunspaces++;
            return _h.OpenDirectoryRunspace();
        }

        // The on-premises Exchange session is the harness's: no remoting session is opened.
        protected override void ConnectOnPrem(PowerShell ps, string username, string password, string domain, int maxRetries = 3, CancellationToken cancellationToken = default)
        {
            OnPremSessions++;
            _h.DefineOnPremSession(ps);
        }
    }

    private static ValidatedMailbox Synced(string? directoryObject = CheckedObject) => ExchangeWriteHarness.Validated(Checked, directoryObject, synced: true);

    private static ValidatedMailbox CloudOnly(string? directoryObject = null) => ExchangeWriteHarness.Validated(Checked, directoryObject, synced: false);

    private static Task<RoomOperationResult> Apply(Service service, ValidatedMailbox room, RoomType type = RoomType.Standard, string site = "none") =>
        service.SetRoomTypeAsync(Typed, room, type, "GMT Standard Time", site);

    private Hashtable RoomObject => (Hashtable)_h.DirectoryObjects[CheckedObject]!;

    private static string? Text(object? value) => (value is PSObject wrapped ? wrapped.BaseObject : value)?.ToString();

    private List<Hashtable> AllCalls => _h.Calls.Cast<Hashtable>().ToList();

    private int IndexOf(string command) => AllCalls.FindIndex(c => (string)c["__Command"]! == command);

    /// <summary>Each time the DC locator was asked, in order.</summary>
    private List<Hashtable> Locates => _h.CallsTo("Get-ADDomainController").ToList();

    private static Hashtable Replace(Hashtable setAdUser) => Assert.IsType<Hashtable>(ExchangeWriteHarness.Bound(setAdUser, "Replace"));

    // ---- rule 1: a synced room's tag is written on-premises, bound by objectGUID, and read back ----

    [Fact]
    public async Task ASyncedRoomsType_IsWrittenOnItsAdAccount_ByTheValidatedObject_AfterTheExchangeOnlineSteps_AndReadBack()
    {
        var service = new Service(_h);

        var result = await Apply(service, Synced());

        Assert.True(result.Success, result.Message);
        Assert.False(result.Partial);
        Assert.False(result.Undetermined);
        Assert.Equal($"Configured as Standard. {SyncNote}", result.Message);

        // The write: one Set-ADUser, on the objectGUID the binder bound, the tag alone, through the object's own domain.
        var write = Assert.Single(_h.CallsTo("Set-ADUser"));
        Assert.Equal(CheckedObject, ExchangeWriteHarness.Bound(write, "Identity"));
        var replaced = Replace(write);
        Assert.Equal([Tag], replaced.Keys.Cast<object>().Select(k => k.ToString()));
        Assert.Equal("RoomType:Standard", Text(replaced[Tag]));
        Assert.Equal(RoomController, ExchangeWriteHarness.Bound(write, "Server"));
        Assert.Equal("RoomType:Standard", Text(RoomObject[Tag]));

        // Never the typed string: every directory call names the validated object, and none searches.
        Assert.All(_h.CallsTo("Get-ADUser"), c =>
        {
            Assert.Equal(CheckedObject, ExchangeWriteHarness.Bound(c, "Identity"));
            Assert.Null(ExchangeWriteHarness.Bound(c, "Filter"));
        });

        // The read-back: the first Get-ADUser after the write, by the same object, the tag asked for, from the same server.
        var calls = AllCalls;
        var readBack = calls[calls.FindIndex(IndexOf("Set-ADUser") + 1, c => (string)c["__Command"]! == "Get-ADUser")];
        Assert.Equal([Tag], Assert.IsAssignableFrom<IEnumerable>(ExchangeWriteHarness.Bound(readBack, "Properties")).Cast<object?>().Select(Text));
        Assert.Equal(RoomController, ExchangeWriteHarness.Bound(readBack, "Server"));

        // The order: the object is proven before the first Exchange Online write, and the tag is written after the last.
        var firstExchangeWrite = IndexOf("Set-CalendarProcessing");
        Assert.True(calls.Take(firstExchangeWrite).Count(c => (string)c["__Command"]! == "Get-ADUser") >= 2, "the preflight reads the object, and reads it through the write's server");
        Assert.True(IndexOf("Set-ADUser") > calls.FindLastIndex(c => (string)c["__Command"]! == "Set-MailboxCalendarConfiguration"));

        // Exchange Online is not asked to write the tag or a mail tip, and a type with no mail tip, on a room that holds
        // none on-premises, writes none there either: the one on-premises Exchange session is the pre-check's read.
        Assert.Empty(_h.CallsTo("Set-Mailbox"));
        Assert.Empty(_h.CallsTo("Set-RemoteMailbox"));
        Assert.Equal(1, service.OnPremSessions);
        Assert.Null(result.OnPremMailTip);

        Assert.Equal(CheckedObject, result.WrittenDirectoryObject);
        Assert.Equal(new RoomTypeOnPremOutcome(RoomTypeOnPremState.Written, Sent: true, null, CheckedObject), result.OnPremRoomType);
        var step = Assert.Single(result.Steps, s => s.Stage == ConferenceRoomService.RoomTypeOnPremStage);
        Assert.True(step.Success);
        Assert.Equal(1, service.CredentialRequests);
        Assert.Equal(1, service.DirectoryRunspaces);
    }

    [Fact]
    public async Task ASyncedRoomAtASite_HasItsSiteTagWrittenOnPremises_AndNothingOfItsTagOrMailTipSentToExchangeOnline()
    {
        var result = await Apply(new Service(_h), Synced(), RoomType.Restricted, site: "ADGT");

        Assert.True(result.Success, result.Message);
        Assert.Equal("RoomType:ADGT-Restricted", Text(RoomObject[Tag]));
        Assert.Empty(_h.CallsTo("Set-Mailbox"));
        Assert.EndsWith(SyncNote, result.Message, StringComparison.Ordinal);
    }

    // ---- rule 1: success only when the read-back shows the value; unknown is Undetermined ----

    [Fact]
    public async Task AWriteTheReadBackDoesNotShow_IsAFailedOnPremisesSide_NotASuccess()
    {
        _h.SetAdUserChangesNothing = true;

        var result = await Apply(new Service(_h), Synced());

        Assert.False(result.Success);
        Assert.True(result.Partial);
        Assert.False(result.Undetermined);
        Assert.Null(result.WrittenDirectoryObject);
        Assert.Single(_h.CallsTo("Set-ADUser"));
        Assert.Equal(
            $"Configured as Standard in Exchange Online. The room type was NOT written on-premises: Set-ADUser on the AD object {CheckedObject} for {Typed} was not confirmed: "
            + $"read back from {RoomController}, {Tag} (Room type) is not set, not 'RoomType:Standard' as written. Re-run after fixing the cause.",
            result.Message);
        Assert.Equal(RoomTypeOnPremState.Failed, result.OnPremRoomType!.State);
        Assert.True(result.OnPremRoomType.Sent);
        Assert.Equal(CheckedObject, result.OnPremRoomType.DirectoryObject);
        Assert.False(Assert.Single(result.Steps, s => s.Stage == ConferenceRoomService.RoomTypeOnPremStage).Success);
    }

    [Fact]
    public async Task AWriteWhoseReadBackCannotBeMade_IsUndetermined_NeverASuccess()
    {
        _h.AttributeReadBackFailure = "The server is not operational.";

        var result = await Apply(new Service(_h), Synced());

        Assert.False(result.Success);
        Assert.True(result.Partial);
        Assert.True(result.Undetermined);
        Assert.Null(result.WrittenDirectoryObject);
        Assert.Equal(RoomTypeOnPremState.Unknown, result.OnPremRoomType!.State);
        Assert.True(result.OnPremRoomType.Sent);
        Assert.StartsWith("Configured as Standard in Exchange Online. Whether the room type was written on-premises is not known: ", result.Message, StringComparison.Ordinal);
        Assert.Contains("could not be confirmed", result.Message, StringComparison.Ordinal);
        Assert.Contains("The server is not operational.", result.Message, StringComparison.Ordinal);
        Assert.EndsWith($"Check the room's {Tag} on-premises before re-running.", result.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AWriteThatReportsAnError_AndReadsBackInPlace_IsDone_ButNoObjectIsRecordedWritten()
    {
        _h.SetAdUserFailsAfterApplying = "The operation was aborted because the client side timeout limit was exceeded.";

        var result = await Apply(new Service(_h), Synced());

        Assert.True(result.Success, result.Message);
        Assert.Null(result.WrittenDirectoryObject);
        Assert.Equal(RoomTypeOnPremState.ConfirmedInPlace, result.OnPremRoomType!.State);
        Assert.StartsWith("The room type confirmed in place after Set-ADUser reported an error (", result.DirectoryAttributesConfirmed, StringComparison.Ordinal);
        Assert.Contains("holds it as written", result.DirectoryAttributesConfirmed, StringComparison.Ordinal);
        Assert.Equal($"Configured as Standard. The room type read back from {RoomController} as set on-premises after Set-ADUser reported an error, and will show in Exchange Online after the organization's next directory synchronization, where there is one.", result.Message);
    }

    [Fact]
    public async Task AWriteActiveDirectoryRefuses_IsAFailedOnPremisesSide_NamingTheSideAndTheReason()
    {
        _h.Failures["Set-ADUser"] = "Insufficient access rights to perform the operation";

        var result = await Apply(new Service(_h), Synced());

        Assert.False(result.Success);
        Assert.True(result.Partial);
        Assert.False(result.Undetermined);
        Assert.False(RoomObject.ContainsKey(Tag));
        Assert.StartsWith("Configured as Standard in Exchange Online. The room type was NOT written on-premises: Failed to write the room type on the AD object: Insufficient access rights to perform the operation.", result.Message, StringComparison.Ordinal);
        Assert.Equal(RoomTypeOnPremState.Failed, result.OnPremRoomType!.State);
    }

    // ---- rule 2: the sync state is read, not assumed; a room that is not synced is written as before ----

    [Fact]
    public async Task ARoomWhoseSyncStateWasNotRead_IsRefused_WithNothingWritten_AndNothingAskedOnPremises()
    {
        var service = new Service(_h);

        var result = await Apply(service, ExchangeWriteHarness.Validated(Checked, CheckedObject, synced: null));

        Assert.False(result.Success);
        Assert.False(result.Partial);
        Assert.Equal($"Whether '{Typed}' is synchronized from on-premises could not be read, so it is not known where its room type must be written. Nothing was written.", result.Message);
        Assert.Equal(ConferenceRoomService.SyncStateRefusalStep, result.RefusedBeforeWrite);
        Assert.Null(result.OnPremRoomType);
        Assert.Empty(_h.Writes);
        Assert.Equal(0, service.CredentialRequests);
        Assert.Equal(0, service.DirectoryRunspaces);
    }

    [Theory]
    [InlineData(null)]
    [InlineData(CheckedObject)]
    public async Task ARoomThatIsNotSynced_IsWrittenInExchangeOnlineAsBefore_AndOpensNothingOnPremises(string? directoryObject)
    {
        var service = new Service(_h);

        var result = await Apply(service, CloudOnly(directoryObject), RoomType.Video);

        Assert.True(result.Success, result.Message);
        Assert.Equal("Configured as Video.", result.Message);
        var setMailbox = Assert.Single(_h.CallsTo("Set-Mailbox"));
        Assert.Equal(Checked.ToString("D"), ExchangeWriteHarness.Bound(setMailbox, "Identity"));
        Assert.Equal("RoomType:Video", ExchangeWriteHarness.Bound(setMailbox, "CustomAttribute9"));
        Assert.NotNull(ExchangeWriteHarness.Bound(setMailbox, "MailTip"));
        Assert.True(Assert.Single(result.Steps, s => s.Stage == "Set-Mailbox (CustomAttribute9/MailTip)").Success);

        Assert.Equal(0, service.CredentialRequests);
        Assert.Equal(0, service.DirectoryRunspaces);
        Assert.Equal(0, _h.DirectoryRunspacesOpened);
        Assert.Empty(_h.CallsTo("Get-ADUser"));
        Assert.Empty(_h.CallsTo("Set-ADUser"));
        Assert.Null(result.OnPremRoomType);
        Assert.Null(result.WrittenDirectoryObject);
        Assert.Null(result.RefusedBeforeWrite);

        // No step stands for an on-premises write that is not made, and nothing says on-premises Exchange is gone.
        Assert.DoesNotContain(result.Steps, s => s.Stage.Contains("Remote", StringComparison.OrdinalIgnoreCase) || s.Stage.Contains("on-prem", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(result.Steps.Select(s => s.Error).Append(result.Message), t => t is not null && t.Contains("decommission", StringComparison.OrdinalIgnoreCase));
    }

    // ---- a write Exchange Online refuses is a failed step, never a step counted as done ----

    [Theory]
    [InlineData(RoomType.Video, ConferenceRoomService.TagAndMailTipStage, "The room type tag (CustomAttribute9) and the mail tip were not set: ")]
    [InlineData(RoomType.Standard, ConferenceRoomService.TagStage, "The room type tag (CustomAttribute9) was not set: ")]
    public async Task ATagWriteExchangeOnlineRefuses_OnARoomThatIsNotSynced_IsAFailedStep_NamingWhatWasNotSet(RoomType type, string stage, string notSet)
    {
        _h.Refusals["Set-Mailbox"] = "The mailbox is locked for changes.";

        var result = await Apply(new Service(_h), CloudOnly(), type);

        Assert.False(result.Success);
        Assert.Single(_h.CallsTo("Set-Mailbox"));
        var step = Assert.Single(result.Steps, s => s.Stage == stage);
        Assert.False(step.Success);
        Assert.Equal(notSet + "The mailbox is locked for changes.", step.Error);
        Assert.StartsWith($"Partially configured as {type}. 1 step(s) failed: {stage}.", result.Message, StringComparison.Ordinal);
    }

    // A write PowerShell flagged as failed, with no error record: the flag carries no answer from Exchange Online and no
    // failed transport either, so nothing says what became of the write. It is a failed step and an outcome that is not
    // known - never a step counted as done, and never a refusal - and the apply stops there.

    [Fact]
    public async Task ATagAndMailTipWriteExchangeOnlineFlagsWithoutAnError_IsAFailedStep_WhoseOutcomeIsNotKnown()
    {
        _h.Flagged["Set-Mailbox"] = true;

        var result = await Apply(new Service(_h), CloudOnly(), RoomType.Video);

        Assert.False(result.Success);
        Assert.True(result.Undetermined);
        var step = Assert.Single(result.Steps, s => s.Stage == ConferenceRoomService.TagAndMailTipStage);
        Assert.False(step.Success);
        Assert.Equal("Whether the room type tag (CustomAttribute9) and the mail tip were set is not known: " + ShowsNoOutcome(ExchangeServiceBase.ErrorNotSurfaced), step.Error);
        Assert.True(step.NotConfirmed);
        Assert.Contains(" Written before that: the booking policy. Outcome not known: the room type tag and the mail tip. Not attempted: the calendar permissions, the time zone, the working hours.",
            result.Message, StringComparison.Ordinal);
        Assert.Equal("Set-Mailbox", _h.Writes[^1]);
    }

    [Fact]
    public async Task ARemovalOfAnExistingPermissionExchangeOnlineFlagsWithoutAnError_IsAFailedStep_WhoseOutcomeIsNotKnown()
    {
        _h.Flagged["Remove-MailboxFolderPermission"] = true;

        var result = await Apply(new Service(_h), CloudOnly(), RoomType.CEO);

        Assert.False(result.Success);
        Assert.True(result.Undetermined);
        var step = Assert.Single(result.Steps, s => s.Stage == "Remove existing permissions");
        Assert.False(step.Success);
        Assert.Equal($"previous.editor@contoso.test: {ExchangeServiceBase.ErrorNotSurfaced}", step.Error);
        Assert.Contains(" Outcome not known: the removal of the existing calendar permission of previous.editor@contoso.test.", result.Message, StringComparison.Ordinal);
        Assert.Equal("Remove-MailboxFolderPermission", _h.Writes[^1]);
    }

    // ---- an apply that stops after Exchange Online took earlier writes is partial, and says what was and was not written ----

    [Fact]
    public async Task AnApplyThatStopsAtTheTimeZone_OnARoomThatIsNotSynced_IsPartial_NamingWhatWasWrittenAndWhatWasNot()
    {
        _h.Failures["Set-MailboxRegionalConfiguration"] = ExchangeWriteHarness.Refused("The regional settings could not be saved.");

        var result = await Apply(new Service(_h), CloudOnly(), RoomType.Video);

        Assert.False(result.Success);
        Assert.True(result.Partial);
        Assert.False(result.Undetermined);
        Assert.Equal(
            "Partial: the Exchange Online changes stopped at the time zone: The regional settings could not be saved. "
            + "Written before that: the booking policy, the room type tag and the mail tip, the calendar permissions. "
            + "Not written: the time zone. Not attempted: the working hours. Re-run after fixing the cause.",
            result.Message);
        var stopped = Assert.Single(result.Steps, s => !s.Success);
        Assert.Equal("Stopped at the time zone", stopped.Stage);
        // The step it stopped at names what it left unsent.
        Assert.Equal("The regional settings could not be saved. Not attempted: the working hours.", stopped.Error);
        Assert.Null(result.OnPremRoomType);
    }

    [Fact]
    public async Task AnApplyThatStopsAtTheWorkingHours_OnASyncedRoom_IsPartial_AndTheOnPremisesSideIsNotStarted()
    {
        _h.Failures["Set-MailboxCalendarConfiguration"] = ExchangeWriteHarness.Refused("The calendar settings are locked.");

        var result = await Apply(new Service(_h), Synced());

        Assert.False(result.Success);
        Assert.True(result.Partial);
        Assert.Equal(
            "Partial: the Exchange Online changes stopped at the working hours: The calendar settings are locked. "
            + "Written before that: the booking policy, the calendar permissions, the time zone. "
            + "Not written: the working hours. The room type was not written on-premises, because the Exchange Online changes did not complete. "
            + "Re-run after fixing the cause.",
            result.Message);
        Assert.Empty(_h.CallsTo("Set-ADUser"));
        Assert.Equal(new RoomTypeOnPremOutcome(RoomTypeOnPremState.NotAttempted, Sent: false, "the Exchange Online changes did not complete", null), result.OnPremRoomType);
    }

    [Fact]
    public async Task AnApplyThatStopsAtTheBookingPolicy_AfterRemovingExistingPermissions_IsPartial_AndSaysTheyWereRemoved()
    {
        _h.Failures["Set-CalendarProcessing"] = ExchangeWriteHarness.Refused("The calendar settings could not be saved.");

        var result = await Apply(new Service(_h), CloudOnly(), RoomType.CEO);

        Assert.False(result.Success);
        Assert.True(result.Partial);
        Assert.Single(_h.CallsTo("Remove-MailboxFolderPermission"));
        Assert.Equal(
            "Partial: the Exchange Online changes stopped at the booking policy: The calendar settings could not be saved. "
            + "Written before that: the removal of the existing calendar permissions. "
            + "Not written: the booking policy. Not attempted: the room type tag, the calendar permissions, the time zone, the working hours. Re-run after fixing the cause.",
            result.Message);
    }

    // ---- a removal, and the calendar permissions, that went part-way are counted in what was written and what was not ----

    [Fact]
    public async Task ARemovalThatTookSomeExistingPermissionsAndNotOthers_IsListedAsSuch_OnBothSidesOfTheLedger()
    {
        // Two existing permissions to remove: Exchange Online takes one removal and refuses the other. The apply goes on,
        // and stops at the time zone, so the result lists what was written and what was not.
        _h.FolderPermissionUsers.Add("second.editor@contoso.test");
        _h.FolderPermissionRefusals["Remove-MailboxFolderPermission|second.editor@contoso.test"] = "The permission could not be removed.";
        _h.Failures["Set-MailboxRegionalConfiguration"] = ExchangeWriteHarness.Refused("The regional settings could not be saved.");

        var result = await Apply(new Service(_h), CloudOnly(), RoomType.CEO);

        Assert.False(result.Success);
        Assert.True(result.Partial);
        Assert.False(result.Undetermined);
        Assert.Equal(2, _h.CallsTo("Remove-MailboxFolderPermission").Count);
        Assert.Equal(
            "Partial: the Exchange Online changes stopped at the time zone: The regional settings could not be saved. "
            + "Written before that: the removal of 1 existing calendar permission(s), the booking policy, the room type tag, the calendar permissions. "
            + "Not written: the removal of the other existing calendar permissions, the time zone. Not attempted: the working hours. Re-run after fixing the cause.",
            result.Message);
        var removal = Assert.Single(result.Steps, s => s.Stage == "Remove existing permissions");
        Assert.False(removal.Success);
        Assert.Equal("second.editor@contoso.test: The permission could not be removed.", removal.Error);
    }

    // ---- what Exchange Online answers is already in place is listed apart: not written by this apply, not left unwritten ----

    private const string AlreadyInPlace = "Exchange answered that it is already in place:";

    /// <summary>Takes a user's entry off the room's calendar folder behind the apply's back, as an earlier try of the same request would.</summary>
    private void TheFolderLoses(string user)
    {
        static object? Unwrapped(object? value) => value is PSObject wrapped ? wrapped.BaseObject : value;
        var folder = (IDictionary)Unwrapped(_h.FolderPermissionFolders.Values.Cast<object>().Single())!;
        ((IList)Unwrapped(folder["Users"])!).Remove(user);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ARemovalAnsweredNoEntry_OfAnEntryTheFolderNoLongerHolds_IsListedAsAlreadyInPlace_NotAsNotWritten(bool theApplyStopsLater)
    {
        // The entry goes between the folder's listing and its removal - as when the Exchange Online module's own first
        // try of the request removed it - so Exchange Online answers the removal that the user holds no entry, in the
        // shape recorded from production. Listed again, the folder no longer holds the entry.
        _h.AtCall = command =>
        {
            if (command == "Remove-MailboxFolderPermission")
                TheFolderLoses(PreviousEditor);
        };
        if (theApplyStopsLater)
            _h.Failures["Set-MailboxRegionalConfiguration"] = ExchangeWriteHarness.Refused("The regional settings could not be saved.");
        var gone = $"{AlreadyInPlace} no calendar permission of {PreviousEditor} ({NoEntryFor(PreviousEditor).TrimEnd('.')}).";

        var result = await Apply(new Service(_h), CloudOnly(), RoomType.CEO);

        // The removal is no failed step and stops nothing: the entry is not there, which is what was asked for.
        var removal = Assert.Single(result.Steps, s => s.Stage == "Remove existing permissions");
        Assert.True(removal.Success);
        Assert.Equal(gone, removal.Error);
        Assert.Single(_h.CallsTo("Remove-MailboxFolderPermission"));
        // The folder was listed for the removals, and again after Exchange Online's answer.
        Assert.Equal(2, _h.CallsTo("Get-MailboxFolderPermission").Count(c => ExchangeWriteHarness.Bound(c, "User") is null));
        Assert.False(result.Undetermined);
        if (!theApplyStopsLater)
        {
            Assert.True(result.Success, result.Message);
            Assert.Equal($"Configured as CEO. {gone}", result.Message);
            return;
        }

        // Apart from what was written before the stop, and from what was not written.
        Assert.Equal(
            "Partial: the Exchange Online changes stopped at the time zone: The regional settings could not be saved. "
            + $"Written before that: the booking policy, the room type tag, the calendar permissions. {gone} "
            + "Not written: the time zone. Not attempted: the working hours. Re-run after fixing the cause.",
            result.Message);
    }

    [Fact]
    public async Task ARemovalAnsweredNoEntry_OfAnEntryTheFolderStillHolds_IsARemovalThatFailed_AndNeverAlreadyInPlace()
    {
        // Exchange Online answers that a user holds no entry, and the folder, listed again, still holds the one that
        // was to be removed: the answer was about someone else. An earlier holder keeps the entry, so the removal failed.
        const string Answered = "There is no existing permission entry found for user: Previous Editor.";
        _h.FolderPermissionRefusals[$"Remove-MailboxFolderPermission|{PreviousEditor}"] = ExchangeWriteHarness.RecordedRefusal(Answered);

        var result = await Apply(new Service(_h), CloudOnly(), RoomType.CEO);

        Assert.False(result.Success);
        Assert.True(result.Partial);
        Assert.False(result.Undetermined);
        var removal = Assert.Single(result.Steps, s => s.Stage == "Remove existing permissions");
        Assert.False(removal.Success);
        Assert.Equal($"{PreviousEditor}: ||{Answered} Listed again, the folder still holds the entry.", removal.Error);
        Assert.DoesNotContain(AlreadyInPlace, result.Message, StringComparison.Ordinal);
        Assert.StartsWith("Partially configured as CEO. 1 step(s) failed: Remove existing permissions. ", result.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ARemovalAnsweredNoEntry_OnAFolderThatCannotBeListedAgain_IsNotKnown_NotOneKnownToBeGone()
    {
        // Exchange Online answers that the user holds no entry, and the folder cannot be listed again: whether the entry
        // is gone is not known, so it is not told as gone, nor as a removal that failed - its own outcome, which stops
        // the apply as a removal not answered does.
        const string Answered = "There is no existing permission entry found for user: Previous Editor.";
        _h.FolderPermissionRefusals[$"Remove-MailboxFolderPermission|{PreviousEditor}"] = ExchangeWriteHarness.RecordedRefusal(Answered);
        _h.AtCall = command =>
        {
            if (command == "Remove-MailboxFolderPermission")
                _h.Failures["Get-MailboxFolderPermission"] = ExchangeWriteHarness.ServiceError("The folder could not be opened.");
        };

        var result = await Apply(new Service(_h), CloudOnly(), RoomType.CEO);

        Assert.False(result.Success);
        Assert.False(result.Partial);
        Assert.True(result.Undetermined);
        var removal = Assert.Single(result.Steps, s => s.Stage == "Remove existing permissions");
        Assert.False(removal.Success);
        Assert.Equal($"{PreviousEditor}: ||{Answered} The folder could not be listed again, so whether the entry is gone is not known.", removal.Error);
        Assert.Contains($"Outcome not known: the removal of the existing calendar permission of {PreviousEditor}.", result.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(AlreadyInPlace, result.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AnAddExchangeOnlineRefuses_ThatTheReadShowsInPlace_IsListedAsAlreadyInPlace_NotAsWrittenOrNotWritten(bool theApplyStopsLater)
    {
        // The Set finds no entry; the entry is made - as by the Exchange Online module's own first try of the Add - and
        // Exchange Online refuses the Add because the entry is there. Read back, the rights asked for are in place.
        const string Answered = $"An existing permission entry was found for user: {Coordinators}.";
        TheStandardGroupsHoldEntries(without: Coordinators);
        _h.FailsAfterApplying["Add-MailboxFolderPermission"] = ExchangeWriteHarness.Refused(Answered, ErrorCategory.ResourceExists);
        if (theApplyStopsLater)
            _h.Failures["Set-MailboxCalendarConfiguration"] = ExchangeWriteHarness.Refused("The calendar settings are locked.");
        var inPlace = $"{AlreadyInPlace} the calendar permission of {Coordinators} ({Answered.TrimEnd('.')}).";

        var result = await Apply(new Service(_h), CloudOnly());

        // Its step is done, and says by what: Exchange Online's answer and the read, not this apply's write.
        var step = PermissionSteps(result)[^1];
        Assert.True(step.Success);
        Assert.Equal(
            $"Add-MailboxFolderPermission was refused: {Answered} Read back, the permission is in place: it is not counted as written by this apply."
            + $" It followed Set-MailboxFolderPermission, which answered: {NoEntryFor(Coordinators)}",
            step.Error);
        Assert.Equal("Editor", Folder[Coordinators]);
        if (!theApplyStopsLater)
        {
            Assert.True(result.Success, result.Message);
            Assert.Equal($"Configured as Standard. {inPlace}", result.Message);
            return;
        }

        Assert.Equal(
            "Partial: the Exchange Online changes stopped at the working hours: The calendar settings are locked. "
            + $"Written before that: the booking policy, the room type tag, 5 of the 6 calendar permissions, the time zone. {inPlace} "
            + "Not written: the working hours. Re-run after fixing the cause.",
            result.Message);
    }

    /// <summary>Exchange Online's answer to an Add for a user who holds an entry, as the module reads it in the shape recorded from production.</summary>
    private static string ExistsFor(string user) => $"||An existing permission entry was found for user: {user}.";

    [Fact]
    public async Task AnAddAnsweredThatTheEntryExists_InTheRecordedShape_ThatReadsBackAtTheLevelAsked_IsAlreadyInPlace_NotWritten()
    {
        // Another administrator gives the group Editor between the Set and the Add; the stand-in refuses the Add as
        // Exchange Online does, in the shape production gives, which names no refusal, and changes nothing.
        TheStandardGroupsHoldEntries(without: Coordinators);
        AnotherAdministratorGivesAnEntryBeforeTheAdd(Coordinators, "Editor");

        var result = await Apply(new Service(_h), CloudOnly());

        Assert.True(result.Success, result.Message);
        Assert.False(result.Undetermined);
        Assert.Equal($"Configured as Standard. {AlreadyInPlace} the calendar permission of {Coordinators} ({ExistsFor(Coordinators).TrimEnd('.')}).", result.Message);
        var step = PermissionSteps(result)[^1];
        Assert.True(step.Success);
        Assert.Equal(
            $"Add-MailboxFolderPermission was refused: {ExistsFor(Coordinators)} Read back, the permission is in place: it is not counted as written by this apply."
            + $" It followed Set-MailboxFolderPermission, which answered: {NoEntryFor(Coordinators)}",
            step.Error);
        // The folder holds the other administrator's entry, which the refused Add left as it was.
        Assert.Equal("Editor", Folder[Coordinators]);
        Assert.Single(_h.CallsTo("Add-MailboxFolderPermission"));
    }

    [Fact]
    public async Task AnAddThatAppliesThenIsAnsweredThatTheEntryExists_AsOnARetry_ReadsBackInPlace_AndIsNotCountedAsWritten()
    {
        // The Exchange Online module's own retry: its first try of the Add made the entry, and the try whose answer
        // comes back is refused because the entry is there. The read cannot tell whose write it was, so the permission
        // is in place and not counted as written by this apply.
        TheStandardGroupsHoldEntries(without: Coordinators);
        _h.FailsAfterApplying["Add-MailboxFolderPermission"] = ExchangeWriteHarness.RecordedRefusal($"An existing permission entry was found for user: {Coordinators}.");

        var result = await Apply(new Service(_h), CloudOnly());

        Assert.True(result.Success, result.Message);
        Assert.False(result.Undetermined);
        Assert.Equal($"Configured as Standard. {AlreadyInPlace} the calendar permission of {Coordinators} ({ExistsFor(Coordinators).TrimEnd('.')}).", result.Message);
        var step = PermissionSteps(result)[^1];
        Assert.True(step.Success);
        Assert.Equal(
            $"Add-MailboxFolderPermission was refused: {ExistsFor(Coordinators)} Read back, the permission is in place: it is not counted as written by this apply."
            + $" It followed Set-MailboxFolderPermission, which answered: {NoEntryFor(Coordinators)}",
            step.Error);
        Assert.Equal("Editor", Folder[Coordinators]);
    }

    /// <summary>
    /// Another administrator gives <paramref name="user"/> an entry at <paramref name="rights"/> on the room's calendar
    /// when the apply sends its Add - after the Set answered that the user holds none - so the stand-in Add meets an
    /// entry and refuses as Exchange Online does, changing nothing.
    /// </summary>
    private void AnotherAdministratorGivesAnEntryBeforeTheAdd(string user, string rights)
    {
        static object? Unwrapped(object? value) => value is PSObject wrapped ? wrapped.BaseObject : value;
        _h.AtCall = command =>
        {
            if (command != "Add-MailboxFolderPermission")
                return;
            var folder = (IDictionary)Unwrapped(_h.FolderPermissionFolders.Values.Cast<object>().Single())!;
            ((IList)Unwrapped(folder["Users"])!).Add(user);
            ((IDictionary)Unwrapped(folder["Rights"])!)[user] = rights;
        };
    }

    [Fact]
    public async Task AnAddAnsweredThatTheEntryExists_ThatReadsBackAtAnotherLevel_IsNotWritten_AndNotASuccess()
    {
        // Another administrator gives the group Reviewer between the Set and the Add; the Add is refused and changes nothing.
        TheStandardGroupsHoldEntries(without: Coordinators);
        AnotherAdministratorGivesAnEntryBeforeTheAdd(Coordinators, "Reviewer");

        var result = await Apply(new Service(_h), CloudOnly());

        Assert.False(result.Success);
        Assert.True(result.Partial);
        Assert.False(result.Undetermined);
        Assert.Equal(
            $"Partially configured as Standard. 1 step(s) failed: Permission: {Coordinators} -> Editor. "
            + "Written in Exchange Online: the booking policy, the room type tag, 5 of the 6 calendar permissions, the time zone, the working hours.",
            result.Message);
        var step = PermissionSteps(result)[^1];
        Assert.False(step.Success);
        Assert.Equal(
            $"Add-MailboxFolderPermission answered that the user already holds an entry: {ExistsFor(Coordinators)} "
            + "Read back afterwards, the user holds Reviewer on the folder, not Editor. "
            + "This permission was not written by this apply, and Editor, the level asked for, is not in place."
            + $" It followed Set-MailboxFolderPermission, which answered: {NoEntryFor(Coordinators)}",
            step.Error);
        // The other administrator's entry is what the folder holds: the refused Add wrote nothing over it.
        Assert.Equal("Reviewer", Folder[Coordinators]);
        Assert.Single(_h.CallsTo("Add-MailboxFolderPermission"));
    }

    [Fact]
    public async Task AnAddAnsweredThatTheEntryExists_WhoseReadBackFails_IsNotConfirmed_AndTheApplyStopsThere()
    {
        TheStandardGroupsHoldEntries(without: Coordinators);
        AnotherAdministratorGivesAnEntryBeforeTheAdd(Coordinators, "Editor");
        _h.FolderPermissionRefusals[$"Get-MailboxFolderPermission|{Coordinators}"] = new HttpRequestException("The read was not answered.");

        var result = await Apply(new Service(_h), CloudOnly());

        Assert.False(result.Success);
        Assert.True(result.Undetermined);
        Assert.Contains($" Outcome not known: the calendar permission of {Coordinators}. Not attempted: the time zone, the working hours.", result.Message, StringComparison.Ordinal);
        Assert.Empty(_h.CallsTo("Set-MailboxRegionalConfiguration"));
        var step = PermissionSteps(result)[^1];
        Assert.False(step.Success);
        Assert.Equal(
            "Whether the permission is in place is not confirmed. "
            + $"Add-MailboxFolderPermission answered that the user already holds an entry: {ExistsFor(Coordinators)} Reading the permission back failed too: The read was not answered."
            + $" It followed Set-MailboxFolderPermission, which answered: {NoEntryFor(Coordinators)}",
            step.Error);
        Assert.Equal("Editor", Folder[Coordinators]);
    }

    [Fact]
    public async Task AnAddThatGrants_AfterTheSetAnsweredNoEntry_IsWritten_AndIsNotReadBack()
    {
        TheStandardGroupsHoldEntries(without: Coordinators);

        var result = await Apply(new Service(_h), CloudOnly());

        Assert.True(result.Success, result.Message);
        Assert.Equal("Configured as Standard.", result.Message);
        var step = PermissionSteps(result)[^1];
        Assert.True(step.Success);
        Assert.Equal(GrantedByAdd, step.Error);
        Assert.Equal("Editor", Folder[Coordinators]);
        Assert.DoesNotContain(_h.CallsTo("Get-MailboxFolderPermission"), c => ExchangeWriteHarness.Bound(c, "User") is not null);
    }

    [Fact]
    public async Task CalendarPermissionsOfWhichSomeWereSetAndSomeNot_AreCounted_OnBothSidesOfTheLedger()
    {
        // Each permission is decided by its Set: Exchange Online refuses one of the six. The apply goes on, and stops at
        // the working hours.
        _h.FolderPermissionRefusals["Set-MailboxFolderPermission|Default"] = "The permission could not be set.";
        _h.Failures["Set-MailboxCalendarConfiguration"] = ExchangeWriteHarness.Refused("The calendar settings are locked.");

        var result = await Apply(new Service(_h), CloudOnly());

        Assert.False(result.Success);
        Assert.True(result.Partial);
        Assert.Equal(
            "Partial: the Exchange Online changes stopped at the working hours: The calendar settings are locked. "
            + "Written before that: the booking policy, the room type tag, 5 of the 6 calendar permissions, the time zone. "
            + "Not written: the other 1 calendar permission(s), the working hours. Re-run after fixing the cause.",
            result.Message);
        var refused = Assert.Single(PermissionSteps(result), s => !s.Success);
        Assert.Equal("Permission: Default -> LimitedDetails", refused.Stage);
        Assert.Equal("Set-MailboxFolderPermission was refused: The permission could not be set.", refused.Error);
    }

    [Fact]
    public async Task CalendarPermissionsOfWhichSomeWereSetAndSomeNot_MakeTheApplyPartial_AndTheCountIsInWhatWasWritten()
    {
        _h.FolderPermissionRefusals["Set-MailboxFolderPermission|Default"] = "The permission could not be set.";

        var result = await Apply(new Service(_h), CloudOnly());

        Assert.False(result.Success);
        Assert.True(result.Partial);
        Assert.Equal(
            "Partially configured as Standard. 1 step(s) failed: Permission: Default -> LimitedDetails. "
            + "Written in Exchange Online: the booking policy, the room type tag, 5 of the 6 calendar permissions, the time zone, the working hours.",
            result.Message);
    }

    [Fact]
    public async Task ASetRefusedForOnePermission_InTheShapeRecordedFromProduction_IsReadBack_AndTheApplyStopsThereAsNotKnown()
    {
        // The same refusal as production has been seen to give one: nothing in it but its words says Exchange Online
        // refused. The read-back decides, and does not show the rights asked for: the permission is not known, never
        // told as not set, and nothing is sent after it.
        _h.FolderPermissionRefusals["Set-MailboxFolderPermission|Default"] = ExchangeWriteHarness.RecordedRefusal("The permission could not be set.");

        var result = await Apply(new Service(_h), CloudOnly());

        Assert.False(result.Success);
        Assert.True(result.Partial);
        Assert.True(result.Undetermined);
        Assert.Equal(
            "Partial: the Exchange Online changes stopped at the calendar permissions: " + ShowsNoOutcome("||The permission could not be set.") + " "
            + "Written before that: the booking policy, the room type tag, 1 of the 6 calendar permissions. "
            + "Outcome not known: the calendar permission of Default. Not attempted: the other 4 calendar permission(s), the time zone, the working hours. "
            + "Check the room in Exchange Online before re-running.",
            result.Message);
        var step = Assert.Single(PermissionSteps(result), s => !s.Success);
        Assert.Equal("Permission: Default -> LimitedDetails", step.Stage);
        Assert.Equal(
            "Whether the permission was set is not known: " + ShowsNoOutcome("||The permission could not be set.")
            + " Read back afterwards, the user holds None on the folder, not LimitedDetails.",
            step.Error);
        Assert.Empty(_h.CallsTo("Add-MailboxFolderPermission"));
        Assert.Empty(_h.CallsTo("Set-MailboxRegionalConfiguration"));
    }

    [Fact]
    public async Task AnApplyThatStopsBeforeExchangeOnlineTookAnything_IsAFailure_NotPartial()
    {
        _h.Failures["Set-CalendarProcessing"] = ExchangeWriteHarness.Refused("The calendar settings could not be saved.");

        var result = await Apply(new Service(_h), CloudOnly());

        Assert.False(result.Success);
        Assert.False(result.Partial);
        // Nothing was written, so it is a failure; and the result, the banner, the job row and the audit error say what was
        // not written and what was never sent, as the mail's rows do.
        Assert.Equal("The Exchange Online changes stopped at the booking policy: The calendar settings could not be saved."
            + " Not written: the booking policy. Not attempted: the room type tag, the calendar permissions, the time zone, the working hours."
            + " Re-run after fixing the cause.", result.Message);
        var stop = Assert.Single(result.Steps, s => !s.Success);
        Assert.Equal("Stopped at the booking policy", stop.Stage);
        Assert.False(stop.NotConfirmed);
        Assert.False(result.KnownWritten);
        Assert.Equal(["the booking policy"], result.Tally!.FailedOrRefused);
    }

    // ---- an Exchange Online write that was sent and not answered is told as outcome unknown, never as not written ----

    /// <summary>What a request that failed once the command was sent says.</summary>
    private const string SessionBroke = "The session was closed before the command completed.";

    /// <summary>How a step says a write's outcome is not known because no answer to it came back: the cause, then the failure's words.</summary>
    private const string NotReceived = "Exchange's answer to the command was not received (The session was closed before the command completed).";

    /// <summary>How a step says a write's outcome is not known because an error came back that does not show it: the cause, then the error's words.</summary>
    private static string ShowsNoOutcome(string said) =>
        $"the command failed with an error that does not show whether it took effect ({said.TrimEnd('.')}).";

    /// <summary>
    /// A failure that carries no answer from Exchange Online: the request itself failed in transit, once the command was
    /// sent. It is told from a refusal by what it is, not by its words.
    /// </summary>
    private static Exception AnswerLost() => new HttpRequestException(SessionBroke);

    private const string CheckTheRoom = " Check the room in Exchange Online before re-running.";

    private const string TheRest = "the calendar permissions, the time zone, the working hours";

    [Theory]
    [InlineData("Remove-MailboxFolderPermission", RoomType.CEO, false,
        "The Exchange Online changes stopped at the removal of the existing calendar permissions: " + NotReceived
        + " Outcome not known: the removal of the existing calendar permission of previous.editor@contoso.test."
        + " Not attempted: the booking policy, the room type tag, " + TheRest + ".")]
    [InlineData("Set-CalendarProcessing", RoomType.Standard, false,
        "The Exchange Online changes stopped at the booking policy: " + NotReceived
        + " Outcome not known: the booking policy. Not attempted: the room type tag, " + TheRest + ".")]
    [InlineData("Set-Mailbox", RoomType.Video, true,
        "Partial: the Exchange Online changes stopped at the room type tag and the mail tip: " + NotReceived
        + " Written before that: the booking policy. Outcome not known: the room type tag and the mail tip. Not attempted: " + TheRest + ".")]
    [InlineData("Set-MailboxFolderPermission", RoomType.Standard, true,
        "Partial: the Exchange Online changes stopped at the calendar permissions: " + NotReceived
        + " Written before that: the booking policy, the room type tag."
        + " Outcome not known: the calendar permission of Anonymous. Not attempted: the other 5 calendar permission(s), the time zone, the working hours.")]
    [InlineData("Set-MailboxRegionalConfiguration", RoomType.Video, true,
        "Partial: the Exchange Online changes stopped at the time zone: " + NotReceived
        + " Written before that: the booking policy, the room type tag and the mail tip, the calendar permissions."
        + " Outcome not known: the time zone. Not attempted: the working hours.")]
    [InlineData("Set-MailboxCalendarConfiguration", RoomType.Video, true,
        "Partial: the Exchange Online changes stopped at the working hours: " + NotReceived
        + " Written before that: the booking policy, the room type tag and the mail tip, the calendar permissions, the time zone."
        + " Outcome not known: the working hours.")]
    public async Task AnExchangeOnlineWriteSentAndNotAnswered_IsListedAsOutcomeNotKnown_TheApplyUndetermined_AndNothingIsSentAfterIt(
        string unanswered, RoomType type, bool somethingWritten, string said)
    {
        _h.Failures[unanswered] = AnswerLost();

        var result = await Apply(new Service(_h), CloudOnly(), type);

        Assert.False(result.Success);
        Assert.True(result.Undetermined);
        Assert.Equal(somethingWritten, result.Partial);
        Assert.Equal(said + CheckTheRoom, result.Message);
        Assert.Equal(unanswered, _h.Writes[^1]);
        Assert.Single(_h.CallsTo(unanswered));
        // The stop says why the outcome is not known - no answer came back - with the failure's words, as its step does.
        var stopped = Assert.Single(result.Steps, s => s.Stage.StartsWith("Stopped at ", StringComparison.Ordinal));
        Assert.False(stopped.Success);
        // And it names what it left unsent, as the result does.
        var unsent = said.IndexOf(" Not attempted: ", StringComparison.Ordinal);
        Assert.Equal(NotReceived + (unsent < 0 ? "" : said[unsent..]), stopped.Error);
    }

    [Theory]
    [InlineData(null, "the room type tag")]
    [InlineData("This is a video conference room.", "the room type tag, the clearing of the mail tip")]
    public async Task WhatIsListedAsNotWritten_NamesTheClearingOfAMailTip_OnlyForARoomThatHoldsOneToClear(string? held, string planned)
    {
        // The apply stops at its first write, so everything after it is listed as not written: the plan itself. A room
        // read as holding no mail tip has no clearing to send, and none is listed for it.
        RoomMailbox["MailTip"] = held;
        _h.Failures["Set-CalendarProcessing"] = AnswerLost();

        var result = await Apply(new Service(_h), CloudOnly());

        Assert.Equal(
            "The Exchange Online changes stopped at the booking policy: " + NotReceived
            + $" Outcome not known: the booking policy. Not attempted: {planned}, {TheRest}.{CheckTheRoom}",
            result.Message);
    }

    [Fact]
    public async Task WhenTheOnlyWritesSendThrew_TheApplyIsUndetermined_NotFailed()
    {
        _h.Failures["Set-CalendarProcessing"] = AnswerLost();

        var result = await Apply(new Service(_h), CloudOnly());

        Assert.False(result.Success);
        Assert.False(result.Partial);
        Assert.True(result.Undetermined);
        Assert.Contains("Outcome not known: the booking policy.", result.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("Not written: the booking policy", result.Message, StringComparison.Ordinal);
        Assert.Equal(["Set-CalendarProcessing"], _h.Writes);
    }

    [Theory]
    [InlineData("timed out")]
    [InlineData("pipeline stopped")]
    [InlineData("cancelled")]
    public async Task AWriteThatTimedOut_OrWhosePipelineWasStopped_IsNotAnswered(string how)
    {
        // The command is under way when its call is recorded: a failure raised there carries no answer from Exchange Online.
        Exception failure = how switch
        {
            "timed out" => new TimeoutException("The operation has timed out."),
            "pipeline stopped" => new PipelineStoppedException(),
            _ => new OperationCanceledException("The operation was canceled."),
        };
        _h.AtCall = command =>
        {
            if (command == "Set-MailboxRegionalConfiguration")
                throw failure;
        };

        var result = await Apply(new Service(_h), CloudOnly());

        Assert.True(result.Undetermined);
        Assert.Contains(" Outcome not known: the time zone. Not attempted: the working hours.", result.Message, StringComparison.Ordinal);
        Assert.Empty(_h.CallsTo("Set-MailboxCalendarConfiguration"));
    }

    [Fact]
    public async Task AFailureThatShowsNeitherAnAnswerNorAFailedTransport_IsNotARefusal_TheOutcomeIsNotKnown()
    {
        // Bare text, thrown: nothing in it says Exchange Online answered, and nothing that the request failed.
        _h.Failures["Set-MailboxRegionalConfiguration"] = "Something went wrong.";

        var result = await Apply(new Service(_h), CloudOnly());

        Assert.True(result.Undetermined);
        Assert.Contains(" Outcome not known: the time zone. Not attempted: the working hours.", result.Message, StringComparison.Ordinal);
        Assert.Empty(_h.CallsTo("Set-MailboxCalendarConfiguration"));
    }

    [Theory]
    [InlineData("The regional settings could not be saved.", true)]
    [InlineData("You must call Connect-ExchangeOnline before calling any other cmdlet.", false)]
    public async Task AWriteExchangeOnlineRefused_OrThatProvablyNeverRan_IsNotWritten_AndTheApplyIsNotUndetermined(string answer, bool answeredByExchange)
    {
        // Exchange Online's own refusal carries its answer; the pre-flight error is the module's, raised before any cmdlet
        // ran, and carries none - it is known not to have written all the same.
        _h.Failures["Set-MailboxRegionalConfiguration"] = answeredByExchange ? ExchangeWriteHarness.Refused(answer) : answer;

        var result = await Apply(new Service(_h), CloudOnly());

        Assert.False(result.Success);
        Assert.True(result.Partial);
        Assert.False(result.Undetermined);
        Assert.Contains(" Not written: the time zone. Not attempted: the working hours.", result.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("Outcome not known", result.Message, StringComparison.Ordinal);
        Assert.EndsWith(" Re-run after fixing the cause.", result.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AnUnansweredExchangeOnlineWrite_OnASyncedRoom_LeavesTheOnPremisesSideNotStarted_AndItsRowSaysNothingWasSent()
    {
        _h.Failures["Set-MailboxCalendarConfiguration"] = AnswerLost();
        var room = Synced();

        var result = await Apply(new Service(_h), room);

        Assert.True(result.Undetermined);
        Assert.True(result.Partial);
        Assert.Empty(_h.CallsTo("Set-ADUser"));
        Assert.Equal(
            "Partial: the Exchange Online changes stopped at the working hours: " + NotReceived
            + " Written before that: the booking policy, the calendar permissions, the time zone. Outcome not known: the working hours."
            + " The room type was not written on-premises, because the Exchange Online changes did not complete." + CheckTheRoom,
            result.Message);
        var row = OnPremRow(result, room);
        Assert.Equal("Failed", Field(row, "result"));
        Assert.Equal("NotAttempted", Field(row, ConferenceRoomService.SideStateAuditKey));
        Assert.Equal("False", Field(row, "mutationAttempted"));
    }

    // ---- a calendar permission is set first, and added only when Exchange Online answers that the user holds no entry ----

    /// <summary>The coordinators' group every type but CEO grants Editor: the last permission a Standard room is given.</summary>
    private const string Coordinators = "execconfcoordinatorsgroup@contoso.test";

    private static List<RoomOperationStep> PermissionSteps(RoomOperationResult result) =>
        result.Steps.Where(s => s.Stage.StartsWith("Permission: ", StringComparison.Ordinal)).ToList();

    private List<string> PermissionCommands => _h.Commands.Where(c => c is "Add-MailboxFolderPermission" or "Set-MailboxFolderPermission").ToList();

    /// <summary>
    /// The room was set up as Standard before: each group a Standard room's permissions name holds an entry on its
    /// calendar folder, but <paramref name="without"/>.
    /// </summary>
    private void TheStandardGroupsHoldEntries(params string[] without)
    {
        foreach (var group in new[] { Arbiter, ExecAdmins, ExecVps, Coordinators }.Except(without))
            _h.FolderPermissionUsers.Add(group);
    }

    [Fact]
    public async Task APermissionThatExists_IsSetAlone_AndNoAddIsSent()
    {
        // Every entry exists, as Default and Anonymous always do: nothing is refused, so nothing rests on how a refusal is read.
        TheStandardGroupsHoldEntries();

        var result = await Apply(new Service(_h), CloudOnly());

        Assert.True(result.Success, result.Message);
        Assert.Equal(6, _h.CallsTo("Set-MailboxFolderPermission").Count);
        Assert.Empty(_h.CallsTo("Add-MailboxFolderPermission"));
        Assert.All(PermissionSteps(result), step =>
        {
            Assert.True(step.Success);
            Assert.Null(step.Error);
        });
    }

    // ---- every type, from every starting point, on a folder that answers as Exchange's does ----

    private const string Arbiter = "defaultarbitergroup@contoso.test";
    private const string ExecAdmins = "confexecadminsgroup@contoso.test";
    private const string ExecVps = "confexecvpsgroup@contoso.test";
    private const string ConfAdmins = "confadminsgroup@contoso.test";
    private const string Ceo = "confceogroup@contoso.test";
    private const string PreviousEditor = "previous.editor@contoso.test";
    private const string GrantedByAdd = "Granted by Add-MailboxFolderPermission: Set-MailboxFolderPermission answered that the user held no entry on the folder.";

    /// <summary>The calendar permissions each type gives, in the order they are sent: written out here, not read from the service.</summary>
    private static (string User, string Rights)[] PermissionsOf(RoomType type) => type switch
    {
        RoomType.Standard or RoomType.Video =>
            [("Anonymous", "AvailabilityOnly"), ("Default", "LimitedDetails"), (Arbiter, "Editor"), (ExecAdmins, "Reviewer"), (ExecVps, "Editor"), (Coordinators, "Editor")],
        RoomType.Restricted =>
            [("Anonymous", "AvailabilityOnly"), ("Default", "AvailabilityOnly"), (ExecAdmins, "Editor"), (ExecVps, "Editor"), (Arbiter, "Editor"), (Coordinators, "Editor")],
        RoomType.Exception => [("Anonymous", "Reviewer"), ("Default", "Reviewer"), (ConfAdmins, "Editor"), (Coordinators, "Editor")],
        RoomType.CEO => [("Anonymous", "None"), ("Default", "None"), (Ceo, "Editor")],
        RoomType.Executive =>
            [("Anonymous", "AvailabilityOnly"), ("Default", "AvailabilityOnly"), (ExecAdmins, "Editor"), (ExecVps, "Editor"), (Coordinators, "Editor")],
        _ => throw new ArgumentOutOfRangeException(nameof(type)),
    };

    private static bool AlwaysThere(string user) => user is "Default" or "Anonymous";

    /// <summary>
    /// What Exchange requires of an apply of <paramref name="type"/> to a folder whose entries are <paramref name="held"/>,
    /// each write as "verb user": a CEO room's other entries removed; then each permission set where the user holds an
    /// entry, and set - to be answered that there is none - and added where the user holds none. Leaves
    /// <paramref name="held"/> as the folder is afterwards.
    /// </summary>
    private static List<string> WritesExchangeRequires(RoomType type, List<string> held)
    {
        var writes = new List<string>();
        if (type == RoomType.CEO)
        {
            writes.AddRange(held.Where(user => !AlwaysThere(user)).Select(user => $"Remove {user}"));
            held.RemoveAll(user => !AlwaysThere(user));
        }
        foreach (var (user, _) in PermissionsOf(type))
        {
            writes.Add($"Set {user}");
            if (held.Contains(user))
                continue;
            writes.Add($"Add {user}");
            held.Add(user);
        }
        return writes;
    }

    /// <summary>A Standard apply's writes on a folder where every group but the coordinators' holds an entry: each Set, and the one Add.</summary>
    private static List<string> SetsThenTheCoordinatorsAdd =>
        [.. PermissionsOf(RoomType.Standard).Select(p => $"Set {p.User}"), $"Add {Coordinators}"];

    /// <summary>The folder permission writes recorded from call <paramref name="from"/> on, each as "verb user".</summary>
    private List<string> FolderWrites(int from = 0) => AllCalls.Skip(from)
        .Where(c => (string)c["__Command"]! is "Remove-MailboxFolderPermission" or "Set-MailboxFolderPermission" or "Add-MailboxFolderPermission")
        .Select(c => $"{((string)c["__Command"]!).Split('-')[0]} {Text(ExchangeWriteHarness.Bound(c, "User"))}")
        .ToList();

    /// <summary>The users who hold an entry on the room's calendar folder, and the rights each holds.</summary>
    private Dictionary<string, string> Folder => _h.FolderPermissionEntries().ToDictionary(entry => entry.User, entry => entry.Rights);

    public static TheoryData<RoomType?, RoomType> EveryStartingPoint()
    {
        var rows = new TheoryData<RoomType?, RoomType>();
        foreach (var to in Enum.GetValues<RoomType>())
        {
            rows.Add(null, to);
            foreach (var from in Enum.GetValues<RoomType>())
                rows.Add(from, to);
        }
        return rows;
    }

    [Theory]
    [MemberData(nameof(EveryStartingPoint))]
    public async Task AnApplyOfEveryType_ToAFreshRoom_ToARoomOfThatType_AndToARoomOfEachOtherType_SendsWhatExchangeRequires_AndCompletes(RoomType? from, RoomType to)
    {
        // A fresh room's calendar folder holds Default and Anonymous and nothing else. The folder answers as Exchange
        // does: a Set for a user who holds no entry is answered that there is none, an Add for a user who holds one that
        // it exists, a Remove for a user who holds none that there is none - each in the one shape recorded from production.
        _h.FolderPermissionUsers.Remove(PreviousEditor);
        var held = new List<string> { "Default", "Anonymous" };
        if (from is { } before)
        {
            var first = await Apply(new Service(_h), CloudOnly(), before);
            Assert.True(first.Success, first.Message);
            WritesExchangeRequires(before, held);
        }
        var sentBefore = _h.Calls.Count;
        var heldBefore = to == RoomType.CEO ? held.Where(AlwaysThere).ToList() : held.ToList();

        var result = await Apply(new Service(_h), CloudOnly(), to);

        Assert.True(result.Success, result.Message);
        Assert.False(result.Partial);
        Assert.False(result.Undetermined);
        // The writes, in order: nothing Exchange would refuse but the one Set the Add follows.
        Assert.Equal(WritesExchangeRequires(to, held), FolderWrites(sentBefore));
        // Each permission's step: done, and saying which command granted it where the user held no entry.
        Assert.Equal(
            PermissionsOf(to).Select(p => ($"Permission: {p.User} -> {p.Rights}", true, heldBefore.Contains(p.User) ? null : GrantedByAdd)),
            PermissionSteps(result).Select(s => (s.Stage, s.Success, s.Error)));
        // The folder afterwards: the entries it held and the type's own - a CEO room's, the type's alone - at the type's rights.
        var folder = Folder;
        Assert.Equal(held.Order(), folder.Keys.Order());
        Assert.All(PermissionsOf(to), p => Assert.Equal(p.Rights, folder[p.User]));
    }

    [Theory]
    [InlineData(RoomType.Standard)]
    [InlineData(RoomType.CEO)]
    public async Task AFirstApplyToASyncedRoom_GrantsTheTypesPermissions_AndWritesTheTag(RoomType type)
    {
        _h.FolderPermissionUsers.Remove(PreviousEditor);

        var result = await Apply(new Service(_h), Synced(), type);

        Assert.True(result.Success, result.Message);
        Assert.Equal(WritesExchangeRequires(type, ["Default", "Anonymous"]), FolderWrites());
        Assert.Equal($"RoomType:{type}", Text(RoomObject[Tag]));
    }

    [Fact]
    public async Task APermissionWithNoEntry_IsAddedOnceTheSetAnsweredThatThereIsNone_AndTheStepSaysWhichCommandGrantedIt()
    {
        TheStandardGroupsHoldEntries(without: Coordinators);

        var result = await Apply(new Service(_h), CloudOnly());

        Assert.True(result.Success, result.Message);
        Assert.Equal("Configured as Standard.", result.Message);
        // The Set first, for every permission; the one Add follows its own user's Set, and nothing follows the Add.
        var sent = PermissionCommands;
        Assert.Equal(7, sent.Count);
        Assert.All(sent.Take(6), command => Assert.Equal("Set-MailboxFolderPermission", command));
        Assert.Equal("Add-MailboxFolderPermission", sent[6]);
        var add = Assert.Single(_h.CallsTo("Add-MailboxFolderPermission"));
        Assert.Equal(Coordinators, Text(ExchangeWriteHarness.Bound(add, "User")));
        Assert.Equal("Editor", Text(ExchangeWriteHarness.Bound(add, "AccessRights")));
        var steps = PermissionSteps(result);
        Assert.Equal(6, steps.Count);
        Assert.All(steps, step => Assert.True(step.Success));
        Assert.All(steps.Take(5), step => Assert.Null(step.Error));
        Assert.Equal("Granted by Add-MailboxFolderPermission: Set-MailboxFolderPermission answered that the user held no entry on the folder.", steps[5].Error);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ANoEntryAnswerThatNamesNoRefusal_IsStillFollowedByTheAdd(bool inTheShapeRecordedFromExchangeOnline)
    {
        // Exchange's "no existing permission entry" with nothing in its structure that names a refusal: as bare text,
        // and in the one shape recorded from Exchange Online - no category, the reason "Exception", an id that is the
        // response's ids alone. It is recognised by what only an Exchange that processed the Set says, so the Add
        // follows all the same, and the apply completes.
        const string NoEntry = "There is no existing permission entry found for user: the user asked for.";
        TheStandardGroupsHoldEntries(without: Coordinators);
        _h.FolderPermissionRefusals[$"Set-MailboxFolderPermission|{Coordinators}"] =
            inTheShapeRecordedFromExchangeOnline ? ExchangeWriteHarness.ServiceError(NoEntry) : new RuntimeException(NoEntry);

        var result = await Apply(new Service(_h), CloudOnly());

        Assert.True(result.Success, result.Message);
        Assert.Equal(SetsThenTheCoordinatorsAdd, FolderWrites());
        Assert.All(PermissionSteps(result), step => Assert.True(step.Success));
    }

    // The same answer exactly as production has been seen to give a refusal - the module's record, rethrown, its text
    // "||message" - and for a user whose name holds a word a dead session is read by: the sentence quotes the user, so
    // the Add follows all the same.
    [Theory]
    [InlineData("the user asked for")]
    [InlineData("Session Room Coordinators")]
    [InlineData("Connection Room Coordinators")]
    [InlineData("Runspace Room Coordinators")]
    [InlineData("session.desk@contoso.test")]
    public async Task ANoEntryAnswer_InTheShapeRecordedFromProduction_IsFollowedByTheAdd_WhateverTheUserIsCalled(string named)
    {
        // The folder's own answer to a Set for a user who holds no entry, quoting the user by this name.
        TheStandardGroupsHoldEntries(without: Coordinators);
        _h.FolderPermissionDisplayNames[Coordinators] = named;

        var result = await Apply(new Service(_h), CloudOnly());

        Assert.True(result.Success, result.Message);
        Assert.Equal(SetsThenTheCoordinatorsAdd, FolderWrites());
        Assert.Equal(GrantedByAdd, PermissionSteps(result)[^1].Error);
    }

    /// <summary>Configures the coordinators' group as <paramref name="address"/>: the address its permission is sent for.</summary>
    private void TheCoordinatorsGroupIs(string address)
    {
        var groups = ConferenceRoomService.RequiredGroupConfigKeys.ToDictionary(k => k, k => k.ToLowerInvariant() + "@contoso.test");
        groups["ExecConfCoordinatorsGroup"] = address;
        _h.ModuleConfig.SaveModuleConfig("ConferenceRooms", groups);
    }

    [Theory]
    [InlineData("session")]
    [InlineData("connection")]
    [InlineData("runspace")]
    public async Task AFirstApply_WhoseGranteesAddressHoldsAWordADeadSessionIsToldBy_AddsEachGroup_AndCompletes(string word)
    {
        // A fresh room, and a coordinators' group whose address holds the word: Exchange Online quotes it by that address.
        var grantee = $"{word}.desk@contoso.test";
        TheCoordinatorsGroupIs(grantee);
        _h.FolderPermissionUsers.Remove(PreviousEditor);

        var result = await Apply(new Service(_h), CloudOnly());

        Assert.True(result.Success, result.Message);
        Assert.Equal("Configured as Standard.", result.Message);
        Assert.Equal(
            WritesExchangeRequires(RoomType.Standard, ["Default", "Anonymous"]).Select(write => write.Replace(Coordinators, grantee, StringComparison.Ordinal)),
            FolderWrites());
        Assert.Equal("Editor", Folder[grantee]);
        Assert.Equal(GrantedByAdd, PermissionSteps(result)[^1].Error);
    }

    [Fact]
    public async Task ACeoApply_RemovesTheEntriesTheRoomHeld_ThenAddsTheCeoGroup_WhoseSetWasAnsweredNoEntry_AndCompletes()
    {
        // A Standard room becomes a CEO room. The CEO group holds no entry, and Exchange Online quotes it by a name that
        // holds a word a dead session is told by.
        TheStandardGroupsHoldEntries();
        _h.FolderPermissionDisplayNames[Ceo] = "Session Leadership";

        var result = await Apply(new Service(_h), CloudOnly(), RoomType.CEO);

        Assert.True(result.Success, result.Message);
        Assert.Equal(
            new[] { PreviousEditor, Arbiter, ExecAdmins, ExecVps, Coordinators }.Select(user => $"Remove {user}")
                .Concat(["Set Anonymous", "Set Default", $"Set {Ceo}", $"Add {Ceo}"]),
            FolderWrites());
        Assert.Equal(
            new[] { ("Anonymous", "None"), ("Default", "None"), (Ceo, "Editor") },
            _h.FolderPermissionEntries().OrderBy(entry => entry.User, StringComparer.Ordinal));
        Assert.Equal(GrantedByAdd, PermissionSteps(result)[^1].Error);
    }

    [Fact]
    public async Task AFirstGrantToTheArbiterGroup_WhoseDisplayNameHoldsAFullStopAndADeadSessionsWord_IsAdded_ByTheNameTheApplyReadForIt()
    {
        // The arbiter group is the one grantee the apply reads from Exchange Online: it holds the group's display name
        // from that read and hands it to the recogniser. Exchange Online quotes the group by that name - which the
        // command, naming the group by its address, did not send - in its answer that the group holds no entry.
        const string DisplayName = "Dr. Session Host";
        _h.AddMailbox(Arbiter, Guid.Parse("0a0a0a0a-1111-4222-8333-999999999999"), recipientTypeDetails: "MailUniversalSecurityGroup");
        ((Hashtable)_h.Mailboxes[Arbiter]!)["DisplayName"] = DisplayName;
        _h.FolderPermissionDisplayNames[Arbiter] = DisplayName;
        TheStandardGroupsHoldEntries(without: Arbiter);

        var result = await Apply(new Service(_h), CloudOnly());

        Assert.True(result.Success, result.Message);
        Assert.Equal("Configured as Standard.", result.Message);
        var step = Assert.Single(PermissionSteps(result), s => s.Stage == $"Permission: {Arbiter} -> Editor");
        Assert.True(step.Success);
        Assert.Equal(GrantedByAdd, step.Error);
        Assert.Equal(new[] { $"Add {Arbiter}" }, FolderWrites().Where(write => write.StartsWith("Add ", StringComparison.Ordinal)));
        Assert.Equal("Editor", Folder[Arbiter]);
    }

    // ---- read back, "the user holds no entry" is told from "the folder could not be read" by reading the folder ----

    [Theory]
    [InlineData("the coordinators")]
    [InlineData("Session Room Coordinators")]
    [InlineData("Connection Room Coordinators")]
    [InlineData("Runspace Room Coordinators")]
    public async Task ASetNotAnswered_ForAUserWhoHoldsNoEntry_IsReadBackAsNoEntry_WhateverTheUserIsCalled_AndNoAddFollows(string named)
    {
        TheStandardGroupsHoldEntries(without: Coordinators);
        _h.FolderPermissionDisplayNames[Coordinators] = named;
        _h.FolderPermissionRefusals[$"Set-MailboxFolderPermission|{Coordinators}"] = AnswerLost();

        var result = await Apply(new Service(_h), CloudOnly());

        Assert.True(result.Undetermined);
        Assert.Empty(_h.CallsTo("Add-MailboxFolderPermission"));
        var step = PermissionSteps(result)[^1];
        Assert.False(step.Success);
        Assert.Equal("Whether the permission was set is not known: " + NotReceived + " Read back afterwards, the user holds no entry on the folder.", step.Error);
        // One read, of the user's own entry: Exchange Online's answer to it is recognised, so the folder is not listed.
        Assert.Single(_h.CallsTo("Get-MailboxFolderPermission"));
    }

    [Theory]
    [InlineData("Dr. Session Host", null)]
    [InlineData("the coordinators", "The user has no permission record on this folder.")]
    public async Task ANoEntryAnswerThatIsNotRecognised_IsFollowedByNoAdd_AndTheStepSaysTheFolderWasRead_AndWhoseEntriesItHolds(string named, string? worded)
    {
        // Exchange Online answers that the user holds no entry in words the recognition does not take - its own sentence
        // about a display name that is cut short at "Dr.", or another sentence altogether - to the Set and to the read of
        // the user's entry alike. The coordinators' group is sent by its configured address and never read, so the apply
        // holds no display name to hand over for it, as it does for the arbiter group.
        TheStandardGroupsHoldEntries(without: Coordinators);
        _h.FolderPermissionDisplayNames[Coordinators] = named;
        if (worded is not null)
        {
            _h.FolderPermissionRefusals[$"Set-MailboxFolderPermission|{Coordinators}"] = ExchangeWriteHarness.RecordedRefusal(worded);
            _h.FolderPermissionRefusals[$"Get-MailboxFolderPermission|{Coordinators}"] = ExchangeWriteHarness.RecordedRefusal(worded);
        }
        var answered = worded is null ? NoEntryFor(named) : $"||{worded}";

        var result = await Apply(new Service(_h), CloudOnly());

        Assert.False(result.Success);
        Assert.True(result.Undetermined);
        Assert.Empty(_h.CallsTo("Add-MailboxFolderPermission"));
        Assert.Empty(_h.CallsTo("Set-MailboxRegionalConfiguration"));
        var step = PermissionSteps(result)[^1];
        Assert.False(step.Success);
        Assert.Equal(
            $"Whether the permission was set is not known: {ShowsNoOutcome(answered)} Read back afterwards, Exchange Online did not return the user's entry: {answered}"
            + $" The folder itself was read, and holds entries for: Default, Anonymous, {PreviousEditor}, {Arbiter}, {ExecAdmins}, {ExecVps}.",
            step.Error);
        Assert.Contains($" Outcome not known: the calendar permission of {Coordinators}.", result.Message, StringComparison.Ordinal);
        Assert.EndsWith(" Check the room in Exchange Online before re-running.", result.Message, StringComparison.Ordinal);
        // Two reads: the user's entry, then the folder's.
        var reads = _h.CallsTo("Get-MailboxFolderPermission");
        Assert.Equal(2, reads.Count);
        Assert.Equal(Coordinators, Text(ExchangeWriteHarness.Bound(reads[0], "User")));
        Assert.Null(ExchangeWriteHarness.Bound(reads[1], "User"));
    }

    [Fact]
    public async Task AReadBackThatFails_OnAFolderThatCannotBeListedEither_IsAReadBackThatFailed()
    {
        // The read of the user's entry fails with an error that names no lost answer, and so does the read of the folder.
        _h.FailsAfterApplying["Set-MailboxFolderPermission"] = AnswerLost();
        _h.Failures["Get-MailboxFolderPermission"] = ExchangeWriteHarness.ServiceError("The folder could not be opened.");

        var result = await Apply(new Service(_h), CloudOnly());

        Assert.True(result.Undetermined);
        var step = Assert.Single(PermissionSteps(result));
        Assert.False(step.Success);
        Assert.Equal("Whether the permission was set is not known: " + NotReceived + " Reading the permission back failed too: The folder could not be opened.", step.Error);
        Assert.Equal(2, _h.CallsTo("Get-MailboxFolderPermission").Count);
    }

    [Fact]
    public async Task ASetExchangeOnlineRefusesForAnotherReason_IsThePermissionsAnswer_AndNoAddFollowsIt()
    {
        _h.Failures["Set-MailboxFolderPermission"] = ExchangeWriteHarness.Refused("Exchange Online refused the change.");

        var result = await Apply(new Service(_h), CloudOnly());

        Assert.False(result.Success);
        Assert.True(result.Partial);
        Assert.False(result.Undetermined);
        Assert.Equal(6, _h.CallsTo("Set-MailboxFolderPermission").Count);
        Assert.Empty(_h.CallsTo("Add-MailboxFolderPermission"));
        Assert.All(PermissionSteps(result), step =>
        {
            Assert.False(step.Success);
            Assert.Equal("Set-MailboxFolderPermission was refused: Exchange Online refused the change.", step.Error);
        });
        Assert.EndsWith(" Written in Exchange Online: the booking policy, the room type tag, the time zone, the working hours.", result.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ASetRefusedForAnotherReason_InTheShapeRecordedFromProduction_IsReadBack_NoAddFollows_AndTheApplyStopsAsNotKnown()
    {
        // The refusal above as production has been seen to give one. It names no refusal, so it is not told as one: the
        // first permission is read back, does not hold the rights asked for, and is not known.
        _h.Failures["Set-MailboxFolderPermission"] = ExchangeWriteHarness.RecordedRefusal("Exchange Online refused the change.");

        var result = await Apply(new Service(_h), CloudOnly());

        Assert.False(result.Success);
        Assert.True(result.Undetermined);
        Assert.Single(_h.CallsTo("Set-MailboxFolderPermission"));
        Assert.Empty(_h.CallsTo("Add-MailboxFolderPermission"));
        Assert.Equal(
            "Partial: the Exchange Online changes stopped at the calendar permissions: " + ShowsNoOutcome("||Exchange Online refused the change.") + " "
            + "Written before that: the booking policy, the room type tag. "
            + "Outcome not known: the calendar permission of Anonymous. Not attempted: the other 5 calendar permission(s), the time zone, the working hours. "
            + "Check the room in Exchange Online before re-running.",
            result.Message);
        var step = Assert.Single(PermissionSteps(result));
        Assert.Equal(
            "Whether the permission was set is not known: " + ShowsNoOutcome("||Exchange Online refused the change.")
            + " Read back afterwards, the user holds None on the folder, not AvailabilityOnly.",
            step.Error);
    }

    [Fact]
    public async Task ASetSentAndNotAnswered_LeavesThePermissionNotKnown_AndNoAddFollowsIt()
    {
        _h.Failures["Set-MailboxFolderPermission"] = AnswerLost();

        var result = await Apply(new Service(_h), CloudOnly());

        Assert.True(result.Undetermined);
        Assert.Contains(" Outcome not known: the calendar permission of Anonymous. Not attempted: the other 5 calendar permission(s), the time zone, the working hours.", result.Message, StringComparison.Ordinal);
        Assert.Single(_h.CallsTo("Set-MailboxFolderPermission"));
        Assert.Empty(_h.CallsTo("Add-MailboxFolderPermission"));
        var step = Assert.Single(PermissionSteps(result));
        Assert.False(step.Success);
        // The permission was read back before it was given up: the read answered, and does not show the rights asked for.
        Assert.Equal("Whether the permission was set is not known: " + NotReceived + " Read back afterwards, the user holds None on the folder, not AvailabilityOnly.", step.Error);
        Assert.Single(_h.CallsTo("Get-MailboxFolderPermission"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task APermissionWhoseAnswerWasNotReceived_ButThatTheReadShowsInPlace_IsDone_AndTheApplyCarriesOnToItsEnd(bool synced)
    {
        // Every entry exists; Exchange Online applies every Set, and the answer to each is lost on the way back.
        TheStandardGroupsHoldEntries();
        _h.FailsAfterApplying["Set-MailboxFolderPermission"] = AnswerLost();

        var result = await Apply(new Service(_h), synced ? Synced() : CloudOnly());

        Assert.True(result.Success, result.Message);
        Assert.False(result.Partial);
        Assert.False(result.Undetermined);
        Assert.Equal(synced ? $"Configured as Standard. {SyncNote}" : "Configured as Standard.", result.Message);
        var steps = PermissionSteps(result);
        Assert.Equal(6, steps.Count);
        Assert.All(steps, step =>
        {
            Assert.True(step.Success);
            Assert.Equal("Set-MailboxFolderPermission was sent, and " + NotReceived + " Read back, the permission is in place.", step.Error);
        });
        // Each read-back names the folder and the user of the Set before it.
        var calls = AllCalls.Where(c => (string)c["__Command"]! is "Set-MailboxFolderPermission" or "Get-MailboxFolderPermission").ToList();
        Assert.Equal(12, calls.Count);
        Assert.All(calls.Chunk(2), pair =>
        {
            Assert.Equal("Set-MailboxFolderPermission", (string)pair[0]["__Command"]!);
            Assert.Equal("Get-MailboxFolderPermission", (string)pair[1]["__Command"]!);
            Assert.Equal(Text(ExchangeWriteHarness.Bound(pair[0], "User")), Text(ExchangeWriteHarness.Bound(pair[1], "User")));
            Assert.Equal(Text(ExchangeWriteHarness.Bound(pair[0], "Identity")), Text(ExchangeWriteHarness.Bound(pair[1], "Identity")));
        });
        // The steps after the permissions ran, and a synced room's tag was written.
        Assert.Single(_h.CallsTo("Set-MailboxCalendarConfiguration"));
        Assert.Equal(synced ? 1 : 0, _h.CallsTo("Set-ADUser").Count);
        // Who set the permissions is not known: the tally and the mail list them apart from what this apply wrote, and
        // never as already in place.
        Assert.Equal(6, result.Tally!.InPlaceAfterLostReply.Count);
        Assert.DoesNotContain(result.Tally.Written, w => w.Contains("calendar permission", StringComparison.Ordinal));
        Assert.Empty(result.Tally.AlreadyInPlace);
        Assert.Empty(result.AlreadyInPlaceKinds);
        var rows = ConferenceRoomService.WithTallyRows(new Dictionary<string, string>(), result);
        Assert.StartsWith("the calendar permission of ", rows[ConferenceRoomService.InPlaceAfterLostReplyNotificationRow], StringComparison.Ordinal);
    }

    // An on-premises write that reported an error and read back in place is in place, not known to be this apply's: it is
    // listed apart, and is neither written nor already in place.
    [Fact]
    public void AnOnPremisesWriteConfirmedInPlaceAfterAnError_IsTalliedApart()
    {
        var tally = new RoomWriteTally();

        tally.Add("the room type on-premises", new RoomTypeOnPremOutcome(RoomTypeOnPremState.ConfirmedInPlace, Sent: true, "read back in place", "guid"));

        Assert.Equal(["the room type on-premises"], tally.InPlaceAfterLostReply);
        Assert.Empty(tally.Written);
        Assert.Empty(tally.AlreadyInPlace);
    }

    // An on-premises write that was never sent - the write session could not connect, the final check of the AD object
    // withheld Set-ADUser - is not attempted, with its reason; only one that was sent and failed is failed or refused.
    [Theory]
    [InlineData(false, "Not attempted")]
    [InlineData(true, "Failed or refused")]
    public void AnOnPremisesWriteThatFailed_IsFailedOrRefused_OnlyWhenItWasSent(bool sent, string row)
    {
        var tally = new RoomWriteTally();

        tally.Add("the mail tip on-premises", new RoomTypeOnPremOutcome(RoomTypeOnPremState.Failed, sent, "The session could not be opened.", null));

        var rows = ConferenceRoomService.WithTallyRows(new Dictionary<string, string>(),
            new RoomOperationResult { Success = false, Tally = tally });
        Assert.Equal(sent ? "the mail tip on-premises" : "the mail tip on-premises (not sent: The session could not be opened)", rows[row]);
        Assert.Equal("nothing", rows[sent ? "Not attempted" : "Failed or refused"]);
    }

    [Fact]
    public async Task AnAddWhoseAnswerWasNotReceived_ButThatTheReadShowsInPlace_IsDone()
    {
        TheStandardGroupsHoldEntries(without: Coordinators);
        _h.FailsAfterApplying["Add-MailboxFolderPermission"] = AnswerLost();

        var result = await Apply(new Service(_h), CloudOnly());

        Assert.True(result.Success, result.Message);
        var step = PermissionSteps(result)[^1];
        Assert.True(step.Success);
        Assert.Equal("Add-MailboxFolderPermission was sent, and " + NotReceived + " Read back, the permission is in place.", step.Error);
    }

    /// <summary>
    /// A read-back row whose rights are one right that is not a string - <paramref name="right"/>, of a type of Exchange's
    /// own - deserialized as remoting hands it back.
    /// </summary>
    private static PSObject DeserializedSingleRight(string right)
    {
        var row = new PSObject();
        row.Properties.Add(new PSNoteProperty("User", Coordinators));
        row.Properties.Add(new PSNoteProperty("AccessRights", new CalendarAccessRightsReadingTests.StandInRight(right)));
        return (PSObject)PSSerializer.Deserialize(PSSerializer.Serialize(row, 3));
    }

    [Theory]
    [InlineData("deserialized")]
    [InlineData("strings")]
    [InlineData("wrapped")]
    [InlineData("text")]
    [InlineData("single")]
    public async Task AReadBackOfTheLevelAsked_InEveryShapeExchangeAnswersIt_IsInPlace(string shape)
    {
        TheStandardGroupsHoldEntries(without: Coordinators);
        _h.FailsAfterApplying["Add-MailboxFolderPermission"] = AnswerLost();
        _h.FolderPermissionReadBackRow.Add(shape == "single" ? DeserializedSingleRight("Editor") : CalendarAccessRightsReadingTests.Row(shape, "Editor"));

        var result = await Apply(new Service(_h), CloudOnly());

        Assert.True(result.Success, result.Message);
        var step = PermissionSteps(result)[^1];
        Assert.True(step.Success);
        Assert.Equal("Add-MailboxFolderPermission was sent, and " + NotReceived + " Read back, the permission is in place.", step.Error);
    }

    /// <summary>A read-back row whose rights are <paramref name="rights"/>, each a right of Exchange's own type, deserialized as remoting hands it back.</summary>
    private static PSObject DeserializedRights(params string[] rights)
    {
        var row = new PSObject();
        row.Properties.Add(new PSNoteProperty("User", Coordinators));
        row.Properties.Add(new PSNoteProperty("AccessRights", rights.Select(right => new CalendarAccessRightsReadingTests.StandInRight(right)).ToArray()));
        return (PSObject)PSSerializer.Deserialize(PSSerializer.Serialize(row, 3));
    }

    [Fact]
    public async Task AReadBackOfSeveralReadableRights_IsReadAsThoseRights_AndIsNotTheLevelAsked()
    {
        TheStandardGroupsHoldEntries(without: Coordinators);
        _h.FailsAfterApplying["Add-MailboxFolderPermission"] = AnswerLost();
        _h.FolderPermissionReadBackRow.Add(DeserializedRights("Editor", "FolderVisible"));

        var result = await Apply(new Service(_h), CloudOnly());

        Assert.True(result.Undetermined);
        Assert.Equal(
            "Whether the permission was added is not known: " + NotReceived
            + " Read back afterwards, the user holds Editor, FolderVisible on the folder, not Editor."
            + $" It followed Set-MailboxFolderPermission, which answered: {NoEntryFor(Coordinators)}",
            PermissionSteps(result)[^1].Error);
    }

    [Theory]
    [InlineData("single without text")]
    [InlineData("no rights")]
    [InlineData("no rights property")]
    [InlineData("the level asked, then a right without text")]
    [InlineData("a right without text, then the level asked")]
    public async Task AReadBackRowWhoseRightsCannotBeRead_IsNeitherNoEntryNorNoRights_ButNotKnown(string shape)
    {
        TheStandardGroupsHoldEntries(without: Coordinators);
        _h.FailsAfterApplying["Add-MailboxFolderPermission"] = AnswerLost();
        var row = shape switch
        {
            "single without text" => DeserializedSingleRight(""),
            "no rights" => CalendarAccessRightsReadingTests.Row("strings"),
            "the level asked, then a right without text" => DeserializedRights("Editor", ""),
            "a right without text, then the level asked" => DeserializedRights("", "Editor"),
            _ => new PSObject(),
        };
        if (shape == "no rights property")
            row.Properties.Add(new PSNoteProperty("User", Coordinators));
        _h.FolderPermissionReadBackRow.Add(row);

        var result = await Apply(new Service(_h), CloudOnly());

        Assert.False(result.Success);
        Assert.True(result.Undetermined);
        var step = PermissionSteps(result)[^1];
        Assert.False(step.Success);
        Assert.Equal(
            "Whether the permission was added is not known: " + NotReceived
            + " Read back afterwards, Exchange Online returned the user's entry, but its access rights could not be read."
            + $" It followed Set-MailboxFolderPermission, which answered: {NoEntryFor(Coordinators)}",
            step.Error);
    }

    [Fact]
    public async Task APermissionWhoseErrorShowsNoOutcome_ButThatTheReadShowsInPlace_IsDone_AndSaysAnErrorCameBack()
    {
        // Exchange Online applies every Set and answers each with an error that names no refusal. An answer did come
        // back, so the step does not say that none was received.
        TheStandardGroupsHoldEntries();
        _h.FailsAfterApplying["Set-MailboxFolderPermission"] = ExchangeWriteHarness.ServiceError("The service is busy.");

        var result = await Apply(new Service(_h), CloudOnly());

        Assert.True(result.Success, result.Message);
        var steps = PermissionSteps(result);
        Assert.Equal(6, steps.Count);
        Assert.All(steps, step =>
        {
            Assert.True(step.Success);
            Assert.Equal("Set-MailboxFolderPermission was sent, and " + ShowsNoOutcome("The service is busy.") + " Read back, the permission is in place.", step.Error);
        });
    }

    [Fact]
    public async Task APermissionWhoseAnswerWasNotReceived_AndWhoseReadBackFailsToo_IsNotKnown()
    {
        _h.FailsAfterApplying["Set-MailboxFolderPermission"] = AnswerLost();
        _h.Failures["Get-MailboxFolderPermission"] = new HttpRequestException("The read was not answered either.");

        var result = await Apply(new Service(_h), CloudOnly());

        Assert.True(result.Undetermined);
        Assert.Contains(" Outcome not known: the calendar permission of Anonymous.", result.Message, StringComparison.Ordinal);
        var step = Assert.Single(PermissionSteps(result));
        Assert.False(step.Success);
        Assert.Equal("Whether the permission was set is not known: " + NotReceived + " Reading the permission back failed too: The read was not answered either.", step.Error);
        Assert.True(step.NotConfirmed);
        Assert.True(Assert.Single(result.Steps, s => s.Stage.StartsWith("Stopped at ", StringComparison.Ordinal)).NotConfirmed);
        Assert.Single(_h.CallsTo("Set-MailboxFolderPermission"));
        // A read that was not answered at all is not followed by another: the folder is not listed.
        Assert.Single(_h.CallsTo("Get-MailboxFolderPermission"));
    }

    [Fact]
    public async Task AnAddSentAndNotAnswered_LeavesThePermissionNotKnown_AndTheApplyStopsThere()
    {
        TheStandardGroupsHoldEntries(without: Coordinators);
        _h.Failures["Add-MailboxFolderPermission"] = AnswerLost();

        var result = await Apply(new Service(_h), CloudOnly());

        Assert.True(result.Undetermined);
        Assert.True(result.Partial);
        Assert.Contains(
            " Written before that: the booking policy, the room type tag, 5 of the 6 calendar permissions."
            + $" Outcome not known: the calendar permission of {Coordinators}. Not attempted: the time zone, the working hours.",
            result.Message, StringComparison.Ordinal);
        Assert.Single(_h.CallsTo("Add-MailboxFolderPermission"));
        Assert.Empty(_h.CallsTo("Set-MailboxRegionalConfiguration"));
        var step = PermissionSteps(result)[^1];
        Assert.False(step.Success);
        Assert.Equal(
            "Whether the permission was added is not known: " + NotReceived + " Read back afterwards, the user holds no entry on the folder."
            + $" It followed Set-MailboxFolderPermission, which answered: {NoEntryFor(Coordinators)}",
            step.Error);
    }

    /// <summary>Exchange Online's answer to a Set for a user who holds no entry, as a step quotes it: in the shape recorded from production.</summary>
    private static string NoEntryFor(string user) => $"||There is no existing permission entry found for user: {user}.";

    [Fact]
    public async Task AnAddExchangeOnlineRefuses_AfterTheSetAnsweredNoEntry_IsNotWritten_AndTheApplyGoesOn()
    {
        TheStandardGroupsHoldEntries(without: Coordinators);
        _h.FolderPermissionRefusals[$"Add-MailboxFolderPermission|{Coordinators}"] = "The group cannot be given calendar permissions.";

        var result = await Apply(new Service(_h), CloudOnly());

        Assert.False(result.Success);
        Assert.True(result.Partial);
        Assert.False(result.Undetermined);
        Assert.Equal(
            $"Partially configured as Standard. 1 step(s) failed: Permission: {Coordinators} -> Editor. "
            + "Written in Exchange Online: the booking policy, the room type tag, 5 of the 6 calendar permissions, the time zone, the working hours.",
            result.Message);
        var step = Assert.Single(PermissionSteps(result), s => !s.Success);
        // Both commands' words: the Add's refusal, and the Set's answer the Add followed.
        Assert.Equal(
            "Add-MailboxFolderPermission was refused: The group cannot be given calendar permissions."
            + $" It followed Set-MailboxFolderPermission, which answered: {NoEntryFor(Coordinators)}",
            step.Error);
    }

    [Fact]
    public async Task AnAddRefused_InTheShapeRecordedFromProduction_IsReadBack_AndTheApplyStopsThereAsNotKnown()
    {
        // The Add's refusal above as production has been seen to give one. The read-back shows that the user holds no
        // entry; the Add is not told as refused on that, and nothing is sent after it.
        TheStandardGroupsHoldEntries(without: Coordinators);
        _h.FolderPermissionRefusals[$"Add-MailboxFolderPermission|{Coordinators}"] = ExchangeWriteHarness.RecordedRefusal("The group cannot be given calendar permissions.");

        var result = await Apply(new Service(_h), CloudOnly());

        Assert.False(result.Success);
        Assert.True(result.Partial);
        Assert.True(result.Undetermined);
        Assert.Equal(
            "Partial: the Exchange Online changes stopped at the calendar permissions: " + ShowsNoOutcome("||The group cannot be given calendar permissions.") + " "
            + "Written before that: the booking policy, the room type tag, 5 of the 6 calendar permissions. "
            + $"Outcome not known: the calendar permission of {Coordinators}. Not attempted: the time zone, the working hours. "
            + "Check the room in Exchange Online before re-running.",
            result.Message);
        var step = Assert.Single(PermissionSteps(result), s => !s.Success);
        Assert.Equal(
            "Whether the permission was added is not known: " + ShowsNoOutcome("||The group cannot be given calendar permissions.")
            + " Read back afterwards, the user holds no entry on the folder."
            + $" It followed Set-MailboxFolderPermission, which answered: {NoEntryFor(Coordinators)}",
            step.Error);
        Assert.Single(_h.CallsTo("Add-MailboxFolderPermission"));
    }

    // ---- one rule for the status: partial when something was written and something was not, on either side ----

    [Fact]
    public async Task AStepThatFails_OnARoomThatIsNotSynced_MakesTheApplyPartial_AndTheMessageNamesWhatWasWritten()
    {
        _h.Refusals["Set-Mailbox"] = "The mailbox is locked for changes.";

        var result = await Apply(new Service(_h), CloudOnly(), RoomType.Video);

        Assert.False(result.Success);
        Assert.True(result.Partial);
        Assert.False(result.Undetermined);
        Assert.Equal(
            $"Partially configured as Video. 1 step(s) failed: {ConferenceRoomService.TagAndMailTipStage}. "
            + "Written in Exchange Online: the booking policy, the calendar permissions, the time zone, the working hours.",
            result.Message);
    }

    [Theory]
    [InlineData("Set-MailboxFolderPermission", RoomType.Standard, "the booking policy, the time zone, the working hours")]
    [InlineData("Remove-MailboxFolderPermission", RoomType.CEO, "the booking policy, the calendar permissions, the time zone, the working hours")]
    public async Task WhenAnExchangeOnlineStepFails_TheTagIsNotWrittenOnPremises_AndTheApplyIsPartial(
        string failing, RoomType type, string written)
    {
        _h.Failures[failing] = ExchangeWriteHarness.Refused("Exchange Online refused the change.");
        var room = Synced();

        var result = await Apply(new Service(_h), room, type);

        Assert.False(result.Success);
        Assert.True(result.Partial);
        Assert.False(result.Undetermined);
        Assert.Empty(_h.CallsTo("Set-ADUser"));
        Assert.False(RoomObject.ContainsKey(Tag));
        Assert.StartsWith($"Partially configured as {type}. ", result.Message, StringComparison.Ordinal);
        Assert.EndsWith(
            $" Written in Exchange Online: {written}. The room type was not written on-premises, because an Exchange Online step failed: "
            + "the tag is written only once the configuration it names is in place. Re-run after fixing the cause.",
            result.Message, StringComparison.Ordinal);
        Assert.Equal(new RoomTypeOnPremOutcome(RoomTypeOnPremState.NotAttempted, Sent: false, "an Exchange Online step failed", null), result.OnPremRoomType);
        Assert.DoesNotContain(result.Steps, s => s.Stage == ConferenceRoomService.RoomTypeOnPremStage);

        var row = OnPremRow(result, room);
        Assert.Equal("Failed", Field(row, "result"));
        Assert.Equal("NotAttempted", Field(row, ConferenceRoomService.SideStateAuditKey));
        Assert.Equal("False", Field(row, "mutationAttempted"));
    }

    // ---- a type with no mail tip clears the one a previous type left ----

    private Hashtable RoomMailbox => (Hashtable)_h.Mailboxes[Checked.ToString("D")]!;

    [Fact]
    public async Task ATypeWithNoMailTip_OnARoomThatIsNotSynced_SendsTheTagAlone_ThenClearsTheMailTipInACommandOfItsOwn()
    {
        RoomMailbox["MailTip"] = "This is a video conference room.";

        var result = await Apply(new Service(_h), CloudOnly());

        Assert.True(result.Success, result.Message);
        var writes = _h.CallsTo("Set-Mailbox");
        Assert.Equal(2, writes.Count);
        // The tag, alone.
        Assert.Equal("RoomType:Standard", ExchangeWriteHarness.Bound(writes[0], "CustomAttribute9"));
        Assert.False(writes[0].ContainsKey("MailTip"), "the tag's write carried a mail tip");
        // Then the clearing, alone, on the same mailbox.
        Assert.False(writes[1].ContainsKey("CustomAttribute9"), "the clearing carried the tag");
        Assert.True(writes[1].ContainsKey("MailTip"), "the mail tip was not sent");
        Assert.Null(ExchangeWriteHarness.Bound(writes[1], "MailTip"));
        Assert.Equal(Checked.ToString("D"), ExchangeWriteHarness.Bound(writes[1], "Identity"));
        Assert.Null(RoomMailbox["MailTip"]);
        Assert.True(Assert.Single(result.Steps, s => s.Stage == ConferenceRoomService.TagStage).Success);
        Assert.True(Assert.Single(result.Steps, s => s.Stage == ConferenceRoomService.MailTipStage).Success);
        Assert.Equal($"Configured as Standard. The room's mail tip '{VideoTip}', one a room type sets, was cleared.", result.Message);
        Assert.Equal(new RoomMailTipChange(RoomMailTipAction.Clear, VideoTip, null, OnPremises: false), result.MailTip);
    }

    // ---- the mail tip a room already holds: cleared only when a room type sets it, and what became of it is said ----

    private const string VideoTip = "This is a video conference room.";
    private const string HandWritten = "Closed for renovation until March";

    [Fact]
    public async Task ATypeWithNoMailTip_LeavesAMailTipNoRoomTypeSets_InPlace_AndTheResultQuotesIt()
    {
        RoomMailbox["MailTip"] = HandWritten;

        var result = await Apply(new Service(_h), CloudOnly());

        Assert.True(result.Success, result.Message);
        Assert.Equal($"Configured as Standard. The room's mail tip '{HandWritten}' was left in place: it does not match a mail tip the current room-type settings produce.", result.Message);
        var write = Assert.Single(_h.CallsTo("Set-Mailbox"));
        Assert.Equal("RoomType:Standard", ExchangeWriteHarness.Bound(write, "CustomAttribute9"));
        Assert.False(write.ContainsKey("MailTip"), "a mail tip no room type sets was written over");
        Assert.Equal(HandWritten, RoomMailbox["MailTip"]);
        Assert.DoesNotContain(result.Steps, s => s.Stage == ConferenceRoomService.MailTipStage);
        Assert.Equal(new RoomMailTipChange(RoomMailTipAction.Leave, HandWritten, null, OnPremises: false), result.MailTip);
    }

    [Theory]
    [InlineData(RoomType.Video, "none")]
    [InlineData(RoomType.Restricted, "none")]
    [InlineData(RoomType.Restricted, "ADGT")]
    [InlineData(RoomType.Executive, "none")]
    public async Task TheMailTipEachRoomTypeSets_AtEachSite_IsTakenForARoomTypes_AndClearedByATypeWithNone(RoomType setBy, string site)
    {
        // The tip as the type itself writes it, whatever its text is built from - for Restricted and Executive, the
        // text their settings hold, since an empty one gives none.
        SaveSettings(("RestrictedMailTip", "Restricted: book through the coordinators."), ("ExecMailTip", "Executives only."));
        var service = new Service(_h);
        var set = await Apply(service, CloudOnly(), setBy, site);
        Assert.True(set.Success, set.Message);
        var held = ConferenceRoomService.MailTipText(Text(RoomMailbox["MailTip"]));
        Assert.NotNull(held);

        var result = await Apply(service, CloudOnly());

        Assert.True(result.Success, result.Message);
        Assert.Equal($"Configured as Standard. The room's mail tip '{held}', one a room type sets, was cleared.", result.Message);
        Assert.Null(RoomMailbox["MailTip"]);
        Assert.Equal(new RoomMailTipChange(RoomMailTipAction.Clear, held, null, OnPremises: false), result.MailTip);
    }

    // A blank mail tip setting is a choice the help offers, so it is optional: the settings page marks it with no asterisk
    // and the module is configured with it left blank, never saved or saved blank alike.
    [Theory]
    [InlineData("RestrictedMailTip")]
    [InlineData("ExecMailTip")]
    public void AMailTipSetting_IsOptional_AndABlankOneLeavesTheModuleConfigured(string key)
    {
        var fields = new ExchangeAdminWeb.Modules.ModuleCatalog().GetById("ConferenceRooms")!.ConfigFields;
        Assert.False(fields.Single(f => f.Key == key).Required);

        var settings = fields.Where(f => f.Key != "RestrictedMailTip" && f.Key != "ExecMailTip")
            .ToDictionary(f => _h.ModuleConfig.SecretIdKey(f.Key), f => f.Key.Contains("SecretId") ? "31" : "set@contoso.test");
        _h.ModuleConfig.SaveModuleConfig("ConferenceRooms", settings);
        Assert.Null(_h.ModuleConfig.GetValue("ConferenceRooms", key));
        Assert.True(_h.ModuleConfig.IsModuleConfigured("ConferenceRooms"));

        settings[key] = "";
        _h.ModuleConfig.SaveModuleConfig("ConferenceRooms", settings);
        Assert.True(_h.ModuleConfig.IsModuleConfigured("ConferenceRooms"));
    }

    // A Restricted room at the ADGT site gets the site's own mail tip, never the Restricted setting's: with the setting
    // blank and with it holding a text of its own.
    [Theory]
    [InlineData("")]
    [InlineData("Restricted: book through the coordinators.")]
    public async Task ARestrictedRoomAtTheAdgtSite_GetsTheSitesOwnMailTip_WhateverTheRestrictedSettingHolds(string restricted)
    {
        SaveSettings(("ADGTContactEmail", "adgt-admins@contoso.test"), ("RestrictedMailTip", restricted));
        RoomMailbox["MailTip"] = null;

        var result = await Apply(new Service(_h), CloudOnly(), RoomType.Restricted, "ADGT");

        Assert.True(result.Success, result.Message);
        var tips = _h.CallsTo("Set-Mailbox").Where(call => call.ContainsKey("MailTip")).Select(call => Text(call["MailTip"])).ToList();
        Assert.Equal(new[] { "This is a restricted room. Email adgt-admins@contoso.test if you need assistance with booking this room." }, tips);
    }

    [Fact]
    public async Task AMailTipARoomTypeSets_KeptByExchangeInItsHtmlWrapper_IsTakenForARoomTypes_AndCleared()
    {
        RoomMailbox["MailTip"] = $"<html>\n<body>\n{VideoTip}\n</body>\n</html>";

        var result = await Apply(new Service(_h), CloudOnly());

        Assert.True(result.Success, result.Message);
        Assert.Equal($"Configured as Standard. The room's mail tip '{VideoTip}', one a room type sets, was cleared.", result.Message);
        Assert.Null(RoomMailbox["MailTip"]);
    }

    private void SaveSettings(params (string Key, string Value)[] more)
    {
        var settings = ConferenceRoomService.RequiredGroupConfigKeys.ToDictionary(k => k, k => k.ToLowerInvariant() + "@contoso.test");
        foreach (var (key, value) in more)
            settings[key] = value;
        _h.ModuleConfig.SaveModuleConfig("ConferenceRooms", settings);
    }

    [Theory]
    [InlineData("This is a restricted room. Email old-admins@contoso.test for assistance with booking this room.")]
    [InlineData("This is a restricted room. Email old-adgt@contoso.test if you need assistance with booking this room.")]
    [InlineData("This is a restricted room. Email for assistance with booking this room.")]
    [InlineData("Only exec admins may book this room.")]
    public async Task AMailTipOfARoomTypesOwnTemplate_WhateverItsContactAddress_IsTakenForARoomTypes_AndCleared(string held)
    {
        // The settings give other texts now: another contact address in both restricted tips, and an executive tip of
        // the administrator's own in place of the built-in one.
        SaveSettings(("RestrictedContactEmail", "conf-admins@contoso.test"), ("ADGTContactEmail", "adgt-admins@contoso.test"), ("ExecMailTip", "Executives only."));
        RoomMailbox["MailTip"] = held;

        var result = await Apply(new Service(_h), CloudOnly());

        Assert.True(result.Success, result.Message);
        Assert.Equal($"Configured as Standard. The room's mail tip '{held}', one a room type sets, was cleared.", result.Message);
        Assert.Null(RoomMailbox["MailTip"]);
    }

    [Theory]
    [InlineData("This is a restricted room. Call 555-0100 for assistance with booking this room.")]
    [InlineData("This is a restricted room. Email admins@contoso.test for help.")]
    [InlineData("This is a restricted room. Emailadmins@contoso.testfor assistance with booking this room.")]
    public async Task AMailTipThatOnlyResemblesATemplate_IsLeftInPlace(string held)
    {
        RoomMailbox["MailTip"] = held;

        var result = await Apply(new Service(_h), CloudOnly());

        Assert.True(result.Success, result.Message);
        Assert.Equal($"Configured as Standard. The room's mail tip '{held}' was left in place: it does not match a mail tip the current room-type settings produce.", result.Message);
        Assert.Equal(held, Text(RoomMailbox["MailTip"]));
    }

    [Fact]
    public async Task AMailTipThatWasWhollyASettingsText_ChangedSince_CannotBeRecognised_AndIsLeft_SayingWhatIsTrue()
    {
        // The executive tip is the administrator's own text, set on a room; the setting is then given another text.
        SaveSettings(("ExecMailTip", "Executive floor only."));
        var service = new Service(_h);
        Assert.True((await Apply(service, CloudOnly(), RoomType.Executive)).Success);
        var held = Text(RoomMailbox["MailTip"]);
        Assert.Equal("Executive floor only.", held);
        SaveSettings(("ExecMailTip", "Executives only."));

        var result = await Apply(service, CloudOnly());

        Assert.True(result.Success, result.Message);
        Assert.Equal($"Configured as Standard. The room's mail tip '{held}' was left in place: it does not match a mail tip the current room-type settings produce.", result.Message);
        Assert.Equal(held, Text(RoomMailbox["MailTip"]));
    }

    [Fact]
    public async Task ATypeWhoseMailTipIsStoredBlank_IsATypeWithNoMailTip_AndWritesNoEmptyTipOverTheRooms()
    {
        var settings = ConferenceRoomService.RequiredGroupConfigKeys.ToDictionary(k => k, k => k.ToLowerInvariant() + "@contoso.test");
        settings["ExecMailTip"] = "";
        _h.ModuleConfig.SaveModuleConfig("ConferenceRooms", settings);
        Assert.Equal("", _h.ModuleConfig.GetValue("ConferenceRooms", "ExecMailTip"));
        RoomMailbox["MailTip"] = HandWritten;

        var result = await Apply(new Service(_h), CloudOnly(), RoomType.Executive);

        Assert.True(result.Success, result.Message);
        Assert.Equal($"Configured as Executive. The room's mail tip '{HandWritten}' was left in place: it does not match a mail tip the current room-type settings produce.", result.Message);
        var write = Assert.Single(_h.CallsTo("Set-Mailbox"));
        Assert.False(write.ContainsKey("MailTip"), "an empty mail tip was written over the room's own");
        Assert.Equal(HandWritten, RoomMailbox["MailTip"]);
        Assert.True(Assert.Single(result.Steps, s => s.Stage == ConferenceRoomService.TagStage).Success);
    }

    // The settings page's help for a type's mail tip setting says what a blank one does, and it is what the apply does:
    // an empty setting - never saved or saved blank alike - gives rooms of the type no mail tip, and one with text gives that text.
    [Theory]
    [InlineData("RestrictedMailTip", RoomType.Restricted)]
    [InlineData("ExecMailTip", RoomType.Executive)]
    public async Task AMailTipSettingsHelp_SaysABlankOneGivesNoMailTip_AsTheApplyDoes(string key, RoomType type)
    {
        var help = new ExchangeAdminWeb.Modules.ModuleCatalog().GetById("ConferenceRooms")!.ConfigFields.Single(f => f.Key == key).Description;
        Assert.Contains("leave it blank and", help, StringComparison.Ordinal);
        Assert.EndsWith("get no mail tip.", help, StringComparison.Ordinal);
        Assert.DoesNotContain("default", help, StringComparison.OrdinalIgnoreCase);

        var settings = ConferenceRoomService.RequiredGroupConfigKeys.ToDictionary(k => k, k => k.ToLowerInvariant() + "@contoso.test");
        settings["RestrictedContactEmail"] = "conf-admins@contoso.test";
        _h.ModuleConfig.SaveModuleConfig("ConferenceRooms", settings);
        Assert.Null(_h.ModuleConfig.GetValue("ConferenceRooms", key));
        foreach (var saved in new string?[] { null, "", "Book through the coordinators." })
        {
            if (saved is not null)
            {
                settings[key] = saved;
                _h.ModuleConfig.SaveModuleConfig("ConferenceRooms", settings);
            }
            RoomMailbox["MailTip"] = null;
            var before = _h.CallsTo("Set-Mailbox").Count;

            var result = await Apply(new Service(_h), CloudOnly(), type);

            Assert.True(result.Success, result.Message);
            var tips = _h.CallsTo("Set-Mailbox").Skip(before).Where(call => call.ContainsKey("MailTip")).Select(call => Text(call["MailTip"])).ToList();
            if (string.IsNullOrEmpty(saved))
            {
                Assert.Empty(tips);
                Assert.Null(RoomMailbox["MailTip"]);
            }
            else
            {
                Assert.Equal(new[] { saved }, tips);
            }
        }
    }

    // The texts the module once gave these two types when their setting was never saved are still a room type's: a
    // re-apply with the setting empty clears such a tip and says so, as for any room type's tip it does not set.
    [Theory]
    [InlineData(RoomType.Executive, "Only exec admins may book this room.")]
    [InlineData(RoomType.Restricted, "This is a restricted room. Email conf-admins@contoso.test for assistance with booking this room.")]
    public async Task ATypesOldBuiltInMailTip_IsStillRecognised_AndAReApplyWithTheSettingEmpty_ClearsIt(RoomType type, string held)
    {
        var settings = ConferenceRoomService.RequiredGroupConfigKeys.ToDictionary(k => k, k => k.ToLowerInvariant() + "@contoso.test");
        settings["RestrictedContactEmail"] = "other-admins@contoso.test";
        _h.ModuleConfig.SaveModuleConfig("ConferenceRooms", settings);
        RoomMailbox["MailTip"] = held;

        var result = await Apply(new Service(_h), CloudOnly(), type);

        Assert.True(result.Success, result.Message);
        Assert.Equal($"Configured as {type}. The room's mail tip '{held}', one a room type sets, was cleared.", result.Message);
        Assert.Null(RoomMailbox["MailTip"]);
    }

    [Fact]
    public async Task ATypeWithAMailTip_SetOverADifferentOne_NamesTheReplacement()
    {
        RoomMailbox["MailTip"] = HandWritten;

        var result = await Apply(new Service(_h), CloudOnly(), RoomType.Video);

        Assert.True(result.Success, result.Message);
        Assert.Equal($"Configured as Video. The room's mail tip '{HandWritten}' was replaced with '{VideoTip}'.", result.Message);
        var write = Assert.Single(_h.CallsTo("Set-Mailbox"));
        Assert.Equal(VideoTip, Text(ExchangeWriteHarness.Bound(write, "MailTip")));
        Assert.Equal(VideoTip, Text(RoomMailbox["MailTip"]));
        Assert.Equal(new RoomMailTipChange(RoomMailTipAction.Replace, HandWritten, VideoTip, OnPremises: false), result.MailTip);
    }

    [Theory]
    [InlineData(null)]
    [InlineData(VideoTip)]
    public async Task ATypeWithAMailTip_OnARoomThatHoldsNone_OrThatTip_SaysNothingOfAReplacement(string? held)
    {
        RoomMailbox["MailTip"] = held;

        var result = await Apply(new Service(_h), CloudOnly(), RoomType.Video);

        Assert.True(result.Success, result.Message);
        Assert.Equal("Configured as Video.", result.Message);
        Assert.Equal(new RoomMailTipChange(RoomMailTipAction.Set, held, VideoTip, OnPremises: false), result.MailTip);
    }

    [Fact]
    public async Task AReplacementExchangeOnlineRefuses_IsNotSaidToHaveBeenMade()
    {
        RoomMailbox["MailTip"] = HandWritten;
        _h.Refusals["Set-Mailbox"] = "The mailbox is locked for changes.";

        var result = await Apply(new Service(_h), CloudOnly(), RoomType.Video);

        Assert.False(result.Success);
        Assert.Equal(
            $"Partially configured as Video. 1 step(s) failed: {ConferenceRoomService.TagAndMailTipStage}. "
            + "Written in Exchange Online: the booking policy, the calendar permissions, the time zone, the working hours.",
            result.Message);
        Assert.Equal(HandWritten, RoomMailbox["MailTip"]);
    }

    [Fact]
    public async Task AnApplyThatStopsAfterTheMailTipWasReplaced_StillNamesTheReplacement()
    {
        RoomMailbox["MailTip"] = HandWritten;
        _h.Failures["Set-MailboxRegionalConfiguration"] = ExchangeWriteHarness.Refused("The regional settings could not be saved.");

        var result = await Apply(new Service(_h), CloudOnly(), RoomType.Video);

        Assert.False(result.Success);
        Assert.True(result.Partial);
        Assert.EndsWith(
            $" Not written: the time zone. Not attempted: the working hours. The room's mail tip '{HandWritten}' was replaced with '{VideoTip}'. Re-run after fixing the cause.",
            result.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ATypeWithNoMailTip_OnARoomWhoseMailTipWasNotReported_ClearsNothing_AndIsNotASuccess()
    {
        RoomMailbox.Remove("MailTip");

        var result = await Apply(new Service(_h), CloudOnly());

        // Whose the tip is cannot be told, so none is cleared; and the room may still hold one, so the apply is partial.
        Assert.False(result.Success);
        Assert.True(result.Partial);
        Assert.False(result.Undetermined);
        Assert.Equal(
            $"Partially configured as Standard. 1 step(s) failed: {ConferenceRoomService.MailTipStage}. "
            + "Written in Exchange Online: the booking policy, the room type tag, the calendar permissions, the time zone, the working hours.",
            result.Message);
        var write = Assert.Single(_h.CallsTo("Set-Mailbox"));
        Assert.False(write.ContainsKey("MailTip"), "a mail tip that was not reported was cleared");
        var step = Assert.Single(result.Steps, s => s.Stage == ConferenceRoomService.MailTipStage);
        Assert.False(step.Success);
        Assert.Equal("Exchange Online did not report whether the room holds a mail tip, so none was cleared: only a mail tip a room type sets is cleared.", step.Error);
        Assert.Equal(new RoomMailTipChange(RoomMailTipAction.NotRead, null, null, OnPremises: false), result.MailTip);
    }

    // A mail tip that could not be checked is recorded as not attempted when that is known, so a later write whose reply
    // is lost does not drop it from the record; and with it beside the unanswered write, the apply is PARTIAL - NOT
    // CONFIRMED, not NOT CONFIRMED.
    [Fact]
    public async Task AMailTipNotChecked_ThenAWriteWhoseReplyIsLost_KeepsTheMailTipAsNotAttempted()
    {
        RoomMailbox.Remove("MailTip");
        _h.Failures["Set-MailboxCalendarConfiguration"] = AnswerLost();

        var result = await Apply(new Service(_h), CloudOnly());

        Assert.True(result.Undetermined);
        Assert.Contains("the mail tip", result.Tally!.NotAttempted);
        Assert.Equal(["the working hours"], result.Tally.NotConfirmed);
        Assert.Equal(ConferenceRoomService.PartialNotConfirmedNotice, ConferenceRoomService.NoticeState(result));
    }

    // The subject comes from every recorded outcome: written, a write not answered and a write never sent is PARTIAL - NOT
    // CONFIRMED; plain NOT CONFIRMED is only for an apply whose unanswered write is the one thing not done.
    [Theory]
    [InlineData("Set-MailboxRegionalConfiguration", "PARTIAL - NOT CONFIRMED")]
    [InlineData("Set-MailboxCalendarConfiguration", null)]
    public async Task AStopAtAnUnansweredWrite_IsNotConfirmedAlone_OnlyWhenNothingElseIsNotDone(string lost, string? stated)
    {
        _h.Failures[lost] = AnswerLost();

        var result = await Apply(new Service(_h), CloudOnly());

        Assert.True(result.Undetermined);
        Assert.Equal(stated, ConferenceRoomService.NoticeState(result)?.Label);
    }

    // ---- what the Type CSV preview says will happen to a room's mail tip: what the apply then does ----

    [Theory]
    [InlineData(RoomType.Video, null, true, false, "Set: This is a video conference room.")]
    [InlineData(RoomType.Video, VideoTip, true, false, "Set (the room already holds it): This is a video conference room.")]
    [InlineData(RoomType.Video, HandWritten, true, false, "Replaced: 'Closed for renovation until March' with 'This is a video conference room.'")]
    [InlineData(RoomType.Standard, VideoTip, true, false, "Cleared: 'This is a video conference room.'")]
    [InlineData(RoomType.Standard, HandWritten, true, false, "Left in place: 'Closed for renovation until March' (does not match a mail tip the current room-type settings produce)")]
    [InlineData(RoomType.Standard, null, true, false, "None: the type has no mail tip and the room holds none")]
    [InlineData(RoomType.Standard, null, false, false, "Not cleared: the room's mail tip was not reported")]
    [InlineData(RoomType.Standard, VideoTip, true, true,
        "Cleared: 'This is a video conference room.' - as Exchange Online shows the room's mail tip; the apply decides from the one on-premises")]
    public void ThePreviewSaysForARow_WhatWillHappenToTheRoomsMailTip(RoomType type, string? held, bool reported, bool synced, string said)
    {
        var room = new RoomInfo { Email = "room1@contoso.test", MailTip = held, MailTipReported = reported, Synced = synced };

        var row = new Service(_h).BuildTypePreview("room1@contoso.test", "Room 1", type, "GMT Standard Time", "none", "", false, room);

        Assert.Equal(said, row.MailTipAction);
    }

    [Theory]
    [InlineData(RoomType.Video)]
    [InlineData(RoomType.Standard)]
    public void ThePreviewOfARoomWhoseSyncStateWasNotRead_PlansNothingForItsMailTip_AndSaysTheApplyWillRefuseTheRow(RoomType type)
    {
        // Exchange Online did not say whether the room is synchronized from on-premises: the apply refuses such a room,
        // so the preview does not plan it as a room that is not synced.
        var room = new RoomInfo { Email = "room1@contoso.test", MailTip = HandWritten, MailTipReported = true, Synced = null };

        var row = new Service(_h).BuildTypePreview("room1@contoso.test", "Room 1", type, "GMT Standard Time", "none", "", false, room);

        Assert.Equal("Not known: whether the room is synchronized from on-premises was not read", row.MailTipAction);
        Assert.Contains(
            "Whether the room is synchronized from on-premises was not read, so where its room type and mail tip would be written is not known: the apply will refuse this row.",
            row.Warnings);
    }

    [Fact]
    public void ThePreviewOfARowWhoseRoomWasNotRead_ShowsTheTypesOwnMailTip()
    {
        var row = new Service(_h).BuildTypePreview("ghost@contoso.test", "", RoomType.Video, "GMT Standard Time", "none", "", false);

        Assert.Equal(VideoTip, row.MailTipAction);
        Assert.Equal(VideoTip, row.MailTip);
    }

    [Theory]
    [InlineData(HandWritten, true, HandWritten)]
    [InlineData("<html>\n<body>\nClosed for renovation until March\n</body>\n</html>", true, HandWritten)]
    [InlineData(null, true, null)]
    [InlineData(null, false, null)]
    public async Task TheRoomReadThePreviewIsBuiltFrom_CarriesTheRoomsMailTip_AndWhetherItWasReported(string? held, bool reported, string? read)
    {
        if (reported)
            RoomMailbox["MailTip"] = held;
        else
            RoomMailbox.Remove("MailTip");

        var room = await new Service(_h).GetRoomInfoAsync("room1@contoso.test");

        Assert.NotNull(room);
        Assert.Equal(read, room.MailTip);
        Assert.Equal(reported, room.MailTipReported);
    }

    [Fact]
    public async Task ATypeWithNoMailTip_OnARoomThatHoldsNone_SendsTheTagAlone_AndNoClearing()
    {
        var result = await Apply(new Service(_h), CloudOnly());

        Assert.True(result.Success, result.Message);
        Assert.Equal("Configured as Standard.", result.Message);
        var write = Assert.Single(_h.CallsTo("Set-Mailbox"));
        Assert.Equal("RoomType:Standard", ExchangeWriteHarness.Bound(write, "CustomAttribute9"));
        Assert.False(write.ContainsKey("MailTip"), "a mail tip was sent for a room that holds none");
        Assert.DoesNotContain(result.Steps, s => s.Stage == ConferenceRoomService.MailTipStage);
    }

    [Fact]
    public async Task AClearingExchangeOnlineRefuses_FailsTheClearingAlone_AndTheTagStaysWritten()
    {
        RoomMailbox["MailTip"] = "This is a video conference room.";
        // Exchange Online takes the tag's write and refuses the clearing that follows it.
        _h.AtCall = command =>
        {
            if (command == "Set-Mailbox" && _h.CallsTo("Set-Mailbox").Count == 2)
                throw ExchangeWriteHarness.Thrown(ExchangeWriteHarness.Refused("The mail tip could not be cleared."));
        };

        var result = await Apply(new Service(_h), CloudOnly());

        Assert.False(result.Success);
        Assert.True(result.Partial);
        Assert.False(result.Undetermined);
        Assert.Equal(
            $"Partially configured as Standard. 1 step(s) failed: {ConferenceRoomService.MailTipStage}. "
            + "Written in Exchange Online: the booking policy, the room type tag, the calendar permissions, the time zone, the working hours.",
            result.Message);
        Assert.True(Assert.Single(result.Steps, s => s.Stage == ConferenceRoomService.TagStage).Success);
        var clearing = Assert.Single(result.Steps, s => s.Stage == ConferenceRoomService.MailTipStage);
        Assert.False(clearing.Success);
        Assert.StartsWith("The room's mail tip was not cleared: ", clearing.Error, StringComparison.Ordinal);
        Assert.Contains("The mail tip could not be cleared.", clearing.Error, StringComparison.Ordinal);
        Assert.Equal("This is a video conference room.", RoomMailbox["MailTip"]);
    }

    [Fact]
    public async Task ATypeWithNoMailTip_OnASyncedRoomThatHoldsOneInExchangeOnly_SendsNothingToExchangeOnline_AndTheOnPremisesWriteIsTheTagAlone()
    {
        // What Exchange Online shows of a synced room's mail tip is the directory's copy: the tip is read, and cleared,
        // on-premises (ConferenceRoomMailTipOnPremTests). Here on-premises Exchange holds none, so nothing is cleared.
        RoomMailbox["MailTip"] = "This is a video conference room.";

        var result = await Apply(new Service(_h), Synced());

        Assert.True(result.Success, result.Message);
        Assert.Equal($"Configured as Standard. {SyncNote}", result.Message);
        Assert.Empty(_h.CallsTo("Set-Mailbox"));
        Assert.Empty(_h.CallsTo("Set-RemoteMailbox"));
        Assert.Equal([Tag], Replace(Assert.Single(_h.CallsTo("Set-ADUser"))).Keys.Cast<object>().Select(k => k.ToString()));
    }

    // ---- the read before the write, the write and the read-back are asked of one domain controller ----

    [Fact]
    public async Task TheTagsWrite_AndItsReadBack_GoToTheOneControllerLocatedForTheObjectsDomain_AndTheResultNamesIt()
    {
        // A read-back sent to the domain's name is answered here by a controller the write has not reached. The apply asks
        // the controller that took the write, so it reads the tag back and succeeds, naming that controller.
        _h.DomainControllers[RoomDomain] = "dc7.contoso.test";
        _h.DomainNameReadsLag = true;

        var result = await Apply(new Service(_h), Synced());

        Assert.True(result.Success, result.Message);
        Assert.Equal("Configured as Standard. The room type was written on-premises, read back from dc7.contoso.test, and will show in Exchange Online after the organization's next directory synchronization, where there is one.", result.Message);
        var located = Assert.Single(_h.CallsTo("Get-ADDomainController"));
        Assert.Equal(RoomDomain, ExchangeWriteHarness.Bound(located, "DomainName"));
        Assert.Equal("ADWS", ExchangeWriteHarness.Bound(located, "Service"));
        Assert.True(located.ContainsKey("Discover") && located.ContainsKey("Writable"));
        var calls = AllCalls;
        var after = calls.Skip(calls.IndexOf(located) + 1).Where(c => (string)c["__Command"]! is "Get-ADUser" or "Set-ADUser").ToList();
        Assert.Equal(4, after.Count); // the read through the controller; then, after Exchange Online, the object read, the write and the read-back
        Assert.All(after, c => Assert.Equal("dc7.contoso.test", ExchangeWriteHarness.Bound(c, "Server")));
        Assert.True(calls.IndexOf(located) < IndexOf("Set-CalendarProcessing"), "the controller is located before the first Exchange Online write");
    }

    [Theory]
    [InlineData("fails")]
    [InlineData("names none")]
    public async Task WhenNoControllerOfTheObjectsDomainCanBeLocated_ASyncedRoomIsRefused_BeforeAnyWrite(string locator)
    {
        if (locator == "fails")
            _h.Failures["Get-ADDomainController"] = "The locator is unavailable.";
        else
            _h.DomainControllers[RoomDomain] = null;

        var result = await Apply(new Service(_h), Synced());

        AssertRefusedBeforeAnyWrite(result);
        Assert.Equal(
            $"The room type could not be written for '{Typed}': its AD object {CheckedObject} is written through one domain controller of {RoomDomain}, "
            + $"the domain its distinguished name names, and none could be located: {(locator == "fails" ? "The locator is unavailable." : "the locator named no domain controller.")} Nothing was written.",
            result.Message);
        Assert.DoesNotContain(_h.CallsTo("Get-ADUser"), c => ExchangeWriteHarness.Bound(c, "Server") is not null);
    }

    [Fact]
    public async Task AControllerThatStopsAnsweringAfterTheWrite_LeavesTheOutcomeNotKnown_AndTheDomainNameIsNotAskedInItsPlace()
    {
        _h.AttributeReadBackFailure = "The server is not operational.";

        var result = await Apply(new Service(_h), Synced());

        Assert.True(result.Undetermined);
        Assert.Contains($"reading {Tag} back from {RoomController} failed: ", result.Message, StringComparison.Ordinal);
        Assert.Contains("The server is not operational.", result.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(AllCalls, c => RoomDomain.Equals(ExchangeWriteHarness.Bound(c, "Server")));
    }

    // ---- the locator's answer is read whichever shape its HostName has ----

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TheLocatorsHostName_IsReadWhetherItAnswersACollectionOrAString(bool asString)
    {
        // The real discovery answers HostName as a collection holding the name; a plain string is read as well.
        _h.DomainControllers[RoomDomain] = "dc7.contoso.test";
        _h.DomainControllerHostNameAsString = asString;

        var result = await Apply(new Service(_h), Synced());

        Assert.True(result.Success, result.Message);
        Assert.Equal("dc7.contoso.test", ExchangeWriteHarness.Bound(Assert.Single(_h.CallsTo("Set-ADUser")), "Server"));
        using var rs = _h.OpenDirectoryRunspace();
        using var ps = PowerShell.Create();
        ps.Runspace = rs;
        var hostName = ps.AddCommand("Get-ADDomainController").AddParameter("Discover").AddParameter("DomainName", RoomDomain).Invoke().Single().Properties["HostName"].Value;
        Assert.Equal(asString, (hostName is PSObject wrapped ? wrapped.BaseObject : hostName) is string);
    }

    // ---- a located controller that cannot be used is replaced once, before any write, by a freshly discovered one ----

    private const string Unreachable = "Unable to contact the server.";
    private const string Rediscovered = "dc2.contoso.test";

    [Theory]
    [InlineData("unreachable")]
    [InlineData("read-only")]
    [InlineData("RootDSE unreadable")]
    public async Task ALocatedControllerThatCannotBeUsed_IsReplacedOnceByAFreshlyDiscoveredDifferentOne_AndEverythingGoesThroughThatOne(string why)
    {
        switch (why)
        {
            case "unreachable": _h.DirectoryServerFailures[RoomController] = Unreachable; break;
            case "read-only": _h.ReadOnlyDomainControllers.Add(RoomController); break;
            default:
                _h.AtCall = command =>
                {
                    // The first controller's RootDSE cannot be read; the one discovered afresh answers.
                    if (command == "Get-ADRootDSE" && Locates.Count == 1)
                        throw new InvalidOperationException("The RootDSE could not be read.");
                };
                break;
        }
        _h.RediscoveredDomainControllers[RoomDomain] = Rediscovered;

        var result = await Apply(new Service(_h), Synced());

        Assert.True(result.Success, result.Message);
        Assert.Equal($"Configured as Standard. The room type was written on-premises, read back from {Rediscovered}, and will show in Exchange Online after the organization's next directory synchronization, where there is one.", result.Message);
        Assert.Equal(2, Locates.Count);
        Assert.False(Locates[0].ContainsKey("ForceDiscover"));
        Assert.True(Locates[1].ContainsKey("ForceDiscover") && Locates[1].ContainsKey("Writable"));
        Assert.Equal(RoomDomain, ExchangeWriteHarness.Bound(Locates[1], "DomainName"));
        var calls = AllCalls;
        Assert.True(calls.IndexOf(Locates[1]) < IndexOf("Set-CalendarProcessing"), "the controller is replaced before the first write");
        var after = calls.Skip(calls.IndexOf(Locates[1]) + 1).Where(c => (string)c["__Command"]! is "Get-ADUser" or "Set-ADUser" or "Get-ADRootDSE").ToList();
        Assert.All(after, c => Assert.Equal(Rediscovered, ExchangeWriteHarness.Bound(c, "Server")));
        Assert.Equal(Rediscovered, ExchangeWriteHarness.Bound(Assert.Single(_h.CallsTo("Set-ADUser")), "Server"));
        Assert.Equal("RoomType:Standard", Text(RoomObject[Tag]));
    }

    [Theory]
    [InlineData("the same one", " A fresh discovery named no other domain controller of contoso.test. Nothing was written.")]
    [InlineData("none", " A fresh discovery named no other domain controller of contoso.test: the locator named no domain controller. Nothing was written.")]
    [InlineData("another that fails too", " dc2.contoso.test, freshly discovered in its place, was tried once and could not be read there: Unable to contact the server. Nothing was written.")]
    public async Task WhenTheFreshDiscoveryGivesNoControllerThatCanBeUsed_TheRoomIsRefused_BeforeAnyWrite_NamingEach(string rediscovery, string ending)
    {
        _h.DirectoryServerFailures[RoomController] = Unreachable;
        if (rediscovery == "none")
            _h.RediscoveredDomainControllers[RoomDomain] = null;
        if (rediscovery == "another that fails too")
        {
            _h.RediscoveredDomainControllers[RoomDomain] = Rediscovered;
            _h.DirectoryServerFailures[Rediscovered] = Unreachable;
        }

        var result = await Apply(new Service(_h), Synced());

        AssertRefusedBeforeAnyWrite(result);
        Assert.Equal(
            $"The room type could not be written for '{Typed}': its AD object {CheckedObject} is written through {RoomController}, a domain controller of {RoomDomain}, "
            + $"the domain its distinguished name names, and could not be read there: {Unreachable}{ending}",
            result.Message);
        Assert.Equal(2, Locates.Count);
        Assert.True(Locates[1].ContainsKey("ForceDiscover"));
    }

    [Fact]
    public async Task AReadOnlyControllerWithNoOtherToReplaceIt_RefusesTheRoom_SayingItTakesNoWrite()
    {
        _h.ReadOnlyDomainControllers.Add(RoomController);

        var result = await Apply(new Service(_h), Synced());

        AssertRefusedBeforeAnyWrite(result);
        Assert.Equal(
            $"The room type could not be written for '{Typed}': its AD object {CheckedObject} is written through {RoomController}, a domain controller of {RoomDomain}, "
            + "the domain its distinguished name names, and reports itself a read-only domain controller, which takes no write. "
            + $"A fresh discovery named no other domain controller of {RoomDomain}. Nothing was written.",
            result.Message);
        var rootDse = Assert.Single(_h.CallsTo("Get-ADRootDSE"));
        Assert.Equal(RoomController, ExchangeWriteHarness.Bound(rootDse, "Server"));
    }

    [Fact]
    public async Task AControllerThatStopsAnsweringOnceTheWriteWasSent_IsNeverReplaced()
    {
        _h.AttributeReadBackFailure = "The server is not operational.";
        _h.RediscoveredDomainControllers[RoomDomain] = Rediscovered;

        var result = await Apply(new Service(_h), Synced());

        Assert.True(result.Undetermined);
        Assert.Single(Locates);
        Assert.DoesNotContain(AllCalls, c => Rediscovered.Equals(ExchangeWriteHarness.Bound(c, "Server")));
    }

    // ---- a room account in another domain of the forest is found through the forest's catalog, and written in its own domain ----

    private const string OtherDomain = "fabrikam.test";
    private static readonly string OtherDomainController = ExchangeWriteHarness.DomainController(OtherDomain);

    private void TheRoomAccountLivesInTheForestsOtherDomain() =>
        RoomObject["DistinguishedName"] = "CN=Room 1,OU=Rooms," + ExchangeWriteHarness.OtherDirectoryDomainDn;

    [Fact]
    public async Task ARoomAccountInAnotherDomainOfTheForest_IsFoundThroughTheForestsCatalog_AndWrittenThroughAControllerOfItsOwnDomain()
    {
        TheRoomAccountLivesInTheForestsOtherDomain();

        var result = await Apply(new Service(_h), Synced());

        Assert.True(result.Success, result.Message);
        Assert.Equal($"Configured as Standard. The room type was written on-premises, read back from {OtherDomainController}, and will show in Exchange Online after the organization's next directory synchronization, where there is one.", result.Message);
        var reads = _h.CallsTo("Get-ADUser");
        Assert.All(reads, c => Assert.Equal(CheckedObject, ExchangeWriteHarness.Bound(c, "Identity")));
        // The default domain is asked first and does not hold it; the forest's own catalog finds it; from then on one
        // controller of the domain its distinguished name names is asked, and written.
        Assert.Null(ExchangeWriteHarness.Bound(reads[0], "Server"));
        Assert.Equal(ExchangeWriteHarness.GlobalCatalogEndpoint, ExchangeWriteHarness.Bound(reads[1], "Server"));
        Assert.All(reads.Skip(2), c => Assert.Equal(OtherDomainController, ExchangeWriteHarness.Bound(c, "Server")));
        Assert.Equal(OtherDomain, ExchangeWriteHarness.Bound(Assert.Single(Locates), "DomainName"));
        Assert.Equal(OtherDomainController, ExchangeWriteHarness.Bound(Assert.Single(_h.CallsTo("Set-ADUser")), "Server"));
        Assert.Equal("RoomType:Standard", Text(RoomObject[Tag]));
        Assert.True(IndexOf("Get-ADForest") < IndexOf("Set-CalendarProcessing"), "the object is found before the first write");
    }

    [Theory]
    [InlineData("no domain of the forest holds it")]
    [InlineData("the forest reports no catalog")]
    public async Task ARoomAccountTheForestCannotBeAskedFor_OrDoesNotHold_IsRefused_BeforeAnyWrite_InBothReadsWords(string why)
    {
        if (why == "the forest reports no catalog")
        {
            TheRoomAccountLivesInTheForestsOtherDomain();
            _h.GlobalCatalogs.Clear();
        }
        else
        {
            _h.DirectoryObjects.Remove(CheckedObject);
        }

        var result = await Apply(new Service(_h), Synced());

        AssertRefusedBeforeAnyWrite(result);
        var notHere = $"Cannot find an object with identity: '{CheckedObject}'.";
        Assert.Equal(
            $"The room type could not be validated before writing on the AD object {CheckedObject}: reading the AD object failed: {notHere} "
            + (why == "the forest reports no catalog"
                ? "It could not be looked for in the forest's other domains: the forest's global catalog could not be resolved (the forest reported no global catalog)."
                : $"Looked for in the forest's other domains through the global catalog {ExchangeWriteHarness.GlobalCatalogEndpoint}, it could not be read there either: {notHere}")
            + " Nothing was written.",
            result.Message);
        Assert.Empty(Locates);
    }

    // ---- rule 3: what is knowable beforehand refuses before the first write ----

    private void AssertRefusedBeforeAnyWrite(RoomOperationResult result)
    {
        Assert.False(result.Success);
        Assert.False(result.Partial);
        Assert.False(result.Undetermined);
        Assert.EndsWith(" Nothing was written.", result.Message, StringComparison.Ordinal);
        Assert.Equal(ConferenceRoomService.OnPremPreflightRefusalStep, result.RefusedBeforeWrite);
        Assert.Null(result.OnPremRoomType);
        Assert.Null(result.WrittenDirectoryObject);
        Assert.Empty(_h.Writes);
        var step = Assert.Single(result.Steps);
        Assert.Equal("Room type on-premises preflight", step.Stage);
        Assert.False(step.Success);
        Assert.Equal(result.Message, step.Error);
    }

    [Fact]
    public async Task WithoutTheModulesAdCredential_ASyncedRoomIsRefused_BeforeAnyWrite()
    {
        var service = new Service(_h) { NoCredential = true };

        var result = await Apply(service, Synced());

        AssertRefusedBeforeAnyWrite(result);
        Assert.Equal("On-prem AD credential is not configured for Conference Rooms (set the AD Delinea Secret ID in Module Config). The room type could not be written. Nothing was written.", result.Message);
        Assert.Equal(1, service.CredentialRequests);
        Assert.Equal(0, service.DirectoryRunspaces);
    }

    [Fact]
    public async Task ASyncedRoomWithNoValidatedAdObject_IsRefused_BeforeAnyWrite()
    {
        var service = new Service(_h);

        var result = await Apply(service, Synced(directoryObject: null));

        AssertRefusedBeforeAnyWrite(result);
        Assert.Equal($"'{Typed}' is synchronized from on-premises, but no on-premises Active Directory object was validated for it, so the room type cannot be written there. Nothing was written.", result.Message);
        Assert.Equal(0, service.CredentialRequests);
    }

    [Fact]
    public async Task ASyncedRoomWhoseAdObjectCannotBeRead_IsRefused_BeforeAnyWrite()
    {
        _h.DirectoryObjects.Remove(CheckedObject);

        var result = await Apply(new Service(_h), Synced());

        AssertRefusedBeforeAnyWrite(result);
        Assert.StartsWith($"The room type could not be validated before writing on the AD object {CheckedObject}: reading the AD object failed: ", result.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ASyncedRoomWhoseObjectGuidAnotherObjectAnswers_IsRefused_BeforeAnyWrite()
    {
        _h.ObjectReadAnswersAs = Another;

        var result = await Apply(new Service(_h), Synced());

        AssertRefusedBeforeAnyWrite(result);
        Assert.Equal($"Active Directory answered {CheckedObject} with a different object ({Another}). Nothing was written.", result.Message);
    }

    [Fact]
    public async Task ASyncedRoomWhoseObjectCannotBeReadThroughTheWritesServer_IsRefused_BeforeAnyWrite()
    {
        _h.DirectoryServerFailures[RoomController] = "Unable to contact the server.";

        var result = await Apply(new Service(_h), Synced());

        AssertRefusedBeforeAnyWrite(result);
        Assert.StartsWith($"The room type could not be written for '{Typed}': its AD object {CheckedObject} is written through {RoomController}, a domain controller of {RoomDomain}, the domain its distinguished name names, and could not be read there: ", result.Message, StringComparison.Ordinal);
        Assert.Contains("Unable to contact the server.", result.Message, StringComparison.Ordinal);
    }

    // ---- rule 4: each side is told by name; no blanket success; no on-premises write after a failed Exchange Online run ----

    [Fact]
    public async Task WhenTheExchangeOnlineChangesDoNotComplete_TheOnPremisesSideIsNotStarted_AndTheMessageSaysSo()
    {
        _h.Failures["Set-CalendarProcessing"] = ExchangeWriteHarness.Refused("The calendar settings could not be saved.");

        var result = await Apply(new Service(_h), Synced());

        Assert.False(result.Success);
        Assert.Empty(_h.CallsTo("Set-ADUser"));
        Assert.Contains("The calendar settings could not be saved.", result.Message, StringComparison.Ordinal);
        Assert.EndsWith(" The room type was not written on-premises, because the Exchange Online changes did not complete. Re-run after fixing the cause.", result.Message, StringComparison.Ordinal);
        Assert.Equal(new RoomTypeOnPremOutcome(RoomTypeOnPremState.NotAttempted, Sent: false, "the Exchange Online changes did not complete", null), result.OnPremRoomType);
        Assert.Null(result.WrittenDirectoryObject);
    }

    // ---- rule 5: the on-premises side's own audit row ----

    private JsonElement OnPremRow(RoomOperationResult result, ValidatedMailbox room)
    {
        ConferenceRoomService.LogOnPremRoomType(_h.Audit, @"CONTOSO\operator", "10.0.0.9", "ConferenceRooms_SetType", Typed, "INC1", room, result,
            new Dictionary<string, object?> { ["roomType"] = "Standard" });
        // The tag's row: an apply with a mail tip to write on-premises has a second, the mail tip's.
        var row = Assert.Single(_h.AuditRows(), r => r.TryGetProperty(ConferenceRoomService.SideWriteAuditKey, out var write)
            && write.GetString() == ConferenceRoomService.RoomTypeSideWrite);
        Assert.Equal(ConferenceRoomService.OnPremisesSide, row.GetProperty(ConferenceRoomService.SideAuditKey).GetString());
        Assert.Equal("ConferenceRooms_SetType", row.GetProperty("action").GetString());
        Assert.Equal(Typed, row.GetProperty("target").GetString());
        Assert.Equal("INC1", row.GetProperty("ticket").GetString());
        Assert.Equal(Checked.ToString("D"), row.GetProperty(ValidatedMailbox.AuditKey).GetString());
        return row;
    }

    private static string? Field(JsonElement row, string name) =>
        row.TryGetProperty(name, out var value) && value.ValueKind != JsonValueKind.Null ? value.ToString() : null;

    [Fact]
    public async Task TheOnPremisesRow_OfAWrittenTag_NamesTheObjectWritten()
    {
        var room = Synced();
        var row = OnPremRow(await Apply(new Service(_h), room), room);

        Assert.Equal("Success", Field(row, "result"));
        Assert.Equal("Written", Field(row, ConferenceRoomService.SideStateAuditKey));
        Assert.Equal(CheckedObject, Field(row, ValidatedMailbox.DirectoryAuditKey));
        Assert.Null(Field(row, ConferenceRoomService.AttemptedDirectoryObjectAuditKey));
        Assert.Null(Field(row, "mutationAttempted"));
        Assert.Null(Field(row, "error"));
    }

    [Fact]
    public async Task TheOnPremisesRow_OfAnUnknownOutcome_IsFiledUndetermined_AndNamesNoObjectWritten()
    {
        _h.AttributeReadBackFailure = "The server is not operational.";
        var room = Synced();
        var row = OnPremRow(await Apply(new Service(_h), room), room);

        Assert.Equal("Undetermined", Field(row, "result"));
        Assert.Equal("Unknown", Field(row, ConferenceRoomService.SideStateAuditKey));
        Assert.Null(Field(row, ValidatedMailbox.DirectoryAuditKey));
        Assert.Equal(CheckedObject, Field(row, ConferenceRoomService.AttemptedDirectoryObjectAuditKey));
        Assert.Null(Field(row, "mutationAttempted"));
        Assert.Contains("could not be confirmed", Field(row, "error"), StringComparison.Ordinal);
    }

    [Fact]
    public async Task TheOnPremisesRow_OfAWriteTheReadBackDoesNotShow_IsFailed_AndNamesNoObjectWritten()
    {
        _h.SetAdUserChangesNothing = true;
        var room = Synced();
        var row = OnPremRow(await Apply(new Service(_h), room), room);

        Assert.Equal("Failed", Field(row, "result"));
        Assert.Equal("Failed", Field(row, ConferenceRoomService.SideStateAuditKey));
        Assert.Null(Field(row, ValidatedMailbox.DirectoryAuditKey));
        Assert.Equal(CheckedObject, Field(row, ConferenceRoomService.AttemptedDirectoryObjectAuditKey));
        Assert.Contains("was not confirmed", Field(row, "error"), StringComparison.Ordinal);
    }

    [Fact]
    public async Task TheOnPremisesRow_OfASideNeverStarted_SaysNothingWasSent()
    {
        _h.Failures["Set-CalendarProcessing"] = ExchangeWriteHarness.Refused("The calendar settings could not be saved.");
        var room = Synced();
        var row = OnPremRow(await Apply(new Service(_h), room), room);

        Assert.Equal("Failed", Field(row, "result"));
        Assert.Equal("NotAttempted", Field(row, ConferenceRoomService.SideStateAuditKey));
        Assert.Equal("False", Field(row, "mutationAttempted"));
        Assert.Null(Field(row, ValidatedMailbox.DirectoryAuditKey));
        Assert.Null(Field(row, ConferenceRoomService.AttemptedDirectoryObjectAuditKey));
        Assert.Equal("the Exchange Online changes did not complete", Field(row, "error"));
    }

    [Fact]
    public async Task TheOnPremisesRow_OfATagConfirmedInPlace_SaysSo_WhereTheWrittenObjectWouldBeNamed()
    {
        _h.SetAdUserFailsAfterApplying = "The operation was aborted because the client side timeout limit was exceeded.";
        var room = Synced();
        var row = OnPremRow(await Apply(new Service(_h), room), room);

        Assert.Equal("Success", Field(row, "result"));
        Assert.Equal("ConfirmedInPlace", Field(row, ConferenceRoomService.SideStateAuditKey));
        Assert.Null(Field(row, ValidatedMailbox.DirectoryAuditKey));
        Assert.StartsWith("The room type confirmed in place after Set-ADUser reported an error", Field(row, ConferenceRoomService.AttributesConfirmedAuditKey), StringComparison.Ordinal);
    }

    [Fact]
    public async Task AnObjectThatNoLongerAnswersAtTheWrite_AfterAPassingPreCheck_IsAFailedSide_WhoseRowSaysNothingWasSent()
    {
        // The pre-check read the object and passed; by the write, after the Exchange Online steps, it no longer answers.
        _h.AtCall = command =>
        {
            if (command == "Set-CalendarProcessing")
                _h.DirectoryObjects.Remove(CheckedObject);
        };
        var room = Synced();

        var result = await Apply(new Service(_h), room);

        Assert.False(result.Success);
        Assert.True(result.Partial);
        Assert.False(result.Undetermined);
        Assert.Empty(_h.CallsTo("Set-ADUser"));
        Assert.Equal(RoomTypeOnPremState.Failed, result.OnPremRoomType!.State);
        Assert.False(result.OnPremRoomType.Sent);
        Assert.Null(result.OnPremRoomType.DirectoryObject);
        Assert.StartsWith(
            $"Configured as Standard in Exchange Online. The room type was NOT written on-premises: The room type was not written on the AD object {CheckedObject}: reading the AD object failed: ",
            result.Message, StringComparison.Ordinal);

        var row = OnPremRow(result, room);
        Assert.Equal("Failed", Field(row, "result"));
        Assert.Equal("Failed", Field(row, ConferenceRoomService.SideStateAuditKey));
        Assert.Equal("False", Field(row, "mutationAttempted"));
        Assert.Null(Field(row, ValidatedMailbox.DirectoryAuditKey));
        Assert.Null(Field(row, ConferenceRoomService.AttemptedDirectoryObjectAuditKey));
        Assert.Contains("reading the AD object failed", Field(row, "error"), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("cloud-only")]
    [InlineData("refused")]
    public async Task AnApplyWithNoOnPremisesSide_WritesNoOnPremisesRow(string which)
    {
        var service = new Service(_h) { NoCredential = which == "refused" };
        var room = which == "refused" ? Synced() : CloudOnly();
        var result = await Apply(service, room);
        Assert.Equal(which != "refused", result.Success);

        ConferenceRoomService.LogOnPremRoomType(_h.Audit, @"CONTOSO\operator", "10.0.0.9", "ConferenceRooms_SetType", Typed, "INC1", room, result);

        Assert.DoesNotContain(_h.AuditRows(), r => r.TryGetProperty(ConferenceRoomService.SideAuditKey, out _));
    }

    [Fact]
    public void AnUndeterminedRow_IsFiledSo_AndAnyOtherIsLeftAsItIs()
    {
        var extra = new Dictionary<string, object?> { ["k"] = "v" };

        Assert.Same(extra, ConferenceRoomService.WithUndetermined(extra, undetermined: false));
        Assert.Null(ConferenceRoomService.WithUndetermined(null, undetermined: false));
        Assert.Equal("Undetermined", ConferenceRoomService.WithUndetermined(null, undetermined: true)!["result"]);
        Assert.Equal("Undetermined", ConferenceRoomService.WithUndetermined(extra, undetermined: true)!["result"]);
    }
}
