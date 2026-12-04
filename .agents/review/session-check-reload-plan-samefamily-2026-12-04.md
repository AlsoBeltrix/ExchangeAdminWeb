# The reload-required amendment to the session-check plan, commit cc8cccd5 - same-family review, verbatim

Reviewer: a fresh Claude agent on Opus 5.5 (the author was Fable 5.2), read-only, blind; base 46504a2d .. head cc8cccd5 (branch `plan/session-check-reload`); 2026-12-04. SAME-FAMILY: the Codex harness could not run (its settings file is damaged, `.agents/state.md` Blockers). Prompt: the session scratchpad's `codex\prl-plan-review-prompt.txt`. Triage: `.agents/review/reviewer-comparison.md`.

---

REVIEW - docs/SessionCheckOnAction-Plan.md amendment, range 46504a2d..cc8cccd5 (branch plan/session-check-reload)
Reviewer: Claude (Opus 5.5), read-only. This is a same-family review: record it as same-family.

CAPABILITY PROOF
(1) AGENTS.md at cc8cccd5, first heading: "# Agent Guidance"
(2) git rev-parse cc8cccd5 -> cc8cccd5538c4b67702bd06d58a9ce4e14c56619

Method: I read the plan at the head in full (sections 4a, 5.6, 5.7, 5.8, 5.9, 5.11, 5.12, 7, 8, 9, 10 (slices 3, 3b, 3c, 4), 11, 12, 14, 15, 16 and the Exec summary). I checked its line citations against the head with git show: Authorization/CircuitRevocationGate.cs, Authorization/MembershipRevalidatingAuthenticationStateProvider.cs, Authorization/CircuitAccessNotice.cs, Components/Shared/SessionEndedNotice.razor, Components/App.razor, Components/Layout/MainLayout.razor, Components/Shared/InFlightWorkGuard.razor, Components/Shared/UnsavedChangesGuard.razor, Services/Progress/ActivityProgress.cs, the CircuitRevalidationTests test names at the cited lines, README lines 3096-3125, and the download sites in BitLockerRecovery, Comms10k, DefenderEndpointDevices, MessageTrace, MessageTraceReports, Migration (3366) and AdminEventLog. I checked these in the public dotnet/aspnetcore release/10.0 source: Renderer.GetErrorHandledTask, ComponentBase.CallStateHasChangedOnAsyncCompletion, RemoteJSRuntime.BeginInvokeJS, CircuitClientProxy.SendCoreAsync, Web/Routing/NavigationLock.cs and Web.JS DefaultReconnectDisplay.ts. Tool output came back compressed: articles and some words were dropped from prose and code comments. That loses no line structure or identifiers, but where I quote, I quote the substance.

======================================================================
(1) FINDINGS
======================================================================

F1. A cancelled browser call that escapes a click handler does not end the circuit; the plan says it does in three places
Severity: MEDIUM. The claim is false against the framework. Two places rest on it: 5.11's account of what happens to running work and section 15's risk entry, and README text will be written from both. It also inflates the stated benefit of slice 3c. It opens no fail-open path, which is why it is not HIGH.
Evidence:
- Plan 5.11, "Work already running", bullet 3: "A handler with no catch lets it escape, and an escaped exception ends the circuit ... which asks every activity still running on that tab to cancel ... the latch also reaches an answer that arrives after the directory is back. Slice 3c closes it for the twelve audited downloads". The 5.12 table says, row 1: "the other seven let it escape the click handler, which ends the circuit", and rows 3 and 4: "The exception escapes the click handler". Section 15 says: "Work running on a latched tab can be asked to cancel ... or by a lost answer that escapes a click handler and ends the circuit".
- Plan section 9 says the timed-out call ends as a cancellation: `tcs.TrySetCanceled(cancellationToken)`. An async handler that lets a TaskCanceledException escape ends in the Canceled state.
- The framework ignores a cancelled handler task. aspnetcore release/10.0, Renderer.cs GetErrorHandledTask: `catch (Exception ex) { // Ignore errors due to task cancellations. if (!taskToHandle.IsCanceled) { HandleExceptionViaErrorBoundary(ex, owningComponentState); } }`. ComponentBase.cs CallStateHasChangedOnAsyncCompletion: `catch { // Ignore exceptions from task cancellations, but don't bother issuing a state change. if (task.IsCanceled) { return; } throw; }`.
- Example at the head: BitLockerRecovery.razor 529 `await JS.InvokeVoidAsync("downloadFile", ...)` has no catch, so a time-out there makes the handler task Canceled. It is swallowed: the circuit stays up and the audit line at 533-540 is simply skipped.
- The BlockedSenders.razor 362-367 comment is true of exceptions that are not cancellations, not of these.
Predicted failure if built as written: the README and section 15 tell administrators that a lost download answer can tear the tab down and cancel other work on it. It cannot. The real path that can end a circuit is a non-cancellation exception, for example an upload stream's time-out, which the plan does not single out. Slice 3c is credited with removing a circuit-teardown path that does not exist for downloads.
Smallest change: in 5.11, 5.12 and section 15, replace "escapes the click handler, which ends the circuit" with "ends the handler as a cancellation, which the framework ignores: the line after the await is skipped and the circuit stays up". Keep circuit teardown only for causes that are not cancellations (name the upload time-out if the builder confirms it), and drop "Slice 3c closes it" from 5.11.

F2. The "leave this page?" prompt depends on an acknowledged repaint, so on a latched tab it can be missing or stale
Severity: MEDIUM. 5.11 and item 11 of section 14 promise the browser asks first where a page told it to. On a latched tab that is not reliably true, and the reload this change requires is exactly what cancels foreground work.
Evidence:
- Plan 5.11, "The Reload control": "Where the page had asked the browser to confirm leaving - unsaved settings (UnsavedChangesGuard.razor 11), foreground work still running (InFlightWorkGuard.razor 28) - the browser asks its own 'leave this page?' first".
- Both guards use `<NavigationLock ConfirmExternalNavigation=...>` (InFlightWorkGuard.razor 28, UnsavedChangesGuard.razor 11).
- aspnetcore release/10.0 Web/src/Routing/NavigationLock.cs turns the browser prompt on and off only in `IHandleAfterRender.OnAfterRenderAsync`: `await JSRuntime.InvokeVoidAsync(NavigationLockInterop.EnableNavigationPrompt, _id);`, and the else branch disables it.
- OnAfterRenderAsync runs only when the browser's acknowledgement of that repaint is handed on. The plan itself says this, in 5.11 and in the 5.6 table row "That repaint's after-render work does not run".
Predicted failure:
- (i) Foreground work whose starting repaint was not yet acknowledged when the tab latched never enables the prompt. The operator presses Reload, gets no question, and the run is asked to cancel.
- (ii) The usual case. A value typed during the failure never reached the server, so HasUnsavedChanges never turned true and the reload discards it without asking. The owner accepted this loss.
- (iii) A run that finishes after the latch never disables the prompt, so the browser asks "leave?" about work that is already over.
- Item 11 calls the function by hand on a healthy tab, where every acknowledgement passes, so it cannot show (i) or (iii).
Smallest change: in 5.11, restate the prompt as a limit: "the browser asks first only if the page had already enabled its prompt before the tab latched; a run started in the repaint the latch dropped is not protected, and a prompt enabled before the latch stays until the reload." Add the same sentence to section 15. Do not add a mechanism.

F3. Nothing guards the name of the browser function the server calls
Severity: MEDIUM. The plan names this failure itself in section 15: "Were the function missing from the page, the tab would be dead with nothing to say why". Its listed guards do not cover a mismatch between the name the server calls and the name the page defines.
Evidence:
- Slice 3b tests: "the page as the server first draws it - rendered layout ...: the notice element there, hidden, with the words and Reload link". The function sits in "the page's own script", next to downloadFile in Components/App.razor 102-120. That is the root document, not the layout.
- The notice-route test uses "a recording script runtime", which records whatever name the server passes.
- Section 14, item 8 calls the function by hand under the name the administrator is given.
Predicted failure: rename the function on one side only, and every test and every dev item passes. On the first real failure every latched tab goes dead with no notice. That is the plan's own biggest risk, and only item 13 would show it, after the fact.
Smallest change: in slice 3b, add one assertion that the identifier the server invokes, taken from the same constant, is defined by a script in the rendered App document. Add the matching mutation: rename the function in App.razor only.

F4. The Exec summary does not say that the reload it requires can cut a run partway, at a moment the operator cannot see
Severity: MEDIUM. The mandate is that the Exec summary tells the owner everything that changes for an administrator. The body states this. The Exec summary only implies it through the quoted notice text.
Evidence:
- Exec summary: "Work tab had already started on server not stopped, but its progress may no longer reach screen". Cost line: "every tab sent something ... must be reloaded, and what was typed there and not yet submitted lost".
- 5.11: "A reload ends the old circuit, and that asks foreground work still running there to cancel". Also: "Its progress may not reach the screen: ... after ten the framework sends no more".
- ActivityProgress is per circuit (Services/Progress/ActivityProgress.cs 275-287 cancels the circuit's stragglers on disposal), so no other tab shows that run's progress either.
- Section 15 adds that "what a finished run left on the screen" is lost with the reload. The Exec Cost line does not say that.
Predicted failure: an administrator whose tab latched mid-run cannot tell when the run has finished, and the only way forward cuts its remaining rows. Before the amendment, he could leave the tab alone until it finished. The owner approved "a reload of every tab" without being told plainly that the reload can stop a run partway, or that a finished run's results on screen go with it.
Smallest change: add one sentence to the Exec summary Cost: "If a run was going on that tab, the screen may stop showing its progress, and the reload stops whatever is left of it; what a finished run showed on the screen is lost with the reload." If the owner wants more, that is Question 1 below.

F5. Slice 3c's rule records a disclosure that may never have left the server
Severity: MEDIUM. Slice 3c is not approved. But the Exec summary recommends it on a premise the plan itself contradicts, and the owner's yes would rest on that premise. It touches audit meaning, a published interface.
Evidence:
- 5.12, "The rule": the line is written "once the call has been issued without an immediate fault ... What it records is that the app released that data to that operator's browser, which is what happened whichever way the answer goes".
- 5.11: "When the browser was not connected at that moment the call is lost".
- aspnetcore release/10.0 CircuitClientProxy.SendCoreAsync throws only when `Client == null`. It never checks `Connected`; per the source, SetDisconnected leaves Client in place, so the send goes to the dead connection and raises no immediate fault. RemoteJSRuntime.BeginInvokeJS throws only when `_clientProxy is null`, which is the permanently disconnected case.
Predicted failure: during a transient disconnect, slice 3c writes `success: true` "released to the browser" for a file, for example a BitLocker key CSV, that never left the server's socket.
A second, smaller point. The slice 3c tests require, for a script error, "today's failure report, after the line". On the three pages that write a failure line today (DefenderEndpointDevices.razor 1118-1120, MessageTrace.razor 1365, MessageTraceReports.razor 297-298), one export would then produce a success line followed by a failure line. The Exec summary does not tell the owner that.
Smallest change: in 5.12 and in the Exec summary's recommendation, say that the line records "the file was sent on the tab's connection", which may have been down, not "released to the browser". For the three pages, state which single line a script error leaves, or say plainly that it leaves both. Also correct the Exec phrase "changes nine pages and nothing else": the body adds a shared hand-over helper, a base app version bump and README text.

F6. The framework's reconnect overlay and the inert re-apply can fight
Severity: LOW. UI only. The server drops everything regardless, and the browser's own reload always works.
Evidence:
- aspnetcore release/10.0 DefaultReconnectDisplay.ts appends a host div to document.body when it shows: `this.document.body.appendChild(this.host)`. That host carries the Retry and Resume buttons.
- Plan 5.11: the function keeps `inert` on "the rest of the page" and re-applies it "from a MutationObserver".
- Section 14, item 10 expects the operator to press "Retry if the browser offers it".
Predicted failure: a re-apply that inerts every new child of body also inerts the reconnect overlay's Retry and Resume. One that does not lets the overlay sit over the notice's Reload link. Either way the tab leaves the operator stuck until he presses F5.
Smallest change: in 5.11, state that the function never sets inert on the framework's reconnect host, and that the notice stays above the page content but below that overlay. Item 10 already exercises it.

F7. The latch spreads the "interval shorter than a lookup" risk to every tab, and a hand-over mid-release can latch while the directory is healthy
Severity: LOW. These are fail-shut paths outside an outage. The owner's cost covered "a passing failure", not a healthy directory.
Evidence:
- 5.2 says an answer that "arrives already older than the interval is recorded and not usable: waiters are Unverified". With the latch, every not-fresh tab then latches permanently. Section 15's risk line, "An interval shorter than a lookup makes every check Unverified", was not updated for the latch.
- Gate 246-251 carries `since` into a new check when the hand-over changes part-way through a release. Gate 276-280 then gives the new check `LookupTimeout - elapsed`, or `deadline.Cancel()` when that is spent. Provider 369-373 turns that into Unverified, and under 3b Unverified latches. So a reconnect during a long but successful wait can latch the tab although the directory answered.
Smallest change: in section 15, extend the risk line with "and each such tab latches and must be reloaded". Add a stated limit: "a check re-made after a reconnect inside an already long wait can run out of time and latch the tab." No mechanism.

F8. Small unstated changes for the audit reader and for the period before slice 4
Severity: LOW. These are omissions, not false claims.
- (a) The tab now writes one Unverified/Activity line for its whole life, not one per time the notice comes up. Each reload made during an outage still writes its own PageRequest Unverified line (section 15 says so), and the notice now tells operators to reload. The Exec summary says neither.
- (b) Until slice 4, the timer's "two failed reads in a row end the session" still runs (provider 213-215 comment; section 15, "Between slices 1 and 4"). Between 3b and 4, an outage longer than two intervals can still end sessions, latched tabs included. The amended paragraph's "No session is ended" holds once slice 4 lands; 5.11's timer paragraph mentions only the timer's refusal.
Smallest change: one clause in each place. In the Exec summary: "one audit line per tab; each reload during an outage is refused and audited as today". In 5.11's timer paragraph: "and its two-failed-reads rule still ends sessions until slice 4".

F9. Test gaps in slice 3b
Severity: LOW.
- (a) Nothing tests 5.11's "What does not" list: a shared ask or a page's own ask that could not be made, and the open check, set no latch. A mutation that latches on the open check's failure would pass.
- (b) The "window" test uses "a notification" fired when the notice comes up, yet 3b removes the only subscriber (SessionEndedNotice). The plan should say that the Changed event, or a test seam, stays for the test.
Smallest change: add one test, "open check fails / policy fails -> notice not latched", with the matching mutation. Name the seam.

======================================================================
CHECKED AND FOUND SOUND
======================================================================
- (a) Fail-open, every path the mandate lists:
  - A message waiting on the failed check, or arriving while the check is in flight, is in the queue and dropped. The batch is counted after the verdict (gate 239-241), and rule 3's loop reads the latch before it starts a check and before each release.
  - No message can arrive between the failure and the mark: the provider raises before it returns Unverified (provider 403-405). The plan moves the gate's catch (286-291) into the latch.
  - A check made for a replaced principal never returns. The provider loops (380-381: `continue`), so "applied only while the principal is still the tab's" opens no unlatched drop.
  - The fast path (159-160) and the pass under the lock (183-187) both need a fresh tab. A failed check never writes `_fresh`, and a stale `_fresh` cannot match, because both `_handed` and the recorded answer are compared by reference (provider 279-286).
  - The open hold's release (356-362) is covered by the plan's added latch read.
  - A reconnect of the same circuit keeps the per-circuit flag, and the hand-over (147-161) touches only `_handed`/`_fresh`.
  - A resumed circuit is new and passes its own open check.
  - The off switch is a startup option (CircuitRevalidationOptions record, CircuitRevalidationSettings.cs 232), and no latch can be set with it off.
  - I found no message that now passes without a check that had one before.
- (c) The script route, against the framework:
  - RemoteJSRuntime.BeginInvokeJS sends on `_clientProxy.SendAsync("JS.BeginInvokeJS", ...)` with no render buffer and no dispatcher assertion. The off-dispatcher assumption holds as far as that file goes.
  - The call is lost, not thrown, on a transiently disconnected circuit, which supports the resend from OnConnectionUpAsync.
  - It throws JSDisconnectedException once the circuit is permanently disconnected, and slice 3b's "script runtime throws" test covers that.
  - The late or dropped reply is ignored after the cancellation (plan section 9). A cancelled task raises no unobserved-exception event.
- (e) Reversing the timer's ClearNotice (provider 222-225) breaks nothing else I found. Its only other effects were re-raising and re-auditing on a later outage, and the latch makes those moot.
- Section 4a's line citations match the head: gate, provider, notice, SessionEndedNotice, App.razor, MainLayout, InFlightWorkGuard, ActivityProgress, BlockedSenders, and the test names at 1202, 1363, 1540, 1800, 1815, 1962, 1975 and 1992.
- (i) 5.12's counts hold: nine exports with the audit line after the await, plus three with a failure line, on 6 + 3 = 9 pages. Comms-10k catches (490), MessageTrace's cancellation catch is filtered to the activity's own token (1349), so a time-out reaches the failure line (1362-1365), and MessageTraceReports sets handedOver before the await (260-262). Its description of today is true apart from F1.
- The notice text meets the note limit: three sentences, about 220 characters.
- (g) Slice 3b can merge alone. The function, the element and the gate change all ship in it, and the timer keeps running. Slice 4 as amended stays consistent.

COULD NOT CHECK
- Browser behaviour (inert, the MutationObserver re-apply, enhanced navigation, back/forward, field restoration): the plan rightly defers these to section 14, items 8-11.
- Whether every inbound message type, upload chunks included, goes through HandleInboundActivityAsync in the exact build the app runs. This was slice 3's claim and I did not re-fetch CircuitHost.cs.
- Whether an upload stream's time-out surfaces as a non-cancellation exception: it matters to F1's replacement wording.
- The README rewrite: not written yet.
- Line numbers in the 5.12 table for DhcpAuthorization, NamedLocations, Migration 4962/5040, the four unaudited exports beyond AdminEventLog, and the six sample sites: not individually re-read.

DANGEROUS-IF-FALSE ASSUMPTIONS (labelled in the plan; not defects for being assumptions)
- "A resumed circuit redraws every field from the new state" is said to be "closed by the browser's own flag". That flag is set only if the notice call reached the browser. If the tab latched while disconnected and the circuit was then evicted and resumed, there is no flag, and the stale-field problem (a) rests on this assumption alone.
- "The framework build matches release/10.0 in the lines quoted." The existing tripwire pins only the major version.

======================================================================
(2) VERDICT
======================================================================
Slice 3b is close to ready. I found no CRITICAL or HIGH defect: the fail-open analysis holds against the code.
(a) BLOCKS (correct in the plan before building, because the builder and the README work from it):
  - F1: the false claim that a lost download answer ends the circuit (5.11, 5.12, section 15).
  - F4: one added sentence in the Exec summary, because the owner is bound only by it.
(b) Can be settled when the slice is built and its code reviewed: F2 (restate as a limit), F3 (the identifier test), F6, F7, F8, F9. F5 belongs to slice 3c and must be corrected before the owner is asked again for its yes, but it does not affect 3b.

======================================================================
(3) QUESTIONS THAT REMAIN OPEN FOR THE OWNER
======================================================================
1. When a tab is blocked while a run is still going and its screen has stopped showing progress, is it enough that the notice says reloading can stop the run, or should it tell the operator to wait and say where to see that the run has finished?
2. (Only if slice 3c is pursued.) Should an export's audit line say the file was sent even when the operator's connection was down at that moment and the file may never have reached the browser?
