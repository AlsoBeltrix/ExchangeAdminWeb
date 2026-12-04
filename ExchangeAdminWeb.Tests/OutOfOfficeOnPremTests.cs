using System.Collections;
using System.Management.Automation;
using System.Reflection;
using System.Security.Claims;
using System.Text.Json;
using ExchangeAdminWeb.Models;
using ExchangeAdminWeb.Modules;
using ExchangeAdminWeb.Services;
using ExchangeAdminWeb.Services.Progress;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Page = ExchangeAdminWeb.Components.Pages.OutOfOffice;

namespace ExchangeAdminWeb.Tests;

/// <summary>
/// Out of Office in a hybrid environment: where the mailbox lives is read before its auto-reply is read or written, a
/// mailbox that lives on-premises is read from and written to on-premises Exchange with the module's own credential,
/// and a location that cannot be read is never taken for a cloud mailbox.
/// </summary>
/// <remarks>
/// The service's real reads and writes, driven against <see cref="ExchangeWriteHarness"/>'s stand-in cmdlets on both
/// sides; the page tests drive a real page instance over the same service. The on-premises connect and the credential
/// lookup are replaced in every service made here, so no remoting session, vault or directory is reached.
/// </remarks>
public sealed class OutOfOfficeOnPremTests : IDisposable
{
    private const string Typed = "sales";
    private const string CloudAddress = "cloud@contoso.test";
    private const string OnPremAddress = "onprem@contoso.test";
    private const string Ticket = "INC100";
    private static readonly Guid Cloud = Guid.Parse("0a0a0a0a-1111-4222-8333-444444444444");
    private static readonly Guid OnPrem = Guid.Parse("0b0b0b0b-1111-4222-8333-444444444444");
    private static readonly Guid Vip = Guid.Parse("0c0c0c0c-5555-4666-8777-888888888888");
    private static readonly Guid Nowhere = Guid.Parse("0d0d0d0d-9999-4aaa-8bbb-cccccccccccc");

    private readonly ExchangeWriteHarness _h = new();
    private readonly ActivityProgressService _progress = new();

    public OutOfOfficeOnPremTests()
    {
        _h.AddMailbox(CloudAddress, Cloud);
        _h.AddOnPremMailbox(OnPremAddress, OnPrem);
        // On-premises, the string the operator typed names another mailbox than the one the check validated.
        _h.AddOnPremMailbox("vip@contoso.test", Vip);
        _h.OnPremMailboxes[Typed] = _h.OnPremMailboxes["vip@contoso.test"];
    }

    public void Dispose()
    {
        _progress.Dispose();
        _h.Dispose();
    }

    private static IConfiguration Configuration(bool serverSet) => new ConfigurationBuilder()
        .AddInMemoryCollection(new Dictionary<string, string?> { ["OnPremExchange:ServerUri"] = serverSet ? "http://onprem.invalid/PowerShell" : "" })
        .Build();

    /// <summary>The service with its on-premises credential lookup and connect replaced, each counted.</summary>
    private sealed class Service(ExchangeWriteHarness h, bool serverSet = true, ILogger<OutOfOfficeService>? logger = null)
        : OutOfOfficeService(h.Pool, null!, logger ?? NullLogger<OutOfOfficeService>.Instance, Configuration(serverSet), null!, h.Trace)
    {
        public int Connects;
        public int CredentialLookups;

        /// <summary>What the module's credential lookup answers; a credential unless a test says otherwise.</summary>
        public ModuleCredentialLookup Credential = new(("svc", "secret", "CONTOSO"), ModuleCredentialFailure.None);

        /// <summary>The connect, counted from one, from which every connect fails; none fails unless a test says so.</summary>
        public int? ConnectFailsFrom;

        /// <summary>What every connect throws instead of opening a session; nothing unless a test says so.</summary>
        public Exception? ConnectFailure;

        internal override Task<ModuleCredentialLookup> LookupOnPremCredentialAsync(string purpose, CancellationToken cancellationToken)
        {
            CredentialLookups++;
            return Task.FromResult(Credential);
        }

        /// <summary>Run as each on-premises session is opened, with its number counted from one: where a test acts while one opens.</summary>
        public Action<int>? OnConnect;

        protected override void ConnectOnPrem(PowerShell ps, string username, string password, string domain, int maxRetries = 3, CancellationToken cancellationToken = default)
        {
            OnConnect?.Invoke(Connects + 1);
            if (++Connects >= ConnectFailsFrom)
                throw new InvalidOperationException("Failed to connect to on-prem Exchange at the stand-in after 3 attempts");
            if (ConnectFailure is not null)
                throw ConnectFailure;
            h.DefineOnPremSession(ps);
        }
    }

    /// <summary>The module's real credential lookup over the harness's settings store, with only the connect replaced.</summary>
    private sealed class RealLookup(ExchangeWriteHarness h)
        : OutOfOfficeService(h.Pool, null!, NullLogger<OutOfOfficeService>.Instance, Configuration(serverSet: true),
            new ModuleCredentialService(h.ModuleConfig, null!, NullLogger<ModuleCredentialService>.Instance), h.Trace)
    {
        public int Connects;

        protected override void ConnectOnPrem(PowerShell ps, string username, string password, string domain, int maxRetries = 3, CancellationToken cancellationToken = default)
        {
            Connects++;
            h.DefineOnPremSession(ps);
        }
    }

    private static OutOfOfficeRequest Request(string state = "Enabled", string mailbox = Typed) =>
        OutOfOfficeRequest.FromForm(mailbox, state, "Away until Friday", "Away (external)", new DateTime(2026, 11, 2, 9, 0, 0),
            new DateTime(2026, 11, 6, 17, 0, 0), TimeZoneInfo.Utc, Ticket);

    private static ValidatedMailbox Validated(Guid mailbox) => ExchangeWriteHarness.Validated(mailbox);

    // ---- where the mailbox lives ----------------------------------------------------------------

    [Fact]
    public async Task ACloudMailbox_IsReadAndWrittenInExchangeOnline_AndOpensNoOnPremSession()
    {
        var service = new Service(_h);

        var location = await service.ReadLocationAsync(CloudAddress, Validated(Cloud));
        var before = await service.GetOutOfOfficeAsync(Validated(Cloud), location);
        var write = await service.SetOutOfOfficeAsync(Request(mailbox: CloudAddress), Validated(Cloud), location, WriteAuthorityStandIn.Allowing());
        var checkedStatus = await service.GetOutOfOfficeAsync(CloudAddress);

        Assert.Equal(OutOfOfficeSide.ExchangeOnline, location.Side);
        Assert.Null(before!.Error);
        Assert.True(write.Result.Success, write.Result.Message);
        Assert.Equal($"Auto-reply set to Enabled for {CloudAddress}.", write.Result.Message);
        Assert.Null(checkedStatus.Error);
        Assert.False(checkedStatus.OnPrem);
        Assert.Equal("Enabled", checkedStatus.State);
        Assert.Equal(Cloud.ToString("D"), ExchangeWriteHarness.Bound(Assert.Single(_h.CallsTo("Set-MailboxAutoReplyConfiguration")), "Identity"));
        // Nothing of it went on-premises: no credential was asked for, no session opened, no remote command sent.
        Assert.Equal(0, service.CredentialLookups);
        Assert.Equal(0, service.Connects);
        Assert.Empty(_h.CallsTo("Invoke-Command"));
    }

    [Fact]
    public async Task AMailboxExchangeOnlineDoesNotHold_AndOnPremisesDoes_LivesOnPremises()
    {
        var service = new Service(_h);

        var location = await service.ReadLocationAsync(Typed, Validated(OnPrem));

        Assert.Equal(OutOfOfficeSide.OnPremises, location.Side);
        Assert.Null(location.Refusal);
        // Asked by the validated mailbox's GUID on both sides, never by the string typed.
        Assert.Equal(OnPrem.ToString("D"), ExchangeWriteHarness.Bound(_h.CallsTo("Get-Mailbox")[0], "Identity"));
        Assert.Equal(OnPrem.ToString("D"), ExchangeWriteHarness.Argument(Assert.Single(_h.CallsTo("Invoke-Command")), 0));
    }

    [Fact]
    public async Task AMailboxNeitherSideHolds_IsRefused()
    {
        var location = await new Service(_h).ReadLocationAsync(Typed, Validated(Nowhere));

        Assert.Null(location.Side);
        Assert.Equal(ExchangeServiceBase.LocationUnknown(Typed), location.Refusal);
    }

    [Fact]
    public async Task WithoutAValidatedMailbox_NoLocationIsRead()
    {
        var location = await new Service(_h).ReadLocationAsync(Typed, null);

        Assert.Null(location.Side);
        Assert.Equal(ValidatedMailbox.Refusal(Typed), location.Refusal);
        Assert.Empty(_h.Calls);
    }

    // The location could not be read - Exchange Online did not answer, or on-premises Exchange did not. That is not an
    // answer of "cloud": the change is refused, and with the refusal in hand nothing is read or written on either side.
    [Theory]
    [InlineData("Get-Mailbox", "Exchange Online could not be asked")]
    [InlineData("Get-RemoteMailbox", "on-premises Exchange could not be asked")]
    public async Task ALocationThatCannotBeRead_Refuses_AndIsNeverTakenForACloudMailbox(string failingRead, string names)
    {
        _h.Failures[failingRead] = "The server is busy.";
        var service = new Service(_h);
        // A mailbox neither side holds reaches the on-premises remote-mailbox read; a cloud one stops at the first.
        var mailbox = Validated(failingRead == "Get-Mailbox" ? Cloud : Nowhere);

        var location = await service.ReadLocationAsync(Typed, mailbox);
        var before = await service.GetOutOfOfficeAsync(mailbox, location);
        var write = await service.SetOutOfOfficeAsync(Request(), mailbox, location, WriteAuthorityStandIn.Allowing());

        Assert.Null(location.Side);
        Assert.StartsWith($"Could not determine mailbox location for {Typed}: {names}", location.Refusal, StringComparison.Ordinal);
        Assert.Contains("The server is busy", location.Refusal, StringComparison.Ordinal);
        Assert.EndsWith(ExchangeServiceBase.NothingWritten, location.Refusal, StringComparison.Ordinal);
        Assert.Equal(location.Refusal, before!.Error);
        Assert.False(write.Result.Success);
        Assert.Equal(location.Refusal, write.Result.Message);
        Assert.False(write.Sent);
        Assert.Empty(_h.CallsTo("Get-MailboxAutoReplyConfiguration"));
        Assert.Empty(_h.CallsTo("Set-MailboxAutoReplyConfiguration"));
    }

    [Fact]
    public async Task AStatusCheckOfAMailboxWhoseLocationCannotBeRead_ReadsNothing_AndSaysSo()
    {
        _h.Failures["Get-Mailbox"] = "The server is busy.";

        var result = await new Service(_h).GetOutOfOfficeAsync(CloudAddress);

        Assert.StartsWith($"Could not determine mailbox location for {CloudAddress}: Exchange Online could not be asked", result.Error, StringComparison.Ordinal);
        Assert.EndsWith(OutOfOfficeService.NothingRead, result.Error, StringComparison.Ordinal);
        Assert.Equal("Unknown", result.State);
        Assert.Empty(_h.CallsTo("Get-MailboxAutoReplyConfiguration"));
    }

    [Fact]
    public async Task AWriteOrAReadHandedNoLocation_IsRefused_NotTakenForACloudMailbox()
    {
        var service = new Service(_h);

        var write = await service.SetOutOfOfficeAsync(Request(mailbox: CloudAddress), Validated(Cloud), null, WriteAuthorityStandIn.Allowing());
        var read = await service.GetOutOfOfficeAsync(Validated(Cloud), null);

        Assert.False(write.Result.Success);
        Assert.Equal(OutOfOfficeService.LocationNotRead(CloudAddress, ExchangeServiceBase.NothingWritten), write.Result.Message);
        Assert.False(write.Sent);
        Assert.Equal(OutOfOfficeService.LocationNotRead(Cloud.ToString("D"), OutOfOfficeService.NothingRead), read!.Error);
        Assert.Empty(_h.Calls);
        Assert.Equal(0, _h.Connects);
    }

    // ---- the module's own credential, and the server setting -------------------------------------

    public static TheoryData<ModuleCredentialFailure> CredentialFailures =>
        [ModuleCredentialFailure.SecretIdNotSet, ModuleCredentialFailure.ConfigUnreadable, ModuleCredentialFailure.NotReturned];

    [Theory]
    [MemberData(nameof(CredentialFailures))]
    public async Task WithNoOnPremCredential_AnOnPremMailboxIsRefused_SayingWhatIsMissing_AndNoSessionIsOpened(ModuleCredentialFailure failure)
    {
        var service = new Service(_h) { Credential = new ModuleCredentialLookup(null, failure) };
        var reason = OutOfOfficeService.OnPremCredentialUnavailable(failure);

        var location = await service.ReadLocationAsync(Typed, Validated(OnPrem));
        var checkedStatus = await service.GetOutOfOfficeAsync(OnPremAddress);
        // And a write that reaches the on-premises side all the same - its credential gone since the location was read.
        var write = await service.SetOutOfOfficeAsync(Request(), Validated(OnPrem), OutOfOfficeLocation.OnPremises, WriteAuthorityStandIn.Allowing());
        var read = await service.GetOutOfOfficeAsync(Validated(OnPrem), OutOfOfficeLocation.OnPremises);

        Assert.Null(location.Side);
        Assert.Equal(OutOfOfficeService.OnPremNotAsked(Typed, reason, ExchangeServiceBase.NothingWritten), location.Refusal);
        Assert.Equal(OutOfOfficeService.OnPremNotAsked(OnPremAddress, reason, OutOfOfficeService.NothingRead), checkedStatus.Error);
        Assert.False(write.Result.Success);
        Assert.False(write.Result.Unconfirmed);
        Assert.False(write.Sent);
        Assert.Equal($"{Typed} is an on-premises mailbox, and its auto-reply was not changed: {reason}. Nothing was written.", write.Result.Message);
        Assert.Contains(reason, read!.Error, StringComparison.Ordinal);
        Assert.Equal(0, service.Connects);
        Assert.Empty(_h.CallsTo("Invoke-Command"));
        Assert.Empty(_h.CallsTo("Set-MailboxAutoReplyConfiguration"));
    }

    [Fact]
    public void EachReasonThereIsNoCredential_HasItsOwnWords_AndAnUnreadableSettingIsNotCalledUnset()
    {
        var notSet = OutOfOfficeService.OnPremCredentialUnavailable(ModuleCredentialFailure.SecretIdNotSet);
        var unreadable = OutOfOfficeService.OnPremCredentialUnavailable(ModuleCredentialFailure.ConfigUnreadable);
        var notReturned = OutOfOfficeService.OnPremCredentialUnavailable(ModuleCredentialFailure.NotReturned);

        Assert.Equal("Out of Office has no on-premises Exchange credential (set the DelineaSecretId in its Module Config)", notSet);
        Assert.Contains("could not be read", unreadable, StringComparison.Ordinal);
        Assert.DoesNotContain("has no on-premises Exchange credential", unreadable, StringComparison.Ordinal);
        Assert.Contains("is set, but Delinea returned no credential", notReturned, StringComparison.Ordinal);
        Assert.DoesNotContain("has no on-premises Exchange credential", notReturned, StringComparison.Ordinal);
    }

    [Fact]
    public async Task WithNoOnPremServerSet_AnOnPremMailboxIsRefused_NamingTheSetting_AndNoCredentialIsAsked()
    {
        var service = new Service(_h, serverSet: false);

        var location = await service.ReadLocationAsync(Typed, Validated(OnPrem));
        var write = await service.SetOutOfOfficeAsync(Request(), Validated(OnPrem), OutOfOfficeLocation.OnPremises, WriteAuthorityStandIn.Allowing());

        Assert.Null(location.Side);
        Assert.Equal(OutOfOfficeService.OnPremNotAsked(Typed, ExchangeServiceBase.OnPremNotConfigured, ExchangeServiceBase.NothingWritten), location.Refusal);
        Assert.False(write.Result.Success);
        Assert.False(write.Sent);
        Assert.Contains(ExchangeServiceBase.OnPremNotConfigured, write.Result.Message, StringComparison.Ordinal);
        Assert.Equal(0, service.CredentialLookups);
        Assert.Equal(0, service.Connects);
        Assert.Empty(_h.CallsTo("Invoke-Command"));
    }

    // The module's credential is its own: the secret ID is read from the Out of Office settings, where the catalog
    // declares the field, and a module with none stored is refused as having none - whatever another module holds.
    [Fact]
    public async Task TheCredentialIsTheModulesOwn_ReadFromItsOwnSetting_AndUnsetUntilAnAdministratorSetsIt()
    {
        var field = Assert.Single(new ModuleCatalog().GetById(OutOfOfficeService.ModuleId)!.ConfigFields, f => f.Key == "DelineaSecretId");
        Assert.False(field.Required);
        _h.ModuleConfig.SaveModuleConfig("CalendarPermissions", new Dictionary<string, string> { ["DelineaSecretId"] = "4711" });
        var service = new RealLookup(_h);

        var location = await service.ReadLocationAsync(Typed, Validated(OnPrem));

        Assert.Null(location.Side);
        Assert.Equal(OutOfOfficeService.OnPremNotAsked(Typed,
            OutOfOfficeService.OnPremCredentialUnavailable(ModuleCredentialFailure.SecretIdNotSet), ExchangeServiceBase.NothingWritten), location.Refusal);
        Assert.Equal(0, service.Connects);
    }

    // ---- the on-premises read and write -----------------------------------------------------------

    [Theory]
    [InlineData("Enabled")]
    [InlineData("Scheduled")]
    [InlineData("Disabled")]
    public async Task AnOnPremWrite_IsBoundToTheValidatedMailbox_NotTheStringTyped_AndSucceedsOnItsReadBack(string state)
    {
        var service = new Service(_h);

        var write = await service.SetOutOfOfficeAsync(Request(state), Validated(OnPrem), OutOfOfficeLocation.OnPremises, WriteAuthorityStandIn.Allowing());

        Assert.True(write.Result.Success, write.Result.Message);
        Assert.True(write.Sent);
        Assert.Equal(state == "Disabled" ? $"Auto-reply disabled for {Typed} (on-premises)." : $"Auto-reply set to {state} for {Typed} (on-premises).",
            write.Result.Message);

        // One session of the module's own credential: the write, then its read-back, each one command, each naming the
        // validated mailbox - on-premises the typed string is another mailbox.
        Assert.Equal(1, service.Connects);
        Assert.Equal(1, service.CredentialLookups);
        var sent = _h.CallsTo("Invoke-Command");
        Assert.Equal(2, sent.Count);
        Assert.Equal(OnPrem.ToString("D"), ExchangeWriteHarness.Argument(sent[0], 0));
        Assert.Equal(OnPrem.ToString("D"), ExchangeWriteHarness.Argument(sent[1], 0));
        var written = Assert.Single(_h.CallsTo("Set-MailboxAutoReplyConfiguration"));
        Assert.Equal(OnPrem.ToString("D"), ExchangeWriteHarness.Bound(written, "Identity")?.ToString());
        Assert.Equal(state, ExchangeWriteHarness.Bound(written, "AutoReplyState")?.ToString());
        Assert.Equal(OnPrem.ToString("D"), ExchangeWriteHarness.Bound(Assert.Single(_h.CallsTo("Get-MailboxAutoReplyConfiguration")), "Identity")?.ToString());

        // What the state sends, and nothing else.
        Assert.Equal(state != "Disabled", written.ContainsKey("InternalMessage"));
        Assert.Equal(state != "Disabled", written.ContainsKey("ExternalMessage"));
        Assert.Equal(state == "Scheduled", written.ContainsKey("StartTime"));
        if (state == "Scheduled")
        {
            Assert.Equal(new DateTime(2026, 11, 2, 9, 0, 0, DateTimeKind.Utc), ExchangeWriteHarness.Bound(written, "StartTime"));
            Assert.Equal(new DateTime(2026, 11, 6, 17, 0, 0, DateTimeKind.Utc), ExchangeWriteHarness.Bound(written, "EndTime"));
            // Each as an instant, which an equal clock alone does not show: the Kind is what says so.
            Assert.Equal(DateTimeKind.Utc, Assert.IsType<DateTime>(ExchangeWriteHarness.Bound(written, "StartTime")).Kind);
            Assert.Equal(DateTimeKind.Utc, Assert.IsType<DateTime>(ExchangeWriteHarness.Bound(written, "EndTime")).Kind);
        }

        // The Exchange Online pool was not borrowed for it.
        Assert.Equal(0, _h.Connects);
    }

    [Fact]
    public async Task AnOnPremStatusCheck_ReadsTheSettingsFromOnPremises_AndSaysWhichSide()
    {
        var service = new Service(_h);
        await service.SetOutOfOfficeAsync(Request(mailbox: OnPremAddress), Validated(OnPrem), OutOfOfficeLocation.OnPremises, WriteAuthorityStandIn.Allowing());

        var before = await service.GetOutOfOfficeAsync(Validated(OnPrem), OutOfOfficeLocation.OnPremises);
        var checkedStatus = await service.GetOutOfOfficeAsync(OnPremAddress);

        Assert.Null(before!.Error);
        Assert.Equal("Enabled", before.State);
        Assert.Null(checkedStatus.Error);
        Assert.True(checkedStatus.OnPrem);
        Assert.Equal("Enabled", checkedStatus.State);
        Assert.Equal("Away until Friday", OutOfOfficeService.VisibleText(checkedStatus.InternalMessage));
    }

    // Exchange accepted the write and a read of the mailbox afterwards does not show it: not a success, and not a change
    // that was not made - the result says what is in place. With another state in place the owner is told nothing.
    [Fact]
    public async Task AnOnPremWriteItsReadBackDoesNotShow_IsNotASuccess_AndSaysWhatIsInPlace()
    {
        _h.LostWrites["Set-MailboxAutoReplyConfiguration"] = true;

        var write = await new Service(_h).SetOutOfOfficeAsync(Request(), Validated(OnPrem), OutOfOfficeLocation.OnPremises, WriteAuthorityStandIn.Allowing());

        Assert.False(write.Result.Success);
        Assert.False(write.Result.Unconfirmed);
        Assert.True(write.Sent);
        Assert.Equal($"Partial: on-premises Exchange accepted the auto-reply change for {Typed}, but what is in place is not what was asked. "
            + "The auto-reply in place is Disabled. Not as asked: the state (Disabled in place, Enabled asked); the internal message (none is in place); "
            + "the external message (none is in place). Check its auto-reply before trying again. "
            + "No notice is sent to the mailbox owner: the state in place is not the one asked for.", write.Result.Message);
        Assert.Equal("Disabled", write.InPlace!.State);
        Assert.Empty(write.InPlace.AsAsked);
        Assert.Equal(new[] { "AutoReplyState", "InternalMessage", "ExternalMessage" }, write.InPlace.NotAsAsked);
        Assert.Null(write.OwnerNotice);
    }

    /// <summary>Seeds what the mailbox holds and makes the next write change nothing: a read-back then shows the seed.</summary>
    private void InPlace(string state, string? internalMessage, string? externalMessage, DateTime? start = null, DateTime? end = null)
    {
        static string? Stored(string? message) => message is null ? null : $"<html>\n<body>\n{message}\n</body>\n</html>";
        _h.AutoReplies[OnPrem.ToString("D")] = Held(state, Stored(internalMessage), Stored(externalMessage), start, end);
        _h.LostWrites["Set-MailboxAutoReplyConfiguration"] = true;
    }

    /// <summary>What a mailbox holds, as the stand-in's read answers it; the external audience only when one is given.</summary>
    private static Hashtable Held(string? state, string? internalMessage = null, string? externalMessage = null, DateTime? start = null,
        DateTime? end = null, string? audience = null)
    {
        var held = new Hashtable();
        held["AutoReplyState"] = state;
        held["InternalMessage"] = internalMessage;
        held["ExternalMessage"] = externalMessage;
        held["StartTime"] = start;
        held["EndTime"] = end;
        if (audience is not null)
            held["ExternalAudience"] = audience;
        return held;
    }

    // The auto-reply is on, as asked, with another message than the one sent: written and in place with a difference.
    // The owner is affected - the mailbox is replying - and is told what is in place.
    [Fact]
    public async Task AnOnPremWriteInPlaceWithAnotherMessage_IsInPlaceWithADifference_AndTheOwnerIsToldWhatIsInPlace()
    {
        InPlace("Enabled", "Back on Monday", "Away (external)");

        var write = await new Service(_h).SetOutOfOfficeAsync(Request(), Validated(OnPrem), OutOfOfficeLocation.OnPremises, WriteAuthorityStandIn.Allowing());

        Assert.False(write.Result.Success);
        Assert.False(write.Result.Unconfirmed);
        Assert.Equal($"Partial: on-premises Exchange accepted the auto-reply change for {Typed}, but what is in place is not what was asked. "
            + "The auto-reply in place is Enabled. Not as asked: the internal message (another text is in place). As asked: the state; the external message. "
            + "Check its auto-reply before trying again. The mailbox owner is sent the notice for what is in place.", write.Result.Message);
        Assert.Equal(OutOfOfficeService.AutoReplyRight, Assert.Single(write.Result.AppliedRights!));
        Assert.Equal("Enabled", write.InPlace!.State);
        Assert.Equal(new[] { "AutoReplyState", "ExternalMessage" }, write.InPlace.AsAsked);
        Assert.Equal(new[] { "InternalMessage" }, write.InPlace.NotAsAsked);
        Assert.Equal("Enabled", write.OwnerNotice!.State);
    }

    // A schedule in place with another window: both times are given, and the owner's notice carries the window in
    // place - not the one asked for, which is not what the mailbox will do.
    [Fact]
    public async Task AnOnPremScheduleInPlaceWithAnotherWindow_GivesBothTimes_AndTheOwnersNoticeCarriesTheWindowInPlace()
    {
        InPlace("Scheduled", "Away until Friday", "Away (external)", StartUtc.AddHours(1), EndUtc);

        var write = await new Service(_h).SetOutOfOfficeAsync(Request("Scheduled"), Validated(OnPrem), OutOfOfficeLocation.OnPremises, WriteAuthorityStandIn.Allowing());

        Assert.False(write.Result.Success);
        Assert.Contains("Not as asked: the start time (2026-11-02 10:00 UTC in place, 2026-11-02 09:00 UTC asked). "
            + "As asked: the state; the internal message; the external message; the end time.", write.Result.Message, StringComparison.Ordinal);
        Assert.Equal(new[] { "StartTime" }, write.InPlace!.NotAsAsked);
        var notice = write.OwnerNotice!;
        Assert.Equal(new DateTime(2026, 11, 2, 10, 0, 0), notice.StartTime);
        Assert.Equal(new DateTime(2026, 11, 6, 17, 0, 0), notice.EndTime);
        Assert.Equal(TimeZoneInfo.Utc, notice.ScheduleZone);
    }

    // Everything sent is in place but a time that cannot be compared: nothing is known to differ, so the outcome is
    // unknown - not a success, and not a difference.
    [Fact]
    public async Task AnOnPremScheduleReadBackWithNoTimeZone_IsAnUnknownOutcome_ThatSaysWhatIsInPlace()
    {
        InPlace("Scheduled", "Away until Friday", "Away (external)", new DateTime(2026, 11, 2, 9, 0, 0, DateTimeKind.Unspecified), EndUtc);

        var write = await new Service(_h).SetOutOfOfficeAsync(Request("Scheduled"), Validated(OnPrem), OutOfOfficeLocation.OnPremises, WriteAuthorityStandIn.Allowing());

        Assert.False(write.Result.Success);
        Assert.True(write.Result.Unconfirmed);
        Assert.Null(write.InPlace);
        Assert.Null(write.OwnerNotice);
        Assert.Equal($"On-premises Exchange accepted the auto-reply change for {Typed}, but it could not be confirmed. The auto-reply in place is Scheduled. "
            + "Could not be compared: the start time (2026-11-02 09:00 with no time zone in place; 2026-11-02 09:00 UTC asked). "
            + "As asked: the state; the internal message; the external message; the end time. Check its auto-reply before trying again.", write.Result.Message);
    }

    [Fact]
    public async Task AnOnPremWriteThatCannotBeReadBack_IsAnUnknownOutcome_NotASuccess()
    {
        _h.Failures["Get-MailboxAutoReplyConfiguration"] = "The mailbox database is temporarily unavailable.";

        var write = await new Service(_h).SetOutOfOfficeAsync(Request(), Validated(OnPrem), OutOfOfficeLocation.OnPremises, WriteAuthorityStandIn.Allowing());

        Assert.False(write.Result.Success);
        Assert.True(write.Result.Unconfirmed);
        Assert.Equal(OutOfOfficeService.AutoReplyRight, Assert.Single(write.Result.UnconfirmedRights!));
        Assert.True(write.Sent);
        Assert.Contains("could not be read back to confirm it: The mailbox database is temporarily unavailable", write.Result.Message, StringComparison.Ordinal);
        Assert.Single(_h.CallsTo("Set-MailboxAutoReplyConfiguration"));
    }

    [Fact]
    public async Task AnOnPremWriteExchangeRefuses_IsAFailedChange_AndIsNotReadBack()
    {
        _h.Failures["Set-MailboxAutoReplyConfiguration"] = ExchangeWriteHarness.RefusedOnPrem("The auto-reply could not be saved.");

        var write = await new Service(_h).SetOutOfOfficeAsync(Request(), Validated(OnPrem), OutOfOfficeLocation.OnPremises, WriteAuthorityStandIn.Allowing());

        Assert.False(write.Result.Success);
        Assert.False(write.Result.Unconfirmed);
        Assert.True(write.Sent);
        Assert.Equal($"Failed to change the auto-reply of {Typed} (on-premises): The auto-reply could not be saved.", write.Result.Message);
        Assert.Empty(_h.CallsTo("Get-MailboxAutoReplyConfiguration"));
    }

    [Fact]
    public async Task AnOnPremWriteWhoseSessionBreaksOnceSent_IsAnUnknownOutcome()
    {
        _h.OnPremTransportFailures["Set-MailboxAutoReplyConfiguration"] = "Processing data from remote server stand-in failed.";

        var write = await new Service(_h).SetOutOfOfficeAsync(Request(), Validated(OnPrem), OutOfOfficeLocation.OnPremises, WriteAuthorityStandIn.Allowing());

        Assert.False(write.Result.Success);
        Assert.True(write.Result.Unconfirmed);
        Assert.True(write.Sent);
        Assert.StartsWith($"Whether the auto-reply of {Typed} (on-premises) was changed could not be confirmed:", write.Result.Message, StringComparison.Ordinal);
    }

    // The same two readings by the failure's structure, whatever its words: on-premises Exchange's own refusal that
    // speaks of a session is a failed change, and a timeout that speaks of none is an unknown outcome.
    [Fact]
    public async Task AnOnPremWriteExchangeRefuses_InWordsThatNameASession_IsAFailedChange_NotAnUnknownOutcome()
    {
        _h.Failures["Set-MailboxAutoReplyConfiguration"] = ExchangeWriteHarness.RefusedOnPrem("The connection to the server could not be completed, and the session has ended.");

        var write = await new Service(_h).SetOutOfOfficeAsync(Request(), Validated(OnPrem), OutOfOfficeLocation.OnPremises, WriteAuthorityStandIn.Allowing());

        Assert.False(write.Result.Success);
        Assert.False(write.Result.Unconfirmed, write.Result.Message);
        Assert.True(write.Sent);
        Assert.Equal($"Failed to change the auto-reply of {Typed} (on-premises): The connection to the server could not be completed, and the session has ended.", write.Result.Message);
        Assert.Empty(_h.CallsTo("Get-MailboxAutoReplyConfiguration"));
    }

    [Theory]
    [InlineData("a timeout")]
    [InlineData("a dropped request")]
    [InlineData("an error that shows no answer")]
    public async Task AnOnPremWriteWhoseAnswerNeverCameBack_WithNoWordOfASession_IsAnUnknownOutcome(string how)
    {
        _h.Failures["Set-MailboxAutoReplyConfiguration"] = how switch
        {
            "a timeout" => new TimeoutException("The operation has timed out."),
            "a dropped request" => new IOException("Unable to read data from the transport."),
            _ => "The operation could not be completed.",
        };

        var write = await new Service(_h).SetOutOfOfficeAsync(Request(), Validated(OnPrem), OutOfOfficeLocation.OnPremises, WriteAuthorityStandIn.Allowing());

        Assert.False(write.Result.Success);
        Assert.True(write.Result.Unconfirmed, write.Result.Message);
        Assert.True(write.Sent);
        Assert.StartsWith($"Whether the auto-reply of {Typed} (on-premises) was changed could not be confirmed: ", write.Result.Message, StringComparison.Ordinal);
        Assert.EndsWith(" Check its auto-reply before trying again.", write.Result.Message, StringComparison.Ordinal);
        Assert.Single(_h.CallsTo("Set-MailboxAutoReplyConfiguration"));
        Assert.Empty(_h.CallsTo("Get-MailboxAutoReplyConfiguration"));
    }

    // Before the send, the same kind of failure wrote nothing: it is never an unknown outcome.
    [Fact]
    public async Task AnOnPremWriteWhoseConnectTimesOut_WroteNothing_AndIsNeverAnUnknownOutcome()
    {
        var service = new Service(_h) { ConnectFailure = new TimeoutException("The operation has timed out.") };

        var write = await service.SetOutOfOfficeAsync(Request(), Validated(OnPrem), OutOfOfficeLocation.OnPremises, WriteAuthorityStandIn.Allowing());

        Assert.False(write.Result.Success);
        Assert.False(write.Result.Unconfirmed, write.Result.Message);
        Assert.False(write.Sent);
        Assert.Equal($"{Typed} is an on-premises mailbox, and its auto-reply was not changed: The operation has timed out. Nothing was written.", write.Result.Message);
        Assert.Empty(_h.CallsTo("Invoke-Command"));
    }

    // The cloud write opts in to the pool's retry: an answer that never came back is no reason for one.
    [Theory]
    [InlineData("a timeout")]
    [InlineData("a dropped request")]
    public async Task ACloudWriteWhoseAnswerNeverCameBack_IsNotSentAgain(string how)
    {
        _h.Failures["Set-MailboxAutoReplyConfiguration"] = how == "a timeout"
            ? new TaskCanceledException("The request was canceled due to the configured HttpClient.Timeout of 100 seconds elapsing.")
            : new HttpRequestException("An error occurred while sending the request.");

        var write = await new Service(_h).SetOutOfOfficeAsync(Request(mailbox: CloudAddress), Validated(Cloud), OutOfOfficeLocation.ExchangeOnline, WriteAuthorityStandIn.Allowing());

        Assert.False(write.Result.Success);
        Assert.Single(_h.CallsTo("Set-MailboxAutoReplyConfiguration"));
    }

    [Fact]
    public async Task AnOnPremWriteWhoseSessionCannotBeOpened_WroteNothing_AndSaysSo()
    {
        var service = new Service(_h) { ConnectFailsFrom = 1 };

        var write = await service.SetOutOfOfficeAsync(Request(), Validated(OnPrem), OutOfOfficeLocation.OnPremises, WriteAuthorityStandIn.Allowing());

        Assert.False(write.Result.Success);
        Assert.False(write.Result.Unconfirmed);
        Assert.False(write.Sent);
        Assert.Equal($"{Typed} is an on-premises mailbox, and its auto-reply was not changed: Failed to connect to on-prem Exchange at the stand-in after 3 attempts. Nothing was written.",
            write.Result.Message);
        Assert.Empty(_h.CallsTo("Invoke-Command"));
    }

    // ---- what is known of a cloud write that did not succeed ------------------------------------------

    private void ExchangeOnlineIsSwitchedOff() =>
        _h.Enablement.SaveEnablement(new Dictionary<string, bool> { [ExoConnectionPool.ConfigModuleKey] = false });

    // The pool refused the borrow: the command was never sent, so nothing was written - said, not left as a throw.
    [Fact]
    public async Task ACloudWriteThePoolHandsNoConnectionTo_WroteNothing_AndSaysSo()
    {
        ExchangeOnlineIsSwitchedOff();

        var write = await new Service(_h).SetOutOfOfficeAsync(Request(mailbox: CloudAddress), Validated(Cloud), OutOfOfficeLocation.ExchangeOnline, WriteAuthorityStandIn.Allowing());

        Assert.False(write.Result.Success);
        Assert.False(write.Result.Unconfirmed);
        Assert.False(write.Sent);
        Assert.Equal($"The auto-reply of {CloudAddress} was not changed: Exchange Online module is not enabled. Enable it in Admin Settings and configure "
            + "the connection on the Exchange Online config page. Nothing was written.", write.Result.Message);
        Assert.Empty(_h.CallsTo("Set-MailboxAutoReplyConfiguration"));
    }

    // The command went out and nothing shows Exchange answered it - a request that timed out, or an error that shows
    // neither an answer nor a failed transport: the write may have taken. Unknown, by the shared rule that reads a
    // failure by its structure - not a failed change - and the command is not sent a second time.
    [Theory]
    [InlineData("a timeout")]
    [InlineData("an error that shows no answer")]
    public async Task ACloudWriteWhoseAnswerIsLostOnceSent_IsAnUnknownOutcome_AndIsNotSentAgain(string how)
    {
        _h.Failures["Set-MailboxAutoReplyConfiguration"] = how == "a timeout"
            ? new TaskCanceledException("The request was canceled due to the configured HttpClient.Timeout of 100 seconds elapsing.")
            : "The operation could not be completed.";

        var write = await new Service(_h).SetOutOfOfficeAsync(Request(mailbox: CloudAddress), Validated(Cloud), OutOfOfficeLocation.ExchangeOnline, WriteAuthorityStandIn.Allowing());

        Assert.False(write.Result.Success);
        Assert.True(write.Result.Unconfirmed);
        Assert.True(write.Sent);
        Assert.StartsWith($"Whether the auto-reply of {CloudAddress} was changed could not be confirmed:", write.Result.Message, StringComparison.Ordinal);
        Assert.EndsWith("Check its auto-reply before trying again.", write.Result.Message, StringComparison.Ordinal);
        Assert.Single(_h.CallsTo("Set-MailboxAutoReplyConfiguration"));
    }

    // The only way the cloud write is attempted again after its answer was lost: the shared failure log throws in the
    // pre-flight error's words, which replace the attempt's own error, so the pool sends the write again - and Exchange
    // refuses that second attempt. The first attempt may have landed, so the change is one whose outcome is not known -
    // shown so, recorded Undetermined and mailed NOT CONFIRMED - never Exchange's plain refusal.
    [Fact]
    public async Task ACloudWriteWhoseAnswerIsLost_ThenRefusedOnTheAttemptAFailingLogCausedAgain_StaysAnUnknownOutcome()
    {
        var (page, email, _) = BuildPage(CloudAddress, Cloud);
        SetProperty(page, "OofService", new Service(_h, logger: new FailureLineThrowingLogger()));
        _h.Failures["Set-MailboxAutoReplyConfiguration"] =
            new TaskCanceledException("The request was canceled due to the configured HttpClient.Timeout of 100 seconds elapsing.");
        var sends = 0;
        _h.AtCall = command =>
        {
            if (command == "Set-MailboxAutoReplyConfiguration" && ++sends == 2)
                _h.Failures["Set-MailboxAutoReplyConfiguration"] = ExchangeWriteHarness.Refused("The auto-reply could not be saved.");
        };

        await SetOof(page);

        var shown = GetField<PermissionResult>(page, "setResult");
        Assert.False(shown.Success);
        Assert.True(shown.Unconfirmed, shown.Message);
        Assert.StartsWith($"Whether the auto-reply of {Typed} was changed could not be confirmed:", shown.Message, StringComparison.Ordinal);
        Assert.Contains(shown.Message, Rendered(page), StringComparison.Ordinal);
        var row = SingleRow("OutOfOffice_Set");
        Assert.Equal("Undetermined", row.GetProperty("result").GetString());
        Assert.Equal(shown.Message, row.GetProperty("error").GetString());
        AssertMailedNotConfirmed(Assert.Single(Mails(email, nameof(EmailService.SendAdminNotificationAsync))),
            "SetOutOfOffice_Enabled" + PermissionChangeNotifier.UnconfirmedSuffix);
        Assert.Empty(Mails(email, nameof(EmailService.SendOofNotificationAsync)));
    }

    /// <summary>A logging provider that fails on the first Exchange operation failure line it is given, in the pre-flight error's words.</summary>
    private sealed class FailureLineThrowingLogger : ILogger<OutOfOfficeService>
    {
        private int _failureLines;

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (formatter(state, exception).StartsWith("Exchange operation failed", StringComparison.Ordinal)
                && Interlocked.Increment(ref _failureLines) == 1)
            {
                throw new InvalidOperationException("You must call Connect-ExchangeOnline before calling any other cmdlet.");
            }
        }
    }

    // Exchange Online answered the command with an error - its own refusal, whatever its words: a failed change that
    // was sent, never an unknown outcome.
    [Theory]
    [InlineData("The auto-reply could not be saved.")]
    [InlineData("The connection to the server could not be completed, and the session has ended.")]
    public async Task ACloudWriteExchangeRefuses_IsAFailedChange_ThatWasSent(string refusal)
    {
        _h.Failures["Set-MailboxAutoReplyConfiguration"] = ExchangeWriteHarness.Refused(refusal);

        var write = await new Service(_h).SetOutOfOfficeAsync(Request(mailbox: CloudAddress), Validated(Cloud), OutOfOfficeLocation.ExchangeOnline, WriteAuthorityStandIn.Allowing());

        Assert.False(write.Result.Success);
        Assert.False(write.Result.Unconfirmed, write.Result.Message);
        Assert.True(write.Sent);
        Assert.Contains(refusal.TrimEnd('.'), write.Result.Message, StringComparison.Ordinal);
    }

    // On the page: the pool hands the location read and the read of the state before their connections and refuses
    // the write's. The row says no change was attempted and names no identity written; the administrators are mailed.
    [Fact]
    public async Task ACloudChangeThePoolRefusesAtTheWrite_IsRecordedAsNotAttempted_WithNoIdentityWritten()
    {
        var (page, email, _) = BuildPage(CloudAddress, Cloud);
        _h.AtCall = command => { if (command == "Get-MailboxAutoReplyConfiguration") ExchangeOnlineIsSwitchedOff(); };

        await SetOof(page);

        var shown = GetField<PermissionResult>(page, "setResult");
        Assert.False(shown.Success);
        Assert.StartsWith($"The auto-reply of {Typed} was not changed: Exchange Online module is not enabled", shown.Message, StringComparison.Ordinal);
        Assert.EndsWith("Nothing was written.", shown.Message, StringComparison.Ordinal);
        Assert.Empty(_h.CallsTo("Set-MailboxAutoReplyConfiguration"));
        var row = SingleRow("OutOfOffice_Set");
        Assert.Equal("Failed", row.GetProperty("result").GetString());
        Assert.False(row.GetProperty("mutationAttempted").GetBoolean());
        Assert.False(row.TryGetProperty(ValidatedMailbox.AuditKey, out _));
        var notice = Assert.Single(Mails(email, nameof(EmailService.SendAdminNotificationAsync)));
        Assert.Equal("SetOutOfOffice_Enabled", notice[2]);
        Assert.Equal(false, notice[3]);
        Assert.Empty(Mails(email, nameof(EmailService.SendOofNotificationAsync)));
    }

    [Fact]
    public async Task ACloudChangeWhoseAnswerIsLostOnceSent_IsFiledUndetermined_AndOnlyTheAdministratorsAreMailed()
    {
        var (page, email, _) = BuildPage(CloudAddress, Cloud);
        _h.Failures["Set-MailboxAutoReplyConfiguration"] =
            new TaskCanceledException("The request was canceled due to the configured HttpClient.Timeout of 100 seconds elapsing.");

        await SetOof(page);

        var shown = GetField<PermissionResult>(page, "setResult");
        Assert.False(shown.Success);
        var row = SingleRow("OutOfOffice_Set");
        Assert.Equal("Undetermined", row.GetProperty("result").GetString());
        Assert.Equal(shown.Message, row.GetProperty("error").GetString());
        Assert.Equal(Cloud.ToString("D"), row.GetProperty(ValidatedMailbox.AuditKey).GetString());
        Assert.False(row.TryGetProperty("mutationAttempted", out _));
        AssertMailedNotConfirmed(Assert.Single(Mails(email, nameof(EmailService.SendAdminNotificationAsync))),
            "SetOutOfOffice_Enabled" + PermissionChangeNotifier.UnconfirmedSuffix);
        Assert.Empty(Mails(email, nameof(EmailService.SendOofNotificationAsync)));
    }

    // The cloud command is sent and its answer lost, and the permission is withdrawn straight after the service's ask, so
    // an attempt made again would be refused. None is made: a lost answer is never sent again. The change stays one whose
    // outcome is unknown - on the page, in the row and in the administrators' mail - never a refusal with nothing written
    // and never a failed change.
    [Fact]
    public async Task ACloudChangeWhoseAnswerIsLost_ThenWithdrawn_IsNotSentAgain_AndStaysAnUnknownOutcome()
    {
        var (page, email, _) = BuildPage(CloudAddress, Cloud);
        _h.Failures["Set-MailboxAutoReplyConfiguration"] =
            new TaskCanceledException("The request was canceled due to the configured HttpClient.Timeout of 100 seconds elapsing.");
        _afterAsk = ask => { if (ask == 4) _authorized = false; };

        await SetOof(page);

        Assert.Single(_h.CallsTo("Set-MailboxAutoReplyConfiguration"));
        Assert.Equal(4, _asks);
        var shown = GetField<PermissionResult>(page, "setResult");
        Assert.False(shown.Success);
        Assert.True(shown.Unconfirmed);
        Assert.StartsWith($"Whether the auto-reply of {Typed} was changed could not be confirmed:", shown.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("Nothing was written", shown.Message, StringComparison.Ordinal);
        Assert.Contains(shown.Message, Rendered(page), StringComparison.Ordinal);
        Assert.DoesNotContain(_h.AuditRows(), r => r.TryGetProperty("action", out var a) && a.GetString() == "OutOfOffice_Denied");
        var row = SingleRow("OutOfOffice_Set");
        Assert.Equal("Undetermined", row.GetProperty("result").GetString());
        Assert.Equal(shown.Message, row.GetProperty("error").GetString());
        Assert.False(row.TryGetProperty("mutationAttempted", out _));
        AssertMailedNotConfirmed(Assert.Single(Mails(email, nameof(EmailService.SendAdminNotificationAsync))),
            "SetOutOfOffice_Enabled" + PermissionChangeNotifier.UnconfirmedSuffix);
        Assert.Empty(Mails(email, nameof(EmailService.SendOofNotificationAsync)));
    }

    /// <summary>
    /// The administrators' mail as it is sent - its subject and its Status row - says NOT CONFIRMED under
    /// <paramref name="action"/>: never FAILED for a change that may have been made.
    /// </summary>
    internal static void AssertMailedNotConfirmed(object?[] notice, string action, string ticket = Ticket)
    {
        Assert.Equal(action, notice[2]);
        var (subject, body) = EmailService.ModuleNotificationMail((string)notice[0]!, (string)notice[1]!, (string)notice[2]!,
            (bool)notice[3]!, (string)notice[4]!, (IReadOnlyDictionary<string, string>)notice[5]!, (string?)notice[6], (bool)notice[7]!);
        Assert.Equal($"[Admin] {action} - NOT CONFIRMED - Ticket #{ticket}", subject);
        Assert.Contains("<tr><td>Status</td><td>NOT CONFIRMED</td></tr>", body, StringComparison.Ordinal);
        Assert.DoesNotContain("FAILED", subject + body, StringComparison.Ordinal);
    }

    // ---- a state Exchange did not report -----------------------------------------------------------

    /// <summary>What the stand-in read answers for a mailbox seeded with it: an auto-reply configuration with no state.</summary>
    private static Hashtable NoState() => Held(state: null);

    // A read-back that carries no state says nothing about the state: a Disable is not confirmed by it.
    [Fact]
    public async Task ADisableWhoseReadBackCarriesNoState_IsAnUnknownOutcome_NotADisableConfirmed()
    {
        _h.AutoReplies[OnPrem.ToString("D")] = NoState();
        _h.LostWrites["Set-MailboxAutoReplyConfiguration"] = true;

        var write = await new Service(_h).SetOutOfOfficeAsync(Request("Disabled"), Validated(OnPrem), OutOfOfficeLocation.OnPremises, WriteAuthorityStandIn.Allowing());

        Assert.False(write.Result.Success);
        Assert.True(write.Result.Unconfirmed);
        Assert.True(write.Sent);
        Assert.Contains("could not be read back to confirm it: " + OutOfOfficeService.StateNotReported(Typed).TrimEnd('.'), write.Result.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AStatusCheckWhoseAnswerCarriesNoState_SaysTheAutoReplyIsNotKnown_NotThatItIsDisabled(bool onPrem)
    {
        var (address, mailbox) = onPrem ? (OnPremAddress, OnPrem) : (CloudAddress, Cloud);
        _h.AutoReplies[mailbox.ToString("D")] = NoState();

        var result = await new Service(_h).GetOutOfOfficeAsync(address);

        Assert.Equal("Unknown", result.State);
        Assert.Contains(OutOfOfficeService.StateNotReported(address).TrimEnd('.'), result.Error, StringComparison.Ordinal);
    }

    // ---- the text a recipient reads ---------------------------------------------------------------

    // Exchange takes a message as HTML and keeps it as an HTML document. What is compared, shown and required is the
    // text a recipient reads: the body's text with real markup out and entities decoded afterwards. A bracket that
    // opens no tag is text, and is never paired with the closing bracket of a tag further on.
    [Theory]
    [InlineData(null, "")]
    [InlineData("Away until Friday", "Away until Friday")]
    [InlineData("<html>\n<body>\nAway until Friday\n</body>\n</html>\n", "Away until Friday")]
    [InlineData("<html><head><style>p { margin: 0 }</style><title>Auto</title></head><body><p>Away</p><p>until Friday</p></body></html>", "Away until Friday")]
    [InlineData("Back <3pm", "Back <3pm")]
    [InlineData("<html>\n<body>\nBack <3pm\n</body>\n</html>", "Back <3pm")]
    [InlineData("<html><body>Back &lt;3pm</body></html>", "Back <3pm")]
    [InlineData("x < y, and replies take >24h", "x < y, and replies take >24h")]
    [InlineData("<html><body>x &lt; y, and replies take &gt;24h</body></html>", "x < y, and replies take >24h")]
    [InlineData("Back   on\r\n3 May", "Back on 3 May")]
    [InlineData("Back on 3May", "Back on 3May")]
    [InlineData("<b>Away</b> until <i>Friday</i>", "Away until Friday")]
    [InlineData("Away<br>until Friday", "Away until Friday")]
    [InlineData("R&amp;D is away &lt;b&gt;", "R&D is away <b>")]
    [InlineData("<!-- a note -->Away", "Away")]
    [InlineData("<br>", "")]
    [InlineData("&nbsp; ", "")]
    [InlineData("<Away until Monday>", "")]
    public void TheVisibleTextOfAMessage_IsWhatARecipientReads(string? html, string expected)
    {
        Assert.Equal(expected, OutOfOfficeService.VisibleText(html));
    }

    [Fact]
    public void TheVisibleTextShownOnCheckStatus_KeepsItsLines()
    {
        var stored = "<html>\n<body>\nLine one<br>Line   two\n\n\n\nLine &lt;three\n</body>\n</html>";

        Assert.Equal("Line one\nLine two\n\nLine <three", OutOfOfficeService.VisibleText(stored, keepLineBreaks: true));
    }

    // A message with a lone "<" is in place exactly as asked; the read-back must say so. Compared with every tag
    // stripped, the "<" was paired with the ">" of the document's closing tag and the text between them lost.
    [Fact]
    public async Task AnOnPremWriteWhoseMessageHasALoneAngleBracket_SucceedsOnItsReadBack()
    {
        var request = OutOfOfficeRequest.FromForm(Typed, "Enabled", "Back <3pm", "x < y, and replies take >24h",
            DateTime.Today, DateTime.Today, TimeZoneInfo.Utc, Ticket);

        var write = await new Service(_h).SetOutOfOfficeAsync(request, Validated(OnPrem), OutOfOfficeLocation.OnPremises, WriteAuthorityStandIn.Allowing());

        Assert.True(write.Result.Success, write.Result.Message);
        var stored = (Hashtable)_h.AutoReplies[OnPrem.ToString("D")]!;
        Assert.Equal("<html>\n<body>\nBack <3pm\n</body>\n</html>", stored["InternalMessage"]);
    }

    // White space separates words: a stored message that runs two words together is not the message sent.
    [Fact]
    public async Task AnOnPremReadBackWhoseMessageRunsTwoWordsTogether_IsNotTheMessageSent()
    {
        var request = OutOfOfficeRequest.FromForm(Typed, "Enabled", "Back on 3 May", "", DateTime.Today, DateTime.Today, TimeZoneInfo.Utc, Ticket);
        _h.AutoReplies[OnPrem.ToString("D")] = Held("Enabled", "<html><body>Back on 3May</body></html>");
        _h.LostWrites["Set-MailboxAutoReplyConfiguration"] = true;

        var write = await new Service(_h).SetOutOfOfficeAsync(request, Validated(OnPrem), OutOfOfficeLocation.OnPremises, WriteAuthorityStandIn.Allowing());

        Assert.False(write.Result.Success);
        Assert.False(write.Result.Unconfirmed);
        Assert.Contains("internal message", write.Result.Message, StringComparison.Ordinal);
    }

    // ---- a message with no visible text ----------------------------------------------------------

    /// <summary>Messages that pass a not-blank check and would reply with nothing a recipient can read.</summary>
    public static TheoryData<string> NothingVisible => ["<br>", "&nbsp;", "<Away until Monday>", " <p> </p> "];

    [Theory]
    [MemberData(nameof(NothingVisible))]
    public async Task AMessageWithNoVisibleText_IsRefusedAtTheWrite_BeforeAnythingIsSent(string message)
    {
        var service = new Service(_h);
        var request = OutOfOfficeRequest.FromForm(Typed, "Enabled", message, "", DateTime.Today, DateTime.Today, TimeZoneInfo.Utc, Ticket);

        var write = await service.SetOutOfOfficeAsync(request, Validated(OnPrem), OutOfOfficeLocation.OnPremises, WriteAuthorityStandIn.Allowing());

        Assert.False(write.Result.Success);
        Assert.False(write.Sent);
        Assert.StartsWith("The internal message has no visible text", write.Result.Message, StringComparison.Ordinal);
        Assert.EndsWith(ExchangeServiceBase.NothingWritten, write.Result.Message, StringComparison.Ordinal);
        Assert.Empty(_h.Calls);
        Assert.Equal(0, service.Connects);
        Assert.Equal(0, _h.Connects);
    }

    [Theory]
    [MemberData(nameof(NothingVisible))]
    public async Task AMessageWithNoVisibleText_IsRefusedOnThePage_BeforeAnythingIsReadRecordedOrMailed(string message)
    {
        var (page, email, service) = BuildPage(OnPremAddress, OnPrem);
        SetField(page, "internalMessage", message);

        await SetOof(page);

        Assert.StartsWith("The internal message has no visible text", GetField<string>(page, "setValidationError"), StringComparison.Ordinal);
        Assert.Null(GetField<PermissionResult?>(page, "setResult"));
        Assert.Empty(_h.Calls);
        Assert.Empty(_h.AuditRows());
        Assert.Empty(email.ReceivedCalls());
        Assert.Equal(0, service.Connects);
        Assert.False(GetField<bool>(page, "isSetting"), "A refusal must not leave the form disabled.");
    }

    [Fact]
    public void TheMessagesAreRefused_ForAnExternalMessageWithNoVisibleText_AndForNoInternalMessage_ButNotForADisable()
    {
        static OutOfOfficeRequest Asked(string state, string internalMessage, string externalMessage) =>
            OutOfOfficeRequest.FromForm(Typed, state, internalMessage, externalMessage, DateTime.Today, DateTime.Today, TimeZoneInfo.Utc, Ticket);

        Assert.StartsWith("The external message has no visible text", OutOfOfficeService.MessageRefusal(Asked("Enabled", "Away", "<br>")), StringComparison.Ordinal);
        Assert.Equal("An internal message is required to turn the auto-reply on. Nothing was written.", OutOfOfficeService.MessageRefusal(Asked("Scheduled", "  ", "")));
        Assert.Null(OutOfOfficeService.MessageRefusal(Asked("Enabled", "Back <3pm", "")));
        Assert.Null(OutOfOfficeService.MessageRefusal(Asked("Disabled", "", "")));
    }

    // ---- what a read-back is compared with ----------------------------------------------------------

    private static readonly DateTime StartUtc = new(2026, 11, 2, 9, 0, 0, DateTimeKind.Utc);
    private static readonly DateTime EndUtc = new(2026, 11, 6, 17, 0, 0, DateTimeKind.Utc);

    /// <summary>What the read-back says of each setting sent: "Setting=Verdict", in the order sent.</summary>
    private static string[] Verdicts(AutoReplyChange change, OutOfOfficeResult readBack) =>
        OutOfOfficeService.CompareReadBack(change, readBack).Select(finding => $"{finding.Setting}={finding.Verdict}").ToArray();

    /// <summary>The words for one setting, as the result says them.</summary>
    private static string Words(AutoReplyChange change, OutOfOfficeResult readBack, string setting) =>
        Assert.Single(OutOfOfficeService.CompareReadBack(change, readBack), finding => finding.Setting == setting).Words;

    private static readonly string[] AllAsAsked =
        ["AutoReplyState=AsAsked", "InternalMessage=AsAsked", "ExternalMessage=AsAsked", "StartTime=AsAsked", "EndTime=AsAsked"];

    private static AutoReplyChange Scheduled => new("Scheduled", "Away until Friday", "Away (external)", StartUtc, EndUtc);

    private static OutOfOfficeResult ReadBack(string state = "Scheduled", string? internalMessage = "<html>\n<body>\nAway until Friday\n</body>\n</html>",
        string? externalMessage = "<html><body><p>Away&nbsp;(external)</p></body></html>", object? start = null, object? end = null) => new()
        {
            EmailAddress = Typed,
            State = state,
            InternalMessage = internalMessage,
            ExternalMessage = externalMessage,
            StartTime = ReportedTime.Read(start ?? StartUtc),
            EndTime = ReportedTime.Read(end ?? EndUtc),
        };

    [Fact]
    public void AReadBackShowingWhatWasSent_IsNoDifference_HoweverExchangeLaysTheMessageOut()
    {
        // The messages inside the HTML document Exchange keeps them as; the times to the second, as a local time with
        // its offset, and as an instant with one.
        Assert.Equal(AllAsAsked, Verdicts(Scheduled, ReadBack()));
        Assert.Equal(AllAsAsked, Verdicts(Scheduled,
            ReadBack(start: StartUtc.AddSeconds(30), end: new DateTimeOffset(2026, 11, 6, 12, 0, 0, TimeSpan.FromHours(-5)))));
        Assert.Equal(AllAsAsked, Verdicts(Scheduled, ReadBack(start: StartUtc.ToLocalTime())));
    }

    // Every setting sent is compared, not only the first that differs, and each difference says what is in place.
    [Fact]
    public void AReadBackShowingSomethingElse_SaysOfEachSettingWhatIsInPlace()
    {
        var read = ReadBack(state: "Enabled", internalMessage: "<html><body>Back on Monday</body></html>", externalMessage: null,
            start: StartUtc.AddHours(1)); // an hour out: the time read in another zone than the one it was sent in
        read.EndTime = null;

        Assert.Equal(new[] { "AutoReplyState=Differs", "InternalMessage=Differs", "ExternalMessage=Differs", "StartTime=Differs", "EndTime=Differs" },
            Verdicts(Scheduled, read));
        Assert.Equal("the state (Enabled in place, Scheduled asked)", Words(Scheduled, read, "AutoReplyState"));
        Assert.Equal("the internal message (another text is in place)", Words(Scheduled, read, "InternalMessage"));
        Assert.Equal("the external message (none is in place)", Words(Scheduled, read, "ExternalMessage"));
        Assert.Equal("the start time (2026-11-02 10:00 UTC in place, 2026-11-02 09:00 UTC asked)", Words(Scheduled, read, "StartTime"));
        Assert.Equal("the end time (none in place, 2026-11-06 17:00 UTC asked)", Words(Scheduled, read, "EndTime"));
    }

    // A time reported with no zone names no instant, and one in a form this app cannot read names nothing: neither can
    // be said to be the time sent or another one, so it is not comparable rather than differing or as asked.
    [Fact]
    public void AReadBackWhoseTimeCannotBeCompared_IsNotComparable_NeitherDifferingNorAsAsked()
    {
        var read = ReadBack(start: new DateTime(2026, 11, 2, 9, 0, 0, DateTimeKind.Unspecified), end: "06/11/2026 17:00");

        Assert.Equal(new[] { "AutoReplyState=AsAsked", "InternalMessage=AsAsked", "ExternalMessage=AsAsked", "StartTime=NotComparable", "EndTime=NotComparable" },
            Verdicts(Scheduled, read));
        Assert.Equal("the start time (2026-11-02 09:00 with no time zone in place; 2026-11-02 09:00 UTC asked)", Words(Scheduled, read, "StartTime"));
        Assert.StartsWith("the end time (in place reported in a form this app cannot read", Words(Scheduled, read, "EndTime"), StringComparison.Ordinal);
    }

    [Fact]
    public void ADisabledWrite_IsComparedByItsStateAlone()
    {
        var disabled = new AutoReplyChange("Disabled", "ignored", "ignored", StartUtc, EndUtc);
        var read = new OutOfOfficeResult { EmailAddress = Typed, State = "Disabled", InternalMessage = "<html><body>An older message</body></html>" };

        Assert.Equal(new[] { "AutoReplyState=AsAsked" }, Verdicts(disabled, read));
        Assert.Equal(new[] { ("AutoReplyState", (object)"Disabled") }, disabled.Parameters());
    }

    // The on-premises endpoint runs in no-language mode: Invoke-Command sends a script block as a command only when
    // it converts to one pipeline, so every shape the write can take must convert to exactly one command.
    [Theory]
    [InlineData("Enabled", "Away", null)]
    [InlineData("Enabled", "Away", "Away (external)")]
    [InlineData("Scheduled", "Away", "Away (external)")]
    [InlineData("Scheduled", "Away", null)]
    [InlineData("Disabled", null, null)]
    public void EachOnPremWriteScript_ConvertsToOneCommand_AsTheNoLanguageEndpointRequires(string state, string? internalMessage, string? externalMessage)
    {
        var parameters = new AutoReplyChange(state, internalMessage, externalMessage, StartUtc, EndUtc).Parameters().ToList();
        var script = OutOfOfficeService.OnPremSetScript(parameters.Select(parameter => parameter.Name));
        object[] arguments = [OnPrem.ToString("D"), .. parameters.Select(parameter => parameter.Value)];

        using var ps = PowerShell.Create();
        ps.AddScript("param($s, $a) [scriptblock]::Create($s).GetPowerShell($a).Commands.Commands.Count").AddArgument(script).AddArgument(arguments);
        var converted = ps.Invoke();

        Assert.False(ps.HadErrors, string.Join(" | ", ps.Streams.Error.Select(e => e.ToString())));
        Assert.Equal(1, (int)Assert.Single(converted).BaseObject);
        Assert.StartsWith("param($Identity, $AutoReplyState", script, StringComparison.Ordinal);
        Assert.EndsWith("-ErrorAction Stop", script, StringComparison.Ordinal);
    }

    // ---- the page ---------------------------------------------------------------------------------

    /// <summary>What the page's authorization check answers; a test withdraws it, or makes it unreadable, part-way through a change.</summary>
    private volatile bool _authorized = true;
    private volatile bool _authorizationUnreadable;

    /// <summary>The operator the circuit holds at each read; the signed-in operator until a test revokes the circuit.</summary>
    private ClaimsPrincipal? _operatorNow;

    /// <summary>When set, the store that decides the permission cannot be read: the handler answers as the application's does then.</summary>
    private volatile bool _permissionStoreUnreadable;

    /// <summary>How many times the OutOfOffice permission was asked.</summary>
    private int _asks;

    /// <summary>Run once the permission's ask of the given number, counted from one, has been answered: where a test withdraws it.</summary>
    private Action<int>? _afterAsk;

    /// <summary>The circuit's revocation mark, as the page is handed it.</summary>
    private readonly ExchangeAdminWeb.Authorization.CircuitRevocation _revocation = new();

    /// <summary>What the handler asked or sent, in order: "ask" for each permission check, and each Exchange command.</summary>
    private readonly List<string> _sequence = [];

    private (Page Page, EmailService Email, Service Service) BuildPage(string primary, Guid mailbox, string state = "Enabled")
    {
        var service = new Service(_h);
        var email = Substitute.For<EmailService>(_h.Config, Substitute.For<ILogger<EmailService>>());
        var authentication = Substitute.For<AuthenticationStateProvider>();
        authentication.GetAuthenticationStateAsync().Returns(_ => Task.FromResult(new AuthenticationState(_operatorNow ?? _h.Operator)));
        var authorization = Substitute.For<IAuthorizationService>();
        authorization.AuthorizeAsync(Arg.Any<ClaimsPrincipal>(), Arg.Any<object?>(), Arg.Any<string>()).Returns(call =>
        {
            var ask = Interlocked.Increment(ref _asks);
            lock (_sequence)
                _sequence.Add("ask");
            Task<AuthorizationResult> answer = _authorizationUnreadable
                ? Task.FromException<AuthorizationResult>(new InvalidOperationException("The section access store could not be read."))
                : _permissionStoreUnreadable
                    ? Task.FromResult(AuthorizationResult.Failed(AuthorizationFailure.Failed(
                        [new ExchangeAdminWeb.Authorization.AuthorizationStoreUnreadable(
                            Substitute.For<IAuthorizationHandler>(), "The groups allowed for OutOfOffice could not be read.")])))
                    : Task.FromResult(_authorized && call.ArgAt<ClaimsPrincipal>(0).Identity?.IsAuthenticated == true
                        ? AuthorizationResult.Success() : AuthorizationResult.Failed());
            _afterAsk?.Invoke(ask);
            return answer;
        });
        _h.AtCall = command =>
        {
            lock (_sequence)
                _sequence.Add(command);
        };

        var page = new Page();
        SetProperty(page, "OofService", service);
        SetProperty(page, "Progress", _progress);
        SetProperty(page, "Audit", _h.Audit);
        SetProperty(page, "Email", email);
        SetProperty(page, "Validator", _h.NothingProtectedValidator(ExchangeWriteHarness.ExchangeKnows(Typed, primary, mailbox)));
        SetProperty(page, "AuthStateProvider", authentication);
        SetProperty(page, "AuthorizationService", authorization);
        SetProperty(page, "Revocation", _revocation);
        SetProperty(page, "Servicers", Servicers());
        SetProperty(page, "Tickets", new TicketGate(TestServiceNow.Dormant()));
        SetProperty(page, "Logger", NullLogger<Page>.Instance);
        SetProperty(page, "ClientInfo", new ClientInfoService { IpAddress = "10.0.0.5" });
        SetField(page, "currentUser", ExchangeWriteHarness.OperatorLogonName);
        SetField(page, "clientIpAddress", "10.0.0.5");
        SetField(page, "setEmail", Typed);
        SetField(page, "oofState", state);
        SetField(page, "internalMessage", "Away until Friday");
        SetField(page, "externalMessage", "Away (external)");
        SetField(page, "ticketNumber", Ticket);
        SetField(page, "tabIndex", 1);
        SetField(page, "authChecked", true); // the page's own check passed when it opened; these tests drive what follows
        return (page, email, service);
    }

    /// <summary>The servicer entries as the page reads them: from the same section-access store the harness's validator reads.</summary>
    private ProtectedPrincipalServicerService Servicers() =>
        new(new SectionAccessService(_h.Config, NullLogger<SectionAccessService>.Instance, Substitute.For<Microsoft.AspNetCore.Hosting.IWebHostEnvironment>(),
                new ExchangeAdminWeb.Modules.ModuleCatalog(), new ExchangeAdminWeb.Services.Storage.SectionAccessRepository(TestConfigStore.Create(_h.Dir))),
            NullLogger<ProtectedPrincipalServicerService>.Instance);

#pragma warning disable BL0006 // the page's render tree read back as text, the Comms10kOwnedJobsPageTests pattern
    /// <summary>What the administrator sees: the page's rendered text.</summary>
    private static string Rendered(Page page)
    {
        using var builder = new Microsoft.AspNetCore.Components.Rendering.RenderTreeBuilder();
        typeof(Page).GetMethod("BuildRenderTree", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(page, [builder]);
        var frames = builder.GetFrames();
        return string.Join(" ", frames.Array.Take(frames.Count).Select(frame => frame.FrameType switch
        {
            Microsoft.AspNetCore.Components.RenderTree.RenderTreeFrameType.Text => frame.TextContent,
            Microsoft.AspNetCore.Components.RenderTree.RenderTreeFrameType.Markup => frame.MarkupContent,
            _ => "",
        }));
    }
#pragma warning restore BL0006

    private static void SetProperty(Page page, string name, object value) =>
        typeof(Page).GetProperty(name, BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(page, value);

    private static void SetField(Page page, string name, object? value) =>
        typeof(Page).GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(page, value);

    private static T GetField<T>(Page page, string name) =>
        (T)typeof(Page).GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(page)!;

    private static Task SetOof(Page page) =>
        (Task)typeof(Page).GetMethod("SetOof", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(page, null)!;

    private JsonElement SingleRow(string action) =>
        Assert.Single(_h.AuditRows(), row => row.GetProperty("action").GetString() == action);

    private static IEnumerable<object?[]> Mails(EmailService email, string method) =>
        email.ReceivedCalls().Where(call => call.GetMethodInfo().Name == method).Select(call => call.GetArguments());

    [Theory]
    [InlineData("Enabled", "OnPrem_OutOfOffice_Set", "OnPrem_SetOutOfOffice_Enabled")]
    [InlineData("Disabled", "OnPrem_OutOfOffice_Disable", "OnPrem_DisableOutOfOffice")]
    public async Task AChangeToAnOnPremMailbox_IsWrittenOnPremises_RecordedUnderItsOnPremAction_AndMailed(string state, string action, string mailAction)
    {
        var (page, email, service) = BuildPage(OnPremAddress, OnPrem, state);

        await SetOof(page);

        var shown = GetField<PermissionResult>(page, "setResult");
        Assert.True(shown.Success, shown.Message);
        Assert.Contains("(on-premises)", shown.Message, StringComparison.Ordinal);
        Assert.Equal(OnPrem.ToString("D"), ExchangeWriteHarness.Bound(Assert.Single(_h.CallsTo("Set-MailboxAutoReplyConfiguration")), "Identity")?.ToString());
        // The location, the state before, and the write with its read-back: three sessions.
        Assert.Equal(3, service.Connects);

        var row = SingleRow(action);
        Assert.Equal("Success", row.GetProperty("result").GetString());
        Assert.Equal(Typed, row.GetProperty("target").GetString());
        Assert.Equal(OnPrem.ToString("D"), row.GetProperty(ValidatedMailbox.AuditKey).GetString());
        Assert.Equal(Ticket, row.GetProperty("ticket").GetString());
        Assert.Equal("Disabled", row.GetProperty("previousState").GetString());
        Assert.Equal(state, row.GetProperty("newState").GetString());
        Assert.False(row.TryGetProperty("mutationAttempted", out _));

        var notice = Assert.Single(Mails(email, nameof(EmailService.SendAdminNotificationAsync)));
        Assert.Equal(mailAction, notice[2]);
        Assert.Equal(true, notice[3]);
        // The owner's notice goes to the validated mailbox's own address. The string typed names another mailbox
        // on-premises here, and mail sent to it would reach that one.
        var owner = Assert.Single(Mails(email, nameof(EmailService.SendOofNotificationAsync)));
        Assert.Equal(OnPremAddress, owner[0]);
        Assert.False(GetField<bool>(page, "isSetting"));
    }

    // With no address for the validated mailbox the owner's notice is not sent at all - never to the string typed.
    [Fact]
    public async Task WithNoAddressForTheValidatedMailbox_TheOwnerIsNotNotified_AndNeverAtTheStringTyped()
    {
        var (page, email, _) = BuildPage(primary: " ", Cloud);

        await SetOof(page);

        Assert.True(GetField<PermissionResult>(page, "setResult").Success);
        Assert.Single(Mails(email, nameof(EmailService.SendAdminNotificationAsync)));
        Assert.Empty(Mails(email, nameof(EmailService.SendOofNotificationAsync)));
    }

    [Fact]
    public async Task ALocationThatCannotBeRead_RefusesTheChange_BeforeAnythingIsReadOrWritten_AndRecordsTheRefusal()
    {
        var (page, email, service) = BuildPage(CloudAddress, Cloud);
        _h.Failures["Get-Mailbox"] = "The server is busy.";

        await SetOof(page);

        var shown = GetField<PermissionResult>(page, "setResult");
        Assert.False(shown.Success);
        Assert.StartsWith($"Could not determine mailbox location for {Typed}: Exchange Online could not be asked", shown.Message, StringComparison.Ordinal);
        Assert.EndsWith("Nothing was written.", shown.Message, StringComparison.Ordinal);
        Assert.Empty(_h.CallsTo("Get-MailboxAutoReplyConfiguration"));
        Assert.Empty(_h.CallsTo("Set-MailboxAutoReplyConfiguration"));
        Assert.Equal(0, service.Connects);

        var row = SingleRow("OutOfOffice_Denied");
        Assert.Equal("Failed", row.GetProperty("result").GetString());
        Assert.Equal(shown.Message, row.GetProperty("error").GetString());
        Assert.Equal(ExchangeServiceBase.LocationRefusalStep, row.GetProperty("refusedAt").GetString());
        Assert.False(row.GetProperty("mutationAttempted").GetBoolean());
        Assert.Empty(email.ReceivedCalls());
        Assert.False(GetField<bool>(page, "isSetting"), "A refusal must not leave the form disabled.");
    }

    [Fact]
    public async Task AnOnPremMailbox_WhileTheModuleHasNoCredential_IsRefusedInPlainWords_AndNothingIsWritten()
    {
        var (page, email, service) = BuildPage(OnPremAddress, OnPrem);
        service.Credential = new ModuleCredentialLookup(null, ModuleCredentialFailure.SecretIdNotSet);

        await SetOof(page);

        var shown = GetField<PermissionResult>(page, "setResult");
        Assert.Equal($"{Typed} has no mailbox in Exchange Online, and on-premises Exchange could not be asked about it: "
            + "Out of Office has no on-premises Exchange credential (set the DelineaSecretId in its Module Config). Nothing was written.", shown.Message);
        Assert.Equal(0, service.Connects);
        Assert.Empty(_h.CallsTo("Invoke-Command"));
        Assert.Empty(_h.CallsTo("Set-MailboxAutoReplyConfiguration"));
        var row = SingleRow("OutOfOffice_Denied");
        Assert.Equal(ExchangeServiceBase.LocationRefusalStep, row.GetProperty("refusedAt").GetString());
        Assert.False(row.GetProperty("mutationAttempted").GetBoolean());
        Assert.Empty(email.ReceivedCalls());
    }

    [Fact]
    public async Task AnOnPremWriteWhoseOutcomeIsUnknown_IsFiledUndetermined_AndOnlyTheAdministratorsAreMailed()
    {
        var (page, email, _) = BuildPage(OnPremAddress, OnPrem);
        _h.OnPremTransportFailures["Set-MailboxAutoReplyConfiguration"] = "Processing data from remote server stand-in failed.";

        await SetOof(page);

        var shown = GetField<PermissionResult>(page, "setResult");
        Assert.False(shown.Success);
        var row = SingleRow("OnPrem_OutOfOffice_Set");
        Assert.Equal("Undetermined", row.GetProperty("result").GetString());
        Assert.Equal(shown.Message, row.GetProperty("error").GetString());
        Assert.Equal(OnPrem.ToString("D"), row.GetProperty(ValidatedMailbox.AuditKey).GetString());
        Assert.False(row.TryGetProperty("mutationAttempted", out _));

        var notice = Assert.Single(Mails(email, nameof(EmailService.SendAdminNotificationAsync)));
        AssertMailedNotConfirmed(notice, "OnPrem_SetOutOfOffice_Enabled" + PermissionChangeNotifier.UnconfirmedSuffix);
        Assert.Equal(shown.Message, notice[6]);
        Assert.Empty(Mails(email, nameof(EmailService.SendOofNotificationAsync)));
    }

    private static string[] Listed(JsonElement row, string property) =>
        row.GetProperty(property).EnumerateArray().Select(item => item.GetString()!).ToArray();

    // A write Exchange accepted that is in place with a difference is recorded as the partial outcome it is - the write
    // happened, to this identity, and this is what is in place - and mailed to the administrators as such. Here another
    // state is in place than the one asked for, so the owner is told nothing.
    [Fact]
    public async Task AnOnPremWriteItsReadBackDoesNotShow_IsRecordedAsPartial_WithWhatIsInPlace_AndTheOwnerIsNotTold()
    {
        var (page, email, _) = BuildPage(OnPremAddress, OnPrem);
        _h.LostWrites["Set-MailboxAutoReplyConfiguration"] = true;

        await SetOof(page);

        var shown = GetField<PermissionResult>(page, "setResult");
        Assert.False(shown.Success);
        Assert.StartsWith("Partial: on-premises Exchange accepted the auto-reply change", shown.Message, StringComparison.Ordinal);
        var row = SingleRow("OnPrem_OutOfOffice_Set");
        Assert.Equal("Failed", row.GetProperty("result").GetString());
        Assert.Equal(shown.Message, row.GetProperty("error").GetString());
        Assert.Equal("Partial", row.GetProperty("outcome").GetString());
        Assert.Equal("Disabled", row.GetProperty("stateInPlace").GetString());
        Assert.Empty(Listed(row, "stepsDone"));
        Assert.Equal(new[] { "AutoReplyState", "InternalMessage", "ExternalMessage" }, Listed(row, "stepsDiffering"));
        Assert.Equal(OnPrem.ToString("D"), row.GetProperty(ValidatedMailbox.AuditKey).GetString());
        Assert.False(row.TryGetProperty("mutationAttempted", out _));
        var notice = Assert.Single(Mails(email, nameof(EmailService.SendAdminNotificationAsync)));
        Assert.Equal("OnPrem_SetOutOfOffice_Enabled" + OutOfOfficeService.PartialSuffix, notice[2]);
        Assert.Equal(false, notice[3]);
        Assert.Equal(shown.Message, notice[6]);
        Assert.Empty(Mails(email, nameof(EmailService.SendOofNotificationAsync)));
    }

    // The auto-reply is on as asked with another message in place: recorded and mailed as partial, and the owner - whose
    // mailbox is replying - is sent the notice for what is in place.
    [Fact]
    public async Task AnOnPremWriteInPlaceWithAnotherMessage_IsRecordedAsPartial_AndTheOwnerIsToldItIsOn()
    {
        var (page, email, _) = BuildPage(OnPremAddress, OnPrem);
        InPlace("Enabled", "Back on Monday", "Away (external)");

        await SetOof(page);

        var shown = GetField<PermissionResult>(page, "setResult");
        Assert.False(shown.Success);
        var row = SingleRow("OnPrem_OutOfOffice_Set");
        Assert.Equal("Failed", row.GetProperty("result").GetString());
        Assert.Equal("Partial", row.GetProperty("outcome").GetString());
        Assert.Equal("Enabled", row.GetProperty("stateInPlace").GetString());
        Assert.Equal(new[] { "AutoReplyState", "ExternalMessage" }, Listed(row, "stepsDone"));
        Assert.Equal(new[] { "InternalMessage" }, Listed(row, "stepsDiffering"));
        Assert.Equal("OnPrem_SetOutOfOffice_Enabled" + OutOfOfficeService.PartialSuffix,
            Assert.Single(Mails(email, nameof(EmailService.SendAdminNotificationAsync)))[2]);
        var owner = Assert.Single(Mails(email, nameof(EmailService.SendOofNotificationAsync)));
        Assert.Equal("Enabled", Assert.IsType<OutOfOfficeRequest>(owner[2]).State);
    }

    // The session for the write could not be opened - the location and the state before were read in sessions that
    // could. Nothing was sent: the row says no change was attempted and names no identity written.
    [Fact]
    public async Task AnOnPremWriteThatWasNeverSent_IsRecordedAsNotAttempted_WithNoIdentityWritten()
    {
        var (page, email, service) = BuildPage(OnPremAddress, OnPrem);
        service.ConnectFailsFrom = 3;

        await SetOof(page);

        var shown = GetField<PermissionResult>(page, "setResult");
        Assert.False(shown.Success);
        Assert.EndsWith("Nothing was written.", shown.Message, StringComparison.Ordinal);
        Assert.Empty(_h.CallsTo("Set-MailboxAutoReplyConfiguration"));
        var row = SingleRow("OnPrem_OutOfOffice_Set");
        Assert.Equal("Failed", row.GetProperty("result").GetString());
        Assert.False(row.GetProperty("mutationAttempted").GetBoolean());
        Assert.False(row.TryGetProperty(ValidatedMailbox.AuditKey, out _));
        var notice = Assert.Single(Mails(email, nameof(EmailService.SendAdminNotificationAsync)));
        Assert.Equal(false, notice[3]);
        Assert.Empty(Mails(email, nameof(EmailService.SendOofNotificationAsync)));
    }

    // ---- checks that come before the location read ---------------------------------------------------

    // A protected mailbox is refused by the protected-principal check, which comes before the location read: nothing
    // is asked of either side about where it lives, and no on-premises session is opened for it.
    [Fact]
    public async Task AProtectedMailbox_IsRefusedBeforeItsLocationIsRead_AndNoOnPremSessionIsOpened()
    {
        const string entraObject = "5e5e5e5e-0000-4000-8000-000000000001";
        var account = _h.Forest.AddUser("onprem", upn: OnPremAddress, mail: OnPremAddress, proxies: ["SMTP:" + OnPremAddress]);
        _h.GraphSids[entraObject] = account.Sid;
        var exchange = Substitute.For<IIdentityResolver>();
        exchange.ResolveRecipientAsync(Arg.Any<string>()).Returns((ResolvedRecipient?)null);
        exchange.ResolveRecipientAsync(Typed).Returns(new ResolvedRecipient(OnPremAddress, entraObject, "MailUser", ExistsOnPrem: true, ExchangeGuid: OnPrem));
        var (page, email, service) = BuildPage(OnPremAddress, OnPrem);
        SetProperty(page, "Validator", _h.ProtectedValidator(exchange,
            new ProtectedPrincipalConfig { Users = [OnPremAddress], UserIds = [$"{account.Sid}|{OnPremAddress}"] }));

        await SetOof(page);

        var shown = GetField<PermissionResult>(page, "setResult");
        Assert.Equal($"Access denied: {Typed} is protected and cannot be modified through this interface.", shown.Message);
        Assert.Equal(0, service.Connects);
        Assert.Equal(0, service.CredentialLookups);
        Assert.Empty(_h.CallsTo("Invoke-Command"));
        Assert.Empty(_h.CallsTo("Get-Mailbox"));
        Assert.Empty(_h.CallsTo("Get-MailboxAutoReplyConfiguration"));
        Assert.Empty(_h.CallsTo("Set-MailboxAutoReplyConfiguration"));
        Assert.Equal(shown.Message, SingleRow("OutOfOffice_Denied").GetProperty("error").GetString());
        Assert.Empty(email.ReceivedCalls());
    }

    // A second account, without the permission, is signed in on the circuit once the first account's ask has passed: the
    // protected mailbox is checked for the account that ask verified, and the ask made once the check has answered refuses
    // the second account before the check's answer is shown - it is never told the mailbox is protected. The fault enters
    // either after the first ask's answer (the harness's hook on the policy answer) or inside the target check, as the
    // validator resolves the typed address through the stand-in Exchange.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AnotherAccountSignedInBeforeOrDuringTheTargetCheck_IsRefused_AndNotToldTheMailboxIsProtected(bool duringTheCheck)
    {
        const string entraObject = "5e5e5e5e-0000-4000-8000-000000000001";
        var account = _h.Forest.AddUser("onprem", upn: OnPremAddress, mail: OnPremAddress, proxies: ["SMTP:" + OnPremAddress]);
        _h.GraphSids[entraObject] = account.Sid;
        var exchange = Substitute.For<IIdentityResolver>();
        exchange.ResolveRecipientAsync(Arg.Any<string>()).Returns((ResolvedRecipient?)null);
        exchange.ResolveRecipientAsync(Typed).Returns(new ResolvedRecipient(OnPremAddress, entraObject, "MailUser", ExistsOnPrem: true, ExchangeGuid: OnPrem));
        var (page, email, service) = BuildPage(OnPremAddress, OnPrem);
        SetProperty(page, "Validator", _h.ProtectedValidator(exchange,
            new ProtectedPrincipalConfig { Users = [OnPremAddress], UserIds = [$"{account.Sid}|{OnPremAddress}"] }));
        void SignInTheSecondAccount()
        {
            _operatorNow = new ClaimsPrincipal(new ClaimsIdentity(
                [new Claim(ClaimTypes.Name, "CONTOSO\\second"), new Claim(ClaimTypes.PrimarySid, "S-1-5-21-1000-2000-3000-1999")], "test"));
            _authorized = false;
        }
        if (duringTheCheck)
            exchange.When(r => r.ResolveRecipientAsync(Typed)).Do(_ => SignInTheSecondAccount());
        else
            _afterAsk = ask => { if (ask == 1) SignInTheSecondAccount(); };

        await SetOof(page);

        var protectedAnswer = $"Access denied: {Typed} is protected and cannot be modified through this interface.";
        var shown = GetField<PermissionResult>(page, "setResult");
        Assert.False(shown.Success);
        Assert.NotEqual(protectedAnswer, shown.Message);
        Assert.DoesNotContain("is protected", Rendered(page), StringComparison.Ordinal);
        Assert.Equal(2, _asks);
        var row = SingleRow("OutOfOffice_Denied");
        Assert.NotEqual(protectedAnswer, row.GetProperty("error").GetString());
        Assert.Equal(JsonValueKind.False, row.GetProperty("mutationAttempted").ValueKind);
        Assert.Equal(0, service.Connects);
        Assert.Empty(_h.CallsTo("Get-Mailbox"));
        Assert.Empty(_h.CallsTo("Set-MailboxAutoReplyConfiguration"));
        Assert.Empty(email.ReceivedCalls());
    }

    // On-premises Exchange holds the address as a remote mailbox - a cloud mailbox's on-premises record - and Exchange
    // Online does not answer to it: the location read says cloud, so its settings are asked of Exchange Online and
    // never read on-premises, and what Exchange Online answers is what is shown.
    [Fact]
    public async Task AStatusCheckOfAnAddressHeldAsARemoteMailbox_AsksExchangeOnline_AndReadsNoSettingsOnPremises()
    {
        const string remote = "remote@contoso.test";
        _h.RemoteMailboxes[remote] = true;
        var service = new Service(_h);

        var result = await service.GetOutOfOfficeAsync(remote);

        Assert.False(result.OnPrem);
        Assert.Contains("couldn't be found", result.Error, StringComparison.Ordinal);
        // One on-premises session, for the location alone: its two reads, and no auto-reply read in it.
        Assert.Equal(1, service.Connects);
        Assert.Equal(2, _h.CallsTo("Invoke-Command").Count);
        Assert.DoesNotContain(_h.CallsTo("Invoke-Command"), call => ((string)call["Script"]!).Contains("AutoReply", StringComparison.Ordinal));
        Assert.Equal(remote, ExchangeWriteHarness.Bound(Assert.Single(_h.CallsTo("Get-MailboxAutoReplyConfiguration")), "Identity")?.ToString());
    }

    // ---- the schedule's instants ---------------------------------------------------------------------

    // The write sends each time as an instant - a DateTime of Kind Utc - and PowerShell remoting carries one with its
    // "Z", so the far side is handed the same instant whatever its own zone.
    [Fact]
    public void TheScheduleTimesAnOnPremWriteSends_AreInstants_AndTravelThroughRemotingAsInstants()
    {
        var times = Scheduled.Parameters().Select(parameter => parameter.Value).OfType<DateTime>().ToList();

        Assert.Equal(2, times.Count);
        Assert.All(times, time => Assert.Equal(DateTimeKind.Utc, time.Kind));
        var wire = PSSerializer.Serialize(times[0]);
        Assert.Contains("2026-11-02T09:00:00Z", wire, StringComparison.Ordinal);
        var arrived = ReportedTime.Read(PSSerializer.Deserialize(wire))!.Time!.Value;
        Assert.Equal(DateTimeKind.Utc, arrived.Kind);
        Assert.Equal(times[0], arrived);
    }

    // What a read-back's time is after remoting depends on what the server holds. A time the server holds as UTC or as
    // its local time arrives naming its instant and is compared; one it holds with no kind arrives with no zone and
    // cannot be - the configuration has no other property that states one.
    [Theory]
    [InlineData(DateTimeKind.Utc, "AsAsked")]
    [InlineData(DateTimeKind.Local, "AsAsked")]
    [InlineData(DateTimeKind.Unspecified, "NotComparable")]
    public void AReadBackTimeAfterRemoting_IsComparedWhenTheServerHeldItAsAnInstant(DateTimeKind held, string verdict)
    {
        var onTheServer = held switch
        {
            DateTimeKind.Utc => StartUtc,
            DateTimeKind.Local => StartUtc.ToLocalTime(),
            _ => DateTime.SpecifyKind(StartUtc, DateTimeKind.Unspecified),
        };
        var arrived = PSSerializer.Deserialize(PSSerializer.Serialize(onTheServer));

        Assert.Contains($"StartTime={verdict}", Verdicts(Scheduled, ReadBack(start: arrived)));
    }

    // ---- the external reply ------------------------------------------------------------------------

    [Theory]
    [InlineData("All", "The external message goes to all external senders: the mailbox's external audience is All.")]
    [InlineData("Known", "The external message goes only to senders in the owner's contacts: the mailbox's external audience is Known, and this page does not change it.")]
    [InlineData("None", "External senders will get no reply: the mailbox's external audience is None, and this page does not change it.")]
    [InlineData(null, "Whether external senders get the external message follows the mailbox's external audience, which was not read and is not changed here.")]
    [InlineData("Custom", "Whether external senders get the external message follows the mailbox's external audience, which is Custom and is not changed here.")]
    public void AChangeWithAnExternalMessage_SaysWhoGetsIt_FromTheAudienceReadBeforeTheWrite(string? audience, string expected)
    {
        var before = new OutOfOfficeResult { EmailAddress = Typed, State = "Disabled", ExternalAudience = audience };

        Assert.Equal(expected, OutOfOfficeService.ExternalNote(Request(), before));
    }

    [Fact]
    public void TheExternalNote_SaysABlankExternalBoxLeavesTheExistingMessage_AndSaysNothingOfADisable_AndTrustsNoReadThatFailed()
    {
        var before = new OutOfOfficeResult { EmailAddress = Typed, State = "Disabled", ExternalAudience = "All" };
        var blank = OutOfOfficeRequest.FromForm(Typed, "Enabled", "Away", " ", DateTime.Today, DateTime.Today, TimeZoneInfo.Utc, Ticket);
        var unread = new OutOfOfficeResult { EmailAddress = Typed, State = "Unknown", ExternalAudience = "All", Error = "The read failed." };

        Assert.Equal("No external message was sent: the mailbox's existing external message and external audience stay as they are.",
            OutOfOfficeService.ExternalNote(blank, before));
        Assert.Null(OutOfOfficeService.ExternalNote(Request("Disabled"), before));
        Assert.Contains("which was not read", OutOfOfficeService.ExternalNote(Request(), unread), StringComparison.Ordinal);
        Assert.Contains("which was not read", OutOfOfficeService.ExternalNote(Request(), null), StringComparison.Ordinal);
    }

    // The result says what became of the external reply. Here the mailbox lets no external sender have one, so the
    // external message typed will never go out - and the page, which does not change that setting, says so.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AChangeWithAnExternalMessage_SaysInItsResultWhoGetsIt(bool onPrem)
    {
        var (address, mailbox) = onPrem ? (OnPremAddress, OnPrem) : (CloudAddress, Cloud);
        var (page, _, _) = BuildPage(address, mailbox);
        _h.AutoReplies[mailbox.ToString("D")] = Held("Disabled", audience: "None");

        await SetOof(page);

        var shown = GetField<PermissionResult>(page, "setResult");
        Assert.True(shown.Success, shown.Message);
        Assert.Equal($"Auto-reply set to Enabled for {Typed}{(onPrem ? " (on-premises)" : "")}. "
            + "External senders will get no reply: the mailbox's external audience is None, and this page does not change it.", shown.Message);
        Assert.Equal("Away (external)", ExchangeWriteHarness.Bound(Assert.Single(_h.CallsTo("Set-MailboxAutoReplyConfiguration")), "ExternalMessage")?.ToString());
    }

    // A blank External box sends no external message: the one the mailbox holds stays, and the result says so.
    [Fact]
    public async Task AChangeWithABlankExternalBox_SendsNoExternalMessage_LeavesTheOneInPlace_AndSaysSo()
    {
        var (page, _, _) = BuildPage(OnPremAddress, OnPrem);
        SetField(page, "externalMessage", "  ");
        _h.AutoReplies[OnPrem.ToString("D")] = Held("Disabled", externalMessage: "<html><body>An older external message</body></html>", audience: "All");

        await SetOof(page);

        var shown = GetField<PermissionResult>(page, "setResult");
        Assert.True(shown.Success, shown.Message);
        Assert.Equal($"Auto-reply set to Enabled for {Typed} (on-premises). "
            + "No external message was sent: the mailbox's existing external message and external audience stay as they are.", shown.Message);
        Assert.False(Assert.Single(_h.CallsTo("Set-MailboxAutoReplyConfiguration")).ContainsKey("ExternalMessage"));
        Assert.Equal("<html><body>An older external message</body></html>", ((Hashtable)_h.AutoReplies[OnPrem.ToString("D")]!)["ExternalMessage"]);
    }

    [Fact]
    public async Task AStatusCheck_ReportsTheExternalAudience()
    {
        var result = await new Service(_h).GetOutOfOfficeAsync(OnPremAddress);

        Assert.Null(result.Error);
        Assert.Equal("All", result.ExternalAudience);
    }

    // The operator's authorization is checked again immediately before the write: the location read and the read of
    // the state before come after the first check, and each can wait on a connection. Withdrawn in between, the change
    // is refused with nothing written, on either side.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AuthorizationWithdrawnWhileTheStateBeforeIsRead_IsRefusedAtTheWrite_AndNothingIsWritten(bool onPrem)
    {
        var (page, email, _) = onPrem ? BuildPage(OnPremAddress, OnPrem) : BuildPage(CloudAddress, Cloud);
        _h.AtCall = command => { if (command == "Get-MailboxAutoReplyConfiguration") _authorized = false; };

        await SetOof(page);

        var shown = GetField<PermissionResult>(page, "setResult");
        Assert.False(shown.Success);
        Assert.Equal("Authorization denied. Nothing was written.", shown.Message);
        Assert.Single(_h.CallsTo("Get-MailboxAutoReplyConfiguration"));
        Assert.Empty(_h.CallsTo("Set-MailboxAutoReplyConfiguration"));
        var row = SingleRow("OutOfOffice_Denied");
        Assert.Equal(shown.Message, row.GetProperty("error").GetString());
        Assert.Equal("Authorization", row.GetProperty("refusedAt").GetString());
        Assert.False(row.GetProperty("mutationAttempted").GetBoolean());
        Assert.Empty(email.ReceivedCalls());
        Assert.False(GetField<bool>(page, "isSetting"), "A refusal must not leave the form disabled.");
    }

    // An operator without the permission is refused before the target check looks the mailbox up, so they are never told
    // whether it is protected. The fault enters at the first policy answer (the operator holds none), which the ask in
    // front of the target check reads: the stand-in Exchange the validator resolves through is never asked.
    [Fact]
    public async Task AnOperatorWithoutThePermission_IsRefusedBeforeTheTargetCheckLooksTheMailboxUp()
    {
        var (page, email, service) = BuildPage(CloudAddress, Cloud);
        var resolver = ExchangeWriteHarness.ExchangeKnows(Typed, CloudAddress, Cloud);
        SetProperty(page, "Validator", _h.NothingProtectedValidator(resolver));
        _authorized = false;

        await SetOof(page);

        Assert.Empty(resolver.ReceivedCalls());
        Assert.Equal(1, _asks);
        Assert.Equal(0, service.Connects);
        var shown = GetField<PermissionResult>(page, "setResult");
        Assert.Equal("Authorization denied.", shown.Message);
        Assert.Contains("Authorization denied.", Rendered(page), StringComparison.Ordinal);
        var row = SingleRow("OutOfOffice_Denied");
        RecheckBeforeWriteHarness.AssertRefusalRow(row, "Authorization", foundAtRecheck: false);
        Assert.Empty(email.ReceivedCalls());
        Assert.False(GetField<bool>(page, "isSetting"), "A refusal must not leave the form disabled.");
    }

    // The permission is withdrawn while the target check runs: the ask after it, in front of the location and state reads,
    // refuses, and neither is read. The fault enters inside the validator, as it resolves the typed address through the
    // stand-in Exchange; the next policy answer reads it.
    [Fact]
    public async Task PermissionWithdrawnDuringTheTargetCheck_IsRefusedBeforeTheLocationAndTheStateAreRead()
    {
        var (page, email, service) = BuildPage(CloudAddress, Cloud);
        var resolver = ExchangeWriteHarness.ExchangeKnows(Typed, CloudAddress, Cloud);
        resolver.When(r => r.ResolveRecipientAsync(Typed)).Do(_ => _authorized = false);
        SetProperty(page, "Validator", _h.NothingProtectedValidator(resolver));

        await SetOof(page);

        Assert.NotEmpty(resolver.ReceivedCalls());
        Assert.Equal(2, _asks);
        Assert.Equal(0, service.Connects);
        Assert.Empty(_h.CallsTo("Get-Mailbox"));
        Assert.Empty(_h.CallsTo("Get-MailboxAutoReplyConfiguration"));
        Assert.Empty(_h.CallsTo("Set-MailboxAutoReplyConfiguration"));
        Assert.Equal("Authorization denied.", GetField<PermissionResult>(page, "setResult").Message);
        RecheckBeforeWriteHarness.AssertRefusalRow(SingleRow("OutOfOffice_Denied"), "Authorization", foundAtRecheck: true);
        Assert.Empty(email.ReceivedCalls());
    }

    // A check that could not be made is not a yes: refused the same way, in its own words.
    [Fact]
    public async Task AuthorizationThatCannotBeReadAtTheWrite_IsRefused_AndNothingIsWritten()
    {
        var (page, email, _) = BuildPage(OnPremAddress, OnPrem);
        _h.AtCall = command => { if (command == "Get-MailboxAutoReplyConfiguration") _authorizationUnreadable = true; };

        await SetOof(page);

        var shown = GetField<PermissionResult>(page, "setResult");
        Assert.Equal(AuthorizationRecheck.UnreadableNothingWritten, shown.Message);
        Assert.Empty(_h.CallsTo("Set-MailboxAutoReplyConfiguration"));
        var row = SingleRow("OutOfOffice_Denied");
        Assert.Equal("Authorization", row.GetProperty("refusedAt").GetString());
        Assert.False(row.GetProperty("mutationAttempted").GetBoolean());
        Assert.Empty(email.ReceivedCalls());
    }

    // ---- the service's own ask, immediately before the command ---------------------------------------------
    //
    // The page asks the permission when the change begins and again before it calls the service. The service asks it
    // once more as the last thing it awaits before the command: in Exchange Online with its pooled connection held,
    // on-premises once its session is open. Withdrawn after the page's last ask, nothing is sent.

    private const string PrecheckFailure = "You must call Connect-ExchangeOnline before calling any other cmdlet.";

    /// <summary>The operator stops being allowed: the permission is taken away, the circuit is revoked, or only its mark is set.</summary>
    private void Withdraw(string how)
    {
        switch (how)
        {
            case "permission":
                _authorized = false;
                break;
            case "circuit":
                _operatorNow = new ClaimsPrincipal(new ClaimsIdentity());
                break;
            default:
                // The revalidation has marked the circuit revoked and not yet replaced its principal: the operator it
                // holds still passes every policy, and only the mark refuses.
                _revocation.TryRevoke(ExchangeAdminWeb.Authorization.CircuitRevocationReason.MembershipChanged);
                break;
        }
    }

    /// <summary>Nothing was sent: one refusal row, the refusal on the rendered page, no mail, the form free again.</summary>
    private void AssertRefusedWithNothingSent(Page page, EmailService email, string shown, string refusedAt = "Authorization")
    {
        Assert.Empty(_h.CallsTo("Set-MailboxAutoReplyConfiguration"));
        var row = Assert.Single(_h.AuditRows(), r => r.TryGetProperty("category", out var c) && c.GetString() == "OutOfOffice");
        Assert.Equal("OutOfOffice_Denied", row.GetProperty("action").GetString());
        Assert.Equal("Failed", row.GetProperty("result").GetString());
        Assert.Equal(Typed, row.GetProperty("target").GetString());
        Assert.Equal(Ticket, row.GetProperty("ticket").GetString());
        Assert.Equal(shown, row.GetProperty("error").GetString());
        RecheckBeforeWriteHarness.AssertRefusalRow(row, refusedAt, foundAtRecheck: true);
        Assert.False(row.TryGetProperty(ValidatedMailbox.AuditKey, out _));

        Assert.Equal(shown, GetField<PermissionResult>(page, "setResult").Message);
        Assert.Contains(shown, Rendered(page), StringComparison.Ordinal);
        Assert.Empty(email.ReceivedCalls());
        Assert.False(GetField<bool>(page, "isSetting"), "A refusal must not leave the form disabled.");
        Assert.Empty(_progress.Active);
    }

    [Theory]
    [InlineData(false, "permission")]
    [InlineData(false, "circuit")]
    [InlineData(true, "permission")]
    [InlineData(true, "circuit")]
    public async Task PermissionWithdrawnAfterThePagesLastAsk_IsRefusedByTheServicesOwnAsk_AndNothingIsSent(bool onPrem, string how)
    {
        var (page, email, _) = onPrem ? BuildPage(OnPremAddress, OnPrem) : BuildPage(CloudAddress, Cloud);
        _afterAsk = ask => { if (ask == 3) Withdraw(how); };

        await SetOof(page);

        // The ask before the target check, the one after it, the page's before the service, and the service's own.
        Assert.Equal(4, _asks);
        AssertRefusedWithNothingSent(page, email, SelfGrantRefusalRecord.ReauthorizationDenied);
    }

    // The mark alone refuses: set while the service's own ask runs, once its policy has answered, the operator the
    // circuit holds still passing. A page handed another revocation than its circuit's would write here.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TheCircuitMarkedRevokedDuringTheServicesAsk_IsRefused_ThoughItsOperatorWouldStillPass(bool onPrem)
    {
        var (page, email, _) = onPrem ? BuildPage(OnPremAddress, OnPrem) : BuildPage(CloudAddress, Cloud);
        _afterAsk = ask => { if (ask == 4) Withdraw("mark"); };

        await SetOof(page);

        Assert.Equal(4, _asks);
        Assert.True(_authorized);
        AssertRefusedWithNothingSent(page, email, SelfGrantRefusalRecord.ReauthorizationDenied);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task APermissionWhoseStoreCannotBeReadAtTheServicesAsk_IsRefusedAsACheckNotMade_AndNothingIsSent(bool onPrem)
    {
        var (page, email, _) = onPrem ? BuildPage(OnPremAddress, OnPrem) : BuildPage(CloudAddress, Cloud);
        _afterAsk = ask => { if (ask == 3) _permissionStoreUnreadable = true; };

        await SetOof(page);

        Assert.Equal(4, _asks);
        AssertRefusedWithNothingSent(page, email, AuthorizationRecheck.UnreadableNothingWritten);
    }

    // On-premises, the service's ask comes once the write's own session is open: withdrawn while it opens, nothing is sent.
    [Fact]
    public async Task PermissionWithdrawnWhileTheWritesOnPremSessionOpened_SendsNothing_AndRecordsTheRefusal()
    {
        var (page, email, service) = BuildPage(OnPremAddress, OnPrem);
        service.OnConnect = connect => { if (connect == 3) _authorized = false; };

        await SetOof(page);

        Assert.Equal(3, service.Connects);
        Assert.Equal(4, _asks);
        AssertRefusedWithNothingSent(page, email, SelfGrantRefusalRecord.ReauthorizationDenied);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PermissionHeldThroughout_IsAskedLastImmediatelyBeforeTheCommand_AndTheChangeIsWritten(bool onPrem)
    {
        var (page, _, service) = onPrem ? BuildPage(OnPremAddress, OnPrem) : BuildPage(CloudAddress, Cloud);
        service.OnConnect = connect => { lock (_sequence) _sequence.Add($"connect {connect}"); };

        await SetOof(page);

        Assert.True(GetField<PermissionResult>(page, "setResult").Success);
        Assert.Equal(4, _asks);
        // The remote wrapper each on-premises command is sent in is recorded beside the command itself.
        var sequence = _sequence.Where(entry => entry != "Invoke-Command").ToList();
        var write = sequence.IndexOf("Set-MailboxAutoReplyConfiguration");
        Assert.True(write > 0, "the change was not written");
        Assert.Equal("ask", sequence[write - 1]);
        if (onPrem)
            Assert.Equal(sequence.IndexOf("connect 3"), sequence.LastIndexOf("ask", write - 1) - 1);
        Assert.Equal("Success", SingleRow(onPrem ? "OnPrem_OutOfOffice_Set" : "OutOfOffice_Set").GetProperty("result").GetString());
    }

    // The pool runs the cloud write again on a fresh connection after the error that shows its command never ran. The
    // permission is asked again there: gone meanwhile, the second attempt sends nothing, and the refusal is the outcome.
    [Fact]
    public async Task PermissionWithdrawnBeforeThePoolsRetry_IsAskedAgain_AndTheRetrySendsNothing()
    {
        var (page, email, _) = BuildPage(CloudAddress, Cloud);
        _h.Failures["Set-MailboxAutoReplyConfiguration"] = PrecheckFailure;
        _h.AtCall = command => { if (command == "Set-MailboxAutoReplyConfiguration") _authorized = false; };

        await SetOof(page);

        // The first attempt's command, which the dead session refused before it ran; none after it.
        Assert.Single(_h.CallsTo("Set-MailboxAutoReplyConfiguration"));
        Assert.Equal(5, _asks);
        Assert.Equal(SelfGrantRefusalRecord.ReauthorizationDenied, GetField<PermissionResult>(page, "setResult").Message);
        var row = Assert.Single(_h.AuditRows(), r => r.TryGetProperty("category", out var c) && c.GetString() == "OutOfOffice");
        Assert.Equal("OutOfOffice_Denied", row.GetProperty("action").GetString());
        RecheckBeforeWriteHarness.AssertRefusalRow(row, "Authorization", foundAtRecheck: true);
        Assert.Contains(SelfGrantRefusalRecord.ReauthorizationDenied, Rendered(page), StringComparison.Ordinal);
        Assert.Empty(email.ReceivedCalls());
    }

    [Fact]
    public async Task PermissionHeldThroughThePoolsRetry_IsAskedAgain_AndTheChangeIsWritten()
    {
        var (page, _, _) = BuildPage(CloudAddress, Cloud);
        var calls = 0;
        _h.Failures["Set-MailboxAutoReplyConfiguration"] = PrecheckFailure;
        _h.AtCall = command =>
        {
            if (command == "Set-MailboxAutoReplyConfiguration" && ++calls == 2)
                _h.Failures.Remove("Set-MailboxAutoReplyConfiguration");
        };

        await SetOof(page);

        Assert.True(GetField<PermissionResult>(page, "setResult").Success, GetField<PermissionResult>(page, "setResult").Message);
        Assert.Equal(2, _h.CallsTo("Set-MailboxAutoReplyConfiguration").Count);
        Assert.Equal(5, _asks);
        Assert.Equal("Success", SingleRow("OutOfOffice_Set").GetProperty("result").GetString());
    }

    // ---- a protected mailbox, written only while the operator may service it -----------------------------------

    private const string ServicerGroup = "S-1-5-21-1000-2000-3000-2222";
    private const string OtherServicerGroup = "S-1-5-21-1000-2000-3000-3333";

    private static void SetServicers(ExchangeWriteHarness h, params string[] groups) =>
        new ExchangeAdminWeb.Services.Storage.SectionAccessRepository(TestConfigStore.Create(h.Dir)).SaveAll(new Dictionary<string, string[]>
        {
            ["OutOfOffice"] = ["S-1-5-21-1000-2000-3000-1111"],
            [ProtectedPrincipalServicerService.SectionKeyFor("OutOfOffice")] = groups,
        });

    /// <summary>The page for the protected on-premises mailbox, its operator a member of both servicer groups.</summary>
    private (Page Page, EmailService Email, Service Service) ProtectedMailboxPage()
    {
        const string entraObject = "5e5e5e5e-0000-4000-8000-000000000001";
        var account = _h.Forest.AddUser("onprem", upn: OnPremAddress, mail: OnPremAddress, proxies: ["SMTP:" + OnPremAddress]);
        _h.GraphSids[entraObject] = account.Sid;
        var exchange = Substitute.For<IIdentityResolver>();
        exchange.ResolveRecipientAsync(Arg.Any<string>()).Returns((ResolvedRecipient?)null);
        exchange.ResolveRecipientAsync(Typed).Returns(new ResolvedRecipient(OnPremAddress, entraObject, "MailUser", ExistsOnPrem: true, ExchangeGuid: OnPrem));
        var (page, email, service) = BuildPage(OnPremAddress, OnPrem);
        SetProperty(page, "Validator", _h.ProtectedValidator(exchange,
            new ProtectedPrincipalConfig { Users = [OnPremAddress], UserIds = [$"{account.Sid}|{OnPremAddress}"] }));
        var signedIn = _h.Operator.Identities.Single();
        _operatorNow = new ClaimsPrincipal(new ClaimsIdentity(
            signedIn.Claims.Concat([new Claim(ClaimTypes.Role, ServicerGroup), new Claim(ClaimTypes.Role, OtherServicerGroup)]),
            signedIn.AuthenticationType));
        return (page, email, service);
    }

    // The grant that let the change begin is an entry in the section-access store, read at every ask. Removed while the
    // write's session opens, after the page's last ask, the service's own ask refuses as the protected mailbox's
    // refusal, and nothing is sent.
    [Fact]
    public async Task TheServicerEntryRemovedWhileTheWritesSessionOpened_IsRefusedAsTheProtectedMailbox_AndNothingIsSent()
    {
        var (page, email, service) = ProtectedMailboxPage();
        SetServicers(_h, ServicerGroup);
        service.OnConnect = connect => { if (connect == 3) SetServicers(_h); };

        await SetOof(page);

        AssertRefusedWithNothingSent(page, email, $"Access denied: {Typed} is protected and cannot be modified through this interface.",
            refusedAt: WriteRefusal.ProtectedPrincipalStep);
    }

    // Still serviced when the command is sent, by another entry than the one that held when the change began: the row
    // names the grant of the last ask, with the rules the protected-principal check matched.
    [Fact]
    public async Task TheServicerEntryChangedAfterThePagesLastAsk_IsWritten_AndTheRowNamesTheGrantThatHeldAtTheLastAsk()
    {
        var (page, _, service) = ProtectedMailboxPage();
        SetServicers(_h, ServicerGroup);
        string? firstNote = null;
        service.OnConnect = connect =>
        {
            if (connect != 3)
                return;
            firstNote = GetField<string?>(page, "servicedNote");
            SetServicers(_h, OtherServicerGroup);
        };

        await SetOof(page);

        Assert.True(GetField<PermissionResult>(page, "setResult").Success, GetField<PermissionResult>(page, "setResult").Message);
        Assert.NotNull(firstNote);
        Assert.EndsWith($"; authorised by {ServicerGroup}", firstNote, StringComparison.Ordinal);
        var row = SingleRow("OnPrem_OutOfOffice_Set");
        Assert.Equal("Success", row.GetProperty("result").GetString());
        Assert.Equal(firstNote[..^ServicerGroup.Length] + OtherServicerGroup, row.GetProperty(ProtectedPrincipalServicing.AuditKey).GetString());
    }

    // The servicer entry cannot be read when the protected-principal check asks it: nothing is known of the operator's
    // grant, so the change is refused as a check that could not be made - never as the protected mailbox's refusal - and
    // nothing is read or written.
    [Fact]
    public async Task TheServicerEntryUnreadableAtTheTargetCheck_IsRefusedAsUnreadable_NotAsTheProtectedMailbox()
    {
        var (page, email, service) = ProtectedMailboxPage();
        SetServicers(_h, ServicerGroup);
        _h.ValidatorSectionStore.ReadsFail = true;

        await SetOof(page);

        var shown = GetField<PermissionResult>(page, "setResult");
        Assert.Equal(AuthorizationRecheck.UnreadableNothingWritten, shown.Message);
        Assert.Contains(AuthorizationRecheck.UnreadableNothingWritten, Rendered(page), StringComparison.Ordinal);
        Assert.Equal(0, service.Connects);
        Assert.Empty(_h.CallsTo("Get-MailboxAutoReplyConfiguration"));
        Assert.Empty(_h.CallsTo("Set-MailboxAutoReplyConfiguration"));
        Assert.Equal(shown.Message, SingleRow("OutOfOffice_Denied").GetProperty("error").GetString());
        Assert.Empty(email.ReceivedCalls());
    }

    [Fact]
    public async Task AChangeToACloudMailbox_OpensNoOnPremSession_AndIsRecordedAsBefore()
    {
        var (page, email, service) = BuildPage(CloudAddress, Cloud);

        await SetOof(page);

        Assert.True(GetField<PermissionResult>(page, "setResult").Success);
        Assert.Equal(0, service.Connects);
        Assert.Equal(0, service.CredentialLookups);
        Assert.Empty(_h.CallsTo("Invoke-Command"));
        var row = SingleRow("OutOfOffice_Set");
        Assert.Equal("Success", row.GetProperty("result").GetString());
        Assert.Equal(Cloud.ToString("D"), row.GetProperty(ValidatedMailbox.AuditKey).GetString());
        Assert.False(row.TryGetProperty("mutationAttempted", out _));
        Assert.Equal("SetOutOfOffice_Enabled", Assert.Single(Mails(email, nameof(EmailService.SendAdminNotificationAsync)))[2]);
    }
}
