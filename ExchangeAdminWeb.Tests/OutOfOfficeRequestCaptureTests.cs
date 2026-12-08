using System.Collections;
using System.Globalization;
using System.Management.Automation;
using System.Management.Automation.Runspaces;
using System.Net;
using System.Reflection;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using ExchangeAdminWeb.Models;
using ExchangeAdminWeb.Modules;
using ExchangeAdminWeb.Services;
using ExchangeAdminWeb.Services.Progress;
using ExchangeAdminWeb.Services.Storage;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.AspNetCore.Components.Rendering;
using Microsoft.AspNetCore.Components.RenderTree;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.JSInterop;
using NSubstitute;
using Page = ExchangeAdminWeb.Components.Pages.OutOfOffice;

namespace ExchangeAdminWeb.Tests;

/// <summary>
/// Audit finding aud-a7b: Out of Office must write, audit and notify the inputs it captured before
/// its first await, whatever the bound fields say by the time the awaits return.
/// </summary>
/// <remarks>
/// Behaviour, not text. A real page instance is driven through reflection (the Comms-10k idiom)
/// over a real <see cref="OutOfOfficeService"/> on a real pool, whose connect seam hands out an
/// in-process runspace carrying stub <c>Get-</c> / <c>Set-MailboxAutoReplyConfiguration</c>
/// functions; the Set stub records the parameters it was bound with. The validator is real with
/// nothing protected - it still asks a substituted resolver which mailbox the target is, because
/// the write is bound to that mailbox (aud-a2d) - the audit is real over a temp JSONL root and is
/// read back, and the email service is a substitute whose virtual admin and mailbox-owner
/// notifications are captured (the owner's since aud-a7d). The browser is a fake
/// <see cref="Microsoft.JSInterop.IJSRuntime"/> answering the page's time-zone read (aud-a7e).
/// No Exchange, no Graph.
/// </remarks>
public sealed class OutOfOfficeRequestCaptureTests : IDisposable
{
    private const string Mailbox = "alice@contoso.test";
    private const string Ticket = "INC100";
    private const string InternalText = "Away until Friday (internal)";
    private const string ExternalText = "Away until Friday (external)";
    private static readonly DateTime Start = new(2026, 11, 2, 9, 0, 0);
    private static readonly DateTime End = new(2026, 11, 6, 17, 0, 0);
    // aud-a7e. The browser's zone in every harness run unless a test names another. A fixed +05:30
    // offset, so a write that forgot to convert is off by hours, and not the zone of any server this is
    // likely to run on - the server's zone must play no part.
    private const string BrowserZone = "Asia/Kolkata";
    // aud-a7g. Shaped like an IANA id, and resolvable by no server: what a browser reports when this
    // host's time-zone data cannot name its zone.
    private const string UnresolvableZone = "Mars/Olympus_Mons";
    private static readonly DateTime StartUtc = new(2026, 11, 2, 3, 30, 0, DateTimeKind.Utc);
    private static readonly DateTime EndUtc = new(2026, 11, 6, 11, 30, 0, DateTimeKind.Utc);
    private static readonly Guid AliceGuid = Guid.Parse("3c3c3c3c-0000-4000-8000-00000000a11c");
    private static readonly Guid MalloryGuid = Guid.Parse("3c3c3c3c-0000-4000-8000-0000000ba11d");

    private readonly string _dir = Path.Combine(Path.GetTempPath(), "eaw-oof-" + Guid.NewGuid().ToString("N"));
    private readonly IList _setCalls = ArrayList.Synchronized(new ArrayList());
    private readonly IList _getCalls = ArrayList.Synchronized(new ArrayList());
    // aud-a7f. What Get-MailboxAutoReplyConfiguration reports; a test sets it before the read.
    private readonly Hashtable _read = Hashtable.Synchronized(new Hashtable { ["State"] = "Disabled", ["StartTime"] = null, ["EndTime"] = null });
    private readonly SemaphoreSlim _entered = new(0);
    private readonly ManualResetEventSlim _released = new(false);

    // The held operation waits for the test's explicit release. Its wait is bounded only as a watchdog: a gate the test
    // never opened is recorded here and the held step throws rather than carrying on, and the test fails on the record.
    private static readonly TimeSpan GateWatchdog = TimeSpan.FromSeconds(60);
    private readonly System.Collections.Concurrent.ConcurrentQueue<string> _gateTimedOut = new();
    private readonly ActivityProgressService _progress = new();
    private ExoConnectionPool? _pool;
    private JsonlLogService? _jsonl;

    public void Dispose()
    {
        _released.Set();
        _pool?.Dispose();
        _progress.Dispose();
        _entered.Dispose();
        _released.Dispose();
        try { Directory.Delete(_dir, recursive: true); } catch { }
    }

    // ---- the page's own check, held, then answered ----------------------------------------------

    // The page opened afresh with its own check (OutOfOffice) held, as a policy decision waiting for the directory holds it;
    // both forms filled in, so a handler that is not stopped reads or writes the mailbox.
    private (Page Page, HeldPageVerdict Verdict, Task Opening, RenderedPage Rendered) OpenedWithTheCheckHeld()
    {
        var (page, _) = BuildPage(holdAt: "none");
        SetField(page, "authChecked", false);
        SetField(page, "checkEmail", Mailbox);
        SetProperty(page, "ClientInfo", new ClientInfoService { IpAddress = "10.0.0.5" });
        var verdict = new HeldPageVerdict("OutOfOffice");
        verdict.Inject(page, "out-of-office");
        return (page, verdict, HeldPageVerdict.Open(page), new RenderedPage(page, "out-of-office", services => services.AddSingleton(_pool!)));
    }

    private async Task NothingIsReadOrWritten(Page page)
    {
        await CheckStatus(page);
        await (Task)typeof(Page).GetMethod("SetOof", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(page, null)!;
        Assert.Empty(_getCalls);
        Assert.Empty(_setCalls);
    }

    [Fact]
    public async Task WhileThePagesCheckIsHeld_AndAfterItRefuses_NothingIsShownAndTheMailboxIsNeitherReadNorWritten()
    {
        var (page, verdict, opening, rendered) = OpenedWithTheCheckHeld();
        using (rendered)
        {
            Assert.DoesNotContain("Check Status", rendered.Text(), StringComparison.Ordinal);
            await NothingIsReadOrWritten(page);

            verdict.Release(granted: false);
            await opening;

            Assert.Equal(["access-denied"], verdict.Navigation.Visited);
            Assert.DoesNotContain("Check Status", rendered.Text(), StringComparison.Ordinal);
            await NothingIsReadOrWritten(page);
        }
    }

    [Fact]
    public async Task WhenThePagesCheckIsGranted_TheFormsAreThereAndTheStatusIsRead()
    {
        var (page, verdict, opening, rendered) = OpenedWithTheCheckHeld();
        using (rendered)
        {
            verdict.Release(granted: true);
            await opening;

            Assert.Contains("Check Status", rendered.Text(), StringComparison.Ordinal);
            await CheckStatus(page);
            Assert.Contains(Mailbox, _getCalls.Cast<string>());
        }
    }

    // ---- the harness ------------------------------------------------------------------------

    /// <param name="holdAt">
    /// Where the operation pauses: "auth" (its first await), "read" (the previous-state read) or
    /// "write" (inside Set-MailboxAutoReplyConfiguration). Anything else never pauses.
    /// </param>
    private (Page Page, EmailService Email) BuildPage(string holdAt, bool authorized = true, string? browserZone = BrowserZone)
    {
        Directory.CreateDirectory(_dir);
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Audit:LogRoot"] = _dir,
            ["Delinea:SecretServerUrl"] = "https://vault.invalid",
            ["ExchangeOnline:AppId"] = "11111111-1111-1111-1111-111111111111",
            ["ExchangeOnline:Organization"] = "contoso.onmicrosoft.com",
        }).Build();
        var env = Substitute.For<IWebHostEnvironment>();
        env.ContentRootPath.Returns(_dir);
        var store = TestConfigStore.Create(_dir);
        var catalog = new ModuleCatalog();
        var moduleConfig = new ModuleConfigService(catalog, env, new ModuleConfigRepository(store),
            Substitute.For<ILogger<ModuleConfigService>>());
        var enablement = new ModuleEnablementService(catalog, env, moduleConfig, new ModuleEnablementRepository(store),
            config, Substitute.For<ILogger<ModuleEnablementService>>());
        enablement.SaveEnablement(new Dictionary<string, bool> { [ExoConnectionPool.ConfigModuleKey] = true });
        _jsonl = new JsonlLogService(config, Substitute.For<ILogger<JsonlLogService>>());
        var trace = new OperationTraceService(config, _jsonl);

        _pool = new ExoConnectionPool(config, moduleConfig, enablement, Substitute.For<ILogger<ExoConnectionPool>>(),
            trace, (_, generation, _) => ExchangeRunspace(generation, holdAt));

        var email = Substitute.For<EmailService>(config, Substitute.For<ILogger<EmailService>>());

        var page = new Page();
        SetProperty(page, "OofService", new OutOfOfficeService(_pool, null!, Substitute.For<ILogger<OutOfOfficeService>>(), config, null!, trace));
        SetProperty(page, "Progress", _progress);
        SetProperty(page, "Audit", new AuditService(_jsonl, trace));
        SetProperty(page, "Email", email);
        SetProperty(page, "Validator", Validator(config, env, moduleConfig, trace));
        SetProperty(page, "AuthStateProvider", Authentication(holdFirstCall: holdAt == "auth"));
        SetProperty(page, "AuthorizationService", Authorization(authorized));
        SetProperty(page, "Revocation", new ExchangeAdminWeb.Authorization.CircuitRevocation());
        SetProperty(page, "Servicers", new ProtectedPrincipalServicerService(
            new SectionAccessService(config, Substitute.For<ILogger<SectionAccessService>>(), env, new ModuleCatalog(),
                new SectionAccessRepository(TestConfigStore.Create(_dir))),
            Substitute.For<ILogger<ProtectedPrincipalServicerService>>()));
        SetProperty(page, "Tickets", new TicketGate(TestServiceNow.Dormant()));
        SetProperty(page, "Logger", NullLogger<Page>.Instance);
        SetProperty(page, "ClientInfo", new ClientInfoService { IpAddress = "10.0.0.5" });
        // aud-a7e: what the first interactive render does - ask the browser for its zone. The schedule
        // fields are set after it, because the read re-bases them to the browser's clock.
        SetProperty(page, "JS", new Browser(browserZone));
        var read = (Task)typeof(Page).GetMethod("ReadScheduleZoneAsync", BindingFlags.Instance | BindingFlags.NonPublic)!
            .Invoke(page, null)!;
        Assert.True(read.IsCompletedSuccessfully, "The page's time-zone read must finish without a renderer.");

        SetField(page, "currentUser", @"CONTOSO\operator");
        SetField(page, "clientIpAddress", "10.0.0.5");
        SetField(page, "setEmail", " " + Mailbox + " ");
        SetField(page, "oofState", "Scheduled");
        SetField(page, "internalMessage", InternalText);
        SetField(page, "externalMessage", ExternalText);
        SetField(page, "startTime", Start);
        SetField(page, "endTime", End);
        SetField(page, "ticketNumber", " " + Ticket + " ");
        SetField(page, "authChecked", true); // the page's own check passed when it opened; these tests drive what follows
        return (page, email);
    }

    /// <summary>What an operator's edit during the operation does: every bound field moves.</summary>
    private static void EditEveryBoundField(Page page)
    {
        SetField(page, "setEmail", "mallory@contoso.test");
        SetField(page, "oofState", "Enabled");
        SetField(page, "internalMessage", "edited internal message");
        SetField(page, "externalMessage", "edited external message");
        SetField(page, "startTime", new DateTime(2027, 1, 4, 8, 0, 0));
        SetField(page, "endTime", new DateTime(2027, 1, 8, 8, 0, 0));
        SetField(page, "ticketNumber", "INC999");
        // Not bound to a control, but an input to the same capture (aud-a7e): moving it proves the
        // write and the notice use the zone the times were captured with.
        SetField(page, "scheduleZone", TimeZoneInfo.FindSystemTimeZoneById("America/New_York"));
    }

    /// <summary>The browser, as far as the page asks it anything: its time zone, or a failure to give one.</summary>
    private sealed class Browser(string? zone) : IJSRuntime
    {
        public ValueTask<TValue> InvokeAsync<TValue>(string identifier, object?[]? args) =>
            InvokeAsync<TValue>(identifier, CancellationToken.None, args);

        public ValueTask<TValue> InvokeAsync<TValue>(string identifier, CancellationToken cancellationToken, object?[]? args) =>
            identifier == "getBrowserTimeZone" && zone is not null
                ? ValueTask.FromResult((TValue)(object)zone)
                : ValueTask.FromException<TValue>(new JSException($"{identifier} could not answer"));
    }

    /// <summary>
    /// aud-a7g. What the page concludes about the schedule's zone from a browser that answers
    /// <paramref name="zone"/> (null: the call fails): the reason it gives, and the zone it settles on.
    /// </summary>
    private static (string? Error, TimeZoneInfo? Zone) ZoneRead(string? zone)
    {
        var page = new Page();
        SetProperty(page, "JS", new Browser(zone));
        SetProperty(page, "Logger", NullLogger<Page>.Instance);
        var read = (Task)typeof(Page).GetMethod("ReadScheduleZoneAsync", BindingFlags.Instance | BindingFlags.NonPublic)!
            .Invoke(page, null)!;
        Assert.True(read.IsCompletedSuccessfully, "The page's time-zone read must finish without a renderer.");
        return (GetField<string?>(page, "scheduleZoneError"), GetField<TimeZoneInfo?>(page, "scheduleZone"));
    }

    private static DateTime Parse(string value) => DateTime.Parse(value, CultureInfo.InvariantCulture);

    /// <summary>An instant, as a DateTime of Kind Utc.</summary>
    private static DateTime Utc(string value) =>
        DateTime.Parse(value, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal);

    /// <summary>
    /// What the next status check reads: a Scheduled auto-reply with this window, each time handed to
    /// the stub as the object given - a <see cref="DateTime"/>, or (aud-a7h) whatever else it may be.
    /// </summary>
    private void ReadBack(object? start, object? end)
    {
        _read["State"] = "Scheduled";
        _read["StartTime"] = start;
        _read["EndTime"] = end;
    }

    /// <summary>The Check Status tab after a check of the mailbox: its rendered text.</summary>
    private static async Task<string> CheckedStatus(Page page)
    {
        SetField(page, "tabIndex", 0);
        SetField(page, "checkEmail", Mailbox);
        await CheckStatus(page);
        Assert.Null(GetField<OutOfOfficeResult>(page, "checkResult").Error);
        return Rendered(page).Text;
    }

    private PooledRunspace ExchangeRunspace(long generation, string holdAt)
    {
        var state = InitialSessionState.CreateDefault2();
        state.Variables.Add(new SessionStateVariableEntry("SetCalls", _setCalls, null));
        state.Variables.Add(new SessionStateVariableEntry("GetCalls", _getCalls, null));
        state.Variables.Add(new SessionStateVariableEntry("Read", _read, null));
        state.Variables.Add(new SessionStateVariableEntry("HoldAt", holdAt, null));
        state.Variables.Add(new SessionStateVariableEntry("Entered", _entered, null));
        state.Variables.Add(new SessionStateVariableEntry("Released", _released, null));
        state.Variables.Add(new SessionStateVariableEntry("GateTimedOut", _gateTimedOut, null));
        state.Variables.Add(new SessionStateVariableEntry("GateWatchdog", GateWatchdog, null));
        // The location read: every mailbox this harness is asked about lives in Exchange Online.
        state.Commands.Add(new SessionStateFunctionEntry("Get-Mailbox", """
            [CmdletBinding()]
            param([string] $Identity)
            [pscustomobject]@{ Identity = $Identity }
            """));
        state.Commands.Add(new SessionStateFunctionEntry("Get-MailboxAutoReplyConfiguration", """
            [CmdletBinding()]
            param([string] $Identity)
            [void]$GetCalls.Add($Identity)
            if ($HoldAt -eq 'read') {
                [void]$Entered.Release()
                if (-not $Released.Wait($GateWatchdog)) { $GateTimedOut.Enqueue('read'); throw 'The held read was never released by the test.' }
            }
            [pscustomobject]@{ AutoReplyState = $Read['State']; InternalMessage = $null; ExternalMessage = $null; StartTime = $Read['StartTime']; EndTime = $Read['EndTime'] }
            """));
        state.Commands.Add(new SessionStateFunctionEntry("Set-MailboxAutoReplyConfiguration", """
            [CmdletBinding()]
            param([string] $Identity, [string] $AutoReplyState, [string] $InternalMessage,
                  [string] $ExternalMessage, [datetime] $StartTime, [datetime] $EndTime)
            if ($HoldAt -eq 'write') {
                [void]$Entered.Release()
                if (-not $Released.Wait($GateWatchdog)) { $GateTimedOut.Enqueue('write'); throw 'The held write was never released by the test.' }
            }
            $bound = @{}
            foreach ($key in $PSBoundParameters.Keys) { if ($key -ne 'ErrorAction') { $bound[$key] = $PSBoundParameters[$key] } }
            [void]$SetCalls.Add($bound)
            """));
        var runspace = RunspaceFactory.CreateRunspace(state);
        runspace.Open();
        var ps = PowerShell.Create();
        ps.Runspace = runspace;
        return new PooledRunspace(runspace, ps, generation);
    }

    private PermissionValidator Validator(IConfiguration config, IWebHostEnvironment env, ModuleConfigService moduleConfig,
        OperationTraceService trace)
    {
        var httpClientFactory = Substitute.For<IHttpClientFactory>();
        httpClientFactory.CreateClient(Arg.Any<string>()).Returns(_ => new HttpClient());
        var extLog = new ExtendedLogService(config, env, TestConfigStore.CreateAppSettings(_dir),
            Substitute.For<ILogger<ExtendedLogService>>());
        var delinea = new DelineaService(httpClientFactory, TestVault.From(config), Substitute.For<ILogger<DelineaService>>(), extLog, trace);
        var protectedPrincipals = new ProtectedPrincipalService(env, config, moduleConfig,
            TestConfigStore.CreateProtectedPrincipal(_dir), delinea, Substitute.For<ILogger<ProtectedPrincipalService>>());
        var servicers = new ProtectedPrincipalServicerService(
            new SectionAccessService(config, Substitute.For<ILogger<SectionAccessService>>(), env, new ModuleCatalog(),
                new SectionAccessRepository(TestConfigStore.Create(_dir))),
            Substitute.For<ILogger<ProtectedPrincipalServicerService>>());
        // Nothing is protected, but since aud-a2d the validator still asks Exchange which mailbox the
        // target is, so the write can be bound to it. Each address names its own mailbox.
        var resolver = Substitute.For<IIdentityResolver>();
        resolver.ResolveRecipientAsync(Arg.Any<string>()).Returns((ResolvedRecipient?)null);
        resolver.ResolveRecipientAsync(Mailbox)
            .Returns(new ResolvedRecipient(Mailbox, "ext-alice", "UserMailbox", ExistsOnPrem: false, ExchangeGuid: AliceGuid));
        resolver.ResolveRecipientAsync("mallory@contoso.test")
            .Returns(new ResolvedRecipient("mallory@contoso.test", "ext-mallory", "UserMailbox", ExistsOnPrem: false, ExchangeGuid: MalloryGuid));
        var scopeFactory = Substitute.For<IServiceScopeFactory>();
        var scope = Substitute.For<IServiceScope>();
        var provider = Substitute.For<IServiceProvider>();
        scopeFactory.CreateScope().Returns(scope);
        scope.ServiceProvider.Returns(provider);
        provider.GetService(typeof(IIdentityResolver)).Returns(resolver);
        return new PermissionValidator(config, moduleConfig, _pool!, protectedPrincipals, servicers,
            Substitute.For<ILogger<PermissionValidator>>(), scopeFactory);
    }

    private AuthenticationStateProvider Authentication(bool holdFirstCall)
    {
        var state = new AuthenticationState(new ClaimsPrincipal(new ClaimsIdentity(
            [new Claim(ClaimTypes.Name, @"CONTOSO\operator"), new Claim(ClaimTypes.PrimarySid, RecheckBeforeWriteHarness.OperatorSid)], "test")));
        var calls = 0;
        var provider = Substitute.For<AuthenticationStateProvider>();
        provider.GetAuthenticationStateAsync().Returns(_ =>
            holdFirstCall && Interlocked.Increment(ref calls) == 1
                ? Task.Run(() =>
                {
                    _entered.Release();
                    if (!_released.Wait(GateWatchdog))
                    {
                        _gateTimedOut.Enqueue("auth");
                        throw new TimeoutException("The held authentication read was never released by the test.");
                    }

                    return state;
                })
                : Task.FromResult(state));
        return provider;
    }

    private static IAuthorizationService Authorization(bool allow)
    {
        var service = Substitute.For<IAuthorizationService>();
        service.AuthorizeAsync(Arg.Any<ClaimsPrincipal>(), Arg.Any<object?>(), Arg.Any<string>())
            .Returns(allow ? AuthorizationResult.Success() : AuthorizationResult.Failed());
        return service;
    }

    private static void SetProperty(Page page, string name, object value) =>
        typeof(Page).GetProperty(name, BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(page, value);

    private static void SetField(Page page, string name, object? value) =>
        typeof(Page).GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(page, value);

    private static T GetField<T>(Page page, string name) =>
        (T)typeof(Page).GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(page)!;

    private static Task SetOof(Page page) =>
        (Task)typeof(Page).GetMethod("SetOof", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(page, null)!;

    private static Task CheckStatus(Page page) =>
        (Task)typeof(Page).GetMethod("CheckStatus", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(page, null)!;

    private async Task PauseEditAndRelease(Page page, Task pending)
    {
        Assert.True(await _entered.WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken),
            "The operation never reached its pause point - this test is stale.");
        try
        {
            EditEveryBoundField(page);
        }
        finally
        {
            _released.Set();
        }
        await pending;
        AssertTheGateWasOpenedByTheTest();
    }

    // No held step was let go by its watchdog: every pause ended at the test's release.
    private void AssertTheGateWasOpenedByTheTest() =>
        Assert.True(_gateTimedOut.IsEmpty, "a held step was released by its watchdog, not by the test: " + string.Join(", ", _gateTimedOut));

    private static object? Unwrap(object? value) => value is PSObject wrapped ? wrapped.BaseObject : value;

    private Hashtable SingleWrite() => Assert.IsType<Hashtable>(Assert.Single(_setCalls.Cast<object>()));

    private List<JsonElement> AuditRows()
    {
        var rows = new List<JsonElement>();
        foreach (var path in _jsonl!.GetAuditLogPaths(DateTime.Now).Where(File.Exists))
        {
            foreach (var line in File.ReadAllLines(path).Where(line => !string.IsNullOrWhiteSpace(line)))
            {
                using var document = JsonDocument.Parse(line);
                if (document.RootElement.TryGetProperty("eventType", out var type) && type.GetString() == "audit")
                    rows.Add(document.RootElement.Clone());
            }
        }
        return rows;
    }

    private static JsonElement SingleRow(IEnumerable<JsonElement> rows, string action) =>
        Assert.Single(rows, row => row.GetProperty("action").GetString() == action);

    private static object?[] AdminNotification(EmailService email) =>
        Assert.Single(email.ReceivedCalls(), call => call.GetMethodInfo().Name == nameof(EmailService.SendAdminNotificationAsync))
            .GetArguments();

    private static object?[] UserNotification(EmailService email) =>
        Assert.Single(email.ReceivedCalls(), call => call.GetMethodInfo().Name == nameof(EmailService.SendOofNotificationAsync))
            .GetArguments();

#pragma warning disable BL0006 // the page's compiled render tree is read directly; no renderer is involved
    /// <summary>The page as it renders now: its text, and how many schedule (datetime-local) inputs it offers.</summary>
    private static (string Text, int ScheduleInputs) Rendered(Page page)
    {
        using var builder = new RenderTreeBuilder();
        typeof(Page).GetMethod("BuildRenderTree", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(page, [builder]);
        var frames = builder.GetFrames();
        var text = new StringBuilder();
        var inputs = 0;
        for (var i = 0; i < frames.Count; i++)
        {
            var frame = frames.Array[i];
            if (frame.FrameType == RenderTreeFrameType.Text)
                text.Append(frame.TextContent);
            else if (frame.FrameType == RenderTreeFrameType.Markup)
                text.Append(frame.MarkupContent);
            else if (frame.FrameType == RenderTreeFrameType.Attribute && frame.AttributeName == "type"
                     && Equals(frame.AttributeValue, "datetime-local"))
                inputs++;
        }

        return (text.ToString(), inputs);
    }

    /// <summary>
    /// aud-a7i. The page's text frames and its markup frames, each joined on its own: Blazor encodes a text
    /// frame and writes a markup frame into the page as HTML, so which one carries a value says whether
    /// it can become markup.
    /// </summary>
    private static (string Text, string Markup) Frames(Page page)
    {
        using var builder = new RenderTreeBuilder();
        typeof(Page).GetMethod("BuildRenderTree", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(page, [builder]);
        var frames = builder.GetFrames();
        var text = new StringBuilder();
        var markup = new StringBuilder();
        for (var i = 0; i < frames.Count; i++)
        {
            var frame = frames.Array[i];
            if (frame.FrameType == RenderTreeFrameType.Text)
                text.Append(frame.TextContent);
            else if (frame.FrameType == RenderTreeFrameType.Markup)
                markup.Append(frame.MarkupContent);
        }

        return (text.ToString(), markup.ToString());
    }
#pragma warning restore BL0006

    // ---- the guards -------------------------------------------------------------------------

    [Theory]
    [InlineData("auth")]
    [InlineData("read")]
    [InlineData("write")]
    public async Task AnEditDuringTheOperation_ChangesNeitherWhatIsWrittenNorWhatIsRecorded(string holdAt)
    {
        var (page, email) = BuildPage(holdAt);

        await PauseEditAndRelease(page, SetOof(page));

        // aud-a2d: written to the captured mailbox's GUID - the mailbox the check validated - and
        // the previous-state read is of the same mailbox. The edit moved the box to mallory, whose
        // mailbox has a GUID of its own; neither reaches the write.
        var write = SingleWrite();
        Assert.Equal(AliceGuid.ToString("D"), Unwrap(write["Identity"]));
        Assert.Equal(AliceGuid.ToString("D"), Unwrap(Assert.Single(_getCalls.Cast<object?>())));
        Assert.Equal("Scheduled", Unwrap(write["AutoReplyState"]));
        Assert.Equal(InternalText, Unwrap(write["InternalMessage"]));
        Assert.Equal(ExternalText, Unwrap(write["ExternalMessage"]));
        // aud-a7e: the captured times, as the instants they name in the captured zone.
        Assert.Equal(StartUtc, Unwrap(write["StartTime"]));
        Assert.Equal(EndUtc, Unwrap(write["EndTime"]));

        var row = SingleRow(AuditRows(), "OutOfOffice_Set");
        Assert.Equal(Mailbox, row.GetProperty("target").GetString());
        Assert.Equal(AliceGuid.ToString("D"), row.GetProperty(ValidatedMailbox.AuditKey).GetString());
        Assert.Equal(Ticket, row.GetProperty("ticket").GetString());
        Assert.Equal("Success", row.GetProperty("result").GetString());
        Assert.Equal("Scheduled", row.GetProperty("newState").GetString());

        var notice = AdminNotification(email);
        Assert.Equal("SetOutOfOffice_Scheduled", notice[2]);
        Assert.Equal(true, notice[3]);
        Assert.Equal(Ticket, notice[4]);
        // The administrators' mail names the mailbox on a row of its own, and nothing else: no permission rows.
        var rows = Assert.IsAssignableFrom<IReadOnlyDictionary<string, string>>(notice[5]);
        Assert.Equal(["Mailbox=" + Mailbox], rows.Select(row => $"{row.Key}={row.Value}"));
        Assert.Null(notice[6]);
    }

    // aud-a7d. The mailbox owner's notification took a two-way word, "disabled" or "enabled", so a
    // Scheduled write told the owner their auto-reply "has been enabled", with no window named. Every
    // bound field moves while the write is in flight, so the owner must be told what was written,
    // not what the form says afterwards (aud-a7b's rule). The notification is rendered through the
    // service's own builder: what the page hands over is what the owner reads.
    [Theory]
    [InlineData("Scheduled")]
    [InlineData("Enabled")]
    [InlineData("Disabled")]
    public async Task TheMailboxOwnerIsToldWhatWasWritten_AScheduleWithItsWindow(string state)
    {
        var (page, email) = BuildPage("write");
        SetField(page, "oofState", state);

        await PauseEditAndRelease(page, SetOof(page));

        var notice = UserNotification(email);
        Assert.Equal(Mailbox, notice[0]);
        Assert.Equal(@"CONTOSO\operator", notice[1]);
        var request = Assert.IsType<OutOfOfficeRequest>(notice[2]);
        Assert.Equal(state, request.State);

        var (subject, body) = EmailService.BuildOofNotification((string)notice[1]!, request, DateTime.Now);
        Assert.Equal($"Your Auto-Reply Has Been {state}", subject);
        Assert.Contains($"<h2>Auto-Reply {state}</h2>", body);
        Assert.Contains($"has been <strong>{state.ToLowerInvariant()}</strong>", body);
        if (state == "Scheduled")
        {
            Assert.Contains(WebUtility.HtmlEncode(Start.ToString("MMMM dd, yyyy 'at' h:mm tt")), body);
            Assert.Contains(WebUtility.HtmlEncode(End.ToString("MMMM dd, yyyy 'at' h:mm tt")), body);
        }
        else
        {
            Assert.DoesNotContain("Until:", body);
        }
    }

    [Fact]
    public async Task ARefusal_RecordsTheCapturedTicket_AndLeavesTheFormUsable()
    {
        var (page, _) = BuildPage("auth", authorized: false);

        await PauseEditAndRelease(page, SetOof(page));

        Assert.Empty(_setCalls);
        var row = SingleRow(AuditRows(), "OutOfOffice_Denied");
        Assert.Equal(Mailbox, row.GetProperty("target").GetString());
        Assert.Equal(Ticket, row.GetProperty("ticket").GetString());
        Assert.False(GetField<bool>(page, "isSetting"), "A refusal must not leave the form disabled.");
    }

    [Fact]
    public async Task TheFirstChecksDenial_IsRecordedInItsOwnWords_WithTheRefusalFields()
    {
        // Not held at the first read of the signed-in account: that read is now the first ask's own, which is bounded, and
        // a hold there would be the ask's time-out rather than the denial this test is about.
        var (page, _) = BuildPage("write", authorized: false);

        await SetOof(page);

        Assert.Empty(_setCalls);
        var row = SingleRow(AuditRows(), "OutOfOffice_Denied");
        Assert.Equal("Authorization denied (re-check)", row.GetProperty("error").GetString());
        Assert.Equal("Authorization", row.GetProperty("refusedAt").GetString());
        Assert.False(row.GetProperty("mutationAttempted").GetBoolean());
        Assert.False(row.TryGetProperty(WriteRefusal.AtRecheckKey, out var found) && found.ValueKind == System.Text.Json.JsonValueKind.True,
            "The first check's denial is not one found at a re-check.");
    }

    // The page opened under another account and the set refused at its first ask: the refusal row names the account the
    // ask read, not the page-load account; one that read no usable account says Unknown.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ARefusalAtTheFirstAsk_IsRecordedUnderTheAccountTheAskRead(bool readNoAccount)
    {
        var (page, _) = BuildPage("write", authorized: readNoAccount);
        SetField(page, "currentUser", @"CONTOSO\opened-the-page");
        if (readNoAccount)
        {
            var noAccount = Substitute.For<AuthenticationStateProvider>();
            noAccount.GetAuthenticationStateAsync().Returns(Task.FromResult(new AuthenticationState(new ClaimsPrincipal(
                new ClaimsIdentity([new Claim(ClaimTypes.Name, @"CONTOSO\no-account-sid")], "test")))));
            SetProperty(page, "AuthStateProvider", noAccount);
        }

        await SetOof(page);

        Assert.Empty(_setCalls);
        var row = SingleRow(AuditRows(), "OutOfOffice_Denied");
        Assert.Equal("Authorization", row.GetProperty("refusedAt").GetString());
        Assert.Equal(readNoAccount ? "Unknown" : "operator", row.GetProperty("user").GetString());
    }

    // ---- every row and mail of a set names the account its first ask read, with that account's address ----

    // The page opened under another account, the circuit holding the clicker at each read as signedIn gives it; the
    // circuit's address its own, or none and each account with the address last seen for it.
    private static void OpenedByAnotherAccount(Page page, bool noCircuitAddress, Func<ClaimsPrincipal> signedIn)
    {
        var info = new ClientInfoService { IpAddress = noCircuitAddress ? "Unknown" : ClickActorCases.CircuitAddress };
        info.StoreForUser(ClickActorCases.Opener, ClickActorCases.OpenerAddress, "agent");
        info.StoreForUser(ClickActorCases.Clicker, ClickActorCases.ClickerAddress, "agent");
        info.StoreForUser(ClickActorCases.Other, ClickActorCases.OtherAddress, "agent");
        SetProperty(page, "ClientInfo", info);
        SetField(page, "currentUser", ClickActorCases.Opener);
        SetField(page, "clientIpAddress", noCircuitAddress ? ClickActorCases.OpenerAddress : ClickActorCases.CircuitAddress);
        var auth = Substitute.For<AuthenticationStateProvider>();
        auth.GetAuthenticationStateAsync().Returns(_ => Task.FromResult(new AuthenticationState(signedIn())));
        SetProperty(page, "AuthStateProvider", auth);
    }

    private static ClaimsPrincipal Clicker() => new(new ClaimsIdentity(
        [new Claim(ClaimTypes.Name, ClickActorCases.Clicker), new Claim(ClaimTypes.PrimarySid, ClickActorCases.ClickerSid)], "test"));

    private sealed class NameThrowingIdentity(string accountSid) : ClaimsIdentity([new Claim(ClaimTypes.PrimarySid, accountSid)], "test")
    {
        public override string? Name => throw new InvalidOperationException("the account's name could not be looked up");
    }

    // The page opened under one account and the set clicked under another, who is allowed: the row, the administrators'
    // mail and the owner's notice name the account that clicked; the row and the mail carry its address.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AnAllowedSet_ClickedUnderAnotherAccount_IsRecordedAndMailedUnderTheAccountThatClicked(bool noCircuitAddress)
    {
        var (page, email) = BuildPage("none");
        OpenedByAnotherAccount(page, noCircuitAddress, Clicker);

        await SetOof(page);

        Assert.True(GetField<PermissionResult>(page, "setResult").Success, GetField<PermissionResult>(page, "setResult").Message);
        ClickActorCases.AssertEveryRecordNames(AuditRows(), email, ClickActorCases.Clicker,
            noCircuitAddress ? ClickActorCases.ClickerAddress : ClickActorCases.CircuitAddress);
        await email.Received(1).SendOofNotificationAsync(Arg.Any<string>(), ClickActorCases.Clicker, Arg.Any<OutOfOfficeRequest>());
    }

    // Opened under one account with no circuit address, a set completed under another: a status check made afterwards,
    // which no check stands behind, names the account that clicked, at that account's own address.
    [Fact]
    public async Task AStatusCheckAfterASetUnderAnotherAccount_NamesTheClicker_AtTheClickersAddress()
    {
        var (page, _) = BuildPage("none");
        OpenedByAnotherAccount(page, noCircuitAddress: true, Clicker);

        await SetOof(page);
        Assert.True(GetField<PermissionResult>(page, "setResult").Success, GetField<PermissionResult>(page, "setResult").Message);
        SetField(page, "checkEmail", Mailbox);
        await CheckStatus(page);

        var row = SingleRow(AuditRows(), "CheckOutOfOffice");
        Assert.Equal(ClickActorCases.RowUser(ClickActorCases.Clicker), row.GetProperty("user").GetString());
        Assert.Equal(ClickActorCases.ClickerAddress, row.GetProperty("ip").GetString());
    }

    // With no circuit address: a set refused at its first ask carries the address of the account that ask read; one that
    // read no account says Unknown - never the page-opener's.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ARefusalAtTheFirstAsk_WithNoCircuitAddress_CarriesTheAddressOfTheAccountTheAskRead(bool readNoAccount)
    {
        var (page, email) = BuildPage("none", authorized: false);
        OpenedByAnotherAccount(page, noCircuitAddress: true, readNoAccount
            ? () => new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.Name, @"CONTOSO\no-account-sid")], "test"))
            : Clicker);

        await SetOof(page);

        Assert.Empty(_setCalls);
        Assert.Equal("Authorization", SingleRow(AuditRows(), "OutOfOffice_Denied").GetProperty("refusedAt").GetString());
        ClickActorCases.AssertEveryRecordNames(AuditRows(), email, readNoAccount ? null : ClickActorCases.Clicker,
            readNoAccount ? "Unknown" : ClickActorCases.ClickerAddress);
    }

    // The click's second ask - after the target check - refuses because the circuit came to hold another account: the
    // refusal names the account the click's first ask read, with its address, not the account the later ask read.
    [Fact]
    public async Task ARefusalAtTheSecondAsk_AfterTheAccountChanged_IsRecordedUnderTheAccountThatClicked()
    {
        var (page, email) = BuildPage("none");
        var reads = 0;
        OpenedByAnotherAccount(page, noCircuitAddress: true, () => Interlocked.Increment(ref reads) == 1
            ? Clicker()
            : new ClaimsPrincipal(new ClaimsIdentity(
                [new Claim(ClaimTypes.Name, ClickActorCases.Other), new Claim(ClaimTypes.PrimarySid, ClickActorCases.OtherSid)], "test")));

        await SetOof(page);

        Assert.Empty(_setCalls);
        var row = SingleRow(AuditRows(), "OutOfOffice_Denied");
        RecheckBeforeWriteHarness.AssertRefusalRow(row, WriteRefusal.AccountChangedStep, foundAtRecheck: true);
        ClickActorCases.AssertEveryRecordNames(AuditRows(), email, ClickActorCases.Clicker, ClickActorCases.ClickerAddress);
    }

    // Opened under one account, clicked under another, and the permission withdrawn before a later ask: at the ask after
    // the target check (2), or at the service's own ask immediately before the command (4). Nothing is written, and the
    // refusal row names the account that clicked, at that account's address - never the page-opener.
    [Theory]
    [InlineData(2)]
    [InlineData(4)]
    public async Task ARefusalAtALaterAsk_ClickedUnderAnotherAccount_IsRecordedUnderTheAccountThatClicked(int refusedAsk)
    {
        var (page, email) = BuildPage("none");
        OpenedByAnotherAccount(page, noCircuitAddress: true, Clicker);
        var asks = 0;
        var authorization = Substitute.For<IAuthorizationService>();
        authorization.AuthorizeAsync(Arg.Any<ClaimsPrincipal>(), Arg.Any<object?>(), Arg.Any<string>())
            .Returns(_ => Interlocked.Increment(ref asks) < refusedAsk ? AuthorizationResult.Success() : AuthorizationResult.Failed());
        SetProperty(page, "AuthorizationService", authorization);

        await SetOof(page);

        Assert.Empty(_setCalls);
        Assert.Equal(refusedAsk, asks);
        var row = SingleRow(AuditRows(), "OutOfOffice_Denied");
        RecheckBeforeWriteHarness.AssertRefusalRow(row, "Authorization", foundAtRecheck: true);
        ClickActorCases.AssertEveryRecordNames(AuditRows(), email, ClickActorCases.Clicker, ClickActorCases.ClickerAddress);
    }

    // A signed-in account whose name throws when read: the set completes as it would have, nothing escapes the handler, and
    // its row and mail name no account rather than the page-opener.
    [Fact]
    public async Task AnAccountWhoseNameThrows_SetsAsItWouldHave_AndNamesNoAccount()
    {
        var (page, email) = BuildPage("none");
        OpenedByAnotherAccount(page, noCircuitAddress: false,
            () => new ClaimsPrincipal(new NameThrowingIdentity(ClickActorCases.ClickerSid)));

        await SetOof(page);

        Assert.True(GetField<PermissionResult>(page, "setResult").Success, GetField<PermissionResult>(page, "setResult").Message);
        ClickActorCases.AssertEveryRecordNames(AuditRows(), email, null, ClickActorCases.CircuitAddress);
    }

    // Sweep item 41. The ticket was gated only by the Set button's markup: it is now checked behind the button - presence by
    // the shared rule, then ServiceNow where enabled - before the target check, and the refusal is recorded as this page's
    // other refusals are, with the refusal fields. Nothing is read or written.
    public static TheoryData<string> UnusableTickets => ["", "   ", ((char)0x200B).ToString()]; // a zero-width space alone: nothing visible once sanitized

    [Theory]
    [MemberData(nameof(UnusableTickets))]
    public async Task ASetWithNoUsableTicket_IsRefusedAndRecorded_AndNothingIsWritten(string ticket)
    {
        var (page, _) = BuildPage("write");
        SetField(page, "ticketNumber", ticket);

        await SetOof(page);

        Assert.Empty(_setCalls);
        var row = SingleRow(AuditRows(), "OutOfOffice_Denied");
        Assert.Equal("TicketValidation", row.GetProperty("refusedAt").GetString());
        Assert.False(row.GetProperty("mutationAttempted").GetBoolean());
        Assert.Equal(TicketGate.RequiredMessage, row.GetProperty("error").GetString());
        Assert.False(GetField<bool>(page, "isSetting"), "A refusal must not leave the form disabled.");
    }

    [Fact]
    public async Task ASetWithATicketServiceNowRejects_IsRefusedAndRecorded_AndNothingIsWritten()
    {
        var (page, _) = BuildPage("write");
        var (serviceNow, requests) = TestServiceNow.Enabled("""{"result":[]}""");
        SetProperty(page, "Tickets", new TicketGate(serviceNow));

        await SetOof(page);

        Assert.Empty(_setCalls);
        var row = SingleRow(AuditRows(), "OutOfOffice_Denied");
        Assert.Equal($"Ticket validation failed: Ticket {Ticket} not found in ServiceNow", row.GetProperty("error").GetString());
        Assert.Single(requests);
    }

    // Decision 2026-11-09: a ticket pasted with a zero-width space is checked and recorded with the character removed.
    [Fact]
    public async Task ASetWithATicketTypedWithAZeroWidthSpace_IsCheckedAndRecordedSanitized()
    {
        var (page, _) = BuildPage("write");
        SetField(page, "ticketNumber", TicketPresenceTests.WithZeroWidthSpace(Ticket));
        var (serviceNow, requests) = TestServiceNow.Enabled("""{"result":[]}""");
        SetProperty(page, "Tickets", new TicketGate(serviceNow));

        await SetOof(page);

        Assert.Empty(_setCalls);
        var row = SingleRow(AuditRows(), "OutOfOffice_Denied");
        Assert.Equal($"Ticket validation failed: Ticket {Ticket} not found in ServiceNow", row.GetProperty("error").GetString());
        Assert.Equal(Ticket, row.GetProperty("ticket").GetString());
        Assert.Single(requests);
    }

    [Fact]
    public async Task ASecondSubmitWhileOneIsInFlight_WritesNothing()
    {
        var (page, _) = BuildPage("write");
        var first = SetOof(page);
        Assert.True(await _entered.WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken),
            "The first submit never reached the write - this test is stale.");

        Task second;
        try
        {
            EditEveryBoundField(page);
            // Checked after the edit, immediately before the second submit: the first is still held at its write.
            Assert.False(first.IsCompleted, "The first submit finished before the second could land beside it.");
            second = SetOof(page);
            Assert.True(second.IsCompleted, "A second submit while one is in flight must return at once.");
        }
        finally
        {
            _released.Set();
        }
        await first;
        await second;
        AssertTheGateWasOpenedByTheTest();

        Assert.Equal(AliceGuid.ToString("D"), Unwrap(SingleWrite()["Identity"]));
        SingleRow(AuditRows(), "OutOfOffice_Set");
        Assert.False(GetField<bool>(page, "isSetting"));
    }

    /// <summary>The service with a write that throws out of it: a throw the service itself did not turn into a result.</summary>
    private sealed class WriteThrows(ExoConnectionPool pool, OutOfOfficeLocation location)
        : OutOfOfficeService(pool, null!, NullLogger<OutOfOfficeService>.Instance, new ConfigurationBuilder().Build(), null!, null!)
    {
        public const string Thrown = "The write was interrupted.";

        // The side is given, not read: on-premises without a session, since nothing here may open one.
        public override Task<OutOfOfficeLocation> ReadLocationAsync(string target, ValidatedMailbox? mailbox) => Task.FromResult(location);

        public override Task<OutOfOfficeWrite> SetOutOfOfficeAsync(OutOfOfficeRequest request, ValidatedMailbox? mailbox, OutOfOfficeLocation? location,
            WriteAuthority? authority) =>
            Task.FromException<OutOfOfficeWrite>(new InvalidOperationException(Thrown));
    }

    // The service turns the throws it can place into results - not sent, or outcome unknown. A write that still throws
    // is not known to have come before the command was sent, so its outcome is unknown: recorded Undetermined with what
    // the change was and the identity it was bound to, and mailed to the administrators as unconfirmed, on either side -
    // never "nothing was written", and never left to the handler's last catch, which mails no one. The mailbox owner is
    // told nothing.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AWriteThatThrows_IsRecordedAsAnUnknownOutcome_AndTheAdministratorsAreMailed(bool onPrem)
    {
        var (page, email) = BuildPage("none");
        SetProperty(page, "OofService", new WriteThrows(_pool!, onPrem ? OutOfOfficeLocation.OnPremises : OutOfOfficeLocation.ExchangeOnline));
        var side = onPrem ? "OnPrem_" : "";
        var said = $"Whether the auto-reply of {Mailbox} was changed could not be confirmed: The write was interrupted. Check its auto-reply before trying again.";

        await SetOof(page);

        Assert.Empty(_setCalls);
        var row = SingleRow(AuditRows(), side + "OutOfOffice_Set");
        Assert.Equal("Undetermined", row.GetProperty("result").GetString());
        Assert.Equal(said, row.GetProperty("error").GetString());
        Assert.Equal(Ticket, row.GetProperty("ticket").GetString());
        Assert.Equal(AliceGuid.ToString("D"), row.GetProperty(ValidatedMailbox.AuditKey).GetString());
        Assert.False(row.TryGetProperty("mutationAttempted", out _));

        var notice = AdminNotification(email);
        OutOfOfficeOnPremTests.AssertMailedNotConfirmed(notice, side + "SetOutOfOffice_Scheduled" + PermissionChangeNotifier.UnconfirmedSuffix, Ticket);
        Assert.Equal(Ticket, notice[4]);
        Assert.Equal(said, notice[6]);
        Assert.DoesNotContain(email.ReceivedCalls(), call => call.GetMethodInfo().Name == nameof(EmailService.SendOofNotificationAsync));

        var shown = GetField<PermissionResult>(page, "setResult");
        Assert.False(shown.Success);
        Assert.Equal(said, shown.Message);
        Assert.False(GetField<bool>(page, "isSetting"), "A write that throws must not leave the form disabled.");
    }

    // aud-a7c, the read path's twin of aud-a7b: the status check used to take the lookup audit's
    // target from the box AFTER the read returned, so an edit during the read recorded a lookup of a
    // mailbox that was never read.
    [Fact]
    public async Task AStatusCheck_AuditsTheMailboxItRead_NotWhatTheBoxSaysAfterwards()
    {
        var (page, _) = BuildPage("read");
        SetField(page, "checkEmail", " " + Mailbox + " ");

        var pending = CheckStatus(page);
        Assert.True(await _entered.WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken),
            "The status check never reached its read - this test is stale.");
        try
        {
            SetField(page, "checkEmail", "mallory@contoso.test");
        }
        finally
        {
            _released.Set();
        }
        await pending;

        AssertTheGateWasOpenedByTheTest();
        Assert.Equal(Mailbox, Unwrap(Assert.Single(_getCalls.Cast<object?>())));
        var row = SingleRow(AuditRows(), "CheckOutOfOffice");
        Assert.Equal(Mailbox, row.GetProperty("target").GetString());
        Assert.Equal("Success", row.GetProperty("result").GetString());
        Assert.False(GetField<bool>(page, "isChecking"));
    }

    [Theory]
    [InlineData("Enabled", true, false)]
    [InlineData("Scheduled", true, true)]
    [InlineData("Disabled", false, false)]
    public void TheRequestKeepsOnlyWhatItsStateWrites(string state, bool messages, bool schedule)
    {
        var zone = TimeZoneInfo.FindSystemTimeZoneById(BrowserZone);
        var request = OutOfOfficeRequest.FromForm(" " + Mailbox + " ", state, InternalText, ExternalText, Start, End, zone, " " + Ticket + " ");

        Assert.Equal(Mailbox, request.Mailbox);
        Assert.Equal(Ticket, request.Ticket);
        Assert.Equal(state, request.State);
        Assert.Equal(messages ? InternalText : null, request.InternalMessage);
        Assert.Equal(messages ? ExternalText : null, request.ExternalMessage);
        Assert.Equal(schedule ? Start : null, request.StartTime);
        Assert.Equal(schedule ? End : null, request.EndTime);
        Assert.Equal(schedule ? zone : null, request.ScheduleZone);
    }

    // aud-a7e. The times are typed as wall clock in the browser's zone; Exchange must be handed the
    // instants they name, as UTC, not the unzoned values it would read in a zone of its own. New York's
    // window crosses the end of daylight saving (1 November 2026), so its two ends convert at different
    // offsets - one offset applied to both would get one of them wrong by an hour. The expected values
    // are literals, not computed by the code under test.
    [Theory]
    [InlineData("Asia/Kolkata", "2026-11-02T09:00", "2026-11-06T17:00", "2026-11-02T03:30", "2026-11-06T11:30")]
    [InlineData("America/New_York", "2026-10-30T09:00", "2026-11-06T17:00", "2026-10-30T13:00", "2026-11-06T22:00")]
    // aud-a7g: the day New York's clocks go back, either side of the hour they repeat.
    [InlineData("America/New_York", "2026-11-01T00:30", "2026-11-01T02:30", "2026-11-01T04:30", "2026-11-01T07:30")]
    public async Task AScheduleEnteredInTheBrowsersZone_IsWrittenAsTheSameInstant_InUtc(
        string zone, string start, string end, string startUtc, string endUtc)
    {
        var (page, _) = BuildPage("none", browserZone: zone);
        SetField(page, "startTime", Parse(start));
        SetField(page, "endTime", Parse(end));

        await SetOof(page);

        var write = SingleWrite();
        var writtenStart = Assert.IsType<DateTime>(Unwrap(write["StartTime"]));
        var writtenEnd = Assert.IsType<DateTime>(Unwrap(write["EndTime"]));
        // DateTime equality ignores Kind, so the Kind is asserted on its own.
        Assert.Equal(DateTimeKind.Utc, writtenStart.Kind);
        Assert.Equal(DateTimeKind.Utc, writtenEnd.Kind);
        Assert.Equal(Parse(startUtc), writtenStart);
        Assert.Equal(Parse(endUtc), writtenEnd);
    }

    // aud-a7e, the finding as reported: the owner's notice printed From and Until as bare clock times.
    // Each now carries the zone it was entered in and that zone's offset at that time.
    [Theory]
    [InlineData("Asia/Kolkata", "2026-11-02T09:00", "2026-11-06T17:00", "UTC+05:30", "UTC+05:30")]
    [InlineData("America/New_York", "2026-10-30T09:00", "2026-11-06T17:00", "UTC-04:00", "UTC-05:00")]
    public async Task TheOwnersNotice_NamesTheZone_AndTheOffsetOfEachTime(
        string zone, string start, string end, string startOffset, string endOffset)
    {
        var (page, email) = BuildPage("none", browserZone: zone);
        SetField(page, "startTime", Parse(start));
        SetField(page, "endTime", Parse(end));

        await SetOof(page);

        var request = Assert.IsType<OutOfOfficeRequest>(UserNotification(email)[2]);
        var (_, body) = EmailService.BuildOofNotification(@"CONTOSO\operator", request, DateTime.Now);
        Assert.Contains("<strong>From:</strong> "
            + WebUtility.HtmlEncode($"{Parse(start):MMMM dd, yyyy 'at' h:mm tt} ({zone}, {startOffset})"), body);
        Assert.Contains("<strong>Until:</strong> "
            + WebUtility.HtmlEncode($"{Parse(end):MMMM dd, yyyy 'at' h:mm tt} ({zone}, {endOffset})"), body);
    }

    // aud-a7e. What the operator is told the times mean, beside the fields, and what the owner is told
    // afterwards must be the same zone - and the one the browser reported, not the server's.
    [Fact]
    public async Task ThePageLabelAndTheNotice_NameTheSameZone_TheOneTheTimesWereEnteredIn()
    {
        var (page, email) = BuildPage("none");
        SetField(page, "tabIndex", 1);

        var (text, inputs) = Rendered(page);
        Assert.Equal(2, inputs);
        var stated = Assert.Single(Regex.Matches(text, @"Times are in your browser's time zone, (?<zone>[^\s]+)\."))
            .Groups["zone"].Value;
        Assert.Equal(BrowserZone, stated);

        await SetOof(page);

        var request = Assert.IsType<OutOfOfficeRequest>(UserNotification(email)[2]);
        var (_, body) = EmailService.BuildOofNotification(@"CONTOSO\operator", request, DateTime.Now);
        var from = Regex.Match(body, "<strong>From:</strong> (?<when>[^<]+)<br>").Groups["when"].Value;
        var until = Regex.Match(body, "<strong>Until:</strong> (?<when>[^<]+)</p>").Groups["when"].Value;
        Assert.Contains($"({stated}, ", WebUtility.HtmlDecode(from), StringComparison.Ordinal);
        Assert.Contains($"({stated}, ", WebUtility.HtmlDecode(until), StringComparison.Ordinal);
    }

    // aud-a7e, fail closed. A browser that cannot say which zone it is in leaves the schedule with no
    // moment to name: the fields are not offered, the page says why, and a Scheduled submit is refused
    // before the first await - nothing read, written, audited or sent - with the form left usable.
    // aud-a7g: the same for a zone the browser did name but this server cannot resolve.
    [Theory]
    [InlineData(null)]
    [InlineData(UnresolvableZone)]
    public async Task WithoutTheBrowsersZone_AScheduleIsRefused_BeforeAnythingIsAuditedNotifiedOrWritten(string? browserZone)
    {
        var (page, email) = BuildPage("none", browserZone: browserZone);
        SetField(page, "tabIndex", 1);

        var (text, inputs) = Rendered(page);
        Assert.Equal(0, inputs);
        var reason = GetField<string?>(page, "scheduleZoneError");
        Assert.False(string.IsNullOrEmpty(reason));
        Assert.Contains(reason, text, StringComparison.Ordinal);

        await SetOof(page);

        Assert.NotNull(GetField<string?>(page, "setValidationError"));
        Assert.Empty(_setCalls);
        Assert.Empty(_getCalls);
        Assert.Empty(AuditRows());
        Assert.DoesNotContain(email.ReceivedCalls(), call => call.GetMethodInfo().Name
            is nameof(EmailService.SendAdminNotificationAsync) or nameof(EmailService.SendOofNotificationAsync));
        Assert.False(GetField<bool>(page, "isSetting"));
    }

    // aud-a7f, the finding: the Check Status tab printed a read schedule as bare clock times. A time
    // whose Kind names an instant is shown as the wall clock it reads in the browser's zone, with the
    // zone and that instant's offset. New York's second case is its repeated hour - two instants that
    // both read 01:30, told apart only by their offsets. The expected values are literals.
    [Theory]
    [InlineData("America/New_York", "2026-10-30T13:00:00Z", "2026-11-06T22:00:00Z",
        "2026-10-30 09:00 (America/New_York, UTC-04:00)", "2026-11-06 17:00 (America/New_York, UTC-05:00)")]
    [InlineData("America/New_York", "2026-11-01T05:30:00Z", "2026-11-01T06:30:00Z",
        "2026-11-01 01:30 (America/New_York, UTC-04:00)", "2026-11-01 01:30 (America/New_York, UTC-05:00)")]
    [InlineData("Asia/Kolkata", "2026-11-02T03:30:00Z", "2026-11-06T11:30:00Z",
        "2026-11-02 09:00 (Asia/Kolkata, UTC+05:30)", "2026-11-06 17:00 (Asia/Kolkata, UTC+05:30)")]
    public async Task TheStatusCheck_ShowsAReadScheduleInTheBrowsersZone_WithTheZoneAndEachTimesOffset(
        string zone, string startUtc, string endUtc, string shownStart, string shownEnd)
    {
        var (page, _) = BuildPage("none", browserZone: zone);
        ReadBack(Utc(startUtc), Utc(endUtc));

        var text = await CheckedStatus(page);

        Assert.Contains($"{shownStart} \u2014 {shownEnd}", text, StringComparison.Ordinal);
    }

    // aud-a7f, reversed by aud-a23g, restored by sweep-f item 26. Local is what the remoting layer's deserializer makes
    // of a time written with an offset: this server's clock for the instant written (ReportedTimeBoundaryTests). So a
    // read schedule of Kind Local is shown as its instant is - in the browser's zone, with the zone and each offset.
    [Fact]
    public async Task AReadScheduleOfKindLocal_IsShownAsTheInstantItNames()
    {
        var (page, _) = BuildPage("none", browserZone: "America/New_York");
        ReadBack(Utc("2026-10-30T13:00:00Z").ToLocalTime(), Utc("2026-11-06T22:00:00Z").ToLocalTime());

        var text = await CheckedStatus(page);

        Assert.Contains("2026-10-30 09:00 (America/New_York, UTC-04:00) \u2014 2026-11-06 17:00 (America/New_York, UTC-05:00)", text, StringComparison.Ordinal);
        Assert.DoesNotContain("time zone not reported", text, StringComparison.Ordinal);
    }

    // aud-a7f. A time of Kind Unspecified names no instant. It is shown as reported and given no zone
    // and no offset: reading it as UTC would label it confidently and, whenever that guess is wrong,
    // wrongly by the zone's whole offset.
    [Fact]
    public async Task AReadScheduleThatNamesNoZone_IsShownAsReported_AndIsGivenNone()
    {
        var (page, _) = BuildPage("none", browserZone: "America/New_York");
        ReadBack(new DateTime(2026, 10, 30, 13, 0, 0, DateTimeKind.Unspecified), new DateTime(2026, 11, 6, 22, 0, 0, DateTimeKind.Unspecified));

        var text = await CheckedStatus(page);

        Assert.Contains("2026-10-30 13:00", text, StringComparison.Ordinal);
        Assert.Contains("2026-11-06 22:00", text, StringComparison.Ordinal);
        Assert.DoesNotContain("America/New_York", text, StringComparison.Ordinal);
        Assert.DoesNotContain("UTC", text, StringComparison.Ordinal);
    }

    // aud-a7f. With no browser zone the instant is still known, so it is shown in UTC and labelled so -
    // a stated reference, not a guessed zone.
    [Fact]
    public async Task WithoutTheBrowsersZone_AReadScheduleIsShownInUtc_AndSaysSo()
    {
        var (page, _) = BuildPage("none", browserZone: null);
        ReadBack(Utc("2026-10-30T13:00:00Z"), Utc("2026-11-06T22:00:00Z"));

        var text = await CheckedStatus(page);

        Assert.Contains("2026-10-30 13:00 (UTC, UTC+00:00) \u2014 2026-11-06 22:00 (UTC, UTC+00:00)", text, StringComparison.Ordinal);
    }

    // aud-a7h, the finding: the read took each time `as DateTime?`, so any other type came back null and
    // the tab showed a Scheduled auto-reply with no window. Each form here names the window of aud-a7f's
    // first New York case - 13:00Z on 30 October, 22:00Z on 6 November - and must show it the same way.
    // The offsets are not the browser's (+05:30, -05:00), so a reading that kept the reported wall clock
    // instead of converting the instant would show other times. The expected value is a literal.
    [Theory]
    [InlineData("DateTimeOffset")]
    [InlineData("PSObject wrapping a DateTimeOffset")]
    [InlineData("PSObject wrapping a DateTime")]
    [InlineData("ISO 8601 text")]
    public async Task AReadScheduleOfAnotherType_IsShownAsTheSameInstant(string form)
    {
        var start = new DateTimeOffset(2026, 10, 30, 18, 30, 0, TimeSpan.FromHours(5.5));
        var end = new DateTimeOffset(2026, 11, 7, 3, 30, 0, TimeSpan.FromHours(5.5));
        (object Start, object End) read = form switch
        {
            "DateTimeOffset" => (start, end),
            "PSObject wrapping a DateTimeOffset" => (new PSObject(start), new PSObject(end)),
            "PSObject wrapping a DateTime" => (new PSObject(Utc("2026-10-30T13:00:00Z")), new PSObject(Utc("2026-11-06T22:00:00Z"))),
            "ISO 8601 text" => ("2026-10-30T13:00:00Z", "2026-11-06T17:00:00-05:00"),
            _ => throw new ArgumentOutOfRangeException(nameof(form), form, null),
        };
        var (page, _) = BuildPage("none", browserZone: "America/New_York");
        ReadBack(read.Start, read.End);

        var text = await CheckedStatus(page);

        Assert.Contains("2026-10-30 09:00 (America/New_York, UTC-04:00) \u2014 2026-11-06 17:00 (America/New_York, UTC-05:00)",
            text, StringComparison.Ordinal);
    }

    // aud-a7h. Text with no Z and no offset names no instant, like a DateTime of Kind Unspecified
    // (aud-a7f): shown as reported and given no zone, not read as UTC or as the server's time.
    [Fact]
    public async Task AReadScheduleAsTextThatNamesNoZone_IsShownAsReported_AndIsGivenNone()
    {
        var (page, _) = BuildPage("none", browserZone: "America/New_York");
        ReadBack("2026-10-30T13:00:00", "2026-11-06 22:00");

        var text = await CheckedStatus(page);

        Assert.Contains("2026-10-30 13:00 (time zone not reported) \u2014 2026-11-06 22:00 (time zone not reported)",
            text, StringComparison.Ordinal);
        Assert.DoesNotContain("America/New_York", text, StringComparison.Ordinal);
    }

    // aud-a7h. What cannot be read as a time is shown as a note naming what came back, never as a
    // Scheduled auto-reply with no window. A culture-formatted text is among them: reading 10/30/2026
    // means guessing which culture wrote it. A deserialized object is named by its type name, which
    // says what it was, not by its base object (a property bag). aud-a7i, the finding's first half: and
    // with its text - for a property bag, PowerShell's own text of it - so the operator sees what
    // Exchange said, which involves no guess.
    [Theory]
    [InlineData("a number", "System.Int32", "42")]
    [InlineData("text in a culture's own format", "System.String", "10/30/2026 1:00:00 PM")]
    [InlineData("a deserialized object", "Deserialized.Contoso.Data.ExDateTime", "@{DateTime=Friday, October 30, 2026 1:00:00 PM}")]
    public async Task AReadScheduleThisAppCannotRead_IsShownAsAMarkerNamingWhatCameBackAndItsText_NeverAsAnEmptyWindow(
        string form, string typeName, string shownText)
    {
        object read;
        switch (form)
        {
            case "a number":
                read = 42;
                break;
            case "text in a culture's own format":
                read = "10/30/2026 1:00:00 PM";
                break;
            default:
                var deserialized = new PSObject();
                deserialized.TypeNames.Insert(0, typeName);
                deserialized.Properties.Add(new PSNoteProperty("DateTime", "Friday, October 30, 2026 1:00:00 PM"));
                read = deserialized;
                break;
        }
        var (page, _) = BuildPage("none", browserZone: "America/New_York");
        ReadBack(read, read);

        var text = await CheckedStatus(page);

        var marker = $"reported in a form this app cannot read ({typeName}): {shownText}";
        Assert.Contains("Schedule:", text, StringComparison.Ordinal);
        Assert.Contains($"{marker} \u2014 {marker}", text, StringComparison.Ordinal);
    }

    // aud-a7i. The text comes from outside this app, so it must reach the browser as text: it is shown
    // word for word, markup included, in the text frames Blazor encodes - never in a markup frame, which
    // would be written into the page as HTML.
    [Fact]
    public async Task AnUnreadableTimesText_IsShownWordForWord_AsTextTheBrowserEncodes_NeverAsMarkup()
    {
        const string reported = "<b>Friday</b> 30/10/2026 13:00";
        var (page, _) = BuildPage("none", browserZone: "America/New_York");
        ReadBack(reported, reported);

        await CheckedStatus(page);
        var (text, markup) = Frames(page);

        Assert.Contains($"reported in a form this app cannot read (System.String): {reported}", text, StringComparison.Ordinal);
        Assert.DoesNotContain("<b>Friday</b>", markup, StringComparison.Ordinal);
    }

    // aud-a7i. A long value is cut, and the cut is marked, so the tab never shows part of a value as the
    // whole of it.
    [Fact]
    public async Task AnUnreadableTimesText_IsCutAtEightyCharacters_AndTheCutIsMarked()
    {
        var reported = string.Concat(Enumerable.Repeat("0123456789", 20));
        var (page, _) = BuildPage("none", browserZone: "America/New_York");
        ReadBack(reported, null);

        var text = await CheckedStatus(page);

        Assert.Contains($"reported in a form this app cannot read (System.String): {reported[..80]}... \u2014 (not reported)",
            text, StringComparison.Ordinal);
        Assert.DoesNotContain(reported[..81], text, StringComparison.Ordinal);
    }

    // aud-a7i, the finding's second half: the line was gated on the start, so an end Exchange did report
    // vanished with it. It is shown, and the start it did not report says so.
    [Fact]
    public async Task AScheduleWithOnlyAnEnd_ShowsTheEnd_AndSaysTheStartWasNotReported()
    {
        var (page, _) = BuildPage("none", browserZone: "America/New_York");
        ReadBack(null, Utc("2026-11-06T22:00:00Z"));

        var text = await CheckedStatus(page);

        Assert.Contains("Schedule:", text, StringComparison.Ordinal);
        Assert.Contains("(not reported) \u2014 2026-11-06 17:00 (America/New_York, UTC-05:00)", text, StringComparison.Ordinal);
    }

    // aud-a7i. The other way round: the start is shown exactly as aud-a7f shows it, and the end it did not
    // report reads "(not reported)" where it used to leave the dash with nothing beside it.
    [Fact]
    public async Task AScheduleWithOnlyAStart_ShowsTheStartAsBefore_AndSaysTheEndWasNotReported()
    {
        var (page, _) = BuildPage("none", browserZone: "America/New_York");
        ReadBack(Utc("2026-10-30T13:00:00Z"), null);

        var text = await CheckedStatus(page);

        Assert.Contains("2026-10-30 09:00 (America/New_York, UTC-04:00) \u2014 (not reported)", text, StringComparison.Ordinal);
    }

    // aud-a7i. With neither reported there is no window to show, so there is still no line - two
    // "(not reported)"s would print a schedule made of nothing.
    [Fact]
    public async Task AScheduleWithNeitherTime_ShowsNoScheduleLine()
    {
        var (page, _) = BuildPage("none", browserZone: "America/New_York");
        ReadBack(null, null);

        var text = await CheckedStatus(page);

        Assert.DoesNotContain("Schedule:", text, StringComparison.Ordinal);
        Assert.DoesNotContain("(not reported)", text, StringComparison.Ordinal);
    }

    // The codex fold-in (aud-a7i). The reader kept the OUTER wrapper's first type name, so a deserialized
    // object inside a wrapper with a generic name was named as the wrapper. The inner, deserialized name
    // is shown, with the inner object's text - through the page and the real service.
    [Theory]
    [InlineData("a string", "10/30/2026 1:00:00 PM")]
    [InlineData("a property bag", "@{DateTime=Friday, October 30, 2026 1:00:00 PM}")]
    public async Task ATimeInsideTwoWrappers_IsNamedByTheInnerDeserializedType_AndShownWithItsText(string inside, string shownText)
    {
        var (page, _) = BuildPage("none", browserZone: "America/New_York");
        ReadBack(Nested(inside), Nested(inside));

        var text = await CheckedStatus(page);

        var marker = $"reported in a form this app cannot read (Deserialized.Contoso.Data.ExDateTime): {shownText}";
        Assert.Contains($"{marker} \u2014 {marker}", text, StringComparison.Ordinal);
    }

    // The same, at the reader itself: it does not depend on the stub handing the wrappers over intact.
    [Theory]
    [InlineData("a string", "10/30/2026 1:00:00 PM")]
    [InlineData("a property bag", "@{DateTime=Friday, October 30, 2026 1:00:00 PM}")]
    public void TheReader_OfATimeInsideTwoWrappers_KeepsTheInnerDeserializedTypeName_AndItsText(string inside, string shownText)
    {
        var read = ReportedTime.Read(Nested(inside));

        Assert.NotNull(read);
        Assert.Null(read.Time);
        Assert.Equal("Deserialized.Contoso.Data.ExDateTime", read.UnreadableType);
        Assert.Equal($"reported in a form this app cannot read (Deserialized.Contoso.Data.ExDateTime): {shownText}",
            OutOfOfficeRequest.ShowReported(read, TimeZoneInfo.Utc));
    }

    /// <summary>
    /// A wrapper around a deserialized-shaped wrapper whose own first type name is generic: the outer's
    /// names are read before the inner is named, so the two do not share them. Asserted, because a
    /// PowerShell SDK that made them equal would make the fold-in's tests pass whichever name is kept.
    /// </summary>
    private static PSObject Nested(string inside)
    {
        var inner = inside == "a string" ? new PSObject("10/30/2026 1:00:00 PM") : new PSObject();
        var outer = new PSObject(inner);
        _ = outer.TypeNames;
        inner.TypeNames.Insert(0, "Deserialized.Contoso.Data.ExDateTime");
        if (inside != "a string")
            inner.Properties.Add(new PSNoteProperty("DateTime", "Friday, October 30, 2026 1:00:00 PM"));

        Assert.Same(inner, outer.ImmediateBaseObject);
        Assert.NotEqual(inner.TypeNames[0], outer.TypeNames[0]);
        return outer;
    }

    // aud-a7f. The owner's notice dated the change with the server's clock and no zone. It is the
    // change's instant in UTC, and says so; handed over at another offset, it is the same instant.
    [Theory]
    [InlineData("Scheduled")]
    [InlineData("Enabled")]
    [InlineData("Disabled")]
    public void TheOwnersNotice_DatesTheChangeInUtc_AndSaysSo(string state)
    {
        var request = OutOfOfficeRequest.FromForm(Mailbox, state, InternalText, ExternalText, Start, End,
            TimeZoneInfo.FindSystemTimeZoneById(BrowserZone), Ticket);
        var changedAt = new DateTimeOffset(2026, 10, 22, 9, 52, 0, TimeSpan.FromHours(-4));

        var (_, body) = EmailService.BuildOofNotification(@"CONTOSO\operator", request, changedAt);

        var date = Regex.Match(body, "<strong>Date:</strong> (?<when>[^<]+)</p>").Groups["when"].Value;
        Assert.Equal(WebUtility.HtmlEncode($"{new DateTime(2026, 10, 22, 13, 52, 0):MMMM dd, yyyy 'at' h:mm tt} UTC"), date);
    }

    // aud-a7g, the finding: the day New York's clocks go back, 01:30 happens twice - at 05:30Z and at
    // 06:30Z - and ConvertTimeToUtc picked one without asking, so the auto-reply could be written an hour
    // off. The page refuses it, naming the time and the zone, before anything is read, written, audited
    // or sent; choosing a time outside the repeated hour is the operator's.
    [Fact]
    public async Task ATimeTheClocksRepeat_IsRefusedByThePage_BeforeAnythingIsReadWrittenAuditedOrNotified()
    {
        var (page, email) = BuildPage("none", browserZone: "America/New_York");
        SetField(page, "startTime", Parse("2026-11-01T01:30"));
        SetField(page, "endTime", Parse("2026-11-02T09:00"));

        await SetOof(page);

        var refusal = GetField<string?>(page, "setValidationError");
        Assert.NotNull(refusal);
        Assert.Contains("2026-11-01 01:30", refusal, StringComparison.Ordinal);
        Assert.Contains("America/New_York", refusal, StringComparison.Ordinal);
        Assert.Empty(_setCalls);
        Assert.Empty(_getCalls);
        Assert.Empty(AuditRows());
        Assert.DoesNotContain(email.ReceivedCalls(), call => call.GetMethodInfo().Name
            is nameof(EmailService.SendAdminNotificationAsync) or nameof(EmailService.SendOofNotificationAsync));
        Assert.False(GetField<bool>(page, "isSetting"));
    }

    // aud-a7g. Two failures shared one message. A browser that gives no zone - the call fails, or it
    // answers blank - is told to reload. A zone the browser did give that this server cannot resolve is
    // the server's problem, which a reload cannot fix: its message carries the id and is not the
    // browser's. Either way no zone is settled on, so nothing can be scheduled.
    [Theory]
    [InlineData(null)]
    [InlineData("")]
    public void AZoneThisServerCannotResolve_IsToldApartFromABrowserThatGaveNone(string? noZone)
    {
        Assert.Throws<TimeZoneNotFoundException>(() => TimeZoneInfo.FindSystemTimeZoneById(UnresolvableZone));

        var browser = ZoneRead(noZone);
        var server = ZoneRead(UnresolvableZone);

        Assert.Null(browser.Zone);
        Assert.Null(server.Zone);
        Assert.False(string.IsNullOrEmpty(browser.Error));
        Assert.Contains(UnresolvableZone, server.Error, StringComparison.Ordinal);
        Assert.NotEqual(browser.Error, server.Error);
    }

    private const string ZoneUnreadSaid = "Your browser's time zone could not be read, so a schedule cannot be set here: its times "
        + "would name no moment. Enable and Disable still work; reload the page to try again.";

    // What the page settles on for the schedule from each answer the browser can give: a zone it names (the zone, the
    // label beside the times, and the default times moved to that zone's clock); none, a blank one or a call that throws
    // (the reload sentence, the defaults left alone); and one this server cannot resolve (the sentence naming it).
    [Theory]
    [InlineData("Asia/Kolkata", null)]
    [InlineData(null, ZoneUnreadSaid)]
    [InlineData("", ZoneUnreadSaid)]
    [InlineData("   ", ZoneUnreadSaid)]
    [InlineData(UnresolvableZone, "Your browser reports its time zone as 'Mars/Olympus_Mons', but this server cannot resolve that name, "
        + "so a schedule cannot be set here, and reloading the page will not change that. An administrator must fix the server's "
        + "time-zone data: .NET resolves these names through ICU, which must be present on the server and not switched off "
        + "(invariant-globalization or NLS mode), with this zone in its data. Enable and Disable still work.")]
    public void TheScheduleZoneRead_SettlesOnTheBrowsersZone_OrSaysWhyThereIsNone(string? answer, string? said)
    {
        var page = new Page();
        SetProperty(page, "JS", new Browser(answer));
        SetProperty(page, "Logger", NullLogger<Page>.Instance);
        var startBefore = GetField<DateTime>(page, "startTime");
        var endBefore = GetField<DateTime>(page, "endTime");

        var read = (Task)typeof(Page).GetMethod("ReadScheduleZoneAsync", BindingFlags.Instance | BindingFlags.NonPublic)!
            .Invoke(page, null)!;

        Assert.True(read.IsCompletedSuccessfully, "The page's time-zone read must finish without a renderer.");
        Assert.Equal(said, GetField<string?>(page, "scheduleZoneError"));
        var zone = GetField<TimeZoneInfo?>(page, "scheduleZone");
        var label = (string)typeof(Page).GetProperty("ScheduleZoneLabel", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(page)!;
        var start = GetField<DateTime>(page, "startTime");
        var end = GetField<DateTime>(page, "endTime");
        if (said is null)
        {
            Assert.Equal(TimeZoneInfo.FindSystemTimeZoneById(answer!), zone);
            Assert.Equal($"Times are in your browser's time zone, {OutOfOfficeRequest.ZoneName(zone!)}.", label);
            var nowThere = TimeZoneInfo.ConvertTimeFromUtc(DateTime.UtcNow, zone!);
            Assert.Equal(DateTimeKind.Unspecified, start.Kind);
            Assert.InRange((nowThere - start).TotalMinutes, 0, 2);
            Assert.Equal(start.AddDays(7), end);
        }
        else
        {
            Assert.Null(zone);
            Assert.Equal("", label);
            Assert.Equal(startBefore, start);
            Assert.Equal(endBefore, end);
        }
    }

    // The page's logger throws on every line: a zone that cannot be read is still refused in the same words, and the read
    // still finishes - the warning that goes with it is best-effort.
    [Theory]
    [InlineData(null, ZoneUnreadSaid)]
    [InlineData("", ZoneUnreadSaid)]
    [InlineData(UnresolvableZone, "Your browser reports its time zone as 'Mars/Olympus_Mons', but this server cannot resolve that name, "
        + "so a schedule cannot be set here, and reloading the page will not change that. An administrator must fix the server's "
        + "time-zone data: .NET resolves these names through ICU, which must be present on the server and not switched off "
        + "(invariant-globalization or NLS mode), with this zone in its data. Enable and Disable still work.")]
    public void AZoneThatCannotBeRead_IsRefusedInTheSameWords_WhenThePagesLoggerThrows(string? answer, string said)
    {
        var page = new Page();
        SetProperty(page, "JS", new Browser(answer));
        SetProperty(page, "Logger", new ThrowingPageLogger());

        var read = (Task)typeof(Page).GetMethod("ReadScheduleZoneAsync", BindingFlags.Instance | BindingFlags.NonPublic)!
            .Invoke(page, null)!;

        Assert.True(read.IsCompletedSuccessfully, read.Exception?.ToString());
        Assert.Equal(said, GetField<string?>(page, "scheduleZoneError"));
        Assert.Null(GetField<TimeZoneInfo?>(page, "scheduleZone"));
    }

    private sealed class ThrowingPageLogger : ILogger<Page>
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            throw new InvalidOperationException("The logging provider failed.");
    }
}
