# Session check on action, slice 3b (reload required), merge aebfbd8c - same-family review, verbatim

Reviewer: a fresh Claude agent on Fable 5.2 (the author was Opus 5.5), read-only, blind; base 2e043164 .. head aebfbd8c; 2026-12-04; one general pass with the fail-open lens. SAME-FAMILY: the Codex harness could not run (its settings file is damaged, `.agents/state.md` Blockers). Prompt: the session scratchpad's `codex\sc3b-prompt.txt`. Triage: `.agents/review/reviewer-comparison.md`.

---

# Review: 2e043164b357c127e280932b49d0c1d56c6cf7d2 .. aebfbd8ce5b851b8a25d0164c9c8f1aec89f6c15 (session check slice 3b)

## Capability proof

1. `AGENTS.md` at the head (`git show aebfbd8c...:AGENTS.md`): its first heading is `# Agent Guidance`.
2. `git rev-parse aebfbd8ce5b851b8a25d0164c9c8f1aec89f6c15` prints `aebfbd8ce5b851b8a25d0164c9c8f1aec89f6c15`.

## Verdict

No CRITICAL, HIGH or MEDIUM finding. The server half (gate, provider, notice object) does what the rules say on every
path I could construct: I found no path on which a marked tab hands a browser message to page code or starts a check
inside the circuit that was marked, no message that now passes unchecked where it was checked before, and no tab marked
by anything but its own failed activity check. Four LOW findings follow: one rule technicality (a resumed circuit), one
browser-side behaviour that contradicts its own stated intent, one test gap, one dead listener.

How this was reviewed: the code at the head was read with `git show` / `git diff` / file reads (the working tree differs
from the head only in `ExchangeAdminWeb.csproj`). Nothing was built, no test was run and no browser was used, as the
instructions require. Framework claims were checked against the public dotnet/aspnetcore source, branch `release/10.0`:
`CircuitHost.cs`, `CircuitRegistry.cs`, `ComponentHub.cs`, `RemoteJSRuntime.cs`, `JSRuntimeExtensions.cs`,
`JSEventRegistry.ts`, `DefaultReconnectDisplay.ts`, `DefaultReconnectionHandler.ts`. No action was denied or prompted.

---

## Finding 1 - A circuit resumed after eviction is a new, unmarked circuit: the server's half of the mark ends without a page load

**Severity: LOW.** The owner's rule is "nothing clears the mark but a new page load". The browser's half of the block
survives (so no click and no typed value can leave the tab), which is why this is not higher; but the server's half does
not, and README says something the code does not do in this case.

**Evidence (head).**

- `Authorization/CircuitAccessNotice.cs:9` - "It goes one way: nothing takes it down, and it ends with the circuit."
- `Program.cs:181` - `builder.Services.AddScoped<CircuitAccessNotice>();` (one per circuit scope; the gate reads only
  this object: `Authorization/CircuitRevocationGate.cs:180` `if (_notice.IsRaised) return Task.CompletedTask;`).
- `ExchangeAdminWeb.Tests/CircuitRevalidationTests.cs:2432-2441` pins that the notice is neither marked nor registered
  for circuit state persistence, so a resumed circuit is always born unmarked.
- `README.md:3134-3135` - "nothing it sends afterwards is run or checked again, also once the directory answers", and
  `README.md:3139-3140` - "and stays until the page is loaded again".
- Framework, release/10.0: `CircuitRegistry.OnEntryEvicted` runs `_ = PauseAndDisposeCircuitEntry(disconnectedEntry);`
  (state is persisted by default when a disconnected circuit is evicted, no option needed);
  `DefaultReconnectionHandler.ts` - "// Try to resume the circuit if the reconnect failed" /
  `const resumeResult = await this.resumeCallback();`; `ComponentHub.ResumeCircuit` -
  `circuitHost = await _circuitFactory.CreateCircuitHostAsync([], circuitClient, baseUri, uri, Context.User, store: null, resourceCollection);`
  (a brand-new circuit host). The app sets no `CircuitOptions` and no custom `Blazor.start`, so the defaults apply.

**Trigger.** A marked tab whose connection stays down longer than the disconnected-circuit retention period (framework
default, three minutes): a laptop that sleeps, a network drop, a VPN change. When the tab comes back its reconnect is
rejected (the circuit is gone) and the client resumes automatically, with no page load.

**Predicted failure.** The server builds a new circuit: a new gate, a new provider and a new, unraised
`CircuitAccessNotice`. Its open check asks the directory, the page's root components are created again (each page's
initialization runs, including whatever it reads at start), and from then on what that never-reloaded document sends -
repaint acknowledgements, script replies, a Back/Forward navigation - is checked and run again, with directory lookups
and log lines, for as long as the tab stays open. If a later check fails the same tab writes a second `Unverified` audit
line and is sent the notice again. In the browser nothing changes: the script's `blocked` flag and its observer live
with the document, so the page stays inert under the notice and the operator still has to reload. So: no write path, no
stale typed value; but "nothing it sends afterwards is run or checked again" and "one check and one audit line for each
tab" are not true of a tab that was away longer than the retention period. I verified the three framework steps in
source; I did not run the sequence end to end in a browser.

**Better approach.** Decide which is meant and pin it with a test. Either say it in README (the server's mark lasts as
long as the circuit; a tab away longer than the retention period gets a new circuit when it returns and stays blocked in
the browser until it is reloaded), or make a blocked document decline to resume, so the framework's own "could not
rejoin, reload" state shows instead of a new circuit. Carrying the mark through circuit state persistence is the third
route, and the suite currently forbids it on purpose.

---

## Finding 2 - On the desktop layout a blocked page cannot be scrolled or selected, which its own stylesheet says it can

**Severity: LOW.** Nothing is written or authorised wrongly. The cost is to the operator the notice is addressed to: it
tells them to "check what it changed before repeating it", and on the layout most operators use, the results below the
fold of the blocked page cannot be reached. Not verified in a browser - derived from the HTML standard's rule for inert
nodes; treat as "confirm in a browser before acting".

**Evidence (head).**

- `Components/App.razor:136-139`:
  ```
  var content = document.querySelector('.app-shell');
  if (content) {
      if (!content.hasAttribute('inert')) { content.setAttribute('inert', ''); }
  ```
- `Components/Layout/MainLayout.razor.css:97-99` - `.app-shell { height: 100vh; }` (at 641px and wider), and
  `:132-136` - `article.content { flex: 1; min-height: 0; overflow-y: auto; }`, described at `:129-131` as "The single
  scroll region for ordinary pages".
- `Components/Layout/MainLayout.razor.css:170-171` - "The overlay lets the wheel through, so the dimmed page can still
  be scrolled and read; only the card takes clicks."

**Trigger.** Window 641px or wider, page content taller than the window (a results table), the tab becomes blocked.

**Predicted failure.** An inert node is hit-tested as if it had `pointer-events: none` and is not selectable. The only
scroll container, `article.content`, is inside the inert `.app-shell`, so the wheel, touch, the scrollbar and the
keyboard no longer reach it; the wheel falls through to the document, which does not scroll because `.app-shell` is
exactly the window's height. The operator can read only what was in view when the tab was blocked, and cannot select or
copy it. Below 641px the document itself scrolls, so there the comment holds.

**Better approach.** Keep the scroll container out of the inert subtree: make the sidebar, the top row, the status frame
and a wrapper around `@Body` inert (and dim those), leaving `article.content` itself hit-testable, so the wheel over the
inert content falls through to it. Or accept the behaviour and correct the comment; README already sends the operator
to the Event Log.

---

## Finding 3 - Nothing executes the browser half, and one freshness assertion cannot fail for the reason its name gives

**Severity: LOW.** The server half is well guarded (see below). These are gaps in what the suite would catch.

**Evidence (head) and what would go unnoticed.**

- `ExchangeAdminWeb.Tests/CircuitRevalidationTests.cs:2559-2574` checks only that a function of the right name is
  defined in the root document; `:2520-2541` checks only the layout's static markup. No test runs the function. Deleting
  `content.setAttribute('inert', '')` (`App.razor:138`), the removal of `hidden` (`:144`), the Reload address
  (`:147`), the observer (`:155-160`), or the `.access-unverified[hidden]` rule (`MainLayout.razor.css:187-189`) fails
  nothing. The server would still drop everything, so this stays fail-closed; what would come back is the symptom this
  slice exists to remove - a tab that looks alive, whose buttons do nothing, with no notice.
- `ExchangeAdminWeb.Tests/CircuitRevalidationTests.cs:1705` - `Assert.False(provider.IsFreshForActivity());` in
  `AFailedCheck_NeverMakesTheTabFresh_WhateverIsRecordedForTheAccountAfterwards`. It passes with `&& !_notice.IsRaised`
  (`MembershipRevalidatingAuthenticationStateProvider.cs:280`) removed: the tab's `_fresh` still holds the aged-out
  answer object and the newly recorded answer is a different object, so the `ReferenceEquals` on `:282` is already
  false. The term is bitten elsewhere (`:1667`, a check under way that confirms after the mark), and this test's
  `Assert.Equal(2, gate.ChecksStarted)` does bite on the gate, so nothing is unguarded - the name over-claims.

**Better approach.** One browser-level test of the function (call it, assert `inert`, the visible notice, the Reload
address, and that all three come back after the DOM is rewritten), or at the least source pins for those lines in the
style the suite already uses for `App.razor`. Rename or re-aim the freshness assertion.

---

## Finding 4 - The `blazor:enhancedload` listener never fires; the re-apply rests on the observer alone

**Severity: LOW.** No wrong result today.

**Evidence (head).** `Components/App.razor:154` - `document.addEventListener('blazor:enhancedload', apply);`. The
framework raises `enhancedload` only to listeners registered through `Blazor.addEventListener`
(`JSEventRegistry.ts`: it calls the registered listeners and dispatches no DOM event; there is no `blazor:`-prefixed
event). The same dead listener already exists for the theme at `App.razor:74` (outside this range).

**Trigger and predicted failure.** None as the code stands: after an enhanced navigation (the only one a blocked tab can
make is Back/Forward) the merge puts the server's values back - removes `inert` and the class, restores `hidden`, resets
the link - and all four are in the observer's filter (`App.razor:155-160`), so `apply` runs and restores them. The
listener would matter only if someone later narrowed the observer trusting it.

**Better approach.** Register through `Blazor.addEventListener('enhancedload', apply)` once Blazor has loaded, or delete
the line and say in the comment that the observer is the mechanism.

---

## Checked and found sound

**Fail-open, path by path** (`Authorization/CircuitRevocationGate.cs`).

- Every message: the mark is read second, after "ended" only (`:177-181`), before the provider check, the open hold and
  the fresh fast path. The fast path cannot pass a marked tab even without that read, because freshness itself includes
  the mark (`provider :280`).
- A message waiting on the failed check, or arriving while it is in flight: both are in the queue when the verdict comes
  and are dropped with the batch (`:289-309`, `confirmed` is false).
- A message that passed the first read just before the mark: it either joins the queue (dropped with the batch, or by
  the drain at `:270-276` if it arrived after the batch was counted), or finds no queue, is not fresh, starts
  `DecideWaitingAsync`, and is drained at the top of the loop before `CheckOnceAsync` - no check, no lookup, no log
  line. The pass-now branch (`:221`) cannot fire for a marked tab.
- Release of a held batch: the mark is read per activity (`:297`, `:308`). The open hold's release reads it after the
  verdict (`:449`). Both are test-reachable only; in production the mark can be set only by this circuit's single
  decide loop (one loop at a time: `_waiting` is created and cleared under `_sync`), so there is no second writer to
  race.
- Reconnect and hand-over: `SetAuthenticationState` clears freshness and never touches the mark. The timer:
  `ValidateAsync` no longer clears anything (`provider :211-224`); its refusal still revokes.
- Nothing passes now that was checked before: the handler, `WaitForCheckAsync` and `HoldAsync` differ from the base only
  by added drops; `FreshHandOver` is stricter.

**Fail-shut beyond the rule.** The notice is raised in exactly two places - the provider's Unverified branch
(`provider :402-404`) and the gate's catch through `MarkUnverified` (`gate :342`) - both inside this circuit's own
activity check. The open check, the timer, a policy, a write's ask and a page request never reach it (no other
reference to `CircuitAccessNotice` exists in the app). Another tab's failure marks a tab only if that tab's own check
joined the same failed lookup, which is its own failed check. The mark revokes nothing, replaces no principal and
cancels nothing. The off switch: with `Enabled` false neither raiser is reachable, and the options object is an
immutable singleton built at startup.

**The gate's catch.** A throwing check is logged once by the gate, the tab is marked through `MarkUnverified` (one
warning, one audit line, never throws - both nested catches verified), Unverified is returned, nothing is rethrown; the
waiters get `null` and return.

**The script call.** `InvokeVoidAsync(identifier, TimeSpan)` binds to the timeout overload, which is `async`, so even a
synchronous throw from the runtime (client offline, circuit disposed) arrives as a faulted task; `ShowNotice` wraps the
call and observes the task (`gate :353-379`), logging at Debug only. It does not block: the runtime's send is not
awaited. `OnConnectionUpAsync` (`:157-163`) is synchronous and cannot throw; the framework transfers the client to the
circuit before it runs the handlers, so the call can be taken. The browser's answer is itself dropped by the gate, so
every call ends as a cancellation after ten seconds, observed. It is sent only when the verdict is Unverified (always
after the mark) or on a reconnect of a raised tab; a marked tab that missed it (disconnected at the time) gets it on
reconnect, and I found no ordering of mark, reconnect and send that leaves a connected marked tab without one.

**The browser function.** The name the server calls and the name the page defines are the same constant, and a test
renders the document to prove it. Missing notice element: the function still blocks the content and does not throw.
`inert` goes only on `.app-shell`; the ended-session island, the error banner and the framework's reconnect display
(appended to `document.body`, shadow root, z-index 10000) are outside it. Every page uses `MainLayout`, so every page
has `.app-shell` and the notice. The re-apply cannot loop (every write is guarded, so one extra observer round finds
nothing to change) and leaks one observer for the document's life. The Reload link is set to the page's own address
without its fragment on every apply, is a plain link with `data-enhance-nav="false"`, and needs nothing from the server.

**Removal of `Clear` and the subscription.** Nothing left expects the notice to come down: no caller, no subscriber, no
README or in-app text (searched for the old wording and for "next confirmed check").

**Seams.** `PastTheFirstRead` and `CheckingForActivity` are internal, null in production, and set only by tests.

**Tests.** I traced each new server-side test against the line it guards: removing the drain at `:270-276`, the
per-activity `marked`, the hold's read, the first read, `MarkUnverified` in the catch, or the provider's raise each
fails at least one test. The four rewritten tests assert the reversed behaviour and drop no coverage that still applies
(no-retry is still held by `MarkedTabAsync`). Not run.

**README** (`:3126-3156`) against the code: the notice text matches `CircuitAccessNotice.Message` exactly; one check
and one audit line per tab, the script call and its repeat on reconnect, the timer's continued role, the lost prompt
(a timed-out interop call is a cancellation, which the framework does not treat as fatal), the upload that ends the tab
a minute later, and the "leave this page?" question all match. The one exception is Finding 1.

**Within the rule, noted only.** A batch whose single deadline is already spent when its check begins (a batch
re-decided after a hand-over, or one that waited behind more than 60 seconds of synchronous work) is Unverified without
a lookup and marks the tab; that is the existing deadline rule with the new consequence. Once the timer has ended a
marked tab, its next message logs the one "refusing" warning, because "ended" is read first.

## Not done

No build, no test run, no browser run. The browser claims in Findings 1, 2 and 4 rest on source and the HTML standard,
not on observation.
