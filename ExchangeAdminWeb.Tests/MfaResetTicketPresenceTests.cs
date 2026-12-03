using System.Net;
using System.Reflection;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using ExchangeAdminWeb.Services;
using ExchangeAdminWeb.Services.Progress;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Page = ExchangeAdminWeb.Components.Pages.MfaReset;

namespace ExchangeAdminWeb.Tests;

/// <summary>
/// kd-18. An MFA reset asked ServiceNow about its ticket, but the dormant client passes every ticket -
/// a blank one included - so on a deployment without the integration the Reset button's emptiness
/// clause was the only thing requiring one. A blank ticket is now refused in the handler, before the
/// authorization re-check, the protected-principal check and the Graph deletes, with a Failed row that
/// says nothing was attempted.
/// </summary>
/// <remarks>
/// ExecuteReset is driven by reflection with only what runs up to the next step set: ServiceNow, the
/// audit log, the progress frame and a refusing authorization service. An authorization service that is
/// never called is the proof the handler stopped at the ticket; the control lets it be called and
/// refuses there, so neither the protection check nor Graph is reached in any test.
/// </remarks>
public sealed class MfaResetTicketPresenceTests : IDisposable
{
    private const BindingFlags PrivateInstance = BindingFlags.Instance | BindingFlags.NonPublic;
    private const string Ticket = "INC0042";
    private const string Target = "jo.doe@contoso.com";

    private readonly TempDir _temp = new();
    private readonly IConfiguration _config;
    private readonly AuditService _audit;
    private readonly ActivityProgressService _progress = new();
    private readonly IAuthorizationService _authorization = Substitute.For<IAuthorizationService>();

    public MfaResetTicketPresenceTests()
    {
        _config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Audit:LogRoot"] = _temp.Path,
        }).Build();
        var log = new JsonlLogService(_config, NullLogger<JsonlLogService>.Instance);
        _audit = new AuditService(log, new OperationTraceService(_config, log));

        // The step after the ticket check refuses, so a control that gets past it stops there.
        _authorization.AuthorizeAsync(Arg.Any<ClaimsPrincipal>(), Arg.Any<object?>(), Arg.Any<string>())
            .Returns(Task.FromResult(AuthorizationResult.Failed()));
    }

    public void Dispose()
    {
        _progress.Dispose();
        _temp.Dispose();
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("\u0001")] // kd-24: a control-only ticket is no ticket either
    public async Task AResetWithNoTicket_IsRefusedAndAudited_BeforeAnythingElseRuns(string ticket)
    {
        // ServiceNow is dormant here - the deployment today - and the dormant client passes a blank
        // ticket, so only the handler's own presence check can refuse this.
        var page = PageFor(ticket, DormantServiceNow());

        await Reset(page);

        AssertRefused(page, ticket, TicketGate.RequiredMessage);
    }

    [Fact]
    public async Task AResetWithATicketServiceNowRejects_IsRefusedWithTheSameAuditedDenial()
    {
        var (serviceNow, requests) = EnabledServiceNow("""{"result":[]}""");
        var page = PageFor(Ticket, serviceNow);

        await Reset(page);

        AssertRefused(page, Ticket, $"Ticket validation failed: Ticket {Ticket} not found in ServiceNow");
        Assert.Single(requests);
    }

    // Decision 2026-11-09: a ticket pasted with a zero-width space is not refused for it - ServiceNow is asked about, and the
    // audit row carries, the ticket with the character removed.
    [Fact]
    public async Task AResetWithATicketTypedWithAZeroWidthSpace_IsCheckedAndRecordedSanitized()
    {
        var (serviceNow, requests) = EnabledServiceNow("""{"result":[]}""");
        var page = PageFor(TicketPresenceTests.WithZeroWidthSpace(Ticket), serviceNow);

        await Reset(page);

        AssertRefused(page, Ticket, $"Ticket validation failed: Ticket {Ticket} not found in ServiceNow");
        Assert.Single(requests);
    }

    [Fact]
    public async Task AResetWithATicket_GoesOnToTheAuthorizationCheck()
    {
        // The control: a ticket the dormant client passes, and the handler goes on to its
        // authorization re-check - called once, refusing.
        var page = PageFor(Ticket, DormantServiceNow());

        await Reset(page);

        Assert.Single(_authorization.ReceivedCalls());
        // Refused at the authorization check, not at the ticket.
        Assert.Equal("Authorization", Assert.Single(AuditRows()).GetProperty("refusedAt").GetString());
        var shown = Shown(page);
        Assert.False(shown.Success);
        Assert.Equal("Authorization denied.", shown.Message);
    }

    [Fact]
    public void TheTicketAuditedIsTheOneOnScreenAtTheClick_NotOneTypedDuringTheYield()
    {
        // kd-46. ExecuteReset raises isLoading and yields to the message loop before it reads anything.
        // The ticket box binds on oninput and the browser's copy of its disabled attribute is one round
        // trip stale, so a keystroke can land in that window - this test IS that keystroke, and the
        // listed user is changed with it. What the handler records must be what the operator was
        // looking at when they clicked Reset.
        //
        // Synchronous, over a pumping SynchronizationContext, because the race has to be won on purpose
        // rather than hoped for: await Task.Yield() posts its continuation to the current context, so
        // with this one the handler is REALLY suspended at the yield - asserted below - until the fields
        // have been changed and the pump is run.
        var previous = SynchronizationContext.Current;
        var pump = new Pump();
        SynchronizationContext.SetSynchronizationContext(pump);
        try
        {
            var page = PageFor(Ticket, DormantServiceNow());

            var running = Reset(page);
            Assert.False(running.IsCompleted, "ExecuteReset no longer yields before it reads its inputs.");

            SetField(page, "ticketNumber", "INC9999");
            SetField(page, "listedUpn", "someone.else@contoso.com");

            pump.RunUntil(running, TimeSpan.FromSeconds(30));
        }
        finally
        {
            SynchronizationContext.SetSynchronizationContext(previous);
        }

        // The authorization re-check refuses (this fixture's), so this is that row - and it carries the
        // two values a late keystroke could otherwise have replaced.
        var row = Assert.Single(AuditRows());
        Assert.Equal("MfaReset_Execute", row.GetProperty("action").GetString());
        Assert.Equal(Ticket, row.GetProperty("ticket").GetString());
        Assert.Equal(Target, row.GetProperty("target").GetString());
    }

    /// <summary>A context that holds posted continuations until the test runs them.</summary>
    private sealed class Pump : SynchronizationContext
    {
        private readonly System.Collections.Concurrent.BlockingCollection<(SendOrPostCallback Callback, object? State)> _posted = new();

        public override void Post(SendOrPostCallback d, object? state) => _posted.Add((d, state));

        public override void Send(SendOrPostCallback d, object? state) => d(state);

        public void RunUntil(Task task, TimeSpan timeout)
        {
            var deadline = DateTime.UtcNow + timeout;
            while (!task.IsCompleted)
            {
                var left = deadline - DateTime.UtcNow;
                Assert.True(left > TimeSpan.Zero, "the handler never finished");
                Assert.True(_posted.TryTake(out var next, left), "the handler neither finished nor posted anything");
                next.Callback(next.State);
            }

            task.GetAwaiter().GetResult();
        }
    }

    // ---- assertions ---------------------------------------------------------------------------

    private void AssertRefused(Page page, string ticket, string refusal)
    {
        var row = Assert.Single(AuditRows());
        Assert.Equal("MfaReset_Execute", row.GetProperty("action").GetString());
        Assert.Equal("MfaReset", row.GetProperty("category").GetString());
        Assert.Equal("Failed", row.GetProperty("result").GetString());
        Assert.Equal(Target, row.GetProperty("target").GetString());
        Assert.Equal(refusal, row.GetProperty("error").GetString());
        Assert.Equal("TicketValidation", row.GetProperty("refusedAt").GetString());
        Assert.False(row.GetProperty("mutationAttempted").GetBoolean());

        // A blank ticket is recorded as none: the writer leaves a null field out of the row.
        if (TicketGate.Sanitize(ticket).Length == 0) // recorded sanitized; nothing left is recorded as none
            Assert.False(row.TryGetProperty("ticket", out var recorded) && recorded.ValueKind != JsonValueKind.Null);
        else
            Assert.Equal(TicketGate.Sanitize(ticket), row.GetProperty("ticket").GetString());

        Assert.Empty(_authorization.ReceivedCalls());
        var shown = Shown(page);
        Assert.False(shown.Success);
        Assert.Equal(refusal, shown.Message);
    }

    private static MfaResetResult Shown(Page page) =>
        (MfaResetResult)typeof(Page).GetField("result", PrivateInstance)!.GetValue(page)!;

    // ---- the page -----------------------------------------------------------------------------

    /// <summary>The page with a user's methods listed and the confirmation accepted.</summary>
    private Page PageFor(string ticket, ServiceNowService serviceNow)
    {
        var page = new Page();
        var authState = Substitute.For<AuthenticationStateProvider>();
        authState.GetAuthenticationStateAsync().Returns(new AuthenticationState(
            new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.Name, "CONTOSO\\operator"), new Claim(ClaimTypes.PrimarySid, RecheckBeforeWriteHarness.OperatorSid)], "Negotiate"))));

        SetProperty(page, "Audit", _audit);
        SetProperty(page, "Tickets", new TicketGate(serviceNow));
        SetProperty(page, "AuthStateProvider", authState);
        SetProperty(page, "AuthorizationService", _authorization);
        SetProperty(page, "Revocation", new ExchangeAdminWeb.Authorization.CircuitRevocation());
        SetProperty(page, "Logger", NullLogger<Page>.Instance);
        SetProperty(page, "Progress", _progress);
        SetProperty(page, "ClientInfo", new ExchangeAdminWeb.Services.ClientInfoService { IpAddress = "10.0.0.5" });
        SetField(page, "currentUser", "CONTOSO\\operator");
        SetField(page, "clientIpAddress", "10.0.0.5");
        SetField(page, "ticketNumber", ticket);
        SetField(page, "listedUpn", Target);
        SetField(page, "methods", new List<AuthMethod>
        {
            new() { Id = "m1", MethodType = "Microsoft Authenticator", Detail = "Phone" },
        });
        return page;
    }

    private static Task Reset(Page page) =>
        (Task)typeof(Page).GetMethod("ExecuteReset", PrivateInstance)!.Invoke(page, null)!;

    private static void SetProperty(Page page, string name, object value) =>
        typeof(Page).GetProperty(name, PrivateInstance)!.SetValue(page, value);

    private static void SetField(Page page, string name, object? value) =>
        typeof(Page).GetField(name, PrivateInstance)!.SetValue(page, value);

    // ---- ServiceNow ---------------------------------------------------------------------------

    /// <summary>ServiceNow:Enabled unset: the integration is dormant and every ticket validates.</summary>
    private ServiceNowService DormantServiceNow()
    {
        var http = Substitute.For<IHttpClientFactory>();
        http.CreateClient(Arg.Any<string>()).Returns(_ => new HttpClient());
        return new ServiceNowService(_config, NullLogger<ServiceNowService>.Instance, http);
    }

    private static (ServiceNowService Service, List<string> Requests) EnabledServiceNow(string responseBody)
    {
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["ServiceNow:InstanceUrl"] = "https://snow.local",
            ["ServiceNow:Username"] = "u",
            ["ServiceNow:Password"] = "p",
            ["ServiceNow:Enabled"] = "true",
        }).Build();

        var handler = new Stub(responseBody);
        var http = Substitute.For<IHttpClientFactory>();
        http.CreateClient(Arg.Any<string>()).Returns(_ => new HttpClient(handler, disposeHandler: false));
        return (new ServiceNowService(config, NullLogger<ServiceNowService>.Instance, http), handler.Requests);
    }

    private sealed class Stub(string body) : HttpMessageHandler
    {
        public List<string> Requests { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests.Add(request.RequestUri!.ToString());
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(body, Encoding.UTF8, "application/json"),
            });
        }
    }

    // ---- the audit log ------------------------------------------------------------------------

    private List<JsonElement> AuditRows()
    {
        var folder = Path.Combine(_temp.Path, "ExchangeAdminWeb");
        if (!Directory.Exists(folder))
            return [];

        return Directory.GetFiles(folder, "exchangeadmin_*.jsonl")
            .Where(file => !Path.GetFileNameWithoutExtension(file).EndsWith("_trace", StringComparison.OrdinalIgnoreCase))
            .SelectMany(File.ReadAllLines)
            .Where(line => !string.IsNullOrWhiteSpace(line))
            .Select(line => JsonDocument.Parse(line).RootElement.Clone())
            .Where(row => row.TryGetProperty("eventType", out var type) && type.GetString() == "audit")
            .ToList();
    }
}
