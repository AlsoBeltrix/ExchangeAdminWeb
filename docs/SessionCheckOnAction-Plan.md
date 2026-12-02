# The session check is made when something needs the answer, not on a five-minute timer

Status: Approved - by the owner 2026-12-02 ("yes" to the exec summary put to him whole, `.agents/decisions.md`); slice 1 merged 17591c90 2026-12-02, reviewed, its repairs merged 22d4b924, not deployed; slice 2 merged 68fa4902 2026-12-02 (its one review running), not deployed; slice 3 to follow; slice 4 waits for the dev gate of section 14
Owner: Michael
Revision: 2 (2026-12-01), rewritten after the plan's one review - Codex, not ready, 1 critical, 8 high, 5 medium
(`.agents/review/session-check-on-action-plan-codex-2026-12-01.md`). Section 13 answers each finding.
Last verified against code: branch `plan/session-check-on-action` with master `936258a9` merged (app 2.37.42) / 2026-12-01
Evidence: `Authorization/GroupAuthorizationHandler.cs`, `Authorization/MembershipRevalidatingAuthenticationStateProvider.cs`,
`Authorization/CircuitRevocationGate.cs`, `Authorization/CircuitMembershipRevalidator.cs`, `Authorization/CircuitRevocation.cs`,
`Authorization/CircuitRevalidationSettings.cs`, `Authorization/AuthorizationGroupInventory.cs`,
`Middleware/PageRequestRevalidationMiddleware.cs`, `Services/AuthorizationRecheck.cs`, `Services/ExchangeServiceBase.cs`
(`CsvRunPermission`), `Services/OperatorMembershipDirectory.cs`, `Services/Jobs/BulkJobService.cs`, `Program.cs`,
`Components/Shared/GlobalProgress.razor`, `Components/Shared/SessionEndedNotice.razor`, the pages the review cites,
`.agents/review/recheck-survey-2026-11-17.md`, `.agents/review/findings/aud-a29c.md` (the circuit pipeline, traced).
Authority: subordinate to `docs/ProjectConstitution.md` and `AGENTS.md`. Approval: the owner approved the
exec summary below on 2026-12-02 (`.agents/decisions.md`): the four slices and their tests, no more. Written against
master at app 2.37.42; master has moved (the re-check batch, the account binding in `AuthorizationRecheck`), so each
slice starts from the code as it is, and a difference from this plan that changes the design goes back to the owner.

## Exec summary

**What changes.** Today a timer asks Active Directory about every open tab every five minutes, used or not.
This plan removes the timer. The app asks only when something needs the answer - a page is opened, the
browser sends anything on an open tab (a click, typing, its reply to an update), or a change under way
asks again before it writes - and only if its answer for that account is older than the interval.

**What an operator sees.**
- Disabled, or removed from a group their access came from: the action is refused, the tab shows "This
  session has ended" and the refusal is audited, as today.
- Active Directory cannot be asked: a page being opened is not shown. On an open tab an action not yet
  started is not carried out, and nothing is changed. In a run under way earlier rows stand and the next
  write that asks is refused - "Access could not be verified for the next change. Check the results
  before retrying." - with a notice on the tab. No open session is ended.
- The first action after an answer ages out waits for one directory read: 1-3 seconds (an estimate), up to 60.

**What you get.** No directory reads for a tab that is neither used nor being sent updates. No sign-out
because a controller was down. **What is removed.** The timer; "two failed reads in a row end the
session"; the fallback to an older answer; the timing logic at a check's 60-second limit. **Kept:** the
retry on another controller (made when the first call fails, another controller exists and time
remains), the off switch, the interval setting. No new setting.

**How long a removed operator can still start something.** At most the configured interval (five minutes
unless changed; up to an hour is allowed), measured from when the answer was read, plus the time Active
Directory takes to replicate the change. After access is given back, an ended tab needs a reload.

**Not covered.**
- Work already started is not interrupted; it is refused when it next asks. Six pages ask before every
  write and the permission CSV runs before every row; the rest ask once per click or file (the re-check
  work recorded as owed), so their later writes go out. Outside those six pages a check that could not
  be made reads as "denied"; the notice gives the reason.
- A queued job runs from its submission, whether or not the tab is open (your recorded decision).
- An untouched tab still receives the status bar and job lists (Comms-10k, Conference Rooms, Bulk Jobs);
  it is checked at most once per interval while updates arrive, also for others' jobs, and ended on a "no".
- Self-Service Groups access from a group on a target's own access list is not compared. An account
  holding none of the app's groups is never looked up, so its being disabled goes unnoticed.

**What it costs.** Four slices of shared code and the README; no module, setting or deploy change.
**Biggest risk.** The check moves into the one place every permission decision is made, so a mistake
there shows on every page; the off switch still turns it all off. What a tab does while Active Directory
is down cannot be shown on dev - it may stall until reloaded. The timer is removed last, after dev has
shown an idle tab causes no check. **Approving authorises** those four slices and their tests, no more.

## 1. Goal - the owner's words

"how does the app know if a user is signed in over a 5 minute period if they have the web page open but not
clicking on anything? what counts as logged in?" - and, told that a timer on the server re-reads the directory
for every open tab every five minutes whether or not anyone is clicking: "why do needless 5 minute checks when
there's a perfect opportunity to check when the user tries to actually do something?" Asked "Do you want the
session check changed from the five-minute timer to checking when the user actually does something?", he said:
"yes".

Earlier, on the same subject (2026-11-13): "we have 40 domain controllers. if one call fails, does it try a
different one or hammer the one being rebooted for maintenance instead?" - which became the retry on another
controller when a call fails. That retry stays, unchanged.

## 2. What the review found, and what this revision does about it

The review's core point: the first draft gave one assurance for two different things - an action refused
before it starts, and work that has already started and can still read or write - and its way of saying "could
not be verified" (handing callers an anonymous principal) did not fail closed everywhere. Calendar Permissions
showed it: the removal reached Exchange after the check had failed (finding 1, confirmed at the code).

This revision moves the rule to where the app already decides access, and says "could not be verified" there
as an explicit refusal:

- **Gone from the draft:** the test that told a click from the browser's automatic replies (a hub filter, an
  `AsyncLocal`, three method names, a tripwire - the draft's own "biggest risk"); the provider's override that
  returned an anonymous principal; the three lines in `WritePermission.DecideAsync`; the removal of the hold on
  a newly opened tab, of its throw and of the disposal token (all three stay as they are); the removal of the
  page request's "a refusal is read again" rule (it stays); slice 6 (checks made in the same second go on
  sharing one controller search).
- **Added:** the policy handler asks the rule (section 5.5); a second wording for a re-check that could not be
  made once a write of the same action has gone out (section 5.7).
- **Kept from the draft:** the one rule and its one class (5.1, 5.2); the gate in front of an open tab, now
  treating everything the browser sends alike (5.6).

Slices: four, where the draft had six.

## 3. Scope and non-goals

In scope: when the directory is asked about an operator, what a check that cannot be made does, and the code
that exists only to serve the timer.

Not in scope, and not changed:
- What is compared for a session: the consulted groups the sign-in carries, by SID, against `tokenGroups`, the
  account's enabled flag, and the grants a tab was confirmed through (aud-a29b, aud-a29d).
- The off switch (`Authentication:RevalidationEnabled`), its startup warning and audit line, and the startup
  refusal of static groups that cannot be re-checked (aud-a29e).
- The directory read itself (`OperatorMembershipDirectory`, `DomainControllerLocator`, `DirectoryFailure`):
  nothing in it is touched.
- Server-run jobs (`BulkJobService`). They never asked the directory and still do not (section 8).
- Any module, any page, any deploy script, any schema, any credential. In particular this plan moves no
  module's write to the shared ask; that work is recorded in `.agents/review/recheck-survey-2026-11-17.md` and
  section 8 says how this plan depends on it.

## 4. What exists today (read at `936258a9`)

- `MembershipRevalidatingAuthenticationStateProvider` derives from the framework's
  `RevalidatingServerAuthenticationStateProvider`, whose loop calls `ValidateAuthenticationStateAsync` every
  `Authentication:RevalidationInterval` for every open circuit. A refused check revokes: the circuit's
  `CircuitRevocation` is set, a warning and one audit line are written, the principal becomes anonymous.
- `CircuitRevocationGate` holds a new circuit until one check made when it opens has answered, throws from
  `OnCircuitOpenedAsync` when that check does not confirm (lines 107-114), and drops every inbound activity of
  a revoked circuit.
- `CircuitMembershipRevalidator` is the check: the compared set, the directory read, an answer recorded per
  account, the page-request shortcut, the 60-second bound, the fallback to a recorded answer, the count of
  failed reads in a row, and the settlement of a check at its bound - the lines
  `.agents/review/reviewer-comparison.md` ("THE LINE IS STOPPED HERE") records three review rounds in a row
  repairing and re-opening.
- `PageRequestRevalidationMiddleware` runs the same check before a page is prerendered and answers a refusal
  with a 403 page. It runs after `UseAuthorization` (`Program.cs` 561-573).
- `GroupAuthorizationHandler` (a singleton, `Program.cs` 125) decides every policy from the sign-in's group
  SIDs and the app's own stores, synchronously. A store it cannot read fails the policy with
  `AuthorizationStoreUnreadable`, which `WritePermission.HoldsAsync` (`Services/AuthorizationRecheck.cs`
  496-503) turns into "the check could not be made". It never asks the directory.
- Six pages decide their writes through the shared ask (`WritePermission` / `WriteAuthority`): Blocked Senders,
  MFA Reset, Risky Users, Intune Devices, AD Attribute Editor, the Event Log undo. The others ask
  `IAuthorizationService` themselves, once per click, per row or per file.
- Many reads inside an open page evaluate no policy. BitLocker Recovery asks its policy once, when the page opens
  (`BitLockerRecovery.razor` 269); its search (287), reveal and CSV download (496) ask nothing. Message Trace,
  Migration's report handlers and others are the same (survey, section (c)). Today only the timer stands
  between a removed operator's open tab and those reads.

## 5. Design

Names below are suggestions. Behaviour is binding.

### 5.1 The one rule

An answer about an account - its group membership and whether it is enabled - may be used while less than
`Authentication:RevalidationInterval` has passed since the read that produced it STARTED, on the monotonic
clock. A decision that needs an answer and has no usable one reads the directory first. When the directory
cannot be read the decision is **unverified**: it is refused, in words that say so, and nothing else changes -
no session ends, no principal is replaced, and the account's recorded answer is left as it was. There is no
timer, no older answer to fall back to, and no count of failures.

### 5.2 The check, and what is recorded

One singleton (`Authorization/OperatorAccessCheck.cs`) holds, per account SID, in memory, exactly two things:
the account's ANSWER (membership, enabled flag, when its read started) and the LOOKUP now under way for it, if
any. It answers two questions from that one store.

**The account's answer** (`AnswerAsync`): the recorded answer if the rule allows it; otherwise the outcome of
the account's lookup - the one under way, or a new one. An answer, or Unverified with the lookup's own account
of which controllers were asked, for what, and which answered.

**The session comparison** (`CheckAsync(user, capturedGrants)`), moved unchanged from
`CircuitMembershipRevalidator.RevalidateCoreAsync` and `Compare`. It answers Confirmed (the grants it
confirmed, the answer it rested on), Refused (`MembershipChanged`, `AccountDisabled` or `GrantRemoved`, the
removed SIDs, a detail that names no group) or Unverified (a detail saying why):

1. No usable account SID: Unverified.
2. Read the grant inventory. A store that cannot be read, or a name that cannot be translated: Unverified.
3. A captured grant the app no longer grants: Refused, `GrantRemoved`, without a lookup.
4. The sign-in carries a static grant the directory cannot attest to: Unverified.
5. Held SIDs = captured grants plus the grants the sign-in holds now. None: this one check passes as "nothing
   to confirm". It is not an answer: the account is not read, nothing is recorded, a tab is not made fresh by
   it, and it is never evidence that the account is enabled.
6. The account's answer, as above. Unverified stays Unverified.
7. Compare: disabled is Refused; a held SID missing is Refused; otherwise Confirmed.

A page request alone reads again when a recorded answer would refuse it - today's rule, kept, so that access
given back works at the next reload instead of one interval later.

**The lookup.** At most one per account at a time. Everyone who needs the answer while it runs waits for that
lookup and takes its outcome, failure included; none of them starts another. It runs under its own token,
cancelled `CircuitRevalidationSettings.LookupTimeout` (60 s, unchanged) after it starts, and under no caller's
token. An answer is recorded with the lookup's start time; a lookup that fails writes nothing, and the answer
recorded before it simply ages out. An answer that is already older than the interval when it arrives (a
lookup slower than a short interval) is recorded and is not usable: its waiters are Unverified. One lock
guards the two fields; nothing is awaited inside it. Answers the rule no longer allows are swept when an
answer is recorded (aud-a29j's rule, kept). Each lookup started is logged once, at Information, with the
account and who asked - the line section 14 counts.

**The caller** waits at most `LookupTimeout` from its own arrival, so never through two lookups. A caller
whose wait runs out, or whose token is cancelled, gets Unverified or its own cancellation and writes nothing.

### 5.3 Where the rule is asked, and why each place is needed

| Place | What it covers | What it cannot cover |
| --- | --- | --- |
| A page request (the middleware, as today) | Nothing of a page is rendered for a sign-in the directory refuses | Anything after the page is shown |
| A tab being opened (the gate's hold, as today) | Nothing in a new tab runs before one check has confirmed it | Anything later in the tab |
| Every policy decision (the handler, 5.5) | Every ask a page or the shared ask makes, including the asks of work already running; a grant relied on for the first time; a principal a page kept from earlier | Reads and actions that ask no policy |
| Everything the browser sends on an open tab (the gate, 5.6) | A click, a search, a reveal, a navigation, a reply - whatever the page behind it asks or does not ask | Work already running on the server, which sends nothing through the gate |

The handler and the gate are both needed. Without the gate, a removed operator could go on searching and
revealing on a page already open, because those reads ask no policy (section 4). Without the handler, the
next write of a run under way would not be refused when the directory cannot be asked - the run's ask goes to
a policy, not through the gate - and a group granted to a module after a tab was confirmed would be trusted
from the sign-in alone.

### 5.4 A page request, and a tab being opened

Both stay as they are and move onto `CheckAsync`.

- **Page request.** Confirmed: the page is rendered. Refused or Unverified: the existing 403 page with the
  existing words ("... could not be confirmed against Active Directory just now, so this page was not shown"
  for Unverified), one warning and one audit line, trigger `PageRequest`.
- **A tab being opened.** `OnCircuitOpenedAsync`, the hold on every activity until that check has answered,
  the throw when it does not confirm, the backstop at twice the lookup's bound and the provider's disposal
  token are kept as written. The page request has just recorded an answer, so the open check normally
  confirms from it without a lookup. A new tab that cannot be confirmed is not opened, as today: nothing in it
  ever runs and the browser shows the app's error banner with its Reload link. This is the one place a check
  that could not be made still marks a tab and blanks its principal, and it is a tab on which nothing has run.
- **A tab whose provider is not this app's**, with the off switch not set, is not opened and runs nothing.
  Today such a tab passes unchecked; this is the fail-closed answer the review asked for.

### 5.5 A policy decision

`GroupAuthorizationHandler` keeps every check it makes today, in the same order: module enabled, stores
readable, the sign-in in one of the policy's groups. A sign-in those refuse is refused as today and costs no
lookup. Where they would grant, the policy is granted only if the directory agrees:

- **A module's policy** (section access): the account's answer shows it enabled and in at least one of the
  policy's groups. With a usable answer recorded this is decided in memory, with no directory call, no name
  translation and no thread hop, so the handler stays as fast as it is.
- **An admin policy** (the static `Security:AdminGroups` list): the session comparison with nothing captured,
  as a page request makes it. It carries the translation of the list's names and the rule for a static group
  the directory cannot attest to.

The directory disagrees: the policy fails as a denial. Unverified: the policy fails with the existing
`AuthorizationStoreUnreadable` reason - never a grant, never a denial of the operator. The handler reads
nothing of the principal that it does not read today: the account SID is a claim beside the group claims it
already extracts, and the name is the one it already logs.

Not applied in two cases. With the off switch set, as everywhere. And when the framework evaluates a page's
own policy for an HTTP request (`context.Resource` is the `HttpContext`, and its endpoint renders a page - the
test the middleware already uses): the page-request check that follows in that request makes the whole
comparison and answers a refusal with its page and its audit line, which a failed policy there would replace
with a bare 403. Every other evaluation applies the rule, a page's own during prerender included.

What follows without touching another file:

- **The shared ask.** `WritePermission.HoldsAsync` already throws on `AuthorizationStoreUnreadable`, so an ask
  that could not be verified is a `WriteRefusal` that says the check could not be made
  (`CouldNotBeMade`), on every one of the six pages, at the first ask and at the last one before the write.
- **A page's own ask** (`AuthorizationService.AuthorizeAsync`) is refused. Those pages do not tell the two
  failures apart, so the refusal is in the page's ordinary words (section 5.7).
- **A principal a page kept from earlier** is decided on the directory's answer for its account, where today
  it is decided on its token alone.
- **Finding 1 cannot occur.** Nothing hands a caller a different principal because a check could not be made.
  Calendar Permissions' removal is refused at its own ask (`CalendarPermissions.razor` 377), before the target
  check (389-390) and the command (`CalendarPermissionService.cs` 239-247) are reached. Slice 2 proves it.

The handler ends no tab: it is a singleton and knows none. A refusal it gives rests on a recorded answer, and
the tab that asked is ended on that same answer by the gate at the next thing its browser sends.

Decisions that are not policies - a module-admin check, a protected-principal servicer grant, the Self-Service
Groups access-list check - read the sign-in directly and are not changed. The tab they are made on has been
compared within the interval.

The shared ask's own bound (`AuthorizationRecheck.Bound`, 30 s) stays. An ask still waiting on a lookup at 30
seconds refuses its write; the lookup runs on to its own 60, and an answer it brings is recorded and serves
the next ask. It never un-refuses the write that gave up.

### 5.6 What the browser sends on an open tab

`CircuitRevocationGate.CreateInboundActivityHandler`, for every inbound activity, in this order:

1. The tab is ended: dropped, as today.
2. The off switch is set: passed, as today.
3. The tab has not been opened yet: held on the open check, as today (5.4).
4. The tab is fresh and nothing is waiting: passed, with no wait and no allocation.
5. Otherwise it waits for the tab's check - the one under way, or a new `CheckAsync` with the tab's captured
   grants:
   - Confirmed: the grants join the tab's captured set, the tab is fresh, the activity is run.
   - Refused: the provider revokes exactly as today - mark, warning, one audit line, anonymous principal -
     and the activity is dropped. "This session has ended" shows.
   - Unverified: every activity that was waiting on that check is dropped. The tab is not ended and its
     principal is untouched. The notice of 5.7 is raised. Nothing is retried for the operator: the next thing
     the browser sends starts a new check.
   - The tab closed while it waited: dropped (the provider's disposal token ends the wait; the lookup goes
     on and records).

**Fresh** means all of: the tab's last check was Confirmed; the answer it rested on is still the account's
recorded answer; that answer's lookup started less than one interval ago; and the tab has not been handed a
principal since (a reconnect hands it one: the confirmation is dropped there, and a check that was under way
for the old principal confirms nothing). A tab with nothing to confirm is never fresh.

**Order.** Activities that waited on one check are handed on in the order they arrived, and one that arrives
while others wait goes behind them. Without this, text typed during the wait could be applied out of order.

**No activity is exempt.** The gate does not know, and does not try to learn, whether an activity is a click
or one of the browser's replies (aud-a29c, pipeline step 5, lists them). All are checked alike. Two things
follow, and both are stated limits rather than mechanisms:

- A tab that nobody touches but that the server is repainting - the status bar on every page
  (`GlobalProgress`, which repaints whenever any job of any operator moves), the job lists on Comms-10k,
  Conference Rooms and Admin Bulk Jobs - acknowledges each repaint, and an acknowledgement on a tab that is no
  longer fresh is checked. So such a tab costs at most one lookup per account per interval while updates
  arrive, and is ended when the directory says no. A tab that is sent nothing sends nothing.
- When a check is Unverified, a reply is dropped like a click. What that means for each kind:

| What the browser sent | Held while a check runs | Not run because the check was Unverified |
| --- | --- | --- |
| A click, typing, a form | Runs after it, in order | The operator repeats it |
| A navigation inside the tab | Runs after it | The page request for it is refused first by its own check; a page update that reaches the tab and is not run faults the tab (aud-a29c, step 7): error banner, Reload |
| An acknowledgement of a repaint | The page's after-render work waits | That repaint's after-render work does not run; the framework keeps at most 10 unacknowledged repaints and then stops repainting the tab until one is acknowledged (section 9) |
| The result of a call the server made to the browser (a confirm prompt, a download) | The waiting code waits | The waiting call ends with the framework's time-out, one minute, as an error in that page's code |
| A piece of an upload | The upload waits | The upload fails |

Every one of these is the closed direction: something stops; nothing runs unchecked.

### 5.7 What the operator is shown

| Situation | Words |
| --- | --- |
| Session ended | `SessionEndedNotice`, `SessionEndedMessages`: unchanged |
| A page request, Unverified | The existing 403 page |
| A tab being opened, Unverified | The app's error banner with Reload, as today |
| An open tab, Unverified at the gate | A notice in `SessionEndedNotice`, not modal, raised by a small circuit-scoped state object and cleared by the tab's next Confirmed: "Access could not be verified with Active Directory just now, so what you asked for was not carried out. Try again in a moment. If a run was under way, check its results before retrying." |
| The shared ask could not be made, and no write of that action has been issued | "Authorization could not be re-checked. Nothing was written." (unchanged) |
| The shared ask could not be made after a write of that action was issued | "Access could not be verified for the next change. Check the results before retrying." (new; `WriteRefusal.CouldNotBeMade` is true of both) |
| A page's own ask (a page not on the shared ask) could not be made | The page's ordinary refusal - for the permission pages "Authorization denied. Nothing was written.", said of that row or side only (`SelfGrantRefusalRecord.cs` 62) - and the tab's notice if the directory still cannot be asked when the browser next replies |

The notice is one note, three sentences, under 350 characters; the mechanism is in README. "Nothing was
changed" is said nowhere by this plan about a tab as a whole.

### 5.8 Audit and log

- Refused: one warning and one audit line per tab, as today (action `SessionRevalidation`, category
  `Authentication`), trigger `Activity` in place of `Interval`; `CircuitOpened` and `PageRequest` as today.
- Unverified is recorded under its own reason, `Unverified` (today's `LookupFailed` under a truer name), never
  under a reason that means the directory said no. A page request: one line per refused request, as today. A
  tab being opened: one line, as today. An open tab: one line when the notice is raised, carrying the lookup's
  account of the controllers, and none while the notice stays up - one per tab per outage, not one per click.
- The handler writes no audit line of its own: the page or the shared ask that asked records its refusal as it
  does today. Each failed lookup logs its own warning, as today.
- The off switch's startup lines are unchanged.

### 5.9 Invariants

1. Per account, at most one lookup is under way; whoever needs the answer meanwhile takes its outcome.
2. Only a lookup that returned an answer writes, stamped with the time it started.
3. A decision uses an answer only while the rule allows it.
4. A caller that stops waiting changes nothing.
5. An opened tab's session ends only when the directory says the account is disabled or out of a group, or
   the app's own settings no longer grant. A check that could not be made ends none.
6. On an opened tab no code path replaces, blanks or withholds an operator's principal because a check could
   not be made. Unverified is always a refusal given by the code that asked.
7. Activities that waited on one check are run in arrival order or not at all; a failed check answers all of
   them; the app retries none.
8. A tab's confirmation does not outlive its principal or the answer it rested on.
9. "Nothing to confirm" is not an answer.

### 5.10 Settings

None added, none removed, none renamed. `Authentication:RevalidationInterval` (default `00:05:00`, bounds
`00:00:30` to `01:00:00`, validated at startup as today) now means how old an answer may be.
`Authentication:RevalidationEnabled` is the off switch, unchanged. The 60-second bound stays a constant.

## 6. What is removed, and what is kept

| File | Removed | What replaces it, or why nothing needs to |
| --- | --- | --- |
| `MembershipRevalidatingAuthenticationStateProvider.cs` | Base class `RevalidatingServerAuthenticationStateProvider` and with it the framework's timer loop; `RevalidationInterval`, `ValidateAuthenticationStateAsync`; trigger `Interval` | Derives from `ServerAuthenticationStateProvider` and disposes itself. One method runs the tab's check for the gate. Kept: the claims copy (kd-90), captured grants (aud-a29d), `Revoke` and its fixed order, the audit writer, `ReportIfDisabled`, the reconnect guard, `CheckAtCircuitOpenAsync`, `RevokeUnconfirmedOpenCheck`, the `_disposed` source |
| `CircuitMembershipRevalidator.cs` | The whole file | `OperatorAccessCheck.cs`. Gone with nothing in their place: `FallbackWindow`, `FromRecordedAnswer`, `_fallbacks` (a failed lookup now ends nothing, so nothing stands in for it); `FailedReadsThatEndTheSession`, `Charge`, `CarriedOnBy` (no failure is counted); `CheckState.Outcome/Answer/AnswerArrived/CheckStarted`, `Publish`, `FallBackOrFail`, `SettlingPath`, `BeforeSettling`, `AfterSettling` (nothing is settled at a bound); the rule that a tab's check always reads |
| `CircuitRevocation.cs` | Nothing is deleted. `LookupFailed` is renamed `Unverified` and, with `PendingCheckTimedOut`, can be set only for a tab that was never opened | Their two messages stay; the notice cannot show them, as today |

Kept, each for a reason:

- **The hold on a new tab, its throw, and the disposal token.** They are what keeps the first batch of a new
  tab from running unconfirmed and what drops waiting work when a tab closes; nothing here replaces them.
- **The page request's "a refusal is read again".** Without it, access given back would be refused for up to
  an interval - an hour at the largest setting.
- **The 60-second bound, the four lookup slots and their accounting, `MembershipReadReport`,
  `DirectoryFailure`, and the sharing of one controller search** between lookups made at the same moment. The
  directory read is untouched.

## 7. Failure behaviour

| What happens | Page request | Tab being opened | Policy decision | Browser message on an open tab |
| --- | --- | --- | --- | --- |
| A usable answer is held | Decided on it; a refusal is read again | Decided on it | Decided on it, in memory | Passed if fresh; else compared, no lookup |
| No usable answer; the directory answers "member, enabled" | Shown, after one lookup | Opened | Granted | Run |
| The directory says disabled or out of a group; or the app's settings no longer grant | 403 "This page was not shown", audited | Not opened; marked; audited | Denied; the tab is ended at its next browser message | Dropped; tab ended, "This session has ended", audited |
| The first controller's call is not answered | A second is asked inside the same 60 s if one exists; its answer decides | Same | Same | Same |
| No answer (no other controller, both silent, a controller that hangs for the 60 s, or the lookup returns too old to use) | 403 "could not be confirmed", audited | Not opened; error banner; audited | Fails as "could not be read": the shared ask says the check could not be made; a page's own ask refuses | Dropped with everything waiting on that check; notice; one audit line per tab per outage; NOT ended |
| The check itself cannot be made (no account SID, unreadable settings store, a static group the directory cannot attest, an unexpected exception) | As the row above | As the row above | As the row above | As the row above |
| The audit write fails | Logged; the refusal stands | Same | - | Logged; the refusal or revocation stands |
| Off switch set | Nothing read, nothing refused | Nothing held | Decided as today | Nothing read, held or refused |
| The tab closes while something waits | - | Nothing held runs | The asker's own bound | Dropped; the lookup goes on and records |

## 8. What is promised, and what is not

**Time.** To open a page or to have anything the browser sends on an open tab run, an operator needs an answer
whose lookup started less than one interval ago. So a removed operator can still start something for at most
the configured interval - five minutes unless the setting was changed; thirty seconds to an hour is allowed -
measured from the start of the last lookup that still showed the access, plus the time the directory takes to
replicate the change to the controller that is asked. Not "five minutes, as today": today's fallback can
stretch one answer further than an interval, and that is removed.

**An action refused before it starts** is the only case in which nothing was changed by it.

**Work already started** is not interrupted. What happens next depends on whether it asks again:

- It asks a policy before its next write: the ask applies the rule (5.5). No usable answer and none to be
  had: that write is refused as "could not be verified"; on a no: denied. Earlier writes stand. This is so on
  the six pages of the shared ask before every write, and in the Mailbox and Calendar Permissions CSV runs
  before every row (`CsvRunPermission`, which keeps its first refusal: every later row is refused in the same
  words and nothing more is sent; the rows' own validation reads and audit records go on,
  `CalendarPermissionService.cs` 500 and 578-595).
- It does not ask again: it runs to its end. Confirmed at the code or taken from the survey: Licensing
  Updates' rows after the one ask per Apply (`LicensingUpdates.razor` 388-402, `LicensingUpdatesService.cs`
  319-376); a single Conference Rooms Finder or Type change, one ask and then several commands
  (`ConferenceRooms.razor` 1118-1153); Emergency Disable's up to six writes; Migration's batch creation and
  its bulk batch and mailbox actions; the later writes of any click that asks once.
- It never asked, and rests on the check made when the page opened: Message Trace's detail export, Migration's
  report export and report files, BitLocker's reveal and CSV, Message Trace Reports' download. The click that
  starts each is covered by the gate; nothing after it is.
- Reads started by a repaint or by the end of an upload - Blocked Senders' list (`BlockedSenders.razor`
  175-195), Conference Rooms' per-row lookups after a CSV upload (`ConferenceRooms.razor` 1220-1267) - are
  covered at the browser message that starts them, and then run to their end.
- The claim made as a write is issued (`WriteAuthority.RefusalAtIssue`) reads only whether the tab has been
  ended. An answer that ages out between a write's last ask and its issue - on the six pages, the time the
  write waits for a thread to issue it - does not stop that write.

**How this plan depends on the unfinished re-check work.** The Constitution requires every mutating operation
to re-check authorization immediately before the write. The survey of 2026-11-17 records that only the six
pages above meet it and that the rest are owed. This plan does not do that work, does not assume it done, and
claims nothing for a write beyond its last ask. What it changes is what an ask means: every ask now also
requires a usable directory answer. Each module the re-check work moves gains that at its new last ask with no
further change here, and its "could not be made" wording with it.

**A queued job** (Comms-10k replace, Conference Rooms bulk, the Message Trace and Migration exports) runs from
the snapshot taken at submission - for Migration's export, of the principal saved when the page opened
(`Migration.razor` 3117-3123; the survey records the same of Message Trace's). It starts and continues after
the operator is removed from the directory,
whether or not the tab is open: the owner's recorded decision (`.agents/decisions.md`, "Off-circuit
authorization = option (a)"). Before every row and once at completion it re-reads the app's own settings; a
refused row is recorded and the next row is checked on its own (`BulkJobService.cs` 662-708, 843-854). The
click that submits a job is covered by the gate.

**An untouched tab** is not ended while nothing is sent to it; it shows what it showed. While the server
repaints it (5.6) it is checked, at most once per account per interval, and a removed operator's tab is ended
at the first repaint after its answer has aged out. So what such a tab can still receive after a removal is
what the server sends within one interval, plus the repaints that arrive while one lookup runs. This includes
Admin Bulk Jobs, which re-reads every operator's jobs and any opened row details on each job movement
(`AdminBulkJobs.razor` 200-207, 236-247), and Comms-10k, which asks its policy again on every job movement of
anyone (`Comms10k.razor` 1194-1206, 972) - there the lookup is started by the handler, before the repaint.
During an outage each acknowledgement, and each such ask, tries the directory again (one lookup at a time per
account), and the tab stops being repainted after the framework's 10.

**What the comparison does not cover.** Self-Service Groups can allow a change through a group on the target
group's own access-control list, read from the sign-in at the moment of the call
(`SelfServiceGroupService.cs` 436-446, `GroupMembershipAce.cs` 126-176); those groups are not in the grant
inventory and are not compared. An account that holds none of the groups the app grants through is never
looked up, so nothing notices that it was disabled; it can reach only the home page.

**Access given back.** An ended tab stays ended; it needs a reload. The reload's page request reads again when
its recorded answer refuses, so it works as soon as the controller asked shows the access and the Windows
sign-in carries the group.

**With the off switch set** nothing is checked, as today.

## 9. Facts taken from Microsoft's documentation (fetched 2026-12-01)

- `CircuitHandler.CreateInboundActivityHandler`: "Creates a handler that gets invoked when inbound activity on
  the circuit causes an asynchronous task to be dispatched on the server."
  (learn.microsoft.com/dotnet/api/microsoft.aspnetcore.components.server.circuits.circuithandler.createinboundactivityhandler)
- "Inbound circuit activity is any activity sent from the browser to the server, such as UI events or
  JavaScript-to-.NET interop calls." (learn.microsoft.com/aspnet/core/blazor/fundamentals/signalr, "Monitor
  server-side circuit activity") `CircuitInboundActivityContext`'s only public member is `Circuit`. The
  framework offers no way to tell one activity from another, which is why the gate does not try.
- "If a custom circuit handler's methods throw an unhandled exception, the exception is fatal to the circuit."
  (same article) - why an activity is dropped and never thrown.
- `CircuitOptions.MaxBufferedUnacknowledgedRenderBatches`: "Gets or sets the maximum number of render batches
  that a circuit will buffer until an acknowledgement for the batch is received." "Defaults to `10`." "When
  the limit of buffered render batches is reached components will stop rendering and will wait until either
  the circuit is disconnected and disposed or at least one batch gets acknowledged."
- `CircuitOptions.JSInteropDefaultCallTimeout`: "Gets or sets a value that indicates how long the server will
  wait before timing out an asynchronous JavaScript function invocation." "Defaults to `1 minute`." The app
  sets neither option.
- "When using endpoint routing, authorization is typically handled by the Authorization Middleware, and the
  Resource property is an instance of HttpContext."
  (learn.microsoft.com/aspnet/core/mvc/security/authorization/policies) - the test of section 5.5.
- "If a handler calls context.Succeed or context.Fail, all other handlers are still called." and "To guarantee
  failure, even if other requirement handlers succeed, call context.Fail."
  (learn.microsoft.com/aspnet/core/security/authorization/policies)
- `RevalidatingServerAuthenticationStateProvider`: "A base class for AuthenticationStateProvider services that
  receive an authentication state from the host environment, and revalidate it at regular intervals." It
  derives from `ServerAuthenticationStateProvider`, which implements
  `IHostEnvironmentAuthenticationStateProvider`. Deriving from the latter keeps how a circuit is handed its
  principal and drops only the interval.
- "The authentication context is maintained for the lifetime of the connection and is re-evaluated on
  reconnection." (learn.microsoft.com/aspnet/core/blazor/security)

Not in Microsoft's documentation, and therefore assumptions:

- That a tab nobody touches and the server does not repaint sends nothing through the gate. Section 14, item
  1 shows it on dev before the timer is removed; if it does not hold, slice 4 is not built.
- That a repaint which changes nothing on screen is still sent and acknowledged. It decides only how often an
  untouched tab is checked while jobs run, never whether something runs unchecked.
- That a later acknowledgement makes up for one that was not run. If it does not, a tab whose acknowledgement
  was dropped during an outage stays stalled until it is reloaded.

## 10. Slices

Each is built, reviewed and merged on its own, in this order. Each bumps the base app version at merge (shared
code; no module version changes). Every slice: `dotnet build ExchangeAdminWeb.slnx -c Release`,
`dotnet test ExchangeAdminWeb.slnx`, the format check, `git diff --check HEAD`. Fakes only: no test contacts a
directory. For every new test the builder shows the mutation that fails it, then restores. Slices 1 to 3 only
add; the timer runs until slice 4.

### Slice 1 - the one rule; page requests use it

Build: `OperatorAccessCheck` (5.2) and its three-way result. The types the page request and the audit row
need are migrated here, not deleted later: `PageRequestRevalidationMiddleware` takes the new result (an
unexpected exception and the fallback reason become Unverified, where they are `LookupFailed` today, lines
84-87 and 151); the audit writer (`WriteAuditLine`) takes the reason as text, so the middleware and - until
slice 4 - the old revalidator's result can both call it; the registration in `Program.cs`; the tests kept.
The circuit keeps the old revalidator and its own recorded answers until slice 4 (at most one extra lookup per
account per interval meanwhile). README: the page-request paragraph.

Tests (new `OperatorAccessCheckTests`; `PageRequestRevalidationTests` rewritten where it tests the fallback or
the count): a usable answer costs no lookup; an aged one costs exactly one; two callers at once cost one
lookup and both get its outcome; a failed lookup is Unverified for every caller that was waiting, none of them
starts a second, the recorded answer is as it was and the next call looks up again; ten failed lookups in a
row are ten Unverified and nothing else; a caller that cancels does not stop the lookup, which records; an
answer is aged from its lookup's start, at the exact boundary; with a 30-second interval, a lookup that
returns after 30 seconds and before 60 is recorded and its waiters are Unverified; a recorded refusal refuses
a tab's check without a lookup inside the interval, and a page request looks up again; a removed grant
refuses without a lookup; each "cannot be made" cause is Unverified; "nothing to confirm" records nothing and
a later check that holds a grant looks up; a caller's wait is bounded from its own arrival and carries the
lookup's report; the sweep. For the middleware: Unverified is a 403 with the existing words and one audit
line whose reason is `Unverified`; an unexpected exception likewise; Refused is a 403 with its own reason;
Confirmed renders.
Mutations that must fail: start a lookup per caller; stamp the answer with its arrival time; clear or replace
the answer on a failed lookup; link the lookup to the caller's token; `<=` for `<` at the boundary; let a
waiter of a failed lookup start another; record "nothing to confirm" as an answer; treat Unverified as
Confirmed in the middleware; write Unverified to the audit row under a reason that means the directory
refused.

### Slice 2 - every policy decision asks the rule

Build: section 5.5 in `GroupAuthorizationHandler`; the second wording of 5.7 in `AuthorizationRecheck`
(the permission notes that a write of its action has been claimed, `WritePermission.ClaimTheWrite`). No page
is edited. README: an ask now needs the directory's answer; the two wordings.

Tests: the sign-in matches and a usable answer agrees - granted, completed synchronously, no lookup; no usable
answer - one lookup, then decided; the directory says the account is in none of the policy's groups - denied
whatever the sign-in carries; disabled - denied; the lookup fails - the policy fails with
`AuthorizationStoreUnreadable` and not as a denial; the sign-in does not match, the module is disabled or a
store cannot be read - as today, with no lookup; an admin policy runs the session comparison, and a static
group the directory cannot attest fails as "could not be read"; off switch - today's decision, no lookup; a
page request's own endpoint evaluation does not apply the rule and makes no lookup; a principal kept from
earlier is decided on the directory's answer; a group granted to a module after the answer was recorded is
compared against the recorded membership. The shared ask: an ask that could not be verified is
`WriteRefusal.NotMade` with "Nothing was written" while no write of that action has been issued and with the
second wording once one has, `CouldNotBeMade` true of both; a lookup still running at the ask's 30 seconds
refuses the write, nothing is sent, and the late answer serves the next ask. Calendar Permissions, single
removal (finding 1): with the directory unreadable and no usable answer, and again with the directory saying
"not a member", the page's ask refuses and `Remove-MailboxFolderPermission` is never invoked. A permission CSV
run whose row ask is unverified: that row and every later row are refused and none is written, while the
rows' validation and audit records continue.
Mutations that must fail: grant on the sign-in alone when the lookup fails; fail an unverified policy as a
denial; apply the rule to a page request's endpoint evaluation; skip the rule for an admin policy; say
"Nothing was written" after a write of the action was issued.

### Slice 3 - what the browser sends on an open tab is checked

Build: section 5.6 in the gate, behind the open hold, which is not touched; the provider's check for the gate
and its "fresh" test, with the confirmation dropped where the host hands the tab a principal; the notice
state and the notice (5.7); audit as in 5.8; the fail-closed answer for a provider that is not this app's.
The timer still runs. README: what is checked on an open tab; the notice. In-app help: the notice's text.

Tests: a fresh tab passes an activity synchronously with no check; a tab that is not fresh holds it until the
check answers; Confirmed runs it; Refused drops it, revokes, writes one audit line with trigger `Activity`;
Unverified drops everything that was waiting on that check, does not revoke, leaves the principal as it was,
raises the notice and writes one audit line; a second failed check while the notice is up writes none; a
later Confirmed clears the notice; after a failed check nothing is retried and the next activity starts a new
check; three activities that waited run in arrival order and one arriving while they wait runs after them;
no activity passes a tab that is not fresh without a check; on an ended tab everything is dropped; with the
off switch nothing is held; a tab that closes while an activity waits runs nothing and audits nothing (the
existing test for the open check, `CircuitRevalidationTests` 1091-1115, is kept and given a twin for an
activity); a tab confirmed on an answer since replaced is not fresh; a tab handed a principal is not fresh,
and a check that was under way for the old one confirms nothing; a tab with nothing to confirm is never
fresh; with the switch on and a provider that is not this app's, nothing runs.
Mutations that must fail: pass on Unverified; revoke on Unverified; let a fresh arrival overtake the waiters;
retry a failed check for its waiters; skip "still the recorded answer"; keep a confirmation across a replaced
principal; pass when the provider is not this app's.

Gate to slice 4: section 14, item 1. If an untouched tab that is sent nothing is seen to start a check, stop
and hand back; the timer is not removed on an assumption that did not hold.

### Slice 4 - the timer and what served it are deleted; the open check moves onto the rule

Build: section 6. Nothing is added except the tests that prove absence. README: the "Session Revalidation"
section is rewritten whole (section 11). `appsettings.json.sample`: the note on the interval.
`docs/SessionRecheckDcRetry-Plan.md`: one line in its header saying which of its sections this plan replaced.

Tests removed with what they tested: the interval loop, the fallback, the count, the settling order. Tests
kept and re-pointed at the rule: every test of the open check, its hold, its throw, its backstop and its
close-while-waiting. Tests that prove the old behaviour is gone: the provider's base type is
`ServerAuthenticationStateProvider` and no type in the app derives from the revalidating base; no timer, no
`PeriodicTimer` and no `Task.Delay` in `Authorization/` or `Middleware/` (source-text test); a directory that
fails every lookup for several intervals ends no opened tab and refuses every activity; a tab left alone for
several intervals, sent nothing, causes no lookup and no inventory read; a new tab whose page request
recorded an answer is opened without a lookup; a new tab that cannot be verified is not opened, nothing it
held runs, and its audit line's reason is `Unverified`; no path on an opened tab can set `Unverified` or
`PendingCheckTimedOut` as the tab's reason.
Mutations that must fail: derive from the revalidating base again; end an opened tab on Unverified; return
from the open hook where it throws.

## 11. README and in-app help

README "Session Revalidation" is rewritten, not appended to, and comes out shorter. It says: when the
directory is asked (5.1, 5.3, in plain words); what ends a session; what a check that cannot be made does at
each of the four places and what the operator is shown; the two settings and what the interval now means; the
off switch and the static-group rule (unchanged text); the controller retry (unchanged text, minus the
counting rule); what is not covered, from section 8. The bullet "One failed lookup does not end a session" is
deleted; "When a tab connects" and "Before a page is shown" stay, corrected. Each slice changes the sentences
its behaviour makes untrue, in the same commit.

In-app: the notice text of 5.7 and the second wording of the shared ask. No page note or hover tip mentions
the interval today, so none changes. No write control is added, so `ClickGateRegistry` is not touched.

## 12. Rollback

- At once, without code: the off switch (`Authentication:RevalidationEnabled=false` and a restart). It turns
  every check off - the handler's and the gate's included - as it does today, and is logged and audited at
  startup.
- By code: revert the slices' merge commits newest first. Slices 1 to 3 add; reverting slice 4 brings the
  timer back as it was. No setting, schema, stored data or deploy script changes, so nothing but code is
  rolled back.

## 13. The review's findings, one by one

Each was confirmed at the code it cites before it was answered. None is disputed.

| # | Finding | Verdict | How the plan answers it |
| --- | --- | --- | --- |
| 1 | A calendar removal reaches Exchange after the check failed | Confirmed | No principal stands in for "unverified"; the refusal is the page's own ask (5.5); slice 2 proves the command is not sent |
| 2 | Foreground work issues writes after the cutoff | Confirmed | Section 8 names the paths and says what the plan does not claim; the dependency on the re-check work is stated, not assumed |
| 3 | "At most five minutes, as today" misleads | Confirmed | Exec summary and section 8: the configured interval, from the lookup's start, plus replication; an ended tab needs a reload |
| 4 | Some access is outside the comparison | Confirmed | Both limits are in the exec summary; "nothing to confirm" is not an answer (5.2 step 5, invariant 9) |
| 5 | A fresh answer does not prove this tab's current grants | Confirmed | A handed principal drops the confirmation (5.6); the handler compares the group it relies on at every decision (5.5) |
| 6 | A browser reply can release work or carry a decision | Confirmed | No reply is exempt; every kind is checked and its refusal is defined (5.6); dev traces each kind (section 14) |
| 7 | Removing the open and close safeguards loses two guarantees | Confirmed | Both are kept as written (5.4, section 6); a provider that is not this app's is refused |
| 8 | An untouched tab causes checks for others' jobs and keeps receiving data | Confirmed | Stated in the exec summary and section 8; receiving is bounded by the interval because acknowledgements are checked |
| 9 | "Nothing was changed" is unsafe for a run under way | Confirmed | Section 5.7: said only before anything was issued; a second wording after; the CSV run is described as it behaves (section 8) |
| 10 | Queued jobs leave the tab's protection at submission | Confirmed | Section 8 says so, tab open or not, and describes the per-row and completion checks as they are |
| 11 | The queue defeats the wait and the audit during an outage | Confirmed | One failed check answers all its waiters, nothing is retried, one audit line per tab per outage (5.6, 5.8); the 30-second bound is kept and said (5.5) |
| 12 | A second controller is promised where none is asked | Confirmed | Slice 6 is dropped; the retry is described as it is (exec summary, section 7) |
| 13 | The idle-read test can pass without observing a read | Confirmed | Lookups are logged where they start and counted for an isolated account; inventory reads are counted apart; the 30-second case is a test (5.2, slice 1, section 14) |
| 14 | Slice 5 deleted types the refusal and audit paths need | Confirmed | Migrated in slice 1; `Unverified` reaches the 403 and the audit row under its own name |

## 14. What only the dev environment can show

1. After slice 3, before slice 4 (its gate): with a test account that has one tab and no other session, the
   tab left untouched for longer than two intervals while no job runs starts no check and no lookup (the
   Information lines of 5.2 and of the gate's check); its first click afterwards starts exactly one, and how
   long that lookup takes is written down (it replaces the estimate in the exec summary). Inventory reads are
   counted apart from lookups: an untouched tab causes neither.
2. With the interval at its 30-second minimum in dev's own settings file (the setting is per instance),
   each kind of browser message crossing the boundary is held and then run: a click, a navigation inside the
   tab, an acknowledgement of a status-bar repaint, the result of a download, an upload still streaming.
3. Typing quickly into a search box as the first action after a pause yields the text in order.
4. A test account disabled, and one removed from its group: the next action is refused, the tab shows the
   notice, the audit line is there.
5. A permission CSV run longer than the interval: one lookup per interval in the log, rows unaffected.
6. An untouched tab while a job runs in another operator's tab: at most one lookup per interval for the
   untouched tab's account, and the count is written down (the stated limit, measured).
7. An app-pool recycle with tabs open: each reload is one page request and at most one lookup per account.

Not reproducible on demand: a controller that does not answer, and so everything in the right-hand column of
the table in 5.6. Nothing may be done to a real controller to provoke it. The gate's own behaviour is pinned
by fakes; what the browser then does is read from the first real occurrence, in the log and the audit.

## 15. Risks and known limits

- **The handler is on every permission decision.** A defect there denies everyone or grants on the sign-in
  alone. It adds one in-memory comparison when an answer is usable and waits only when none is; the tests of
  slice 2 pin both directions, and the off switch removes it.
- **A held action shows nothing while it waits.** Normally a second or three; up to 60 when a controller hangs
  without failing, and only then does the notice appear. Page loads already behave this way.
- **Steady work pauses once per interval.** The only remedy that needs no timer is a longer interval, which
  lengthens the removal window by the same amount.
- **An interval shorter than a lookup** makes every check Unverified. A healthy lookup takes seconds and the
  minimum is 30.
- **During an outage** a tab is inert; one that was in the middle of something may stall, lose an upload, or
  show the error banner and need a reload (5.6). Each new browser message tries the directory again; the four
  slots and the once-a-minute limit on rediscovery still bound what the server does to the directory.
- **Pages not on the shared ask** word an unverified re-check as a denial (5.7). No page is edited to change
  it here; it goes when the page moves to the shared ask.
- **Menu entries** are policy decisions. One evaluated while no usable answer can be had is hidden until it
  is evaluated again. It needs a repaint of the menu that no click caused, during an outage.
- **Tabs being repainted are still checked** (5.6), other operators' jobs included.
- **Between slices 1 and 4** two sets of recorded answers exist and the timer still runs: correct, slightly
  more lookups, and still signs out on two failed timer reads. Prod should take the slices together.
- **Unchanged limits of the directory read:** a command that never returns keeps a slot until the app pool is
  recycled; two controllers that disagree are not reconciled; the classifier's two queued low findings.

## 16. Alternatives considered and not taken

- **Only where the app already decides** (the handler, the shared ask, the page request) and no gate. It
  needs no check on browser messages at all, but reads inside an open page ask no policy (section 4): a
  removed operator could search and reveal on an open page until he opened another.
- **Exempt the browser's replies** (the first draft). Untouched tabs would then cost nothing even while jobs
  run, but it needs a way to tell a reply from a click that Microsoft does not document, and a reply can
  release work (finding 6).
- **Repaint the status bar only for the operator whose job moved.** It would remove most of the lookups
  untouched tabs still cost while jobs run. It is a small, separate change to a shared component and can be
  asked for on its own; it is not needed for anything promised here.
- **Refuse a write at issue when its answer has aged out since the ask.** It would make the interval a hard
  bound for the six pages, at the price of refusing writes whose ask passed seconds earlier. Not taken; the
  gap is stated in section 8.
- **Keep a short timer only for tabs that are receiving updates.** It is the background check the owner asked
  to remove.
- **Fall back to an older answer when the directory cannot be asked.** That lets an action through on a check
  that was not made.
