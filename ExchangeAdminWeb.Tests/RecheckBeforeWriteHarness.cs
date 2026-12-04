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
    private readonly SectionAccessRepository _sections;
    private readonly ProtectedPrincipalServicerService _servicers;
    private readonly AuthenticationStateProvider _authState = Substitute.For<AuthenticationStateProvider>();
    private readonly IAuthorizationService _authorization = Substitute.For<IAuthorizationService>();

    public RecheckBeforeWriteHarness()
    {
        Audit = new AuditService(_vault.Log, _vault.Trace);
        Email = Substitute.For<EmailService>(_vault.Config, NullLogger<EmailService>.Instance);
        Email.AdminRecipients.Returns(Administrators);
        _protection = new ScriptedProtection(_vault, () =>
        {
            Asked.Add(ProtectionCheck);
            Sequence.Add(ProtectionCheck);
            DuringTheProtectionCheck?.Invoke();
        }, () => UserIsProtected);
        SectionStore = new AttributeEditorHarness.SwitchableStore(TestConfigStore.Create(_vault.Root));
        _sections = new SectionAccessRepository(SectionStore);
        _servicers = new ProtectedPrincipalServicerService(
            new SectionAccessService(_vault.Config, NullLogger<SectionAccessService>.Instance, _vault.Environment, new ModuleCatalog(), _sections),
            NullLogger<ProtectedPrincipalServicerService>.Instance);

        // The circuit's operator as it stands at each read, and an authorization service that answers for the principal
        // it is handed: a check made on a principal captured before the circuit was revoked would still pass here.
        _authState.GetAuthenticationStateAsync().Returns(_ => Task.FromResult(new AuthenticationState(CurrentOperator)));
        _authorization.AuthorizeAsync(Arg.Any<ClaimsPrincipal>(), Arg.Any<object?>(), Arg.Any<string>())
            .Returns(call =>
            {
                var asked = call.ArgAt<ClaimsPrincipal>(0);
                var policy = call.ArgAt<string>(2);
                Asked.Add(policy);
                Sequence.Add($"ask {policy}");
                OnEachAsk?.Invoke();
                if (PermissionUnreadable is { } unreadable)
                    throw new InvalidOperationException(unreadable);
                if (PermissionStoreUnreadable)
                {
                    return Task.FromResult(AuthorizationResult.Failed(AuthorizationFailure.Failed(
                        [new ExchangeAdminWeb.Authorization.AuthorizationStoreUnreadable(
                            Substitute.For<IAuthorizationHandler>(), $"The groups allowed for {policy} could not be read.")])));
                }
                var holds = Permitted && asked.Identity?.IsAuthenticated == true;
                return Task.FromResult(holds ? AuthorizationResult.Success() : AuthorizationResult.Failed());
            });
        Graph.Seen += Sequence.Add;
    }

    /// <summary>The section-access store the servicer entries are read from: its reads can be made to fail.</summary>
    public AttributeEditorHarness.SwitchableStore SectionStore { get; }

    /// <summary>The scripted protected-principal check, for a service that makes the check itself.</summary>
    public ProtectedPrincipalService Protection => _protection;

    /// <summary>The servicer decisions over <see cref="SectionStore"/>, for a service that makes the check itself.</summary>
    public ProtectedPrincipalServicerService Servicers => _servicers;

    /// <summary>The circuit's authentication state, as <see cref="Inject"/> hands it, for a page that injects less than it sets.</summary>
    public AuthenticationStateProvider AuthState => _authState;

    /// <summary>The switchable authorization service, as <see cref="Inject"/> hands it.</summary>
    public IAuthorizationService Authorization => _authorization;

    public const string ServicerGroup = "S-1-5-21-1000-2000-3000-2222";
    public const string OtherServicerGroup = "S-1-5-21-1000-2000-3000-3333";

    /// <summary>
    /// The operator the circuit holds now: the signed-in operator, a member of both servicer groups, until
    /// <see cref="RevokeTheCircuit"/>.
    /// </summary>
    public ClaimsPrincipal CurrentOperator { get; private set; } = SignedIn(Operator, OperatorSid);

    /// <summary>The account SID of <see cref="Operator"/>.</summary>
    public const string OperatorSid = "S-1-5-21-1000-2000-3000-1001";

    /// <summary>A signed-in principal of <paramref name="account"/>, a member of both servicer groups, as a fresh object.</summary>
    public static ClaimsPrincipal SignedIn(string account, string accountSid) => new(new ClaimsIdentity(
        [new Claim(ClaimTypes.Name, account), new Claim(ClaimTypes.PrimarySid, accountSid),
            new Claim(ClaimTypes.Role, ServicerGroup), new Claim(ClaimTypes.Role, OtherServicerGroup)],
        "Negotiate"));

    /// <summary>
    /// The circuit is revoked, as the membership revalidation does it: the authentication state is replaced with an
    /// anonymous principal. The permission itself is untouched, so only a check that reads the operator afresh refuses.
    /// </summary>
    public void RevokeTheCircuit() => CurrentOperator = new ClaimsPrincipal(new ClaimsIdentity());

    /// <summary>
    /// The circuit holds a signed-in principal that carries no account SID: an ask reads it but cannot hold it to an
    /// account, so it names no account it read.
    /// </summary>
    public void SignInWithoutAnAccountSid() => CurrentOperator = new ClaimsPrincipal(new ClaimsIdentity(
        [new Claim(ClaimTypes.Name, "CONTOSO\\no-account-sid")], "Negotiate"));

    /// <summary>The circuit comes to hold another signed-in account, as a reconnect under another account does.</summary>
    public void SignInAs(string account, string accountSid) => CurrentOperator = SignedIn(account, accountSid);

    /// <summary>
    /// A signed-in principal of the account <paramref name="accountSid"/>, a member of both servicer groups, whose name
    /// throws when it is read, as a Windows identity's name lookup can.
    /// </summary>
    public static ClaimsPrincipal SignedInWithANameThatThrows(string accountSid) => new(new NameThrowingIdentity(
        [new Claim(ClaimTypes.PrimarySid, accountSid), new Claim(ClaimTypes.Role, ServicerGroup), new Claim(ClaimTypes.Role, OtherServicerGroup)]));

    /// <summary>The circuit comes to hold a signed-in account whose name throws when it is read.</summary>
    public void SignInWithANameThatThrows(string accountSid) => CurrentOperator = SignedInWithANameThatThrows(accountSid);

    private sealed class NameThrowingIdentity(IEnumerable<Claim> claims) : ClaimsIdentity(claims, "Negotiate")
    {
        public override string? Name => throw new InvalidOperationException("the account's name could not be looked up");
    }

    /// <summary>
    /// The circuit's client info, as each page is handed it: its own address is the one the page read when it opened,
    /// unless a test says otherwise.
    /// </summary>
    public ClientInfoService ClientInfo { get; } = new() { IpAddress = "10.0.0.5" };

    /// <summary>Run at each permission check, once it is recorded in <see cref="Asked"/> and before it is answered.</summary>
    public Action? OnEachAsk { get; set; }

    /// <summary>The circuit's revocation mark, as each page is handed it.</summary>
    public ExchangeAdminWeb.Authorization.CircuitRevocation Revocation { get; } = new();

    /// <summary>
    /// The revalidation has marked the circuit revoked and has not yet replaced its principal - it writes its audit
    /// line in between. The operator the circuit holds is still the one who signed in, and still passes every policy.
    /// </summary>
    public void MarkTheCircuitRevoked() =>
        Revocation.TryRevoke(ExchangeAdminWeb.Authorization.CircuitRevocationReason.MembershipChanged);

    /// <summary>Whether the protection rules protect the user the write names.</summary>
    public bool UserIsProtected { get; set; }

    /// <summary>The rule a protected user is reported to match.</summary>
    public const string ProtectionRule = "User: protected for the test";

    /// <summary>
    /// Sets <paramref name="moduleId"/>'s servicer entry in the section-access store, as an administrator editing it
    /// does: the groups that may service a protected user from now on, none when none is given.
    /// </summary>
    public void SetServicers(string moduleId, params string[] groups) =>
        _sections.SaveAll(new Dictionary<string, string[]>
        {
            [moduleId] = ["S-1-5-21-1000-2000-3000-1111"],
            [ProtectedPrincipalServicerService.SectionKeyFor(moduleId)] = groups,
        });

    /// <summary>The servicer note a write of the protected user carries when <paramref name="group"/> authorises it.</summary>
    public static string ServicedBy(string group) =>
        $"Protected principal (directory-unresolved) serviced by an authorised operator - matched rules: {ProtectionRule}; authorised by {group}";

    /// <summary>
    /// The operator stops being allowed, one of the two ways it happens: the permission is taken away, or the circuit
    /// is revoked and the operator it holds is no longer the one who signed in.
    /// </summary>
    public void Withdraw(bool byRevokingTheCircuit)
    {
        if (byRevokingTheCircuit)
            RevokeTheCircuit();
        else
            Permitted = false;
    }

    /// <summary>
    /// Everything the handler asked or sent, in order: "ask {policy}" for each permission check, each Graph request as
    /// "METHOD path", and <see cref="StandInGraph.TokenRequest"/> for each token request.
    /// </summary>
    public List<string> Sequence { get; } = [];

    /// <summary>The entry <see cref="Asked"/> holds for the protected-principal check.</summary>
    public const string ProtectionCheck = "protection";

    /// <summary>What the handler asked, in the order it asked: the policy of each permission check, and <see cref="ProtectionCheck"/>.</summary>
    public List<string> Asked { get; } = [];

    /// <summary>Whether the operator holds the permission when it is next asked.</summary>
    public bool Permitted { get; set; } = true;

    /// <summary>When set, the permission cannot be read: every ask from then on throws with this message.</summary>
    public string? PermissionUnreadable { get; set; }

    /// <summary>
    /// When set, the store that decides the permission cannot be read, and the authorization service answers as the
    /// application's handler does then: a failure whose reason is that, not a refusal of the operator.
    /// </summary>
    public bool PermissionStoreUnreadable { get; set; }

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

    /// <summary>
    /// Sets the services every one of these pages injects, and the operator the page read when it opened. A page whose
    /// write has no principal to check (<paramref name="checksPrincipals"/> false) is handed no protection services.
    /// </summary>
    public void Inject(object page, bool checksPrincipals = true)
    {
        SetProperty(page, "Audit", Audit);
        SetProperty(page, "AuthStateProvider", _authState);
        SetProperty(page, "AuthorizationService", _authorization);
        SetProperty(page, "Revocation", Revocation);
        SetProperty(page, "Email", Email);
        SetProperty(page, "Tickets", new TicketGate(TestServiceNow.Dormant()));
        if (checksPrincipals)
        {
            SetProperty(page, "ProtectedPrincipalService", _protection);
            SetProperty(page, "Servicers", _servicers);
        }

        if (page.GetType().GetProperty("ClientInfo", PrivateInstance) is not null)
            SetProperty(page, "ClientInfo", ClientInfo);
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

    /// <summary>
    /// Each administrator notification the page sent, whichever way it was sent - the plain notice, or a notice of a
    /// stated outcome (<see cref="ModuleNoticeState"/>), which is never a success: whether it reported a success, and its
    /// error text.
    /// </summary>
    public List<(bool Success, string? Error)> AdminNotices() =>
        Email.ReceivedCalls()
            .Where(call => call.GetMethodInfo().Name == nameof(EmailService.SendAdminNotificationAsync) || IsStatedNotice(call))
            .Select(call => IsStatedNotice(call)
                ? (false, (string?)call.GetArguments()[7])
                : ((bool)call.GetArguments()[3]!, (string?)call.GetArguments()[6]))
            .ToList();

    /// <summary>Each administrator notification the page sent, whichever way, rendered as it is mailed: its subject and its body.</summary>
    public List<(string Subject, string Body)> AdminMails() =>
        Email.ReceivedCalls()
            .Where(call => (call.GetMethodInfo().Name == nameof(EmailService.SendAdminNotificationAsync) && call.GetArguments().Length == 8)
                || IsStatedNotice(call))
            .Select(call =>
            {
                var a = call.GetArguments();
                return IsStatedNotice(call)
                    ? EmailService.ModuleNotificationMail((string)a[1]!, (string)a[2]!, (string)a[3]!, (ModuleNoticeState)a[4]!, (string)a[5]!,
                        (IReadOnlyDictionary<string, string>)a[6]!, (string?)a[7])
                    : EmailService.ModuleNotificationMail((string)a[0]!, (string)a[1]!, (string)a[2]!, (bool)a[3]!, (string)a[4]!,
                        (IReadOnlyDictionary<string, string>)a[5]!, (string?)a[6], (bool)a[7]!);
            })
            .ToList();

    /// <summary>The stated outcome of each administrator notification sent as one (<see cref="ModuleNoticeState"/>).</summary>
    public List<ModuleNoticeState> AdminNoticeStates() =>
        Email.ReceivedCalls().Where(IsStatedNotice).Select(call => (ModuleNoticeState)call.GetArguments()[4]!).ToList();

    /// <summary>The administrators' addresses the harness's mail service reports (<see cref="EmailService.AdminRecipients"/>).</summary>
    public static readonly IReadOnlyList<string> Administrators = ["administrators@contoso.test"];

    // A notice of a stated outcome sent to the administrators: the module-notice overload that takes a ModuleNoticeState,
    // addressed to exactly the configured administrator recipients. One sent to no one, or to anyone else, is not one.
    private bool IsStatedNotice(NSubstitute.Core.ICall call) =>
        call.GetMethodInfo().Name == nameof(EmailService.SendModuleNotificationAsync)
        && call.GetArguments() is [string recipients, _, _, _, ModuleNoticeState, ..]
        && EmailService.SplitAddresses(recipients).SequenceEqual(Email.AdminRecipients, StringComparer.OrdinalIgnoreCase);

    /// <summary>The status row of a rendered administrator notification, as <see cref="AdminMails"/> gives it.</summary>
    public static string StatusRow(string status) => $"<tr><td>Status</td><td>{status}</td></tr>";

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

    /// <summary>
    /// What every refusal's row says of itself: what refused, that nothing was attempted, and - only for one found
    /// after the write's first check had passed - that it was found at the re-check.
    /// </summary>
    public static void AssertRefusalRow(JsonElement row, string refusedAt, bool foundAtRecheck)
    {
        Assert.Equal(refusedAt, Text(row, "refusedAt"));
        Assert.True(row.TryGetProperty("mutationAttempted", out var attempted) && attempted.ValueKind == JsonValueKind.False,
            "the refusal's row does not say that nothing was attempted");
        Assert.Equal(foundAtRecheck, row.TryGetProperty("foundAtRecheck", out var found) && found.ValueKind == JsonValueKind.True);
    }

    public void Dispose()
    {
        _progress.Dispose();
        Graph.Dispose();
        _vault.Dispose();
    }

    /// <summary>Resolves every user, says when it was asked, and protects the user when <paramref name="protects"/> says so.</summary>
    private sealed class ScriptedProtection(GraphVaultHarness vault, Action asked, Func<bool> protects)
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
            Task.FromResult(protects()
                ? ProtectedPrincipalResult.Protected("protected for the test", ProtectionRule)
                : ProtectedPrincipalResult.NotProtected());
    }

    /// <summary>A Graph that answers the requests it is given and 404 to every other; it records each request as "METHOD path".</summary>
    internal sealed class StandInGraph : HttpMessageHandler
    {
        private readonly Dictionary<string, (HttpStatusCode Status, string Body)> _answers = new(StringComparer.Ordinal);

        /// <summary>What a token request is called where requests are listed in order.</summary>
        public const string TokenRequest = "TOKEN";

        public List<string> Requests { get; } = [];

        /// <summary>The body of each request, in the order sent, beside its "METHOD path" ("" for a request with none).</summary>
        public List<(string Request, string Body)> Bodies { get; } = [];

        /// <summary>How many access tokens were asked for.</summary>
        public int TokenRequests { get; private set; }

        /// <summary>Run as each request arrives, with its "METHOD path": where a test withdraws the permission mid-way.</summary>
        public Action<string>? OnRequest { get; set; }

        /// <summary>Run as each token request arrives: where a test withdraws the permission while a service gets its token.</summary>
        public Action? OnTokenRequest { get; set; }

        /// <summary>How long a token it issues lasts. A client renews one with five minutes or less left, so 60 is renewed before every request.</summary>
        public int TokenLifetimeSeconds { get; set; } = 3600;

        /// <summary>Each request and each token request as it arrives, for the harness's ordered record.</summary>
        public event Action<string>? Seen;

        /// <summary>When set for a request, that request throws this instead of being answered: sent, and no answer came back.</summary>
        public Dictionary<string, Exception> Faults { get; } = new(StringComparer.Ordinal);

        /// <summary>The requests whose answer's body breaks while it is read: the status and headers arrive, the body does not.</summary>
        public HashSet<string> BrokenBodies { get; } = new(StringComparer.Ordinal);

        /// <summary>The answer to a request, named "METHOD path" with the path as Graph's caller wrote it, unescaped.</summary>
        public (HttpStatusCode Status, string Body) this[string request]
        {
            set => _answers[request] = value;
        }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var uri = request.RequestUri!;
            if (uri.AbsoluteUri.Contains("/oauth2/v2.0/token", StringComparison.Ordinal))
            {
                TokenRequests++;
                Seen?.Invoke(TokenRequest);
                OnTokenRequest?.Invoke();
                return Task.FromResult(Answer(HttpStatusCode.OK, $$"""{"access_token":"t","expires_in":{{TokenLifetimeSeconds}}}"""));
            }

            var sent = $"{request.Method} {Uri.UnescapeDataString(uri.PathAndQuery).Replace("/v1.0", "", StringComparison.Ordinal)}";
            var body = request.Content is null ? "" : request.Content.ReadAsStringAsync(cancellationToken).GetAwaiter().GetResult();
            lock (Requests)
            {
                Requests.Add(sent);
                Bodies.Add((sent, body));
            }
            Seen?.Invoke(sent);
            OnRequest?.Invoke(sent);
            if (Faults.TryGetValue(sent, out var fault))
                return Task.FromException<HttpResponseMessage>(fault);
            var answered = _answers.TryGetValue(sent, out var answer)
                ? Answer(answer.Status, answer.Body)
                : Answer(HttpStatusCode.NotFound, "{}");
            if (BrokenBodies.Contains(sent))
                answered.Content = new BrokenContent();
            if (StalledBodies.Contains(sent))
                answered.Content = new StalledContent();
            return Task.FromResult(answered);
        }

        /// <summary>The requests whose answer's body never ends: the status and headers arrive, and nothing more ever does.</summary>
        public HashSet<string> StalledBodies { get; } = new(StringComparer.Ordinal);

        /// <summary>A body that never ends and does not honour its token.</summary>
        private sealed class StalledContent : HttpContent
        {
            protected override Task SerializeToStreamAsync(Stream stream, System.Net.TransportContext? context) =>
                new TaskCompletionSource().Task;

            protected override bool TryComputeLength(out long length)
            {
                length = 0;
                return false;
            }
        }

        private static HttpResponseMessage Answer(HttpStatusCode status, string body) =>
            new(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") };

        /// <summary>A body whose transfer breaks once it is read, as a connection dropped after the headers does.</summary>
        private sealed class BrokenContent : HttpContent
        {
            protected override Task SerializeToStreamAsync(Stream stream, System.Net.TransportContext? context) =>
                throw new IOException("The response ended prematurely.");

            protected override bool TryComputeLength(out long length)
            {
                length = 0;
                return false;
            }
        }
    }
}
