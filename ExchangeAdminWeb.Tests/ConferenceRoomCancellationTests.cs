using System.Collections;
using System.Management.Automation.Runspaces;
using System.Reflection;
using System.Security.Claims;
using ExchangeAdminWeb.Models;
using ExchangeAdminWeb.Modules;
using ExchangeAdminWeb.Services;
using ExchangeAdminWeb.Services.Storage;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using static ExchangeAdminWeb.Tests.MigrationStubExchange;
using Page = ExchangeAdminWeb.Components.Pages.ConferenceRooms;

namespace ExchangeAdminWeb.Tests;

/// <summary>
/// Finding kd-59, Conference Rooms. A single-room Room Finder apply fetched its on-prem AD credential with no cancellation
/// token, so an operator's cancel left the vault request running and the row went on to write. The page's activity token now
/// reaches the two preflights' credential fetches - the City/State/Country one and the on-prem room-list one - both before
/// Set-Place, so a cancel there ends the row with nothing written, filed Cancelled in the app's phrase for one (kd-57). The
/// two fetches after Set-Place take none, on purpose: a cancel there would leave the room half-configured. kd-73 (2): a cancel
/// landing after the preflights' fetches and before Set-Place is caught by one check just before Set-Place, the same way.
/// kd-75: and one landing while Set-Place's call waits for a pool connection, by a look inside that call before its command.
/// </summary>
/// <remarks>
/// The real service over <see cref="ExchangeWriteHarness"/> (stand-in Exchange and directory), its credentials through a
/// real <see cref="ModuleCredentialService"/> and a real <see cref="DelineaService"/> whose secret request waits until its
/// caller cancels (<see cref="CancellableVaultCredentials"/>). The page's handler runs by reflection, as
/// <c>ConferenceRoomDirectoryAuditTests</c> runs it, with an activity whose token the test cancels as the navigation guard's
/// OK does. Every wait is bounded. No vault, no directory, no Exchange.
/// </remarks>
public sealed class ConferenceRoomCancellationTests : IDisposable
{
    private const string Typed = "room1@contoso.test";
    private const string Building = "Building 1";
    private static readonly Guid Checked = Guid.Parse("0f0f0f0f-1111-4222-8333-444444444444");
    private const string CheckedObject = "5a5a5a5a-0000-4000-8000-000000000001";
    private static readonly string List = ConferenceRoomService.BuildRoomListName(Building);
    private static readonly TimeSpan Bound = CancellableVaultCredentials.Bound;

    // Exchange Online's refusal of a cloud add to a list synchronized from on-premises.
    private const string OnPremMastered =
        "The operation on the group failed because it's out of the current user's write scope. The action can't be "
        + "performed on the object because the object is being synchronized from your on-premises organization.";

    private readonly ExchangeWriteHarness _h = new();
    private readonly CancellableVaultCredentials _credentials = new("ConferenceRooms");
    private readonly SectionAccessService _sectionAccess;
    private EmailService? _pageEmail;

    public ConferenceRoomCancellationTests()
    {
        _h.AddMailbox(Typed, Checked, recipientTypeDetails: "RoomMailbox");
        _h.DirectoryObjects[CheckedObject] = new Hashtable
        {
            ["ObjectGUID"] = Guid.Parse(CheckedObject),
            ["DistinguishedName"] = "CN=Room 1,OU=Rooms,DC=contoso,DC=test",
        };
        var store = TestConfigStore.Create(_h.Dir);
        new SectionAccessRepository(store).SaveAll(new Dictionary<string, string[]> { ["ConferenceRooms"] = ["AllUsers"] });
        _sectionAccess = new SectionAccessService(_h.Config, NullLogger<SectionAccessService>.Instance, Environment(),
            new ModuleCatalog(), new SectionAccessRepository(store));
    }

    public void Dispose()
    {
        _credentials.Dispose();
        _h.Dispose();
    }

    /// <summary>The room service over the harness, its credentials through the fixture's vault.</summary>
    private sealed class Service : ConferenceRoomService
    {
        private readonly ExchangeWriteHarness _h;

        public Service(ExchangeWriteHarness h, ModuleCredentialService credentials)
            : base(h.Pool, null!, h.ModuleConfig, credentials, h.Trace, h.Config, NullLogger<ConferenceRoomService>.Instance) => _h = h;

        /// <summary>Run as a lookup whose purpose contains <see cref="BeforeLookupFor"/> starts: where a test cancels.</summary>
        public Action? BeforeLookup { get; init; }

        public string? BeforeLookupFor { get; init; }

        /// <summary>
        /// kd-73. Run once a lookup whose purpose contains <see cref="AfterLookupFor"/> has come back with its credential:
        /// where a test cancels after the fetch, while the preflight's directory reads and the room list's resolution run.
        /// </summary>
        public Action? AfterLookup { get; init; }

        public string? AfterLookupFor { get; init; }

        /// <summary>
        /// kd-75. Awaited after <see cref="AfterLookup"/>, inside the row's own flow: where a test takes every pool connection,
        /// so that Set-Place's call - the row's next pool borrow - waits for one.
        /// </summary>
        public Func<Task>? AfterLookupAsync { get; init; }

        protected override Task<ModuleCredentialLookup> LookupDirectoryCredentialAsync(string purpose, CancellationToken cancellationToken)
        {
            if (BeforeLookupFor is { } text && purpose.Contains(text, StringComparison.Ordinal))
                BeforeLookup?.Invoke();
            var lookup = base.LookupDirectoryCredentialAsync(purpose, cancellationToken);
            return AfterLookupFor is { } after && purpose.Contains(after, StringComparison.Ordinal) ? ThenAsync(lookup) : lookup;
        }

        private async Task<ModuleCredentialLookup> ThenAsync(Task<ModuleCredentialLookup> lookup)
        {
            var answered = await lookup;
            AfterLookup?.Invoke();
            if (AfterLookupAsync is { } then)
                await then();
            return answered;
        }

        /// <summary>kd-58 A8. Run as a directory runspace opens: where a test cancels at a preflight's directory step.</summary>
        public Action? AsTheDirectoryRunspaceOpens { get; init; }

        protected override Runspace OpenDirectoryRunspace()
        {
            var runspace = _h.OpenDirectoryRunspace();
            AsTheDirectoryRunspaceOpens?.Invoke();
            return runspace;
        }
    }

    private static ValidatedMailbox Room() => ExchangeWriteHarness.Validated(Checked, CheckedObject);

    private static Task<RoomOperationResult> Apply(Service service, CancellationToken cancellationToken, string city = "") =>
        service.SetRoomMetadataAndListAsync(Typed, Room(), city, Building, 8, "2", "Second", "TV", "Polycom", "", "",
            "GMT Standard Time", cancellationToken);

    // The finding, at the City/State/Country preflight: before, the cancel reached nothing, the vault request ran its course
    // and the row went on to Set-Place.
    [Fact]
    public async Task ACancelDuringTheLocationPreflightsCredentialRead_EndsTheRowBeforeAnyWrite()
    {
        using var cancel = new CancellationTokenSource();
        var apply = Apply(new Service(_h, _credentials.Service), cancel.Token, city: "Dublin");
        await _credentials.SecretRequested.WaitAsync(Bound, TestContext.Current.CancellationToken);

        await cancel.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => apply.WaitAsync(Bound, TestContext.Current.CancellationToken));
        Assert.True(_credentials.RequestCancelled);
        Assert.Empty(_h.Writes);
    }

    // The same at the on-prem room-list preflight: a list synchronized from on-premises, no City/State/Country, so the
    // list's credential fetch is the row's first.
    [Fact]
    public async Task ACancelDuringTheRoomListPreflightsCredentialRead_EndsTheRowBeforeAnyWrite()
    {
        _h.ListSyncState[List] = true;
        _h.Failures["Add-DistributionGroupMember"] = OnPremMastered;
        using var cancel = new CancellationTokenSource();
        var apply = Apply(new Service(_h, _credentials.Service), cancel.Token);
        await _credentials.SecretRequested.WaitAsync(Bound, TestContext.Current.CancellationToken);

        await cancel.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => apply.WaitAsync(Bound, TestContext.Current.CancellationToken));
        Assert.True(_credentials.RequestCancelled);
        Assert.Empty(_h.Writes);
    }

    // kd-73 (2), the gap kd-59 left: a cancel landing once the row's credential has come back - since sweep item 28 the row's one
    // lookup, the City/State/Country preflight's, with the room-list preflight still to run - while the directory reads run, which took no token. Before, nothing looked at the
    // token again and the row went on to Set-Place. The check just before Set-Place ended it there, nothing written; since
    // kd-58 A8 the directory steps' own looks end it sooner, as ConferenceRoomSetupCancellationTests shows.
    [Fact]
    public async Task ACancelAfterTheLastPreflightsCredentialRead_EndsTheRowBeforeSetPlace()
    {
        _h.ListSyncState[List] = true;
        _h.Failures["Add-DistributionGroupMember"] = OnPremMastered;
        _credentials.WaitsAtSecretRequest = int.MaxValue;
        using var cancel = new CancellationTokenSource();
        var service = new Service(_h, _credentials.Service)
        {
            AfterLookupFor = "Set-ADUser preflight",
            AfterLookup = cancel.Cancel,
        };

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            Apply(service, cancel.Token, city: "Dublin").WaitAsync(Bound, TestContext.Current.CancellationToken));

        Assert.True(cancel.IsCancellationRequested);
        Assert.False(_credentials.RequestCancelled);
        Assert.Empty(_h.CallsTo("Set-Place"));
        Assert.Empty(_h.Writes);
    }

    // kd-73 (2) at the page: the activity's token cancelled once the City/State/Country preflight's credential has come back,
    // while its directory reads and the room list's resolution run. The row ends there - at the check before Set-Place, and
    // since kd-58 A8 at the first of those steps' own looks: nothing written, shown and filed Cancelled, the administrators
    // told - as for a cancel at the fetch itself.
    [Fact]
    public async Task ACancelOfTheSetupsActivity_AfterThePreflightsCredentialRead_IsFiledCancelled_WithNothingWritten()
    {
        _credentials.WaitsAtSecretRequest = int.MaxValue;
        using var cancel = new CancellationTokenSource();
        var progress = new RecordingProgress(cancel.Token);
        var service = new Service(_h, _credentials.Service)
        {
            AfterLookupFor = "Set-ADUser preflight",
            AfterLookup = cancel.Cancel,
        };
        var page = BuildPage(service, progress, city: "Dublin");

        await SetupSingleRoom(page).WaitAsync(Bound, TestContext.Current.CancellationToken);

        const string Cancelled = "Cancelled by the operator. Nothing was written.";
        Assert.True(cancel.IsCancellationRequested);
        Assert.False(_credentials.RequestCancelled);
        Assert.Empty(_h.CallsTo("Set-Place"));
        Assert.Empty(_h.Writes);
        var shown = Assert.IsType<RoomOperationResult>(GetField(page, "result"));
        Assert.False(shown.Success);
        Assert.Equal(Cancelled, shown.Message);
        Assert.Equal((false, Cancelled), Assert.Single(progress.Handles).Outcome);
        Assert.False((bool)GetField(page, "isLoading")!);
        var row = Assert.Single(_h.AuditRows(), r => r.GetProperty("action").GetString() == "ConferenceRooms_SetMetadata");
        Assert.Equal("Cancelled", row.GetProperty("result").GetString());
        Assert.Equal(Cancelled, row.GetProperty("error").GetString());
        // The apply's own trace operation completes as the cancel's row is filed: Cancelled, not Failed.
        Assert.Equal("Cancelled", Assert.Single(_h.Completions(), e => e.GetProperty("action").GetString() == "SetMetadata")
            .GetProperty("result").GetString());
        var (success, error) = AdminNotification();
        Assert.False(success);
        Assert.Equal(Cancelled, error);
    }

    // kd-75, the finding: the check before Set-Place runs before RunAsync, and RunAsync's borrow then waits for a free pool
    // connection with no token. Every connection held elsewhere, the operator cancels during that wait: before, nothing looked
    // at the token again, and once a connection freed Set-Place ran and the row wrote. The look inside the pooled call ended
    // the row there, as a cancellation, nothing written; since kd-58 A8 the wait itself takes the token and ends it sooner
    // (ConferenceRoomSetupCancellationTests). A list synchronized from on-premises, so the room-list preflight's credential
    // fetch comes after the row's last pool read before Set-Place: the pool is taken there.
    [Fact]
    public async Task ACancelWhileSetPlaceWaitsForAPoolConnection_EndsTheRowWithNothingWritten()
    {
        _h.ListSyncState[List] = true;
        _h.Failures["Add-DistributionGroupMember"] = OnPremMastered;
        _credentials.WaitsAtSecretRequest = int.MaxValue;
        using var cancel = new CancellationTokenSource();
        var holding = new TaskCompletionSource<List<PooledRunspace>>(TaskCreationOptions.RunContinuationsAsynchronously);
        var service = new Service(_h, _credentials.Service)
        {
            AfterLookupFor = "on-prem room-list membership preflight",
            AfterLookupAsync = async () => holding.SetResult(await HoldEveryPoolConnection()),
        };

        var apply = Apply(service, cancel.Token);
        var held = await holding.Task.WaitAsync(Bound, TestContext.Current.CancellationToken);
        try
        {
            await WaitUntil(() => BorrowsWaitingForAPoolConnection() == 1, "Set-Place's call waits for a pool connection");
            Assert.False(apply.IsCompleted);
            await cancel.CancelAsync();
            ReturnOne(held);

            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => apply.WaitAsync(Bound, TestContext.Current.CancellationToken));
        }
        finally
        {
            ReturnAll(held);
        }

        Assert.False(_credentials.RequestCancelled);
        Assert.Empty(_h.CallsTo("Set-Place"));
        Assert.Empty(_h.Writes);
    }

    // kd-75 at the page: the activity's token cancelled while Set-Place's call waits for a pool connection. Shown and filed
    // Cancelled, nothing written, the administrators told - not the Failed RunAsync would have made of a throw in its call.
    [Fact]
    public async Task ACancelOfTheSetupsActivity_WhileSetPlaceWaitsForAPoolConnection_IsFiledCancelled_WithNothingWritten()
    {
        _h.ListSyncState[List] = true;
        _h.Failures["Add-DistributionGroupMember"] = OnPremMastered;
        _credentials.WaitsAtSecretRequest = int.MaxValue;
        using var cancel = new CancellationTokenSource();
        var progress = new RecordingProgress(cancel.Token);
        var holding = new TaskCompletionSource<List<PooledRunspace>>(TaskCreationOptions.RunContinuationsAsynchronously);
        var service = new Service(_h, _credentials.Service)
        {
            AfterLookupFor = "on-prem room-list membership preflight",
            AfterLookupAsync = async () => holding.SetResult(await HoldEveryPoolConnection()),
        };
        // Sweep item 28: no City/State/Country, so the room-list preflight's lookup is the row's one, after its last pool read.
        var page = BuildPage(service, progress, city: "");

        var run = SetupSingleRoom(page);
        var held = await holding.Task.WaitAsync(Bound, TestContext.Current.CancellationToken);
        try
        {
            await WaitUntil(() => BorrowsWaitingForAPoolConnection() == 1, "Set-Place's call waits for a pool connection");
            Assert.False(run.IsCompleted);
            await cancel.CancelAsync();
            ReturnOne(held);

            await run.WaitAsync(Bound, TestContext.Current.CancellationToken);
        }
        finally
        {
            ReturnAll(held);
        }

        const string Cancelled = "Cancelled by the operator. Nothing was written.";
        Assert.False(_credentials.RequestCancelled);
        Assert.Empty(_h.CallsTo("Set-Place"));
        Assert.Empty(_h.Writes);
        var shown = Assert.IsType<RoomOperationResult>(GetField(page, "result"));
        Assert.False(shown.Success);
        Assert.Equal(Cancelled, shown.Message);
        Assert.Equal((false, Cancelled), Assert.Single(progress.Handles).Outcome);
        Assert.False((bool)GetField(page, "isLoading")!);
        var row = Assert.Single(_h.AuditRows(), r => r.GetProperty("action").GetString() == "ConferenceRooms_SetMetadata");
        Assert.Equal("Cancelled", row.GetProperty("result").GetString());
        Assert.Equal(Cancelled, row.GetProperty("error").GetString());
        var (success, error) = AdminNotification();
        Assert.False(success);
        Assert.Equal(Cancelled, error);
    }

    // kd-58 A8 at the page: the activity's token cancelled as the City/State/Country preflight's directory runspace opens,
    // its credential back. The look before the module's import ends the row: shown and filed Cancelled in kd-57's words,
    // nothing written, the administrators told as for a failed row - not the "could not be validated" refusal the preflight's
    // catch made of every throw.
    [Fact]
    public async Task ACancelOfTheSetupsActivity_AtAPreflightsDirectoryStep_IsFiledCancelled_WithNothingWritten()
    {
        _credentials.WaitsAtSecretRequest = int.MaxValue;
        using var cancel = new CancellationTokenSource();
        var progress = new RecordingProgress(cancel.Token);
        var service = new Service(_h, _credentials.Service) { AsTheDirectoryRunspaceOpens = cancel.Cancel };
        var page = BuildPage(service, progress, city: "Dublin");

        await SetupSingleRoom(page).WaitAsync(Bound, TestContext.Current.CancellationToken);

        const string Cancelled = "Cancelled by the operator. Nothing was written.";
        Assert.True(cancel.IsCancellationRequested);
        Assert.Empty(_h.CallsTo("Set-Place"));
        Assert.Empty(_h.Writes);
        var shown = Assert.IsType<RoomOperationResult>(GetField(page, "result"));
        Assert.False(shown.Success);
        Assert.Equal(Cancelled, shown.Message);
        Assert.Equal((false, Cancelled), Assert.Single(progress.Handles).Outcome);
        var row = Assert.Single(_h.AuditRows(), r => r.GetProperty("action").GetString() == "ConferenceRooms_SetMetadata");
        Assert.Equal("Cancelled", row.GetProperty("result").GetString());
        Assert.Equal(Cancelled, row.GetProperty("error").GetString());
        var (success, error) = AdminNotification();
        Assert.False(success);
        Assert.Equal(Cancelled, error);
    }

    // The deliberate limit: once Set-Place has committed, a cancel does not stop the row half-way - the room would be left
    // half-configured, the partial the preflights exist to prevent. The row finishes as it always did. Sweep item 28: the cancel
    // as Set-Place is recorded - the write no longer looks its own credential up.
    [Fact]
    public async Task ACancelAfterSetPlace_LetsTheRowFinish_RatherThanLeaveTheRoomHalfConfigured()
    {
        _credentials.WaitsAtSecretRequest = int.MaxValue;
        using var cancel = new CancellationTokenSource();
        var service = new Service(_h, _credentials.Service);
        _h.AtSetPlace = cancel.Cancel;

        var result = await Apply(service, cancel.Token, city: "Dublin").WaitAsync(Bound, TestContext.Current.CancellationToken);

        Assert.True(cancel.IsCancellationRequested);
        Assert.True(result.Success, result.Message);
        Assert.Single(_h.CallsTo("Set-Place"));
        Assert.Single(_h.CallsTo("Set-ADUser"));
    }

    // The finding at the page: the activity's token is the one the navigation guard cancels, and the page passes it.
    [Fact]
    public async Task ACancelOfTheSetupsActivity_DuringAPreflightsCredentialRead_IsFiledCancelled_WithNothingWritten()
    {
        using var cancel = new CancellationTokenSource();
        var progress = new RecordingProgress(cancel.Token);
        var page = BuildPage(new Service(_h, _credentials.Service), progress, city: "Dublin");

        var run = SetupSingleRoom(page);
        await _credentials.SecretRequested.WaitAsync(Bound, TestContext.Current.CancellationToken);
        await cancel.CancelAsync();
        await run.WaitAsync(Bound, TestContext.Current.CancellationToken);

        const string Cancelled = "Cancelled by the operator. Nothing was written.";
        Assert.True(_credentials.RequestCancelled);
        Assert.Empty(_h.Writes);
        var shown = Assert.IsType<RoomOperationResult>(GetField(page, "result"));
        Assert.False(shown.Success);
        Assert.Equal(Cancelled, shown.Message);
        Assert.Equal((false, Cancelled), Assert.Single(progress.Handles).Outcome);
        Assert.False((bool)GetField(page, "isLoading")!);
        var row = Assert.Single(_h.AuditRows(), r => r.GetProperty("action").GetString() == "ConferenceRooms_SetMetadata");
        Assert.Equal("Cancelled", row.GetProperty("result").GetString());
        Assert.Equal(Cancelled, row.GetProperty("error").GetString());
        var (success, error) = AdminNotification();
        Assert.False(success);
        Assert.Equal(Cancelled, error);
    }

    // The control, kd-14's and kd-37's rule: a vault request that gives up by itself, with nobody cancelling, is a credential
    // that could not be read - the preflight's refusal, filed Failed, as before. Not the operator's cancel.
    [Fact]
    public async Task AVaultRequestThatTimesOutUnasked_IsStillTheCredentialRefusal_NotACancel()
    {
        _credentials.TimesOut = true;
        var progress = new RecordingProgress();
        var page = BuildPage(new Service(_h, _credentials.Service), progress, city: "Dublin");

        await SetupSingleRoom(page).WaitAsync(Bound, TestContext.Current.CancellationToken);

        var refusal = $"{ConferenceRoomService.DirectoryCredentialRefusal(ModuleCredentialFailure.NotReturned)}. City/State/Country could not be written. Nothing was written.";
        Assert.Empty(_h.Writes);
        var shown = Assert.IsType<RoomOperationResult>(GetField(page, "result"));
        Assert.Equal(refusal, shown.Message);
        var row = Assert.Single(_h.AuditRows(), r => r.GetProperty("action").GetString() == "ConferenceRooms_SetMetadata");
        Assert.Equal("Failed", row.GetProperty("result").GetString());
        Assert.Equal(refusal, row.GetProperty("error").GetString());
    }

    // kd-57's rule, the other control: a cancellation the operator did not ask for - the activity's token is live - is not
    // filed as theirs. It stays a row that failed: thrown by the credential lookup, it is the preflight's refusal of a
    // credential that could not be read, as any other throw of that lookup is.
    [Fact]
    public async Task ACancellationTheOperatorDidNotAskFor_IsStillARowThatFailed()
    {
        var progress = new RecordingProgress();
        var service = new Service(_h, _credentials.Service)
        {
            BeforeLookupFor = "Set-ADUser preflight",
            BeforeLookup = () => throw new OperationCanceledException("the directory read was cancelled"),
        };
        var page = BuildPage(service, progress, city: "Dublin");

        await SetupSingleRoom(page).WaitAsync(Bound, TestContext.Current.CancellationToken);

        Assert.Empty(_h.Writes);
        var shown = Assert.IsType<RoomOperationResult>(GetField(page, "result"));
        Assert.Equal(ConferenceRoomService.DirectoryCredentialLookupFailed + ". City/State/Country could not be written. Nothing was written.", shown.Message);
        var row = Assert.Single(_h.AuditRows(), r => r.GetProperty("action").GetString() == "ConferenceRooms_SetMetadata");
        Assert.Equal("Failed", row.GetProperty("result").GetString());
        Assert.Equal(shown.Message, row.GetProperty("error").GetString());
    }

    // ---- kd-75: the pool, saturated -----------------------------------------------------------------------------------

    /// <summary>
    /// Every connection the pool admits at once - five (<c>ExoConnectionPool</c>'s slots) - borrowed and held, so the next
    /// borrow waits for one to come back.
    /// </summary>
    private async Task<List<PooledRunspace>> HoldEveryPoolConnection()
    {
        var held = new List<PooledRunspace>();
        for (var i = 0; i < 5; i++)
            held.Add(await _h.Pool.BorrowAsync(TestContext.Current.CancellationToken));
        return held;
    }

    private void ReturnOne(List<PooledRunspace> held)
    {
        _h.Pool.Return(held[0]);
        held.RemoveAt(0);
    }

    private void ReturnAll(List<PooledRunspace> held)
    {
        foreach (var runspace in held)
            _h.Pool.Return(runspace);
        held.Clear();
    }

    /// <summary>
    /// How many borrows are waiting for a free connection, from the pool's own trace: a slot asked for that was neither
    /// granted nor refused. Read while a borrow waits, so a line still being written can be incomplete; it is skipped and
    /// read whole the next time.
    /// </summary>
    private int BorrowsWaitingForAPoolConnection()
    {
        var (asked, granted, refused) = (0, 0, 0);
        foreach (var path in _h.Jsonl.GetTraceLogPaths(DateTime.Now).Where(File.Exists))
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var reader = new StreamReader(stream);
            while (reader.ReadLine() is { } line)
            {
                if (string.IsNullOrWhiteSpace(line))
                    continue;
                string? stage, result;
                try
                {
                    using var step = System.Text.Json.JsonDocument.Parse(line);
                    stage = step.RootElement.TryGetProperty("stage", out var s) ? s.GetString() : null;
                    result = step.RootElement.TryGetProperty("result", out var r) ? r.GetString() : null;
                }
                catch (System.Text.Json.JsonException)
                {
                    continue;
                }

                if (stage == "ExoPoolSlotRequested" && result is "Failed" or "Cancelled") // kd-58: a cancelled wait ends too
                    refused++;
                else if (stage == "ExoPoolSlotRequested")
                    asked++;
                else if (stage == "ExoPoolSlotAcquired")
                    granted++;
            }
        }
        return asked - granted - refused;
    }

    private static async Task WaitUntil(Func<bool> condition, string what)
    {
        var deadline = DateTime.UtcNow + Bound;
        while (!condition())
        {
            Assert.True(DateTime.UtcNow < deadline, $"Timed out waiting until {what}.");
            await Task.Delay(20, TestContext.Current.CancellationToken);
        }
    }

    // ---- the page harness, as ConferenceRoomDirectoryAuditTests builds it ------------------------------------------------

    private static Task SetupSingleRoom(Page page) =>
        (Task)typeof(Page).GetMethod("SetupSingleRoom", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(page, null)!;

    private (bool Success, string? Error) AdminNotification()
    {
        var call = Assert.Single(_pageEmail!.ReceivedCalls(), c => c.GetMethodInfo().Name == nameof(EmailService.SendAdminNotificationAsync)
            && (c.GetArguments()[2] as string) == "ConferenceRooms_SetMetadata");
        var arguments = call.GetArguments();
        return ((bool)arguments[3]!, (string?)arguments[6]);
    }

    private Page BuildPage(ConferenceRoomService service, RecordingProgress progress, string city)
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
        SetProperty(page, "Progress", progress);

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

    private ConferenceRoomBinder Binder()
    {
        var env = Environment();
        var extLog = new ExtendedLogService(_h.Config, env, TestConfigStore.CreateAppSettings(_h.Dir), NullLogger<ExtendedLogService>.Instance);
        var delinea = new DelineaService(HttpClients(), TestVault.From(_h.Config), NullLogger<DelineaService>.Instance, extLog, _h.Trace);
        var check = new RoomResolvingCheck(env, _h.Config, _h.ModuleConfig, TestConfigStore.CreateProtectedPrincipal(_h.Dir), delinea);
        return new ConferenceRoomBinder(RoomBinderFixtures.ExchangeKnowsASyncedRoom(Checked), check, NullLogger<ConferenceRoomBinder>.Instance);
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

    private static object? GetField(Page page, string name) =>
        typeof(Page).GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(page);
}
