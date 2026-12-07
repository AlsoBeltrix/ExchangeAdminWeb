# The dev fix (a held inbound activity runs on the context it arrived on), 9bc58b5d..4d2ae9c2 - same-family review, 2026-12-07

One Fable agent (the author Opus), read-only, blind, one general pass; allowed to read Microsoft's public ASP.NET Core
source kept in the session scratchpad. The Codex harness could not run. The prompt is the scratchpad's
`codex\gatectx-prompt.txt`. Triage: `reviewer-comparison.md`. The report follows verbatim.

---

# Blind review: 9bc58b5d..4d2ae9c2 (a held inbound activity runs on the synchronization context it arrived on)

## Capability proof

1. AGENTS.md at the head (`git show 4d2ae9c2:AGENTS.md`), first heading: `# Agent Guidance`
2. `git rev-parse 4d2ae9c2` prints `4d2ae9c27e0ed5f01d82ddbaf72cc2fc50b223f1`

Range as read: commits 72dd9f19 (the fix) and 4d2ae9c2 (merge of master). Outside `.agents` the diff is
`Authorization/CircuitRevocationGate.cs` (+58/-13) and `ExchangeAdminWeb.Tests/CircuitRevalidationTests.cs` (+482).
Read-only: nothing built, run or written except this file. Not read: `.agents/state.md`, the token log, decisions,
`.agents/review/`, any plan or history file. Outside the repository only the named `aspnetcore-src` folder was read.

## Verdict

No CRITICAL, HIGH or MEDIUM finding. The claim the change rests on holds against the framework source, and the gate
does what the change says on every path I could construct: no activity runs that must not, the decision is made on
the arrival context immediately before the run, order is kept, faults reach the awaiter once, the fast path is
untouched. Four LOW findings: one hardening gap in the new post, test gaps, a version that was not bumped, and two
remark sentences that say slightly more than the code or the framework does.

All statements about test outcomes are from reading; no test was run (instructed).

## 1. The claim, checked against the framework source: it holds

- The root-component batch reaches the gate already on the dispatcher. `CircuitHost.UpdateRootComponents` runs its
  whole body inside `Renderer.Dispatcher.InvokeAsync(async () =>` (CircuitHost.cs 769). It awaits
  `OnCircuitOpenedAsync(cancellation)` / `OnConnectionUpAsync(cancellation)` (825-826) with no `ConfigureAwait(false)`,
  so it resumes on the dispatcher (`OnCircuitOpenedAsync` itself asserts `Renderer.Dispatcher.AssertAccess();`, 256),
  then calls `PerformRootComponentOperations(...)` (838) synchronously.
- The framework does not marshal that activity again. `PerformRootComponentOperations` (877-928) is
  `await HandleInboundActivityAsync(() => { ... AddRootComponentAsync ... UpdateRootComponentAsync ...
  RemoveRootComponent ... return Task.CompletedTask; });` (891-922): no `Dispatcher.InvokeAsync` inside.
- Every other call site but one wraps itself: 119 (InitializeAsync), 407, 433, 467, 492, 567, 609 are all
  `HandleInboundActivityAsync(() => Renderer.Dispatcher.InvokeAsync(...`. The one other unwrapped call is the render
  acknowledgement, `_ = HandleInboundActivityAsync(() => Renderer.OnRenderCompletedAsync(renderId, errorMessageOrNull));`
  (386); it arrives from the hub with no context (ComponentHub.cs 554), so the change leaves it as it was.
- Off the dispatcher it faults: `Renderer.RenderRootComponentAsync` begins `Dispatcher.AssertAccess();` (Renderer.cs
  288), `RemoveRootComponent` likewise (319); `AssertAccess` throws `InvalidOperationException` (Dispatcher.cs 36-45)
  when `SynchronizationContext.Current == _context` is false (RendererSynchronizationContextDispatcher.cs 19).
- The framework ends the circuit logging only at Debug: the catch in `UpdateRootComponents` (847-853) calls
  `Log.UpdateRootComponentsFailed` - `[LoggerMessage(113, LogLevel.Debug, "Update root components failed."` (1010) -
  then `UnhandledException?.Invoke(...)`, whose only listener just terminates (CircuitRegistry.cs 407-421, its log
  lines Debug), then `TryNotifyClientErrorAsync` (Debug, 1026-1035). The Error-level "Unhandled exception in circuit"
  (1023) is written only by `ReportUnhandledException` (715-720), which this path does not take.

What the fix stands on in the dispatcher, also checked:

- `RendererSynchronizationContext.Post` (160-166) chains the callback behind `_taskQueue`; `PostAsync` (191-203) awaits
  the antecedent with `ForceYielding`, does `SetSynchronizationContext(this)` and then calls it. So a posted release
  never runs inline in the caller, cannot throw into the caller, runs with the dispatcher's context current (the
  access check passes), and runs after every earlier synchronous callback has returned.
- The dispatcher is occupied only for the synchronous part of a work item: the queue entry completes when the callback
  returns (224, 248), not when its awaited work ends. `UpdateRootComponents` awaiting the gate therefore does not hold
  the dispatcher, and the posted release gets its turn: no deadlock with the framework's own awaiter.
- An await that captured the context continues through the same `Post`, which is what the open hold now uses.

Two nuances, neither a defect of the range (see finding 4): `RenderRootComponentAsync` is `async`, so the access
failure is a faulted task rather than a throw; and the claim's "ends the circuit" is exact for a tab's first batch
and for a remove, not for a later add or update.

## 2. Findings

### Finding 1 - LOW - a release posted to the context has no path for a post that is lost or a callback that throws

Severity reason: not reachable with the framework's context as far as I can construct; if it ever happens the tab
hangs silently and for good, and nothing in the gate says why.

Evidence, `Authorization/CircuitRevocationGate.cs` at the head:

    346    private Task<bool> ReleaseOnAsync(SynchronizationContext arrival, object? handOver)
    348        var released = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
    349        arrival.Post(_ => released.SetResult(Release(confirmed: true, handOver)), null);
    350        return released.Task;

    253            _ = DecideWaitingAsync();
    312                var released = confirmed && arrival is not null
    313                    ? await ReleaseOnAsync(arrival, verdict.HandOver).ConfigureAwait(false)

Triggering condition: (a) `Release` throws on the context; (b) `Post` throws; (c) the context never runs the callback.
For the framework's context (a) and (b) cannot happen today - `Release` only reads a locked flag, a cancellation flag,
a volatile flag and a reference, dequeues from a queue only this decider consumes, and `Start` turns every throw of
`next` into a faulted task; `Post` is an async chain. (c) happens only when an earlier synchronous callback on the
dispatcher never returns, which is a dead circuit already.

Predicted failure: in (a) and (c) `released` never completes; in (b) the discarded decider task faults unobserved.
Either way `_waiting` stays non-null, so every later activity of the tab is queued and never completed, the
framework's awaiter of the pipeline never resumes, and the gate logs nothing. Before the change the decider had no
await between a verdict and its releases, so it could not be parked there. (In (a) the framework itself would end the
circuit with an Error line, since the dispatcher reports a throwing posted callback.)

Better approach: complete `released` on every path - try/catch inside the posted callback that, on an exception,
drops the head (dequeue, `Turn.TrySetResult(null)`), logs one Error and returns true; and a try/catch around `Post`
that does the same. That keeps "nothing runs that was not decided" and removes the silent hang.

### Finding 2 - LOW - test gaps, and rows that do not prove the fix

Severity reason: the tests that matter do bite (section 4); these are the paths left without one.

a. The path that decides a batch again is not tested through the context. `Release` returning false on the context
   (a principal handed over while the release waits for the context) and a tab closed while it waits are covered only
   for arrivals without a context: `DuringTheDrainAsync` sends with `Send(handler, "a")` from the test's own thread
   (CircuitRevalidationTests.cs 1877). The new code for that path is lines 313-319 of the gate.
b. `AnActivityThatFailsOnTheContextItArrivedOn_FaultsTheGatesTaskWithItsOwnException_AndNothingElse`, rows
   `(true,false)` and `(false,false)`, would pass on the gate before the fix. Nothing asserts where the failing
   activity ran -

       2303        var failing = gate.CreateInboundActivityHandler(_ => thrown ? throw failure : Task.FromException(failure));
       2317        Assert.Equal(["after on the context"], ran.ToArray());

   - and "after" is sent on a tab the failing activity's check has just made fresh, so it takes the fast path inline
   on the context whatever the gate does. The two open-hold rows do bite ("after" is held on the tab's check there).
c. The "refused" rows of both `...IsNeverRun_WhenTheCheckRefuses_OrTheTabIsMarkedOrEnded...` theories, and
   `AnActivityThatArrivedOnNoContext_IsStillRun_OnTheOpenHoldAndOnTheTabsCheck`, would also pass before the fix. They
   are regression guards and are fine as such; they are not evidence for the fix.
d. `AnActivityRunOnTheContextItArrivedOn_SeesTheExecutionContextItArrivedIn` (2080-2095) asserts neither
   `gate.ChecksStarted` nor that the tab is not fresh. It exercises the posted path only because a tab is not fresh
   after its open check; were that to change, the activity would run inline inside `Send`, where the label is set,
   and the test would pass without testing anything.
e. No test composes the production pipeline. In the app the gate is called by `UsageSessionCircuitHandler` (Order 0,
   outside the gate), not by the framework, and the gate reads the arrival context where that handler calls it. An
   outer handler that awaited with `ConfigureAwait(false)` before `next(context)` would bring the dev failure back
   with every test here green. `TheGate_RunsAfterTheHandlersThatCaptureCircuitContext` (922-935) pins Order only.

Better approach: one test each for a hand-over and a close while the release waits on a held context (expect a
second check and nothing run on the old confirmation; expect nothing run); an assertion in (b) of where the failing
activity ran; `Assert.Equal(1, gate.ChecksStarted)` in (d); and one test on the framework's dispatcher that builds
the pipeline as `CircuitHost.BuildInboundActivityDispatcher` does, with the usage handler outside the gate.

### Finding 3 - LOW - shared code changed and the base version did not move

Severity reason: nothing runs wrongly; an administrator cannot tell the repaired build from the broken one.

Evidence at the head, `ExchangeAdminWeb.csproj`:

    11    <VersionPrefix>2.37.93</VersionPrefix>
    14    <AssemblyVersion>2.37.93.0</AssemblyVersion>
    15    <FileVersion>2.37.93.0</FileVersion>

`docs/ProjectConstitution.md` 114: "Shared infrastructure changes bump the base app version." The gate is shared.

Triggering condition: the head is built and deployed to dev. Predicted failure: the sidebar reads 2.37.93 on the
build where no tab goes live and on the build that repairs it. Better approach: bump in this slice. The history lands
bumps as their own commit (bb3c30d4 "v2.37.93: ..."), so this may simply be pending; it is recorded so that it is not
missed before the next dev deployment.

### Finding 4 - LOW - two sentences of the class remarks say more than the code or the framework does

Evidence, `Authorization/CircuitRevocationGate.cs`:

    59  /// that moves back onto it, while the gate's waits end on the thread pool. Run there, the add faults and the framework
    60  /// ends the circuit. An activity of a batch that arrived on a context is posted to it, its release decided there, and the

a. "is posted to it, its release decided there" is true only on a confirming verdict (line 312,
   `confirmed && arrival is not null`). On Refused, Unverified or Closed the activity is dropped by the decider where
   it is, with no post. Harmless - nothing runs - but it is not what the sentence says.
b. "the add faults and the framework ends the circuit" is exact for a tab's first batch (the faulted tasks are awaited,
   CircuitHost.cs 924-927) and for a remove (a synchronous throw, Renderer.cs 319). For an add or update in a later
   batch the supplied source shows the fault being discarded - `pendingTasks?[i] = task;` with `pendingTasks` null
   (905), `_ = webRootComponentManager.UpdateRootComponentAsync(` (909) - so off the dispatcher those fail silently
   and the circuit stays up with the component never rendered. (`WebRootComponentManager` was not in the supplied
   folder, so whether it throws earlier is not verified.) The fix covers these cases too.

Better approach: "on a confirmation, an activity of a batch that arrived on a context is posted to it ..."; and "the
first render faults and the framework ends the circuit; a later add or update fails without a trace".

## 3. What I checked and found sound

Run when it must not be.
- Decision and run are one synchronous stretch on the arrival context. The posted callback (349) calls `Release`
  (330-343), which reads `Ended` and the mark (332-333) and `StillHolds(handOver)` (334) and then calls `Start` (341)
  with no await and no hop between. The decider no longer pre-reads anything for a context arrival, so there is no
  decision made on one thread and acted on later on another.
- `Release` is the old loop body moved verbatim (compared with 9bc58b5d), so the no-context path is decided exactly
  as before.
- The path that decides a batch again: a false from the context (334-335) comes back through `released`, sets
  `carried` and breaks (315-319); the next verdict's hand-over is what the next posted `Release` checks. The head is
  not dequeued, so it stays ahead of what came later.
- Only the decider dequeues (284, 339) and there is one decider per queue (`start` only when `_waiting` is null, 237-243;
  cleared only by the decider as it returns, 275-278), so the head peeked at 309 is the one the posted `Release`
  dequeues.
- Open hold: after `ConfigureAwait(onArrivalContext)` (488) the continuation reads `_revocation.IsRevoked` (488) and
  `_notice.IsRaised` (494) on the context and calls `next` (497) right after; `next` is called once or not at all.

Never completed, deadlock, blocked threads.
- No thread waits on the context: the post is awaited, and both completion sources run continuations asynchronously
  (348, 477), so neither the decider nor the gate's awaiter continues on the dispatcher's thread inside the callback.
- A busy dispatcher delays the release, and everything behind it in the tab's queue, until it is free; it cannot
  deadlock, because nothing the dispatcher runs synchronously waits on the gate.
- A circuit disposed meanwhile: the framework's context still runs the post; `Release` then drops on `IsClosed`.
- Residual, not a finding: the wait for the context is unbounded and uncounted. If the dispatcher is held for longer
  than the 60-second lookup timeout while a release waits, a later batch that needs a check (or a batch decided again)
  starts with its deadline already spent and the tab is marked "could not be verified". The same was already possible
  before the change through a released activity that runs inline on the decider's thread.

Ordering.
- Mixed batch: each context arrival is posted and awaited before the next is peeked (307-314); a no-context one behind
  it is started on the pool after it. Two on the same context are posted one after the other.
- An arrival while a release is in flight is queued (`_waiting` is non-null) and is outside the batch (`batch` fixed
  at 301-302); neither the fast path (201) nor `passNow` (232-236) can pass a release in flight.

Faults.
- Tab's check: `Invoke` (431-441) turns a synchronous throw into a faulted task, `Turn` carries it, and
  `WaitForCheckAsync` awaits it (256-257): the same exception object, once, observed. The posted callback does not
  throw, so `released` completes and the queue goes on.
- Open hold: a throw or a faulted task from `next` (497) faults the hold's own task with it, once.

Execution context and synchronization context.
- The flow is captured on the arrival thread (223) and `Start` runs the activity in it (424-428), on the context
  thread too. `ExecutionContext.Run` leaves the thread's synchronization context alone (runtime behaviour, not in the
  supplied folder), so `next` sees the dispatcher's context after a post and none after a pool release.
- A no-context activity is never started on the dispatcher: the decider only runs synchronously on a context thread
  on its first pass, where the head is that context's own arrival and is posted.

Fast path. Lines 200-202 are unchanged: no read of the context, no allocation, same test.

## 4. The tests

Would fail on the gate before the fix (reasoned; the check always ends on a pool thread because
`OperatorAccessCheck.RunCheckAsync` starts it with `Task.Run`, OperatorAccessCheck.cs 322):
- `TheFirstActivityOfATab_ArrivingOnTheRenderersContext_RunsOnThatContext_AfterACheckEndedOnAnotherThread`
- `AnActivityHeldOnTheOpenCheck_ArrivingOnTheRenderersContext_RunsOnThatContext`
- `ABatchMixingActivitiesWithAndWithoutAContext_RunsInArrivalOrder_EvenWhileTheContextIsBusy` (it would also catch a
  post that is not waited for: the 200 ms negative window is backed by the final order assertion)
- `AnActivityRunOnTheContextItArrivedOn_SeesTheExecutionContextItArrivedIn` (and it would catch a post that dropped
  the flow, because the stand-in thread carries no label)
- the three tests on `Dispatcher.CreateDefault()`: before the fix `dispatcher.AssertAccess()` throws on the pool
- the "marked" and "ended" rows of both `IsNeverRun` theories: they prove the decision is made after the hop
- the two open-hold rows of the fault theory

The stand-in `OneThreadContext` never runs a post inline (queue plus its own thread) and `HasAccess` requires both the
thread and the current context, so no test passes because a context happened to run inline. The dispatcher tests
arrive as the framework does: sent from inside `dispatcher.InvokeAsync`, awaited there, and asserting with the
framework's own `AssertAccess`; the click is sent from no context and moves itself, as the hub's are.
Not established: whether xUnit puts a synchronization context on its own test threads (the older tests send from
them); `SendOffContext` asserts none, so the new tests do not depend on it.

## 5. Pre-existing, outside the range

Other handlers and `next`: none resumes or invokes it off the arrival context. Three handlers are registered
(Program.cs 184, 407, 413). `ClientInfoCircuitHandler` does not override `CreateInboundActivityHandler` and its
`OnCircuitOpenedAsync` is synchronous. `UsageSessionCircuitHandler` (Services/UsageSessionCircuitHandler.cs 32-44)
calls `await next(context);` synchronously on the arrival thread and without `ConfigureAwait(false)`, so it resumes
on the arrival context. The gate is innermost (Order 1), so its own `next` is the framework's terminal delegate.

Other observations, none added by the range:
- The open hold checks neither the hand-over nor a closed tab (485-498). For a context arrival the time between the
  verdict and the run is now as long as the dispatcher is busy rather than a pool hop. In the framework this needs a
  second root-component batch to arrive while the first is still inside `OnCircuitOpenedAsync` (`_isFirstUpdate = false`
  precedes that await, CircuitHost.cs 819-825).
- The open hold promises no order (its comment says so, 482-484); a context arrival's continuation is posted, so
  later no-context activities can pass it.
- A root-component batch that the gate drops on a tab's first update leaves `pendingTasks` full of nulls (885-887)
  and `await Task.WhenAll(pendingTasks)` (926) throws, so the framework ends the circuit, at Debug. A first render that
  meets "could not be verified" therefore ends as the framework's error banner, where the remarks say the tab stays
  open and marked.
- With a held root-component batch the framework runs `taskCompletionSource?.SetResult();` (839) before the held
  operations, so the state restore it names `postRemovalTask` runs before the removals. The consequence is not
  established from the supplied source. It becomes reachable in practice with this fix (an enhanced navigation on a
  tab that is no longer fresh), so the page-load check should include one.

## 6. Not verified

- No build and no test run.
- `CircuitFactory.cs`, `RemoteRenderer.cs` and `WebRenderer.cs` were not in the supplied folder: that the handlers are
  absent from the pipeline until the first root-component update, what the render acknowledgement needs, and where
  `AddRootComponentAsync` first throws are taken from the call sites and comments in `CircuitHost.cs` only.
