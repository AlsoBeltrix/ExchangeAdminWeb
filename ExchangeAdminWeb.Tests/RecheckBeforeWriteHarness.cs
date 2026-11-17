using System.Net;
using System.Reflection;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using ExchangeAdminWeb.Modules;
using ExchangeAdminWeb.Services;
using ExchangeAdminWeb.Services.Progress;
using ExchangeAdminWeb.Services.Storage;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;

namespace ExchangeAdminWeb.Tests;

/// <summary>
/// What a page that writes an Entra user (MFA Reset, Risky Users, Intune Devices) needs to be driven to its write with
/// the operator's permission withdrawn at a chosen moment: an authorization service that answers from a switch and
/// records each policy it is asked, a protected-principal check that protects nobody and says when it ran, a stand-in
/// Graph that records what it is sent, and the audit log read back. No directory, no vault, no Graph.
/// </summary>
internal sealed class RecheckBeforeWriteHarness : IDisposable
{
    public const string Operator = "CONTOSO\\operator";
    public const string Ticket = "INC0042";

    private const BindingFlags PrivateInstance = BindingFlags.Instance | BindingFlags.NonPublic;

    private readonly GraphVaultHarness _vault = new();
    private readonly ActivityProgressService _progress = new();
    private readonly ScriptedProtection _protection;
    private readonly ProtectedPrincipalServicerService _servicers;
    private readonly AuthenticationStateProvider _authState = Substitute.For<AuthenticationStateProvider>();
    private readonly IAuthorizationService _authorization = Substitute.For<IAuthorizationService>();

    public RecheckBeforeWriteHarness()
    {
        Audit = new AuditService(_vault.Log, _vault.Trace);
        Email = Substitute.For<EmailService>(_vault.Config, NullLogger<EmailService>.Instance);
        _protection = new ScriptedProtection(_vault, () =>
        {
            Asked.Add(ProtectionCheck);
            DuringTheProtectionCheck?.Invoke();
        });
        _servicers = new ProtectedPrincipalServicerService(
            new SectionAccessService(_vault.Config, NullLogger<SectionAccessService>.Instance, _vault.Environment, new ModuleCatalog(),
                new SectionAccessRepository(TestConfigStore.Create(_vault.Root))),
            NullLogger<ProtectedPrincipalServicerService>.Instance);

        _authState.GetAuthenticationStateAsync().Returns(new AuthenticationState(
            new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.Name, Operator)], "Negotiate"))));
        _authorization.AuthorizeAsync(Arg.Any<ClaimsPrincipal>(), Arg.Any<object?>(), Arg.Any<string>())
            .Returns(call =>
            {
                Asked.Add(call.ArgAt<string>(2));
                if (PermissionUnreadable is { } unreadable)
                    throw new InvalidOperationException(unreadable);
                return Task.FromResult(Permitted ? AuthorizationResult.Success() : AuthorizationResult.Failed());
            });
    }

    /// <summary>The entry <see cref="Asked"/> holds for the protected-principal check.</summary>
    public const string ProtectionCheck = "protection";

    /// <summary>What the handler asked, in the order it asked: the policy of each permission check, and <see cref="ProtectionCheck"/>.</summary>
    public List<string> Asked { get; } = [];

    /// <summary>Whether the operator holds the permission when it is next asked.</summary>
    public bool Permitted { get; set; } = true;

    /// <summary>When set, the permission cannot be read: every ask from then on throws with this message.</summary>
    public string? PermissionUnreadable { get; set; }

    /// <summary>Run while the protected-principal check resolves the user: where a test withdraws the permission.</summary>
    public Action? DuringTheProtectionCheck { get; set; }

    public AuditService Audit { get; }

    public EmailService Email { get; }

    public StandInGraph Graph { get; } = new();

    /// <summary>A Graph client over <see cref="Graph"/>.</summary>
    public GraphTokenClient GraphClient() => new("tenant", "client", "secret", new HttpClient(Graph, disposeHandler: false));

    /// <summary>The real client factory with <paramref name="moduleId"/>'s Graph secret in a stand-in vault, its clients over <see cref="Graph"/>.</summary>
    public GraphClientFactory GraphClientsFor(string moduleId)
    {
        _vault.SetGraphSecretId(moduleId, "42");
        _vault.Network.Secrets[42] = GraphVaultHarness.GraphApp("tenant", "app");
        var http = Substitute.For<IHttpClientFactory>();
        http.CreateClient(Arg.Any<string>()).Returns(_ => new HttpClient(Graph, disposeHandler: false));
        return new GraphClientFactory(_vault.ModuleConfig, _vault.Delinea, http);
    }

    /// <summary>Sets the services every one of these pages injects, and the operator the page read when it opened.</summary>
    public void Inject(object page)
    {
        SetProperty(page, "Audit", Audit);
        SetProperty(page, "AuthStateProvider", _authState);
        SetProperty(page, "AuthorizationService", _authorization);
        SetProperty(page, "Email", Email);
        SetProperty(page, "Tickets", new TicketGate(TestServiceNow.Dormant()));
        SetProperty(page, "ProtectedPrincipalService", _protection);
        SetProperty(page, "Servicers", _servicers);
        SetProperty(page, "Progress", _progress);
        SetProperty(page, "Logger", typeof(NullLogger<>).MakeGenericType(page.GetType()).GetField("Instance")!.GetValue(null)!);
        SetField(page, "currentUser", Operator);
        SetField(page, "clientIpAddress", "10.0.0.5");
    }

    public static void SetProperty(object page, string name, object value) =>
        (page.GetType().GetProperty(name, PrivateInstance) ?? throw new InvalidOperationException($"{name} not found - this test is stale"))
            .SetValue(page, value);

    public static void SetField(object page, string name, object? value) =>
        (page.GetType().GetField(name, PrivateInstance) ?? throw new InvalidOperationException($"{name} not found - this test is stale"))
            .SetValue(page, value);

    public static Task Call(object page, string handler, params object?[] arguments) =>
        (Task)(page.GetType().GetMethod(handler, PrivateInstance) ?? throw new InvalidOperationException($"{handler} not found - this test is stale"))
            .Invoke(page, arguments.Length == 0 ? null : arguments)!;

    /// <summary>How many administrator notifications the page sent.</summary>
    public int AdminNotifications() => AdminNotices().Count;

    /// <summary>Each administrator notification the page sent: whether it reported a success, and its error text.</summary>
    public List<(bool Success, string? Error)> AdminNotices() =>
        Email.ReceivedCalls()
            .Where(call => call.GetMethodInfo().Name == nameof(EmailService.SendAdminNotificationAsync))
            .Select(call => ((bool)call.GetArguments()[3]!, (string?)call.GetArguments()[6]))
            .ToList();

    public List<JsonElement> AuditRows()
    {
        var folder = Path.Combine(_vault.Root, "ExchangeAdminWeb");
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

    public static string? Text(JsonElement row, string name) =>
        row.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    public void Dispose()
    {
        _progress.Dispose();
        Graph.Dispose();
        _vault.Dispose();
    }

    /// <summary>Resolves every user and protects nobody, and says when it was asked.</summary>
    private sealed class ScriptedProtection(GraphVaultHarness vault, Action asked)
        : ProtectedPrincipalService(vault.Environment, vault.Config, vault.ModuleConfig, TestConfigStore.CreateProtectedPrincipal(vault.Root),
            vault.Delinea, NullLogger<ProtectedPrincipalService>.Instance)
    {
        public override Task<(ResolvedDirectoryPrincipal? principal, ResolutionStatus status, bool unresolved)> ResolveCloudUserAsync(
            string? entraObjectId, string userPrincipalName)
        {
            asked();
            return Task.FromResult<(ResolvedDirectoryPrincipal?, ResolutionStatus, bool)>((new ResolvedDirectoryPrincipal(
                "Test-Unresolved", userPrincipalName, userPrincipalName, null, userPrincipalName, null, null, entraObjectId),
                ResolutionStatus.Resolved, true));
        }

        public override Task<ProtectedPrincipalResult> CheckAsync(ResolvedDirectoryPrincipal target) =>
            Task.FromResult(ProtectedPrincipalResult.NotProtected());
    }

    /// <summary>A Graph that answers the requests it is given and 404 to every other; it records each request as "METHOD path".</summary>
    internal sealed class StandInGraph : HttpMessageHandler
    {
        private readonly Dictionary<string, (HttpStatusCode Status, string Body)> _answers = new(StringComparer.Ordinal);

        public List<string> Requests { get; } = [];

        /// <summary>Run as each request arrives, with its "METHOD path": where a test withdraws the permission mid-way.</summary>
        public Action<string>? OnRequest { get; set; }

        /// <summary>The answer to a request, named "METHOD path" with the path as Graph's caller wrote it, unescaped.</summary>
        public (HttpStatusCode Status, string Body) this[string request]
        {
            set => _answers[request] = value;
        }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var uri = request.RequestUri!;
            if (uri.AbsoluteUri.Contains("/oauth2/v2.0/token", StringComparison.Ordinal))
                return Task.FromResult(Answer(HttpStatusCode.OK, """{"access_token":"t","expires_in":3600}"""));

            var sent = $"{request.Method} {Uri.UnescapeDataString(uri.PathAndQuery).Replace("/v1.0", "", StringComparison.Ordinal)}";
            lock (Requests)
                Requests.Add(sent);
            OnRequest?.Invoke(sent);
            return Task.FromResult(_answers.TryGetValue(sent, out var answer)
                ? Answer(answer.Status, answer.Body)
                : Answer(HttpStatusCode.NotFound, "{}"));
        }

        private static HttpResponseMessage Answer(HttpStatusCode status, string body) =>
            new(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
    }
}
