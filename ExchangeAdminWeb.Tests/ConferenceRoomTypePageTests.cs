using System.Collections;
using System.Management.Automation.Runspaces;
using System.Reflection;
using System.Security.Claims;
using System.Text.Json;
using ExchangeAdminWeb.Models;
using ExchangeAdminWeb.Services;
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
/// The Conference Rooms page's single-room Room Type apply, driven for real: what it files in the audit for each outcome
/// of a synced room's apply, and what it tells the administrators.
/// </summary>
/// <remarks>
/// A real <see cref="Page"/> with its injected services set through reflection and its handler invoked, over the real
/// <see cref="ConferenceRoomService"/> on <see cref="ExchangeWriteHarness"/>, the real <see cref="ConferenceRoomBinder"/>
/// (its Exchange resolver and its account binding scripted to the room) and the real audit, read back from its file. The
/// module credential is the test's and the directory is the harness's stand-in: nothing here reaches Exchange, a
/// directory, a vault or the network, and the email service is a substitute.
/// </remarks>
public sealed class ConferenceRoomTypePageTests : IDisposable
{
    private const string Typed = "room1@contoso.test";
    private static readonly Guid Checked = Guid.Parse("0f0f0f0f-1111-4222-8333-444444444444");
    private const string CheckedObject = "5a5a5a5a-0000-4000-8000-000000000001";
    private const string Action = "ConferenceRooms_SetType";

    private readonly ExchangeWriteHarness _h = new();
    private readonly ActivityProgressService _progress = new();
    private EmailService? _email;

    public ConferenceRoomTypePageTests()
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
        _progress.Dispose();
        _h.Dispose();
    }

    // ---- what the page files for each outcome ----

    [Fact]
    public async Task AWrittenTag_FilesTheApplysRow_AndTheOnPremisesSidesRow_NamingTheObjectWritten()
    {
        var banner = await Apply(new Service(_h));

        Assert.True(banner.Success, banner.Message);
        var (main, side) = Rows();
        Assert.Equal("Success", Field(main, "result"));
        Assert.Equal(CheckedObject, Field(main, ValidatedMailbox.DirectoryAuditKey));
        Assert.Equal(Checked.ToString("D"), Field(main, ValidatedMailbox.AuditKey));
        Assert.Equal("Standard", Field(main, "new_roomType"));
        Assert.Null(Field(main, "refusedAt"));

        Assert.NotNull(side);
        Assert.Equal("Success", Field(side.Value, "result"));
        Assert.Equal("Written", Field(side.Value, ConferenceRoomService.SideStateAuditKey));
        Assert.Equal(CheckedObject, Field(side.Value, ValidatedMailbox.DirectoryAuditKey));
        Assert.Equal("operator", Field(side.Value, "user"));
        Assert.Equal("10.0.0.5", Field(side.Value, "ip"));
        Assert.Equal("INC100", Field(side.Value, "ticket"));
        Assert.Equal(Typed, Field(side.Value, "target"));
        Assert.Null(Field(side.Value, "mutationAttempted"));
    }

    [Fact]
    public async Task AnOutcomeThatIsNotKnown_IsFiledUndetermined_OnBothRows_AndNamesNoObjectWritten()
    {
        _h.AttributeReadBackFailure = "The server is not operational.";

        var banner = await Apply(new Service(_h));

        Assert.False(banner.Success);
        Assert.True(banner.Undetermined);
        var (main, side) = Rows();
        Assert.Equal("Undetermined", Field(main, "result"));
        Assert.Equal(banner.Message, Field(main, "error"));
        Assert.Null(Field(main, ValidatedMailbox.DirectoryAuditKey));

        Assert.NotNull(side);
        Assert.Equal("Undetermined", Field(side.Value, "result"));
        Assert.Equal("Unknown", Field(side.Value, ConferenceRoomService.SideStateAuditKey));
        Assert.Null(Field(side.Value, ValidatedMailbox.DirectoryAuditKey));
        Assert.Equal(CheckedObject, Field(side.Value, ConferenceRoomService.AttemptedDirectoryObjectAuditKey));
        Assert.Null(Field(side.Value, "mutationAttempted"));
    }

    [Fact]
    public async Task AnExchangeOnlineWriteSentAndNotAnswered_FilesTheApplysRowUndetermined_AndTheOnPremisesSideAsNotSent()
    {
        _h.Failures["Set-MailboxCalendarConfiguration"] = new HttpRequestException("The session was closed before the command completed.");

        var banner = await Apply(new Service(_h));

        Assert.False(banner.Success);
        Assert.True(banner.Undetermined);
        Assert.Contains("Outcome not known: the working hours.", banner.Message, StringComparison.Ordinal);
        var (main, side) = Rows();
        Assert.Equal("Undetermined", Field(main, "result"));
        // The apply's own trace operation completes as its row is filed, not Failed.
        Assert.Equal("Undetermined", Field(_h.CompletionOf(main), "result"));
        Assert.Equal(banner.Message, Field(main, "error"));
        Assert.Null(Field(main, "refusedAt"));

        Assert.NotNull(side);
        Assert.Equal("Failed", Field(side.Value, "result"));
        Assert.Equal("NotAttempted", Field(side.Value, ConferenceRoomService.SideStateAuditKey));
        Assert.Equal("False", Field(side.Value, "mutationAttempted"));
        // The booking policy and the rest were written, the working hours are not known, and the on-premises side was never
        // sent: the unanswered write is not the one thing not done, so the mail says PARTIAL - NOT CONFIRMED.
        var call = Assert.Single(_email!.ReceivedCalls(), c => c.GetMethodInfo().Name == nameof(EmailService.SendModuleNotificationAsync));
        Assert.Equal(ConferenceRoomService.PartialNotConfirmedNotice, call.GetArguments()[4]);
        Assert.Equal(banner.Message, call.GetArguments()[7]);
        Assert.Contains(RoomTypeOnPremisesWords, ((IReadOnlyDictionary<string, string>)call.GetArguments()[6]!)[ConferenceRoomService.NotAttemptedNotificationRow], StringComparison.Ordinal);
    }

    private const string RoomTypeOnPremisesWords = "the room type on-premises";

    [Theory]
    [InlineData("sync state not read", ConferenceRoomService.SyncStateRefusalStep)]
    [InlineData("no AD credential", ConferenceRoomService.OnPremPreflightRefusalStep)]
    public async Task AnApplyRefusedBeforeAnyWrite_FilesOneRow_AsARefusal_AndNoOnPremisesRow(string why, string refusedAt)
    {
        var service = new Service(_h) { NoCredential = why == "no AD credential" };

        var banner = await Apply(service, synced: why == "sync state not read" ? null : true);

        Assert.False(banner.Success);
        Assert.EndsWith(" Nothing was written.", banner.Message, StringComparison.Ordinal);
        Assert.Empty(_h.Writes);
        var (main, side) = Rows();
        Assert.Null(side);
        Assert.Equal("Failed", Field(main, "result"));
        Assert.Equal(banner.Message, Field(main, "error"));
        Assert.Equal(refusedAt, Field(main, "refusedAt"));
        Assert.Equal("False", Field(main, "mutationAttempted"));
    }

    [Fact]
    public async Task ACredentialLookupThatThrowsDuringThePreCheck_WritesNothing_AndIsFiledAsARefusal_AsACredentialThatCameBackAsNoneIs()
    {
        var logger = new ThrownLog();
        var service = new Service(_h, logger) { CredentialLookupThrows = new InvalidOperationException("The vault could not be reached.") };

        var banner = await Apply(service);

        // A refusal before any write, in the pre-check's own words: the credential could not be read. The throw's words are
        // the secret store's, and go to the application log, with the room, not to the banner or the audit.
        const string Refusal = "The on-prem AD credential for Conference Rooms could not be read: the lookup failed (the application log has its reason). "
            + "The room type could not be written. Nothing was written.";
        Assert.False(banner.Success);
        Assert.False(banner.Partial);
        Assert.False(banner.Undetermined);
        Assert.Equal(Refusal, banner.Message);
        Assert.Equal(ConferenceRoomService.OnPremPreflightRefusalStep, banner.RefusedBeforeWrite);
        Assert.Empty(_h.Writes);
        Assert.Equal(0, _h.DirectoryRunspacesOpened);
        var (main, side) = Rows();
        Assert.Null(side);
        Assert.Equal("Failed", Field(main, "result"));
        Assert.Equal(Refusal, Field(main, "error"));
        Assert.Equal(ConferenceRoomService.OnPremPreflightRefusalStep, Field(main, "refusedAt"));
        Assert.Equal("False", Field(main, "mutationAttempted"));
        var (success, _, error) = Notification();
        Assert.False(success);
        Assert.Equal(Refusal, error);
        var logged = Assert.Single(logger.Thrown);
        Assert.Equal("The vault could not be reached.", logged.Exception.Message);
        Assert.Contains(Typed, logged.Message, StringComparison.Ordinal);
    }

    /// <summary>The service's log lines that carry an exception: what a pre-check's refusal keeps from the operator.</summary>
    private sealed class ThrownLog : Microsoft.Extensions.Logging.ILogger<ConferenceRoomService>
    {
        public List<(string Message, Exception Exception)> Thrown { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(Microsoft.Extensions.Logging.LogLevel logLevel) => true;

        public void Log<TState>(Microsoft.Extensions.Logging.LogLevel logLevel, Microsoft.Extensions.Logging.EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            if (exception is not null)
                lock (Thrown) Thrown.Add((formatter(state, exception), exception));
        }
    }

    // ---- what the page tells the administrators ----

    [Fact]
    public async Task ATagConfirmedInPlaceAfterAWriteError_IsToldToTheAdministratorsAsThat_OnARowOfItsOwn()
    {
        _h.SetAdUserFailsAfterApplying = "The operation was aborted because the client side timeout limit was exceeded.";

        var banner = await Apply(new Service(_h));

        Assert.True(banner.Success, banner.Message);
        var (success, details, error) = Notification();
        Assert.True(success);
        Assert.Null(error);
        Assert.Equal(Typed, details["Room"]);
        Assert.Equal(banner.DirectoryAttributesConfirmed, details[ConferenceRoomService.RoomTypeConfirmedNotificationRow]);
        Assert.StartsWith("The room type confirmed in place after Set-ADUser reported an error (", details[ConferenceRoomService.RoomTypeConfirmedNotificationRow], StringComparison.Ordinal);
        Assert.False(details.ContainsKey(ConferenceRoomService.AttributesConfirmedNotificationRow));
    }

    [Fact]
    public async Task ASyncedRoomsMailTip_WrittenOnPremises_HasARowOfItsOwn_BesideTheTagsRow()
    {
        var banner = await Apply(new Service(_h), type: "Video");

        Assert.True(banner.Success, banner.Message);
        var (main, tag, mailTip) = AllRows();
        Assert.Equal("Success", Field(main, "result"));
        Assert.Equal(CheckedObject, Field(main, ValidatedMailbox.DirectoryAuditKey));
        Assert.NotNull(tag);
        Assert.Equal("Written", Field(tag.Value, ConferenceRoomService.SideStateAuditKey));
        Assert.NotNull(mailTip);
        Assert.Equal("Success", Field(mailTip.Value, "result"));
        Assert.Equal("Written", Field(mailTip.Value, ConferenceRoomService.SideStateAuditKey));
        Assert.Equal(CheckedObject, Field(mailTip.Value, ValidatedMailbox.DirectoryAuditKey));
        Assert.Equal("operator", Field(mailTip.Value, "user"));
        Assert.Equal("INC100", Field(mailTip.Value, "ticket"));
        Assert.Equal(Typed, Field(mailTip.Value, "target"));
        Assert.Equal(["Room"], Notification().Details.Keys);
    }

    [Fact]
    public async Task ASyncedRoomsMailTip_WhoseOutcomeIsNotKnown_FilesTheApplyAndItsOwnRowUndetermined()
    {
        _h.MailTipReadBackFailure = "The on-premises server is not operational.";

        var banner = await Apply(new Service(_h), type: "Video");

        Assert.False(banner.Success);
        Assert.True(banner.Undetermined);
        var (main, tag, mailTip) = AllRows();
        Assert.Equal("Undetermined", Field(main, "result"));
        Assert.Equal("Undetermined", Field(mailTip!.Value, "result"));
        Assert.Equal(CheckedObject, Field(mailTip.Value, ConferenceRoomService.AttemptedDirectoryObjectAuditKey));
        Assert.Equal("Success", Field(tag!.Value, "result"));
    }

    [Fact]
    public async Task AMailTipConfirmedInPlaceAfterAWriteError_IsToldToTheAdministratorsAsThat_OnARowOfItsOwn()
    {
        _h.FailsAfterApplying["Set-RemoteMailbox"] = "The operation timed out.";

        var banner = await Apply(new Service(_h), type: "Video");

        Assert.True(banner.Success, banner.Message);
        var (success, details, error) = Notification();
        Assert.True(success);
        Assert.Null(error);
        Assert.Equal(["Room", ConferenceRoomService.MailTipConfirmedNotificationRow], details.Keys);
        Assert.StartsWith("The mail tip confirmed in place after Set-RemoteMailbox reported an error (", details[ConferenceRoomService.MailTipConfirmedNotificationRow], StringComparison.Ordinal);
    }

    // ---- a mail tip the apply replaces or clears is the old value of the row that records its side ----

    private const string VideoTip = "This is a video conference room.";
    private const string HandWritten = "Closed for renovation until March";

    [Theory]
    [InlineData("Video", HandWritten, VideoTip)]
    [InlineData("Standard", VideoTip, null)]
    public async Task AMailTipReplacedOrClearedInExchangeOnline_IsTheApplysRowsOldValue_WithTheTypesAsItsNew(string type, string held, string? set)
    {
        ((Hashtable)_h.Mailboxes[Checked.ToString("D")]!)["MailTip"] = held;

        var banner = await Apply(new Service(_h), synced: false, type: type);

        Assert.True(banner.Success, banner.Message);
        var (main, tag, mailTip) = AllRows();
        Assert.Null(tag);
        Assert.Null(mailTip);
        Assert.Equal("Success", Field(main, "result"));
        Assert.Equal(held, Field(main, "old_mailTip"));
        Assert.Equal(set, Field(main, "new_mailTip"));
        Assert.Equal(type, Field(main, "new_roomType"));
        Assert.Equal("Made", Field(main, ConferenceRoomService.MailTipChangeAuditKey));
    }

    [Theory]
    [InlineData(null)]
    [InlineData(VideoTip)]
    public async Task ATypesMailTipSetOnARoom_IsFiledAsTheNewValue_WithWhatTheRoomHeld_AndThatItWasMade(string? held)
    {
        ((Hashtable)_h.Mailboxes[Checked.ToString("D")]!)["MailTip"] = held;

        var banner = await Apply(new Service(_h), synced: false, type: "Video");

        Assert.True(banner.Success, banner.Message);
        var (main, _, _) = AllRows();
        // The text written is recorded even where it replaced nothing; the old value is what the room held, when it held one.
        Assert.Equal(VideoTip, Field(main, "new_mailTip"));
        Assert.Equal(held, Field(main, "old_mailTip"));
        Assert.Equal("Made", Field(main, ConferenceRoomService.MailTipChangeAuditKey));
    }

    [Theory]
    [InlineData(HandWritten)]
    [InlineData(null)]
    public async Task NoMailTipValueIsFiled_WhereNoMailTipWriteWasPlanned(string? held)
    {
        ((Hashtable)_h.Mailboxes[Checked.ToString("D")]!)["MailTip"] = held;

        var banner = await Apply(new Service(_h), synced: false, type: "Standard");

        Assert.True(banner.Success, banner.Message);
        var (main, _, _) = AllRows();
        Assert.Null(Field(main, "old_mailTip"));
        Assert.Null(Field(main, "new_mailTip"));
        Assert.Null(Field(main, ConferenceRoomService.MailTipChangeAuditKey));
    }

    [Theory]
    [InlineData(false, "NotMade", "Failed")]
    [InlineData(true, "NotKnown", "Undetermined")]
    public async Task AMailTipChangeThatWasPlannedAndNotMade_OrNotKnown_KeepsItsPlannedValues_AndSaysWhichItWas(bool answerLost, string change, string filed)
    {
        // The type's mail tip goes in the tag's write: Exchange Online refuses it, or its answer does not come back.
        ((Hashtable)_h.Mailboxes[Checked.ToString("D")]!)["MailTip"] = HandWritten;
        _h.Failures["Set-Mailbox"] = answerLost
            ? new HttpRequestException("The request was not answered.")
            : ExchangeWriteHarness.Refused("The mailbox is locked for changes.");

        var banner = await Apply(new Service(_h), synced: false, type: "Video");

        Assert.False(banner.Success);
        var (main, _, _) = AllRows();
        Assert.Equal(filed, Field(main, "result"));
        // The values are the change as planned; the structured field says what became of it.
        Assert.Equal(HandWritten, Field(main, "old_mailTip"));
        Assert.Equal(VideoTip, Field(main, "new_mailTip"));
        Assert.Equal(change, Field(main, ConferenceRoomService.MailTipChangeAuditKey));
    }

    [Fact]
    public async Task TheApplysRow_NamesTheObjectTheMailTipWasWrittenOn_ApartFromTheTags_WhichWasWithheld()
    {
        // An Exchange Online step fails, so the tag is withheld; the mail tip is written all the same, on the same account.
        _h.Failures["Set-MailboxFolderPermission"] = ExchangeWriteHarness.Refused("Exchange Online refused the change.");

        var banner = await Apply(new Service(_h), type: "Video");

        Assert.True(banner.Partial);
        var (main, tag, mailTip) = AllRows();
        // The apply's own row does not say an object was written for the tag: the identifier it carries is the mail tip's, by name.
        Assert.Null(Field(main, ValidatedMailbox.DirectoryAuditKey));
        Assert.Equal(CheckedObject, Field(main, ConferenceRoomService.MailTipDirectoryAuditKey));
        Assert.Equal("NotAttempted", Field(tag!.Value, ConferenceRoomService.SideStateAuditKey));
        Assert.Null(Field(tag.Value, ValidatedMailbox.DirectoryAuditKey));
        Assert.Equal(CheckedObject, Field(mailTip!.Value, ValidatedMailbox.DirectoryAuditKey));
        Assert.Equal("Made", Field(mailTip.Value, ConferenceRoomService.MailTipChangeAuditKey));
    }

    [Fact]
    public async Task TheApplysRow_OfATagConfirmedInPlace_NamesNoObjectWrittenForTheTag_AndTheMailTipsByName()
    {
        _h.SetAdUserFailsAfterApplying = "The operation was aborted because the client side timeout limit was exceeded.";

        var banner = await Apply(new Service(_h), type: "Video");

        Assert.True(banner.Success, banner.Message);
        var (main, _, _) = AllRows();
        Assert.Null(Field(main, ValidatedMailbox.DirectoryAuditKey));
        Assert.NotNull(Field(main, ConferenceRoomService.AttributesConfirmedAuditKey));
        Assert.Equal(CheckedObject, Field(main, ConferenceRoomService.MailTipDirectoryAuditKey));
    }

    [Fact]
    public async Task ASyncedRoomsMailTip_ReplacedOnPremises_IsTheOldValueOfItsOwnRow_NotOfTheApplysRow()
    {
        _h.RemoteMailboxes.Remove(CheckedObject);
        _h.AddRemoteMailbox(CheckedObject, HandWritten);

        var banner = await Apply(new Service(_h), type: "Video");

        Assert.True(banner.Success, banner.Message);
        var (main, tag, mailTip) = AllRows();
        Assert.Equal(HandWritten, Field(mailTip!.Value, "old_mailTip"));
        Assert.Equal(VideoTip, Field(mailTip.Value, "new_mailTip"));
        Assert.Equal("Video", Field(mailTip.Value, "new_roomType"));
        Assert.Null(Field(main, "old_mailTip"));
        Assert.Null(Field(main, "new_mailTip"));
        Assert.Null(Field(main, ConferenceRoomService.MailTipChangeAuditKey));
        Assert.Null(Field(tag!.Value, "old_mailTip"));
        Assert.Equal("Made", Field(mailTip.Value, ConferenceRoomService.MailTipChangeAuditKey));
        // Both writes went to the one account: the apply's own row names it for the tag, and again for the mail tip.
        Assert.Equal(CheckedObject, Field(main, ValidatedMailbox.DirectoryAuditKey));
        Assert.Equal(CheckedObject, Field(main, ConferenceRoomService.MailTipDirectoryAuditKey));
    }

    [Fact]
    public void TheTypeCsvPreview_BuildsEachRowFromTheRoomItRead_AndItsMailTipColumnSaysWhatWillHappen()
    {
        var page = File.ReadAllText(AuditCategoryFilingTests.FindRepoFile("Components", "Pages", "ConferenceRooms.razor"));

        Assert.Contains("if (info != null) { resolved = true; displayName = info.DisplayName; room = info; }", page, StringComparison.Ordinal);
        Assert.Contains("row.Site, row.Arbiter, row.RemoveExistingPermissions, room);", page, StringComparison.Ordinal);
        Assert.Contains("title=\"@row.MailTipAction\">@row.MailTipAction</small>", page, StringComparison.Ordinal);
    }

    [Fact]
    public void TheRoomTypePanesNote_SaysWhatBecomesOfAMailTip_AndThatTheTagIsWithheld_WithinANotesLimits()
    {
        var page = File.ReadAllText(AuditCategoryFilingTests.FindRepoFile("Components", "Pages", "ConferenceRooms.razor"));
        var note = Assert.Single(System.Text.RegularExpressions.Regex.Matches(page, "<p class=\"text-muted small mb-3\">([^<]*mail tip[^<]*)</p>")).Groups[1].Value;

        Assert.Contains("A type's mail tip replaces the room's; a type with none clears only one that matches a room-type template or current setting.", note, StringComparison.Ordinal);
        Assert.Contains("A synced room's tag is written on its AD account and withheld when a step fails; its mail tip is managed only if an on-premises Exchange server is set.", note, StringComparison.Ordinal);
        Assert.Contains("README", note, StringComparison.Ordinal);
        // A page note: at most three sentences, under 350 characters.
        Assert.True(note.Length < 350, $"the note is {note.Length} characters");
        Assert.Equal(3, note.Split(". ", StringSplitOptions.RemoveEmptyEntries).Length);
    }

    [Fact]
    public async Task ACleanApply_TellsTheAdministratorsTheRoomAlone()
    {
        await Apply(new Service(_h));

        var (success, details, error) = Notification();
        Assert.True(success);
        Assert.Null(error);
        Assert.Equal(["Room"], details.Keys);
    }

    // ---- the harness ----

    /// <summary>The room service with its credential and directory runspace replaced by the harness.</summary>
    private sealed class Service : ConferenceRoomService
    {
        private readonly ExchangeWriteHarness _h;

        public Service(ExchangeWriteHarness h, Microsoft.Extensions.Logging.ILogger<ConferenceRoomService>? logger = null)
            : base(h.Pool, null!, h.ModuleConfig, null!, h.Trace, h.ConfigWithOnPremExchange(), logger ?? NullLogger<ConferenceRoomService>.Instance)
        {
            _h = h;
            MailTipReadBackPause = _ => { }; // no test sleeps
        }

        public bool NoCredential;
        public Exception? CredentialLookupThrows;

        protected override Task<(string username, string password, string domain)?> GetModuleCredentialsAsync(string purpose, CancellationToken cancellationToken) =>
            CredentialLookupThrows is { } thrown
                ? Task.FromException<(string username, string password, string domain)?>(thrown)
                : Task.FromResult<(string username, string password, string domain)?>(NoCredential ? null : ("svc", "secret", "CONTOSO"));

        protected override Runspace OpenDirectoryRunspace() => _h.OpenDirectoryRunspace();

        // The on-premises Exchange session is the harness's: no remoting session is opened.
        protected override void ConnectOnPrem(System.Management.Automation.PowerShell ps, string username, string password, string domain, int maxRetries = 3, CancellationToken cancellationToken = default) =>
            _h.DefineOnPremSession(ps);
    }

    /// <summary>The shared SID binder, binding the room to its account, with the sync state the test gives it.</summary>
    private sealed class RoomBinding(IWebHostEnvironment env, IConfiguration config, ModuleConfigService moduleConfig,
        ProtectedPrincipalRepository repo, DelineaService delinea, bool? synced)
        : ProtectedPrincipalService(env, config, moduleConfig, repo, delinea, NullLogger<ProtectedPrincipalService>.Instance)
    {
        public override Task<(ResolvedDirectoryPrincipal? principal, ResolutionStatus status)> BindSyncedRecipientAsync(
            string identity, ResolvedRecipient recipient) =>
            Task.FromResult<(ResolvedDirectoryPrincipal? principal, ResolutionStatus status)>((
                new ResolvedDirectoryPrincipal("Test", "Room 1", Typed, null, Typed, null, CheckedObject, null, ExchangeGuid: Checked, ExistsOnPrem: synced),
                ResolutionStatus.Resolved));
    }

    private async Task<RoomOperationResult> Apply(ConferenceRoomService service, bool? synced = true, string type = "Standard")
    {
        var env = Substitute.For<IWebHostEnvironment>();
        env.ContentRootPath.Returns(_h.Dir);
        var extLog = new ExtendedLogService(_h.Config, env, TestConfigStore.CreateAppSettings(_h.Dir), NullLogger<ExtendedLogService>.Instance);
        var delinea = new DelineaService(HttpClients(), TestVault.From(_h.Config), NullLogger<DelineaService>.Instance, extLog, _h.Trace);
        var binding = new RoomBinding(env, _h.Config, _h.ModuleConfig, TestConfigStore.CreateProtectedPrincipal(_h.Dir), delinea, synced);

        var page = new Page();
        SetProperty(page, "RoomService", service);
        SetProperty(page, "Audit", _h.Audit);
        SetProperty(page, "ClientInfo", new ExchangeAdminWeb.Services.ClientInfoService { IpAddress = "10.0.0.5" });
        _email = Substitute.For<EmailService>(_h.Config, NullLogger<EmailService>.Instance);
        SetProperty(page, "Email", _email);
        SetProperty(page, "Tickets", new TicketGate(new ServiceNowService(_h.Config, NullLogger<ServiceNowService>.Instance, HttpClients())));
        SetProperty(page, "AuthStateProvider", Authentication());
        SetProperty(page, "AuthorizationService", Authorization());
        SetProperty(page, "Revocation", new ExchangeAdminWeb.Authorization.CircuitRevocation());
        SetProperty(page, "OpTrace", _h.Trace);
        SetProperty(page, "Logger", NullLogger<Page>.Instance);
        // A room that is not synced is bound by what Exchange Online names alone; any other through its account.
        var exchange = synced == false ? ExchangeKnowsACloudOnlyRoom() : RoomBinderFixtures.ExchangeKnowsASyncedRoom(Checked);
        SetProperty(page, "RoomBinder", new ConferenceRoomBinder(exchange, binding, NullLogger<ConferenceRoomBinder>.Instance));
        SetProperty(page, "Progress", _progress);
        SetField(page, "currentUser", @"CONTOSO\operator");
        SetField(page, "clientIpAddress", "10.0.0.5");
        SetField(page, "typeRoomEmail", Typed);
        SetField(page, "typeTicketNumber", "INC100");
        SetField(page, "selectedRoomType", type);
        SetField(page, "typeTimezone", "GMT Standard Time");

        await (Task)typeof(Page).GetMethod("SetSingleRoomType", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(page, null)!;

        return Assert.IsType<RoomOperationResult>(typeof(Page).GetField("result", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(page));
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

    // The apply's own row and, when there is one, the on-premises tag's row: at most one of each.
    private (JsonElement Main, JsonElement? Side) Rows()
    {
        var (main, tag, _) = AllRows();
        return (main, tag);
    }

    // The apply's own row and the on-premises side's rows - the tag's and the mail tip's - at most one of each.
    private (JsonElement Main, JsonElement? Tag, JsonElement? MailTip) AllRows()
    {
        var rows = _h.AuditRows().Where(r => r.GetProperty("action").GetString() == Action).ToList();
        var sides = rows.Where(r => r.TryGetProperty(ConferenceRoomService.SideAuditKey, out _)).ToList();
        var main = Assert.Single(rows, r => !r.TryGetProperty(ConferenceRoomService.SideAuditKey, out _));
        Assert.All(sides, side => Assert.Equal(ConferenceRoomService.OnPremisesSide, side.GetProperty(ConferenceRoomService.SideAuditKey).GetString()));
        JsonElement? Of(string write)
        {
            var written = sides.Where(side => Field(side, ConferenceRoomService.SideWriteAuditKey) == write).ToList();
            Assert.True(written.Count <= 1, $"{written.Count} on-premises {write} rows");
            return written.Count == 1 ? written[0] : null;
        }
        var (tag, mailTip) = (Of(ConferenceRoomService.RoomTypeSideWrite), Of(ConferenceRoomService.MailTipSideWrite));
        Assert.Equal(sides.Count, (tag is null ? 0 : 1) + (mailTip is null ? 0 : 1));
        return (main, tag, mailTip);
    }

    private static string? Field(JsonElement row, string name) =>
        row.TryGetProperty(name, out var value) && value.ValueKind != JsonValueKind.Null ? value.ToString() : null;

    // The one admin notification the apply sent: its outcome, its detail rows and its error.
    private (bool Success, IReadOnlyDictionary<string, string> Details, string? Error) Notification()
    {
        var call = Assert.Single(_email!.ReceivedCalls(), c => c.GetMethodInfo().Name == nameof(EmailService.SendAdminNotificationAsync)
            && (c.GetArguments()[2] as string) == Action);
        var arguments = call.GetArguments();
        return ((bool)arguments[3]!, (IReadOnlyDictionary<string, string>)arguments[5]!, (string?)arguments[6]);
    }

    private static IHttpClientFactory HttpClients()
    {
        var factory = Substitute.For<IHttpClientFactory>();
        factory.CreateClient(Arg.Any<string>()).Returns(_ => new HttpClient());
        return factory;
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
        service.AuthorizeAsync(Arg.Any<ClaimsPrincipal>(), Arg.Any<object?>(), Arg.Any<string>()).Returns(AuthorizationResult.Success());
        return service;
    }

    private static void SetProperty(Page page, string name, object value) =>
        typeof(Page).GetProperty(name, BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(page, value);

    private static void SetField(Page page, string name, object? value) =>
        typeof(Page).GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(page, value);
}
