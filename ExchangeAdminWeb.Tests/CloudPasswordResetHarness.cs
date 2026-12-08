using System.Net;
using ExchangeAdminWeb.Modules;
using ExchangeAdminWeb.Services;
using ExchangeAdminWeb.Services.Storage;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;

namespace ExchangeAdminWeb.Tests;

/// <summary>
/// The real <see cref="CloudPasswordResetService"/> over a real module config store in a temp directory, a
/// <see cref="StandInForest"/> for the directory, and a recording handler for Graph. Nothing here reaches a directory,
/// Graph or Secret Server: the forest stands in, every Graph request lands in <see cref="Graph"/>, and a save that needs
/// the module's Graph secret finds none configured unless a test sets one, so Secret Server is never asked.
/// </summary>
internal sealed class CloudPasswordResetHarness : IDisposable
{
    private readonly TempDir _dir = new();

    /// <param name="forest">The directory the service's lookups read.</param>
    /// <param name="moduleConfig">This module's config, written to a real store before the service is built.</param>
    /// <param name="corruptConfig">A module config that cannot be read at all.</param>
    /// <param name="standInGraph">
    /// Hand the service a Graph client over <see cref="Graph"/> through its test seam, so every Graph call - the read,
    /// the save, the reset - lands there with no secret configured. Off, a call that needs Graph finds no secret and
    /// sends nothing, which is what the save's own tests rely on.
    /// </param>
    /// <param name="throughVault">
    /// sweep-d item 29. Configure a Graph secret id and answer the Secret Server read through the service's
    /// <c>SecretFieldsForTests</c> seam, counting reads in <see cref="VaultReads"/>, so the service builds, keeps and
    /// reuses its own Graph client over <see cref="Graph"/>. Exclusive with <paramref name="standInGraph"/>.
    /// </param>
    /// <param name="clock">The clock the kept client's window is measured on, when <paramref name="throughVault"/>.</param>
    public CloudPasswordResetHarness(
        StandInForest forest, IReadOnlyDictionary<string, string>? moduleConfig = null, bool corruptConfig = false,
        bool standInGraph = false, bool throughVault = false, TimeProvider? clock = null)
    {
        if (throughVault)
        {
            var withSecret = new Dictionary<string, string>(moduleConfig ?? new Dictionary<string, string>())
            {
                ["GraphDelineaSecretId"] = "4242",
            };
            moduleConfig = withSecret;
        }

        Forest = forest;
        Tickets.ValidateAsync(Arg.Any<string>(), Arg.Any<string?>())
            .Returns(Task.FromResult(new TicketGateResult(TicketGateOutcome.Accepted, null)));

        var env = Substitute.For<IWebHostEnvironment>();
        env.ContentRootPath.Returns(_dir.Path);

        var repository = corruptConfig
            ? new ModuleConfigRepository(new UnreadableConfigStore())
            : TestConfigStore.CreateModuleConfig(_dir.Path);
        ModuleConfig = new ModuleConfigService(new ModuleCatalog(), env, repository, NullLogger<ModuleConfigService>.Instance);

        if (!corruptConfig && moduleConfig is { Count: > 0 })
            ModuleConfig.SaveModuleConfig(CloudPasswordResetService.ModuleId, new Dictionary<string, string>(moduleConfig));

        var settings = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Delinea:SecretServerUrl"] = "https://secretserver.example.invalid",
            ["Audit:LogRoot"] = _dir.Path,
        }).Build();

        var httpClientFactory = Substitute.For<IHttpClientFactory>();
        httpClientFactory.CreateClient(Arg.Any<string>()).Returns(_ => new HttpClient(Graph));

        var jsonl = new JsonlLogService(settings, NullLogger<JsonlLogService>.Instance);
        var trace = new OperationTraceService(settings, jsonl);
        var extendedLog = new ExtendedLogService(
            settings, env, TestConfigStore.CreateAppSettings(_dir.Path), NullLogger<ExtendedLogService>.Instance);
        var delinea = new DelineaService(httpClientFactory, TestVault.From(settings), NullLogger<DelineaService>.Instance, extendedLog, trace);

        Service = new CloudPasswordResetService(
            Log, ModuleConfig, delinea, httpClientFactory, forest.Service(), Tickets, new PasswordGenerator())
        {
            GraphClientForTests = standInGraph ? GraphClient : null,
            SecretFieldsForTests = throughVault ? ReadVaultAsync : null,
            Clock = clock ?? TimeProvider.System,
        };

        Environment = env;
        Settings = settings;
        Delinea = delinea;
    }

    /// <summary>The temp directory everything here writes under, removed on dispose.</summary>
    public string TempPath => _dir.Path;

    public IWebHostEnvironment Environment { get; }

    public IConfiguration Settings { get; }

    /// <summary>Constructed, never asked: nothing here configures a secret for it to read.</summary>
    public DelineaService Delinea { get; }

    public StandInForest Forest { get; }

    /// <summary>The ticket gate. Accepts by default; a test may make it refuse.</summary>
    public ITicketValidator Tickets { get; } = Substitute.For<ITicketValidator>();

    public ModuleConfigService ModuleConfig { get; }

    public GraphRecorder Graph { get; } = new();

    /// <summary>sweep-d item 29: Secret Server reads made through the service's seam.</summary>
    public int VaultReads => Volatile.Read(ref _vaultReads);

    private int _vaultReads;

    private Task<Dictionary<string, string>?> ReadVaultAsync(int secretId)
    {
        Assert.Equal(4242, secretId);
        Interlocked.Increment(ref _vaultReads);
        return Task.FromResult<Dictionary<string, string>?>(new Dictionary<string, string>
        {
            ["Tenant ID"] = "tenant",
            ["Application ID"] = "client",
            ["Client Secret"] = "secret",
        });
    }

    public CapturingLogger Log { get; } = new();

    public CloudPasswordResetService Service { get; }

    /// <summary>
    /// An authority whose every ask allows, for driving a write of the service directly: the operator holds the reset
    /// permission, the circuit is not revoked, and the account is not protected.
    /// </summary>
    public WriteAuthority Allowing()
    {
        var authState = Substitute.For<Microsoft.AspNetCore.Components.Authorization.AuthenticationStateProvider>();
        authState.GetAuthenticationStateAsync().Returns(new Microsoft.AspNetCore.Components.Authorization.AuthenticationState(
            new System.Security.Claims.ClaimsPrincipal(new System.Security.Claims.ClaimsIdentity(
                [new System.Security.Claims.Claim(System.Security.Claims.ClaimTypes.PrimarySid, RecheckBeforeWriteHarness.OperatorSid)], "Negotiate"))));
        var authorization = Substitute.For<Microsoft.AspNetCore.Authorization.IAuthorizationService>();
        authorization.AuthorizeAsync(Arg.Any<System.Security.Claims.ClaimsPrincipal>(), Arg.Any<object?>(), Arg.Any<string>())
            .Returns(Task.FromResult(Microsoft.AspNetCore.Authorization.AuthorizationResult.Success()));

        return new WritePermission(authState, authorization, new ExchangeAdminWeb.Authorization.CircuitRevocation(),
                NullLogger.Instance, "a test write")
            .Requiring(CloudPasswordResetService.ModuleId, "denied")
            .ForTarget(TargetProtection.NotProtected);
    }

    /// <summary>A Graph client over <see cref="Graph"/>, for driving the save directly.</summary>
    public GraphTokenClient GraphClient() => new("tenant", "client", "secret", new HttpClient(Graph));

    public void Dispose() => _dir.Dispose();

    /// <summary>Answers the token endpoint itself and records every other request before <see cref="Respond"/> answers it.</summary>
    internal sealed class GraphRecorder : HttpMessageHandler
    {
        public sealed record Request(HttpMethod Method, Uri Uri, string? Body);

        public List<Request> Requests { get; } = [];

        /// <summary>sweep-d item 29: token requests answered, one per Graph client that fetched one.</summary>
        public int TokenRequests => Volatile.Read(ref _tokenRequests);

        private int _tokenRequests;

        /// <summary>When set, the token endpoint answers 503: Graph sign-in fails, with the configuration and the credentials good.</summary>
        public bool TokenUnavailable { get; set; }

        /// <summary>How Graph answers the recorded request; a test may throw from here to stand for one lost in flight.</summary>
        public Func<Request, HttpResponseMessage> Respond { get; set; } = _ => new HttpResponseMessage(HttpStatusCode.NoContent);

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (request.RequestUri!.Host == "login.microsoftonline.com")
            {
                Interlocked.Increment(ref _tokenRequests);
                if (TokenUnavailable)
                    return new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("""{"access_token":"test-token","expires_in":3600}"""),
                };
            }

            var body = request.Content is null ? null : await request.Content.ReadAsStringAsync(cancellationToken);
            var recorded = new Request(request.Method, request.RequestUri, body);
            Requests.Add(recorded);
            return Respond(recorded);
        }
    }

    internal sealed class CapturingLogger : ILogger<CloudPasswordResetService>
    {
        private readonly List<(LogLevel Level, string Message)> _entries = [];

        public IReadOnlyList<(LogLevel Level, string Message)> Entries
        {
            get { lock (_entries) return _entries.ToList(); }
        }

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        /// <summary>When set, a line it matches is recorded and then throws, as a logging provider that fails does.</summary>
        public Func<string, bool>? ThrowsOn { get; set; }

        public void Log<TState>(
            LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            var message = formatter(state, exception);
            lock (_entries)
                _entries.Add((logLevel, message));
            if (ThrowsOn?.Invoke(message) == true)
                throw new InvalidOperationException("The logging provider failed.");
        }
    }

    /// <summary>A config store that cannot be read: the corrupt or unreadable module config.</summary>
    private sealed class UnreadableConfigStore : IConfigStore
    {
        public long GetChangeToken() => throw new InvalidOperationException("store unreadable");

        public T Read<T>(Func<SqliteConnection, T> read) => throw new InvalidOperationException("store unreadable");

        public T Write<T>(Func<SqliteConnection, SqliteTransaction, T> write) => throw new InvalidOperationException("store unreadable");

        public void Write(Action<SqliteConnection, SqliteTransaction> write) => throw new InvalidOperationException("store unreadable");
    }
}
