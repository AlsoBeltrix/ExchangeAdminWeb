using ExchangeAdminWeb.Modules;
using ExchangeAdminWeb.Services.Storage;

namespace ExchangeAdminWeb.Services;

/// <summary>
/// Records anonymous usage events (docs/UsageTelemetry-Plan.md, AC3/AC10). Registered as a
/// singleton beside <see cref="AuditService"/>.
/// </summary>
/// <remarks>
/// Two properties define this class and every change to it must preserve them:
///
/// 1. It is ANONYMOUS. Nothing it writes identifies a person: no actor, no IP, no target, no
///    ticket, and the detail column is only ever an enum-like short string the app itself
///    chose (a route, a theme id, an audit action name), never operator input. The audit log
///    stays the record of who did what.
/// 2. It CANNOT break the caller. Every public Record method returns void, queues the write
///    through <see cref="Enqueue"/>, and never throws - the kill-switch read, the module
///    lookup and the insert are all inside a try/catch. This is the rule the Constitution
///    states for audit and notification failures, one layer down: a telemetry fault must not
///    change, delay or mask the operation that triggered it. Since aud-a48 that includes the
///    reports: each goes through ReportSafely, so a logging provider that throws cannot
///    break the caller either.
/// </remarks>
public class UsageTelemetryService
{
    /// <summary>How long rows are kept. A code constant, not a config key (owner ruling).</summary>
    public const int RetentionDays = 90;

    internal const string ConfigModuleId = "AdminEventLog";
    internal const string ConfigKey = "UsageTelemetryEnabled";

    /// <summary>
    /// Audit categories that predate the catalog ids and do not match one. The Event Log
    /// category dropdown enumerates the same strings. A category in neither this table nor the
    /// catalog maps to no module and is reported by its raw category name in the Usage view.
    /// </summary>
    private static readonly Dictionary<string, string> LegacyCategoryToModule = new(StringComparer.OrdinalIgnoreCase)
    {
        ["MailboxPermission"] = "MailboxPermissions",
        ["CalendarPermission"] = "CalendarPermissions",
        ["MigrationCheck"] = "Migration",
        ["MigrationBatch"] = "Migration",
        ["MigrationAction"] = "Migration",
    };

    /// <summary>
    /// Backstop for the cached kill switch when the change token itself cannot be read. The
    /// watcher normally notices a write - including one by the other instance on the shared
    /// database - within its own two-second throttle. Same value the other config readers use.
    /// </summary>
    private static readonly TimeSpan SwitchCacheTtl = TimeSpan.FromSeconds(30);

    private readonly UsageEventRepository _repository;
    private readonly ModuleConfigService _moduleConfig;
    private readonly ModuleCatalog _catalog;
    private readonly ILogger<UsageTelemetryService> _logger;
    private readonly ConfigChangeWatcher _changeWatcher;
    private readonly Lock _switchLock = new();

    private bool _switchLoaded;
    private bool _switchValue;
    private long _switchToken = ConfigChangeWatcher.Unknown;
    private DateTime _switchLoadedAt = DateTime.MinValue;

    private int _switchReadFailureLogged;

    // Test seam for the cache clock; production uses the real clock.
    internal Func<DateTime> UtcNow = () => DateTime.UtcNow;

    public UsageTelemetryService(
        UsageEventRepository repository,
        ModuleConfigService moduleConfig,
        ModuleCatalog catalog,
        ILogger<UsageTelemetryService> logger)
    {
        _repository = repository;
        _moduleConfig = moduleConfig;
        _catalog = catalog;
        _logger = logger;
        _changeWatcher = moduleConfig.CreateChangeWatcher(logger);
    }

    /// <summary>The watcher behind the cached kill switch; exposed for tests only.</summary>
    internal ConfigChangeWatcher ChangeWatcher => _changeWatcher;

    /// <summary>
    /// The kill switch: the UsageTelemetryEnabled Boolean field on the Event Log module,
    /// defaulting to on when it was never configured. An unreadable config, and a stored value
    /// that is not a Boolean, both read as OFF and are logged once - a switch whose state
    /// cannot be established must not be assumed permissive, and the module config page renders
    /// such a value as an unchecked box, so off is also what the operator is being shown
    /// (review finding utei-2). The Home page disclosure is driven by this same read, so the
    /// notice cannot claim collection that is not happening.
    /// </summary>
    /// <remarks>
    /// The answer is cached (review finding utei-3). This is called once per audited operation,
    /// on the caller's thread, before the fire-and-forget hand-off; reading the config store
    /// there put a SQLite read on the operator's path, and since the shared config database
    /// landed that file is one the OTHER instance also writes, so a lock could add up to the
    /// 5-second busy timeout to an operation that telemetry is required not to affect at all.
    /// Cache invalidation is the standard one for this app's config readers: a
    /// <see cref="ConfigChangeWatcher"/> notices a write by either instance within its own
    /// two-second throttle, and <see cref="SwitchCacheTtl"/> bounds staleness if the token
    /// itself cannot be read. A cache hit costs a lock, a compare and a clock read.
    /// It answers whatever the logging provider does (aud-a48): the Home page renders from it, and Record reads it on the
    /// audit call's path.
    /// </remarks>
    public virtual bool Enabled()
    {
        lock (_switchLock)
        {
            if (_switchLoaded
                && !_changeWatcher.HasChangedSince(_switchToken)
                && UtcNow() - _switchLoadedAt < SwitchCacheTtl)
            {
                return _switchValue;
            }

            // Token BEFORE the read (the scd-2 protocol documented on ConfigChangeWatcher): a
            // write that races the read below moves the stored token past this value, so the
            // next check reloads instead of serving a value that was already stale when cached.
            var token = _changeWatcher.CurrentToken();
            _switchValue = ReadSwitch();
            _switchToken = token;
            _switchLoadedAt = UtcNow();
            _switchLoaded = true;
            return _switchValue;
        }
    }

    /// <summary>The uncached read behind <see cref="Enabled"/>. Never throws.</summary>
    /// <remarks>
    /// One read of the store (aud-a57). It was two - the corruption probe, then the value - and the value's read answers
    /// an empty config when the store fails, which is a switch never configured, which is on. A read that failed between
    /// the two read a switch the operator had turned off as on, and the answer was cached.
    /// </remarks>
    private bool ReadSwitch()
    {
        try
        {
            if (!_moduleConfig.TryGetModuleConfig(ConfigModuleId, out var values))
                return LogSwitchUnreadableOnce(null);

            var configured = values.GetValueOrDefault(ConfigKey);

            // Absent or blank is not a mistype: the field was never configured, and the
            // documented default is on.
            if (string.IsNullOrWhiteSpace(configured))
                return Readable(ModuleCatalog.DefaultBool(ConfigModuleId, ConfigKey));

            // A non-blank value that will not parse reads as OFF (review finding utei-2).
            // The module config page renders any unparseable Boolean as an UNCHECKED box, so
            // defaulting such a value to ON would make the switch and the screen that shows it
            // disagree, and would keep the Home disclosure claiming collection the operator
            // believes they turned off. Where a privacy control's state cannot be established,
            // the safe reading and the displayed reading are the same one: off.
            if (!bool.TryParse(configured, out var enabled))
                return LogSwitchUnreadableOnce(null, malformed: configured);

            return Readable(enabled);
        }
        catch (Exception ex)
        {
            return LogSwitchUnreadableOnce(ex);
        }
    }

    /// <summary>Records that a visit began. Detail is null; the row exists to count visits.</summary>
    public void RecordSessionStart(string session) =>
        Record(session, kind: "session", module: null, category: null, detail: null, success: null);

    /// <summary>Records a page open. The module is null for home and access-denied.</summary>
    public void RecordOpen(string session, string? module, string? route) =>
        Record(session, kind: "open", module: module, category: null, detail: route, success: null);

    /// <summary>Records the theme a visit is on. The theme id is a catalog id, never free text.</summary>
    public void RecordTheme(string session, string themeId) =>
        Record(session, kind: "theme", module: null, category: null, detail: themeId, success: null);

    /// <summary>
    /// Records one audited action, called from the single common audit write so every audit
    /// method counts (review finding ute-2). The session comes from the ambient
    /// <see cref="UsageSession.Current"/> and is null when the action did not come from a
    /// browser circuit (a background job, startup) - the only nullable-session case. The raw
    /// category is stored alongside the mapped module so an action belonging to no catalog
    /// module can still be reported by name. <paramref name="success"/> is null for an action whose outcome could not be
    /// confirmed: it is counted as an action, as neither a success nor a failure.
    /// </summary>
    public void RecordAction(string category, string action, bool? success) =>
        Record(
            UsageSession.Current.Value,
            kind: "action",
            module: ModuleOf(category, _catalog),
            category: string.IsNullOrWhiteSpace(category) ? null : category.Trim(),
            detail: string.IsNullOrWhiteSpace(action) ? null : action.Trim(),
            success: success);

    /// <summary>
    /// Maps an audit category to a catalog module id: the id verbatim when one matches, else
    /// the legacy table, else null. Pure and static so it can be tested without a service.
    /// </summary>
    internal static string? ModuleOf(string category, ModuleCatalog catalog)
    {
        ArgumentNullException.ThrowIfNull(catalog);
        if (string.IsNullOrWhiteSpace(category))
            return null;

        var trimmed = category.Trim();
        var module = catalog.GetById(trimmed);
        if (module != null)
            return module.Id;

        return LegacyCategoryToModule.GetValueOrDefault(trimmed);
    }

    /// <summary>
    /// The single write seam. Runs the insert off the caller's path and swallows everything: no
    /// telemetry failure may surface to, delay, or fail the operation that triggered it.
    /// Virtual so tests can capture events synchronously instead of racing a background task.
    /// </summary>
    internal virtual void Enqueue(UsageEvent e)
    {
        _ = Task.Run(() => InsertQueued(e));
    }

    /// <summary>
    /// The enqueue task's body (aud-a48): the insert, its failure reported and swallowed, so the task never faults - its
    /// report threw out of the catch and faulted it, unobserved. Internal so a test can run it on its own thread.
    /// </summary>
    internal void InsertQueued(UsageEvent e)
    {
        try
        {
            _repository.Insert(e);
        }
        catch (Exception ex)
        {
            ReportSafely(logger => logger.LogWarning(ex, "Failed to record a usage event of kind {Kind}; telemetry only", e.Kind));
        }
    }

    /// <summary>
    /// The one path every Record method takes. The kill-switch read stays inside the try: it is
    /// cached (utei-3) but a fault behind it must be as harmless as an insert fault.
    /// </summary>
    private void Record(string? session, string kind, string? module, string? category, string? detail, bool? success)
    {
        try
        {
            if (!Enabled())
                return;

            Enqueue(new UsageEvent(DateTime.UtcNow, session, kind, module, category, detail, success));
        }
        catch (Exception ex)
        {
            ReportSafely(logger => logger.LogWarning(ex, "Failed to queue a usage event of kind {Kind}; telemetry only", kind));
        }
    }

    /// <summary>
    /// aud-a64. A read that answers - blank, the documented default, or a Boolean - ends a failure streak, so the next
    /// failure is reported again. The flag was set once per process and never reset: a store that failed, recovered and
    /// failed again later was not reported the second time, though the switch read off each time.
    /// </summary>
    private bool Readable(bool enabled)
    {
        Interlocked.Exchange(ref _switchReadFailureLogged, 0);
        return enabled;
    }

    /// <summary>
    /// Reports the switch as OFF and logs why, at most once per failure streak (aud-a64) so a fault on a hot
    /// path cannot flood the log. <paramref name="malformed"/> is the stored value when the
    /// switch was readable but not parseable (utei-2); it is null when the read itself failed.
    /// </summary>
    private bool LogSwitchUnreadableOnce(Exception? ex, string? malformed = null)
    {
        if (Interlocked.Exchange(ref _switchReadFailureLogged, 1) == 0)
        {
            if (malformed is null)
            {
                ReportSafely(logger => logger.LogWarning(
                    ex,
                    "Could not read the {Key} switch on {Module}; usage telemetry is treated as disabled",
                    ConfigKey,
                    ConfigModuleId));
            }
            else
            {
                ReportSafely(logger => logger.LogWarning(
                    ex,
                    "The {Key} switch on {Module} holds {Value}, which is not a Boolean; usage telemetry is treated as disabled",
                    ConfigKey,
                    ConfigModuleId,
                    malformed));
            }
        }
        return false;
    }

    // aud-a48. Every report this service makes goes through here, as the audit writer's and the extended log's do
    // (aud-a28u, aud-a28z). A provider that threw while reporting took its exception out of Enabled - into the Home page's
    // render - and out of every Record method, the audit call's last statement among them, after its row was written; and
    // it faulted the insert's task.
    private void ReportSafely(Action<ILogger> report)
    {
        try
        {
            report(_logger);
        }
        catch (Exception)
        {
            // Nowhere left to say so.
        }
    }
}
