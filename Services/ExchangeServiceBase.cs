using System.Collections.ObjectModel;
using System.Management.Automation;
using System.Management.Automation.Runspaces;
using System.Runtime.ExceptionServices;
using System.Text.RegularExpressions;
using ExchangeAdminWeb.Models;

namespace ExchangeAdminWeb.Services;

public abstract class ExchangeServiceBase
{
    protected readonly ExoConnectionPool _exoPool;
    protected readonly DelineaService _delineaService;
    protected readonly ModuleCredentialService? _moduleCredentials;
    protected readonly ILogger _logger;
    protected readonly OperationTraceService? _operationTrace;
    protected readonly string _onPremServerUri;
    protected readonly string _moduleId;
    protected static readonly SemaphoreSlim _onPremThrottle = new(2, 2);

    protected ExchangeServiceBase(
        ExoConnectionPool exoPool,
        DelineaService delineaService,
        ILogger logger,
        string onPremServerUri,
        ModuleCredentialService? moduleCredentials = null,
        string moduleId = "",
        OperationTraceService? operationTrace = null)
    {
        _exoPool = exoPool;
        _delineaService = delineaService;
        _moduleCredentials = moduleCredentials;
        _logger = logger;
        _operationTrace = operationTrace;
        _onPremServerUri = onPremServerUri;
        _moduleId = moduleId;
    }

    // -------------------------------------------------------------------------
    // Pool / Run helpers
    // -------------------------------------------------------------------------

    /// <param name="allowRetry">
    /// True only for read-only or single-write operations. When the borrowed connection is a
    /// dead/stale session, the pool discards it and runs <paramref name="operation"/> once more
    /// on a fresh connection. MUST be false for multi-write operations: re-running after an
    /// earlier write committed would repeat it. Defaults to false (the safe default).
    /// </param>
    /// <param name="cancellationToken">
    /// kd-58 E4. The caller's cancel reaches the pool's borrow only - the wait for a connection, and the moment the borrow
    /// returns (E1, E2) - and never <paramref name="operation"/>: its tracker carries no token, so no helper looks at it
    /// there. An operation that writes looks at its own token immediately before its first write command (kd-73, kd-75), and
    /// nothing after that point does. None, the default - every caller before kd-58 - changes nothing.
    /// </param>
    /// <param name="beforeFirstCommand">
    /// A caller's last check before its write. Its ask is awaited with the connection held and before
    /// <paramref name="operation"/> runs, and the circuit's revocation mark is read once more on the thread that runs
    /// the operation, immediately before it - on every attempt, so a retry on a fresh connection asks again. A refusal
    /// at either ends the call as a failed result carrying it: nothing ran on the connection, which goes back to the
    /// pool as it came. None, the default, changes nothing.
    /// </param>
    protected Task<PermissionResult> RunAsync(Action<PowerShell, ConnectionErrorTracker> operation, Func<(string message, string? detail)>? successFormatter = null, bool allowRetry = false, CancellationToken cancellationToken = default, CommandRecheck? beforeFirstCommand = null)
    {
        Func<PooledRunspace, Task<PooledOutcome<PermissionResult>>> run =
            beforeFirstCommand is null ? Run : pooled => AfterTheCheckAsync(beforeFirstCommand.AskAsync, pooled, Run);
        return _exoPool.RunWithRetryAsync(run, allowRetry, PoolFailurePolicy.Return, cancellationToken);

        Task<PooledOutcome<PermissionResult>> Run(PooledRunspace pooled) => Task.Run(() =>
        {
            // Read here, on the thread that runs the operation, with nothing between it and the operation's commands.
            if (beforeFirstCommand?.AtTheCommand() is { } refusedAtTheCommand)
                return new PooledOutcome<PermissionResult>(PermissionResult.Fail(refusedAtTheCommand), ConnectionFailure: false);

            var tracker = new ConnectionErrorTracker();
            var attempt = CurrentAttempt.Value = new Attempt();
            var ps = pooled.PowerShell;
            PermissionResult result;
            try
            {
                operation(ps, tracker);

                if (successFormatter is not null)
                {
                    var (message, detail) = successFormatter();
                    result = new PermissionResult { Success = true, Message = message, Detail = detail };
                }
                else
                {
                    result = PermissionResult.Ok();
                }
            }
            catch (Exception ex)
            {
                // Invoke clears ps.Streams.Error before throwing, so recover the captured
                // detail from the exception (ex.Data) rather than re-reading the stream.
                // Fall back to the live stream for any throw that didn't route through Invoke. aud-a23i: an error
                // stopped by -ErrorAction Stop is given in the cmdlet's own words (ResolveFailure).
                var (primary, detail) = ResolveFailure(ex);
                if (ex.Data[PsErrorsDataKey] is null)
                {
                    var psErrors = SnapshotErrorMessages(ps);
                    if (psErrors.Count > 0)
                    {
                        primary = psErrors[0];
                        detail = psErrors.Count > 1 ? string.Join(" | ", psErrors.Skip(1)) : null;
                    }
                }

                // Invoke (when used) already classified via the error stream before clearing it;
                // also classify from the thrown message to cover throws that bypassed Invoke and
                // BuildPsException's recovered primary text. OR-ing is idempotent.
                if (IsConnectionError(ex))
                    tracker.HasConnectionError = true;
                if (ExoConnectionPool.IsRetriablePrecheckError(ex))
                {
                    tracker.HasConnectionError = true;
                    tracker.HasRetriablePrecheckError = true;
                }

                _logger.LogError(ex, "Exchange operation failed: {Message}", primary);
                result = PermissionResult.Fail(primary, detail);
            }
            finally
            {
                CurrentAttempt.Value = null;
            }

            // RunAsync never re-throws - a connection failure is reported via the tracker so the
            // pool can discard and (if eligible) retry. The base helper already cleared the
            // pipeline in Invoke, so a non-connection failure leaves the connection returnable.
            return new PooledOutcome<PermissionResult>(result, tracker.HasConnectionError, tracker.HasRetriablePrecheckError && !attempt.FailedOtherwise);
        });
    }

    // What the commands of one pooled attempt came to, whichever tracker each was invoked on. The pre-flight flag is summed
    // over every command of an attempt; this says whether any of them failed otherwise - a command that may have been
    // sent. An attempt that may carry a write is run again only when it met the pre-flight error and nothing else: the
    // app never re-sends a write whose outcome it calls unknown. A read's attempt is run again whatever it met.
    private sealed class Attempt
    {
        public bool FailedOtherwise;
    }

    private static readonly AsyncLocal<Attempt?> CurrentAttempt = new();

    // The pooled run of a call that has a last check to make: the check with the connection held, then the operation only
    // when it allowed it. A refusal is an ordinary failed result and not a connection failure - nothing was sent on the
    // session, which says nothing about it.
    private static async Task<PooledOutcome<PermissionResult>> AfterTheCheckAsync(
        Func<Task<string?>> check, PooledRunspace pooled, Func<PooledRunspace, Task<PooledOutcome<PermissionResult>>> run) =>
        await check() is { } refusal
            ? new PooledOutcome<PermissionResult>(PermissionResult.Fail(refusal), ConnectionFailure: false)
            : await run(pooled);

    /// <param name="allowRetry">
    /// True only for read-only or single-write queries. See <see cref="RunAsync"/>. Defaults to
    /// false (the safe default).
    /// </param>
    /// <param name="cancellationToken">
    /// kd-58 E4, as <see cref="RunAsync"/>'s: the borrow only, never <paramref name="query"/>, which may write. A query that
    /// writes nothing and may end between its commands is <see cref="RunPooledReadAsync{T}"/>.
    /// </param>
    protected Task<T> RunPooledQueryAsync<T>(Func<PowerShell, ConnectionErrorTracker, T> query, bool allowRetry = false, CancellationToken cancellationToken = default) =>
        RunPooledAsync(query, allowRetry, cancellationToken, endsBetweenCommands: false);

    /// <summary>
    /// kd-58 E3. A pooled call that writes nothing, and that the caller's cancel may end between its commands: the token reaches
    /// the borrow (E1, E2) and the call's tracker, and the base's command helpers - <see cref="Invoke(PowerShell, ConnectionErrorTracker)"/>,
    /// <see cref="InvokeBestEffort"/>, <see cref="InvokeOptional(PowerShell, ConnectionErrorTracker)"/> and <see cref="ReadUnlessNotFound"/>
    /// - look at it before each command they send. Cancelled, the helper clears the pipeline and throws the cancellation: the
    /// read ends between commands, its connection idle and clean, and the pool takes it back (3.5). The command in flight is
    /// never stopped (E5); a cancel waits for it, normally a few seconds.
    /// </summary>
    /// <remarks>
    /// For reads only: a delegate given here adds Get- commands alone, through those helpers - no script, no raw Invoke - and
    /// a tripwire holds every call site to it (ExchangeServiceBaseReadCancellationTests). A call that may write is
    /// <see cref="RunAsync"/> or <see cref="RunPooledQueryAsync{T}"/>, whose token reaches the borrow only (E4).
    /// </remarks>
    /// <param name="allowRetry">As <see cref="RunPooledQueryAsync{T}"/>'s.</param>
    protected Task<T> RunPooledReadAsync<T>(Func<PowerShell, ConnectionErrorTracker, T> read, CancellationToken cancellationToken, bool allowRetry = false) =>
        RunPooledAsync(read, allowRetry, cancellationToken, endsBetweenCommands: true);

    // The pooled query and the pooled read: the same call, but for the tracker. Only a read's carries the caller's token
    // (kd-58 E3), so only a read's helpers look at it; both hand the token to the pool's borrow (E1, E2).
    private Task<T> RunPooledAsync<T>(Func<PowerShell, ConnectionErrorTracker, T> query, bool allowRetry, CancellationToken cancellationToken, bool endsBetweenCommands)
    {
        return _exoPool.RunWithRetryAsync(pooled => Task.Run(() =>
        {
            var tracker = endsBetweenCommands ? new ConnectionErrorTracker(cancellationToken) : new ConnectionErrorTracker();
            var attempt = CurrentAttempt.Value = new Attempt();
            try
            {
                var result = query(pooled.PowerShell, tracker);
                return new PooledOutcome<T>(result, tracker.HasConnectionError, tracker.HasRetriablePrecheckError && !attempt.FailedOtherwise);
            }
            catch (Exception ex) when (tracker.HasConnectionError)
            {
                // psl-4: a helper classified this session from its error stream before the query
                // threw something unrelated. The pool reads only a thrown message, so it would
                // return the suspect connection and skip an eligible precheck retry. Hand it the
                // tracker's classification with the original exception instead; the throw's own
                // precheck signature still counts, as on the thrown path. With no tracker
                // evidence the exception propagates unchanged and its message is classified.
                return PooledOutcome<T>.ConnectionFault(ExceptionDispatchInfo.Capture(ex),
                    (tracker.HasRetriablePrecheckError || ExoConnectionPool.IsRetriablePrecheckError(ex)) && !attempt.FailedOtherwise);
            }
            finally
            {
                CurrentAttempt.Value = null;
            }
        }), allowRetry, PoolFailurePolicy.Return, cancellationToken);
    }

    // kd-58 E7. The caller's cancel ends the wait for one of the throttle's slots - the on-premises server's two, up to two
    // minutes - at once: no slot taken, nothing to give back. Once admitted, the operation runs and its own steps look at the
    // token. None, the default - every caller before kd-58 - waits as before.
    protected static async Task<T> ThrottledAsync<T>(Func<Task<T>> operation, SemaphoreSlim? throttle = null, CancellationToken cancellationToken = default)
    {
        if (throttle != null)
        {
            if (!await throttle.WaitAsync(TimeSpan.FromMinutes(2), cancellationToken))
                throw new InvalidOperationException("Exchange service is busy. Please try again shortly.");
            try { return await operation(); }
            finally { throttle.Release(); }
        }
        return await operation();
    }

    // kd-58 E7. The runspace an on-premises read opens its session in, opened, with the caller's token looked at before the
    // open and again once it has opened: a cancel at either point opens no session. The open itself - a local runspace -
    // runs to its end.
    protected Runspace OpenOnPremRunspace(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var runspace = CreateOnPremRunspace();
        try
        {
            runspace.Open();
            cancellationToken.ThrowIfCancellationRequested();
            return runspace;
        }
        catch
        {
            runspace.Dispose();
            throw;
        }
    }

    // kd-58 E7. Test seam: the runspace an on-premises read's session is opened in - the default runspace with the Bypass
    // policy, not yet opened (the shape of the pool's ConnectRunspace, psl-9). No behaviour change.
    internal virtual Runspace CreateOnPremRunspace()
    {
        return DirectorySessionPool.DefaultRunspace();
    }

    // -------------------------------------------------------------------------
    // Connection error tracking
    // -------------------------------------------------------------------------

    protected internal sealed class ConnectionErrorTracker
    {
        public ConnectionErrorTracker()
        {
        }

        // kd-58 E3: made by RunPooledReadAsync alone, for a read its caller may end between commands.
        internal ConnectionErrorTracker(CancellationToken readCancellation)
        {
            ReadCancellation = readCancellation;
            IsRead = true;
        }

        /// <summary>
        /// The tracker of a call that writes nothing - <see cref="RunPooledReadAsync{T}"/>'s, the one entry point held to
        /// reads. Such a call is safe to run again whatever its failure shows; every other call may have sent a write.
        /// </summary>
        internal bool IsRead { get; }

        /// <summary>Any dead/suspect-session error was seen - gates DISCARD.</summary>
        public bool HasConnectionError { get; set; }

        /// <summary>
        /// The narrow "must call Connect-ExchangeOnline" pre-cmdlet error was seen - gates RETRY.
        /// Implies <see cref="HasConnectionError"/>. See
        /// <see cref="ExoConnectionPool.IsRetriablePrecheckError"/>.
        /// </summary>
        public bool HasRetriablePrecheckError { get; set; }

        /// <summary>
        /// kd-58 E3. The caller's token, on a read's tracker only: the command helpers look at it before each command they send.
        /// None on every other tracker - a write's, a query's, one made by hand - so it changes nothing there.
        /// </summary>
        internal CancellationToken ReadCancellation { get; }

        /// <summary>
        /// What the failures the invoke helpers classified on this tracker show of the failed command's answer, read from
        /// each error's structure while its records were still on the stream: the strongest reading seen
        /// (<see cref="FailureReading"/>). None while no command on it has failed. <see cref="OutcomeUnknown"/> reads it.
        /// </summary>
        internal FailureReading Reading { get; private set; }

        /// <summary>Records <paramref name="reading"/> when it is stronger than what this tracker holds.</summary>
        internal void Note(FailureReading reading)
        {
            if (reading > Reading)
                Reading = reading;
        }

        /// <summary>
        /// What the command that last failed on this tracker was itself given - its parameter values, as the invoke
        /// helpers collected them before the pipeline was cleared. Empty while no command on it has failed.
        /// </summary>
        internal IReadOnlyCollection<string> Sent { get; private set; } = [];

        /// <summary>Records what the failed command was given.</summary>
        internal void NoteSent(IReadOnlyCollection<string> sent) => Sent = sent;
    }

    /// <summary>
    /// What a failed command's error shows of its answer, by the error's structure and never by its words. In order: a
    /// stronger reading replaces a weaker one, so one command that got no answer is never hidden by another that did.
    /// </summary>
    protected internal enum FailureReading
    {
        /// <summary>No command has failed.</summary>
        None,

        /// <summary>The command was answered with an error - by Exchange, or by PowerShell before anything was sent: it was refused.</summary>
        Answered,

        /// <summary>The error shows neither an answer nor a failed transport: nothing says what became of the command.</summary>
        Undecided,

        /// <summary>The transport failed - a timeout, a dropped request, a broken session: no answer came back.</summary>
        AnswerLost,
    }

    // -------------------------------------------------------------------------
    // Invoke helpers
    // -------------------------------------------------------------------------

    // Key under which invoke helpers stash captured PowerShell error messages on a thrown
    // exception, so callers (e.g. RunAsync) can recover primary + secondary
    // detail AFTER the error stream itself has been cleared. See ResolvePsErrors.
    internal const string PsErrorsDataKey = "PsErrors";

    // aud-a23i. What Invoke reports when PowerShell flags a call as having errors (HadErrors) and the error stream holds
    // none. It said "An unknown error occurred.", but the shape is known: an error suppressed by -ErrorAction
    // SilentlyContinue or Ignore - on a command the call ran, or on the call itself - sets HadErrors and writes no record
    // (probed on this host's PowerShell 7.6 SDK). Still a failure: a write PowerShell flagged is not confirmed. Worded with
    // none of the words IsConnectionError looks for, so it is not read as a dead session. Nothing in it is an answer
    // either: the invoke helpers note it Undecided, and OutcomeUnknown reads a write flagged so as one whose outcome is
    // unknown - not confirmed, as said here - never as Exchange's refusal.
    internal const string ErrorNotSurfaced =
        "The command flagged an error but surfaced none: an error suppressed by -ErrorAction SilentlyContinue or Ignore, "
        + "on a command it ran or on itself, sets that flag without writing an error record.";

    // aud-a23o. Why an on-premises read could not be made at all, in the base's own words. Each was a null: the size read's
    // callers turned it into a cause they guessed ("on-prem connection unavailable", "connection not configured"), and the
    // location read into "Unknown", which the pages word "No cloud mailbox, on-prem mailbox, or on-prem remote mailbox was
    // found."
    internal const string OnPremNotConfigured = "on-premises Exchange is not configured (OnPremExchange:ServerUri is not set)";

    internal const string OnPremCredentialsUnavailable = "the module's on-premises Exchange credentials could not be retrieved";

    private static List<string> SnapshotErrorMessages(PowerShell ps) =>
        ps.Streams.Error
          .Select(e => e.Exception?.Message ?? e.ToString())
          .Where(m => !string.IsNullOrWhiteSpace(m))
          .ToList();

    private static InvalidOperationException BuildPsException(string primary, IReadOnlyList<string> allErrors, Exception? inner = null,
        FailureReading reading = FailureReading.None)
    {
        var ex = inner is null
            ? new InvalidOperationException(primary)
            : new InvalidOperationException(primary, inner);
        if (allErrors.Count > 0)
            ex.Data[PsErrorsDataKey] = allErrors.ToArray();
        if (reading == FailureReading.AnswerLost)
            ex.Data[AnswerLostDataKey] = true;
        return ex;
    }

    // Set on what an invoke helper throws when the failure it classified shows a lost answer. The error stream's records
    // are cleared before the throw, so the exception's text and chain may no longer show it: with this it still does, to
    // IsAnswerLost and so to the pool's retry gate, which reads a thrown exception alone.
    internal const string AnswerLostDataKey = "AnswerLost";

    /// <summary>
    /// Recover the captured PowerShell error messages from an exception thrown by
    /// an invoke helper - the structured detail in
    /// <see cref="PsErrorsDataKey"/> if present, else the exception message.
    /// </summary>
    internal static (string primary, string? detail) ResolvePsErrors(Exception ex)
    {
        if (ex.Data[PsErrorsDataKey] is string[] errors && errors.Length > 0)
        {
            var primary = errors[0];
            var detail = errors.Length > 1 ? string.Join(" | ", errors.Skip(1)) : null;
            return (primary, detail);
        }
        return (ex.Message, null);
    }

    /// <summary>
    /// aud-a23i. What a failed call says went wrong, for its failure message. An error a cmdlet writes under -ErrorAction
    /// Stop arrives as an ActionPreferenceStopException, whose message puts "The running command stopped because the
    /// preference variable ... is set to Stop:" in front of the error, and nothing reaches the error stream to read
    /// instead. Its ErrorRecord holds the error as written: that is the message, and any records the stream did capture
    /// are the detail. Anything else is <see cref="ResolvePsErrors"/>, as before.
    /// </summary>
    /// <remarks>
    /// One place, so every RunAsync caller reports the cmdlet's own words; aud-a23g did this for the Migration batch list
    /// alone. It looks through a wrapper only when the wrapper restates the exception it holds, as Invoke's does under
    /// Stop: a wrapper that says more - the step a caller names, the read it was making - keeps its own words.
    /// </remarks>
    internal static (string primary, string? detail) ResolveFailure(Exception ex)
    {
        var stop = ex as ActionPreferenceStopException
            ?? (ex.InnerException is ActionPreferenceStopException inner && inner.Message == ex.Message ? inner : null);
        var stopped = stop?.ErrorRecord?.ToString();
        if (string.IsNullOrWhiteSpace(stopped))
            return ResolvePsErrors(ex);

        var captured = ex.Data[PsErrorsDataKey] as string[];
        return (stopped, captured is { Length: > 0 } ? string.Join(" | ", captured) : null);
    }

    /// <summary>
    /// kd-58 E3. Before a command is sent on a read's pipeline: the caller's cancel ends the read here, between its commands.
    /// The pipeline is cleared first - its commands, the one just added among them, and every stream - so the connection is
    /// exactly as an idle one, and the cancellation is thrown for the read's caller. A tracker that carries no token (every
    /// tracker but a read's) never throws here.
    /// </summary>
    private static void ThrowIfReadCancelled(PowerShell ps, ConnectionErrorTracker tracker)
    {
        if (!tracker.ReadCancellation.IsCancellationRequested)
            return;

        ps.Commands.Clear();
        ps.Streams.ClearStreams();
        tracker.ReadCancellation.ThrowIfCancellationRequested();
    }

    protected static Collection<PSObject> Invoke(PowerShell ps, ConnectionErrorTracker tracker)
    {
        ThrowIfReadCancelled(ps, tracker); // kd-58 E3
        Collection<PSObject> result;
        try
        {
            result = ps.Invoke();
        }
        catch (Exception ex)
        {
            // A terminating error leaves the failed command queued and errors on the stream.
            // Capture detail, then clear BOTH before throwing so the next step on this pooled
            // runspace starts clean (the pipeline is shared across steps in one operation).
            var psErrors = SnapshotErrorMessages(ps);
            var reading = ClassifyConnectionError(tracker, ex, ps);

            // sweep-c item 13: Exchange's not-found for the mailbox GUID the command named is said as that - read off the
            // command before the pipeline is cleared, in Exchange's own words (an error under Stop is its ErrorRecord).
            var primary = psErrors.FirstOrDefault() ?? ex.Message;
            if (MailboxGuidIdentityRefusal.Describe(ps, psErrors.Count > 0 ? primary : ResolveFailure(ex).primary, psErrors) is { } described)
                psErrors.Insert(0, primary = described); // first in the detail too, which ResolveFailure reads

            ps.Commands.Clear();
            ps.Streams.Error.Clear();

            throw BuildPsException(primary, psErrors, ex, reading);
        }

        if (ps.HadErrors)
        {
            var psErrors = SnapshotErrorMessages(ps);
            var reading = ClassifyConnectionError(tracker, null, ps, flagged: true);

            var primary = psErrors.FirstOrDefault() ?? ErrorNotSurfaced;
            if (MailboxGuidIdentityRefusal.Describe(ps, primary, psErrors) is { } described) // sweep-c item 13
                psErrors.Insert(0, primary = described);

            ps.Commands.Clear();
            ps.Streams.Error.Clear();

            throw BuildPsException(primary, psErrors, reading: reading);
        }

        ps.Commands.Clear();
        return result;
    }

    /// <summary>
    /// Best-effort invoke: never throws on a cmdlet error. Returns the pipeline results and
    /// outputs any error-stream messages, captured BEFORE the stream is cleared, so the
    /// caller can classify them (e.g. distinguish an on-prem-mastered write rejection from a
    /// real failure). A call flagged as having errors that left no message outputs
    /// <see cref="ErrorNotSurfaced"/>, so an empty list means the call raised nothing.
    /// Clears commands + error stream before returning.
    /// </summary>
    protected static Collection<PSObject> InvokeBestEffort(PowerShell ps, ConnectionErrorTracker tracker, out IReadOnlyList<string> errors)
    {
        ThrowIfReadCancelled(ps, tracker); // kd-58 E3: a read's cancel is not a command's error, so not best-effort
        Collection<PSObject> result;
        try
        {
            result = ps.Invoke();
        }
        catch (Exception ex)
        {
            var captured = SnapshotErrorMessages(ps);
            if (captured.Count == 0)
                captured.Add(ex.Message);
            ClassifyConnectionError(tracker, ex, ps);

            ps.Commands.Clear();
            ps.Streams.Error.Clear();
            errors = captured;
            return new Collection<PSObject>();
        }

        var streamErrors = SnapshotErrorMessages(ps);
        ClassifyConnectionError(tracker, null, ps, flagged: ps.HadErrors);
        // A call PowerShell flagged as having errors, with no record to take, is an error all the same, as Invoke takes
        // it: a command the caller reads this list to judge is not confirmed by an empty list alone.
        if (streamErrors.Count == 0 && ps.HadErrors)
            streamErrors.Add(ErrorNotSurfaced);

        ps.Commands.Clear();
        ps.Streams.Error.Clear();
        errors = streamErrors;
        return result;
    }

    protected static Collection<PSObject> Invoke(PowerShell ps)
    {
        return Invoke(ps, new ConnectionErrorTracker());
    }

    protected static Collection<PSObject> InvokeOptional(PowerShell ps, ConnectionErrorTracker tracker)
    {
        ThrowIfReadCancelled(ps, tracker); // kd-58 E3, and so ReadUnlessNotFound's
        try
        {
            var result = ps.Invoke();
            ClassifyConnectionError(tracker, null, ps);
            return result;
        }
        catch (Exception ex)
        {
            // Optional non-terminating errors are consumed, but a terminating failure must
            // retain its diagnostics for RunAsync after this shared pipeline is cleaned.
            var psErrors = SnapshotErrorMessages(ps);
            if (ClassifyConnectionError(tracker, ex, ps) == FailureReading.AnswerLost)
                ex.Data[AnswerLostDataKey] = true;
            if (psErrors.Count > 0)
                ex.Data[PsErrorsDataKey] = psErrors.ToArray();
            throw;
        }
        finally
        {
            ps.Commands.Clear();
            ps.Streams.Error.Clear();
        }
    }

    protected static Collection<PSObject> InvokeOptional(PowerShell ps)
    {
        return InvokeOptional(ps, new ConnectionErrorTracker());
    }

    // aud-a23g. A cancelled or stopped read is neither a row that could not be read nor a read that failed, so a read's
    // catch lets it pass. The whole chain is searched because PowerShell's adapter wraps whatever a property getter throws,
    // a cancellation included, in a GetValueInvocationException. aud-a23o: moved here from MigrationService, with
    // ReadUnlessNotFound, IsNotFound and ReadSize, so the base's own reads decide by the same rules as Migration's.
    protected static bool IsCancellation(Exception ex)
    {
        for (Exception? cause = ex; cause != null; cause = cause.InnerException)
        {
            if (cause is OperationCanceledException or PipelineStoppedException)
                return true;
        }
        return false;
    }

    // aud-a23h. A read under -ErrorAction Stop through InvokeOptional (aud-a23g: it fails on an exception, not on
    // HadErrors alone, which an error a nested command suppresses sets with nothing thrown). Rows when Exchange found the
    // object; none when it said there is no such object; any other failure thrown to the caller. kd-89: the object the read
    // asks about is taken from its own command first - InvokeOptional clears the pipeline whatever happens - so Exchange's
    // sentence is an answer only when it is about that object (IsNotFound).
    protected static Collection<PSObject> ReadUnlessNotFound(PowerShell ps, ConnectionErrorTracker tracker)
    {
        var identity = AskedIdentity(ps);
        try
        {
            return InvokeOptional(ps, tracker);
        }
        catch (Exception ex) when (IsNotFound(ex, identity))
        {
            return new Collection<PSObject>();
        }
    }

    // kd-89. The object a read asks about: its -Identity, or the first -ArgumentList value of an on-premises read sent through
    // Invoke-Command (AddOnPremRead, Recipient Lookup's own read). Null when the read names neither.
    private static string? AskedIdentity(PowerShell ps)
    {
        foreach (var command in ps.Commands.Commands)
        {
            foreach (var parameter in command.Parameters)
            {
                if (string.Equals(parameter.Name, "Identity", StringComparison.OrdinalIgnoreCase))
                    return AsText(parameter.Value);
                if (string.Equals(parameter.Name, "ArgumentList", StringComparison.OrdinalIgnoreCase)
                    && string.Equals(command.CommandText, "Invoke-Command", StringComparison.OrdinalIgnoreCase)
                    && parameter.Value is object?[] { Length: > 0 } arguments)
                    return AsText(arguments[0]);
            }
        }

        return null;
    }

    private static string? AsText(object? value) =>
        Convert.ToString(value is PSObject wrapped ? wrapped.BaseObject : value, System.Globalization.CultureInfo.InvariantCulture);

    /// <summary>
    /// aud-a23h. Whether a failed read was Exchange saying there is no such object - the one failure that is an answer.
    /// Read from the error record's structure: the category ObjectNotFound; a reason (the exception's type name) ending
    /// NotFoundException; or such a name among the identifiers of its FullyQualifiedErrorId, the Exchange Online module's
    /// remoting form ("[FailureCategory=Cmdlet-ManagementObjectNotFoundException] 2B5E15D7,..."). kd-89: or from Exchange's
    /// own sentence, "couldn't be found", when it names the object the read asked about (<paramref name="identity"/>) or
    /// names none. The record is the exception's own or, one level in, the one inside the base class's Invoke wrapper.
    /// </summary>
    /// <param name="identity">
    /// kd-89. The object the read asked about, as it was sent. Null when the caller does not say: then a sentence that names
    /// an object is not taken for an answer, because nothing says it is the read's own.
    /// </param>
    /// <remarks>
    /// ASSUMPTION, unverified (no live call): that the module reports "no such object" from Get-MigrationUser, Get-Mailbox
    /// and Get-MigrationBatch -Identity in one of those shapes. If it uses none, a check of a mailbox with no migration
    /// reads "could not be determined" and creation is blocked - visible and fail-closed, never "eligible".
    /// <para>
    /// Never CommandNotFoundException, which PowerShell also files under ObjectNotFound: a cmdlet this session does not
    /// have - a role not granted, a module not loaded - says nothing about the mailbox. And never the identifier of an
    /// error a throw statement raised, which PowerShell makes of the thrown text.
    /// </para>
    /// <para>
    /// aud-a23o. Also what the base's own reads take for "no such object": Exchange Online's Get-Mailbox for the location
    /// read, and on-premises Exchange's Get-Mailbox, Get-RemoteMailbox and Get-MailboxStatistics -Archive through
    /// Invoke-Command. ASSUMPTION, unverified (no live call): remoting keeps the record's category, reason and
    /// FullyQualifiedErrorId. If it does not, a location read of a mailbox not on that side is refused, and a move to Exchange
    /// Online of a mailbox with no archive is Undetermined - visible and fail-closed, never "no mailbox" or "no archive".
    /// </para>
    /// <para>
    /// kd-89. The Exchange Online module this tenant runs throws its "no such object" as bare text, which none of the
    /// structural tests reads: a RuntimeException a throw statement raised (the module's proxy rethrows the record it wrote,
    /// `throw $_`) over a plain System.Exception, "||The operation couldn't be performed because object '&lt;identity&gt;'
    /// couldn't be found on '&lt;server&gt;'.", its category NotSpecified, its reason "Exception" and an error id that names
    /// no exception type (prod app-20261012.log 12:08:23, dev app-20261023.log 04:35:13). So the sentence is read as well,
    /// as ExchangeIdentityResolver has read it since July - but only about the read's own object. The dev line is a
    /// TRUSTEE's not-found filed against a grant to another mailbox: a sentence that names another object says nothing
    /// about the one asked for, and is a failure like any other. A sentence that names no object is the read's own.
    /// Never CommandNotFoundException's, which is excluded first, and never a throw's error id read for identifiers.
    /// </para>
    /// </remarks>
    internal static bool IsNotFound(Exception ex, string? identity = null)
    {
        var record = (ex as IContainsErrorRecord ?? ex.InnerException as IContainsErrorRecord)?.ErrorRecord;
        if (record is null
            || ex is CommandNotFoundException
            || ex.InnerException is CommandNotFoundException
            || Identifiers(record.FullyQualifiedErrorId).Contains(nameof(CommandNotFoundException), StringComparer.Ordinal))
        {
            return false;
        }

        if (record.CategoryInfo.Category == ErrorCategory.ObjectNotFound || NamesNotFound(record.CategoryInfo.Reason))
            return true;

        var thrown = record.Exception as RuntimeException ?? ex as RuntimeException ?? ex.InnerException as RuntimeException;
        if (thrown is not { WasThrownFromThrowStatement: true }
            && Identifiers(record.FullyQualifiedErrorId).Any(NamesNotFound))
        {
            return true;
        }

        return SaysNotFound(record, identity);
    }

    /// <summary>
    /// <see cref="IsNotFound"/>, for a caller that acts on the object being absent: Exchange's "no such object" counts
    /// only when it is about the object asked - what the error names, its target and every name it quotes, includes
    /// <paramref name="identity"/>, or it names nothing (<see cref="IsAboutTheCommand"/>, the one reading of what an
    /// error is about). A not-found that names only something else says nothing of the object asked about.
    /// </summary>
    internal static bool IsNotFoundOf(Exception ex, string identity) =>
        IsNotFound(ex, identity)
        && (ex as IContainsErrorRecord ?? ex.InnerException as IContainsErrorRecord)?.ErrorRecord is { } record
        && IsAboutTheCommand([identity.Trim()], record.CategoryInfo.TargetName, record.ErrorDetails?.Message, record.Exception?.Message);

    /// <summary>Exchange's own words for "no such object".</summary>
    internal const string NotFoundSentence = "couldn't be found";

    // kd-89. A quoted name just before the sentence is the object it is about: "object 'X' couldn't be found" (Get-Mailbox,
    // Get-Recipient), "Identity:"X" couldn't be found" (Get-MailboxAutoReplyConfiguration, the 2026-08-18 audit trail).
    private static readonly Regex NamedBeforeTheSentence =
        new(@"['""]\s*" + NotFoundSentence, RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);

    // kd-89. The error's own words - its details when the cmdlet wrote any, and its exception's message - say the object is
    // not there, and name the read's object or none.
    private static bool SaysNotFound(ErrorRecord record, string? identity)
    {
        foreach (var text in new[] { record.ErrorDetails?.Message, record.Exception?.Message })
        {
            if (string.IsNullOrEmpty(text) || !text.Contains(NotFoundSentence, StringComparison.OrdinalIgnoreCase))
                continue;

            var asked = identity?.Trim();
            if (!string.IsNullOrEmpty(asked)
                && (text.Contains($"'{asked}' {NotFoundSentence}", StringComparison.OrdinalIgnoreCase)
                    || text.Contains($"\"{asked}\" {NotFoundSentence}", StringComparison.OrdinalIgnoreCase)))
            {
                return true;
            }

            if (!NamedBeforeTheSentence.IsMatch(text))
                return true;
        }

        return false;
    }

    private static bool NamesNotFound(string? identifier) =>
        identifier is not null
        && identifier.EndsWith("NotFoundException", StringComparison.Ordinal)
        && !identifier.EndsWith(nameof(CommandNotFoundException), StringComparison.Ordinal);

    private static IEnumerable<string> Identifiers(string? fullyQualifiedErrorId) =>
        IdentifierPart.Matches(fullyQualifiedErrorId ?? "").Select(match => match.Value);

    private static readonly Regex IdentifierPart = new(@"[A-Za-z0-9_.]+", RegexOptions.CultureInvariant);

    // -------------------------------------------------------------------------
    // Validation helpers
    // -------------------------------------------------------------------------

    /// <summary>
    /// Reads the validated mailbox back by its GUID and refuses unless Exchange returns exactly
    /// that mailbox (aud-a2d). Returns its primary SMTP address, for messages only - never as an
    /// identity to write with.
    /// </summary>
    /// <remarks>
    /// The read the writes already made before writing, now checking what it gets. It used to take
    /// the operator's string and return whatever Exchange resolved it to, which the calendar paths
    /// then built their folder identity from. Exchange documents "GUID" as a mailbox identity
    /// without saying which GUID; comparing the ExchangeGuid it returns with the one the check
    /// proved means a GUID read some other way - or any other surprise in resolution - refuses
    /// before a write instead of landing on another mailbox.
    /// </remarks>
    protected static string BindValidatedMailbox(PowerShell ps, ConnectionErrorTracker tracker, ValidatedMailbox mailbox)
    {
        var found = ReadValidatedMailbox(ps, tracker, mailbox);
        var primary = found.Properties["PrimarySmtpAddress"]?.Value?.ToString();
        return string.IsNullOrWhiteSpace(primary) ? mailbox.Identity : primary;
    }

    /// <summary>
    /// <see cref="BindValidatedMailbox"/>'s read, returning the mailbox object itself for callers
    /// that need more of it than the address (the Conference Rooms room read). Same refusals.
    /// </summary>
    protected static PSObject ReadValidatedMailbox(PowerShell ps, ConnectionErrorTracker tracker, ValidatedMailbox mailbox)
    {
        ps.AddCommand("Get-Mailbox")
          .AddParameter("Identity", mailbox.Identity)
          .AddParameter("ErrorAction", "Stop");
        var found = Invoke(ps, tracker);

        if (found.Count != 1)
        {
            throw new InvalidOperationException(
                $"Exchange returned {found.Count} mailboxes for the validated mailbox {mailbox.Identity} - nothing was written.");
        }

        var exchangeGuid = ExchangeIdentityResolver.ReadExchangeGuid(found[0]);
        if (exchangeGuid != mailbox.ExchangeGuid)
        {
            throw new InvalidOperationException(
                $"Exchange resolved the validated mailbox {mailbox.Identity} to a different mailbox "
                + $"({exchangeGuid?.ToString("D") ?? "no mailbox GUID"}) - nothing was written.");
        }

        return found[0];
    }

    /// <summary>
    /// The one recipient Exchange Online answers a typed grantee with - the question the checks put to it,
    /// <c>Get-Recipient -Identity</c> - by Exchange's own GUID for it: what every command of the change names in place
    /// of the string typed, so no command resolves that string again by rules of its own. Read on the write's own
    /// connection, immediately before the write.
    /// </summary>
    /// <remarks>
    /// No recipient, more than one, one with no GUID, and a read that could not be made each throw the refusal, before
    /// anything is written. A removal's refusal says how an entry whose holder is not found can still be named. Text that
    /// names a listed Windows principal (<see cref="WellKnown"/>) is refused before anything is asked: Exchange Online holds
    /// no recipient for one, so no recipient it answered with could be what the text names.
    /// </remarks>
    protected static string BindGranteeByName(PowerShell ps, ConnectionErrorTracker tracker, string identity, bool removal)
    {
        if (WellKnown(identity) is { } principal)
            throw new InvalidOperationException(
                $"Refused: '{identity.Trim()}' names the Windows principal {principal.Name} ({principal.Sid}), and Exchange Online holds no recipient for one: "
                + $"one can be named only on a mailbox that lives on-premises. {NothingWritten}");

        ps.AddCommand("Get-Recipient")
          .AddParameter("Identity", identity)
          .AddParameter("ErrorAction", "Stop");

        Collection<PSObject> found;
        try
        {
            found = ReadUnlessNotFound(ps, tracker);
        }
        catch (Exception ex)
        {
            throw new InvalidOperationException(
                $"Refused: Exchange Online could not be asked who '{identity}' is: {ResolveFailure(ex).primary.Trim().TrimEnd('.')}. {NothingWritten}", ex);
        }

        var bound = found.Count == 1 ? ExchangeIdentityResolver.ReadGuid(found[0], "Guid") : null;
        // ASSUMPTION, unverified (no live call): a recipient's SID, where Exchange Online's answer carries one, is its Sid
        // property. One that is a listed Windows principal the text does not spell is refused; an answer with none is not
        // checked here.
        if (bound is not null && WindowsPrincipalSelectedBy(identity, found[0].Properties["Sid"]?.Value?.ToString()) is { } windowsPrincipal)
            throw new InvalidOperationException($"Refused: {windowsPrincipal}. {NothingWritten}");
        if (bound is { } recipient)
            return recipient.ToString("D");

        var problem = found.Count == 0 ? $"Exchange Online holds no recipient for '{identity}'"
            : found.Count > 1 ? $"'{identity}' matches {found.Count} recipients in Exchange Online, so none was taken"
            : $"Exchange Online gave no object GUID for '{identity}' to write for";
        throw new InvalidOperationException($"Refused: {problem}. {NothingWritten}"
            + (found.Count > 1 ? " " + SeveralRecipientsHint : removal ? " " + RemovalBySidHint : "") // several found: what names one of them
            + (found.Count == 0 ? WellKnownSpellingHint(identity, onPremises: false) : ""));
    }

    /// <summary>What a refusal adds when the name given matches several recipients in Exchange Online: how to name exactly one.</summary>
    internal const string SeveralRecipientsHint =
        "Name the grantee by something only one recipient has: its primary SMTP address, or its GUID.";

    /// <summary>
    /// The SID a removal's grantee was typed as, in canonical form, or null when it was not typed as an account's SID.
    /// A removal may name an entry by it: it is exact, not a name to be resolved, so it is passed as it is - which is
    /// how an entry whose holder no directory can find (a deleted account, an account of another forest) is removed.
    /// Only a SID a domain issues to its accounts (<c>S-1-5-21-</c>, Windows' constant) is read as one: the system's
    /// own principals are never named this way.
    /// </summary>
    internal static string? TypedSid(string? grantee) =>
        ProtectedPrincipalIdEntry.CanonicalSid(grantee) is { } sid && sid.StartsWith("S-1-5-21-", StringComparison.OrdinalIgnoreCase) ? sid : null;

    /// <summary>
    /// A principal Windows defines on every machine and domain rather than an account of the forest - Everyone, SELF,
    /// Authenticated Users, the BUILTIN groups and the like - with the SID Windows gives it, the name an on-premises
    /// command names it by, and what it stands for, as a refusal says it.
    /// </summary>
    internal sealed record WellKnownPrincipal(string Sid, string Name, string StandsFor);

    // A fixed list, never a pattern: each by its SID, its NT AUTHORITY\ or BUILTIN\ name and its bare name.
    private static readonly WellKnownPrincipal[] WellKnownPrincipals =
    [
        new("S-1-1-0", "Everyone", "every account"),
        new("S-1-3-0", "CREATOR OWNER", "whoever creates an object"),
        new("S-1-5-2", @"NT AUTHORITY\NETWORK", "every account signed in over the network"),
        new("S-1-5-4", @"NT AUTHORITY\INTERACTIVE", "every account signed in at a machine"),
        new("S-1-5-7", @"NT AUTHORITY\ANONYMOUS LOGON", "every anonymous connection"),
        new("S-1-5-9", @"NT AUTHORITY\ENTERPRISE DOMAIN CONTROLLERS", "the forest's domain controllers"),
        new("S-1-5-10", @"NT AUTHORITY\SELF", "the object's own account - here the mailbox itself"),
        new("S-1-5-11", @"NT AUTHORITY\Authenticated Users", "every signed-in account"),
        new("S-1-5-18", @"NT AUTHORITY\SYSTEM", "the operating system of every machine"),
        new("S-1-5-19", @"NT AUTHORITY\LOCAL SERVICE", "the local service account of every machine"),
        new("S-1-5-20", @"NT AUTHORITY\NETWORK SERVICE", "the network service account of every machine"),
        new("S-1-5-32-544", @"BUILTIN\Administrators", "the administrators of every domain controller"),
        new("S-1-5-32-545", @"BUILTIN\Users", "every domain user"),
        new("S-1-5-32-548", @"BUILTIN\Account Operators", "the account operators of the domain"),
        new("S-1-5-32-549", @"BUILTIN\Server Operators", "the server operators of the domain"),
        new("S-1-5-32-554", @"BUILTIN\Pre-Windows 2000 Compatible Access", "every account in it, often every signed-in account"),
    ];

    /// <summary>
    /// The well-known principal <paramref name="grantee"/> names - by its SID, or by its full name with its
    /// <c>NT AUTHORITY\</c> / <c>BUILTIN\</c> half, in any letter case, white space round it aside - or null. A bare word
    /// is never taken for one, since an account or a group may carry it as its name: it is bound as any grantee is. A
    /// principal whose name has no authority half (Everyone, CREATOR OWNER) is named by its SID alone. Such a principal
    /// is no account of the forest: nothing is bound or looked up for it, an on-premises command names it by
    /// <see cref="WellKnownPrincipal.Name"/>, and no directory object is recorded for it.
    /// </summary>
    internal static WellKnownPrincipal? WellKnown(string? grantee)
    {
        var typed = grantee?.Trim();
        if (string.IsNullOrEmpty(typed))
            return null;
        return WellKnownPrincipals.FirstOrDefault(p =>
            string.Equals(p.Sid, typed, StringComparison.OrdinalIgnoreCase)
            || (p.Name.Contains('\\') && string.Equals(p.Name, typed, StringComparison.OrdinalIgnoreCase)));
    }

    /// <summary>The listed Windows principal whose SID <paramref name="sid"/> is, in any form, or null.</summary>
    internal static WellKnownPrincipal? WellKnownBySid(string? sid) =>
        ProtectedPrincipalIdEntry.CanonicalSid(sid) is { } canonical
            ? WellKnownPrincipals.FirstOrDefault(p => string.Equals(p.Sid, canonical, StringComparison.OrdinalIgnoreCase))
            : null;

    /// <summary>
    /// Why a binding of <paramref name="typed"/> is refused when the object it found - by <paramref name="boundSid"/>, its
    /// SID - is a listed Windows principal the text does not name by its SID or its full name: what the text resolved to,
    /// and how to type that principal deliberately. Null for every other binding, and for text that names one itself.
    /// </summary>
    internal static string? WindowsPrincipalSelectedBy(string typed, string? boundSid) =>
        WellKnown(typed) is null && WellKnownBySid(boundSid) is { } principal
            ? $"'{typed.Trim()}' resolved to the Windows principal {principal.Name} ({principal.Sid}), not to an account, and a "
              + $"name that does not spell such a principal never selects one: to name it deliberately, type its SID ({principal.Sid})"
              + (principal.Name.Contains('\\') ? $" or its full name ({principal.Name})" : "")
            : null;

    /// <summary>
    /// What a refusal of a grantee that was bound to no one adds when the text typed is a well-known principal's name
    /// without its authority half (or its whole name, for one that has none): how to type the principal instead.
    /// Empty for any other text. What it says is what holds for the operation: on-premises, how to type the principal and,
    /// for a grant, that Prevent Self-Grant refuses one when it is on; in Exchange Online, that no recipient stands for
    /// such a principal there; where the side is not known, both.
    /// </summary>
    /// <param name="onPremises">The side the change is written on: true on-premises, false Exchange Online, null not known.</param>
    /// <param name="grant">Whether the change is a grant, which Prevent Self-Grant reads; a removal is not.</param>
    internal static string WellKnownSpellingHint(string? grantee, bool? onPremises = true, bool grant = true)
    {
        var typed = grantee?.Trim();
        if (string.IsNullOrEmpty(typed))
            return "";
        var principal = WellKnownPrincipals.FirstOrDefault(p =>
            string.Equals(p.Name[(p.Name.IndexOf('\\') + 1)..], typed, StringComparison.OrdinalIgnoreCase));
        if (principal is null)
            return "";

        if (onPremises == false)
            return $" Exchange Online holds no recipient for the Windows principal {principal.Name}: one can be named only on a mailbox that lives on-premises.";
        var typeIt = $" To name the Windows principal {principal.Name} rather than an account, type its SID ({principal.Sid})"
            + (principal.Name.Contains('\\') ? $" or its full name ({principal.Name})" : "");
        var where = onPremises is null ? ", on a mailbox that lives on-premises (Exchange Online holds no recipient for one)" : "";
        return typeIt + where + (grant ? "; with Prevent Self-Grant on, a grant to it is refused." : ".");
    }

    /// <summary>What a removal's refusal adds when its grantee could not be found: the entry can be named by its SID.</summary>
    internal const string RemovalBySidHint =
        "To remove an entry whose holder cannot be found - a deleted account, an account of another forest - type the entry's SID, as the mailbox shows it (a calendar entry may also be typed as its folder shows it, NT User:S-1-5-21-...).";

    /// <summary>Why no account was bound, for an on-premises change handed no binding of its grantee at all.</summary>
    internal const string GranteeNotBoundForThisChange = "none was bound for this change";

    /// <summary>
    /// What an on-premises command names a grantee by, or the refusal when there is nothing to name them by: the
    /// objectGUID of the account bound for the change (<see cref="PermissionValidator.BindGranteeInForestAsync"/>) - or,
    /// for a removal typed as a SID, that SID (<see cref="TypedSid"/>); for a well-known principal, its SID when it was
    /// typed by it, its own full name otherwise (<see cref="WellKnown"/>). Never a name the text was resolved from. Asked before a credential is fetched or a session opened.
    /// </summary>
    /// <param name="rights">What is being written, as the refusal says it: "Full Access", "a calendar permission".</param>
    internal static (string? Identity, string? Refusal) OnPremGranteeIdentity(string target, string user, string rights, OnPremGrantee? bound, bool removal)
    {
        // A principal typed by its SID is named by that SID, which is the same on every domain whatever its account is
        // called there; one typed by its full name is named by that name. ASSUMPTION, unverified (no live call): that the
        // on-premises -User of the MailboxPermission, ADPermission and MailboxFolderPermission commands takes a SID.
        if (WellKnown(user) is { } wellKnown)
            return (string.Equals(user.Trim(), wellKnown.Sid, StringComparison.OrdinalIgnoreCase) ? wellKnown.Sid : wellKnown.Name, null);
        if (removal && TypedSid(user) is { } sid)
            return (sid, null);
        if (!string.IsNullOrWhiteSpace(bound?.DirectoryObjectGuid))
            return (bound.DirectoryObjectGuid, null);

        var problem = bound is null ? GranteeNotBoundForThisChange
            : bound.Problem ?? $"'{user}' has none (Exchange Online reports it as not directory-synced)";
        return (null, OnPremGranteeNotBound(target, rights, problem, removal) + (bound?.SelectedAWindowsPrincipal == true ? "" : WellKnownSpellingHint(user, onPremises: true, grant: !removal)));
    }

    /// <summary>The refusal of an on-premises change whose grantee was bound to no one on-premises account. Nothing is written.</summary>
    internal static string OnPremGranteeNotBound(string target, string rights, string problem, bool removal = false) =>
        $"Refused: '{target}' lives on-premises, where {rights} can be written only for a grantee's on-premises account, and "
        + $"{problem.Trim().TrimEnd('.')}. {NothingWritten}{(removal ? " " + RemovalBySidHint : "")}";

    // -------------------------------------------------------------------------
    // On-Prem connection
    // -------------------------------------------------------------------------

    // virtual: a test seam so the on-prem writes can be driven against an in-process runspace
    // (aud-a2d) - the override defines the remote session and the cmdlets locally. No behaviour change.
    // kd-58 E7: the caller's token is looked at before each attempt, and the pause between attempts waits on it - a cancel
    // lands between attempts, never inside one: New-PSSession, once sent, runs to its end (its open timeout, ten seconds).
    // None, the default, connects as before.
    protected virtual void ConnectOnPrem(PowerShell ps, string username, string password, string domain, int maxRetries = 3, CancellationToken cancellationToken = default)
    {
        var credential = VaultCredential.ToPSCredential(username, password, domain);

        for (int attempt = 1; attempt <= maxRetries; attempt++)
        {
            cancellationToken.ThrowIfCancellationRequested(); // kd-58 E7: before each attempt
            try
            {
                ps.Commands.Clear();
                ps.Streams.Error.Clear();

                ps.AddScript("New-PSSessionOption -OperationTimeout 15000 -OpenTimeout 10000");
                var optResult = ps.Invoke();
                ps.Commands.Clear();
                var sessionOpt = optResult.FirstOrDefault()?.BaseObject;

                ps.AddCommand("New-PSSession")
                  .AddParameter("ConfigurationName", "Microsoft.Exchange")
                  .AddParameter("ConnectionUri", _onPremServerUri)
                  .AddParameter("Authentication", "Kerberos")
                  .AddParameter("Credential", credential)
                  .AddParameter("ErrorAction", "Stop");
                if (sessionOpt != null)
                    ps.AddParameter("SessionOption", sessionOpt);
                var sessions = Invoke(ps);
                var session = sessions.FirstOrDefault()
                    ?? throw new InvalidOperationException("New-PSSession returned no session object");

                ps.Runspace.SessionStateProxy.SetVariable("onpremSession", session.BaseObject);
                _logger.LogInformation("Connected to on-prem Exchange at {Uri} (attempt {Attempt})", _onPremServerUri, attempt);
                _operationTrace?.Step("OnPremConnected", backend: "OnPremExchange", details: new Dictionary<string, object?> { ["uri"] = _onPremServerUri, ["attempt"] = attempt });
                return;
            }
            catch (Exception ex) when (attempt < maxRetries)
            {
                _logger.LogWarning(ex, "On-prem connection attempt {Attempt}/{Max} failed, retrying", attempt, maxRetries);
                _operationTrace?.Step("OnPremConnectionRetry", "Warning", backend: "OnPremExchange", details: new Dictionary<string, object?> { ["attempt"] = attempt, ["maxRetries"] = maxRetries });
                // kd-58 E7: the pause waits on the caller's token, so a cancel ends it at once; Thread.Sleep held it to its end.
                // With no token the handle is never set and the pause is the same two seconds per attempt.
                if (cancellationToken.WaitHandle.WaitOne(2000 * attempt))
                    cancellationToken.ThrowIfCancellationRequested();
            }
        }

        throw new InvalidOperationException($"Failed to connect to on-prem Exchange at {_onPremServerUri} after {maxRetries} attempts");
    }

    // virtual: the same test seam as ConnectOnPrem (aud-a2d). No behaviour change. kd-37: the caller's token goes on to the vault,
    // which throws when it is cancelled; a request that times out with nobody cancelling is still no credential (kd-14's rule).
    protected virtual async Task<(string username, string password, string domain)?> GetModuleCredentialsAsync(string purpose, CancellationToken cancellationToken = default)
    {
        if (_moduleCredentials is null || string.IsNullOrWhiteSpace(_moduleId))
        {
            _logger.LogError("Cannot retrieve credentials for {Purpose}: service has no module credential context", purpose);
            return null;
        }

        return await _moduleCredentials.GetCredentialsAsync(_moduleId, purpose, cancellationToken);
    }

    // -------------------------------------------------------------------------
    // On-Prem queries (shared by multiple services)
    // -------------------------------------------------------------------------

    // aud-a23k, aud-a23o. A mailbox's size and its archive's, each with why it could not be read when it could not; a size
    // with a reason is never shown as a number, summed, or held against a quota. Both size reads return it: Exchange Online's,
    // for a move back on-premises (MigrationService), and on-premises Exchange's, for the quota a move to Exchange Online is
    // checked against and for Recipient Lookup (GetOnPremMailboxSizeAsync).
    protected internal sealed record MailboxSizes(double MailboxGB, string? MailboxUnreadable, double ArchiveGB, string? ArchiveUnreadable)
    {
        // aud-a23o. Neither size could be read, for one reason: a read that could not be made at all.
        internal static MailboxSizes Unreadable(string reason) => new(0, reason, 0, reason);

        // aud-a68. The archive read answered with a row: there is an archive, its size read or not. Exchange's not-found and
        // an empty archive are both 0 GB with no marker, so the size cannot say it. Set by the on-premises read, for Recipient
        // Lookup; false when Exchange said there is none, when that read failed or answered nothing, and from the Exchange
        // Online size read (MigrationService), which does not set it - nothing that reads its result asks.
        internal bool ArchiveFound { get; init; }

        // aud-a23o. What could not be read and why, as one clause ("the on-premises mailbox size could not be read: ..."), or
        // null when both were read; one reason for both sizes is said once.
        internal string? UnreadableReason(string where) => (MailboxUnreadable, ArchiveUnreadable) switch
        {
            (null, null) => null,
            (string mailbox, string archive) when mailbox == archive => $"the {where} mailbox and archive sizes could not be read: {mailbox}",
            (string mailbox, null) => $"the {where} mailbox size could not be read: {mailbox}",
            (null, string archive) => $"the {where} archive size could not be read: {archive}",
            (string mailbox, string archive) => $"the {where} mailbox size could not be read: {mailbox}; the {where} archive size could not be read: {archive}",
        };
    }

    // aud-a23k. A size as reported, or why it is not one: no row, no TotalItemSize, or one ParseSizeToGB cannot read.
    // aud-a23o: moved here from MigrationService; both size reads use it.
    protected static (double gb, string? unreadable) ReadSize(Collection<PSObject> stats, string noRow)
    {
        var row = stats.FirstOrDefault();
        if (row is null)
            return (0, noRow);

        var reported = row.Properties["TotalItemSize"]?.Value?.ToString();
        if (string.IsNullOrWhiteSpace(reported))
            return (0, "Exchange reported no TotalItemSize");

        return ParseSizeToGB(reported) is { } gb
            ? (gb, null)
            : (0, $"the reported TotalItemSize '{reported}' is not a size this app can read");
    }

    // aud-a23o. The sizes a move to Exchange Online is checked against, each read or with why it was not - never 0. It read a
    // TotalItemSize it could not parse as 0 (ParseExchangeSize's "?? 0", now gone) and any failure of the archive read as no
    // archive, so the quota check could pass a mailbox whose size was never read; and it returned null for every other
    // failure, which its callers filed under a cause they guessed. Exchange's own not-found for the archive, read from the
    // error's structure or its sentence (IsNotFound, kd-89), is no archive; no row, or a size that does not parse, is a
    // marker. Neither read's catch takes a cancellation. ASSUMPTION, unverified (no live call): on-premises Exchange reports
    // a mailbox with no archive, through remoting, in a shape IsNotFound reads; if not, the check of such a mailbox is
    // Undetermined - visible, never a guess, and one dev check of that error record settles it.
    // kd-37: the token for its credential read. kd-58 E7: and for the server's queue, the session's runspace, each connect
    // attempt and the gaps between the reads; a read already sent finishes, and the session is still removed, with no token.
    protected async Task<MailboxSizes> GetOnPremMailboxSizeAsync(string emailAddress, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrEmpty(_onPremServerUri))
        {
            _logger.LogError("OnPremExchange:ServerUri is not configured - cannot check mailbox size");
            return MailboxSizes.Unreadable(OnPremNotConfigured);
        }

        _operationTrace?.Step("OnPremMailboxSizeRequested", backend: "OnPremExchange", target: emailAddress);
        var creds = await GetModuleCredentialsAsync("on-prem mailbox size check", cancellationToken);
        if (creds is null)
        {
            _logger.LogError("Cannot connect to on-prem Exchange: failed to retrieve credentials from Delinea");
            _operationTrace?.Step("OnPremMailboxSizeRequested", "Failed", backend: "OnPremExchange", target: emailAddress, details: new Dictionary<string, object?> { ["reason"] = "Credentials unavailable" });
            return MailboxSizes.Unreadable(OnPremCredentialsUnavailable);
        }

        return await ThrottledAsync(() => Task.Run(() =>
        {
            using var runspace = OpenOnPremRunspace(cancellationToken); // kd-58 E7
            using var ps = PowerShell.Create();
            ps.Runspace = runspace;

            try
            {
                ConnectOnPrem(ps, creds.Value.username, creds.Value.password, creds.Value.domain, cancellationToken: cancellationToken);
                var session = ps.Runspace.SessionStateProxy.GetVariable("onpremSession");
                cancellationToken.ThrowIfCancellationRequested(); // kd-58 E7: connected, before the first read

                double mailboxGB = 0;
                string? mailboxUnreadable;
                try
                {
                    AddOnPremRead(ps, session, "Get-MailboxStatistics -Identity $Identity -ErrorAction Stop | Select-Object TotalItemSize", emailAddress);
                    (mailboxGB, mailboxUnreadable) = ReadSize(Invoke(ps), "on-premises Exchange returned no mailbox statistics");
                }
                catch (Exception ex) when (!IsCancellation(ex))
                {
                    mailboxUnreadable = $"Get-MailboxStatistics failed: {ResolveFailure(ex).primary.TrimEnd('.')}";
                }

                _logger.LogInformation("On-prem mailbox size for {Email}: {Size}", emailAddress, mailboxUnreadable ?? $"{mailboxGB} GB");
                cancellationToken.ThrowIfCancellationRequested(); // kd-58 E7: between the reads

                double archiveGB = 0;
                string? archiveUnreadable = null;
                var archiveFound = false;
                try
                {
                    AddOnPremRead(ps, session, "Get-MailboxStatistics -Identity $Identity -Archive -ErrorAction Stop | Select-Object TotalItemSize", emailAddress);
                    var archiveStats = Invoke(ps);
                    archiveFound = archiveStats.FirstOrDefault() is not null;
                    (archiveGB, archiveUnreadable) = ReadSize(archiveStats, "on-premises Exchange returned no archive statistics");
                    _logger.LogInformation("On-prem archive size for {Email}: {Size}", emailAddress, archiveUnreadable ?? $"{archiveGB} GB");
                }
                catch (Exception ex) when (IsNotFound(ex, emailAddress)) // kd-89: about the mailbox asked for
                {
                    _logger.LogInformation("No archive mailbox found for {Email}", emailAddress);
                }
                catch (Exception ex) when (!IsCancellation(ex))
                {
                    archiveUnreadable = $"Get-MailboxStatistics -Archive failed: {ResolveFailure(ex).primary.TrimEnd('.')}";
                }

                return new MailboxSizes(mailboxGB, mailboxUnreadable, archiveGB, archiveUnreadable) { ArchiveFound = archiveFound };
            }
            catch (Exception ex) when (!IsCancellation(ex))
            {
                _logger.LogError(ex, "Failed to get on-prem mailbox size for {Email}", emailAddress);
                return MailboxSizes.Unreadable(ResolveFailure(ex).primary.TrimEnd('.'));
            }
            finally
            {
                try
                {
                    ps.Commands.Clear();
                    var session = ps.Runspace.SessionStateProxy.GetVariable("onpremSession");
                    if (session != null)
                    {
                        ps.AddCommand("Remove-PSSession").AddParameter("Session", session);
                        ps.Invoke();
                    }
                }
                catch { }
            }
        }), _onPremThrottle, cancellationToken);
    }

    // aud-a23o. One read in the on-premises session: -ErrorAction Stop on the remote command and on Invoke-Command, so a
    // remote failure throws here with its record - category, reason, FullyQualifiedErrorId - for IsNotFound to read, where it
    // reached the local error stream as text, or, under SilentlyContinue, not at all.
    protected static void AddOnPremRead(PowerShell ps, object? session, string command, string identity) =>
        AddOnPremRead(ps, session, $"param($Identity) {command}", new object?[] { identity });

    // The same read for a command that takes more than the identity: a script of one pipeline that names its own
    // parameters, the identity first, and their values in that order.
    protected static void AddOnPremRead(PowerShell ps, object? session, string script, object?[] arguments) =>
        ps.AddCommand("Invoke-Command")
          .AddParameter("Session", session)
          .AddParameter("ScriptBlock", ScriptBlock.Create(script))
          .AddParameter("ArgumentList", arguments)
          .AddParameter("ErrorAction", "Stop");

    // One write in the on-premises session: a script of one pipeline, its values passed as arguments, so it converts to a
    // single command for the no-language endpoint. The script carries its own -ErrorAction Stop; Invoke-Command takes
    // none, so a remote failure and a session that breaks once the command is sent both reach the local error stream,
    // where the invoke helpers read which of the two it was.
    protected static void AddOnPremWrite(PowerShell ps, object? session, string script, params object[] arguments) =>
        ps.AddCommand("Invoke-Command")
          .AddParameter("Session", session)
          .AddParameter("ScriptBlock", ScriptBlock.Create(script))
          .AddParameter("ArgumentList", arguments);

    // aud-a23o. Where a mailbox is, or why that could not be told: a cloud read that fails is reported as such, not as "no
    // cloud mailbox" - under Ignore it was, and on-premises was then asked about a mailbox Exchange Online had not answered
    // for. "Unknown" means both sides answered that they hold no such mailbox.
    public async Task<string> GetMailboxLocationAsync(string identity, CancellationToken cancellationToken = default) // kd-37: the token for the on-premises read's credential fetch; kd-58: and for the Exchange Online read (A2) and the rest of the on-premises read (A3)
    {
        bool inTheCloud;
        try
        {
            inTheCloud = await HasCloudMailboxAsync(identity, cancellationToken);
        }
        catch (Exception ex) when (!IsCancellation(ex))
        {
            throw new InvalidOperationException($"Exchange Online could not be asked: {ResolveFailure(ex).primary.TrimEnd('.')}", ex);
        }

        if (inTheCloud)
            return "Cloud";

        return await GetOnPremMailboxLocationAsync(identity, cancellationToken) ?? "Unknown";
    }

    // aud-a23o. What a page refuses with when the location read fails, before any write. On the two permissions pages it
    // reached the handler's catch, "Operation may have succeeded but audit logging failed", which says of a read that a write
    // may have happened. aud-a70 (5): the pages record it, and it ends as their other refusals before a write end.
    internal static string LocationReadFailure(string target, Exception ex, string tail = NothingWritten) =>
        $"Could not determine mailbox location for {target}: {ResolveFailure(ex).primary.TrimEnd('.')}. {tail}";

    /// <summary>How a refusal before a write ends; a refusal before a read ends in its caller's own words.</summary>
    internal const string NothingWritten = "Nothing was written.";

    /// <summary>
    /// Where the validated mailbox lives, asked by its GUID so the location decides the path for
    /// the mailbox that will be written, not for whatever the typed string resolves to (aud-a2d).
    /// No mailbox is "Unknown", which every caller refuses.
    /// </summary>
    /// <param name="cancellationToken">
    /// kd-81. The caller's token, handed to the string form, which gives it to the Exchange Online read - its wait for a pool
    /// connection, and before its one command (kd-58 A2) - and to the on-premises read: its credential fetch (kd-37's seam), its
    /// wait for the server, its session's runspace, each connect attempt and the gap between its reads (kd-58 A3). A command
    /// already sent finishes first. A caller that passes none reads as before.
    /// </param>
    public virtual Task<string> GetMailboxLocationAsync(ValidatedMailbox? mailbox, CancellationToken cancellationToken = default) =>
        mailbox is null ? Task.FromResult("Unknown") : GetMailboxLocationAsync(mailbox.Identity, cancellationToken);

    /// <summary>What a change is refused with when neither side holds the mailbox. Nothing is written.</summary>
    internal static string LocationUnknown(string target, string tail = NothingWritten) =>
        $"Could not determine mailbox location for {target}. No cloud mailbox, on-prem mailbox, or on-prem remote mailbox was found. {tail}";

    /// <summary>
    /// The <c>refusedAt</c> of a CSV row refused at its location read, and of one whose check validated no mailbox to
    /// write to.
    /// </summary>
    internal const string LocationRefusalStep = "MailboxLocation";
    internal const string MailboxIdentityRefusalStep = "MailboxIdentity";

    /// <summary>
    /// Where one CSV row is written, or why it is not: <see cref="OnPrem"/> for a mailbox that lives on-premises, and a
    /// <see cref="Refusal"/> - with the step that refused - when the row may not go on.
    /// </summary>
    protected internal readonly record struct CsvRowRoute(bool OnPrem, string? Refusal = null, string? RefusedAt = null);

    /// <summary>
    /// The module's permission as a CSV run asks it: once before each row is written, on either side. Fail closed - a run
    /// handed no ask, an ask that throws and one that does not answer in time refuse. The first refusal stands for the
    /// rest of the run: every later row is refused in the same words, and nothing more is asked or sent.
    /// </summary>
    protected internal sealed class CsvRunPermission
    {
        private readonly Func<Task<string?>>? _ask;
        private readonly WriteAuthority? _authority;
        private readonly bool _typed;
        private readonly ILogger _logger;
        private string? _refusal;

        public CsvRunPermission(Func<Task<string?>>? ask, ILogger logger) => (_ask, _logger) = (ask, logger);

        /// <summary>
        /// The run's permission asked as one write's authority: its own ask is bounded and fail closed, so it is asked as
        /// it is - never inside a second bound - and its typed answer is kept (<see cref="Typed"/>). A time-out of that
        /// ask is a check that could not be made: a refusal of the operator, never of the row's target. None handed
        /// over refuses.
        /// </summary>
        public CsvRunPermission(WriteAuthority? authority, ILogger logger) => (_authority, _typed, _logger) = (authority, true, logger);

        /// <summary>The refusal the run already holds, asking nothing: a row arriving after it is refused at its entry, before anything is looked up for it.</summary>
        internal string? Held => _refusal;

        /// <summary>The typed refusal of an authority's ask; null while none refused, and for a run asked through a delegate.</summary>
        internal WriteRefusal? Typed { get; private set; }

        /// <summary>Null while the operator may still make the change; otherwise the refusal, for this row and every later one.</summary>
        internal async Task<string?> RefusalAsync()
        {
            if (_refusal is not null)
                return _refusal;
            if (_typed)
            {
                Typed = await AuthorizationRecheck.RefusalAsync(_authority, _logger, "a CSV row");
                _refusal = Typed?.Message;
            }
            else
            {
                _refusal = await AuthorizationRecheck.RefusalAsync(_ask, _logger, "a CSV row");
            }
            return _refusal;
        }
    }

    /// <summary>
    /// A caller's re-check asked once: null when the operator may still make the change, otherwise the refusal. A CSV run's
    /// own check (<see cref="CsvRunPermission"/>) is bounded and remembers a refusal for every later row, so it is asked as
    /// it is and its answer is the run's; any other delegate is asked bounded and fail closed.
    /// </summary>
    internal static Task<string?> RefusalOfTheRecheck(Func<Task<string?>> reauthorize, ILogger logger, string write) =>
        reauthorize.Target is CsvRunPermission run ? run.RefusalAsync() : AuthorizationRecheck.RefusalAsync(reauthorize, logger, write);

    /// <summary>
    /// The module's permission asked once more on the thread that issues a write, immediately before its first command -
    /// after the location read, the binding and every wait for a connection, a session or a throttle slot: null when the
    /// write may go, otherwise the refusal, and nothing is sent. Null when the caller handed no re-check.
    /// </summary>
    protected static string? RefusalAtTheCommand(CommandRecheck? recheck) =>
        recheck is null ? null : recheck.AskAsync().GetAwaiter().GetResult() ?? recheck.AtTheCommand();

    /// <summary>
    /// Routes one CSV row as a single change is routed: the module's permission is asked through
    /// <paramref name="permission"/>, whichever side the mailbox lives on, and the validated mailbox's location is read
    /// by the same read. A check that validated no mailbox, a permission refused or not readable, a location that cannot
    /// be read and a mailbox neither side holds each refuse the row: a row is never taken for a cloud mailbox, nor a
    /// permission for held, on a read that failed. Never throws.
    /// </summary>
    protected async Task<CsvRowRoute> RouteCsvRowAsync(string target, ValidatedMailbox? mailbox, CsvRunPermission permission)
    {
        // A row whose check validated no mailbox has nothing a write could be bound to. It is refused in the words every
        // write refuses it in, not as a mailbox that was looked for and not found: no location is read for it.
        if (mailbox is null)
            return new CsvRowRoute(false, ValidatedMailbox.Refusal(target), MailboxIdentityRefusalStep);

        // Asked before anything of the row is sent to Exchange, cloud row and on-premises row alike.
        if (await permission.RefusalAsync() is { } denied)
            return new CsvRowRoute(false, denied, SelfGrantRefusalRecord.AuthorizationRefusalStep);

        string location;
        try
        {
            location = await GetMailboxLocationAsync(mailbox);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "The mailbox location of the CSV row for {Target} could not be read - the row is refused", target);
            return new CsvRowRoute(false, LocationReadFailure(target, ex), LocationRefusalStep);
        }

        if (location == "Cloud")
            return new CsvRowRoute(false);
        return location == "OnPrem"
            ? new CsvRowRoute(true)
            : new CsvRowRoute(false, LocationUnknown(target), LocationRefusalStep);
    }

    /// <summary>
    /// The <c>extra</c> of a CSV row refused before anything was sent: the step that refused and
    /// <c>mutationAttempted</c> false, beside what <paramref name="extra"/> already carries.
    /// </summary>
    protected static Dictionary<string, object?> CsvRowRefusalExtra(Dictionary<string, object?>? extra, string step)
    {
        extra ??= new Dictionary<string, object?>();
        foreach (var (key, value) in SelfGrantRefusalRecord.RefusalExtra(step))
            extra[key] = value;
        return extra;
    }

    /// <summary>
    /// The <c>extra</c> of a change's own record: as <paramref name="extra"/> is, and, when the change was refused before
    /// anything was sent (<see cref="PermissionResult.RefusedBeforeWrite"/>), the step that refused and
    /// <c>mutationAttempted</c> false beside it - single change and CSV row alike.
    /// </summary>
    internal static Dictionary<string, object?>? WithRefusal(Dictionary<string, object?>? extra, PermissionResult result)
    {
        if (result.RecheckRefusal is not { } refusal)
            return result.RefusedBeforeWrite is { } step ? CsvRowRefusalExtra(extra, step) : extra;

        // A refusal of the write's authorization is recorded by what refused, as every module records one - and, when a
        // command of the change was sent before it, as a change that attempted a mutation.
        extra ??= new Dictionary<string, object?>();
        foreach (var (key, value) in refusal.Extra())
            extra[key] = value;
        if (result.SentBeforeTheRefusal)
            extra["mutationAttempted"] = true;
        return extra;
    }

    /// <summary>
    /// The <c>refusedAt</c> of a change refused because its grantee, or its mailbox, was bound to no one identity its
    /// commands can name - none, several, none with a GUID, a lookup that could not be made, a name not of the forest.
    /// </summary>
    internal const string IdentityBindingRefusalStep = "IdentityBinding";

    /// <summary>The <c>refusedAt</c> of an on-premises change refused because the module's on-premises credential could not be had.</summary>
    internal const string OnPremCredentialRefusalStep = "OnPremCredential";

    /// <summary>A change refused at <paramref name="step"/>, before anything was sent: failed, and marked so.</summary>
    internal static PermissionResult RefusedAt(string step, string message) =>
        new() { Success = false, Message = message, RefusedBeforeWrite = step };

    /// <summary>A change its write's authorization re-check refused, before anything more was sent: failed, in the refusal's words.</summary>
    internal static PermissionResult RefusedAtTheRecheck(WriteRefusal refusal) =>
        new() { Success = false, Message = refusal.Message, RefusedBeforeWrite = refusal.RefusedAt, RecheckRefusal = refusal };

    /// <summary>What an on-premises change whose credential could not be had is refused with.</summary>
    internal static PermissionResult OnPremWriteCredentialRefused() =>
        RefusedAt(OnPremCredentialRefusalStep, "Cannot connect to on-prem Exchange: credentials unavailable.");

    /// <summary>
    /// <paramref name="result"/>, marked refused at the binding when <paramref name="refusedAtBinding"/> says the write's
    /// one failure was a binding of its identities (<see cref="BindGranteeByName"/>), before any command was sent.
    /// </summary>
    internal static PermissionResult RefusedAtBindingIf(bool refusedAtBinding, PermissionResult result) =>
        refusedAtBinding && !result.Success && !result.Unconfirmed && result.RefusedBeforeWrite is null
            ? new PermissionResult { Success = false, Message = result.Message, Detail = result.Detail, RefusedBeforeWrite = IdentityBindingRefusalStep } // the errors beside the first kept
            : result;

    // kd-58 A2. The caller's cancel ends the read while it waits for a pool connection, or before Get-Mailbox is sent - never
    // during it (E3, E5) - and leaves as a cancellation. None, the default, reads as before.
    protected async Task<bool> HasCloudMailboxAsync(string identity, CancellationToken cancellationToken = default)
    {
        // Read-only: safe to retry on a dead pooled session.
        return await RunPooledReadAsync((ps, tracker) =>
        {
            // aud-a23o. Stop, not Ignore: under Ignore a read that failed - an error the cmdlet wrote, even a throw - was no
            // rows, "no cloud mailbox". ReadUnlessNotFound keeps Exchange's own "no such object" an answer and rethrows every
            // other failure as it was thrown, so the pool's discard and retry (psl-4) see what they saw before.
            ps.AddCommand("Get-Mailbox")
              .AddParameter("Identity", identity)
              .AddParameter("ErrorAction", "Stop");
            return ReadUnlessNotFound(ps, tracker).Count > 0;
        }, cancellationToken, allowRetry: true);
    }

    // aud-a23o. A side that could not be asked - no server, no credentials, a session or a read that fails - throws, naming
    // why. Each was null, which GetMailboxLocationAsync made "Unknown". Null now only when both reads answered that there is
    // no such recipient.
    private async Task<string?> GetOnPremMailboxLocationAsync(string identity, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(_onPremServerUri))
        {
            _logger.LogWarning("OnPremExchange:ServerUri is not configured; cannot determine on-prem mailbox location for {Identity}", identity);
            throw new InvalidOperationException($"on-premises Exchange could not be asked: {OnPremNotConfigured}");
        }

        var creds = await GetModuleCredentialsAsync("on-prem mailbox location check", cancellationToken);
        if (creds is null)
        {
            _logger.LogError("Cannot determine on-prem mailbox location for {Identity}: failed to retrieve credentials from Delinea", identity);
            throw new InvalidOperationException($"on-premises Exchange could not be asked: {OnPremCredentialsUnavailable}");
        }

        // kd-58 E7: the token for the server's queue, the session's runspace, each connect attempt and the gaps between the
        // reads; a read already sent finishes, and the session is still removed, with no token.
        return await ThrottledAsync(() => Task.Run(() =>
        {
            using var runspace = OpenOnPremRunspace(cancellationToken);
            using var ps = PowerShell.Create();
            ps.Runspace = runspace;

            try
            {
                ConnectOnPrem(ps, creds.Value.username, creds.Value.password, creds.Value.domain, cancellationToken: cancellationToken);
                var session = ps.Runspace.SessionStateProxy.GetVariable("onpremSession");

                cancellationToken.ThrowIfCancellationRequested(); // kd-58 E7: connected, before the first read
                if (OnPremRecipientExists(ps, session, "Get-Mailbox", identity))
                    return "OnPrem";

                cancellationToken.ThrowIfCancellationRequested(); // kd-58 E7: between the reads
                if (OnPremRecipientExists(ps, session, "Get-RemoteMailbox", identity))
                    return "Cloud";

                return null;
            }
            catch (Exception ex) when (!IsCancellation(ex))
            {
                _logger.LogError(ex, "Failed to determine on-prem mailbox location for {Identity}", identity);
                throw new InvalidOperationException($"on-premises Exchange could not be asked: {ResolveFailure(ex).primary.TrimEnd('.')}", ex);
            }
            finally
            {
                RemoveOnPremSession(ps);
            }
        }), _onPremThrottle, cancellationToken);
    }

    // aud-a23o. Stop, not SilentlyContinue, which made a read that failed "no such recipient": Exchange's not-found, by
    // structure or by its sentence naming the identity (kd-89), is the answer, and any other failure is "<cmdlet> failed:
    // <reason>". No session is no answer either; it was "no recipient".
    protected static bool OnPremRecipientExists(PowerShell ps, object? session, string commandName, string identity)
    {
        if (session is null)
            throw new InvalidOperationException($"{commandName} failed: there is no on-premises Exchange session to run it in");

        AddOnPremRead(ps, session, $"{commandName} -Identity $Identity -ErrorAction Stop | Select-Object -First 1 Identity", identity);
        try
        {
            return ReadUnlessNotFound(ps, new ConnectionErrorTracker()).Count > 0;
        }
        catch (Exception ex) when (!IsCancellation(ex))
        {
            throw new InvalidOperationException($"{commandName} failed: {ResolveFailure(ex).primary.TrimEnd('.')}", ex);
        }
    }

    protected static void RemoveOnPremSession(PowerShell ps)
    {
        try
        {
            ps.Commands.Clear();
            var session = ps.Runspace.SessionStateProxy.GetVariable("onpremSession");
            if (session != null)
            {
                ps.AddCommand("Remove-PSSession").AddParameter("Session", session);
                ps.Invoke();
            }
        }
        catch { }
    }

    // -------------------------------------------------------------------------
    // Calendar helper
    // -------------------------------------------------------------------------

    protected string GetCalendarFolderName(PowerShell ps, string mailbox)
    {
        ps.AddCommand("Get-MailboxFolderStatistics")
          .AddParameter("Identity", mailbox)
          .AddParameter("FolderScope", "Calendar")
          .AddParameter("ErrorAction", "Stop");

        var result = Invoke(ps);
        var folder = result.FirstOrDefault();

        if (folder is null)
            throw new InvalidOperationException($"No calendar folder found for {mailbox}");

        var rawFolderPath = folder.Properties["FolderPath"]?.Value?.ToString();
        _logger.LogInformation("Calendar folder lookup for {Mailbox}: raw FolderPath = '{RawPath}'", mailbox, rawFolderPath ?? "<null>");

        // Composition lives in CalendarFolderIdentity so it is testable without Exchange: a wrong
        // identity does not fail, it targets a different folder.
        var fullPath = CalendarFolderIdentity.Build(mailbox, rawFolderPath);
        _logger.LogInformation("Constructed calendar identity: '{FullPath}'", fullPath);
        return fullPath;
    }

    // -------------------------------------------------------------------------
    // Parse helpers
    // -------------------------------------------------------------------------

    public static double? ParseSizeToGB(string? sizeString)
    {
        if (string.IsNullOrWhiteSpace(sizeString)) return null;

        // Exchange returns sizes like "1.234 GB (1,234,567,890 bytes)" or "500.1 MB (524,396,544 bytes)"
        // Try parenthesized bytes first (most reliable)
        var parenMatch = System.Text.RegularExpressions.Regex.Match(sizeString, @"\(([\d,]+)\s+bytes\)");
        if (parenMatch.Success && long.TryParse(parenMatch.Groups[1].Value.Replace(",", ""), out var parenBytes))
            return Math.Round(parenBytes / 1073741824.0, 2);

        // Bare bytes format: "1,234,567 bytes"
        var bareMatch = System.Text.RegularExpressions.Regex.Match(sizeString, @"^([\d,]+)\s*bytes$");
        if (bareMatch.Success && long.TryParse(bareMatch.Groups[1].Value.Replace(",", ""), out var bareBytes))
            return Math.Round(bareBytes / 1073741824.0, 2);

        // Human-readable GB: "1.234 GB"
        var gbMatch = System.Text.RegularExpressions.Regex.Match(sizeString, @"([\d.]+)\s*GB", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
        if (gbMatch.Success && double.TryParse(gbMatch.Groups[1].Value, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var gb))
            return Math.Round(gb, 2);

        // Human-readable MB: "500.1 MB"
        var mbMatch = System.Text.RegularExpressions.Regex.Match(sizeString, @"([\d.]+)\s*MB", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
        if (mbMatch.Success && double.TryParse(mbMatch.Groups[1].Value, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var mb))
            return Math.Round(mb / 1024.0, 2);

        // Human-readable KB: "512 KB"
        var kbMatch = System.Text.RegularExpressions.Regex.Match(sizeString, @"([\d.]+)\s*KB", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
        if (kbMatch.Success && double.TryParse(kbMatch.Groups[1].Value, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var kb))
            return Math.Round(kb / 1048576.0, 4);

        return null;
    }

    protected static long? ParseLong(object? value)
    {
        if (value is long l) return l;
        if (value is int i) return i;
        if (value != null && long.TryParse(value.ToString(), out var parsed)) return parsed;
        return null;
    }

    protected static bool ParseBool(string? value, string fieldName = "field")
    {
        var trimmed = value?.Trim();
        if (string.Equals(trimmed, "True", StringComparison.OrdinalIgnoreCase))
            return true;
        if (string.Equals(trimmed, "False", StringComparison.OrdinalIgnoreCase))
            return false;
        throw new FormatException($"Invalid value '{value}' for {fieldName}. Use True or False.");
    }

    // -------------------------------------------------------------------------
    // Connection error detection
    // -------------------------------------------------------------------------

    // Single source of truth lives on the pool so PermissionValidator (not a subclass) shares it.
    protected static bool IsConnectionError(Exception? ex) => ExoConnectionPool.IsConnectionError(ex);

    /// <summary>
    /// aud-a70 (14). A PowerShell remoting transport failure in <paramref name="ex"/> or an exception it wraps: the session to
    /// on-premises Exchange broke, whatever its words - its messages ("Processing data from remote server ... failed") carry
    /// none of the ones <see cref="IsConnectionError"/> reads.
    /// </summary>
    internal static bool IsTransportFailure(Exception? ex)
    {
        for (var depth = 0; ex is not null && depth < 16; depth++, ex = ex.InnerException)
        {
            if (ex is System.Management.Automation.Remoting.PSRemotingTransportException)
                return true;
        }

        return false;
    }

    // -------------------------------------------------------------------------
    // What became of a command that failed once it was sent
    // -------------------------------------------------------------------------

    // Three questions are asked of a failed command, and they are kept apart. Whether its SESSION is dead or suspect, so
    // the pooled connection is discarded: IsConnectionError's words and IsTransportFailure, above. Whether the command
    // provably never ran, so the pool may run it once more: ExoConnectionPool.IsRetriablePrecheckError, the only retry.
    // And whether its ANSWER was lost, so that a write may have taken: the pieces below, read from the error's structure
    // and never from its words. A lost answer is no reason to send a command again, and nothing below reaches the pool.

    /// <summary>
    /// Whether <paramref name="ex"/>, or anything it carries, shows that no answer came back: the transport failed once the
    /// command was sent. Read from the types in the whole failure - what it wraps, an <see cref="AggregateException"/>'s
    /// parts and the exception of each error record on the way - never from a message. A request that failed in transit
    /// (<see cref="HttpRequestException"/>, <see cref="System.Net.WebException"/>, <see cref="System.Net.Sockets.SocketException"/>,
    /// <see cref="IOException"/>); a timeout (<see cref="TimeoutException"/>); a cancellation nobody here asked for - an
    /// HTTP client's own timeout is a <see cref="TaskCanceledException"/>; and a PowerShell remoting transport failure,
    /// the session to on-premises Exchange breaking. Not the <see cref="IOException"/>s of the file system - a file, a
    /// directory or a drive that is not there, a file that could not be loaded - which a module that fails to load
    /// throws: no request was in flight.
    /// </summary>
    /// <param name="callerCancellation">
    /// The caller's own token; none when it has none. A cancellation of that token - cancelled, and the one the throw
    /// names (<see cref="ExoConnectionPool.IsCancellationOf"/>) - is the caller's cancel, which has its own handling: it
    /// is never a lost answer. Every other cancellation is.
    /// </param>
    internal static bool IsAnswerLost(Exception? ex, CancellationToken callerCancellation)
    {
        foreach (var cause in Causes(ex))
        {
            // What an invoke helper threw once it had read a lost answer in the error stream's records, now cleared.
            if (cause.Data.Contains(AnswerLostDataKey))
                return true;

            if (cause is OperationCanceledException cancellation)
            {
                if (!ExoConnectionPool.IsCancellationOf(cancellation, callerCancellation))
                    return true;
            }
            else if (cause is HttpRequestException
                or System.Net.WebException
                or System.Net.Sockets.SocketException
                or TimeoutException
                or System.Management.Automation.Remoting.PSRemotingTransportException
                || cause is IOException and not (FileNotFoundException or FileLoadException or DirectoryNotFoundException
                    or System.IO.DriveNotFoundException or PathTooLongException))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Whether a failure is a refusal: the cmdlet itself, or PowerShell before it ran, judged the request and turned it
    /// down. Read from the error's structure - a refusal may speak of a connection or a session and is a refusal still.
    /// Its words are read for one thing only: the names it quotes, to tell whether a refusal about an object is about
    /// the command's own request. It takes POSITIVE evidence, of one of two kinds; a failure that shows neither is not
    /// answered, and its outcome is unknown.
    /// <list type="bullet">
    /// <item><description>PowerShell could not start the very command that was invoked: a parameter of it could not be
    /// bound, or the session does not have it (<paramref name="invoked"/> names it); or the endpoint's language mode ran
    /// none of the script, by that error's id (<see cref="LanguageModeRefusalId"/>). Nothing was sent.</description></item>
    /// <item><description>An error that came from the far end - the Exchange Online module built it from an error
    /// response (its id carries the response's server, request id and time stamp), or it came back over a remoting
    /// session - AND that names a refusal by the cmdlet: its category (<see cref="ErrorCategory.ObjectNotFound"/>,
    /// <see cref="ErrorCategory.InvalidArgument"/>, <see cref="ErrorCategory.PermissionDenied"/>,
    /// <see cref="ErrorCategory.ResourceExists"/>), or the type of the exception the cmdlet raised - the record's
    /// reason, the failure category in its id ("[FailureCategory=Cmdlet-ManagementObjectNotFoundException]"), or the
    /// class of the server's own exception the module files under <see cref="ServerExceptionDataKey"/> - when that type
    /// is a not-found, a permission entry that is missing or already there, or a parameter that could not be bound or
    /// transformed. A refusal for an object - the four categories, a not-found, a permission entry - counts only when
    /// the object it names is one the command itself sent, or it names none (<see cref="IsAboutTheCommand"/>): a
    /// cmdlet that makes several changes can refuse a later one for something else, after its first change was made.
    /// </description></item>
    /// </list>
    /// </summary>
    /// <remarks>
    /// The response's ids alone are the envelope of ANY error response - a failure at the service's edge after the write
    /// was committed, a timeout between its front and back ends, a throttling answer - and prove no refusal: an error that
    /// carries them and names no refusal by the cmdlet (a transient, service or unrecognised category or type) is
    /// undecided. So is an error that came back over a remoting session and names none: on-premises Exchange reporting a
    /// lost answer of its own - its directory or store call timed out, a transient directory error - or the remoting
    /// client reporting a failed job. A category or type on an error made on THIS side is no evidence either: the
    /// module's proxies are script, and one of their own commands can fail after the response came back.
    /// <para>
    /// ASSUMPTION, unverified (no live call): that a refusal by an Exchange cmdlet carries one of those marks. The one
    /// Exchange Online refusal on record (the not-found in <see cref="IsNotFound"/>'s remarks: no category, the reason
    /// "Exception", an id of the server and request that names no type) carries none, so it reads undecided here: until a refusal is seen to carry its type or
    /// category, a write Exchange Online refused is told as one whose outcome could not be confirmed - visible, and the
    /// operator checks before repeating; never a committed write told as refused. And that each mark cannot follow a
    /// change already made: a cmdlet that makes several changes could refuse a later one.
    /// </para>
    /// </remarks>
    /// <param name="invoked">The names of the commands the failed invoke was asked to run; none when the caller cannot say.</param>
    /// <param name="sent">
    /// What the failed command itself was given - its parameter values, and for an on-premises command the arguments of
    /// its Invoke-Command; none when the caller cannot say. A refusal about an object counts only when it is about one of
    /// these (<see cref="IsAboutTheCommand"/>).
    /// </param>
    internal static bool IsAnsweredError(Exception? ex, IReadOnlyCollection<string>? invoked = null, IReadOnlyCollection<string>? sent = null)
    {
        foreach (var cause in Causes(ex))
        {
            if (NeverStarted(cause, invoked))
                return true;

            // The exception the Exchange Online module built from an error response, naming the server's own exception.
            var server = ServerExceptionClass(cause);
            if (NeverReachedTheCmdlet(server) || (RefusesAnObject(server) && IsAboutTheCommand(sent, null, cause.Message)))
                return true;

            if ((cause as IContainsErrorRecord)?.ErrorRecord is { } record && IsRefusalRecord(record, sent, cause))
                return true;
        }

        return false;
    }

    /// <summary>The key the Exchange Online module files the server's own exception under, on the exception it builds from an error response.</summary>
    internal const string ServerExceptionDataKey = "RemoteException";

    // PowerShell could not start the command the invoke was asked to run - not one a script further down ran, which can
    // fail in the same ways once a response has come back.
    private static bool NeverStarted(Exception cause, IReadOnlyCollection<string>? invoked) =>
        invoked is { Count: > 0 }
        && cause switch
        {
            CommandNotFoundException missing => invoked.Contains(missing.CommandName ?? "", StringComparer.OrdinalIgnoreCase),
            ParameterBindingException unbound => unbound.CommandInvocation?.MyCommand?.Name is { } command
                && invoked.Contains(command, StringComparer.OrdinalIgnoreCase),
            _ => false,
        };

    // The class of the server's own exception, when the exception is the one the Exchange Online module built from an
    // error response: the module files what it deserialised under ServerExceptionDataKey.
    private static string? ServerExceptionClass(Exception cause) =>
        cause.Data[ServerExceptionDataKey] is { } server
            ? PSObject.AsPSObject(server).Properties["ClassName"]?.Value as string
            : null;

    // A refusal, read from one error record - the only place a record's id, category and reason are read for one, for a
    // record on the error stream and for the record of an exception alike (carrier: the exception that carries it).
    // Never the id of an error a throw statement raised from text, which PowerShell makes of the thrown text: an id is
    // read only from a record a command wrote - thrown under Stop, or written and rethrown, as it was.
    // Then either the endpoint's language mode ran none of the script, by that error's own id; or the error came from
    // the far end AND names a refusal by the cmdlet. One that names an object must be about the command's own request.
    private static bool IsRefusalRecord(ErrorRecord record, IReadOnlyCollection<string>? sent = null, Exception? carrier = null)
    {
        var id = record.FullyQualifiedErrorId ?? "";
        if (IsTheTextItself(id, record.Exception?.Message) || IsTheTextItself(id, carrier?.Message))
            return false;

        var types = Identifiers(id).Append(record.CategoryInfo.Reason).ToList();
        if (types.Contains(LanguageModeRefusalId, StringComparer.Ordinal))
            return true;
        if (!(record is RemotingErrorRecord || record.Exception is RemoteException || ExchangeResponseIds.IsMatch(id)))
            return false;
        if (types.Any(NeverReachedTheCmdlet))
            return true;

        return (RefusalCategories.Contains(record.CategoryInfo.Category) || types.Any(RefusesAnObject))
            && IsAboutTheCommand(sent, record.CategoryInfo.TargetName, record.ErrorDetails?.Message, record.Exception?.Message);
    }

    // An id that is the error's own text: what PowerShell gives an error a throw statement raised from text - alone, or
    // followed by a comma and the name of the command that wrote the record on.
    private static bool IsTheTextItself(string id, string? text) =>
        !string.IsNullOrEmpty(text)
        && (string.Equals(id, text, StringComparison.Ordinal) || id.StartsWith(text + ",", StringComparison.Ordinal));

    /// <summary>
    /// The id of the error a no-language endpoint raises when it is sent script text: it parsed the script and ran none
    /// of it. PowerShell's own id for it (probed on this SDK by LostAnswerRuleTests); its words are not read here.
    /// </summary>
    internal const string LanguageModeRefusalId = "ScriptsNotAllowed";

    // Whether a refusal that names an object is about the command's own request: what it names - its target, and every
    // name it quotes - includes something the command itself sent, or it names nothing at all. A refusal that names only
    // something else may be a later step's, after the command's own change was made: it decides nothing. With no word
    // of what was sent, there is nothing to hold the names against.
    private static bool IsAboutTheCommand(IReadOnlyCollection<string>? sent, string? target, params string?[] words)
    {
        if (sent is not { Count: > 0 })
            return true;

        var named = words.Where(text => !string.IsNullOrEmpty(text))
            .SelectMany(text => QuotedName.Matches(StraightQuotes(text!)).Select(match => match.Groups[1].Value))
            .Append(target ?? "")
            .Select(name => name.Trim())
            .Where(name => name.Length > 0)
            .ToList();
        return named.Count == 0 || named.Any(name => sent.Contains(name, StringComparer.OrdinalIgnoreCase));
    }

    // Typographic quotes as the plain ones, so a name quoted either way is read as quoted. Nothing else about a name is
    // made alike: an alias is not an address, and a refusal that names the object otherwise than the command did
    // decides nothing.
    private static string StraightQuotes(string text) =>
        text.Replace((char)0x2018, '\'').Replace((char)0x2019, '\'').Replace((char)0x201C, '"').Replace((char)0x201D, '"');

    // A name in quotes: 'X' or "X", the opening quote not inside a word - the apostrophe of "couldn't" opens nothing.
    private static readonly Regex QuotedName =
        new(@"(?<![A-Za-z0-9])['""]([^'""\r\n]{1,512})['""](?![A-Za-z0-9])", RegexOptions.CultureInvariant);

    // The identifiers of a response, which the Exchange Online module puts in front of the id of the error it builds from
    // one ("[Server=...,RequestId=...,TimeStamp=...]") and remoting's ids carry too, with "[FailureCategory=...]". They say
    // where an error came from - not that it is a refusal.
    private static readonly Regex ExchangeResponseIds =
        new(@"\[[^\]]*\b(?:Server|RequestId|TimeStamp|FailureCategory)=", RegexOptions.CultureInvariant);

    // The categories a cmdlet files a refusal of the request itself under: an object it was asked about is not there, an
    // argument is not valid, the caller may not do it, what was to be made is already there. Never a category of a
    // failure in carrying the request out (a read or write error, a timeout, a resource that is busy or unavailable, an
    // operation that is not valid now) and never NotSpecified.
    private static readonly ErrorCategory[] RefusalCategories =
        [ErrorCategory.ObjectNotFound, ErrorCategory.InvalidArgument, ErrorCategory.PermissionDenied, ErrorCategory.ResourceExists];

    // The exception types that are a refusal of the request itself, by their name as an error carries it, in two kinds.
    // Every other type - a transient or service failure, one these lists do not know - decides nothing.

    // The request never reached the cmdlet's own work: the far end does not have the command, or could not bind or
    // transform one of its parameters. Nothing of the command ran, whatever the error names.
    private static bool NeverReachedTheCmdlet(string? type)
    {
        var name = SimpleName(type);
        return name is nameof(CommandNotFoundException) or "ParameterTransformationException"
                or "ArgumentTransformationMetadataException" or "ValidationMetadataException"
            || name.StartsWith("ParameterBinding", StringComparison.Ordinal);
    }

    // The cmdlet refused for an object: one it was asked about is not there (as IsNotFound reads one), or a permission
    // entry is missing or already there. A refusal only when the object is the command's own (IsAboutTheCommand).
    private static bool RefusesAnObject(string? type)
    {
        var name = SimpleName(type);
        return (name.EndsWith("NotFoundException", StringComparison.Ordinal) && name != nameof(CommandNotFoundException))
            || name is "UserNotFoundInPermissionEntryException" or "UserAlreadyExistsInPermissionEntryException";
    }

    private static string SimpleName(string? type) => string.IsNullOrEmpty(type) ? "" : type[(type.LastIndexOf('.') + 1)..];

    // Every exception a failure carries, each once: itself, what it wraps, an aggregate's parts, and the exception of each
    // error record on the way - PowerShell hands a cmdlet's error over inside the record of the exception it throws.
    private static IEnumerable<Exception> Causes(Exception? ex)
    {
        if (ex is null)
            yield break;

        var seen = new HashSet<Exception>(ReferenceEqualityComparer.Instance);
        var pending = new Stack<Exception>();
        pending.Push(ex);
        while (pending.Count > 0 && seen.Count < 64)
        {
            var cause = pending.Pop();
            if (!seen.Add(cause))
                continue;

            yield return cause;
            if (cause.InnerException is { } inner)
                pending.Push(inner);
            if (cause is AggregateException aggregate)
            {
                foreach (var part in aggregate.InnerExceptions)
                    pending.Push(part);
            }
            if ((cause as IContainsErrorRecord)?.ErrorRecord?.Exception is { } carried)
                pending.Push(carried);
        }
    }

    private static FailureReading ReadingOf(Exception ex, CancellationToken callerCancellation, IReadOnlyCollection<string>? invoked = null,
        IReadOnlyCollection<string>? sent = null) =>
        IsAnswerLost(ex, callerCancellation) ? FailureReading.AnswerLost
        : IsAnsweredError(ex, invoked, sent) ? FailureReading.Answered
        : FailureReading.Undecided;

    private static FailureReading ReadingOf(ErrorRecord record, CancellationToken callerCancellation, IReadOnlyCollection<string>? invoked,
        IReadOnlyCollection<string>? sent) =>
        IsAnswerLost(record.Exception, callerCancellation) ? FailureReading.AnswerLost
        : IsRefusalRecord(record, sent) || IsAnsweredError(record.Exception, invoked, sent) ? FailureReading.Answered
        : FailureReading.Undecided;

    private static bool IsCallersCancellation(Exception ex, CancellationToken callerCancellation) =>
        callerCancellation.IsCancellationRequested
        && Causes(ex).Any(cause => cause is OperationCanceledException cancellation && ExoConnectionPool.IsCancellationOf(cancellation, callerCancellation));

    /// <summary>
    /// Whether a write command whose invoke failed once it was sent may still have taken. Decided by the failure's
    /// structure (<see cref="FailureReading"/>), never by its words. No answer came back (<see cref="IsAnswerLost"/>): it
    /// may have. Exchange answered with an error (<see cref="IsAnsweredError"/>): it refused the write, and nothing was
    /// written by it. Both, or neither - an error that shows no answer and no failed transport, a call PowerShell flagged
    /// with no error record (<see cref="ErrorNotSurfaced"/>): unknown, so the operator checks before repeating; never
    /// "refused". Never unknown: the pre-flight error that proves no cmdlet ran
    /// (<see cref="ExoConnectionPool.IsRetriablePrecheckError"/>), and the caller's own cancellation - one of the token
    /// its tracker carries. Only a read's tracker carries one: nothing hands a write's invoke its caller's token, so a
    /// cancellation that comes out of a write's invoke is somebody else's - a timeout - and a lost answer.
    /// </summary>
    /// <remarks>
    /// For a command that was SENT: a failure before the send - a check, a connect, a credential - never comes here, and
    /// each caller keeps its own mark of the send.
    /// </remarks>
    /// <param name="ex">What the command's invoke threw.</param>
    /// <param name="tracker">
    /// What that invoke classified, its error stream's records included - <see cref="Invoke(PowerShell, ConnectionErrorTracker)"/>
    /// clears them before it throws, so the exception alone no longer carries them.
    /// </param>
    protected internal static bool OutcomeUnknown(Exception ex, ConnectionErrorTracker tracker)
    {
        if (IsCallersCancellation(ex, tracker.ReadCancellation))
            return false;

        // A lost answer's structure first, whatever the failure's words: the pre-flight error's words beside a failed
        // transport are a request that was in flight, not a cmdlet that never ran.
        var reading = ReadFailure(ex, tracker);
        if (reading == FailureReading.AnswerLost)
            return true;
        if (MetPreFlight(ex))
            return false;

        return reading != FailureReading.Answered;
    }

    // Whether the failure in hand is the pre-flight error: in its own words, or in those of an error its invoke captured
    // from the stream before it threw. Read from the failure alone, never from the tracker's flag: a tracker carries the
    // flag of every command of its operation, and one an earlier command met says nothing of this one.
    private static bool MetPreFlight(Exception ex)
    {
        // The invoke's wrapper and what it wraps: one failure.
        for (var cause = ex; cause is not null; cause = cause.InnerException)
        {
            if (ExoConnectionPool.SaysPreFlight(cause.Message)
                || (cause.Data[PsErrorsDataKey] is string[] captured && captured.Any(ExoConnectionPool.SaysPreFlight)))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// What a failed command's error shows of its answer, from what its invoke threw and what that invoke classified: the
    /// exception alone when the invoke classified nothing; otherwise the invoke's reading, which saw the error stream's
    /// records - unless the exception itself shows the answer was lost. Never None.
    /// </summary>
    protected internal static FailureReading ReadFailure(Exception ex, ConnectionErrorTracker tracker)
    {
        var thrown = ReadingOf(ex, tracker.ReadCancellation);
        return thrown == FailureReading.AnswerLost || tracker.Reading == FailureReading.None ? thrown : tracker.Reading;
    }

    /// <summary>
    /// What an unknown outcome is said to come of when the failure shows that no answer came back, for a caller whose
    /// message names it: the answer, not the connection - a timeout is no failed connection. The error's own words follow it.
    /// </summary>
    internal const string AnswerNotReceived = "Exchange's answer to the command was not received";

    /// <summary>
    /// What an unknown outcome is said to come of when an error did come back and names no refusal. Said of the command:
    /// such an error may be Exchange's or one made on this side, and nothing in it says which. The error's own words
    /// follow it.
    /// </summary>
    internal const string ErrorShowsNoOutcome = "the command failed with an error that does not show whether it took effect";

    /// <summary>
    /// What an outcome <see cref="OutcomeUnknown"/> found unknown came of, in words: <see cref="AnswerNotReceived"/> only
    /// when the failure's structure shows a lost answer, <see cref="ErrorShowsNoOutcome"/> for every other.
    /// </summary>
    protected internal static string UnknownOutcomeCause(Exception ex, ConnectionErrorTracker tracker) =>
        ReadFailure(ex, tracker) == FailureReading.AnswerLost ? AnswerNotReceived : ErrorShowsNoOutcome;

    /// <summary>
    /// Set the tracker's connection/precheck flags from a thrown exception and/or the error
    /// stream. Discard is gated by the broad <see cref="IsConnectionError"/>; retry by the narrow
    /// <see cref="ExoConnectionPool.IsRetriablePrecheckError"/> (which implies a connection error).
    /// Call BEFORE clearing <c>ps.Streams.Error</c>. And note what the failure shows of the command's answer
    /// (<see cref="ConnectionErrorTracker.Reading"/>): every error is read, and one that decides nothing leaves the whole
    /// undecided. <paramref name="flagged"/>: the call failed though it may have left no error at all.
    /// </summary>
    private static FailureReading ClassifyConnectionError(ConnectionErrorTracker tracker, Exception? thrown, PowerShell ps, bool flagged = false)
    {
        // aud-a70 (14): and a remoting transport failure, whatever its words - the session to on-premises Exchange breaking.
        bool conn = (thrown != null && (IsConnectionError(thrown) || IsTransportFailure(thrown)))
            || ps.Streams.Error.Any(e => IsConnectionError(e.Exception) || IsTransportFailure(e.Exception));
        bool saidPreFlight = (thrown != null && ExoConnectionPool.SaysPreFlight(thrown.Message))
            || ps.Streams.Error.Any(e => ExoConnectionPool.SaysPreFlight(e.Exception?.Message));

        // The commands this invoke was asked to run, for a failure that says PowerShell could not start one of them, and
        // what they were given, for a refusal that names an object.
        var invoked = ps.Commands.Commands.Select(command => command.CommandText).ToArray();
        var sent = SentValues(ps);
        tracker.NoteSent(sent);
        var reading = thrown is null ? FailureReading.None : ReadingOf(thrown, tracker.ReadCancellation, invoked, sent);
        foreach (var record in ps.Streams.Error)
        {
            var one = ReadingOf(record, tracker.ReadCancellation, invoked, sent);
            if (one > reading)
                reading = one;
        }

        // The pre-flight error proves no cmdlet ran only when nothing in the whole failure shows a lost answer: its words on
        // one error beside a failed transport on another are a request that was in flight, and a call that may have sent a
        // write is not run again on it. A call that writes nothing (a read's tracker says so) is: running it again is safe
        // whatever the failure shows, and the reconnect is what heals a session that was never connected.
        bool precheck = saidPreFlight && (tracker.IsRead || reading != FailureReading.AnswerLost);

        if (conn || precheck) tracker.HasConnectionError = true;
        if (precheck) tracker.HasRetriablePrecheckError = true;

        // A command that may write and failed otherwise than on the pre-flight error may have been sent: its attempt is not
        // run again, whatever another command of it met. Noted on the attempt, not the tracker - a write is often given
        // its own. A pipeline of Get- commands alone wrote nothing, and its failure holds no retry back.
        if (!precheck && !tracker.IsRead && CurrentAttempt.Value is { } attempt
            && invoked.Any(command => !command.StartsWith("Get-", StringComparison.OrdinalIgnoreCase)))
        {
            attempt.FailedOtherwise = true;
        }

        if (reading == FailureReading.None && flagged)
            reading = FailureReading.Undecided;
        tracker.Note(reading);
        return reading;
    }

    // What the commands on the pipeline were given: every parameter value as text, a list's items each, the arguments
    // of an Invoke-Command among them - the identities a write names are all here.
    private static string[] SentValues(PowerShell ps) =>
        ps.Commands.Commands
            .SelectMany(command => command.Parameters)
            .SelectMany(parameter => TextsOf(parameter.Value, depth: 0))
            .Where(text => !string.IsNullOrWhiteSpace(text))
            .Select(text => text!.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Take(MaxSentValues)
            .ToArray();

    // How deep a value is looked into, and how many values one command is taken to have sent: an argument list holds a
    // list or a table of values at most a few levels down, and the bound keeps a value that holds itself from looping.
    private const int MaxSentDepth = 4;
    private const int MaxSentValues = 256;

    // A value as the texts it holds: a string as itself; a list's or a table's items each, tables by key and by value,
    // lists and tables inside them too, down to the bound; anything else by its text. Never a script, and never a
    // secret - a secure string or a credential is left out, not turned to text.
    private static IEnumerable<string?> TextsOf(object? value, int depth)
    {
        switch (value is PSObject wrapped ? wrapped.BaseObject : value)
        {
            case null or ScriptBlock or System.Security.SecureString or PSCredential or System.Net.NetworkCredential:
                yield break;
            case string text:
                yield return text;
                yield break;
            case System.Collections.IDictionary table:
                if (depth >= MaxSentDepth)
                    yield break;
                foreach (System.Collections.DictionaryEntry entry in table)
                {
                    foreach (var text in TextsOf(entry.Key, depth + 1).Concat(TextsOf(entry.Value, depth + 1)))
                        yield return text;
                }

                yield break;
            case System.Collections.IEnumerable items:
                if (depth >= MaxSentDepth)
                    yield break;
                foreach (var item in items.Cast<object?>().Take(MaxSentValues))
                {
                    foreach (var text in TextsOf(item, depth + 1))
                        yield return text;
                }

                yield break;
            case var single:
                yield return AsText(single);
                yield break;
        }
    }
}
