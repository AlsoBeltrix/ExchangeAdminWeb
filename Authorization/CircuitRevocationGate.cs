using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.AspNetCore.Components.Server.Circuits;
using Microsoft.JSInterop;

namespace ExchangeAdminWeb.Authorization;

/// <summary>
/// Holds a new circuit until the check that runs when it opens has confirmed its access, checks what the browser sends on
/// the opened circuit whenever the circuit is not fresh, and refuses every inbound circuit activity once revalidation has
/// revoked it (aud-a29b, aud-a29c).
/// </summary>
/// <remarks>
/// <para>
/// Replacing the principal is not enough on its own in this app. The router is static and pages are
/// interactive islands, so nothing re-evaluates a page's <c>[Authorize]</c> when the state changes;
/// a page that authorized once keeps its cached user; and a reconnect would hand the stale
/// principal back. Dropping every inbound activity - events, JS interop, navigation, root-component
/// updates - is what makes the fix hold on every page however the page was written. The
/// session-ended notice is the one thing left that visibly changes.
/// </para>
/// <para>
/// Dropped, not thrown: the notice already explains, and a throw per keystroke would fill the log.
/// The first refusal is logged.
/// </para>
/// <para>
/// <b>A new circuit is pending until its open check reaches a verdict (aud-a29c).</b> Under Kerberos
/// a reload presents the same stale groups, so a check that ran in the background let whatever was
/// clicked before the directory answered run unchecked, on every reload. Two holds, each enough on
/// its own in ASP.NET Core 10 (the order is traced in the aud-a29c record):
/// <see cref="OnCircuitOpenedAsync"/> awaits the verdict, and the framework adds the circuit's root
/// components - the page's circuit-side initialization and first render - only after every handler's
/// <c>OnCircuitOpenedAsync</c> has returned; and every inbound activity that reaches the gate while
/// the circuit is pending waits for the same verdict, the root-component add included (the
/// framework runs it inside the inbound pipeline). A verdict that does not confirm access drops what
/// waited and throws from <see cref="OnCircuitOpenedAsync"/>, so the circuit is never initialized.
/// </para>
/// <para>
/// The wait is the lookup's own: the open check ends within
/// <see cref="CircuitRevalidationOptions.LookupTimeout"/>, revoking on expiry. A hold that outlives
/// <see cref="HoldTimeout"/>, twice that, means the check itself is stuck, and revokes with
/// <see cref="CircuitRevocationReason.PendingCheckTimedOut"/>. With revalidation switched off, or
/// without the revalidating provider, the open check is not run and nothing is revoked here; without that provider and with
/// the switch on, nothing the browser sends runs either (below).
/// </para>
/// <para>
/// <b>What an opened circuit's browser sends is checked</b> unless the circuit is fresh - its last check confirmed on the
/// account's recorded answer, that answer still usable under the rule, and no principal handed to it since
/// (<see cref="MembershipRevalidatingAuthenticationStateProvider.IsFreshForActivity"/>). Every activity is treated alike:
/// the framework offers no way to tell a click from one of the browser's replies, and this does not try. An activity on a
/// circuit that is not fresh waits for the circuit's one check; those that wait together run in arrival order on a
/// confirmation, and are all dropped on a refusal (which ends the session) or on a check that could not be made. Nothing is
/// retried. With the switch on and a provider that is not this app's, nothing the browser sends runs.
/// </para>
/// <para>
/// <b>A held activity runs on the synchronization context it arrived on</b>, read where the framework called the gate; one
/// that arrived on none is run where its wait ended. The framework wraps most activities in its own move onto the
/// renderer's dispatcher, but not the root-component add, update and remove (a tab's first render, and each enhanced
/// navigation): in ASP.NET Core 10 it calls the gate for them already on the dispatcher, with nothing inside the activity
/// that moves back onto it, while the gate's waits end on the thread pool. Run there, a tab's first render or a remove
/// faults and the framework ends the circuit; a later add or update fails unobserved and its component never renders. On a
/// confirmation, an activity of a batch that arrived on a context is posted to it, its release decided there, and the next
/// is not started until it has been, so the batch keeps its arrival order; the context is never waited on by a blocked
/// thread. On any other verdict it is dropped where the decision is made. A release that cannot be made drops what waits.
/// </para>
/// <para>
/// <b>After a check that could not be made, the tab takes nothing more until it is reloaded.</b> The check marks the tab
/// (<see cref="CircuitAccessNotice"/>) before its outcome comes back here, and the mark is read before anything else but
/// "ended": for every message, before a check is started, before each release and in the open hold's release. A marked
/// tab's message is dropped at once - no check, no lookup, no log line, no audit line - for as long as the circuit lives.
/// The mark ends no session, replaces no principal and cancels nothing already running. The operator is told by a call to
/// the page's script (<see cref="CircuitAccessNotice.ScriptFunction"/>), made when the tab is marked and again whenever its
/// connection comes back, because a repaint may never reach a tab whose acknowledgements are being dropped.
/// </para>
/// <para>
/// <see cref="Order"/> 1 runs this after handlers at the default 0, so <c>ClientInfoCircuitHandler</c>
/// has captured the circuit's IP before the open check can audit.
/// </para>
/// </remarks>
public sealed class CircuitRevocationGate : CircuitHandler
{
    private static readonly Task<bool> Confirmed = Task.FromResult(true);

    private readonly CircuitRevocation _revocation;
    private readonly AuthenticationStateProvider _authenticationState;
    private readonly CircuitRevalidationOptions _options;
    private readonly CircuitAccessNotice _notice;
    private readonly IJSRuntime _script;
    private readonly ILogger<CircuitRevocationGate> _logger;
    private readonly object _sync = new();

    // The open check's verdict, once started: true when it confirmed access. Null until then - a
    // circuit is pending from the moment it exists, not from when someone thinks to start the check.
    private Task<bool>? _verdict;
    private int _refusalLogged;

    // This app's provider, or null when the circuit has another: then, with the switch on, nothing the browser sends runs.
    private readonly MembershipRevalidatingAuthenticationStateProvider? _provider;

    // The opened tab's activities waiting to be decided, in arrival order; null when none waits. Written under _sync.
    private Queue<WaitingActivity>? _waiting;
    private int _checksStarted;
    private int _uncheckedLogged;

    public CircuitRevocationGate(
        CircuitRevocation revocation,
        AuthenticationStateProvider authenticationState,
        CircuitRevalidationOptions options,
        CircuitAccessNotice notice,
        IJSRuntime script,
        ILogger<CircuitRevocationGate> logger)
    {
        _revocation = revocation;
        _authenticationState = authenticationState;
        _options = options;
        _notice = notice;
        _script = script;
        _logger = logger;
        _provider = authenticationState as MembershipRevalidatingAuthenticationStateProvider;
    }

    /// <summary>
    /// The circuit-open check's verdict, exposed so a test can await it: true when access was
    /// confirmed, false when it was not. Never faults.
    /// </summary>
    internal Task<bool> OpenCheck
    {
        get
        {
            lock (_sync)
                return _verdict ?? Confirmed;
        }
    }

    /// <summary>
    /// How long anything waits for the open check before the gate stops trusting it to answer.
    /// Twice the lookup timeout, because the check enforces the lookup timeout itself; this is only
    /// reached when the check is stuck outside its lookup.
    /// </summary>
    internal TimeSpan HoldTimeout => _options.LookupTimeout * 2;

    public override int Order => 1;

    /// <summary>
    /// Waits for the open check, and refuses to let the circuit initialize without its verdict.
    /// </summary>
    /// <remarks>
    /// The framework awaits this before it adds the circuit's root components
    /// (<c>CircuitHost.UpdateRootComponents</c>), so no page in this circuit initializes or renders
    /// before the directory has answered. The throw is what stops a circuit that was not confirmed:
    /// the framework logs it and terminates the circuit, and the browser shows the app's error banner
    /// with its Reload link. The session-ended notice cannot show there, because it is itself one of
    /// the root components that are never added.
    /// </remarks>
    public override async Task OnCircuitOpenedAsync(Circuit circuit, CancellationToken cancellationToken)
    {
        if (!await AwaitVerdictAsync(cancellationToken).ConfigureAwait(false))
        {
            throw new InvalidOperationException(
                "This circuit's access was not confirmed when it opened, so it is not initialized (aud-a29c).");
        }
    }

    /// <summary>
    /// The connection came up again on this circuit: a tab whose access could not be verified is sent its notice again,
    /// since the call made when it was marked may have been lost while it was disconnected. Never waits for the browser's
    /// answer and never throws: the framework waits for this before the reconnect completes, and a throw ends the circuit.
    /// </summary>
    public override Task OnConnectionUpAsync(Circuit circuit, CancellationToken cancellationToken)
    {
        if (_notice.IsRaised)
            ShowNotice();

        return Task.CompletedTask;
    }

    /// <summary>
    /// What the browser sends on this tab, in this order: on an ended tab, dropped; on a tab whose access could not be
    /// verified, dropped with nothing checked, logged or audited; with the switch on and a provider that is not this app's,
    /// dropped; before the open check has confirmed, held on it; with the switch off, passed; on a fresh tab with nothing
    /// waiting, passed at once; otherwise held on the tab's check (<see cref="WaitForCheckAsync"/>).
    /// </summary>
    public override Func<CircuitInboundActivityContext, Task> CreateInboundActivityHandler(
        Func<CircuitInboundActivityContext, Task> next)
    {
        ArgumentNullException.ThrowIfNull(next);
        return context =>
        {
            if (_revocation.IsRevoked)
                return Refuse();

            if (_notice.IsRaised)
                return Task.CompletedTask;

            // Nothing can check this tab, so nothing it sends may run.
            if (_options.Enabled && _provider is null)
                return RefuseUnchecked();

            if (Volatile.Read(ref _verdict) is not { IsCompletedSuccessfully: true, Result: true })
                return HoldAsync(context, next);

            // Opened, and fresh with nothing waiting: straight through, with no wait and no allocation.
            if (!_options.Enabled || (Volatile.Read(ref _waiting) is null && _provider!.IsFreshForActivity()))
                return next(context);

            return WaitForCheckAsync(context, next);
        };
    }

    /// <summary>How many checks the gate has started for an opened tab, for a test.</summary>
    internal int ChecksStarted => Volatile.Read(ref _checksStarted);

    /// <summary>Run after an activity has passed the handler's first reads and before it takes the gate's lock: a test's interleaving; nothing else sets it.</summary>
    internal Action? PastTheFirstRead { get; set; }

    // An activity on an opened tab that is not fresh, or that arrived while others wait. It joins the check under way, or
    // starts one; it runs when that check confirms, in the order it arrived, and never otherwise. Nothing is retried: when
    // the check refuses or cannot be made, every activity that waited on it is dropped. After a refusal the tab is ended;
    // after a check that could not be made it is marked, and what it sends from then on is dropped before it gets here.
    private async Task WaitForCheckAsync(CircuitInboundActivityContext context, Func<CircuitInboundActivityContext, Task> next)
    {
        var arrival = SynchronizationContext.Current;
        PastTheFirstRead?.Invoke();

        var waiting = new WaitingActivity(context, next, ExecutionContext.Capture(), arrival);
        var start = false;
        var passNow = false;
        lock (_sync)
        {
            if (_waiting is { } queue)
            {
                queue.Enqueue(waiting);
            }
            else if (_provider!.IsFreshForActivity())
            {
                // A check confirmed and everything that waited on it has been started since this one looked.
                passNow = true;
            }
            else
            {
                var started = new Queue<WaitingActivity>();
                started.Enqueue(waiting);
                Volatile.Write(ref _waiting, started);
                start = true;
            }
        }

        if (passNow)
        {
            await next(context).ConfigureAwait(false);
            return;
        }

        if (start)
            _ = DecideWaitingAsync();

        var run = await waiting.Turn.Task.ConfigureAwait(false);
        if (run is not null)
            await run.ConfigureAwait(false);
    }

    // What waits, decided a batch at a time in arrival order. A batch is what has arrived when its verdict does: passed if
    // the tab is fresh then, otherwise decided by one check. From its verdict on a batch takes no more - what arrives later
    // waits behind it and is decided on its own - and each of its activities is released only while the tab is open, not
    // ended, not marked unverifiable, and still under the hand-over the verdict was made for; handed another principal
    // part-way, what is left of the batch is decided again, ahead of what came later. Refused or Unverified: the batch is
    // dropped, and nothing is retried. Once the tab is marked, nothing more is checked and everything queued is dropped.
    private async Task DecideWaitingAsync()
    {
        // When the batch being decided again began: what is left of a batch keeps the batch's one deadline.
        long? carried = null;
        while (true)
        {
            long since;
            lock (_sync)
            {
                if (_waiting!.Count == 0)
                {
                    Volatile.Write(ref _waiting, null);
                    return;
                }

                if (_notice.IsRaised)
                {
                    while (_waiting.Count > 0)
                        _waiting.Dequeue().Turn.TrySetResult(null);

                    continue;
                }

                since = carried ?? _waiting.Peek().Arrived;
                carried = null;
            }

            var verdict = !Ended && _provider!.FreshHandOver() is { } fresh
                ? new ActivityCheck(ActivityCheckOutcome.Confirmed, fresh)
                : await CheckOnceAsync(since).ConfigureAwait(false);

            if (verdict.Outcome == ActivityCheckOutcome.Unverified)
                ShowNotice();

            int batch;
            lock (_sync)
                batch = _waiting!.Count;

            var confirmed = verdict.Outcome == ActivityCheckOutcome.Confirmed;
            for (var i = 0; i < batch; i++)
            {
                SynchronizationContext? arrival;
                lock (_sync)
                    arrival = _waiting!.Peek().Arrival;

                // What may run is released on the context it arrived on, and the next waits until it has been.
                var released = confirmed && arrival is not null
                    ? await ReleaseOnAsync(arrival, verdict.HandOver).ConfigureAwait(false)
                    : Release(confirmed, verdict.HandOver);

                // The release failed and everything that waited has been dropped: what arrives from here is decided afresh.
                if (released is null)
                    break;

                if (released == false)
                {
                    carried = since;
                    break;
                }
            }

            if (verdict.Outcome == ActivityCheckOutcome.Refused)
                _ = Refuse();
        }
    }

    // Releases the first activity that waits: started on a confirmation while the tab is open, not marked and still under
    // the hand-over the verdict was made for; dropped when the verdict did not confirm or the tab is ended or marked. False,
    // with nothing released, when the tab has been handed another principal since: what is left is decided again.
    private bool Release(bool confirmed, object? handOver)
    {
        var ended = Ended;
        var marked = _notice.IsRaised;
        if (confirmed && !ended && !marked && !_provider!.StillHolds(handOver))
            return false;

        WaitingActivity next;
        lock (_sync)
            next = _waiting!.Dequeue();

        // Whatever happens from here, the activity taken from the queue is answered: started, or dropped.
        Task? run = null;
        try
        {
            Releasing?.Invoke();
            if (confirmed && !ended && !marked)
                run = Start(next);
        }
        finally
        {
            next.Turn.TrySetResult(run);
        }

        return true;
    }

    /// <summary>Run as a waiting activity is released, once it is taken from the queue and before it is started: a test's interleaving; nothing else sets it.</summary>
    internal Action? Releasing { get; set; }

    // Release, made on the context the first waiting activity arrived on: posted, and only awaited, so no thread is held.
    // Null when the release could not be made: then everything that waited has been dropped. A post the context never runs
    // is not timed out: a context that stops running what is posted to it belongs to a tab that is gone.
    private Task<bool?> ReleaseOnAsync(SynchronizationContext arrival, object? handOver)
    {
        var released = new TaskCompletionSource<bool?>(TaskCreationOptions.RunContinuationsAsynchronously);
        try
        {
            arrival.Post(_ =>
            {
                try
                {
                    released.TrySetResult(Release(confirmed: true, handOver));
                }
                catch (Exception ex)
                {
                    Failed(ex);
                }
            }, null);
        }
        catch (Exception ex)
        {
            Failed(ex);
        }

        return released.Task;

        void Failed(Exception ex)
        {
            try
            {
                DropAfterAFailedRelease(ex);
            }
            finally
            {
                released.TrySetResult(null);
            }
        }
    }

    // A release that could not be made: as after a check that failed, nothing that waited runs and nothing is retried.
    private void DropAfterAFailedRelease(Exception ex)
    {
        lock (_sync)
        {
            while (_waiting!.Count > 0)
                _waiting.Dequeue().Turn.TrySetResult(null);
        }

        _logger.LogError(ex, "Releasing an open tab's held activity failed; what waited is dropped");
    }

    // The tab is ended, or closed: nothing it sent may run from here.
    private bool Ended => _revocation.IsRevoked || _provider!.IsClosed;

    // One check for the tab's current principal, ending when LookupTimeout has passed since the batch's first activity
    // arrived (since, a Stopwatch timestamp): one deadline for the whole wait. Never throws.
    private async Task<ActivityCheck> CheckOnceAsync(long since)
    {
        Interlocked.Increment(ref _checksStarted);
        _logger.LogInformation("Access check started for an open tab's activity (the tab was not fresh)");

        using var deadline = new CancellationTokenSource();
        var left = _options.LookupTimeout - System.Diagnostics.Stopwatch.GetElapsedTime(since);
        if (left > TimeSpan.Zero)
            deadline.CancelAfter(left);
        else
            deadline.Cancel();

        try
        {
            return await _provider!.CheckForActivityAsync(deadline.Token).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            // The check does not throw; were it to, nothing that waited may run, and the tab is marked as after any check
            // that could not be made.
            _logger.LogError(ex, "The access check for an open tab's activity failed");
            _provider!.MarkUnverified($"The access check failed unexpectedly: {ex.Message}");
            return ActivityCheckOutcome.Unverified;
        }
    }

    /// <summary>How long the notice's script call waits for the browser's answer before it stops waiting.</summary>
    internal static readonly TimeSpan NoticeAnswerLimit = TimeSpan.FromSeconds(10);

    // Tells the browser to show the notice and block the page: a call to the page's own script, sent on the connection
    // directly, so it does not depend on a repaint getting through. The answer is not waited for here, and a call that
    // fails, faults or is never answered changes nothing and is no warning: the tab is marked whatever the browser does.
    private void ShowNotice()
    {
        try
        {
            var call = _script.InvokeVoidAsync(CircuitAccessNotice.ScriptFunction, NoticeAnswerLimit);
            if (call.IsCompletedSuccessfully)
                return;

            _ = ObserveAsync(call.AsTask());
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "The access notice could not be sent to the browser");
        }

        async Task ObserveAsync(Task answer)
        {
            try
            {
                await answer.ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "The browser did not answer the access notice");
            }
        }
    }

    // Starts one activity in the flow it arrived in, so whatever it reads of that flow (the usage session) is as it was.
    private static Task Start(WaitingActivity activity)
    {
        if (activity.Flow is null)
            return Invoke(activity);

        ExecutionContext.Run(activity.Flow, static state =>
        {
            var held = (WaitingActivity)state!;
            held.Started = Invoke(held);
        }, activity);
        return activity.Started!;

        static Task Invoke(WaitingActivity held)
        {
            try
            {
                return held.Next(held.Context);
            }
            catch (Exception ex)
            {
                return Task.FromException(ex);
            }
        }
    }

    private Task RefuseUnchecked()
    {
        if (Interlocked.Exchange(ref _uncheckedLogged, 1) == 0)
        {
            _logger.LogWarning(
                "Refusing inbound activity on a circuit whose authentication state provider is not this app's, so its access "
                + "cannot be checked");
        }

        return Task.CompletedTask;
    }

    private sealed class WaitingActivity(
        CircuitInboundActivityContext context,
        Func<CircuitInboundActivityContext, Task> next,
        ExecutionContext? flow,
        SynchronizationContext? arrival)
    {
        public CircuitInboundActivityContext Context { get; } = context;

        public Func<CircuitInboundActivityContext, Task> Next { get; } = next;

        public ExecutionContext? Flow { get; } = flow;

        // The synchronization context it arrived on, or null: where it is started (see the class remarks).
        public SynchronizationContext? Arrival { get; } = arrival;

        // When it arrived, as a Stopwatch timestamp: a batch's deadline runs from its first activity's arrival.
        public long Arrived { get; } = System.Diagnostics.Stopwatch.GetTimestamp();

        public Task? Started { get; set; }

        // The activity's task once it has been started, or null when it is dropped.
        public TaskCompletionSource<Task?> Turn { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    // An activity that reached a pending circuit. It runs only on a verdict that confirmed access, and only if nothing has
    // revoked the circuit, or marked it as one whose access could not be verified, in the meantime. Activities held
    // together are released together when the verdict arrives; they are not re-ordered on purpose, but nothing here
    // promises their arrival order either. One that arrived on a synchronization context resumes on it, so it is decided and
    // run there (see the class remarks).
    private async Task HoldAsync(CircuitInboundActivityContext context, Func<CircuitInboundActivityContext, Task> next)
    {
        var onArrivalContext = SynchronizationContext.Current is not null;
        if (!await AwaitVerdictAsync(CancellationToken.None).ConfigureAwait(onArrivalContext) || _revocation.IsRevoked)
        {
            await Refuse().ConfigureAwait(false);
            return;
        }

        if (_notice.IsRaised)
            return;

        await next(context).ConfigureAwait(false);
    }

    // True only when the open check confirmed access. A revoked circuit answers at once. A check that
    // has not answered within HoldTimeout is treated as one that never will: the circuit is revoked
    // (audited once, by the provider) and the caller is told no.
    private async Task<bool> AwaitVerdictAsync(CancellationToken cancellationToken)
    {
        if (_revocation.IsRevoked)
            return false;

        var verdict = StartOpenCheck();
        try
        {
            return await verdict.WaitAsync(HoldTimeout, cancellationToken).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            if (_authenticationState is MembershipRevalidatingAuthenticationStateProvider provider)
                provider.RevokeUnconfirmedOpenCheck(HoldTimeout);

            return false;
        }
    }

    // Starts the open check exactly once, from whichever gets here first: OnCircuitOpenedAsync, or an
    // inbound activity. The framework rebuilds the inbound pipeline with this gate in it before it
    // calls the handlers' OnCircuitOpenedAsync, so an activity can arrive first, and it must not find
    // a circuit that is neither checked nor being checked. Off-switch or no revalidating provider:
    // there is nothing to wait for.
    private Task<bool> StartOpenCheck()
    {
        lock (_sync)
        {
            if (_verdict is null)
            {
                _verdict = _options.Enabled && _authenticationState is MembershipRevalidatingAuthenticationStateProvider provider
                    ? Task.Run(() => provider.CheckAtCircuitOpenAsync(), CancellationToken.None)
                    : Confirmed;
            }

            return _verdict;
        }
    }

    private Task Refuse()
    {
        if (Interlocked.Exchange(ref _refusalLogged, 1) == 0)
            _logger.LogWarning("Refusing inbound activity on a circuit whose access was revoked by revalidation");

        return Task.CompletedTask;
    }
}

/// <summary>How the check made for an opened tab's activity came out (<see cref="CircuitRevocationGate"/>).</summary>
internal enum ActivityCheckOutcome
{
    /// <summary>Confirmed, or nothing to confirm: what waited runs.</summary>
    Confirmed,

    /// <summary>The directory or the app's settings said no: the tab is ended and what waited is dropped.</summary>
    Refused,

    /// <summary>
    /// The check could not be made: what waited is dropped, and the tab stays open, is marked, and takes nothing more until
    /// it is reloaded.
    /// </summary>
    Unverified,

    /// <summary>The tab closed while it waited: what waited is dropped and nothing is written.</summary>
    Closed,
}

/// <summary>
/// A check's outcome, and on a confirmation the hand-over it was made under: what waited on it is released only while that
/// hand-over is still the tab's (<see cref="MembershipRevalidatingAuthenticationStateProvider.StillHolds"/>).
/// </summary>
internal readonly record struct ActivityCheck(ActivityCheckOutcome Outcome, object? HandOver = null)
{
    public static implicit operator ActivityCheck(ActivityCheckOutcome outcome) => new(outcome);
}
