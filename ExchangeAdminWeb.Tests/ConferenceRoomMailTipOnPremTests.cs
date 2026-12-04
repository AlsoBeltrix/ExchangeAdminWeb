using System.Collections;
using System.Management.Automation;
using System.Management.Automation.Runspaces;
using System.Text.Json;
using ExchangeAdminWeb.Models;
using ExchangeAdminWeb.Services;
using Microsoft.Extensions.Logging.Abstractions;

namespace ExchangeAdminWeb.Tests;

/// <summary>
/// Conference Rooms, Room Type: the mail tip of a room synchronized from on-premises is set, or cleared, through
/// on-premises Exchange - on the one recipient it holds under the room's validated Active Directory object, in a session
/// opened with the module's own credential - and read back there. Nothing of it is sent to Exchange Online, and a room
/// that is not synced opens nothing on-premises.
/// </summary>
/// <remarks>
/// Everything here stops at stand-ins: the Exchange pool's connect seam, the service's directory runspace and its
/// on-premises Exchange session are the harness's, and the module credential is the test's. The typed string is an alias
/// of a DIFFERENT room in Exchange, and the on-premises stand-ins answer only by the account's objectGUID, so a write
/// handed the typed string lands nowhere.
/// </remarks>
public sealed class ConferenceRoomMailTipOnPremTests : IDisposable
{
    private const string Typed = "boardroom";

    // How an apply whose booking policy Exchange Online refused, before anything was written, opens: the stop, with the
    // settled ledger - what was not written and what was not attempted.
    private const string StoppedAtTheBookingPolicy = "The Exchange Online changes stopped at the booking policy: The calendar settings could not be saved."
        + " Not written: the booking policy. Not attempted: the calendar permissions, the time zone, the working hours.";

    private const string ReRun = " Re-run after fixing the cause.";
    private static readonly Guid Checked = Guid.Parse("0f0f0f0f-1111-4222-8333-444444444444");
    private static readonly Guid Other = Guid.Parse("0f0f0f0f-5555-4666-8777-888888888888");
    private const string CheckedObject = "5a5a5a5a-0000-4000-8000-000000000001";
    private const string Another = "7a7a7a7a-0000-4000-8000-000000000002";
    private const string Tag = ConferenceRoomService.RoomTypeAttribute;
    private const string VideoTip = "This is a video conference room.";
    private const string SetRemote = "Set-RemoteMailbox";

    private static readonly string TagNote =
        $"The room type was written on-premises, read back from {ExchangeWriteHarness.DomainController("contoso.test")}, and will show in Exchange Online after the organization's next directory synchronization, where there is one.";

    private const string TipWritten = "The mail tip was written on-premises (Set-RemoteMailbox), read back, and will show in Exchange Online after the organization's next directory synchronization, where there is one.";

    private readonly ExchangeWriteHarness _h = new();

    /// <summary>The room as on-premises Exchange holds it: a remote mailbox under its account's objectGUID, with its mail tip there.</summary>
    private readonly Hashtable _onPremRoom;

    public ConferenceRoomMailTipOnPremTests()
    {
        _h.AddMailbox("room1@contoso.test", Checked, recipientTypeDetails: "RoomMailbox");
        _h.AddMailbox("execroom@contoso.test", Other, recipientTypeDetails: "RoomMailbox", aliases: Typed);
        _h.DirectoryObjects[CheckedObject] = new Hashtable
        {
            ["ObjectGUID"] = Guid.Parse(CheckedObject),
            ["DistinguishedName"] = "CN=Room 1,OU=Rooms,DC=contoso,DC=test",
        };
        _onPremRoom = _h.AddRemoteMailbox(CheckedObject);
        _h.ModuleConfig.SaveModuleConfig("ConferenceRooms",
            ConferenceRoomService.RequiredGroupConfigKeys.ToDictionary(k => k, k => k.ToLowerInvariant() + "@contoso.test"));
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

        /// <summary>How many on-premises Exchange sessions were opened.</summary>
        public int OnPremSessions;

        /// <summary>When set, the on-premises Exchange session cannot be opened, with this.</summary>
        public string? OnPremSessionFails;

        public List<TimeSpan> Pauses { get; } = [];

        protected override Task<(string username, string password, string domain)?> GetModuleCredentialsAsync(string purpose, CancellationToken cancellationToken)
        {
            CredentialRequests++;
            return Task.FromResult<(string username, string password, string domain)?>(("svc", "secret", "CONTOSO"));
        }

        protected override Runspace OpenDirectoryRunspace() => _h.OpenDirectoryRunspace();

        protected override void ConnectOnPrem(PowerShell ps, string username, string password, string domain, int maxRetries = 3, CancellationToken cancellationToken = default)
        {
            OnPremSessions++;
            if (OnPremSessionFails is { } failure)
                throw new InvalidOperationException(failure);
            _h.DefineOnPremSession(ps);
        }
    }

    private static ValidatedMailbox Synced() => ExchangeWriteHarness.Validated(Checked, CheckedObject, synced: true);

    private static ValidatedMailbox CloudOnly() => ExchangeWriteHarness.Validated(Checked, null, synced: false);

    private static Task<RoomOperationResult> Apply(Service service, ValidatedMailbox room, RoomType type = RoomType.Video) =>
        service.SetRoomTypeAsync(Typed, room, type, "GMT Standard Time");

    private Hashtable RoomObject => (Hashtable)_h.DirectoryObjects[CheckedObject]!;

    private static string? Text(object? value) => (value is PSObject wrapped ? wrapped.BaseObject : value)?.ToString();

    private List<Hashtable> AllCalls => _h.Calls.Cast<Hashtable>().ToList();

    private int IndexOf(string command) => AllCalls.FindIndex(c => (string)c["__Command"]! == command);

    /// <summary>The commands sent in the on-premises Exchange session, in order.</summary>
    private List<Hashtable> Remote => _h.CallsTo("Invoke-Command").ToList();

    private static string Script(Hashtable remote) => (string)remote["Script"]!;

    // ---- rule 1: set, or cleared, through on-premises Exchange, bound to the validated object ----

    [Fact]
    public async Task ASyncedRoomsMailTip_IsWrittenThroughOnPremisesExchange_OnTheValidatedObject_AfterTheExchangeOnlineSteps_AndReadBack()
    {
        var service = new Service(_h);

        var result = await Apply(service, Synced());

        Assert.True(result.Success, result.Message);
        Assert.False(result.Partial);
        Assert.False(result.Undetermined);
        Assert.Equal($"Configured as Video. {TipWritten} {TagNote}", result.Message);

        // The write: one Set-RemoteMailbox, sent as one command in the on-premises session, on the objectGUID the binder
        // bound, with the type's mail tip.
        var write = Assert.Single(_h.CallsTo(SetRemote));
        Assert.Equal(CheckedObject, Text(ExchangeWriteHarness.Bound(write, "Identity")));
        Assert.Equal(VideoTip, Text(ExchangeWriteHarness.Bound(write, "MailTip")));
        var sent = Assert.Single(Remote, c => Script(c).Contains(SetRemote, StringComparison.Ordinal));
        Assert.Equal(ConferenceRoomService.OnPremMailTipWriteScript(SetRemote), Script(sent));
        Assert.Equal(CheckedObject, ExchangeWriteHarness.Argument(sent, 0));
        Assert.Equal(VideoTip, ExchangeWriteHarness.Argument(sent, 1));
        Assert.Equal(VideoTip, Text(_onPremRoom["MailTip"]));

        // Never the typed string: every on-premises command names the validated object.
        Assert.All(Remote, c => Assert.Equal(CheckedObject, ExchangeWriteHarness.Argument(c, 0)));
        Assert.DoesNotContain(AllCalls, c => Typed.Equals(Text(ExchangeWriteHarness.Bound(c, "Identity"))));

        // The read-back: Get-RemoteMailbox, by the same object, after the write.
        var calls = AllCalls;
        var readBack = calls.Skip(calls.IndexOf(write) + 1).First(c => (string)c["__Command"]! == "Get-RemoteMailbox");
        Assert.Equal(CheckedObject, Text(ExchangeWriteHarness.Bound(readBack, "Identity")));

        // The order: the recipient is read before the first Exchange Online write; the mail tip is written after the last,
        // and before the tag.
        Assert.True(IndexOf("Get-RemoteMailbox") < IndexOf("Set-CalendarProcessing"), "the recipient is read before the first write");
        Assert.True(calls.IndexOf(write) > calls.FindLastIndex(c => (string)c["__Command"]! == "Set-MailboxCalendarConfiguration"));
        Assert.True(calls.IndexOf(write) < IndexOf("Set-ADUser"));

        Assert.Equal(new RoomTypeOnPremOutcome(RoomTypeOnPremState.Written, Sent: true, null, CheckedObject), result.OnPremMailTip);
        Assert.True(Assert.Single(result.Steps, s => s.Stage == ConferenceRoomService.MailTipOnPremStage(SetRemote)).Success);
        Assert.Equal(CheckedObject, result.WrittenDirectoryObject);
        Assert.Equal("RoomType:Video", Text(RoomObject[Tag]));

        // One credential lookup for the whole apply; one session for the pre-check, one for the write and its read-back.
        Assert.Equal(1, service.CredentialRequests);
        Assert.Equal(2, service.OnPremSessions);
        Assert.Empty(service.Pauses);
    }

    // ---- rule 3: nothing is sent to Exchange Online for a synced room's mail tip ----

    [Theory]
    [InlineData(RoomType.Video, null)]
    [InlineData(RoomType.Standard, VideoTip)]
    [InlineData(RoomType.Standard, null)]
    public async Task NothingOfASyncedRoomsMailTip_OrTag_IsSentToExchangeOnline(RoomType type, string? heldOnPremises)
    {
        _onPremRoom["MailTip"] = heldOnPremises;
        // What Exchange Online shows of a synced room's mail tip is not what decides, and is not written.
        ((Hashtable)_h.Mailboxes[Checked.ToString("D")]!)["MailTip"] = "A tip Exchange Online shows.";

        var result = await Apply(new Service(_h), Synced(), type);

        Assert.True(result.Success, result.Message);
        Assert.Empty(_h.CallsTo("Set-Mailbox"));
        Assert.Equal("A tip Exchange Online shows.", ((Hashtable)_h.Mailboxes[Checked.ToString("D")]!)["MailTip"]);
    }

    [Fact]
    public async Task ATypeWithNoMailTip_ClearsTheTipTheRoomHoldsOnPremises_AndReadsItBackAsCleared()
    {
        _onPremRoom["MailTip"] = VideoTip;

        var result = await Apply(new Service(_h), Synced(), RoomType.Standard);

        Assert.True(result.Success, result.Message);
        Assert.Equal(
            $"Configured as Standard. The room's mail tip '{VideoTip}', one a room type sets, was cleared on-premises (Set-RemoteMailbox), read back as cleared, and will clear in Exchange Online after the organization's next directory synchronization, where there is one. {TagNote}",
            result.Message);
        var clear = Assert.Single(_h.CallsTo(SetRemote));
        Assert.Equal(CheckedObject, Text(ExchangeWriteHarness.Bound(clear, "Identity")));
        Assert.True(clear.ContainsKey("MailTip"), "the mail tip was not sent");
        Assert.Null(ExchangeWriteHarness.Bound(clear, "MailTip"));
        Assert.Null(_onPremRoom["MailTip"]);
        Assert.Equal(RoomTypeOnPremState.Written, result.OnPremMailTip!.State);
        Assert.Equal(new RoomMailTipChange(RoomMailTipAction.Clear, VideoTip, null, OnPremises: true), result.MailTip);
    }

    // ---- a mail tip the room already holds on-premises: cleared only when a room type sets it ----

    private const string HandWritten = "Closed for renovation until March";

    [Fact]
    public async Task ATypeWithNoMailTip_LeavesAnOnPremisesMailTipNoRoomTypeSets_InPlace_AndTheResultQuotesIt()
    {
        _onPremRoom["MailTip"] = HandWritten;
        var service = new Service(_h);

        var result = await Apply(service, Synced(), RoomType.Standard);

        Assert.True(result.Success, result.Message);
        Assert.Equal(
            $"Configured as Standard. The room's mail tip '{HandWritten}' was left in place on-premises: it does not match a mail tip the current room-type settings produce. {TagNote}",
            result.Message);
        Assert.Empty(_h.CallsTo(SetRemote));
        Assert.Equal(HandWritten, Text(_onPremRoom["MailTip"]));
        // Nothing was sent on-premises for the mail tip: no write of its own, no row of its own, no second session.
        Assert.Null(result.OnPremMailTip);
        Assert.Equal(1, service.OnPremSessions);
        Assert.Equal(new RoomMailTipChange(RoomMailTipAction.Leave, HandWritten, null, OnPremises: true), result.MailTip);
        Assert.Equal("RoomType:Standard", Text(RoomObject[Tag]));
    }

    [Fact]
    public async Task ATypeWithAMailTip_SetOverADifferentOneOnPremises_NamesTheReplacement()
    {
        _onPremRoom["MailTip"] = HandWritten;

        var result = await Apply(new Service(_h), Synced());

        Assert.True(result.Success, result.Message);
        Assert.Equal(
            $"Configured as Video. The room's mail tip '{HandWritten}' was replaced on-premises (Set-RemoteMailbox) with '{VideoTip}', read back, and will show in Exchange Online after the organization's next directory synchronization, where there is one. {TagNote}",
            result.Message);
        Assert.Equal(VideoTip, Text(_onPremRoom["MailTip"]));
        Assert.Equal(new RoomMailTipChange(RoomMailTipAction.Replace, HandWritten, VideoTip, OnPremises: true), result.MailTip);
    }

    [Fact]
    public async Task ATypeWithAMailTip_OnARoomThatHoldsThatTipOnPremises_SaysNothingOfAReplacement()
    {
        _onPremRoom["MailTip"] = VideoTip;

        var result = await Apply(new Service(_h), Synced());

        Assert.True(result.Success, result.Message);
        Assert.Equal($"Configured as Video. {TipWritten} {TagNote}", result.Message);
        Assert.Equal(new RoomMailTipChange(RoomMailTipAction.Set, VideoTip, VideoTip, OnPremises: true), result.MailTip);
    }

    [Fact]
    public async Task AReplacementConfirmedInPlaceAfterAWriteError_SaysWhatTheRoomHeldBefore()
    {
        _onPremRoom["MailTip"] = HandWritten;
        _h.FailsAfterApplying[SetRemote] = "The operation timed out.";

        var result = await Apply(new Service(_h), Synced());

        Assert.True(result.Success, result.Message);
        Assert.Equal(
            $"Configured as Video. The mail tip read back as set on-premises after Set-RemoteMailbox reported an error. Before this apply the room held '{HandWritten}'. {TagNote}",
            result.Message);
        Assert.Equal(RoomTypeOnPremState.ConfirmedInPlace, result.OnPremMailTip!.State);
    }

    [Fact]
    public async Task ATypeWithNoMailTip_OnARoomThePreCheckReadAsHoldingNone_SendsNoClear_AndOpensNoSecondSession()
    {
        var service = new Service(_h);

        var result = await Apply(service, Synced(), RoomType.Standard);

        Assert.True(result.Success, result.Message);
        Assert.Equal($"Configured as Standard. {TagNote}", result.Message);
        Assert.Empty(_h.CallsTo(SetRemote));
        Assert.Null(result.OnPremMailTip);
        Assert.Equal(1, service.OnPremSessions);
        Assert.DoesNotContain(result.Steps, s => s.Stage.StartsWith("Mail tip on-premises", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ATypeWithNoMailTip_OnARoomOnPremisesExchangeReturnedWithoutAMailTipValue_IsNotChecked_AndIsNotASuccess()
    {
        _onPremRoom.Remove("MailTip");
        var service = new Service(_h);
        var room = Synced();

        var result = await Apply(service, room, RoomType.Standard);

        // What the room holds on-premises is not known, so nothing is cleared and the mail tip was not checked: the room
        // may still hold the tip of a type it no longer has, and the apply is partial.
        var notChecked = NotChecked(NoMailTipValue);
        Assert.False(result.Success);
        Assert.True(result.Partial);
        Assert.False(result.Undetermined);
        Assert.Equal($"Configured as Standard in Exchange Online. {notChecked} {TagNote}", result.Message);
        Assert.Empty(_h.CallsTo(SetRemote));
        Assert.Equal(1, service.OnPremSessions);
        Assert.Equal(new RoomTypeOnPremOutcome(RoomTypeOnPremState.NotRead, Sent: false, notChecked, null), result.OnPremMailTip);
        var step = Assert.Single(result.Steps, s => !s.Success);
        Assert.Equal(ConferenceRoomService.MailTipOnPremUnusableStage, step.Stage);
        Assert.Equal(notChecked, step.Error);
        Assert.Equal(new RoomMailTipChange(RoomMailTipAction.NotChecked, null, null, OnPremises: true), result.MailTip);
        Assert.Equal(RoomMailTipOutcome.NotKnown, result.MailTipOutcome);
        // The tag is not held back by the mail tip.
        Assert.Equal("RoomType:Standard", Text(RoomObject[Tag]));
        // Its row: not read, nothing sent, and whether a change was due not known.
        var (tip, _) = SideRows(result, room);
        Assert.Equal("Failed", Field(tip!.Value, "result"));
        Assert.Equal("NotRead", Field(tip.Value, ConferenceRoomService.SideStateAuditKey));
        Assert.Equal("False", Field(tip.Value, "mutationAttempted"));
        Assert.Equal("NotKnown", Field(tip.Value, ConferenceRoomService.MailTipChangeAuditKey));
        Assert.Equal(notChecked, Field(tip.Value, "error"));
    }

    /// <summary>The cause a mail tip is not checked for when on-premises Exchange answered for the room without one.</summary>
    private const string NoMailTipValue = "on-premises Exchange returned the room without a mail tip value.";

    [Fact]
    public async Task ATypeWithNoMailTip_OnARoomReturnedWithoutAMailTipValue_WhenTheExchangeOnlineChangesStop_IsToldAsNotAttemptedAndNotRead()
    {
        _onPremRoom.Remove("MailTip");
        _h.Failures["Set-CalendarProcessing"] = ExchangeWriteHarness.Refused("The calendar settings could not be saved.");

        var result = await Apply(new Service(_h), Synced(), RoomType.Standard);

        var notRead = $"The mail tip was not attempted, because the Exchange Online changes did not complete, and was not read on-premises: {NoMailTipValue}";
        Assert.Equal(
            $"{StoppedAtTheBookingPolicy} The room type was not written on-premises, because the Exchange Online changes did not complete. {notRead}{ReRun}",
            result.Message);
        Assert.Equal(new RoomTypeOnPremOutcome(RoomTypeOnPremState.NotRead, Sent: false, notRead, null), result.OnPremMailTip);
    }

    [Fact]
    public async Task ATypeWithAMailTip_OnARoomReturnedWithoutAMailTipValue_SetsItsOwnOverWhateverIsThere_AndIsDone()
    {
        // The type's tip is set whatever the room holds, and read back: what was there before does not decide it.
        _onPremRoom.Remove("MailTip");

        var result = await Apply(new Service(_h), Synced());

        Assert.True(result.Success, result.Message);
        Assert.Equal($"Configured as Video. {TipWritten} {TagNote}", result.Message);
        Assert.Equal(VideoTip, Text(_onPremRoom["MailTip"]));
        Assert.Equal(RoomTypeOnPremState.Written, result.OnPremMailTip!.State);
    }

    // ---- rule 1: the cmdlet that fits what on-premises Exchange holds the room as ----

    [Fact]
    public async Task ARoomOnPremisesExchangeHoldsAsAMailboxOfItsOwn_IsWrittenWithSetMailbox_InTheOnPremisesSession()
    {
        _h.RemoteMailboxes.Remove(CheckedObject);
        var onPremMailbox = _h.AddOnPremRoomMailbox(CheckedObject);

        var result = await Apply(new Service(_h), Synced());

        Assert.True(result.Success, result.Message);
        Assert.Equal(
            $"Configured as Video. The mail tip was written on-premises (Set-Mailbox), read back, and will show in Exchange Online after the organization's next directory synchronization, where there is one. {TagNote}",
            result.Message);
        Assert.Empty(_h.CallsTo(SetRemote));
        // The one Set-Mailbox is the on-premises one: sent through the session, on the account's objectGUID, the tip alone.
        var write = Assert.Single(_h.CallsTo("Set-Mailbox"));
        Assert.Equal(CheckedObject, Text(ExchangeWriteHarness.Bound(write, "Identity")));
        Assert.False(write.ContainsKey("CustomAttribute9"));
        var sent = Assert.Single(Remote, c => Script(c).Contains("Set-Mailbox", StringComparison.Ordinal));
        Assert.Equal(ConferenceRoomService.OnPremMailTipWriteScript("Set-Mailbox"), Script(sent));
        Assert.Equal(AllCalls.IndexOf(sent) + 1, AllCalls.IndexOf(write));
        Assert.Equal(VideoTip, Text(onPremMailbox["MailTip"]));
        Assert.True(Assert.Single(result.Steps, s => s.Stage == ConferenceRoomService.MailTipOnPremStage("Set-Mailbox")).Success);
    }

    // ---- rule 2: written only when the read-back shows it; confirmed in place; unknown is Undetermined ----

    [Fact]
    public async Task AnAcceptedWriteTheReadBackDoesNotShow_IsOutcomeNotKnown_NeverASuccess_NeverNotWritten_AndTheTagIsStillWritten()
    {
        _h.LostWrites[SetRemote] = true;
        var service = new Service(_h);

        var result = await Apply(service, Synced());

        // On-premises Exchange accepted the write: a read-back that does not show it proves nothing about it.
        Assert.False(result.Success);
        Assert.True(result.Partial);
        Assert.True(result.Undetermined);
        Assert.Equal(
            "Configured as Video in Exchange Online. Whether the mail tip was written on-premises is not known: Set-RemoteMailbox was accepted, but read back from on-premises Exchange "
            + $"the room holds no mail tip, not '{VideoTip}'; whether the write was made is not known. Check the room's mail tip on-premises before re-running. {TagNote}",
            result.Message);
        Assert.Single(_h.CallsTo(SetRemote));
        // Read back a few times, with a pause between, before it is given up as not known.
        Assert.Equal(MailboxPermissionService.ReadBackAttempts - 1, service.Pauses.Count);
        Assert.All(service.Pauses, pause => Assert.Equal(MailboxPermissionService.ReadBackInterval, pause));
        var outcome = result.OnPremMailTip!;
        Assert.Equal((RoomTypeOnPremState.Unknown, true, CheckedObject), (outcome.State, outcome.Sent, outcome.DirectoryObject));
        Assert.False(Assert.Single(result.Steps, s => s.Stage == ConferenceRoomService.MailTipOnPremStage(SetRemote)).Success);
        // The mail tip does not hold the tag back.
        Assert.Equal("RoomType:Video", Text(RoomObject[Tag]));
        Assert.Equal(RoomTypeOnPremState.Written, result.OnPremRoomType!.State);
    }

    [Fact]
    public async Task AReadBackAnsweredBeforeTheWriteShows_IsMadeAgain_AndTheMailTipIsWritten()
    {
        _h.MailTipReadBacksBehind = 1;
        var service = new Service(_h);

        var result = await Apply(service, Synced());

        Assert.True(result.Success, result.Message);
        Assert.Equal(RoomTypeOnPremState.Written, result.OnPremMailTip!.State);
        Assert.Single(service.Pauses);
        Assert.Single(_h.CallsTo(SetRemote));
    }

    [Fact]
    public async Task AMailTipExchangeKeepsWrappedInHtml_ReadsBackAsWritten()
    {
        _h.OnPremKeepsMailTipAsHtml = true;

        var result = await Apply(new Service(_h), Synced());

        Assert.True(result.Success, result.Message);
        Assert.StartsWith("<html>", Text(_onPremRoom["MailTip"]), StringComparison.Ordinal);
        Assert.Equal(RoomTypeOnPremState.Written, result.OnPremMailTip!.State);
    }

    [Fact]
    public async Task AMailTipWhoseReadBackCannotBeMade_IsUndetermined_NeverASuccess()
    {
        _h.MailTipReadBackFailure = "The on-premises server is not operational.";

        var result = await Apply(new Service(_h), Synced());

        Assert.False(result.Success);
        Assert.True(result.Partial);
        Assert.True(result.Undetermined);
        Assert.Equal(
            "Configured as Video in Exchange Online. Whether the mail tip was written on-premises is not known: Set-RemoteMailbox was accepted, but the mail tip could not be "
            + $"read back from on-premises Exchange: The on-premises server is not operational. Check the room's mail tip on-premises before re-running. {TagNote}",
            result.Message);
        var outcome = result.OnPremMailTip!;
        Assert.Equal((RoomTypeOnPremState.Unknown, true, CheckedObject), (outcome.State, outcome.Sent, outcome.DirectoryObject));
    }

    [Fact]
    public async Task AWriteThatReportsAnError_AndReadsBackInPlace_IsConfirmedInPlace_AndNoObjectIsRecordedWrittenForIt()
    {
        _h.FailsAfterApplying[SetRemote] = "The operation timed out.";
        var service = new Service(_h);

        var result = await Apply(service, Synced());

        Assert.True(result.Success, result.Message);
        Assert.Equal($"Configured as Video. The mail tip read back as set on-premises after Set-RemoteMailbox reported an error. {TagNote}", result.Message);
        var outcome = result.OnPremMailTip!;
        Assert.Equal(RoomTypeOnPremState.ConfirmedInPlace, outcome.State);
        Assert.Equal(
            $"The mail tip confirmed in place after Set-RemoteMailbox reported an error (The operation timed out): on-premises Exchange, read back, holds '{VideoTip}'. "
            + "No directory object is recorded as written: whether this apply's write put it there is not known.",
            outcome.Reason);
        var step = Assert.Single(result.Steps, s => s.Stage == ConferenceRoomService.MailTipOnPremStage(SetRemote));
        Assert.True(step.Success);
        Assert.Equal(outcome.Reason, step.Error);
        // The first read-back shows it, so there is no wait.
        Assert.Empty(service.Pauses);
    }

    [Fact]
    public async Task AWriteWhoseFailureIsNotOnPremisesExchangesAnswer_AndThatTheReadBackDoesNotShow_IsOutcomeNotKnown_AfterSeveralReads()
    {
        // Bare text: nothing in it says on-premises Exchange answered, so the write may have been made.
        _h.Failures[SetRemote] = "The operation timed out.";
        var service = new Service(_h);

        var result = await Apply(service, Synced());

        Assert.True(result.Undetermined);
        Assert.Equal(
            "Configured as Video in Exchange Online. Whether the mail tip was written on-premises is not known: Set-RemoteMailbox failed on on-premises Exchange: The operation timed out. "
            + $"Read back afterwards, the room holds no mail tip, not '{VideoTip}'; whether the write was made is not known. Check the room's mail tip on-premises before re-running. {TagNote}",
            result.Message);
        Assert.Equal(RoomTypeOnPremState.Unknown, result.OnPremMailTip!.State);
        Assert.Equal(MailboxPermissionService.ReadBackAttempts - 1, service.Pauses.Count);
    }

    [Theory]
    [InlineData(RoomType.Standard, VideoTip, "cleared")]
    [InlineData(RoomType.Video, null, "written")]
    public async Task AReadBackThatDoesNotReportTheMailTip_ConfirmsNothing_NotEvenAClear(RoomType type, string? held, string asked)
    {
        _onPremRoom["MailTip"] = held;
        _h.OnPremReadBackOmitsMailTip = true;

        var result = await Apply(new Service(_h), Synced(), type);

        // No mail tip property is not "no mail tip": what the room holds was not read.
        Assert.False(result.Success);
        Assert.True(result.Undetermined);
        Assert.Equal(RoomTypeOnPremState.Unknown, result.OnPremMailTip!.State);
        Assert.Contains(
            $"Whether the mail tip was {asked} on-premises is not known: Set-RemoteMailbox was accepted, but the mail tip could not be read back from on-premises Exchange: "
            + "Get-RemoteMailbox answered without the recipient's mail tip, so what the room holds was not read. Check the room's mail tip on-premises before re-running.",
            result.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task TheReadBack_IsAnsweredByTheControllerTheWriteWentThrough_NotByOneTheWriteHasNotReached()
    {
        // A read that names no domain controller is answered here by a controller that does not hold the write yet.
        _h.OnPremUnpinnedReadsLag = true;
        var service = new Service(_h);

        var result = await Apply(service, Synced());

        Assert.True(result.Success, result.Message);
        Assert.Equal(RoomTypeOnPremState.Written, result.OnPremMailTip!.State);
        Assert.Empty(service.Pauses);
    }

    [Theory]
    [InlineData("Active Directory operation failed on dc1. Additional information: Insufficient access rights to perform the operation.",
        "The module's account may not run Set-RemoteMailbox on on-premises Exchange: ")]
    [InlineData("The term 'Set-RemoteMailbox' is not recognized as a name of a cmdlet, function, script file, or executable program.",
        "The module's account may not run Set-RemoteMailbox on on-premises Exchange: ")]
    [InlineData("The mail tip is longer than Exchange allows.", "Set-RemoteMailbox failed on on-premises Exchange: ")]
    public async Task AWriteOnPremisesExchangeRefuses_IsNotWritten_AndARefusalForMissingRightsIsToldAsThat_NamingTheCmdlet(string refusal, string told)
    {
        // On-premises Exchange's own answer, and the read-back shows what the room held before: known not made. A command
        // the far end does not have comes back under PowerShell's own type for it: the type says nothing of it ran, where
        // a refusal for an object would have to name one the command sent.
        var answer = ExchangeWriteHarness.RefusedOnPrem(refusal);
        if (refusal.StartsWith("The term ", StringComparison.Ordinal))
            answer.CategoryInfo.Reason = nameof(System.Management.Automation.CommandNotFoundException);
        _h.Failures[SetRemote] = answer;
        var service = new Service(_h);

        var result = await Apply(service, Synced());

        Assert.False(result.Success);
        Assert.True(result.Partial);
        Assert.False(result.Undetermined);
        Assert.Equal(
            $"Configured as Video in Exchange Online. The mail tip was NOT written on-premises: {told}{refusal} Read back afterwards, the room holds no mail tip, as before the write. "
            + $"{TagNote} Re-run after fixing the cause.",
            result.Message);
        // A refused write is read back once.
        Assert.Empty(service.Pauses);
        Assert.Null(_onPremRoom["MailTip"]);
        Assert.Equal(RoomTypeOnPremState.Failed, result.OnPremMailTip!.State);
    }

    [Fact]
    public async Task AWriteRefused_InTheShapeRecordedFromProduction_IsReadBack_AndIsNotKnown_NeverToldAsNotWritten()
    {
        // The refusal above as production has been seen to give one: nothing in it but its words says the write was
        // refused. The read-back decides: it shows what the room held before, which proves nothing of a write that may
        // have taken, so the mail tip is not known and the apply is filed Undetermined.
        _h.Failures[SetRemote] = ExchangeWriteHarness.RecordedRefusal("The mail tip is longer than Exchange allows.");
        var service = new Service(_h);

        var result = await Apply(service, Synced());

        Assert.False(result.Success);
        Assert.True(result.Partial);
        Assert.True(result.Undetermined);
        Assert.Equal(RoomTypeOnPremState.Unknown, result.OnPremMailTip!.State);
        Assert.Equal(RoomMailTipOutcome.NotKnown, result.MailTipOutcome);
        Assert.Equal(
            "Configured as Video in Exchange Online. Whether the mail tip was written on-premises is not known: Set-RemoteMailbox failed on on-premises Exchange: "
            + "||The mail tip is longer than Exchange allows. Read back afterwards, the room holds no mail tip, not 'This is a video conference room.'; "
            + $"whether the write was made is not known. Check the room's mail tip on-premises before re-running. {TagNote}",
            result.Message);
        // A write that may have taken is read back more than once before it is given up.
        Assert.NotEmpty(service.Pauses);
        Assert.Null(_onPremRoom["MailTip"]);
    }

    // ---- a role that has the cmdlet without its DomainController parameter is told as that, and nothing is sent without it ----

    private const string NoControllerParameter = "A parameter cannot be found that matches parameter name 'DomainController'.";

    private static string RoleCannotNameAController(string cmdlet) =>
        $"The role the module's account holds on on-premises Exchange does not allow naming a domain controller on {cmdlet} (its DomainController parameter): "
        + $"{NoControllerParameter} Give the account a management role in which {cmdlet} has the DomainController parameter, then re-apply.";

    [Fact]
    public async Task AWriteRefusedForTheDomainControllerParameter_IsToldAsTheRolesLimit_WithWhatToDo()
    {
        // PowerShell's own refusal of a parameter the session's cmdlet does not have: nothing of the command ran.
        var answer = ExchangeWriteHarness.RefusedOnPrem(NoControllerParameter);
        answer.CategoryInfo.Reason = nameof(System.Management.Automation.ParameterBindingException);
        _h.Failures[SetRemote] = answer;

        var result = await Apply(new Service(_h), Synced());

        Assert.Equal(
            $"Configured as Video in Exchange Online. The mail tip was NOT written on-premises: {RoleCannotNameAController(SetRemote)} "
            + $"Read back afterwards, the room holds no mail tip, as before the write. {TagNote} Re-run after fixing the cause.",
            result.Message);
        Assert.Equal(RoomTypeOnPremState.Failed, result.OnPremMailTip!.State);
        // Sent once, through the controller, and not again without it.
        var write = Assert.Single(_h.CallsTo(SetRemote));
        Assert.Equal(RoomController, Text(ExchangeWriteHarness.Bound(write, "DomainController")));
    }

    [Fact]
    public async Task AReadRefusedForTheDomainControllerParameter_IsToldAsTheRolesLimit_WithWhatToDo_AndIsNotAskedAgainWithoutTheController()
    {
        _h.Failures["Get-RemoteMailbox"] = NoControllerParameter;

        var result = await Apply(new Service(_h), Synced());

        Assert.True(result.Partial);
        Assert.Contains($"the room's recipient there could not be read: {RoleCannotNameAController("Get-RemoteMailbox")}", result.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("may not run", result.Message, StringComparison.Ordinal);
        // Asked once, through the controller: an unpinned read is never sent in its place.
        var read = Assert.Single(_h.CallsTo("Get-RemoteMailbox"));
        Assert.Equal(RoomController, Text(ExchangeWriteHarness.Bound(read, "DomainController")));
        Assert.Empty(_h.CallsTo(SetRemote));
    }

    [Fact]
    public async Task AWriteWhoseSessionBrokeOnceItWasSent_AndWhoseReadBackCannotBeMade_IsUndetermined()
    {
        _h.OnPremTransportFailures[SetRemote] = "Processing data from the stand-in server failed.";
        _h.MailTipReadBackFailure = "The on-premises server is not operational.";

        var result = await Apply(new Service(_h), Synced());

        Assert.True(result.Undetermined);
        Assert.Equal(RoomTypeOnPremState.Unknown, result.OnPremMailTip!.State);
        Assert.Contains("Whether the mail tip was written on-premises is not known: Set-RemoteMailbox failed on on-premises Exchange: Processing data from the stand-in server failed. "
            + "Reading the mail tip back afterwards failed too: The on-premises server is not operational.", result.Message, StringComparison.Ordinal);
    }

    // ---- when on-premises Exchange cannot be read, the mail tip is not checked - never done - and the rest goes on ----

    /// <summary>Makes on-premises Exchange unusable for the mail tip in one way, and returns the service to apply with.</summary>
    private Service WithoutOnPremisesExchange(string missing)
    {
        var service = missing switch
        {
            "server not set" => new Service(_h, onPremServerUri: ""),
            "server not an address" => new Service(_h, onPremServerUri: "exchange01"),
            _ => new Service(_h),
        };
        switch (missing)
        {
            case "session": service.OnPremSessionFails = "The WinRM client cannot process the request."; break;
            case "no recipient": _h.RemoteMailboxes.Remove(CheckedObject); break;
            case "two recipients": _h.OnPremRecipientAnswersTwice = true; break;
            case "another recipient": _h.OnPremRecipientAnswersAs = Another; break;
            case "read fails": _h.Failures["Get-RemoteMailbox"] = "The server is busy."; break;
            case "may not read": _h.Failures["Get-RemoteMailbox"] = "The term 'Get-RemoteMailbox' is not recognized as a name of a cmdlet, function, script file, or executable program."; break;
        }
        return service;
    }

    private const string NotAnAddress = "the server setting cannot be read as an address: OnPremExchange:ServerUri is 'exchange01', which is not an http or https URI.";

    private const string ShowsNone = "Exchange Online currently shows none; it can be behind.";

    /// <summary>
    /// The one sentence a mail tip that could not be read on-premises is told in: its cause, the copy Exchange Online
    /// shows - quoted, as a copy - and what to do.
    /// </summary>
    private static string NotChecked(string cause, string exchangeOnlineShows = ShowsNone) =>
        $"The mail tip was not checked - it could not be read on-premises: {cause} {exchangeOnlineShows} Re-apply once on-premises Exchange answers for the room.";

    private Hashtable CloudRoom => (Hashtable)_h.Mailboxes[Checked.ToString("D")]!;

    [Theory]
    [InlineData("server not an address", NotAnAddress)]
    [InlineData("session", "its session could not be opened with the module's credential: The WinRM client cannot process the request.")]
    [InlineData("two recipients", "on-premises Exchange answered 2 recipients (Get-RemoteMailbox) for the Active Directory object " + CheckedObject + ", so the mail tip cannot be bound to one.")]
    [InlineData("another recipient", "on-premises Exchange answered the Active Directory object " + CheckedObject + " with a different recipient (" + Another + "), so the mail tip cannot be bound to it.")]
    [InlineData("read fails", "the room's recipient there could not be read: Get-RemoteMailbox failed on on-premises Exchange: The server is busy.")]
    [InlineData("may not read", "the room's recipient there could not be read: The module's account may not run Get-RemoteMailbox on on-premises Exchange: The term 'Get-RemoteMailbox' is not recognized as a name of a cmdlet, function, script file, or executable program.")]
    public async Task WhenOnPremisesExchangeCannotBeRead_TheMailTipIsNotChecked_InOneSentenceThatNamesItsCause_AndTheRestOfTheApplyIsDone(string missing, string cause)
    {
        var service = WithoutOnPremisesExchange(missing);

        var result = await Apply(service, Synced());

        // Partial: the Exchange Online steps and the tag are in place, the mail tip was not checked, and the result says each.
        Assert.False(result.Success);
        Assert.True(result.Partial);
        Assert.False(result.Undetermined);
        Assert.Null(result.RefusedBeforeWrite);
        var notChecked = NotChecked(cause);
        Assert.Equal($"Configured as Video in Exchange Online. {notChecked} {TagNote}", result.Message);
        Assert.Equal(new RoomTypeOnPremOutcome(RoomTypeOnPremState.NotRead, Sent: false, notChecked, null), result.OnPremMailTip);
        var step = Assert.Single(result.Steps, s => !s.Success);
        Assert.Equal(ConferenceRoomService.MailTipOnPremUnusableStage, step.Stage);
        Assert.Equal(notChecked, step.Error);
        // Nothing is planned from what Exchange Online shows, and whether a change was due is not known.
        Assert.Equal(new RoomMailTipChange(RoomMailTipAction.NotChecked, null, null, OnPremises: true), result.MailTip);
        Assert.Equal(RoomMailTipOutcome.NotKnown, result.MailTipOutcome);

        // Everything else was written as for any synced room: the Exchange Online steps, and the tag on the AD account.
        Assert.Single(_h.CallsTo("Set-CalendarProcessing"));
        Assert.Single(_h.CallsTo("Set-MailboxCalendarConfiguration"));
        Assert.Equal("RoomType:Video", Text(RoomObject[Tag]));
        Assert.Equal(RoomTypeOnPremState.Written, result.OnPremRoomType!.State);
        // Nothing of the mail tip was sent anywhere.
        Assert.Empty(_h.CallsTo(SetRemote));
        Assert.Empty(_h.CallsTo("Set-Mailbox"));
        Assert.Equal(missing.StartsWith("server", StringComparison.Ordinal) ? 0 : 1, service.OnPremSessions);
    }

    [Theory]
    [InlineData("server not an address", null, false, ShowsNone)]
    [InlineData("session", null, false, ShowsNone)]
    [InlineData("read fails", null, false, ShowsNone)]
    [InlineData("server not an address", VideoTip, false, "Exchange Online currently shows 'This is a video conference room.'; it can be behind.")]
    [InlineData("server not an address", HandWritten, false, "Exchange Online currently shows '" + HandWritten + "'; it can be behind.")]
    [InlineData("server not an address", null, true, "Exchange Online did not report the room's mail tip either.")]
    public async Task WhenOnPremisesExchangeCannotBeRead_ATypeWithNoMailTip_IsNotChecked_WhateverExchangeOnlineShows_WhichIsQuotedAndDecidesNothing(
        string missing, string? shownInExchangeOnline, bool notReported, string quoted)
    {
        // The copy Exchange Online shows holds none, a room type's tip, a tip no room type sets - or was not reported.
        // None of them makes the mail tip done, cleared or left in place: it was not read where it is written.
        if (notReported)
            CloudRoom.Remove("MailTip");
        else
            CloudRoom["MailTip"] = shownInExchangeOnline;

        var result = await Apply(WithoutOnPremisesExchange(missing), Synced(), RoomType.Standard);

        Assert.False(result.Success);
        Assert.True(result.Partial);
        Assert.False(result.Undetermined);
        Assert.StartsWith("Configured as Standard in Exchange Online. The mail tip was not checked - it could not be read on-premises: ", result.Message, StringComparison.Ordinal);
        Assert.EndsWith($" {quoted} Re-apply once on-premises Exchange answers for the room. {TagNote}", result.Message, StringComparison.Ordinal);
        if (missing == "server not an address")
            Assert.Equal($"Configured as Standard in Exchange Online. {NotChecked(NotAnAddress, quoted)} {TagNote}", result.Message);
        Assert.Equal(RoomTypeOnPremState.NotRead, result.OnPremMailTip!.State);
        Assert.False(result.OnPremMailTip.Sent);
        var step = Assert.Single(result.Steps, s => !s.Success);
        Assert.Equal(ConferenceRoomService.MailTipOnPremUnusableStage, step.Stage);
        Assert.Equal(new RoomMailTipChange(RoomMailTipAction.NotChecked, null, null, OnPremises: true), result.MailTip);
        Assert.Equal(RoomMailTipOutcome.NotKnown, result.MailTipOutcome);
        // The rest was done as for any synced room, and nothing of the mail tip was sent anywhere.
        Assert.Equal("RoomType:Standard", Text(RoomObject[Tag]));
        Assert.Empty(_h.CallsTo(SetRemote));
        Assert.Empty(_h.CallsTo("Set-Mailbox"));
    }

    [Fact]
    public async Task WhenOnPremisesExchangeCannotBeRead_AndTheExchangeOnlineChangesStop_TheMailTipIsToldAsNotAttemptedAndNotRead_AndItsRowHoldsNoValueFromExchangeOnline()
    {
        // Exchange Online shows a tip the type's would have replaced: it is not recorded as what the room holds.
        CloudRoom["MailTip"] = HandWritten;
        _h.Failures["Set-CalendarProcessing"] = ExchangeWriteHarness.Refused("The calendar settings could not be saved.");
        var room = Synced();

        var result = await Apply(WithoutOnPremisesExchange("server not an address"), room);

        Assert.False(result.Success);
        var notRead = $"The mail tip was not attempted, because the Exchange Online changes did not complete, and was not read on-premises: {NotAnAddress}";
        Assert.Equal(
            $"{StoppedAtTheBookingPolicy} The room type was not written on-premises, because the Exchange Online changes did not complete. {notRead}{ReRun}",
            result.Message);
        Assert.Equal(new RoomTypeOnPremOutcome(RoomTypeOnPremState.NotRead, Sent: false, notRead, null), result.OnPremMailTip);
        Assert.Equal(new RoomMailTipChange(RoomMailTipAction.NotChecked, null, null, OnPremises: true), result.MailTip);

        var (tip, _) = SideRows(result, room);
        Assert.Equal("Failed", Field(tip!.Value, "result"));
        Assert.Equal("NotRead", Field(tip.Value, ConferenceRoomService.SideStateAuditKey));
        Assert.Equal("False", Field(tip.Value, "mutationAttempted"));
        Assert.Equal(notRead, Field(tip.Value, "error"));
        Assert.Equal("NotKnown", Field(tip.Value, ConferenceRoomService.MailTipChangeAuditKey));
        Assert.Null(Field(tip.Value, "old_mailTip"));
        Assert.Null(Field(tip.Value, "new_mailTip"));
    }

    [Theory]
    [InlineData(RoomType.Video)]
    [InlineData(RoomType.Standard)]
    public async Task TheMailTipsRow_OfATipThatCouldNotBeReadOnPremises_SaysNotRead_NothingSent_AChangeNotKnown_AndHoldsNoValueFromExchangeOnline(RoomType type)
    {
        // Exchange Online shows a room type's tip: by that copy a Video apply would have found its tip in place, and a
        // Standard apply would have cleared it. Neither is recorded: the tip was not read where it is written.
        CloudRoom["MailTip"] = VideoTip;
        var room = Synced();
        var result = await Apply(WithoutOnPremisesExchange("session"), room, type);

        var (tip, tag) = SideRows(result, room);

        Assert.Equal("Failed", Field(tip!.Value, "result"));
        Assert.Equal("NotRead", Field(tip.Value, ConferenceRoomService.SideStateAuditKey));
        Assert.Equal("False", Field(tip.Value, "mutationAttempted"));
        Assert.Equal("NotKnown", Field(tip.Value, ConferenceRoomService.MailTipChangeAuditKey));
        Assert.Equal(result.OnPremMailTip!.Reason, Field(tip.Value, "error"));
        Assert.Contains("Exchange Online currently shows 'This is a video conference room.'; it can be behind.", Field(tip.Value, "error"), StringComparison.Ordinal);
        Assert.Null(Field(tip.Value, "old_mailTip"));
        Assert.Null(Field(tip.Value, "new_mailTip"));
        Assert.Null(Field(tip.Value, ValidatedMailbox.DirectoryAuditKey));
        Assert.Null(Field(tip.Value, ConferenceRoomService.AttemptedDirectoryObjectAuditKey));
        // The tag's row is the tag's own: written, as for any synced room.
        Assert.Equal("Success", Field(tag!.Value, "result"));
        Assert.Null(Field(tag.Value, ConferenceRoomService.MailTipChangeAuditKey));
    }

    // ---- where no on-premises Exchange server is set at all, the mail tip of a synced room is not managed here ----

    private const string NotManagedHere = "The mail tip is not managed here, because no on-premises Exchange server is set (OnPremExchange:ServerUri)";

    private const string OnlineShowsNone = "Exchange Online currently shows none";

    /// <summary>The one sentence for a type that has no mail tip: not managed here, Exchange Online's copy, and what is left to do by hand.</summary>
    private static string NotManaged(string exchangeOnlineShows = OnlineShowsNone) =>
        $"{NotManagedHere}: {exchangeOnlineShows}, and a mail tip left from an earlier room type must be cleared by hand.";

    /// <summary>The one sentence for a type that has a mail tip: not managed here, that the tip cannot be set, and Exchange Online's copy.</summary>
    private static string NotManagedForATypeWithATip(string exchangeOnlineShows = OnlineShowsNone) =>
        $"{NotManagedHere}: the type's mail tip '{VideoTip}' cannot be set until a server is set, and {exchangeOnlineShows}.";

    [Theory]
    [InlineData(null, false, OnlineShowsNone)]
    [InlineData(VideoTip, false, "Exchange Online currently shows 'This is a video conference room.'")]
    [InlineData(null, true, "Exchange Online did not report the room's mail tip")]
    public async Task WithNoOnPremisesExchangeServerSet_ATypeWithNoMailTip_IsDone_AndSaysTheMailTipIsNotManagedHere(
        string? shownInExchangeOnline, bool notReported, string quoted)
    {
        if (notReported)
            CloudRoom.Remove("MailTip");
        else
            CloudRoom["MailTip"] = shownInExchangeOnline;
        var service = WithoutOnPremisesExchange("server not set");
        var room = Synced();

        var result = await Apply(service, room, RoomType.Standard);

        // A success: the type sets no mail tip, and this deployment has no on-premises Exchange to read or clear one through.
        var notManaged = NotManaged(quoted);
        Assert.True(result.Success, result.Message);
        Assert.False(result.Partial);
        Assert.False(result.Undetermined);
        Assert.Equal($"Configured as Standard. {notManaged} {TagNote}", result.Message);
        Assert.Equal(new RoomTypeOnPremOutcome(RoomTypeOnPremState.NotManaged, Sent: false, notManaged, null), result.OnPremMailTip);
        Assert.Equal(new RoomMailTipChange(RoomMailTipAction.NotManaged, null, null, OnPremises: true), result.MailTip);
        Assert.Equal(RoomMailTipOutcome.NotManaged, result.MailTipOutcome);
        Assert.DoesNotContain(result.Steps, s => !s.Success);
        var step = Assert.Single(result.Steps, s => s.Stage == ConferenceRoomService.MailTipOnPremUnusableStage);
        Assert.Equal(notManaged, step.Error);
        // On-premises Exchange was not asked, and nothing of the mail tip was sent anywhere.
        Assert.Equal(0, service.OnPremSessions);
        Assert.Empty(_h.CallsTo("Get-RemoteMailbox"));
        Assert.Empty(_h.CallsTo(SetRemote));
        Assert.Empty(_h.CallsTo("Set-Mailbox"));
        Assert.Equal("RoomType:Standard", Text(RoomObject[Tag]));

        // Its row: not a failure, not managed, nothing sent, and no value that reads as written or as cleared.
        var (tip, _) = SideRows(result, room);
        Assert.Equal("Success", Field(tip!.Value, "result"));
        Assert.Equal("NotManaged", Field(tip.Value, ConferenceRoomService.SideStateAuditKey));
        Assert.Equal("NotManaged", Field(tip.Value, ConferenceRoomService.MailTipChangeAuditKey));
        Assert.Equal("False", Field(tip.Value, "mutationAttempted"));
        Assert.Equal(notManaged, Field(tip.Value, ConferenceRoomService.MailTipNotManagedAuditKey));
        Assert.Null(Field(tip.Value, "error"));
        Assert.Null(Field(tip.Value, "old_mailTip"));
        Assert.Null(Field(tip.Value, "new_mailTip"));
    }

    [Fact]
    public async Task WithNoOnPremisesExchangeServerSet_ATypeWithAMailTip_IsPartial_SayingItsTipCannotBeSetUntilAServerIs()
    {
        var service = WithoutOnPremisesExchange("server not set");
        var room = Synced();

        var result = await Apply(service, room);

        // Partial: the type's mail tip is part of what was asked for, and could not be set.
        var notManaged = NotManagedForATypeWithATip();
        Assert.False(result.Success);
        Assert.True(result.Partial);
        Assert.False(result.Undetermined);
        Assert.Equal($"Configured as Video in Exchange Online. {notManaged} {TagNote}", result.Message);
        Assert.Equal(new RoomTypeOnPremOutcome(RoomTypeOnPremState.NotManaged, Sent: false, notManaged, null), result.OnPremMailTip);
        Assert.Equal(new RoomMailTipChange(RoomMailTipAction.NotManaged, null, VideoTip, OnPremises: true), result.MailTip);
        Assert.Equal(RoomMailTipOutcome.NotManaged, result.MailTipOutcome);
        var step = Assert.Single(result.Steps, s => !s.Success);
        Assert.Equal(ConferenceRoomService.MailTipOnPremUnusableStage, step.Stage);
        Assert.Equal(notManaged, step.Error);
        Assert.Equal(0, service.OnPremSessions);
        Assert.Empty(_h.CallsTo(SetRemote));
        // The tag is not held back by the mail tip.
        Assert.Equal("RoomType:Video", Text(RoomObject[Tag]));

        var (tip, _) = SideRows(result, room);
        Assert.Equal("Failed", Field(tip!.Value, "result"));
        Assert.Equal("NotManaged", Field(tip.Value, ConferenceRoomService.SideStateAuditKey));
        Assert.Equal("NotManaged", Field(tip.Value, ConferenceRoomService.MailTipChangeAuditKey));
        Assert.Equal("False", Field(tip.Value, "mutationAttempted"));
        Assert.Equal(notManaged, Field(tip.Value, "error"));
        Assert.Null(Field(tip.Value, ConferenceRoomService.MailTipNotManagedAuditKey));
        Assert.Null(Field(tip.Value, "old_mailTip"));
        Assert.Null(Field(tip.Value, "new_mailTip"));
    }

    [Theory]
    [InlineData(RoomType.Standard, "Success")]
    [InlineData(RoomType.Video, "Failed")]
    public async Task WithNoOnPremisesExchangeServerSet_AnApplyThatStops_StillSaysTheMailTipIsNotManagedHere(RoomType type, string rowFiled)
    {
        _h.Failures["Set-CalendarProcessing"] = ExchangeWriteHarness.Refused("The calendar settings could not be saved.");
        var room = Synced();

        var result = await Apply(WithoutOnPremisesExchange("server not set"), room, type);

        var notManaged = type == RoomType.Standard ? NotManaged() : NotManagedForATypeWithATip();
        Assert.False(result.Success);
        Assert.Equal(
            $"{StoppedAtTheBookingPolicy} The room type was not written on-premises, because the Exchange Online changes did not complete. {notManaged}{ReRun}",
            result.Message);
        Assert.Equal(new RoomTypeOnPremOutcome(RoomTypeOnPremState.NotManaged, Sent: false, notManaged, null), result.OnPremMailTip);
        var (tip, _) = SideRows(result, room);
        Assert.Equal(rowFiled, Field(tip!.Value, "result"));
        Assert.Equal("NotManaged", Field(tip.Value, ConferenceRoomService.SideStateAuditKey));
        Assert.Equal("NotManaged", Field(tip.Value, ConferenceRoomService.MailTipChangeAuditKey));
    }

    [Theory]
    [InlineData(RoomType.Standard, false)]
    [InlineData(RoomType.Video, true)]
    public void WithNoOnPremisesExchangeServerSet_ThePreviewOfASyncedRoom_SaysWhatTheApplyWillSay(RoomType type, bool warnsThatTheApplyWillBePartial)
    {
        var room = new RoomInfo { Email = "room1@contoso.test", MailTip = null, MailTipReported = true, Synced = true };

        var row = WithoutOnPremisesExchange("server not set").BuildTypePreview("room1@contoso.test", "Room 1", type, "GMT Standard Time", "none", "", false, room);

        Assert.Equal(type == RoomType.Standard ? NotManaged() : NotManagedForATypeWithATip(), row.MailTipAction);
        Assert.Equal(
            warnsThatTheApplyWillBePartial,
            row.Warnings.Contains("No on-premises Exchange server is set (OnPremExchange:ServerUri), so the type's mail tip cannot be set on this synced room: the apply will be Partial."));
    }

    [Theory]
    [InlineData(true, "server not an address")]
    [InlineData(false, "server not set")]
    public void ThePreviewSaysNotManaged_OnlyOfASyncedRoom_WhereNoServerIsSetAtAll(bool synced, string server)
    {
        // A server that is set and cannot be used is decided at the apply, as before; a room that is not synced holds
        // its mail tip in Exchange Online, whatever is set.
        var room = new RoomInfo { Email = "room1@contoso.test", MailTip = null, MailTipReported = true, Synced = synced };

        var row = WithoutOnPremisesExchange(server).BuildTypePreview("room1@contoso.test", "Room 1", RoomType.Video, "GMT Standard Time", "none", "", false, room);

        Assert.StartsWith("Set: This is a video conference room.", row.MailTipAction, StringComparison.Ordinal);
        Assert.DoesNotContain(row.Warnings, warning => warning.Contains("OnPremExchange:ServerUri", StringComparison.Ordinal));
    }

    // ---- on-premises Exchange is asked through the controller located for the domain the room's account lives in ----

    private static readonly string RoomController = ExchangeWriteHarness.DomainController("contoso.test");

    [Fact]
    public async Task ARoomOnPremisesExchangeFindsNoRecipientFor_HasItsMailTipNotDone_SayingWhereItWasAsked_AndNamingNoRemedy()
    {
        _h.RemoteMailboxes.Remove(CheckedObject);

        var result = await Apply(new Service(_h), Synced());

        Assert.True(result.Partial);
        Assert.Equal(
            "Configured as Video in Exchange Online. " + NotChecked(
                "on-premises Exchange found no recipient - neither a remote mailbox nor a mailbox - "
                + $"under the Active Directory object {CheckedObject}, asked through {RoomController}, a domain controller of the domain the room's account lives in. "
                + "Either the account is not an Exchange recipient on-premises, or on-premises Exchange does not search the domain it lives in.")
            + $" {TagNote}",
            result.Message);
        // What is not known is not advised on.
        Assert.DoesNotContain("Enable the account", result.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Equal("RoomType:Video", Text(RoomObject[Tag]));
    }

    [Fact]
    public async Task TheRead_TheWrite_AndTheReadBack_AllNameTheControllerLocatedForTheAccountsDomain()
    {
        var result = await Apply(new Service(_h), Synced());

        Assert.True(result.Success, result.Message);
        var onPremises = AllCalls.Where(c => (string)c["__Command"]! is "Get-RemoteMailbox" or SetRemote).ToList();
        Assert.Equal(["Get-RemoteMailbox", SetRemote, "Get-RemoteMailbox"], onPremises.Select(c => (string)c["__Command"]!));
        Assert.All(onPremises, c => Assert.Equal(RoomController, Text(ExchangeWriteHarness.Bound(c, "DomainController"))));
        // Sent as one command each, the controller its last argument.
        var write = Assert.Single(Remote, c => Script(c).Contains(SetRemote, StringComparison.Ordinal));
        Assert.Equal(ConferenceRoomService.OnPremMailTipWriteScript(SetRemote, pinned: true), Script(write));
        Assert.Equal(RoomController, ExchangeWriteHarness.Argument(write, 2));
        Assert.All(Remote.Where(c => Script(c).Contains("Get-RemoteMailbox", StringComparison.Ordinal)), read =>
        {
            Assert.Equal(ConferenceRoomService.OnPremRecipientReadScript("Get-RemoteMailbox", pinned: true), Script(read));
            Assert.Equal(RoomController, ExchangeWriteHarness.Argument(read, 1));
        });
    }

    [Fact]
    public async Task ARoomAccountInAnotherDomainOfTheForest_HasItsMailTipWrittenThroughAControllerOfThatDomain()
    {
        // The account lives in the forest's other domain, which the on-premises session's own scope does not search: asked
        // with no controller named, on-premises Exchange finds no recipient for it.
        const string OtherDomain = "fabrikam.test";
        var otherController = ExchangeWriteHarness.DomainController(OtherDomain);
        RoomObject["DistinguishedName"] = "CN=Room 1,OU=Rooms," + ExchangeWriteHarness.OtherDirectoryDomainDn;
        _h.OnPremRecipientNeedsDomainController = otherController;

        var result = await Apply(new Service(_h), Synced());

        Assert.True(result.Success, result.Message);
        Assert.Equal(VideoTip, Text(_onPremRoom["MailTip"]));
        Assert.All(AllCalls.Where(c => (string)c["__Command"]! is "Get-RemoteMailbox" or SetRemote),
            c => Assert.Equal(otherController, Text(ExchangeWriteHarness.Bound(c, "DomainController"))));
        Assert.Equal(RoomTypeOnPremState.Written, result.OnPremMailTip!.State);
    }
    // ---- rule 5: after the Exchange Online steps; not held back by a failed one; the tag not held back by it ----

    [Fact]
    public async Task WhenTheExchangeOnlineChangesDoNotComplete_NeitherTheMailTipNorTheTagIsWrittenOnPremises_AndEachRowSaysNothingWasSent()
    {
        _h.Failures["Set-CalendarProcessing"] = ExchangeWriteHarness.Refused("The calendar settings could not be saved.");
        var service = new Service(_h);
        var room = Synced();

        var result = await Apply(service, room);

        Assert.False(result.Success);
        Assert.Equal(
            $"{StoppedAtTheBookingPolicy} Neither the mail tip nor the room type was written on-premises, because the Exchange Online changes did not complete.{ReRun}",
            result.Message);
        Assert.Empty(_h.CallsTo(SetRemote));
        Assert.Empty(_h.CallsTo("Set-ADUser"));
        Assert.Equal(1, service.OnPremSessions);
        var notStarted = new RoomTypeOnPremOutcome(RoomTypeOnPremState.NotAttempted, Sent: false, "the Exchange Online changes did not complete", null);
        Assert.Equal(notStarted, result.OnPremMailTip);
        Assert.Equal(notStarted, result.OnPremRoomType);

        var (tip, tag) = SideRows(result, room);
        foreach (var row in new[] { tip!.Value, tag!.Value })
        {
            Assert.Equal("Failed", Field(row, "result"));
            Assert.Equal("NotAttempted", Field(row, ConferenceRoomService.SideStateAuditKey));
            Assert.Equal("False", Field(row, "mutationAttempted"));
            Assert.Null(Field(row, ValidatedMailbox.DirectoryAuditKey));
        }
    }

    [Fact]
    public async Task AFailedExchangeOnlineStep_DoesNotHoldTheMailTipBack_AndWithholdsTheTag_AndTheMessageSaysEach()
    {
        // Exchange Online refuses each permission's Set: the booking policy is in place, the configuration is not complete.
        _h.Failures["Set-MailboxFolderPermission"] = ExchangeWriteHarness.Refused("Exchange Online refused the change.");

        var result = await Apply(new Service(_h), Synced());

        Assert.False(result.Success);
        Assert.True(result.Partial);
        Assert.False(result.Undetermined);
        Assert.Single(_h.CallsTo(SetRemote));
        Assert.Equal(VideoTip, Text(_onPremRoom["MailTip"]));
        Assert.Empty(_h.CallsTo("Set-ADUser"));
        Assert.StartsWith("Partially configured as Video. 6 step(s) failed: ", result.Message, StringComparison.Ordinal);
        Assert.EndsWith(
            $" Written in Exchange Online: the booking policy, the time zone, the working hours. {TipWritten} "
            + "The room type was not written on-premises, because an Exchange Online step failed: the tag is written only once the configuration it names is in place. Re-run after fixing the cause.",
            result.Message, StringComparison.Ordinal);
        Assert.Equal(RoomTypeOnPremState.Written, result.OnPremMailTip!.State);
        Assert.Equal(RoomTypeOnPremState.NotAttempted, result.OnPremRoomType!.State);
        // The object written is the mail tip's, and is named as that: none is recorded written for the withheld tag.
        Assert.Null(result.WrittenDirectoryObject);
        Assert.Equal(CheckedObject, result.MailTipWrittenDirectoryObject);
    }

    [Fact]
    public async Task AMailTipNotKnown_AndATagNotWritten_AreBothTold()
    {
        _h.LostWrites[SetRemote] = true;
        _h.SetAdUserChangesNothing = true;

        var result = await Apply(new Service(_h), Synced());

        Assert.False(result.Success);
        Assert.True(result.Partial);
        Assert.True(result.Undetermined);
        Assert.StartsWith("Configured as Video in Exchange Online. Whether the mail tip was written on-premises is not known: ", result.Message, StringComparison.Ordinal);
        Assert.Contains(" The room type was NOT written on-premises: ", result.Message, StringComparison.Ordinal);
        Assert.EndsWith(" Re-run after fixing the cause.", result.Message, StringComparison.Ordinal);
        Assert.Null(result.WrittenDirectoryObject);
    }

    // ---- rule 6: a room that is not synced is written in Exchange Online alone, and opens nothing on-premises ----

    [Fact]
    public async Task ARoomThatIsNotSynced_HasItsTagAndMailTipWrittenInOneExchangeOnlineWrite_AndOpensNothingOnPremises()
    {
        var service = new Service(_h);

        var result = await Apply(service, CloudOnly());

        Assert.True(result.Success, result.Message);
        Assert.Equal("Configured as Video.", result.Message);
        var write = Assert.Single(_h.CallsTo("Set-Mailbox"));
        Assert.Equal(Checked.ToString("D"), ExchangeWriteHarness.Bound(write, "Identity"));
        Assert.Equal("RoomType:Video", ExchangeWriteHarness.Bound(write, "CustomAttribute9"));
        Assert.Equal(VideoTip, Text(ExchangeWriteHarness.Bound(write, "MailTip")));
        Assert.Equal(0, service.OnPremSessions);
        Assert.Equal(0, service.CredentialRequests);
        Assert.Empty(Remote);
        Assert.Empty(_h.CallsTo("Get-RemoteMailbox"));
        Assert.Empty(_h.CallsTo(SetRemote));
        Assert.Null(result.OnPremMailTip);
        Assert.Null(_onPremRoom["MailTip"]);
    }

    // ---- rule 2: the mail tip's own audit row, in the tag's shapes ----

    private (JsonElement? Tip, JsonElement? Tag) SideRows(RoomOperationResult result, ValidatedMailbox room)
    {
        ConferenceRoomService.LogOnPremRoomType(_h.Audit, @"CONTOSO\operator", "10.0.0.9", "ConferenceRooms_SetType", Typed, "INC1", room, result,
            new Dictionary<string, object?> { ["roomType"] = "Video" });
        var sides = _h.AuditRows().Where(r => r.TryGetProperty(ConferenceRoomService.SideAuditKey, out _)).ToList();
        Assert.All(sides, row =>
        {
            Assert.Equal(ConferenceRoomService.OnPremisesSide, row.GetProperty(ConferenceRoomService.SideAuditKey).GetString());
            Assert.Equal("ConferenceRooms_SetType", row.GetProperty("action").GetString());
            Assert.Equal(Typed, row.GetProperty("target").GetString());
            Assert.Equal(Checked.ToString("D"), row.GetProperty(ValidatedMailbox.AuditKey).GetString());
        });
        JsonElement? Of(string write)
        {
            var rows = sides.Where(r => Field(r, ConferenceRoomService.SideWriteAuditKey) == write).ToList();
            Assert.True(rows.Count <= 1, $"{rows.Count} {write} rows");
            return rows.Count == 1 ? rows[0] : null;
        }
        Assert.Equal(sides.Count, new[] { Of(ConferenceRoomService.MailTipSideWrite), Of(ConferenceRoomService.RoomTypeSideWrite) }.Count(r => r is not null));
        return (Of(ConferenceRoomService.MailTipSideWrite), Of(ConferenceRoomService.RoomTypeSideWrite));
    }

    private static string? Field(JsonElement row, string name) =>
        row.TryGetProperty(name, out var value) && value.ValueKind != JsonValueKind.Null ? value.ToString() : null;

    [Fact]
    public async Task TheMailTipsRow_OfAWrittenTip_NamesTheObjectWritten_BesideTheTagsRow()
    {
        var room = Synced();
        var (tip, tag) = SideRows(await Apply(new Service(_h), room), room);

        Assert.NotNull(tag);
        Assert.Equal("Success", Field(tip!.Value, "result"));
        Assert.Equal("Written", Field(tip.Value, ConferenceRoomService.SideStateAuditKey));
        Assert.Equal(CheckedObject, Field(tip.Value, ValidatedMailbox.DirectoryAuditKey));
        Assert.Null(Field(tip.Value, ConferenceRoomService.AttemptedDirectoryObjectAuditKey));
        Assert.Null(Field(tip.Value, "mutationAttempted"));
        Assert.Null(Field(tip.Value, "error"));
    }

    [Fact]
    public async Task TheMailTipsRow_OfAnUnknownOutcome_IsFiledUndetermined_AndNamesTheObjectItWasSentTo_NotOneWritten()
    {
        _h.MailTipReadBackFailure = "The on-premises server is not operational.";
        var room = Synced();
        var (tip, _) = SideRows(await Apply(new Service(_h), room), room);

        Assert.Equal("Undetermined", Field(tip!.Value, "result"));
        Assert.Equal("Unknown", Field(tip.Value, ConferenceRoomService.SideStateAuditKey));
        Assert.Null(Field(tip.Value, ValidatedMailbox.DirectoryAuditKey));
        Assert.Equal(CheckedObject, Field(tip.Value, ConferenceRoomService.AttemptedDirectoryObjectAuditKey));
        Assert.Contains("could not be read back", Field(tip.Value, "error"), StringComparison.Ordinal);
    }

    [Fact]
    public async Task TheMailTipsRow_OfATipConfirmedInPlace_SaysSo_WhereTheWrittenObjectWouldBeNamed()
    {
        _h.FailsAfterApplying[SetRemote] = "The operation timed out.";
        var room = Synced();
        var (tip, _) = SideRows(await Apply(new Service(_h), room), room);

        Assert.Equal("Success", Field(tip!.Value, "result"));
        Assert.Equal("ConfirmedInPlace", Field(tip.Value, ConferenceRoomService.SideStateAuditKey));
        Assert.Null(Field(tip.Value, ValidatedMailbox.DirectoryAuditKey));
        Assert.StartsWith("The mail tip confirmed in place after Set-RemoteMailbox reported an error", Field(tip.Value, ConferenceRoomService.AttributesConfirmedAuditKey), StringComparison.Ordinal);
    }

    [Fact]
    public async Task AnApplyWithNoMailTipToWriteOrClearOnPremises_HasNoMailTipRow()
    {
        var room = Synced();
        var (tip, tag) = SideRows(await Apply(new Service(_h), room, RoomType.Standard), room);

        Assert.Null(tip);
        Assert.NotNull(tag);
    }

    [Theory]
    [InlineData(RoomType.Video, HandWritten, VideoTip)]
    [InlineData(RoomType.Standard, VideoTip, null)]
    public async Task TheMailTipsRow_OfATipReplacedOrCleared_RecordsWhatTheRoomHeld_AsItsOldValue_AndTheTagsRowDoesNot(RoomType type, string held, string? set)
    {
        _onPremRoom["MailTip"] = held;
        var room = Synced();
        var (tip, tag) = SideRows(await Apply(new Service(_h), room, type), room);

        Assert.Equal("Success", Field(tip!.Value, "result"));
        Assert.Equal(held, Field(tip.Value, "old_mailTip"));
        Assert.Equal(set, Field(tip.Value, "new_mailTip"));
        // The row's other new values are the apply's own.
        Assert.Equal("Video", Field(tip.Value, "new_roomType"));
        Assert.Null(Field(tag!.Value, "old_mailTip"));
        Assert.Null(Field(tag.Value, "new_mailTip"));
        Assert.Equal("Made", Field(tip.Value, ConferenceRoomService.MailTipChangeAuditKey));
        Assert.Null(Field(tag.Value, ConferenceRoomService.MailTipChangeAuditKey));
    }

    [Theory]
    [InlineData(null)]
    [InlineData(VideoTip)]
    public async Task TheMailTipsRow_OfATipSet_RecordsTheTextWritten_AndWhatTheRoomHeldWhenItHeldOne(string? held)
    {
        _onPremRoom["MailTip"] = held;
        var room = Synced();
        var (tip, _) = SideRows(await Apply(new Service(_h), room), room);

        Assert.Equal(VideoTip, Field(tip!.Value, "new_mailTip"));
        Assert.Equal(held, Field(tip.Value, "old_mailTip"));
        Assert.Equal("Made", Field(tip.Value, ConferenceRoomService.MailTipChangeAuditKey));
    }

    [Theory]
    [InlineData("not known", "NotKnown")]
    [InlineData("refused", "NotMade")]
    [InlineData("never sent", "NotMade")]
    public async Task TheMailTipsRow_OfAChangeNotMade_OrNotKnown_KeepsItsPlannedValues_AndSaysWhichItWas(string how, string change)
    {
        _onPremRoom["MailTip"] = HandWritten;
        switch (how)
        {
            case "not known": _h.LostWrites[SetRemote] = true; break;
            case "refused": _h.Failures[SetRemote] = ExchangeWriteHarness.RefusedOnPrem("The mail tip is longer than Exchange allows."); break;
            default: _h.Failures["Set-CalendarProcessing"] = ExchangeWriteHarness.Refused("The calendar settings could not be saved."); break;
        }
        var room = Synced();
        var (tip, _) = SideRows(await Apply(new Service(_h), room), room);

        Assert.Equal(HandWritten, Field(tip!.Value, "old_mailTip"));
        Assert.Equal(VideoTip, Field(tip.Value, "new_mailTip"));
        Assert.Equal(change, Field(tip.Value, ConferenceRoomService.MailTipChangeAuditKey));
    }

    [Fact]
    public async Task NoMailTipValueIsRecorded_OnPremises_WhereTheMailTipWasLeft()
    {
        _onPremRoom["MailTip"] = HandWritten;
        var room = Synced();
        var (tip, tag) = SideRows(await Apply(new Service(_h), room, RoomType.Standard), room);

        Assert.Null(tip);
        Assert.Null(Field(tag!.Value, "old_mailTip"));
        Assert.Null(Field(tag.Value, ConferenceRoomService.MailTipChangeAuditKey));
    }

    // ---- the pure pieces ----

    [Theory]
    [InlineData(null, null)]
    [InlineData("", null)]
    [InlineData("   ", null)]
    [InlineData("This is a video conference room.", "This is a video conference room.")]
    [InlineData("<html>\n<body>\nThis is a video conference room.\n</body>\n</html>", "This is a video conference room.")]
    [InlineData("<HTML><BODY>Tom &amp; Jerry   only</BODY></HTML>", "Tom & Jerry only")]
    [InlineData("<html><body></body></html>", null)]
    public void AMailTipIsComparedByItsText_WhateverWrapperExchangeKeepsItIn(string? reported, string? text) =>
        Assert.Equal(text, ConferenceRoomService.MailTipText(reported));

    [Theory]
    [InlineData("The term 'Set-RemoteMailbox' is not recognized as the name of a cmdlet, function, script file, or operable program.", true)]
    [InlineData("A parameter cannot be found that matches parameter name 'MailTip'.", true)]
    [InlineData("Active Directory operation failed. Additional information: Insufficient access rights to perform the operation. INSUFF_ACCESS_RIGHTS", true)]
    [InlineData("You don't have sufficient permissions. This operation can only be performed by a manager.", true)]
    [InlineData("The operation couldn't be performed because object 'x' couldn't be found on 'dc1'.", false)]
    [InlineData("The mail tip is longer than Exchange allows.", false)]
    public void ARefusalForMissingRights_IsToldFromAnyOther(string message, bool missingRights)
    {
        Assert.Equal(missingRights, ConferenceRoomService.IsMissingRights(new InvalidOperationException(message)));
        Assert.Equal(missingRights, ConferenceRoomService.IsMissingRights(new InvalidOperationException("The remote command failed.", new InvalidOperationException(message))));
    }

    [Theory]
    [InlineData("A parameter cannot be found that matches parameter name 'DomainController'.", true)]
    [InlineData("A parameter cannot be found that matches parameter name 'MailTip'.", false)]
    [InlineData("The term 'Get-RemoteMailbox' is not recognized as a name of a cmdlet, function, script file, or executable program.", false)]
    [InlineData("The domain controller dc1.contoso.test could not be reached.", false)]
    public void ARefusalOfTheDomainControllerParameter_IsToldFromAnyOther(string message, bool refusesTheParameter)
    {
        Assert.Equal(refusesTheParameter, ConferenceRoomService.LacksDomainControllerParameter(new InvalidOperationException(message)));
        Assert.Equal(refusesTheParameter, ConferenceRoomService.LacksDomainControllerParameter(new InvalidOperationException("The remote command failed.", new InvalidOperationException(message))));
    }

    [Fact]
    public void ACommandTheSessionDoesNotHold_IsARefusalForMissingRights() =>
        Assert.True(ConferenceRoomService.IsMissingRights(new CommandNotFoundException("no such command")));
}
