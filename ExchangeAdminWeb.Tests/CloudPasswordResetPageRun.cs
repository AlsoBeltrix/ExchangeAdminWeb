using System.Net;
using System.Security.Claims;
using System.Text.Json;
using ExchangeAdminWeb.Services;
using ExchangeAdminWeb.Services.Progress;
using ExchangeAdminWeb.Services.Storage;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using static ExchangeAdminWeb.Tests.SubmittedValueHarness;
using Page = ExchangeAdminWeb.Components.Pages.CloudPasswordReset;

namespace ExchangeAdminWeb.Tests;

/// <summary>
/// The Cloud Password Reset page driven through its compiled handlers - the preflight, then the confirm - over the real
/// service, the S1 stand-in forest, a stand-in Graph, the real audit writer and a recording mail service.
/// </summary>
/// <remarks>
/// <para>
/// The page needs a circuit only to render; its handlers need none, so they are called by reflection
/// (<see cref="SubmittedValueHarness"/>, the kd-72 shape) with no synchronization context, and every await runs on the
/// pool. What the run writes is read back from where it went: Graph's requests from the recorder, the audit rows from
/// the JSONL file the real <see cref="AuditService"/> wrote, the mail from the substitute's received calls.
/// </para>
/// <para>
/// Graph answers as Entra does for one cloud-only account: the read, the directory roles (none), and the two writes - the
/// employee-ID save, answered by <see cref="SaveAnswer"/>, and the password write, accepted. The service reaches it
/// through its <c>GraphClientForTests</c> seam, so no Secret Server is asked. Nothing here reaches a directory, Graph,
/// Secret Server or a mail server.
/// </para>
/// </remarks>
internal sealed class CloudPasswordResetPageRun : IDisposable
{
    public const string AccountUpn = "jdoe-adm@tenant.example.test";
    public const string AccountObjectId = "0f0f0f0f-1111-4222-8333-444444444444";

    /// <summary>The fill-in switched on, with the neutral test ending this suite uses.</summary>
    public static readonly IReadOnlyDictionary<string, string> FillOn = new Dictionary<string, string>
    {
        [CloudPasswordResetService.FillMissingEmployeeIdKey] = "true",
        [CloudPasswordResetService.OwnerNameEndingsKey] = "-adm",
    };

    private readonly TempDir _logs = new();
    private int _resetChecks;
    private int _revealChecks;

    /// <param name="throughVault">
    /// sweep-d item 29: reach Graph through the service's own kept client, built from a counted Secret Server read,
    /// rather than through the stand-in client seam.
    /// </param>
    public CloudPasswordResetPageRun(
        StandInForest forest, IReadOnlyDictionary<string, string>? moduleConfig = null, bool throughVault = false,
        TimeProvider? clock = null)
    {
        Backend = new CloudPasswordResetHarness(
            forest, moduleConfig ?? FillOn, standInGraph: !throughVault, throughVault: throughVault, clock: clock);
        Backend.Graph.Respond = AnswerGraph;

        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["Audit:LogRoot"] = _logs.Path })
            .Build();
        var log = new JsonlLogService(config, NullLogger<JsonlLogService>.Instance);
        Audit = new AuditService(log, new OperationTraceService(config, log));

        Email = Substitute.For<EmailService>(config, Substitute.For<ILogger<EmailService>>());
        Email.UserNotificationsEnabled.Returns(true);
        Email.SendCloudPasswordResetAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<bool>())
            .Returns(Task.FromResult(true));

        Authorization.AuthorizeAsync(Arg.Any<ClaimsPrincipal>(), Arg.Any<object?>(), "CloudPasswordReset")
            .Returns(_ =>
            {
                var check = Interlocked.Increment(ref _resetChecks);
                if (check > ResetChecksReadable)
                {
                    return Task.FromResult(AuthorizationResult.Failed(AuthorizationFailure.Failed(
                        [new ExchangeAdminWeb.Authorization.AuthorizationStoreUnreadable(
                            Substitute.For<IAuthorizationHandler>(), "The groups allowed for CloudPasswordReset could not be read.")])));
                }

                return Task.FromResult(check <= ResetChecksAllowed ? AuthorizationResult.Success() : AuthorizationResult.Failed());
            });
        Authorization.AuthorizeAsync(Arg.Any<ClaimsPrincipal>(), Arg.Any<object?>(), "CloudPasswordResetReveal")
            .Returns(_ => Task.FromResult(
                CanSeePasswords && Interlocked.Increment(ref _revealChecks) <= RevealChecksAllowed
                    ? AuthorizationResult.Success()
                    : AuthorizationResult.Failed()));

        var authState = Substitute.For<AuthenticationStateProvider>();
        authState.GetAuthenticationStateAsync().Returns(new AuthenticationState(
            new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.Name, @"CONTOSO\operator")], "Negotiate"))));

        Protection = new StandInProtection(
            Backend.Environment, Backend.Settings, Backend.ModuleConfig,
            TestConfigStore.CreateProtectedPrincipal(Backend.TempPath), Backend.Delinea);

        Page = new Page();
        Set(Page, "ResetService", Backend.Service);
        Set(Page, "Progress", Progress);
        Set(Page, "Audit", Audit);
        Set(Page, "Email", Email);
        Set(Page, "AuthStateProvider", authState);
        Set(Page, "AuthorizationService", Authorization);
        Set(Page, "Logger", NullLogger<Page>.Instance);
        Set(Page, "ProtectedPrincipalService", Protection);
        Set(Page, "Revocation", Revocation);
        SetField(Page, "currentUser", @"CONTOSO\operator");
        SetField(Page, "clientIpAddress", "10.0.0.5");
        SetField(Page, "authChecked", true);
    }

    public CloudPasswordResetHarness Backend { get; }

    public Page Page { get; }

    public AuditService Audit { get; }

    public EmailService Email { get; }

    public IAuthorizationService Authorization { get; } = Substitute.For<IAuthorizationService>();

    public StandInProtection Protection { get; }

    public StepProgress Progress { get; } = new();

    /// <summary>The employee ID the cloud account carries in Entra; null is an account with none.</summary>
    public string? AccountEmployeeId { get; set; }

    /// <summary>How Entra answers the employee-ID save. Accepted by default.</summary>
    public Func<HttpResponseMessage> SaveAnswer { get; set; } = () => new HttpResponseMessage(HttpStatusCode.NoContent);

    /// <summary>Whether the operator can see passwords on screen - the reveal permission, and the page's view of it.</summary>
    public bool CanSeePasswords { get; set; }

    /// <summary>How many of the reset permission's checks succeed before it is lost; unlimited by default.</summary>
    public int ResetChecksAllowed { get; set; } = int.MaxValue;

    /// <summary>
    /// How many of the reset permission's checks can be read before the store deciding it cannot be; unlimited by
    /// default. A check past it fails because the store could not be read.
    /// </summary>
    public int ResetChecksReadable { get; set; } = int.MaxValue;

    /// <summary>How many of the reveal permission's checks succeed, while it is held, before it is lost; unlimited by default.</summary>
    public int RevealChecksAllowed { get; set; } = int.MaxValue;

    /// <summary>How many times the reset permission was asked.</summary>
    public int ResetChecks => Volatile.Read(ref _resetChecks);

    /// <summary>The circuit's revocation the page's asks read.</summary>
    public ExchangeAdminWeb.Authorization.CircuitRevocation Revocation { get; } = new();

    /// <summary>The preflight: the operator types the account and checks it.</summary>
    public void Preflight(string upn = AccountUpn)
    {
        SetField(Page, "canReveal", CanSeePasswords);
        SetField(Page, "upnInput", upn);
        Call(Page, "LookupAsync").GetAwaiter().GetResult();
        Assert.True(string.IsNullOrEmpty(ErrorMessage), $"The preflight failed: {ErrorMessage}");
    }

    /// <summary>The confirm, with a ticket: the reset itself.</summary>
    public void Confirm(string ticket = "INC0001")
    {
        SetField(Page, "ticketInput", ticket);
        Call(Page, "ExecuteResetAsync").GetAwaiter().GetResult();
    }

    public CloudPasswordDestination? Destination => Field<CloudPasswordDestination>(Page, "destination");

    public string ErrorMessage => Field<string>(Page, "errorMessage") ?? "";

    public string ResultMessage => Field<string>(Page, "resultMessage") ?? "";

    public bool ResultSuccess => Field<bool>(Page, "resultSuccess");

    public string? RevealedPassword => Field<string>(Page, "revealedPassword");

    /// <summary>Every write the run sent to Graph, in order.</summary>
    public List<CloudPasswordResetHarness.GraphRecorder.Request> Writes =>
        Backend.Graph.Requests.Where(r => r.Method == HttpMethod.Patch).ToList();

    /// <summary>The password the run wrote to Entra, read from the write itself; null when it wrote none.</summary>
    public string? WrittenPassword
    {
        get
        {
            var write = Writes.LastOrDefault(w => w.Body?.Contains("passwordProfile", StringComparison.Ordinal) == true);
            if (write?.Body is null)
                return null;

            using var body = JsonDocument.Parse(write.Body);
            return body.RootElement.GetProperty("passwordProfile").GetProperty("password").GetString();
        }
    }

    public List<JsonElement> AuditRows() => SubmittedValueHarness.AuditRows(_logs.Path);

    /// <summary>The raw text of every audit file the run wrote, for the password-absence check.</summary>
    public string AuditText() =>
        string.Join('\n', System.IO.Directory.GetFiles(_logs.Path, "*.jsonl", SearchOption.AllDirectories).Select(File.ReadAllText));

    /// <summary>The administrator alerts sent with <paramref name="action"/> as their action: success, then details.</summary>
    public List<(bool Success, IReadOnlyDictionary<string, string> Details)> AdminAlerts(string action) =>
        Email.ReceivedCalls()
            .Where(call => call.GetMethodInfo().Name == nameof(EmailService.SendAdminNotificationAsync)
                           && call.GetArguments()[5] is IReadOnlyDictionary<string, string>
                           && Equals(call.GetArguments()[2], action))
            .Select(call => ((bool)call.GetArguments()[3]!, (IReadOnlyDictionary<string, string>)call.GetArguments()[5]!))
            .ToList();

    /// <summary>Every argument list the owner's password mail was sent with.</summary>
    public List<object?[]> OwnerMails =>
        Email.ReceivedCalls()
            .Where(call => call.GetMethodInfo().Name == nameof(EmailService.SendCloudPasswordResetAsync))
            .Select(call => call.GetArguments())
            .ToList();

#pragma warning disable BL0006 // the renderer's own frames, read back as text
    /// <summary>
    /// The page's text as Blazor's own renderer renders it now - a renderer that rejects a render tree left unbalanced,
    /// as the circuit's does - with the services its child components need. Rendered after the handlers have run.
    /// </summary>
    public string RenderedText()
    {
        _renderer ??= new PageRenderer();
        return _renderer.Dispatcher.InvokeAsync(() =>
        {
            _componentId ??= _renderer.Attach(Page);
            typeof(Microsoft.AspNetCore.Components.ComponentBase)
                .GetMethod("StateHasChanged", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
                .Invoke(Page, null);
            return string.Join(" ", _renderer.Frames(_componentId.Value).Select(frame => frame.FrameType switch
            {
                Microsoft.AspNetCore.Components.RenderTree.RenderTreeFrameType.Text => frame.TextContent,
                Microsoft.AspNetCore.Components.RenderTree.RenderTreeFrameType.Markup => frame.MarkupContent,
                _ => "",
            }));
        }).GetAwaiter().GetResult();
    }

    private PageRenderer? _renderer;
    private int? _componentId;

    public void Dispose()
    {
        _renderer?.Dispose();
        Backend.Dispose();
        _logs.Dispose();
    }

    private sealed class PageRenderer() : Microsoft.AspNetCore.Components.RenderTree.Renderer(
        new ServiceCollection()
            .AddSingleton<Microsoft.AspNetCore.Components.NavigationManager>(new TestNavigation())
            .AddSingleton<ExchangeAdminWeb.Modules.ModuleCatalog>()
            .BuildServiceProvider(),
        NullLoggerFactory.Instance)
    {
        public override Microsoft.AspNetCore.Components.Dispatcher Dispatcher { get; } =
            Microsoft.AspNetCore.Components.Dispatcher.CreateDefault();

        public int Attach(Microsoft.AspNetCore.Components.IComponent component) => AssignRootComponentId(component);

        public Microsoft.AspNetCore.Components.RenderTree.RenderTreeFrame[] Frames(int id)
        {
            var frames = GetCurrentRenderTreeFrames(id);
            return frames.Array.Take(frames.Count).ToArray();
        }

        protected override Task UpdateDisplayAsync(in Microsoft.AspNetCore.Components.RenderTree.RenderBatch batch) => Task.CompletedTask;

        protected override void HandleException(Exception exception) => throw exception;
    }
#pragma warning restore BL0006

    private sealed class TestNavigation : Microsoft.AspNetCore.Components.NavigationManager
    {
        public TestNavigation() => Initialize("https://example.test/", "https://example.test/cloud-password-reset");

        protected override void NavigateToCore(string uri, bool forceLoad) =>
            throw new InvalidOperationException("Unexpected navigation: " + uri);
    }

    private HttpResponseMessage AnswerGraph(CloudPasswordResetHarness.GraphRecorder.Request request)
    {
        var path = request.Uri.AbsolutePath;

        if (request.Method == HttpMethod.Get && path.EndsWith("/microsoft.graph.directoryRole", StringComparison.Ordinal))
            return Json("""{"value":[]}""");

        if (request.Method == HttpMethod.Get && path.StartsWith("/v1.0/users/", StringComparison.Ordinal))
        {
            return Json(JsonSerializer.Serialize(new
            {
                id = AccountObjectId,
                displayName = "Jo Doe (admin)",
                userPrincipalName = AccountUpn,
                accountEnabled = true,
                onPremisesSyncEnabled = (bool?)null,
                userType = "Member",
                employeeId = AccountEmployeeId,
            }));
        }

        if (request.Method == HttpMethod.Patch && request.Body?.Contains("\"employeeId\"", StringComparison.Ordinal) == true)
            return SaveAnswer();

        if (request.Method == HttpMethod.Patch)
            return new HttpResponseMessage(HttpStatusCode.NoContent);

        return new HttpResponseMessage(HttpStatusCode.NotFound);
    }

    private static HttpResponseMessage Json(string body) => new(HttpStatusCode.OK) { Content = new StringContent(body) };

    /// <summary>The protection gate, answering as for an account no rule protects, and recording whom it was asked about.</summary>
    internal sealed class StandInProtection(
        IWebHostEnvironment env, IConfiguration config, ModuleConfigService moduleConfig,
        ProtectedPrincipalRepository repository, DelineaService delinea)
        : ProtectedPrincipalService(env, config, moduleConfig, repository, delinea, NullLogger<ProtectedPrincipalService>.Instance)
    {
        /// <summary>Each user the gate resolved: its object id and UPN.</summary>
        public List<(string? ObjectId, string Upn)> Asked { get; } = [];

        public override Task<(ResolvedDirectoryPrincipal? principal, ResolutionStatus status, bool unresolved)> ResolveCloudUserAsync(
            string? entraObjectId, string userPrincipalName)
        {
            lock (Asked)
                Asked.Add((entraObjectId, userPrincipalName));
            return Task.FromResult<(ResolvedDirectoryPrincipal?, ResolutionStatus, bool)>((new ResolvedDirectoryPrincipal(
                "Test-Unresolved", userPrincipalName, userPrincipalName, null, userPrincipalName, null, null, entraObjectId),
                ResolutionStatus.Resolved, true));
        }

        public override Task<ProtectedPrincipalResult> CheckAsync(ResolvedDirectoryPrincipal target) =>
            Task.FromResult(ProtectedPrincipalResult.NotProtected());
    }

    /// <summary>An activity recorder that keeps each step's label, so a test can read what the bar said.</summary>
    internal sealed class StepProgress : IActivityProgress
    {
        private readonly List<Handle> _handles = [];

        public IReadOnlyList<Handle> Handles
        {
            get { lock (_handles) return _handles.ToList(); }
        }

        public IReadOnlyList<ProgressActivity> Active => [];

        public bool HasActive => false;

        public event Action? Changed
        {
            add { }
            remove { }
        }

        public IActivityHandle Begin(string moduleId, string label, ActivitySize size)
        {
            var handle = new Handle(label, size);
            lock (_handles) _handles.Add(handle);
            return handle;
        }

        public void Cancel(string id)
        {
        }

        public void CancelAll()
        {
        }

        internal sealed class Handle(string label, ActivitySize size) : IActivityHandle
        {
            private readonly List<string> _steps = [];

            public string Label { get; } = label;

            public ActivitySize Size { get; } = size;

            public IReadOnlyList<string> Steps
            {
                get { lock (_steps) return _steps.ToList(); }
            }

            public (bool Success, string? Message)? Outcome { get; private set; }

            public string Id { get; } = Guid.NewGuid().ToString("N");

            public CancellationToken CancellationToken => CancellationToken.None;

            public void Report(int done, string? detail = null)
            {
            }

            public void Step(string detail)
            {
                lock (_steps) _steps.Add(detail);
            }

            public void Complete(bool success, string? message = null) => Outcome ??= (success, message);


            public void Dispose() => Complete(false, "This did not finish.");
        }
    }
}
