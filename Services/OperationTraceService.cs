using System.Diagnostics;
using System.Threading;
using Microsoft.Extensions.Logging.Abstractions;

namespace ExchangeAdminWeb.Services;

public class OperationTraceService
{
    private static readonly AsyncLocal<OperationContext?> Current = new();
    private readonly JsonlLogService _log;
    private readonly bool _enabled;

    // aud-a62. The logger names a mistyped switch. Optional, so the tests build the service as they always have; the
    // container injects it.
    public OperationTraceService(IConfiguration config, JsonlLogService log, ILogger<OperationTraceService>? logger = null)
    {
        _log = log;
        // aud-a62. GetValue<bool?> threw on a value that is neither true nor false, and this singleton - and with it the
        // audit service and every traced service - could not be built. Such a value is read as the documented default, on:
        // the trace is diagnostic, and a typo keeps the record rather than hiding it.
        _enabled = ConfigBoolean.Read(config, "OperationTrace:Enabled", whenBlank: true, whenNotBoolean: true,
            logger ?? NullLogger<OperationTraceService>.Instance);
    }

    public string? CurrentOperationId => Current.Value?.OperationId;

    public bool HasCurrentOperation => Current.Value != null;

    /// <summary>
    /// Begins a trace operation as a CLEAN ROOT, ignoring any ambient parent context. The bulk job
    /// runner needs this: AsyncLocal flows across Task.Run unless execution-context flow is
    /// suppressed, so a job pump could otherwise inherit a stale parent context from whatever ran
    /// before it and nest every row under it (codex review 2026-07-02). Each job row opens its own
    /// root here so its trace is correctly parented to nothing, not to leaked context.
    /// </summary>
    public OperationScope BeginRootOperation(
        string module,
        string action,
        string actor,
        string ipAddress,
        string? target = null,
        string? ticket = null,
        IReadOnlyDictionary<string, object?>? details = null)
        => BeginOperation(module, action, actor, ipAddress, target, ticket, details, forceRoot: true);

    public OperationScope BeginOperation(
        string module,
        string action,
        string actor,
        string ipAddress,
        string? target = null,
        string? ticket = null,
        IReadOnlyDictionary<string, object?>? details = null)
        => BeginOperation(module, action, actor, ipAddress, target, ticket, details, forceRoot: false);

    private OperationScope BeginOperation(
        string module,
        string action,
        string actor,
        string ipAddress,
        string? target,
        string? ticket,
        IReadOnlyDictionary<string, object?>? details,
        bool forceRoot)
    {
        // A root operation deliberately ignores any inherited ambient context so it parents to
        // nothing; a normal operation nests under the current context as before.
        var parent = forceRoot ? null : Current.Value;
        var context = new OperationContext(
            OperationId: Guid.NewGuid().ToString("N"),
            ParentOperationId: parent?.OperationId,
            Module: module,
            Action: action,
            Actor: SamName(actor),
            IpAddress: ipAddress,
            Target: string.IsNullOrWhiteSpace(target) ? null : target,
            Ticket: TicketGate.Sanitize(ticket) is { Length: > 0 } recorded ? recorded : null, // sanitized, as the audit row records it
            Started: Stopwatch.StartNew(),
            PriorContext: parent);

        Current.Value = context;
        Write("operation.start", context, stage: "Start", result: "Started", details: details);
        return new OperationScope(this, context);
    }

    // Virtual for a test's stand-in, which acts as a step is written: a write's last check must come after its trace.
    public virtual void Step(
        string stage,
        string result = "Success",
        string? backend = null,
        string? command = null,
        string? target = null,
        IReadOnlyDictionary<string, object?>? details = null,
        Exception? exception = null)
    {
        var context = Current.Value;
        if (context == null)
        {
            WriteStandaloneOperation(stage, result, backend, command, target, details, exception);
            return;
        }

        Write("operation.step", context, stage, result, backend, command, target, details, exception);
    }

    private void WriteStandaloneOperation(
        string stage,
        string result,
        string? backend,
        string? command,
        string? target,
        IReadOnlyDictionary<string, object?>? details,
        Exception? exception)
    {
        var context = new OperationContext(
            OperationId: Guid.NewGuid().ToString("N"),
            ParentOperationId: null,
            Module: string.IsNullOrWhiteSpace(backend) ? "OperationTrace" : backend,
            Action: string.IsNullOrWhiteSpace(command) ? stage : command,
            Actor: "unknown",
            IpAddress: "unknown",
            Target: string.IsNullOrWhiteSpace(target) ? null : target,
            Ticket: null,
            Started: Stopwatch.StartNew(),
            PriorContext: null);

        Write("operation.start", context, stage: "Standalone", result: "Started", details: new Dictionary<string, object?> { ["source"] = "BackendStep" });
        Write("operation.step", context, stage, result, backend, command, target, details, exception);
        Complete(context, StandaloneCompletionResult(result), exception is null ? null : "Backend operation failed", exception);
    }

    private void Complete(OperationContext context, string result, string? message = null, Exception? exception = null)
    {
        Write(
            "operation.complete",
            context,
            stage: "Complete",
            result: result,
            details: string.IsNullOrWhiteSpace(message) ? null : new Dictionary<string, object?> { ["message"] = message },
            exception: exception);
    }

    /// <summary>The audit results a completion row repeats in the audit row's own words; any other text completes as Failed.</summary>
    private static readonly string[] CompletionResults =
        ["Success", "Failed", nameof(AuditResult.Undetermined), AuditService.CancelledResult, "Ineligible"];

    /// <summary>
    /// The completion result of an operation whose audit row was filed under <paramref name="auditResult"/>: the row's own word,
    /// so a change whose outcome could not be confirmed completes Undetermined - neither Failed nor Success - and an ineligible
    /// check or a cancel is not read as a failure. A result the app does not file completes Failed.
    /// </summary>
    internal static string CompletionResultFor(string? auditResult) =>
        CompletionResults.FirstOrDefault(known => string.Equals(known, auditResult, StringComparison.OrdinalIgnoreCase)) ?? "Failed";

    // A step written with no operation open is its own operation, completed as the step ended: Failed, not known, cancelled,
    // or done.
    private static string StandaloneCompletionResult(string stepResult) =>
        string.Equals(stepResult, "Failed", StringComparison.OrdinalIgnoreCase) ? "Failed"
        : string.Equals(stepResult, nameof(AuditResult.Undetermined), StringComparison.OrdinalIgnoreCase)
            || string.Equals(stepResult, "NotConfirmed", StringComparison.OrdinalIgnoreCase) ? nameof(AuditResult.Undetermined)
        : string.Equals(stepResult, AuditService.CancelledResult, StringComparison.OrdinalIgnoreCase) ? AuditService.CancelledResult
        : "Success";

    private void End(OperationContext context)
    {
        if (ReferenceEquals(Current.Value, context))
            Current.Value = context.PriorContext;
    }

    private void Write(
        string eventType,
        OperationContext context,
        string stage,
        string result,
        string? backend = null,
        string? command = null,
        string? target = null,
        IReadOnlyDictionary<string, object?>? details = null,
        Exception? exception = null)
    {
        if (!_enabled)
            return;

        var evt = new Dictionary<string, object?>
        {
            ["eventType"] = eventType,
            ["ts"] = DateTime.UtcNow.ToString("O"),
            ["operationId"] = context.OperationId,
            ["parentOperationId"] = context.ParentOperationId,
            ["module"] = context.Module,
            ["action"] = context.Action,
            ["stage"] = stage,
            ["backend"] = backend,
            ["command"] = command,
            ["user"] = context.Actor,
            ["ip"] = context.IpAddress,
            ["target"] = string.IsNullOrWhiteSpace(target) ? context.Target : target,
            ["ticket"] = context.Ticket,
            ["result"] = result,
            ["durationMs"] = context.Started.ElapsedMilliseconds,
            ["details"] = SanitizeDetails(details),
            ["errorType"] = exception?.GetType().Name
        };

        _log.WriteTrace(evt);
    }

    private static Dictionary<string, object?>? SanitizeDetails(IReadOnlyDictionary<string, object?>? details)
    {
        if (details == null || details.Count == 0)
            return null;

        var sanitized = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);
        foreach (var (key, value) in details)
        {
            sanitized[key] = IsSensitiveKey(key) ? "***" : value;
        }

        return sanitized;
    }

    private static bool IsSensitiveKey(string key)
    {
        var lowered = key.ToLowerInvariant();
        return lowered.Contains("password")
            || lowered.Contains("secret")
            || lowered.Contains("token")
            || lowered.Contains("apikey")
            || lowered.Contains("api_key")
            || lowered.Contains("clientsecret")
            || lowered.Contains("client_secret");
    }

    // aud-a28q. A null actor is "unknown", as WriteStandaloneOperation names an actor it does not have. Dereferenced,
    // it threw out of BeginOperation before the operation existed.
    private static string SamName(string? identity) =>
        identity is null ? "unknown" : identity.Contains('\\') ? identity.Split('\\')[1] : identity;

    internal sealed record OperationContext(
        string OperationId,
        string? ParentOperationId,
        string Module,
        string Action,
        string Actor,
        string IpAddress,
        string? Target,
        string? Ticket,
        Stopwatch Started,
        OperationContext? PriorContext);

    public sealed class OperationScope : IDisposable
    {
        private readonly OperationTraceService _owner;
        private readonly OperationContext _context;
        private bool _completed;
        private bool _disposed;

        internal OperationScope(OperationTraceService owner, OperationContext context)
        {
            _owner = owner;
            _context = context;
        }

        public string OperationId => _context.OperationId;

        public void Complete(bool success, string? message = null, Exception? exception = null) =>
            CompleteAs(success ? "Success" : "Failed", message, exception);

        /// <summary>
        /// Completes the operation as its audit row was filed: <see cref="AuditResult.Undetermined"/> for one whose outcome
        /// could not be confirmed, which the completion row then says instead of Failed.
        /// </summary>
        public void Complete(AuditResult outcome, string? message = null, Exception? exception = null) =>
            CompleteAs(CompletionResultFor(outcome.ToString()), message, exception);

        /// <summary>Completes the operation as the operator's cancel: Cancelled, as its audit row is filed, never Failed.</summary>
        public void CompleteCancelled(string? message = null, Exception? exception = null) =>
            CompleteAs(AuditService.CancelledResult, message, exception);

        /// <summary>Completes the operation with the result of the audit row it wrote, in that row's words.</summary>
        internal void CompleteAsAudited(string? auditResult, string? message = null) =>
            CompleteAs(CompletionResultFor(auditResult), message, exception: null);

        private void CompleteAs(string result, string? message, Exception? exception)
        {
            if (_completed)
                return;

            _owner.Complete(_context, result, message, exception);
            _completed = true;
        }

        public void Dispose()
        {
            if (_disposed)
                return;

            if (!_completed)
                Complete(false, "Operation scope disposed before explicit completion");

            _owner.End(_context);
            _disposed = true;
        }
    }
}
