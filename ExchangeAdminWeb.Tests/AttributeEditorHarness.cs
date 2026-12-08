using System.Collections;
using System.Management.Automation;
using System.Management.Automation.Runspaces;
using System.Security.Claims;
using System.Text.Json;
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
/// Drives ADAttributeEditorService's real lookup and save paths - and the undo service on top of
/// them - with no directory, no Delinea and no SMTP.
/// </summary>
/// <remarks>
/// The service's two test seams are overridden. <c>CreateDirectoryRunspace</c> hands back a
/// session in which Import-Module, Get-ADUser and Set-ADUser are local functions over
/// <see cref="LocalAd"/>, with module autoloading off so nothing in it can reach the real
/// ActiveDirectory module; <c>GetCredentialsAsync</c> returns a dummy credential. Everything else
/// is the shipped code: the allowlist store, validation, the protected-principal decision (fed by
/// a fake check), the servicer grant over a real section-access store, the audit writer and the
/// notification call, observed on a substituted <see cref="EmailService"/>.
/// </remarks>
internal sealed class AttributeEditorHarness : IDisposable
{
    public const string OperatorSid = "S-1-5-21-1000-2000-3000-1111";
    public const string ServicerSid = "S-1-5-21-1000-2000-3000-2222";

    private readonly string _root = Path.Combine(Path.GetTempPath(), "eaw-attr-" + Guid.NewGuid().ToString("N"));
    private readonly SectionAccessRepository _sections;

    public AttributeEditorHarness()
    {
        Directory.CreateDirectory(_root);

        Config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Audit:LogRoot"] = _root,
            ["Audit:RotationPeriod"] = "daily",
            ["Delinea:SecretServerUrl"] = "https://credentials.invalid",
        }).Build();

        Env = Substitute.For<IWebHostEnvironment>();
        Env.ContentRootPath.Returns(_root);

        var catalog = new ModuleCatalog();
        ModuleConfig = new ModuleConfigService(
            catalog, Env, TestConfigStore.CreateModuleConfig(_root), NullLogger<ModuleConfigService>.Instance);

        AllowlistStore = new SwitchableStore(TestConfigStore.Create(_root));
        Allowlist = new AttributeEditorRepository(AllowlistStore);
        Allowlist.SaveAllowlist(
        [
            new AttributeRow("title", "Job Title", "String", null, false, true, null, null, 1),
            new AttributeRow("department", "Department", "String", null, false, true, null, null, 1),
            new AttributeRow("extensionAttribute5", "Cost Centre", "String", null, false, true, null, null, 2),
        ]);

        SectionStore = new SwitchableStore(TestConfigStore.Create(_root));
        _sections = new SectionAccessRepository(SectionStore);
        // Always configured, so the legacy AllowedGroups fallback is out of the picture.
        _sections.SaveAll(new Dictionary<string, string[]> { ["ADAttributeEditor"] = [OperatorSid] });
        var sectionAccess = new SectionAccessService(
            Config, NullLogger<SectionAccessService>.Instance, Env, catalog, _sections);
        Servicers = new ProtectedPrincipalServicerService(
            sectionAccess, NullLogger<ProtectedPrincipalServicerService>.Instance);

        var log = new JsonlLogService(Config, NullLogger<JsonlLogService>.Instance);
        Trace = new OperationTraceService(Config, log);
        Audit = new AuditService(log, Trace);

        Email = Substitute.For<EmailService>(Config, NullLogger<EmailService>.Instance);
        Email.SendAdminNotificationAsync(
                Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<bool>(), Arg.Any<string>(),
                Arg.Any<IReadOnlyDictionary<string, string>>(), Arg.Any<string?>(), Arg.Any<bool>())
            .Returns(call =>
            {
                lock (_notices)
                {
                    _notices.Add(new Notice(
                        call.ArgAt<string>(0), call.ArgAt<string>(1), call.ArgAt<string>(2), call.ArgAt<bool>(3),
                        call.ArgAt<string>(4),
                        new Dictionary<string, string>(call.ArgAt<IReadOnlyDictionary<string, string>>(5)),
                        call.ArgAt<string?>(6), call.ArgAt<bool>(7)));
                }

                return FailSends
                    ? Task.FromException(new InvalidOperationException("smtp unavailable"))
                    : Task.CompletedTask;
            });

        var http = Substitute.For<IHttpClientFactory>();
        http.CreateClient(Arg.Any<string>()).Returns(_ => new HttpClient(new NoNetwork()));
        var extendedLog = new ExtendedLogService(
            Config, Env, TestConfigStore.CreateAppSettings(_root), NullLogger<ExtendedLogService>.Instance);
        var delinea = new DelineaService(http, TestVault.From(Config), NullLogger<DelineaService>.Instance, extendedLog, Trace);
        _credentials = new ModuleCredentialService(ModuleConfig, delinea, NullLogger<ModuleCredentialService>.Instance);

        Protection = new FakeProtection(Env, Config, ModuleConfig, TestConfigStore.CreateProtectedPrincipal(_root), delinea);
        Service = new HarnessService(this, _credentials, Protection, Servicers, Trace, Audit, Email, ModuleConfig, Allowlist, Env, Logger);
    }

    private readonly ModuleCredentialService _credentials;

    /// <summary>
    /// "The other instance" (aud-a28i): a second service over a second store - its own connection
    /// factory - on the same database file, as the other instance on the shared database is.
    /// </summary>
    public ADAttributeEditorService CreateOtherInstance() =>
        new(_credentials, Protection, Servicers, Trace, Audit, Email, ModuleConfig,
            new AttributeEditorRepository(TestConfigStore.Create(_root)), Env, NullLogger<ADAttributeEditorService>.Instance);

    public IConfiguration Config { get; }
    public IWebHostEnvironment Env { get; }
    public ModuleConfigService ModuleConfig { get; }
    public AttributeEditorRepository Allowlist { get; }

    /// <summary>The store under <see cref="Allowlist"/>; its writes can be made to fail.</summary>
    public SwitchableStore AllowlistStore { get; }
    public SwitchableStore SectionStore { get; }
    public ProtectedPrincipalServicerService Servicers { get; }
    public OperationTraceService Trace { get; }
    public AuditService Audit { get; }
    public EmailService Email { get; }
    public FakeProtection Protection { get; }
    public CapturingLogger Logger { get; } = new();
    public HarnessService Service { get; }

    /// <summary>The stand-in directory the harness session's AD functions read and write.</summary>
    public LocalAd Ad { get; } = new();

    /// <summary>False makes the credential seam return nothing, as an unconfigured secret does.</summary>
    public bool CredentialsAvailable { get; set; } = true;

    /// <summary>True makes every notification send fail, as an unreachable mail server does.</summary>
    public bool FailSends { get; set; }

    private readonly List<Notice> _notices = [];

    /// <summary>Every administrator notice sent, in order.</summary>
    public IReadOnlyList<Notice> Notices
    {
        get { lock (_notices) return _notices.ToList(); }
    }

    public sealed record Notice(
        string PerformedBy, string Ip, string Action, bool Success, string Ticket,
        IReadOnlyDictionary<string, string> Details, string? Error, bool OutcomeUnknown = false);

    /// <summary>An authenticated operator holding <paramref name="groupSids"/> (default: the module's access group).</summary>
    public static ClaimsPrincipal Operator(params string[] groupSids)
    {
        var claims = new List<Claim> { new(ClaimTypes.Name, "EXAMPLE\\operator"), new(ClaimTypes.PrimarySid, RecheckBeforeWriteHarness.OperatorSid) };
        var groups = groupSids.Length == 0 ? new[] { OperatorSid } : groupSids;
        claims.AddRange(groups.Select(sid => new Claim(ClaimTypes.Role, sid)));
        return new ClaimsPrincipal(new ClaimsIdentity(claims, "TestAuth"));
    }

    /// <summary>
    /// What a save needs of an operator who still holds it when the save asks, immediately before its write: what
    /// every test hands over that is not about the re-check. The operator is <see cref="Operator"/>, at the highest
    /// level.
    /// </summary>
    public static WritePermission StillAuthorized => StillAuthorizedAs(null);

    /// <summary>
    /// <see cref="StillAuthorized"/> for a save made as <paramref name="actingUser"/> and held to
    /// <paramref name="maxLevel"/>: every ask reads that same operator, holding that same level.
    /// </summary>
    public static WritePermission StillAuthorizedAs(ClaimsPrincipal? actingUser, int? maxLevel = 3)
    {
        var holder = actingUser ?? Operator();
        return WriteAuthorityStandIn.Permission(
            policy => !policy.StartsWith("ADAttributeEditorLevel", StringComparison.Ordinal) || policy == $"ADAttributeEditorLevel{maxLevel}",
            operatorNow: () => holder);
    }

    /// <summary>
    /// What the event log's undo needs of an operator who may still undo when the reversal's save asks: what every
    /// undo test hands over that is not about the re-check. The operator is <see cref="Operator"/>, holding every
    /// policy asked of them.
    /// </summary>
    public static WritePermission StillAuthorizedToUndo => WriteAuthorityStandIn.Permission(_ => true, operatorNow: () => Operator());

    /// <summary>The principal a lookup of <paramref name="user"/> would have resolved.</summary>
    public static ResolvedDirectoryPrincipal PrincipalFor(LocalAd.User user) =>
        new("OnPremAD", user.DisplayName, user.Upn, user.Sam, user.Mail, user.Dn, user.Guid.ToString(), null, ObjectSid: user.Sid);

    public void ConfigureSearchBases(params string[] searchBases) =>
        ModuleConfig.SaveModuleConfig("ADAttributeEditor", new Dictionary<string, string>
        {
            ["DefaultSearchBase"] = string.Join(";", searchBases),
        });

    /// <summary>
    /// Leaves a row the allowlist cannot parse, which is the store's corrupt state: the service's
    /// load returns null and every save refuses.
    /// </summary>
    public void CorruptAllowlist()
    {
        AllowlistStore.Write((connection, transaction) =>
        {
            using var insert = connection.CreateCommand();
            insert.Transaction = transaction;
            insert.CommandText =
                "INSERT INTO editable_attribute (name, label, type, choices_json, required, allow_clear, level) "
                + "VALUES ('employeeType', 'Employee Type', 'Choice', '{not valid json', 0, 1, 1);";
            insert.ExecuteNonQuery();
        });
        Service.InvalidateAllowlistCache();
    }

    /// <summary>Authorises <see cref="ServicerSid"/> to service protected principals in this module.</summary>
    public void GrantServicer() => SetServicers(ServicerSid);

    /// <summary>
    /// Sets the module's servicer entry in the section-access store, as an administrator editing it does: the groups
    /// that may service a protected principal from now on, none when none is given.
    /// </summary>
    public void SetServicers(params string[] groups) =>
        _sections.SaveAll(new Dictionary<string, string[]>
        {
            ["ADAttributeEditor"] = [OperatorSid],
            [ProtectedPrincipalServicerService.SectionKeyFor("ADAttributeEditor")] = groups,
        });

    /// <summary>
    /// The audit record a successful forward edit of <paramref name="attribute"/> leaves, as the
    /// event log hands it to undo.
    /// </summary>
    public static Dictionary<string, object?> ForwardEdit(LocalAd.User user, string attribute, string? from, string? to) =>
        new(StringComparer.OrdinalIgnoreCase)
        {
            ["category"] = "ADAttributeEditor",
            ["action"] = "ADAttributeEditor_Update",
            ["result"] = "Success",
            ["target"] = user.Upn,
            ["operationId"] = "op-forward-1",
            ["targetObjectGuid"] = user.Guid.ToString(),
            ["changedAttributes"] = new[] { attribute },
            [$"old_{attribute}"] = from,
            [$"new_{attribute}"] = to,
            ["_undoMaxLevel"] = 3,
        };

    public ADAttributeEditorUndoService CreateUndoService(bool moduleEnabled = true, ILogger<ADAttributeEditorUndoService>? logger = null) =>
        new(Service, Protection, Servicers, Enablement(moduleEnabled), Audit, Trace, Email,
            logger ?? NullLogger<ADAttributeEditorUndoService>.Instance);

    /// <summary>
    /// The undo service with its trace operation failing to begin, with <paramref name="failure"/> as the
    /// exception's message (aud-a28o). Nothing else differs.
    /// </summary>
    public ADAttributeEditorUndoService CreateUndoServiceWhoseTraceFails(string failure) =>
        new TraceFailingUndoService(failure, Service, Protection, Servicers, Enablement(true), Audit, Trace, Email);

    /// <summary>The store the last undo service created reads module enablement from: its reads can be made to fail.</summary>
    public SwitchableStore? EnablementStore { get; private set; }

    private ModuleEnablementService Enablement(bool moduleEnabled)
    {
        EnablementStore = new SwitchableStore(TestConfigStore.Create(_root));
        var enablementRepository = new ModuleEnablementRepository(EnablementStore);
        enablementRepository.SaveAll(new Dictionary<string, bool> { ["ADAttributeEditor"] = moduleEnabled });
        return new ModuleEnablementService(
            new ModuleCatalog(), Env, ModuleConfig, enablementRepository, Config, NullLogger<ModuleEnablementService>.Instance);
    }

    /// <summary>
    /// Throws the module's kill switch, or sets it back, as another instance on the shared database does: the undo
    /// services already created read it from the same store.
    /// </summary>
    public void SwitchTheModule(bool on) =>
        TestConfigStore.CreateModuleEnablement(_root).SaveAll(new Dictionary<string, bool> { ["ADAttributeEditor"] = on });

    /// <summary>Every audit record written so far, oldest first.</summary>
    public IReadOnlyList<JsonElement> AuditEvents() => Events(trace: false);

    /// <summary>Every operation-trace event written so far, oldest first.</summary>
    public IReadOnlyList<JsonElement> TraceEvents() => Events(trace: true);

    private List<JsonElement> Events(bool trace)
    {
        var folder = Path.Combine(_root, "ExchangeAdminWeb");
        var events = new List<JsonElement>();
        if (!Directory.Exists(folder))
            return events;

        var files = Directory.GetFiles(folder, "exchangeadmin_*.jsonl")
            .Where(f => Path.GetFileNameWithoutExtension(f).EndsWith("_trace", StringComparison.OrdinalIgnoreCase) == trace)
            .OrderBy(f => f, StringComparer.Ordinal);

        foreach (var line in files.SelectMany(File.ReadAllLines).Where(l => !string.IsNullOrWhiteSpace(l)))
        {
            using var document = JsonDocument.Parse(line);
            var root = document.RootElement;
            var type = root.TryGetProperty("eventType", out var eventType) ? eventType.GetString() : null;
            if (trace ? type?.StartsWith("operation.", StringComparison.Ordinal) == true : type == "audit")
                events.Add(root.Clone());
        }

        return events;
    }

    public void Dispose()
    {
        SqliteConnection.ClearPool(new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = Path.Combine(_root, "exchangeadmin.db"),
            Mode = SqliteOpenMode.ReadWriteCreate,
        }.ToString()));

        try { Directory.Delete(_root, recursive: true); }
        catch { /* best effort: a pooled connection can still hold the file */ }
    }

    /// <summary>The service under test, with only its two seams replaced.</summary>
    internal sealed class HarnessService : ADAttributeEditorService
    {
        private readonly AttributeEditorHarness _harness;
        private int _sessions;

        public HarnessService(
            AttributeEditorHarness harness,
            ModuleCredentialService credentials,
            ProtectedPrincipalService protection,
            ProtectedPrincipalServicerService servicers,
            OperationTraceService trace,
            AuditService audit,
            EmailService email,
            ModuleConfigService moduleConfig,
            AttributeEditorRepository repository,
            IWebHostEnvironment env,
            ILogger<ADAttributeEditorService> logger)
            : base(credentials, protection, servicers, trace, audit, email, moduleConfig, repository, env, logger)
        {
            _harness = harness;
        }

        /// <summary>How many directory sessions the service has opened: zero means it never got that far.</summary>
        public int SessionsOpened => Volatile.Read(ref _sessions);

        internal override Runspace CreateDirectoryRunspace()
        {
            Interlocked.Increment(ref _sessions);
            return RunspaceFactory.CreateRunspace(_harness.Ad.CreateSessionState());
        }

        internal override Task<(string username, string password, string domain)?> GetCredentialsAsync(string purpose) =>
            Task.FromResult<(string username, string password, string domain)?>(
                _harness.CredentialsAvailable ? ("svc-attribute-editor", "not-a-secret", "EXAMPLE") : null);
    }

    /// <summary>The undo service with only its trace seam replaced: beginning the operation throws.</summary>
    private sealed class TraceFailingUndoService(
        string failure,
        ADAttributeEditorService editor,
        ProtectedPrincipalService protection,
        ProtectedPrincipalServicerService servicers,
        ModuleEnablementService enablement,
        AuditService audit,
        OperationTraceService trace,
        EmailService email)
        : ADAttributeEditorUndoService(editor, protection, servicers, enablement, audit, trace, email,
            NullLogger<ADAttributeEditorUndoService>.Instance)
    {
        internal override OperationTraceService.OperationScope BeginUndoOperation(
            string performedBy, string ip, string target, string ticket, string? originalOperationId) =>
            throw new InvalidOperationException(failure);
    }

    /// <summary>A protected-principal service whose decision the test sets.</summary>
    internal sealed class FakeProtection : ProtectedPrincipalService
    {
        public FakeProtection(
            IWebHostEnvironment env, IConfiguration config, ModuleConfigService moduleConfig,
            ProtectedPrincipalRepository repository, DelineaService delinea)
            : base(env, config, moduleConfig, repository, delinea, NullLogger<ProtectedPrincipalService>.Instance)
        {
        }

        public Func<ResolvedDirectoryPrincipal, ProtectedPrincipalResult> Decide { get; set; } =
            _ => ProtectedPrincipalResult.NotProtected();

        public override Task<ProtectedPrincipalResult> CheckAsync(ResolvedDirectoryPrincipal target) =>
            Task.FromResult(Decide(target));
    }

    /// <summary>
    /// A config store whose reads, or writes, can be made to fail, as an unreadable or busy
    /// database does.
    /// </summary>
    internal sealed class SwitchableStore(IConfigStore inner) : IConfigStore
    {
        public bool ReadsFail { get; set; }

        public bool WritesFail { get; set; }

        /// <summary>
        /// Run once, as the next write opens and before it takes the write lock: where another
        /// writer - the other instance on the shared database - can land (aud-a28i).
        /// </summary>
        public Action? BeforeWrite { get; set; }

        /// <summary>
        /// Run once, as the next read opens: where a test can hold a read the way <see cref="BeforeWrite"/> holds a write
        /// (aud-a67). Armed from inside <see cref="BeforeWrite"/> to catch the first read AFTER a save's write - the
        /// Exchange Online pool drain's re-read of the connection.
        /// </summary>
        public Action? BeforeRead { get; set; }

        public long GetChangeToken() => inner.GetChangeToken();

        public T Read<T>(Func<SqliteConnection, T> read)
        {
            if (ReadsFail)
                throw new InvalidOperationException("config store unreadable");

            RunBeforeRead();
            return inner.Read(read);
        }

        // kd-58 B2. The token-less writes are the token-taking ones with none, so every write meets the hooks below.
        public T Write<T>(Func<SqliteConnection, SqliteTransaction, T> write) => Write(write, CancellationToken.None);

        public void Write(Action<SqliteConnection, SqliteTransaction> write) => Write(write, CancellationToken.None);

        /// <summary>
        /// kd-58 B2. Run once, inside the next write's transaction - <c>BEGIN IMMEDIATE</c> taken, before its callback: where a
        /// test holds a write that has reached the store and holds its lock.
        /// </summary>
        public Action? InsideWrite { get; set; }

        /// <summary>kd-58 B2. Run once, after the next write has returned - committed: where a test holds a save past its commit.</summary>
        public Action? AfterWrite { get; set; }

        // kd-58 B2. The token forwarded to the store, so its looks (B1) are the ones the saves get; the hooks above wrapped round
        // the callback and the return.
        public T Write<T>(Func<SqliteConnection, SqliteTransaction, T> write, CancellationToken cancellationToken)
        {
            if (WritesFail)
                throw new InvalidOperationException("config store unwritable");

            RunBeforeWrite();
            var inside = InsideWrite;
            InsideWrite = null;
            var result = inner.Write((connection, transaction) =>
            {
                inside?.Invoke();
                return write(connection, transaction);
            }, cancellationToken);
            var after = AfterWrite;
            AfterWrite = null;
            after?.Invoke();
            return result;
        }

        public void Write(Action<SqliteConnection, SqliteTransaction> write, CancellationToken cancellationToken) =>
            Write<object?>((connection, transaction) =>
            {
                write(connection, transaction);
                return null;
            }, cancellationToken);

        private void RunBeforeWrite()
        {
            var hook = BeforeWrite;
            BeforeWrite = null;
            hook?.Invoke();
        }

        private void RunBeforeRead()
        {
            var hook = BeforeRead;
            BeforeRead = null;
            hook?.Invoke();
        }
    }

    /// <summary>Records warnings, so a test can say which base a lookup reported as failed.</summary>
    internal sealed class CapturingLogger : ILogger<ADAttributeEditorService>
    {
        private readonly List<string> _warnings = [];

        public IReadOnlyList<string> Warnings
        {
            get { lock (_warnings) return _warnings.ToList(); }
        }

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (logLevel != LogLevel.Warning)
                return;

            var line = formatter(state, exception);
            if (ThrowsOn is { } throwsOn && line.Contains(throwsOn, StringComparison.Ordinal))
                throw new InvalidOperationException("the logging provider failed");

            lock (_warnings)
                _warnings.Add(line);
        }

        /// <summary>When set, a warning whose text holds this throws from the logger, as a failing provider does.</summary>
        public string? ThrowsOn { get; set; }
    }

    private sealed class NoNetwork : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            throw new InvalidOperationException("this harness has no network");
    }
}

/// <summary>
/// The stand-in for Active Directory behind <see cref="AttributeEditorHarness"/>.
/// </summary>
/// <remarks>
/// The session functions are ADVANCED functions on purpose, so <c>-ErrorAction</c> is the real
/// common parameter and a failure takes the same path a compiled cmdlet's does:
/// <c>$PSCmdlet.ThrowTerminatingError</c> throws out of Invoke whatever the ErrorAction, and
/// <c>$PSCmdlet.WriteError</c> under SilentlyContinue writes no record but still sets HadErrors
/// (both checked against this SDK, 2026-10-21). A script <c>throw</c> would not do: under
/// SilentlyContinue an advanced function swallows it, and a failure the code under test never
/// sees proves nothing.
/// </remarks>
internal sealed class LocalAd
{
    private readonly List<User> _users = [];
    private readonly List<string> _calls = [];
    private readonly List<SetCall> _sets = [];
    private readonly List<ReadCall> _reads = [];

    public sealed class User
    {
        public required Guid Guid { get; init; }
        /// <summary>Settable, so a test can rename the account as the directory would.</summary>
        public required string Dn { get; set; }
        public required string Upn { get; init; }
        public string? Sam { get; init; }
        public string? Mail { get; init; }
        public string DisplayName { get; init; } = "";

        /// <summary>rev-b2. The objectSid the stand-in returns for the user: what the protection check compares a user row with.</summary>
        public string Sid { get; init; } = "S-1-5-21-700000000-700000000-700000000-" + System.Threading.Interlocked.Increment(ref _nextRid);

        private static int _nextRid = 1000;
        public Dictionary<string, string?> Attributes { get; } = new(StringComparer.OrdinalIgnoreCase);

        /// <summary>The attributes as they were before the last Set-ADUser, for <see cref="ReplicaLag"/>.</summary>
        public Dictionary<string, string?>? BeforeLastWrite { get; set; }
    }

    /// <summary>One Set-ADUser: the object, what it replaced and cleared, and the -Server it was sent to (null for none).</summary>
    public sealed record SetCall(string Identity, IReadOnlyDictionary<string, string?> Replace, IReadOnlyList<string> Clear, string? Server = null);

    /// <summary>One Get-ADUser: the identity it asked for, its -Properties and the -Server it was sent to (null for none).</summary>
    public sealed record ReadCall(string Identity, IReadOnlyList<string> Properties, string? Server = null);

    /// <summary>
    /// Per search base, how Get-ADUser fails there: <c>"terminating"</c> (the cmdlet's
    /// ThrowTerminatingError - an unreachable server, a base that does not exist),
    /// <c>"nonterminating"</c> (its WriteError, and nothing returned), <c>"partial"</c> (its
    /// WriteError, and the matches returned anyway) or <c>"recorded"</c> (an error RECORD left on
    /// the stream despite SilentlyContinue, as a nested command's error is, and nothing returned).
    /// </summary>
    public Dictionary<string, string> FailingBases { get; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// When set, a Get-ADUser by identity before any write writes this message as an error record without throwing,
    /// and still answers - with <see cref="PreWriteReadDrops"/> left out of its row: a partial answer beside an error.
    /// </summary>
    public string? PreWriteReadError { get; set; }

    /// <summary>
    /// The values a Get-ADUser by identity to a named -Server answers with before any write, in place of what the account
    /// holds: a controller the lookup (sent to no server) did not reach, holding what it holds.
    /// </summary>
    public Dictionary<string, string?> PinnedReadHolds { get; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>The attributes a Get-ADUser by identity before any write leaves out of its row.</summary>
    public HashSet<string> PreWriteReadDrops { get; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>How many times a Get-ADUser by identity before any write emits the object it found (0: none, without an error).</summary>
    public int PreWriteReadCopies { get; set; } = 1;

    /// <summary>When set, Set-ADUser applies the change and then fails with this message as a terminating error: a reply lost.</summary>
    public string? SetAppliesThenFails { get; set; }

    /// <summary>When set, Set-ADUser fails with this message as a terminating error.</summary>
    public string? SetFailure { get; set; }

    /// <summary>
    /// With <see cref="SetFailure"/>, Set-ADUser reports it through its WriteError instead - a
    /// non-terminating refusal, as a compiled cmdlet makes one - and applies nothing, so only the
    /// caller's -ErrorAction Stop turns it into a throw (aud-a26g).
    /// </summary>
    public bool SetFailureNonTerminating { get; set; }

    /// <summary>
    /// When set, Set-ADUser applies the change and then writes this message as an error with its own
    /// -ErrorAction Continue, which the caller's -ErrorAction Stop does not throw: a record in the
    /// error stream that no throw carried (aud-a26g).
    /// </summary>
    public string? SetReportsErrorWithoutThrowing { get; set; }

    /// <summary>
    /// When true, Set-ADUser takes the call and applies nothing, raising nothing: a write the
    /// directory accepted without applying it (aud-a26j).
    /// </summary>
    public bool SetChangesNothing { get; set; }

    /// <summary>
    /// When set, Set-ADUser stores each -Replace value as this returns it, as a server that
    /// normalises a value does (aud-a26j).
    /// </summary>
    public Func<string?, string?>? SetStoresAs { get; set; }

    /// <summary>
    /// When set, a Get-ADUser that runs after a Set-ADUser in the same session fails with this
    /// message as a terminating error: a read-back that cannot be made (aud-a26j).
    /// </summary>
    public string? ReadBackFailure { get; set; }

    /// <summary>
    /// When set, Get-ADUser returns each stored attribute as this types it - given the attribute's name
    /// and the stored text - as the module returns a Boolean-syntax attribute as System.Boolean (aud-a26l).
    /// </summary>
    public Func<string, string?, object?>? ReadsAs { get; set; }

    /// <summary>
    /// When true, a Get-ADUser that runs after a Set-ADUser in the same session is answered with the
    /// object as it was before the write, unless both were sent to the same -Server: a domain whose
    /// default routing can send the read to a domain controller the write has not reached yet (aud-a26l).
    /// </summary>
    public bool ReplicaLag { get; set; }

    /// <summary>
    /// Sweep-f item 27. With <see cref="ReplicaLag"/>: a -Server that is a domain name, not a domain controller's host
    /// name, may be answered by any DC of the domain, so even the write's own domain name reads stale after it - the DC
    /// affinity the pin replaces. A host name (one <see cref="RootDseHost"/> gives) is one DC.
    /// </summary>
    public bool DomainNameReachesAnyDc { get; set; }

    /// <summary>
    /// Sweep-f item 27. The dnsHostName Get-ADRootDSE answers with for the -Server it was sent (null for none); null from
    /// the function answers with no host name. Default: <c>dc01.</c> and the domain asked.
    /// </summary>
    public Func<string?, string?> RootDseHost { get; set; } = server =>
        string.IsNullOrEmpty(server) ? "dc01.default.test"
        : server.StartsWith("dc01.", StringComparison.OrdinalIgnoreCase) ? server // rev-d1: a DC asked by its host name is that DC
        : "dc01." + server;

    /// <summary>
    /// rev-d1. The host name Get-ADDomainController -Discover -Writable answers with for the -DomainName asked (null for
    /// none); null from the function discovers nothing. Default: what <see cref="RootDseHost"/> gives for that domain.
    /// </summary>
    public Func<string?, string?> WritableHost { get; set; } = domain => "dc01." + (string.IsNullOrEmpty(domain) ? "default.test" : domain);

    /// <summary>rev-d1. When set, Get-ADDomainController -Discover fails with this message as a terminating error.</summary>
    public string? DiscoverFailure { get; set; }

    /// <summary>
    /// rev-d1. Read-only domain controllers, by host name: their RootDSE carries the read-only capability, and a Set-ADUser
    /// sent to one is refused, as a real RODC refuses a write.
    /// </summary>
    public HashSet<string> ReadOnlyDcs { get; } = new(StringComparer.OrdinalIgnoreCase);

    private readonly List<string?> _discoveries = [];

    /// <summary>rev-d1. Every Get-ADDomainController -Discover's -DomainName, in order (null for none).</summary>
    public IReadOnlyList<string?> Discoveries
    {
        get { lock (_discoveries) return _discoveries.ToList(); }
    }

    public void NoteDiscovery(string? domain)
    {
        lock (_discoveries)
            _discoveries.Add(string.IsNullOrEmpty(domain) ? null : domain);
    }

    /// <summary>rev-d1. The supportedCapabilities of the RootDSE of <paramref name="host"/>: the read-only one for an RODC.</summary>
    public string[] CapabilitiesOf(string? host) =>
        host is not null && ReadOnlyDcs.Contains(host)
            ? ["1.2.840.113556.1.4.800", "1.2.840.113556.1.4.1920"]
            : ["1.2.840.113556.1.4.800"];

    /// <summary>When set, Get-ADRootDSE writes this message as an error record without throwing, and answers nothing.</summary>
    public string? RootDseReportsError { get; set; }

    /// <summary>When true, Get-ADRootDSE answers nothing, and reports nothing.</summary>
    public bool RootDseAnswersNothing { get; set; }

    /// <summary>When set, the schema read writes this message as an error record without throwing, and answers nothing.</summary>
    public string? SchemaReportsError { get; set; }

    /// <summary>Sweep-f item 27. When set, Get-ADRootDSE fails with this message as a terminating error.</summary>
    public string? RootDseFailure { get; set; }

    /// <summary>Sweep-f item 27. The schemaNamingContext Get-ADRootDSE answers with.</summary>
    public string SchemaContext { get; set; } = "CN=Schema,CN=Configuration,DC=example,DC=test";

    /// <summary>Sweep-f item 27. Each schema attribute's attributeSyntax OID, by lDAPDisplayName, for Get-ADObject.</summary>
    public Dictionary<string, string> Schema { get; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Sweep-f item 27. When set, the schema read (Get-ADObject) fails with this message as a terminating error.</summary>
    public string? SchemaFailure { get; set; }

    private readonly List<string?> _rootDseServers = [];
    private readonly List<(string SearchBase, string Filter, string? Server)> _schemaReads = [];

    /// <summary>Sweep-f item 27. Every Get-ADRootDSE's -Server, in order (null for none).</summary>
    public IReadOnlyList<string?> RootDseServers
    {
        get { lock (_rootDseServers) return _rootDseServers.ToList(); }
    }

    /// <summary>Sweep-f item 27. Every schema read: its search base, its filter and its -Server (null for none).</summary>
    public IReadOnlyList<(string SearchBase, string Filter, string? Server)> SchemaReads
    {
        get { lock (_schemaReads) return _schemaReads.ToList(); }
    }

    public void NoteRootDse(string? server)
    {
        lock (_rootDseServers)
            _rootDseServers.Add(string.IsNullOrEmpty(server) ? null : server);
    }

    public PSObject[] FindSchema(string searchBase, string filter, string? server)
    {
        lock (_schemaReads)
            _schemaReads.Add((searchBase, filter, string.IsNullOrEmpty(server) ? null : server));
        if (!string.Equals(searchBase, SchemaContext, StringComparison.OrdinalIgnoreCase))
            return [];
        return Schema
            .Where(entry => filter.Contains($"(lDAPDisplayName={entry.Key})", StringComparison.OrdinalIgnoreCase))
            .Select(entry =>
            {
                var row = new PSObject();
                row.Properties.Add(new PSNoteProperty("lDAPDisplayName", entry.Key));
                row.Properties.Add(new PSNoteProperty("attributeSyntax", entry.Value));
                return row;
            })
            .ToArray();
    }

    /// <summary>When set, Import-Module fails with this message, as on a host without the module.</summary>
    public string? ImportFailure { get; set; }

    /// <summary>
    /// When set, Import-Module loads and then writes this message as an error with its own -ErrorAction Continue,
    /// which the caller's -ErrorAction Stop does not throw: a record the import left that no throw carried (psl-7).
    /// </summary>
    public string? ImportReportsErrorWithoutThrowing { get; set; }

    public IReadOnlyList<string> Calls
    {
        get { lock (_calls) return _calls.ToList(); }
    }

    public IReadOnlyList<SetCall> Sets
    {
        get { lock (_sets) return _sets.ToList(); }
    }

    /// <summary>Every Get-ADUser call, in order: the identity it asked for and its -Properties.</summary>
    public IReadOnlyList<ReadCall> Reads
    {
        get { lock (_reads) return _reads.ToList(); }
    }

    public User Add(string upn, string dn, string displayName, params (string Name, string? Value)[] attributes)
    {
        var user = new User
        {
            Guid = Guid.NewGuid(),
            Dn = dn,
            Upn = upn,
            Sam = upn.Split('@')[0],
            Mail = upn,
            DisplayName = displayName,
        };

        foreach (var (name, value) in attributes)
            user.Attributes[name] = value;

        return Add(user);
    }

    public User Add(User user)
    {
        lock (_users)
            _users.Add(user);

        return user;
    }

    /// <summary>The usual subject: an ordinary staff account with a title and a department.</summary>
    public User AddAlex(string title = "Analyst", string ou = "OU=Staff,DC=example,DC=test") =>
        Add("alex.morgan@example.test", $"CN=Alex Morgan,{ou}", "Alex Morgan",
            ("title", title), ("department", "Finance"));

    // ---- called from the session functions ------------------------------------------------

    public void Note(string call)
    {
        lock (_calls)
            _calls.Add(call);
    }

    public void NoteRead(string identity, object? properties, string? server)
    {
        var names = new List<string>();
        switch (Unwrap(properties))
        {
            case null:
                break;
            case string one:
                names.Add(one);
                break;
            case IEnumerable many:
                foreach (var name in many)
                    names.Add(Unwrap(name)?.ToString() ?? "");
                break;
        }

        lock (_reads)
            _reads.Add(new ReadCall(identity, names, string.IsNullOrEmpty(server) ? null : server));
    }

    public string FailureFor(string searchBase) =>
        !string.IsNullOrEmpty(searchBase) && FailingBases.TryGetValue(searchBase, out var mode) ? mode : "";

    /// <summary>
    /// The users a Get-ADUser call returns: by <paramref name="identity"/> (DN or GUID) when one
    /// is given, otherwise by the lookup's LDAP filter within <paramref name="searchBase"/>. A
    /// <paramref name="stale"/> read is answered as each user was before its last write.
    /// </summary>
    public PSObject[] Find(string identity, string ldapFilter, string searchBase, bool stale = false)
    {
        List<User> matches;
        lock (_users)
        {
            matches = !string.IsNullOrEmpty(identity)
                ? _users.Where(u => string.Equals(u.Dn, identity, StringComparison.OrdinalIgnoreCase)
                                    || string.Equals(u.Guid.ToString(), identity, StringComparison.OrdinalIgnoreCase)).ToList()
                : _users.Where(u => MatchesFilter(u, ldapFilter) && WithinBase(u, searchBase)).ToList();
        }

        return matches.Select(u => ToObject(u, stale)).ToArray();
    }

    public void RecordSet(string identity, object? replace, object? clear, string? server = null)
    {
        var replaced = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        if (Unwrap(replace) is IDictionary map)
        {
            foreach (DictionaryEntry entry in map)
                replaced[entry.Key.ToString()!] = Unwrap(entry.Value)?.ToString();
        }

        var cleared = new List<string>();
        switch (Unwrap(clear))
        {
            case string one:
                cleared.Add(one);
                break;
            case IEnumerable names:
                foreach (var name in names)
                    cleared.Add(Unwrap(name)?.ToString() ?? "");
                break;
        }

        lock (_sets)
            _sets.Add(new SetCall(identity, replaced, cleared, string.IsNullOrEmpty(server) ? null : server));

        if (SetChangesNothing)
            return;

        lock (_users)
        {
            var user = _users.FirstOrDefault(u => string.Equals(u.Dn, identity, StringComparison.OrdinalIgnoreCase)
                                                  || string.Equals(u.Guid.ToString(), identity, StringComparison.OrdinalIgnoreCase));
            if (user is null)
                return;

            user.BeforeLastWrite = new Dictionary<string, string?>(user.Attributes, StringComparer.OrdinalIgnoreCase);
            foreach (var (name, value) in replaced)
                user.Attributes[name] = SetStoresAs is { } storesAs ? storesAs(value) : value;
            foreach (var name in cleared)
                user.Attributes[name] = null;
        }
    }

    // ---- the session -----------------------------------------------------------------------

    public InitialSessionState CreateSessionState()
    {
        // CreateDefault, as production builds, not CreateDefault2: with autoloading off the latter
        // has no Utility cmdlets, and a stand-in reaching for one (Write-Error) fails with
        // command-not-found - which SilentlyContinue then swallows, so the case proves nothing.
        var state = InitialSessionState.CreateDefault();
        state.Variables.Add(new SessionStateVariableEntry("AttributeDirectory", this, "local stand-in for the directory"));
        // Belt and braces: a command the code under test reaches that is not defined below fails
        // as not found instead of loading the real ActiveDirectory module.
        state.Variables.Add(new SessionStateVariableEntry("PSModuleAutoloadingPreference", "None", "no autoloading"));

        state.Commands.Add(new SessionStateFunctionEntry("Import-Module", """
            [CmdletBinding()] param([Parameter(Position = 0)] $Name)
            $global:AttributeDirectory.Note("Import-Module|$Name")
            if ($global:AttributeDirectory.ImportFailure) {
                $PSCmdlet.ThrowTerminatingError([System.Management.Automation.ErrorRecord]::new(
                    [System.IO.FileNotFoundException]::new($global:AttributeDirectory.ImportFailure),
                    'Modules_ModuleNotFound', [System.Management.Automation.ErrorCategory]::ResourceUnavailable, $Name))
            }
            if ($global:AttributeDirectory.ImportReportsErrorWithoutThrowing) {
                Write-Error -Message $global:AttributeDirectory.ImportReportsErrorWithoutThrowing -ErrorAction Continue
            }
            """));

        state.Commands.Add(new SessionStateFunctionEntry("Get-ADUser", """
            [CmdletBinding()] param($Identity, $LDAPFilter, $SearchBase, $Properties, $Credential, $Server)
            $directory = $global:AttributeDirectory
            $directory.Note("Get-ADUser|$Identity|$SearchBase")
            $directory.NoteRead([string]$Identity, $Properties, [string]$Server)
            if ($global:AttributeWriteSent -and $directory.ReadBackFailure) {
                $PSCmdlet.ThrowTerminatingError([System.Management.Automation.ErrorRecord]::new(
                    [System.InvalidOperationException]::new($directory.ReadBackFailure),
                    'ReadBackFailed', [System.Management.Automation.ErrorCategory]::ReadError, $Identity))
            }
            $failure = $directory.FailureFor([string]$SearchBase)
            if ($failure -eq 'terminating') {
                $PSCmdlet.ThrowTerminatingError([System.Management.Automation.ErrorRecord]::new(
                    [System.InvalidOperationException]::new("The server is not operational: $SearchBase"),
                    'BaseUnavailable', [System.Management.Automation.ErrorCategory]::ResourceUnavailable, $SearchBase))
            }
            if ($failure -in 'nonterminating', 'partial') {
                $PSCmdlet.WriteError([System.Management.Automation.ErrorRecord]::new(
                    [System.InvalidOperationException]::new("A referral was returned from the server: $SearchBase"),
                    'BaseIncomplete', [System.Management.Automation.ErrorCategory]::ReadError, $SearchBase))
                if ($failure -eq 'nonterminating') { return }
            }
            if ($failure -eq 'recorded') {
                Write-Error -Message "Access to the search base was denied: $SearchBase" -ErrorAction Continue
                return
            }
            # Sweep-f item 27: a domain name reaches any DC when DomainNameReachesAnyDc, so only one DC's host name is sure.
            $sameDc = $Server -and $Server -eq $global:AttributeWriteServer -and -not ($directory.DomainNameReachesAnyDc -and -not "$Server".StartsWith('dc'))
            $stale = $global:AttributeWriteSent -and $directory.ReplicaLag -and -not $sameDc
            $found = $directory.Find([string]$Identity, [string]$LDAPFilter, [string]$SearchBase, [bool]$stale)
            if ($Identity -and $found.Length -eq 0) {
                $PSCmdlet.ThrowTerminatingError([System.Management.Automation.ErrorRecord]::new(
                    [System.InvalidOperationException]::new("Cannot find an object with identity: '$Identity'"),
                    'ObjectNotFound', [System.Management.Automation.ErrorCategory]::ObjectNotFound, $Identity))
            }
            if ($Identity -and -not $global:AttributeWriteSent) {
                foreach ($row in $found) { foreach ($name in $directory.PreWriteReadDrops) { $row.PSObject.Properties.Remove($name) } }
                if ($Server) {
                    foreach ($row in $found) { foreach ($held in $directory.PinnedReadHolds.GetEnumerator()) { $row | Add-Member -NotePropertyName $held.Key -NotePropertyValue $held.Value -Force } }
                }
                if ($directory.PreWriteReadError) { Write-Error -Message $directory.PreWriteReadError -ErrorAction Continue }
                for ($copy = 0; $copy -lt $directory.PreWriteReadCopies; $copy++) { $found }
                return
            }
            $found
            """));

        // Sweep-f item 27. The RootDSE of the -Server asked: the DC that answered, by host name, and the schema's context.
        state.Commands.Add(new SessionStateFunctionEntry("Get-ADRootDSE", """
            [CmdletBinding()] param($Server, $Credential)
            $directory = $global:AttributeDirectory
            $directory.NoteRootDse([string]$Server)
            if ($directory.RootDseFailure) {
                $PSCmdlet.ThrowTerminatingError([System.Management.Automation.ErrorRecord]::new(
                    [System.InvalidOperationException]::new($directory.RootDseFailure),
                    'RootDseUnavailable', [System.Management.Automation.ErrorCategory]::ResourceUnavailable, $Server))
            }
            if ($directory.RootDseReportsError) { Write-Error -Message $directory.RootDseReportsError -ErrorAction Continue; return }
            if ($directory.RootDseAnswersNothing) { return }
            $rootHost = $directory.RootDseHost.Invoke([string]$Server)
            [pscustomobject]@{ dnsHostName = $rootHost; schemaNamingContext = $directory.SchemaContext; supportedCapabilities = $directory.CapabilitiesOf($rootHost) }
            """));

        // rev-d1. The DC locator: a writable domain controller of the -DomainName asked, by host name.
        state.Commands.Add(new SessionStateFunctionEntry("Get-ADDomainController", """
            [CmdletBinding()] param([switch]$Discover, [switch]$Writable, $Service, $DomainName)
            $directory = $global:AttributeDirectory
            $directory.NoteDiscovery([string]$DomainName)
            if ($directory.DiscoverFailure) {
                $PSCmdlet.ThrowTerminatingError([System.Management.Automation.ErrorRecord]::new(
                    [System.InvalidOperationException]::new($directory.DiscoverFailure),
                    'DiscoverFailed', [System.Management.Automation.ErrorCategory]::ObjectNotFound, $DomainName))
            }
            if (-not $Writable) { throw 'stand-in: a discovery that does not ask for a writable DC' }
            $found = $directory.WritableHost.Invoke([string]$DomainName)
            if ($found) { [pscustomobject]@{ HostName = $found } }
            """));

        // Sweep-f item 27. The schema read: each attribute Schema holds that the filter names, with its attributeSyntax.
        state.Commands.Add(new SessionStateFunctionEntry("Get-ADObject", """
            [CmdletBinding()] param($SearchBase, $LDAPFilter, $Properties, $Credential, $Server)
            $directory = $global:AttributeDirectory
            if ($directory.SchemaFailure) {
                $PSCmdlet.ThrowTerminatingError([System.Management.Automation.ErrorRecord]::new(
                    [System.InvalidOperationException]::new($directory.SchemaFailure),
                    'SchemaUnavailable', [System.Management.Automation.ErrorCategory]::ReadError, $SearchBase))
            }
            if ($directory.SchemaReportsError) { Write-Error -Message $directory.SchemaReportsError -ErrorAction Continue; return }
            $directory.FindSchema([string]$SearchBase, [string]$LDAPFilter, [string]$Server)
            """));

        state.Commands.Add(new SessionStateFunctionEntry("Set-ADUser", """
            [CmdletBinding()] param($Identity, $Credential, $Replace, $Clear, $Server)
            $directory = $global:AttributeDirectory
            $directory.Note("Set-ADUser|$Identity")
            $global:AttributeWriteSent = $true
            $global:AttributeWriteServer = [string]$Server
            if ($Server -and $directory.ReadOnlyDcs.Contains([string]$Server)) {
                $PSCmdlet.ThrowTerminatingError([System.Management.Automation.ErrorRecord]::new(
                    [System.InvalidOperationException]::new('A referral was returned from the server'),
                    'ReadOnlyDc', [System.Management.Automation.ErrorCategory]::WriteError, $Identity))
            }
            if ($directory.SetFailure) {
                $refusal = [System.Management.Automation.ErrorRecord]::new(
                    [System.InvalidOperationException]::new($directory.SetFailure),
                    'WriteRefused', [System.Management.Automation.ErrorCategory]::PermissionDenied, $Identity)
                if ($directory.SetFailureNonTerminating) { $PSCmdlet.WriteError($refusal); return }
                $PSCmdlet.ThrowTerminatingError($refusal)
            }
            $directory.RecordSet([string]$Identity, $Replace, $Clear, [string]$Server)
            if ($directory.SetAppliesThenFails) {
                $PSCmdlet.ThrowTerminatingError([System.Management.Automation.ErrorRecord]::new(
                    [System.TimeoutException]::new($directory.SetAppliesThenFails),
                    'ReplyLost', [System.Management.Automation.ErrorCategory]::OperationTimeout, $Identity))
            }
            if ($directory.SetReportsErrorWithoutThrowing) {
                Write-Error -Message $directory.SetReportsErrorWithoutThrowing -ErrorAction Continue
            }
            """));

        return state;
    }

    private static bool MatchesFilter(User user, string filter) =>
        !string.IsNullOrEmpty(filter)
        && (Names(filter, "userPrincipalName", user.Upn)
            || Names(filter, "mail", user.Mail)
            || Names(filter, "sAMAccountName", user.Sam));

    private static bool Names(string filter, string attribute, string? value) =>
        !string.IsNullOrEmpty(value) && filter.Contains($"({attribute}={value})", StringComparison.OrdinalIgnoreCase);

    private static bool WithinBase(User user, string searchBase) =>
        string.IsNullOrEmpty(searchBase)
        || user.Dn.EndsWith("," + searchBase, StringComparison.OrdinalIgnoreCase)
        || string.Equals(user.Dn, searchBase, StringComparison.OrdinalIgnoreCase);

    private PSObject ToObject(User user, bool stale)
    {
        var result = new PSObject();
        result.Properties.Add(new PSNoteProperty("ObjectGUID", user.Guid));
        result.Properties.Add(new PSNoteProperty("DistinguishedName", user.Dn));
        result.Properties.Add(new PSNoteProperty("DisplayName", user.DisplayName));
        result.Properties.Add(new PSNoteProperty("Name", user.DisplayName));
        result.Properties.Add(new PSNoteProperty("UserPrincipalName", user.Upn));
        result.Properties.Add(new PSNoteProperty("SamAccountName", user.Sam));
        result.Properties.Add(new PSNoteProperty("mail", user.Mail));
        result.Properties.Add(new PSNoteProperty("objectSid", new System.Security.Principal.SecurityIdentifier(user.Sid)));
        var attributes = stale && user.BeforeLastWrite is { } before ? before : user.Attributes;
        foreach (var (name, value) in attributes)
            result.Properties.Add(new PSNoteProperty(name, ReadsAs is { } typed ? typed(name, value) : value));
        return result;
    }

    private static object? Unwrap(object? value) => value is PSObject wrapped ? wrapped.BaseObject : value;
}
