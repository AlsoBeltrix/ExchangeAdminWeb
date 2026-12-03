# Session check on action, slice 3, merge 4555a33f - Codex review, verbatim

Reviewer: codex-commercial / `gpt-6.2-astra` / xhigh; read-only, blind; base e0444cd3 .. head 4555a33f; 2026-12-02; one general pass with the fail-open lens. Triage: `.agents/review/reviewer-comparison.md`.

---

1. The first heading in `AGENTS.md` at the reviewed head is `# Agent Guidance`.
2. `git rev-parse 4555a33f` printed `4555a33f2bcf7bfc4b2f7826fb2fc5267fd799ac`.

**I found fail-open paths in principal replacement and queued activity release.** I also found a production write that can use a different option from the one displayed after a directory outage. I reviewed the local base-to-head diff and the code at the head. This was a static review. I ran no builds, tests, or scripts, made no repository changes, and used no network.

### HIGH — A reconnect can make the previous principal’s answer look fresh for the replacement

The host setter runs `Interlocked.Increment(ref _generation)`, clears `_fresh`, copies the incoming principal, and only then calls `SetAuthenticationState(...)`. A concurrent check can therefore read the **new generation and the old authentication state**. Its later `generation != Volatile.Read(ref _generation)` test passes, and it publishes `new Freshness(userSid, answer, generation)`. Subsequent clicks can take the fast path for the lifetime of the old account’s answer. Conversely, the `Refused` branch applies its result without checking the generation at all, so an old account’s refusal can end the replacement’s session. [MembershipRevalidatingAuthenticationStateProvider.cs, lines 148–154](D:/source/ExchangeAdminWeb/Authorization/MembershipRevalidatingAuthenticationStateProvider.cs:148) · [lines 296–303](D:/source/ExchangeAdminWeb/Authorization/MembershipRevalidatingAuthenticationStateProvider.cs:296) · [lines 330–355](D:/source/ExchangeAdminWeb/Authorization/MembershipRevalidatingAuthenticationStateProvider.cs:330)

Publish the generation and authentication-state task together as one snapshot. Apply confirmation, refusal, or an outage notice only if that snapshot still owns the circuit. The reconnect test finishes the handover before releasing the old directory answer, so it misses the split publication. [CircuitRevalidationTests.cs, lines 1565–1576](D:/source/ExchangeAdminWeb/ExchangeAdminWeb.Tests/CircuitRevalidationTests.cs:1565)

### HIGH — The gate keeps admitting new activity to a batch whose confirmation has expired

`batch.Queue.Enqueue(waiting)` remains available while the gate drains the queue. The gate computes `var confirmed = outcome == ActivityCheckOutcome.Confirmed` once, then releases each item with `confirmed && !_revocation.IsRevoked ? Start(next) : null`. If another tab records a membership removal while the first handler starts, an activity arriving **after that removal was recorded** can join the old batch and run. Recording an account answer does not itself set this circuit’s revocation flag. A reconnect or disposal during the drain likewise leaves the saved Boolean intact. [CircuitRevocationGate.cs, lines 177–193](D:/source/ExchangeAdminWeb/Authorization/CircuitRevocationGate.cs:177) · [lines 229–243](D:/source/ExchangeAdminWeb/Authorization/CircuitRevocationGate.cs:229)

Close batch membership when the verdict arrives. Bind release to the checked principal, account answer, and circuit lifetime. Preserve FIFO order while sending outstanding activity through a new check if those change. The existing FIFO test already introduces a late arrival during the drain, but keeps the principal and answer unchanged. [CircuitRevalidationTests.cs, lines 1414–1433](D:/source/ExchangeAdminWeb/ExchangeAdminWeb.Tests/CircuitRevalidationTests.cs:1414)

### HIGH — Activity can pass without an identifiable authenticated operator

For an opened tab, `copy.Identity?.IsAuthenticated != true` immediately returns `ActivityCheckOutcome.Confirmed`. A previously authorized page handed an anonymous principal can therefore continue dispatching events against its cached page state. There is a second path for an ambiguous authenticated principal. `Prepare` uses `user.FindFirst(ClaimTypes.PrimarySid)` across identities. If the stricter `AccountSidOf(copy!)` later rejects the identity combination, the provider merely skips writing `_fresh` and still returns `Confirmed`. An answer for a secondary identity can consequently release the current activity. [MembershipRevalidatingAuthenticationStateProvider.cs, lines 303–318](D:/source/ExchangeAdminWeb/Authorization/MembershipRevalidatingAuthenticationStateProvider.cs:303) · [lines 336–343](D:/source/ExchangeAdminWeb/Authorization/MembershipRevalidatingAuthenticationStateProvider.cs:336) · [OperatorAccessCheck.cs, lines 869–875](D:/source/ExchangeAdminWeb/Authorization/OperatorAccessCheck.cs:869)

Require an authenticated principal with one unambiguous account SID before releasing activity on an opened privileged tab. Preserve the intended “nothing to confirm” outcome for an identifiable authenticated operator who holds no consulted grants.

### HIGH — A dropped field update can change what a later confirmed write does

Cloud Password Reset binds its checkbox with `@bind="forceChangeAtNextSignIn"`. At confirmation it takes `resetForceChange = forceChangeAtNextSignIn`, then passes that value to `ResetPasswordAsync`. Suppose the server holds `false` and the operator ticks the checkbox. If the gate drops that change event, the browser can show a tick while the server still holds `false`. A later confirmation after recovery can reset the password without requiring a change at next sign-in. The confirmation prompt names the target and delivery destination but does not repeat this option. [CloudPasswordReset.razor, lines 153–159](D:/source/ExchangeAdminWeb/Components/Pages/CloudPasswordReset.razor:153) · [lines 182–198](D:/source/ExchangeAdminWeb/Components/Pages/CloudPasswordReset.razor:182) · [line 391](D:/source/ExchangeAdminWeb/Components/Pages/CloudPasswordReset.razor:391) · [line 580](D:/source/ExchangeAdminWeb/Components/Pages/CloudPasswordReset.razor:580) · [CircuitRevocationGate.cs, line 242](D:/source/ExchangeAdminWeb/Authorization/CircuitRevocationGate.cs:242)

After dropping input, invalidate pending write confirmations and resynchronize the displayed form before enabling submission. Bind the final confirmation to the exact values the administrator reviewed.

### HIGH — Dropped render acknowledgements can leave a recovered tab unable to repaint

The README explicitly includes “the browser’s reply to a repaint” among the messages discarded. The gate completes each dropped activity with `null`, and the notice itself depends on `_ = InvokeAsync(StateHasChanged)`. If an active job produces enough renders during an outage to fill Blazor Server’s bounded unacknowledged-render buffer, and the gate consumes all corresponding acknowledgements, the renderer has no room to send the next batch. AD can recover and a new click can pass while the browser still shows old controls, progress, or results. The notice component’s source-text test cannot detect this condition. [README.md, lines 2834–2847](D:/source/ExchangeAdminWeb/README.md:2834) · [CircuitRevocationGate.cs, line 242](D:/source/ExchangeAdminWeb/Authorization/CircuitRevocationGate.cs:242) · [SessionEndedNotice.razor, lines 46–48](D:/source/ExchangeAdminWeb/Components/Shared/SessionEndedNotice.razor:46) · [CircuitRevalidationTests.cs, lines 1648–1656](D:/source/ExchangeAdminWeb/ExchangeAdminWeb.Tests/CircuitRevalidationTests.cs:1648)

Provide a client/server resynchronization path that can recover render bookkeeping after confirmation without replaying user actions. Verify recovery with a real circuit whose render buffer filled during the outage.

### MEDIUM — A delivered download can be reported as failed and lose its audit entry

The notice says “what you asked for was not carried out.” For a Blocked Senders export, the browser executes `link.click()` before returning its interop reply. If that reply is the activity dropped, the file can already be delivered. The server times out at `await JS.InvokeVoidAsync("downloadFile", ...)`, skips the subsequent `Audit.LogModuleAction(... "ExportCsv" ...)`, and disposes the progress handle as `Complete(false, "This did not finish.")`. The administrator receives an inaccurate result and the export audit is missing. [CircuitAccessNotice.cs, lines 15–17](D:/source/ExchangeAdminWeb/Authorization/CircuitAccessNotice.cs:15) · [App.razor, lines 113–118](D:/source/ExchangeAdminWeb/Components/App.razor:113) · [BlockedSenders.razor, lines 274–279](D:/source/ExchangeAdminWeb/Components/Pages/BlockedSenders.razor:274) · [ActivityProgress.cs, lines 421–424](D:/source/ExchangeAdminWeb/Services/Progress/ActivityProgress.cs:421)

Describe the blocked message without asserting the outcome of an earlier operation. Record export dispatch and handle a missing receipt as an unknown delivery outcome.

### MEDIUM — The advertised 60-second hold has no end-to-end deadline

The authentication-state read gets its own `WaitAsync(_options.LookupTimeout, ...)`. The subsequent directory check gets another full timeout, and `continue` starts both over on a generation change. A state that resolves near its deadline followed by a slow directory read can hold every queued action for nearly two minutes. Repeated principal replacement can extend that further. The README promises “at most 60 seconds.” [MembershipRevalidatingAuthenticationStateProvider.cs, lines 287–318](D:/source/ExchangeAdminWeb/Authorization/MembershipRevalidatingAuthenticationStateProvider.cs:287) · [lines 330–334](D:/source/ExchangeAdminWeb/Authorization/MembershipRevalidatingAuthenticationStateProvider.cs:330) · [OperatorAccessCheck.cs, lines 315–333](D:/source/ExchangeAdminWeb/Authorization/OperatorAccessCheck.cs:315) · [README.md, lines 2838–2839](D:/source/ExchangeAdminWeb/README.md:2838)

Give the batch one deadline covering state acquisition, directory comparison, and principal replacement. At expiry, release the waiters with the unverified outcome.

### MEDIUM — A fast directory outage still writes a warning per sequential click

The notice suppresses duplicate audit entries, but every new failed lookup logs `"The directory lookup for {Account} failed: {Failure}"`. When failures return before the next click or repaint acknowledgement, each starts another lookup and emits another warning, in addition to the intentional check-start information line. The test named `ASecondFailureWritesNoLine` verifies `Assert.Single(h.AuditEvents())`; its shared `OperatorAccessCheck` uses the default null logger. The README’s “checked at most once per interval” claim for repainting tabs also fails during this retry pattern. [OperatorAccessCheck.cs, lines 715–719](D:/source/ExchangeAdminWeb/Authorization/OperatorAccessCheck.cs:715) · [CircuitRevocationGate.cs, lines 214–215](D:/source/ExchangeAdminWeb/Authorization/CircuitRevocationGate.cs:214) · [CircuitRevalidationTests.cs, lines 1383–1389](D:/source/ExchangeAdminWeb/ExchangeAdminWeb.Tests/CircuitRevalidationTests.cs:1383) · [line 2378](D:/source/ExchangeAdminWeb/ExchangeAdminWeb.Tests/CircuitRevalidationTests.cs:2378) · [README.md, lines 2846–2851](D:/source/ExchangeAdminWeb/README.md:2846)

Deduplicate or rate-limit repeated lookup warnings by account and outage. Capture the shared checker’s production log path in the test and qualify the repaint-frequency claim.

### LOW — A successful timer confirmation leaves the outage notice visible

The README promises the notice lasts “until its next confirmed check.” The retained timer’s successful path only executes `_grants.UnionWith(result.Grants)` and `return true`. An idle tab can therefore keep displaying the outage warning after its own timer has obtained a fresh confirming directory answer. [README.md, lines 2842–2845](D:/source/ExchangeAdminWeb/README.md:2842) · [MembershipRevalidatingAuthenticationStateProvider.cs, lines 202–214](D:/source/ExchangeAdminWeb/Authorization/MembershipRevalidatingAuthenticationStateProvider.cs:202)

Clear the notice when the timer obtains a genuine confirmation for the current principal. Distinguish that from the timer’s permitted fallback to an older answer after a failed read.

### LOW — New tests leave live revalidation timers behind

`OpenedTabAsync` creates and signs in a real provider. Several callers discard it with `var (gate, _)`, while harness cleanup is only `public void Dispose() => _temp.Dispose();`. In a long test run, those providers can wake after their fixture directory has been deleted and revalidate against torn-down state. [CircuitRevalidationTests.cs, lines 1163–1167](D:/source/ExchangeAdminWeb/ExchangeAdminWeb.Tests/CircuitRevalidationTests.cs:1163) · [line 1205](D:/source/ExchangeAdminWeb/ExchangeAdminWeb.Tests/CircuitRevalidationTests.cs:1205) · [line 2411](D:/source/ExchangeAdminWeb/ExchangeAdminWeb.Tests/CircuitRevalidationTests.cs:2411)

Have the harness own and dispose the providers and logger factory before deleting its temporary store.

### What checked out

With a stable principal and account answer, the fast path checks the exact recorded answer object and its age. Exact-interval expiry forces a check. Overlapping waiters share one check and start once in FIFO order, with each caller observing its own handler task. A normal directory refusal marks revocation before auditing and signing out. An ordinary unverified result drops the batch, preserves the principal and captured grants, and raises one circuit audit entry while the notice stays up. Disposal during an outstanding directory wait releases that wait. The enabled gate refuses an unexpected provider, and the off-switch bypasses the activity check. [CircuitRevocationGate.cs, lines 148–162](D:/source/ExchangeAdminWeb/Authorization/CircuitRevocationGate.cs:148) · [lines 202–246](D:/source/ExchangeAdminWeb/Authorization/CircuitRevocationGate.cs:202) · [MembershipRevalidatingAuthenticationStateProvider.cs, lines 262–267](D:/source/ExchangeAdminWeb/Authorization/MembershipRevalidatingAuthenticationStateProvider.cs:262) · [lines 345–385](D:/source/ExchangeAdminWeb/Authorization/MembershipRevalidatingAuthenticationStateProvider.cs:345)

I would fix principal publication and batch release first. Both can dispatch privileged page activity after the evidence that authorized it has changed.
