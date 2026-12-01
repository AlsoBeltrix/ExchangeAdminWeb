# The session check is made when the operator does something, not on a five-minute timer

Status: Draft - awaiting owner approval
Owner: Michael
Last verified against code: branch `plan/session-check-on-action`, cut from master `c2eb5148` (app 2.37.41) / 2026-12-01
Evidence: `Authorization/MembershipRevalidatingAuthenticationStateProvider.cs`, `Authorization/CircuitRevocationGate.cs`,
`Authorization/CircuitMembershipRevalidator.cs`, `Authorization/CircuitRevocation.cs`,
`Authorization/CircuitRevalidationSettings.cs`, `Middleware/PageRequestRevalidationMiddleware.cs`,
`Services/AuthorizationRecheck.cs`, `Services/ExchangeServiceBase.cs` (`CsvRunPermission`),
`Services/Jobs/JobAuthorization.cs`, `Services/OperatorMembershipDirectory.cs`, `Services/DomainControllerLocator.cs`,
`Services/DirectoryFailure.cs`, `Components/Shared/SessionEndedNotice.razor`, `Components/Shared/GlobalProgress.razor`,
`Program.cs`, `.agents/review/findings/aud-a29c.md` (the circuit pipeline, traced against the framework source).
Authority: subordinate to `docs/ProjectConstitution.md` and `AGENTS.md`. Approval: none yet. The owner's "yes" of
2026-12-01 (`.agents/decisions.md`, "plan a session check made when the operator does something") authorises this
document only; no code until he approves the exec summary below.

## Exec summary

**What changes.** Today a timer asks Active Directory about every open tab every five minutes, used or not.
This plan removes the timer. The app asks when an operator does something - opens a page, clicks, searches,
submits a change, or a long run reaches its next write - and only if its last answer for that account is more
than five minutes old.

**What an operator sees.**
- Disabled, or removed from a group their access came from: the action is refused, the tab shows "This session
  has ended" and the refusal is audited, as today.
- Active Directory cannot be asked, even after trying a second controller: that one action is refused with
  "Your access could not be verified just now. Nothing was changed. Try again." Nobody is signed out. A page
  being opened at that moment is not shown, or shows the error banner with its Reload link.
- The first action after five quiet minutes waits for one directory read: one to three seconds (an estimate,
  from one measurement on dev), up to 60 if a controller hangs. Steady work meets that pause every five minutes.

**What you get.** No directory reads for untouched tabs (except one watching its own running Comms-10k job, or
one the browser reloads by itself after an app restart). Nobody signed out by a controller reboot. Less code.

**What is removed.** The timer; "two failed reads in a row end the session"; the fallback to an older answer;
the hold on a newly opened tab; the timing logic at a check's 60-second limit, where five reviews in a row each
found a fault; the sharing of one controller search between checks made in the same second. The retry on
another controller, the off switch and the five-minute setting stay. No new setting.

**How long a removed operator can still act.** At most five minutes, as today. What differs:
- An untouched tab is no longer ended in the background. It keeps showing what it showed, and its progress bar
  and job lists keep updating, until someone touches it; that action is refused.
- Access that is given back is noticed within five minutes (today: at the next page load).
- Unchanged: a permission CSV run stops at its next row; a write already sent cannot be called back; a job the
  server runs after the tab is closed is not checked against Active Directory.

**What it costs.** Six small slices, all shared code: the session check, the controller retry, README. No modules.

**Biggest risk.** The app must tell a click from the automatic replies a browser sends when the server
repaints a tab. Microsoft documents no way; the plan goes by the names of the browser's calls. If Microsoft
renames them, replies are treated as clicks - more reads, never a skipped check - and a test fails. The first
slice proves it on dev before anything else is built.

**Not verified.** That those names reach the point where actions are checked (slice one shows it). How long a
read takes now that the app first asks Windows for a controller: the three seconds were measured before that.

**What approving authorises.** The six slices below, their tests and the README rewrite. Nothing else.

## 1. Goal - the owner's words

"how does the app know if a user is signed in over a 5 minute period if they have the web page open but not
clicking on anything? what counts as logged in?" - and, told that a timer on the server re-reads the directory
for every open tab every five minutes whether or not anyone is clicking: "why do needless 5 minute checks when
there's a perfect opportunity to check when the user tries to actually do something?" Asked "Do you want the
session check changed from the five-minute timer to checking when the user actually does something?", he said:
"yes".

Earlier, on the same subject (2026-11-13): "we have 40 domain controllers. if one call fails, does it try a
different one or hammer the one being rebooted for maintenance instead?" - which became the retry on another
controller when a call fails. That retry stays.

## 2. Scope and non-goals

In scope: when the directory is asked about an operator, what a check that cannot be made does, and the code
that exists only to serve the timer.

Not in scope, and not changed:
- What is compared: the consulted groups the sign-in carries, by SID, against `tokenGroups`, the account's
  enabled flag, and the grants a tab was confirmed through (aud-a29b, aud-a29d). The comparison moves; it is
  not rewritten.
- The off switch (`Authentication:RevalidationEnabled`), its startup warning and audit line, and the startup
  refusal of static groups that cannot be re-checked (aud-a29e).
- The directory read itself: two reads of the account, one located controller asked by name, a second
  controller only when a call to the first fails to be answered, the classifier, the four read slots.
  Slice 6 removes one thing from it (section 5) and redesigns nothing.
- Server-run jobs (`BulkJobService`). They never asked the directory and still do not (section 7).
- Requests that do not render a page. The page-request check passes them by today
  (`PageRequestRevalidationMiddleware.RendersAPage`) and still does.
- Any module, any page's logic, any deploy script, any schema, any credential.

## 3. What exists today (read at `c2eb5148`)

- `MembershipRevalidatingAuthenticationStateProvider` derives from the framework's
  `RevalidatingServerAuthenticationStateProvider`, whose loop calls `ValidateAuthenticationStateAsync` every
  `Authentication:RevalidationInterval` for every open circuit. A refused check revokes: the circuit's
  `CircuitRevocation` is set, a warning and one audit line are written, the principal becomes anonymous.
- `CircuitRevocationGate` holds a new circuit until one check made when it opens has answered
  (`OnCircuitOpenedAsync`, `_verdict`, `HoldTimeout`, `PendingCheckTimedOut`), and refuses every inbound
  activity of a revoked circuit.
- `CircuitMembershipRevalidator` is the check: the compared set, the directory read, an answer recorded per
  account, the page-request shortcut, the 60-second bound, the fallback to a recorded answer
  (`FallbackWindow`), the count of failed reads in a row (`FailedReadsThatEndTheSession`, `Charge`,
  `CarriedOnBy`) and the settlement of a check at its bound (`CheckState`, `Publish`, `FallBackOrFail`,
  `SettlingPath`) - the forty lines `.agents/review/reviewer-comparison.md` ("THE LINE IS STOPPED HERE")
  records five consecutive reviews finding a new edge in.
- `PageRequestRevalidationMiddleware` runs the same check before a page is prerendered and answers a refusal
  with a 403 page.
- A write's own re-check reads the operator from the circuit's provider and asks the authorization service:
  `WritePermission.DecideAsync` (`Services/AuthorizationRecheck.cs`), or a page's own `ReauthorizeAsync`, per row
  in the permission CSV runs through `CsvRunPermission`, which keeps its first refusal for every later row. None
  of them asks the directory; they rely on the timer having revoked the circuit.
- `BulkJobService` runs a job on the server after the tab may be gone. Before every row `JobAuthorization.Check`
  re-reads the app's own settings (module enabled; a group captured at submit still allowed). It never reads
  the directory (`JobAuthorizationSnapshot`: "it does NOT detect mid-job group-membership revocation").

## 4. Design

Names below are suggestions. Behaviour is binding.

### 4.1 The one rule

An answer about an account may be used while less than `Authentication:RevalidationInterval` has passed since
the read that produced it STARTED, on the monotonic clock. When the app is about to act for an operator and
holds no such answer for that account, it reads the directory first. There is no other use of an older answer,
and no other moment at which the directory is asked.

"About to act" is three places, all applying this rule through one method:
1. a page request, before the page is rendered (section 4.3);
2. an operator's call on an open tab, before it is run (section 4.4);
3. a read of the operator from the tab's provider while something already running asks again - which is what
   every write's re-check does (section 4.5).

### 4.2 The check, and what is recorded

One singleton class (`Authorization/OperatorAccessCheck.cs`) holds, per account SID, in memory, exactly two
things: the account's ANSWER (membership, enabled flag, when its read started) and the READ now under way for
it, if any. No failure count, no charge times, no fallback, no per-check state.

`CheckAsync(user, capturedGrants, waiterToken)` answers one of three things:

- **Confirmed** (the grants it confirmed, and the answer it rested on);
- **Refused** (`MembershipChanged`, `AccountDisabled` or `GrantRemoved`, with the removed SIDs and a detail
  that names no group);
- **Unverified** (a detail saying why the check could not be made).

Steps, the first five and the last moved unchanged from `CircuitMembershipRevalidator.RevalidateCoreAsync` and
`Compare`:

1. No usable account SID: Unverified.
2. Read the grant inventory. A store that cannot be read, or a name that cannot be translated: Unverified.
3. A captured grant the app no longer grants: Refused, `GrantRemoved`, without a directory read.
4. The sign-in carries a static grant the directory cannot attest to: Unverified.
5. Held SIDs = captured grants plus the grants the sign-in holds now. None: Confirmed without a directory
   read (the rule's clock starts at this check).
6. Take the account's answer if the rule allows it; otherwise wait for the account's read - the one under way,
   or a new one. A read that fails: Unverified, with the read's own account of which controllers were asked,
   for what, and which answered.
7. Compare: disabled is Refused (`AccountDisabled`); a held SID missing is Refused (`MembershipChanged`);
   otherwise Confirmed.

A recorded answer refuses as well as confirms. Today a page request is never refused by a recorded answer and
reads again; that special case is removed, which is why access given back is noticed within the interval
rather than at the next page load.

**The read.** At most one per account at a time. It runs under its own token, cancelled
`CircuitRevalidationSettings.LookupTimeout` (60 s, unchanged, not a setting) after it starts, and under no
caller's token. When it returns an answer, the answer is recorded with the read's start time and the read is
cleared; when it fails or its time runs out, the read is cleared and nothing else is written - the previous
answer stays where it is and simply ages out. One lock guards those two fields; nothing is awaited inside it.
Entries whose answer the rule no longer allows and that have no read under way are swept when an answer is
recorded (aud-a29j's rule, kept).

**The caller.** Waits at most `LookupTimeout` for its whole check (steps 2-5 run off the caller's thread, as
today, because the inventory read can block). A caller whose wait runs out, or whose token is cancelled, gets
Unverified or its own cancellation and writes nothing.

### 4.3 A page request

`PageRequestRevalidationMiddleware` calls `CheckAsync` with nothing captured. Confirmed: the page is rendered.
Refused or Unverified: the existing 403 page with the existing words ("... could not be confirmed against
Active Directory just now, so this page was not shown" for Unverified), one warning and one audit line, trigger
`PageRequest`, as today. Nothing else in the middleware changes.

### 4.4 An operator's call on an open tab

`CircuitRevocationGate.CreateInboundActivityHandler` is the one place. It already stands in front of every
inbound activity of a circuit. For each one, in this order:

1. The circuit is revoked: dropped, as today (first one logged).
2. The off switch is set, or the provider is not this app's: passed, as today.
3. It is a REPLY and the circuit has been confirmed at least once: passed. Never held, never refused.
4. Nothing is waiting in line and the circuit is fresh: passed, with no wait and no allocation. Fresh means the
   provider's last Confirmed rested on an answer the rule still allows and that is still the account's
   recorded answer (one dictionary read and one clock read).
5. Otherwise it waits in line behind any activity already waiting, and when its turn comes the provider runs
   `CheckAsync` with the tab's captured grants:
   - Confirmed: the grants join the tab's captured set, the tab is fresh, the activity is run.
   - Refused: the provider revokes exactly as today - mark, warning, one audit line, anonymous principal - and
     the activity is dropped. "This session has ended" shows.
   - Unverified: the activity is dropped. The tab is NOT revoked. The notice of section 4.6 is raised.
   - The circuit closed while it waited: dropped.

**Order.** Activities that waited are handed on in the order they arrived, each invoking the next handler
before the one behind it is released, and an activity that arrives while others wait joins the line even if the
tab has become fresh meanwhile. Without this a search box typed into after a pause could receive its
keystrokes out of order. (Today's hold at circuit open releases together and promises no order; this replaces
it.)

**Telling an operator's call from a reply.** The framework hands the gate no description of the activity:
`CircuitInboundActivityContext` has one property, the circuit (section 8). But acknowledgements of renders
arrive through the same gate (`.agents/review/findings/aud-a29c.md`, pipeline step 5), and
`GlobalProgress` - on every page - repaints whenever any job or bulk run of any operator moves. Treating an
acknowledgement as an action would make untouched tabs read the directory whenever anything runs, and refusing
one on a live tab can stall its rendering or leave a server-to-browser call unanswered until it times out. So
the gate must know which browser call it is looking at.

A SignalR hub filter (`IHubFilter`, registered on the Blazor hub through `AddHubOptions`) records the name of
the hub method being invoked in an `AsyncLocal` for the length of that invocation - an `async` method that
restores the prior value, the `UsageSessionCircuitHandler` pattern. The gate reads it. Three names are replies,
the calls by which the browser answers something the server sent: `OnRenderCompleted` (a render was applied),
`EndInvokeJSFromDotNet` (the result of a call the server made), `ReceiveJSDataChunk` (the next piece of a
stream the server is reading). Everything else - and an activity that carries no name at all - is an
operator's call and is checked.

So the failure direction is closed: a name the framework changes, or a name that does not reach the gate,
makes a reply look like an operator's call (more reads; a reply dropped while the directory cannot be asked),
never the reverse. A reply starts nothing: it can only let something a checked action began carry on, and any
write that carry-on reaches asks again (section 4.5). A reply on a circuit that has never been confirmed is
checked like anything else.

### 4.5 Something already running asks again

The write re-checks read for this plan - `WritePermission.DecideAsync`, the permission pages' `ReauthorizeAsync`
and their CSV rows, Conference Rooms, Comms-10k, Bulk Jobs - read the operator from the tab's provider
(`GetAuthenticationStateAsync`; 105 call sites in `Components/`, none edited). A re-check that used a principal
the page kept from earlier would not pass through here and would behave as it does today; slice 4 lists any it
finds and edits none. The provider overrides `GetAuthenticationStateAsync`: with the off switch
not set, on a circuit that has been confirmed at least once, is not revoked and is no longer fresh, it runs the
same `CheckAsync` first (trigger `Recheck`), reading the operator for that check from the base class so that
the check does not call itself.

- Confirmed: the operator, as before.
- Refused: revoked as in 4.4; the caller gets the anonymous principal, as every caller does after a revocation.
- Unverified: the caller gets the anonymous principal for that one ask. Nothing is stored, nobody is signed
  out, the notice is raised. The next ask checks again.

An anonymous principal is the one shape all 105 call sites already handle, because it is what they get after a
revocation. Each fails closed in its own words. `WritePermission.DecideAsync` gains three lines so that the
shared path says the right thing: after reading the operator, a circuit revoked meanwhile is the policy's
refusal, and an anonymous operator on a circuit that is not revoked is a check that could not be made
("Authorization could not be re-checked. Nothing was written."). A page's own `ReauthorizeAsync` shows its
usual refusal; the notice beside it says why.

A provider that no gate has ever confirmed - the request-scoped one used while a page is prerendered - does
nothing here; the page request's own check covers it.

This is what makes a long run stop: a permission CSV run asks before each row, the ask falls due once the
tab's answer is as old as the rule allows, and `CsvRunPermission` keeps the first refusal for every later row.

### 4.6 What the operator is shown

- Refused: `SessionEndedNotice` and `SessionEndedMessages`, unchanged, minus the two messages for reasons that
  no longer exist (section 5).
- Unverified on an open tab: a banner in the same component, not modal, fed by a small circuit-scoped state
  object the provider raises and the next Confirmed clears: "Your access could not be verified with Active
  Directory just now, so that action was not carried out. Nothing was changed. Try again in a moment." (One
  note, three sentences, under 350 characters; the mechanism is in README.)
- Unverified for a page request: the existing 403 page.
- Unverified for a page's own start-up in the tab (the first activity of a new circuit, or a page reached by
  navigation inside an open one): the framework faults a circuit whose root-component batch is dropped
  (aud-a29c, step 7) and shows the app's error banner with its Reload link - what a failed open check shows
  today. It needs the answer the page request recorded a moment earlier to have aged out in between, so it is
  rare; it is not made prettier here, and it is the one case in which a check that could not be made costs the
  operator the tab rather than the action.

### 4.7 Audit and log

- Refused: one warning and one audit line per circuit, as today (action `SessionRevalidation`, category
  `Authentication`), trigger `Action` or `Recheck` in place of `Interval` and `CircuitOpened`.
- Unverified: one warning per failed check - the failed read's own, as it logs today, or the check's where it
  failed before any read. The first activity a tab has dropped by a given failed check writes one audit line
  with reason `Unverified` (today's `LookupFailed` under a truer name) and the read's account of the
  controllers; later activities dropped by the same failed check write none. So an outage costs one line per
  tab per failed read, not one per keystroke.
- The off switch's startup lines are unchanged.

### 4.8 Concurrency, as invariants

1. Per account, at most one directory read is under way. Whoever needs an answer while it runs waits for that
   read and takes its outcome.
2. Only a read that returned an answer writes the account's answer, stamped with the time the read started. A
   read that failed writes nothing.
3. A check is decided on the account's recorded answer, and only while the rule allows that answer. A tab that
   was confirmed on an older answer than the one now recorded is not fresh and is compared again at its next
   call.
4. A caller that stops waiting changes nothing. The read runs to its own bound and records what it gets.
5. Per tab, operator calls are run in the order they arrived.
6. A reply is never held or refused on a confirmed, unrevoked tab, and starts nothing.
7. Nothing ends a session except the directory saying the account is disabled or out of a group, or the app's
   own settings no longer granting. `CircuitRevocationReason` has no member that means "could not check".

There is no "check at its bound" to race, because a bound no longer decides anything shared. The read's bound
ends the read. A caller's bound ends that caller's wait. Neither writes. The two edges the last review left
open in this area go with it: two tabs settling on different answers (invariants 1 and 3) and an abandoned
request recording an answer (now simply invariant 4: an answer is a fact about the account, whoever asked).

Why the one piece of new shared state (the read under way): without it two tabs of one account acting in the
same second would each read the directory, and the question of whose answer stands comes back.

### 4.9 Settings

None added, none removed, none renamed. `Authentication:RevalidationInterval` (default `00:05:00`, bounds
`00:00:30` to `01:00:00`, validated at startup as today) now means how old an answer may be.
`Authentication:RevalidationEnabled` is the off switch, unchanged. The 60-second read bound stays a constant.

## 5. What is removed, file by file

| File | Removed | What replaces it, or why nothing needs to |
| --- | --- | --- |
| `MembershipRevalidatingAuthenticationStateProvider.cs` | Base class `RevalidatingServerAuthenticationStateProvider` and with it the framework's timer loop; `RevalidationInterval`, `ValidateAuthenticationStateAsync`, `ValidateAsync`, `CheckAtCircuitOpenAsync`, `RevokeUnconfirmedOpenCheck`, the `_disposed` source and `Dispose`, triggers `Interval` and `CircuitOpened` | Derives from `ServerAuthenticationStateProvider`. One method runs `CheckAsync` for the gate and for 4.5. Kept: the claims copy (kd-90), captured grants (aud-a29d), `Revoke` and its fixed order, `WriteAuditLine`, `ReportIfDisabled`, the reconnect guard |
| `CircuitRevocationGate.cs` | `OnCircuitOpenedAsync`, `_verdict`, `OpenCheck`, `HoldTimeout`, `AwaitVerdictAsync`, `StartOpenCheck` - the open-check hold | The rule itself: the first activity of a new circuit is an operator's call like any other and is held while a check is made. The page request has just recorded an answer, so a new tab normally waits for nothing |
| `CircuitMembershipRevalidator.cs` | The whole file | `OperatorAccessCheck.cs`, about a third of its size. Gone with nothing in their place: `FallbackWindow` and `FromRecordedAnswer` (the fallback existed so one failed timer read would not end a session; a failed read now ends nothing); `FailedReadsThatEndTheSession`, `Charge`, `CarriedOnBy`, `_fallbacks` (no failure is counted); `CheckState.Outcome/Answer/AnswerArrived/CheckStarted`, `Publish`, `FallBackOrFail`, `SettlingPath`, `BeforeSettling`, `AfterSettling` (nothing is settled); the `acceptRecordedAnswer` split between circuit and page request (one rule) |
| `CircuitRevocation.cs` | Reasons `LookupFailed` and `PendingCheckTimedOut`, and their two messages | Nothing. A session cannot end for either |
| `PageRequestRevalidationMiddleware.cs` | The "never refused by a recorded answer" special case (it lived in the revalidator) | The rule |
| `DomainControllerLocator.cs` (`ForcedRediscoveryLimit`), `OperatorMembershipDirectory.cs` (`Replace`) | Waiting for a forced discovery another read has under way and being handed its controller: the `TaskCompletionSource` per discovery, `Waited`, `Rediscovery.Shared`, `Rediscovery.Stalled` and their branches | Nothing. It existed because every tab's timer could fire against the same dead controller at once and each failed read counted toward a sign-out. A read that arrives while a discovery is under way now asks without forcing; if it is named the controller that did not answer, it is one refused action with "try again". Kept as they are: at most one forced discovery per domain per 60 seconds, never two at once, how a domain is counted |

Kept, each for a reason:

- **The 60-second bound.** A directory command that hangs must not hold an operator's click for ever. What is
  removed is everything that decided, at the bound, what to record and what to charge.
- **The four read slots and their accounting** (`MaxConcurrentLookups`, `Slot`, the oldest-held report). They
  stop commands that never return from piling up. This change makes reads rarer; it does not make such a
  command impossible.
- **`MembershipReadReport`.** It is what lets an Unverified say which controllers were asked.
- **`DirectoryFailure`.** Nothing in it is timer-driven. Its two queued low findings (an aggregate shape not
  shown to occur; repeated work on shared children) stay queued.

## 6. Failure behaviour

| What happens | Page request | Operator's call on an open tab | An ask while something runs (a write's re-check) |
| --- | --- | --- | --- |
| A usable answer is held | Decided on it, no read | Decided on it, no read | Decided on it, no read |
| No usable answer; the directory answers "member, enabled" | Shown, after one read | Run, after one read | The operator is returned |
| The directory says disabled or out of a group; or the app's settings no longer grant | 403 "This page was not shown", audited | Dropped; tab revoked, "This session has ended", audited | Anonymous to the caller; tab revoked, audited; the write is refused |
| First controller's call is not answered | A second is asked inside the same 60 s; its answer decides | Same | Same |
| No answer from either, no other controller, or 60 s run out | 403 "could not be confirmed", audited; nothing else | Dropped; banner; one audit line per tab per failed read; NOT revoked | Anonymous for that ask; banner; NOT revoked; the write is refused as not made |
| The check itself cannot be made (no account SID, unreadable settings store, a static group the directory cannot attest, an unexpected exception) | As the row above | As the row above | As the row above |
| The audit write fails | Logged; the refusal stands | Logged; the refusal or revocation stands | Same |
| Off switch set | Nothing read, nothing refused | Nothing read, held or refused | Nothing read |
| The tab closes while its call waits | - | Dropped; the read goes on and records | The caller's cancellation |
| A reply arrives while the directory cannot be asked | - | Passed (confirmed, unrevoked tab) | - |

## 7. What is promised, and what is not

- **How long after a removal an operator can still act:** less than one interval after the start of the last
  read that still showed them as a member - five minutes by default, as today. The directory's own replication
  delay to the controller that is asked comes on top, as today.
- **An untouched tab** is not ended. It shows what it showed. Pages that repaint themselves from the server
  keep doing so: the progress bar on every page, the job lists on the Bulk Jobs and Conference Rooms pages.
  Today the "session has ended" notice covers such a tab within one interval. The Comms-10k page re-checks the
  operator itself on every job movement, so a tab left on it while its job runs does read (at most once per
  interval) and is ended if the directory says so.
- **An action in flight** when the directory says no - which the app learns only when something asks - is not
  interrupted mid-step. The tab is revoked; whatever the running code has not yet sent is refused at its own
  re-check, which reads the revocation mark immediately before a write is issued
  (`AuthorizationRecheck.SendAsync`); what was already sent stands and cannot be called back.
- **A long permission CSV run** asks before each row. Once the tab's answer is as old as the rule allows, the
  next row's ask reads the directory. "No": that row and every later row are refused, the tab is revoked, the
  refusal audited. "Cannot be asked": that row and every later row of that run are reported as not written;
  the tab stays signed in.
- **A job the server runs** (Comms-10k replace, Conference Rooms bulk, the exports) is submitted by an action,
  which is checked. Once queued it is never checked against the directory, before this plan or after it. It
  stops when the app's own settings no longer allow it, or an administrator cancels it.
- **A reload the browser makes by itself** - after an app-pool recycle, or a connection lost for longer than
  the framework keeps the circuit - is a page request and is checked like one.
- **Access given back** is noticed when the recorded refusal has aged out: within one interval.
- **With the off switch set** nothing is checked, as today.

## 8. Facts taken from Microsoft's documentation (fetched 2026-12-01)

- `CircuitHandler.CreateInboundActivityHandler`: "Creates a handler that gets invoked when inbound activity on
  the circuit causes an asynchronous task to be dispatched on the server." Returns "A handler function that
  returns a Task that completes when the activity has finished."
  (learn.microsoft.com/dotnet/api/microsoft.aspnetcore.components.server.circuits.circuithandler.createinboundactivityhandler)
- "Inbound circuit activity is any activity sent from the browser to the server, such as UI events or
  JavaScript-to-.NET interop calls." (learn.microsoft.com/aspnet/core/blazor/fundamentals/signalr, "Monitor
  server-side circuit activity") The section states no exception and names no way to tell activities apart.
- `CircuitInboundActivityContext`: "Contains information about inbound Circuit activity." Its only public
  member is `Circuit`, "Gets the Circuit associated with the activity."
- "If a custom circuit handler's methods throw an unhandled exception, the exception is fatal to the circuit."
  (same article) - why an activity is dropped and never thrown.
- `RevalidatingServerAuthenticationStateProvider`: "A base class for AuthenticationStateProvider services that
  receive an authentication state from the host environment, and revalidate it at regular intervals." It
  derives from `ServerAuthenticationStateProvider`: "An AuthenticationStateProvider intended for use in
  server-side Blazor.", which implements `IHostEnvironmentAuthenticationStateProvider`. Deriving from the
  latter keeps how a circuit is handed its principal and drops only the interval.
- "The authentication context is maintained for the lifetime of the connection and is re-evaluated on
  reconnection." and "Each browser tab requires a separate circuit" (learn.microsoft.com/aspnet/core/blazor/security).
- "To ensure method-level security, implement additional authorization logic within the handler itself or in
  the relevant API." (same page, `AuthorizeView`) - the framework expects the app to check at the action.
- Hub filters "Allow logic to run before and after hub methods are invoked by clients."; `HubInvocationContext`
  carries `HubMethodName`, "The name of the hub method being invoked."; "If you want to store global state in the
  filter, or no state, add the hub filter type to DI as a singleton for better performance."
  (learn.microsoft.com/aspnet/core/signalr/hub-filters) The same page advises "try to make it generic by using
  attributes on hub methods instead of checking for hub method names"; the Blazor hub is internal and cannot
  carry this app's attributes, so names are what there is.
- `ServerSideBlazorBuilderExtensions.AddHubOptions`: "Adds hub options for the configuration of the SignalR Hub
  used by Server-Side Blazor."

Not in Microsoft's documentation, and therefore assumptions until slice 1 has shown them:
- The Blazor hub's method names (`OnRenderCompleted`, `EndInvokeJSFromDotNet`, `ReceiveJSDataChunk`,
  `BeginInvokeDotNetFromJS`, `OnLocationChanged`, `OnLocationChanging`, `UpdateRootComponents`). Slice 1 pins them
  by reflection on the installed framework; if its first run shows other names, the names it shows are used.
- That a value set by a hub filter is visible in the circuit's inbound-activity handler for the same call.
  Tests cannot show this without a real circuit; the dev log does (section 12).

## 9. Slices

Each is built, reviewed and merged on its own, in this order. Each bumps the base app version at merge (shared
code; no module version changes). Every slice: `dotnet build ExchangeAdminWeb.slnx -c Release`,
`dotnet test ExchangeAdminWeb.slnx`, the format check, `git diff --check HEAD`. Fakes only: no test contacts a
directory. For every new test the builder shows the mutation that fails it, then restores.

### Slice 1 - an operator's call can be told from a reply (adds; no behaviour change)

Build: the hub filter and the `AsyncLocal` it sets; its registration on the Blazor hub options in `Program.cs`;
the three reply names in one place. The gate reads the value and does nothing with it yet except log, once per
process each, at Information: the first reply it recognises and the first operator's call it sees, with the
method name.

Tests: the filter sets the name for the invocation and restores the prior value; the value is not visible to
the filter's caller afterwards; exactly the three names are replies and a missing name is not; a tripwire that
reflects `Microsoft.AspNetCore.Components.Server.ComponentHub` and fails if any of the seven names in section 8
is not a public method of it; the registration is present.
Mutations that must fail: make the filter method non-`async` (the leak test); add `BeginInvokeDotNetFromJS` to
the replies; misspell a reply name (the tripwire); remove the registration.

Gate to slice 3: the dev check in section 12, item 1. If the reply line never appears on dev, stop and hand
back; slices 3 to 5 are not built on a marker that does not arrive.

### Slice 2 - the one rule; page requests use it

Build: `OperatorAccessCheck` (section 4.2) and its three-way result. The middleware calls it. The circuit keeps
the old revalidator until slice 5, with its own recorded answers; for these slices a page request no longer
reuses an answer a tab's timer read (at most one extra read per account per interval). README: the page-request
paragraph.

Tests (new `OperatorAccessCheckTests`; `PageRequestRevalidationTests` rewritten where it tests the fallback or
the count for page requests): an allowed answer costs no read; an aged one costs exactly one; two callers at
once cost one read and both get its outcome; a failed read is Unverified, leaves the recorded answer as it was
and the next call reads again; ten failed reads in a row are ten Unverified and nothing else; a caller that
cancels does not stop the read, which records; an answer is aged from its read's start, at the exact boundary;
a recorded refusal refuses without a read inside the interval and is read again after it; a removed grant
refuses without a read; each of the four "cannot be made" causes is Unverified; a caller's wait that runs out
is Unverified and carries the read's report; the sweep. For the middleware: Unverified is a 403 with the
existing words and one audit line; Refused likewise; Confirmed renders.
Mutations that must fail: start a read per caller; stamp the answer with its arrival time; clear or replace the
answer on a failed read; link the read to the caller's token; `<=` for `<` at the boundary; treat Unverified as
Confirmed in the middleware.

### Slice 3 - an operator's call on an open tab is checked

Build: section 4.4 in the gate (in front of it, the open-check hold stays exactly as it is until slice 5); the
provider's check method and its "fresh" test; the scoped notice state and the banner in `SessionEndedNotice`;
audit as in 4.7. The timer still runs. README: actions are checked; the banner. In-app help: the banner's text.

Tests: a fresh tab passes a call synchronously with no check; a tab that is not fresh holds the call until the
check answers; Confirmed runs it; Refused drops it, revokes, writes one audit line; Unverified drops it, does
not revoke, raises the notice, writes one audit line for that failed check and none for a second call dropped
by the same one; a later Confirmed clears the notice; three calls that waited are run in arrival order, and a
call arriving while they wait runs after them although the tab is fresh by then; a reply on a confirmed tab
passes while a check is pending and while the directory is failing; a reply on a tab never confirmed is
checked; on a revoked tab everything is dropped, replies included; with the off switch nothing is held; a call
whose circuit closed while it waited is dropped; a tab confirmed on an answer that has since been replaced is
not fresh.
Mutations that must fail: pass on Unverified; revoke on Unverified; let a fresh arrival skip the line; exempt
replies on an unconfirmed tab; drop a reply when the check is Unverified; skip the "still the recorded answer"
half of fresh.

### Slice 4 - something already running asks again

Build: section 4.5 - the provider's override and the three lines in `WritePermission.DecideAsync`. README: a
long run stops at its next write. If the framework's `GetAuthenticationStateAsync` turns out not to be
overridable from this class, stop and hand back; do not edit the call sites. The hand-back lists every write
path whose re-check does not read the operator from the provider.

Tests: an ask on a tab that is no longer fresh runs one check; Confirmed returns the operator; Refused returns
anonymous, revokes, audits with trigger `Recheck`; Unverified returns anonymous for that ask only, does not
revoke, and the next ask checks again; a provider no gate has confirmed never checks; `WritePermission`: an
anonymous operator on an unrevoked circuit is "Authorization could not be re-checked. Nothing was written.",
and a circuit revoked during the ask is the policy's refusal; a CSV run whose row ask comes back Unverified
refuses that row and every later row and writes none of them.
Mutations that must fail: return the held principal on Unverified; check on an unconfirmed provider; remove the
`WritePermission` lines.

### Slice 5 - the timer and what served it are deleted (removal)

Build: section 5, the first five rows. Nothing is added except the tests that prove absence. README: the
"Session Revalidation" section is rewritten whole (section 10). `appsettings.json.sample`: the note on the
interval. `docs/SessionRecheckDcRetry-Plan.md`: one line in its header saying which of its sections this plan
has replaced.

Tests removed with what they tested: the interval loop, the open check and its hold, the fallback, the count,
the settling order. Tests that prove the old behaviour is gone: the provider's base type is
`ServerAuthenticationStateProvider` and no type in the app derives from the revalidating base; no timer, no
`PeriodicTimer` and no `Task.Delay` in `Authorization/` or `Middleware/` (source-text test, the pattern
`CircuitRevalidationTests` already uses for `Program.cs`); `CircuitRevocationReason` has exactly
`MembershipChanged`, `AccountDisabled`, `GrantRemoved`; the gate does not override `OnCircuitOpenedAsync`; a
directory that fails every read for longer than several intervals revokes no tab and refuses every call; a new
circuit whose page request recorded an answer runs its first activity without a read; a circuit left alone for
several intervals causes no read at all.
Mutations that must fail: derive from the revalidating base again; restore either removed reason; restore the
`OnCircuitOpenedAsync` override.

### Slice 6 - simultaneous checks no longer share a controller search (removal; separable)

Build: section 5, the last row. Not redesigned: the window, how a domain is counted, what starts the window.
README: the sentences about sharing a discovery and about one under way for 60 seconds go. The two low
findings of `.agents/review/session-recheck-dc7-codex-2026-12-01.md` that are single sentences are corrected
if the files they are in are touched here.

Tests (`MembershipReadSecondControllerTests`): the sharing and stalled tests go; added - a read that needs a
second controller while a forced discovery is under way asks without forcing and no second forced discovery
is begun; one inside the window asks without forcing; a forced discovery that names no controller starts no
window.
Mutations that must fail: force while one is under way; force inside the window.

This slice can be dropped at approval without affecting slices 1 to 5.

## 10. README and in-app help

README "Session Revalidation" is rewritten, not appended to, and comes out shorter. It says: when the directory
is asked (section 4.1, in plain words); what ends a session; what a check that cannot be made does and what the
operator is shown; the two settings and what the interval now means; the off switch and the static-group rule
(unchanged text); the controller retry, without the counting rule and, after slice 6, without the sharing;
what is not covered, from section 7. The bullets "One failed lookup does not end a session" and "When a tab
connects" are deleted. Each slice changes the sentences its behaviour makes untrue, in the same commit.

In-app: the banner text of section 4.6, and the removal of two `SessionEndedMessages`. No page note or hover
tip mentions the interval today, so none changes. No write control is added, so `ClickGateRegistry` is not
touched.

## 11. Rollback

- At once, without code: the off switch (`Authentication:RevalidationEnabled=false` and a restart). It turns
  every check off, as it does today, and is logged and audited at startup.
- By code: revert the slices' merge commits newest first. Slices 1 to 4 add; reverting slice 5 brings the timer
  back as it was. No setting, schema, stored data or deploy script changes, so nothing but code is rolled back.

## 12. What only the dev environment can show

1. After slice 1: within the first page opened, the log has both lines - a reply recognised, an operator's call
   seen. This is the gate to slice 3.
2. After slice 5: a tab left alone for longer than the interval while a job runs in another tab produces no
   "Membership read" line; its first click afterwards produces one, and how long that read takes is written
   down (it replaces the estimate in the exec summary).
3. Typing quickly into a search box as the first action after a pause yields the text in order.
4. A test account disabled, and one removed from its group: the next action is refused, the tab shows the
   notice, the audit line is there.
5. A permission CSV run longer than the interval: one read per interval in the log, rows unaffected.
6. A CSV upload begun before the answer ages out and still streaming after: completes.
7. An app-pool recycle with tabs open: each reload is one page request and at most one read per account.

Not reproducible on demand: a controller that does not answer. Nothing may be done to a real controller to
provoke it; the fakes cover it, and the first real occurrence should be read from the log and the audit.

## 13. Risks and known limits

- **The reply marker** (exec summary, sections 4.4 and 8). Closed failure direction; pinned by a tripwire; proven
  on dev before anything depends on it.
- **A held click shows nothing while it waits.** Normally a second or three; up to 60 when a controller hangs
  without failing, and only then does the banner appear. Page loads already behave this way.
- **Steady work pauses once per interval.** The only remedy that needs no timer is a longer interval, which is
  the owner's existing setting and lengthens the removal window by the same amount.
- **During an outage** each action of each tab waits for its own attempt; reads that fail fast cost seconds,
  reads that hang cost the full bound. The four slots and the once-a-minute limit on forced rediscovery still
  bound what the server does to the directory and to Windows.
- **Pages that do not use `WritePermission`** show their ordinary "not authorized" words when a mid-run ask is
  Unverified; the banner carries the true reason. A page that takes the operator's name for its audit row from
  that same ask would record the refusal without a name; the per-row asks read here do not. No page is edited
  to change either here.
- **A tab left on a self-updating page** keeps updating for a removed operator until touched (section 7).
- **A page's own start-up in the tab, Unverified,** shows the framework's error banner and costs the tab
  (section 4.6).
- **Unchanged limits of the directory read:** a command that never returns keeps a slot until the app pool is
  recycled; two controllers that disagree are not reconciled; the classifier's two queued low findings.
- **Between slices 2 and 5** two sets of recorded answers exist and the timer still runs. Correct, slightly
  more reads, and still signs out on two failed timer reads. Prod should take the slices together.

## 14. Alternatives considered and not taken

- **Treat every inbound activity alike** (no marker). Untouched tabs would read whenever any job moves, because
  every page's progress bar repaints and is acknowledged; and a dropped acknowledgement or call result on a
  live tab can stall it. It fails the owner's third requirement.
- **Check only where pages already ask** (writes and page loads). A search on a tab opened earlier would run
  unchecked for a removed operator.
- **Keep a short timer only for tabs that are receiving updates.** It is the background check the owner asked
  to remove, and it brings back a session ended while nobody is acting.
- **Fall back to an older answer when the directory cannot be asked.** That lets an action through on a check
  that was not made.
- **Read once per caller and let the newest read win.** Correct, but more reads and a rule about which answer
  stands; one read per account needs no such rule.
