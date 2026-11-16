using System.Reflection;
using System.Security.Claims;
using System.Text.Json;
using ExchangeAdminWeb.Models;
using ExchangeAdminWeb.Modules;
using ExchangeAdminWeb.Services;
using ExchangeAdminWeb.Services.Progress;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.AspNetCore.Components.Rendering;
using Microsoft.AspNetCore.Components.RenderTree;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Page = ExchangeAdminWeb.Components.Pages.BlockedSenders;

namespace ExchangeAdminWeb.Tests;

#pragma warning disable BL0006 // the minimal handler renderer below, the EventLogUndoRefusalTests pattern

/// <summary>
/// The unblock permission is asked again after the protected-principal gate, as the last thing awaited before the
/// write: an operator whose permission is withdrawn while the gate runs sends no unblock and is refused as an
/// operator without the permission is.
/// </summary>
/// <remarks>
/// The compiled page's ConfirmUnblock, driven by reflection with its services set. The gate is the real
/// <see cref="BlockedSenderProtectionGate"/> over a scripted protected-principal service that protects nobody and
/// says when it was asked; the unblock runs on the real service and pool over the stub cmdlets
/// (<see cref="MigrationStubExchange"/>). No Exchange, no directory.
/// </remarks>
public sealed class BlockedSendersRecheckBeforeWriteTests : IDisposable
{
    private const BindingFlags PrivateInstance = BindingFlags.Instance | BindingFlags.NonPublic;
    private const string Sender = "spam@fabrikam.test";
    private const string Ticket = "INC0001";

    private readonly MigrationStubExchange _exchange = new();
    private readonly HandlerRenderer _renderer = new();
    private readonly string _directory = Path.Combine(Path.GetTempPath(), "eaw-recheck-" + Guid.NewGuid().ToString("N"));

    private const string UnblockPolicy = "BlockedSendersUnblock";

    /// <summary>What the handler asked, in the order it asked: the policy of each permission check, and "protection".</summary>
    private readonly List<string> _asked = [];
    private bool _mayUnblock = true;

    public BlockedSendersRecheckBeforeWriteTests() => Directory.CreateDirectory(_directory);

    public void Dispose()
    {
        _renderer.Dispose();
        _exchange.Dispose();
        try { Directory.Delete(_directory, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    [Fact]
    public async Task PermissionWithdrawnWhileTheProtectionGateRan_SendsNoUnblock_AndRecordsTheRefusal()
    {
        using var progress = new ActivityProgressService();
        var page = UnblockPage(progress, duringTheProtectionCheck: () => _mayUnblock = false);

        await ConfirmUnblock(page);

        Assert.False(UnblockWasSent(), "an operator whose permission was withdrawn during the protection check unblocked the sender");
        Assert.Equal([UnblockPolicy, "protection", UnblockPolicy], _asked);

        var row = Assert.Single(_exchange.AuditEvents(), r => Text(r, "category") == "BlockedSenders");
        Assert.Equal("UnblockSender_Denied", Text(row, "action"));
        Assert.Equal("Failed", Text(row, "result"));
        Assert.Equal(Sender, Text(row, "target"));
        Assert.Equal(Ticket, Text(row, "ticket"));
        Assert.Equal("Authorization denied (BlockedSendersUnblock).", Text(row, "error"));

        var shown = (PermissionResult)typeof(Page).GetField("result", PrivateInstance)!.GetValue(page)!;
        Assert.False(shown.Success);
        Assert.Equal("Authorization denied. You do not have permission to unblock senders.", shown.Message);
        Assert.False((bool)typeof(Page).GetField("isLoading", PrivateInstance)!.GetValue(page)!);
        Assert.Empty(progress.Active);
    }

    [Fact]
    public async Task PermissionHeldThroughTheProtectionGate_IsAskedAgainAfterIt_AndTheUnblockIsSent()
    {
        using var progress = new ActivityProgressService();
        var page = UnblockPage(progress);

        await ConfirmUnblock(page);

        Assert.Equal([UnblockPolicy, "protection", UnblockPolicy], _asked);
        Assert.True(UnblockWasSent(), "an operator who kept the permission did not unblock the sender");

        var row = Assert.Single(_exchange.AuditEvents(), r => Text(r, "category") == "BlockedSenders" && Text(r, "action") != "ListBlockedSenders");
        Assert.Equal("UnblockSender", Text(row, "action"));
        Assert.Equal("Success", Text(row, "result"));
        Assert.Equal(Sender, Text(row, "target"));
    }

    [Fact]
    public async Task APermissionThatCannotBeReadBeforeTheWrite_SendsNoUnblock_AndRecordsTheRefusal()
    {
        using var progress = new ActivityProgressService();
        var page = UnblockPage(progress, secondAskThrows: true);

        await ConfirmUnblock(page);

        Assert.False(UnblockWasSent(), "an unblock was sent although the permission could not be read before the write");
        var row = Assert.Single(_exchange.AuditEvents(), r => Text(r, "category") == "BlockedSenders");
        Assert.Equal("UnblockSender_Denied", Text(row, "action"));
        Assert.Equal("Failed", Text(row, "result"));
        Assert.Equal("Preflight failed before the write: the section access store could not be read", Text(row, "error"));
        Assert.False((bool)typeof(Page).GetField("isLoading", PrivateInstance)!.GetValue(page)!);
    }

    private bool UnblockWasSent() =>
        _exchange.CallList().Any(call => call.StartsWith("Remove-BlockedSenderAddress", StringComparison.Ordinal));

    private static string? Text(JsonElement row, string name) =>
        row.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private Task ConfirmUnblock(Page page) =>
        _renderer.Dispatcher.InvokeAsync(() =>
            (Task)typeof(Page).GetMethod("ConfirmUnblock", PrivateInstance)!.Invoke(page, null)!);

    /// <summary>
    /// A render handle for StateHasChanged, which a successful unblock reaches through its list refresh. The
    /// page renders nothing here - its markup needs services the handler does not.
    /// </summary>
    private sealed class QuietPage : Page
    {
        protected override void BuildRenderTree(RenderTreeBuilder builder)
        {
        }
    }

    private sealed class HandlerRenderer() : Renderer(new ServiceCollection().BuildServiceProvider(), NullLoggerFactory.Instance)
    {
        public override Dispatcher Dispatcher { get; } = Dispatcher.CreateDefault();

        public void Attach(IComponent component) => AssignRootComponentId(component);

        protected override Task UpdateDisplayAsync(in RenderBatch batch) => Task.CompletedTask;

        protected override void HandleException(Exception exception) => throw exception;
    }

    /// <summary>Protects nobody, without a directory, and says when the gate asked it about the sender.</summary>
    private sealed class NobodyProtected(IWebHostEnvironment environment, IConfiguration config, ModuleConfigService moduleConfig,
        ExchangeAdminWeb.Services.Storage.ProtectedPrincipalRepository repository, DelineaService delinea, Action asked)
        : ProtectedPrincipalService(environment, config, moduleConfig, repository, delinea, NullLogger<ProtectedPrincipalService>.Instance)
    {
        public override bool HasCentralConfig => true;

        // A rule must exist, or the gate allows without asking the directory anything.
        public override (ProtectedPrincipalConfig? config, string[] legacyExclusions, string? error) LoadEffectiveConfig() =>
            (new ProtectedPrincipalConfig { Users = ["someone.else@fabrikam.test"] }, [], null);

        public override Task<(ResolvedDirectoryPrincipal? principal, ResolutionStatus status)> ResolveWithExchangeFallbackAsync(string identity)
        {
            asked();
            return Task.FromResult<(ResolvedDirectoryPrincipal?, ResolutionStatus)>((
                new ResolvedDirectoryPrincipal("Test", identity, identity, "spam", identity, "CN=spam,DC=fabrikam,DC=test", "guid", null),
                ResolutionStatus.Resolved));
        }

        public override Task<ProtectedPrincipalResult> CheckAsync(ResolvedDirectoryPrincipal target) =>
            Task.FromResult(ProtectedPrincipalResult.NotProtected());
    }

    private BlockedSenderProtectionGate Gate(Action asked)
    {
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Delinea:SecretServerUrl"] = "https://secrets.invalid",
            ["Audit:LogRoot"] = _directory,
        }).Build();
        var environment = _exchange.Environment;
        var moduleConfig = new ModuleConfigService(new ModuleCatalog(), environment,
            TestConfigStore.CreateModuleConfig(_directory), NullLogger<ModuleConfigService>.Instance);
        var http = Substitute.For<IHttpClientFactory>();
        http.CreateClient(Arg.Any<string>()).Returns(new HttpClient());
        var log = new JsonlLogService(config, NullLogger<JsonlLogService>.Instance);
        var delinea = new DelineaService(http, config, NullLogger<DelineaService>.Instance,
            new ExtendedLogService(config, environment, TestConfigStore.CreateAppSettings(_directory), NullLogger<ExtendedLogService>.Instance),
            new OperationTraceService(config, log));
        var sectionAccess = new SectionAccessService(config, NullLogger<SectionAccessService>.Instance, environment,
            new ModuleCatalog(), new ExchangeAdminWeb.Services.Storage.SectionAccessRepository(TestConfigStore.Create(_directory)));

        return new BlockedSenderProtectionGate(
            new NobodyProtected(environment, config, moduleConfig, TestConfigStore.CreateProtectedPrincipal(_directory), delinea, asked),
            new ProtectedPrincipalServicerService(sectionAccess, NullLogger<ProtectedPrincipalServicerService>.Instance),
            NullLogger<BlockedSenderProtectionGate>.Instance);
    }

    /// <summary>The page with its confirm row open for <see cref="Sender"/>, its services set by hand.</summary>
    /// <param name="duringTheProtectionCheck">Run while the gate asks about the sender: where a test withdraws the permission.</param>
    /// <param name="secondAskThrows">The permission cannot be read the second time it is asked.</param>
    private Page UnblockPage(ActivityProgressService progress, Action? duringTheProtectionCheck = null, bool secondAskThrows = false)
    {
        var page = new QuietPage();
        _renderer.Dispatcher.InvokeAsync(() => _renderer.Attach(page)).GetAwaiter().GetResult();
        var auth = Substitute.For<AuthenticationStateProvider>();
        auth.GetAuthenticationStateAsync().Returns(new AuthenticationState(
            new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.Name, "CONTOSO\\operator")], "Negotiate"))));
        var authorization = Substitute.For<IAuthorizationService>();
        authorization.AuthorizeAsync(Arg.Any<ClaimsPrincipal>(), Arg.Any<object?>(), Arg.Any<string>())
            .Returns(call =>
            {
                _asked.Add(call.ArgAt<string>(2));
                if (secondAskThrows && _asked.Count(a => a == UnblockPolicy) == 2)
                    throw new InvalidOperationException("the section access store could not be read");
                return Task.FromResult(_mayUnblock ? AuthorizationResult.Success() : AuthorizationResult.Failed());
            });

        Set(page, "BlockedSenderSvc", new BlockedSenderService(_exchange.Pool(), null!, NullLogger<BlockedSenderService>.Instance, _exchange.Trace));
        Set(page, "Progress", progress);
        Set(page, "ProtectionGate", Gate(() =>
        {
            _asked.Add("protection");
            duringTheProtectionCheck?.Invoke();
        }));
        Set(page, "Audit", _exchange.Audit);
        Set(page, "AuthStateProvider", auth);
        Set(page, "AuthorizationService", authorization);
        Set(page, "Tickets", new TicketGate(TestServiceNow.Dormant()));
        Set(page, "OperationTrace", _exchange.Trace);
        Set(page, "Logger", NullLogger<Page>.Instance);
        // Email stays unset: the page's admin notification is caught and logged when it cannot be sent.
        SetField(page, "currentUser", "CONTOSO\\operator");
        SetField(page, "clientIpAddress", "10.0.0.5");
        SetField(page, "confirmAddress", Sender);
        SetField(page, "ticketNumber", Ticket);
        return page;
    }

    private static void Set(Page page, string property, object? value) =>
        typeof(Page).GetProperty(property, PrivateInstance)!.SetValue(page, value);

    private static void SetField(Page page, string field, object? value) =>
        typeof(Page).GetField(field, PrivateInstance)!.SetValue(page, value);
}
#pragma warning restore BL0006
