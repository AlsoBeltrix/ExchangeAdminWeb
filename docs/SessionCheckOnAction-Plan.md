# The session check is made when something needs the answer, not on a five-minute timer

Status: Approved - by the owner 2026-12-02 ("yes" to the exec summary put to him whole, `.agents/decisions.md`), and amended by his answer of 2026-12-04 ("1", reload required - the paragraph of that date in the exec summary); slices 1 to 3 merged, each with the repairs of its review (17591c90 and 22d4b924; 68fa4902 and 193f0501; 4555a33f and 82ed5c05), not deployed; slice 3b follows, on the answer of 2026-12-04; slice 3c follows, on his answer "A" of 2026-12-04 to the one question in the exec summary (Migration's three exports left out); slice 4 waits for the dev gate of section 14
Owner: Michael
Revision: 2 (2026-12-01), rewritten after the plan's one review - Codex, not ready, 1 critical, 8 high, 5 medium
(`.agents/review/session-check-on-action-plan-codex-2026-12-01.md`). Section 13 answers each finding.
Amended 2026-12-04 for the owner's decision of that date (`.agents/decisions.md`): sections 4a, 5.11 and 5.12
and slices 3b and 3c are new; the exec summary, 3, 5.1, 5.6 to 5.9, 7 to 12 and 14 to 16 are changed where
they said, or rested on, a tab that carries on at the next click. Each changed passage carries the date.
The amendment had its one review the same day (same-family: no critical or high, nine findings, all
admitted; `.agents/review/session-check-reload-plan-samefamily-2026-12-04.md`); the text is as repaired after it.
Last verified against code: branch `plan/session-check-on-action` with master `936258a9` merged (app 2.37.42) / 2026-12-01;
the amendment against branch `plan/session-check-reload` at master `46504a2d` (app 2.37.85) / 2026-12-04
Evidence: `Authorization/GroupAuthorizationHandler.cs`, `Authorization/MembershipRevalidatingAuthenticationStateProvider.cs`,
`Authorization/CircuitRevocationGate.cs`, `Authorization/CircuitMembershipRevalidator.cs`, `Authorization/CircuitRevocation.cs`,
`Authorization/CircuitRevalidationSettings.cs`, `Authorization/AuthorizationGroupInventory.cs`,
`Middleware/PageRequestRevalidationMiddleware.cs`, `Services/AuthorizationRecheck.cs`, `Services/ExchangeServiceBase.cs`
(`CsvRunPermission`), `Services/OperatorMembershipDirectory.cs`, `Services/Jobs/BulkJobService.cs`, `Program.cs`,
`Components/Shared/GlobalProgress.razor`, `Components/Shared/SessionEndedNotice.razor`, the pages the review cites,
`.agents/review/recheck-survey-2026-11-17.md`, `.agents/review/findings/aud-a29c.md` (the circuit pipeline, traced).
For the amendment: `Authorization/CircuitAccessNotice.cs`, `Authorization/OperatorAccessCheck.cs`,
`Components/App.razor`, `Components/Layout/MainLayout.razor`, `Components/Shared/InFlightWorkGuard.razor`,
`Components/Shared/UnsavedChangesGuard.razor`, `Services/Progress/ActivityProgress.cs`,
`ExchangeAdminWeb.Tests/CircuitRevalidationTests.cs`, the pages of section 5.12,
`.agents/review/session-check-slice3-codex-2026-12-02.md`.
Authority: subordinate to `docs/ProjectConstitution.md` and `AGENTS.md`. Approval: the owner approved the
exec summary below on 2026-12-02 (`.agents/decisions.md`): the four slices and their tests, no more. His answer
of 2026-12-04 adds slice 3b and its tests, no more; slice 3c is not approved. Written against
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
  started is not carried out, nothing is changed, and the tab must be reloaded (the paragraph dated
  2026-12-04, below). In a run under way earlier rows stand and the next write that asks is refused -
  "Access could not be verified for the next change. Check the results before retrying." No open session
  is ended.
- The first action after an answer ages out waits for one directory read: 1-3 seconds (an estimate), up to 60.

**Amended 2026-12-04 - your answer "1": reload required.** When the app cannot check an operator's access
as their browser sends something on an open tab, that tab takes nothing more until it is reloaded. What
was sent is not carried out, the page is dimmed and blocked, and a notice says: "Access could not be
verified with Active Directory just now. Reload the page to continue. Work already started on this page
may still be running, and reloading can stop it - check what it changed before repeating it." The failed
check ends no session and records no removal: one audit line for each blocked tab says the check could
not be made. Until the timer is removed (slice 4), the timer can still end a session after two failed
reads in a row, as today. A reload brings the page back as soon as Active Directory answers; a reload
made before that is refused and audited, as any page request is today. This replaces the tab that showed
"try again in a moment" and carried on at the next click: a box ticked or a value typed during the
failure can no longer go out later with the old value, a screen can no longer stop updating while its
buttons still act, the notice no longer says a download did not happen, and an outage no longer costs a
directory lookup and a log warning for every click. **Cost:** every tab that sent something, or was
being sent updates, during the failure must be reloaded, and what was typed there and not yet submitted
is lost. If a run was going on that tab, it goes on, but the screen may stop showing its progress; the
reload stops whatever is left of it; and what a finished run showed on the screen is lost with the
reload. A queued job is not affected. One more slice of shared code (3b); no module, setting or deploy
change. **Biggest risk:** the notice must reach a screen that may have stopped updating; it is sent by a
separate route, and dev shows what the browser does with it before prod takes it. **Your "1" authorises**
slice 3b and its tests, no more.

**Decided 2026-12-04 - your answer "A": the record of a download is written when the file is sent
(slice 3c).** Migration is closed by your order, so its three exports are left as they are; the slice
changes the other nine exports on eight pages. What was put to you: Twelve exports on nine
pages write their audit line only after the browser confirms the download. When that confirmation is
lost - to a failed check, or on a blocked tab - the file may have arrived while its audit line is missing
(nine of them) or says the export failed (three). Slice 3b does not change that. The choice is which
mistake the record may make. Written after the browser's answer, as today, the line can miss an export
that did arrive. Written when the app sends the file, it can record an export that never arrived,
because the operator's connection may have been down at that moment. Recommended, as slice 3c: write the
line when the file is sent, and have the page say "sent, not confirmed" when the browser does not answer,
where today it says "failed", shows an error text or says nothing - for a record of who was given what,
one line too many is the safer mistake. The line would then mean "sent", not "received"; no audit name,
field or value is added. On the three pages that record a failed export today, an export the browser
itself reports as failed would leave two lines: sent, then failed. It changes those nine pages and adds
one shared piece of code they all call; the app version and those modules' versions go up, and README
changes. The alternative that needs nothing from you: leave the pages as they are and keep this as a
known limit. **Your "A" authorises** slice 3c and its tests, no more.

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

**What it costs.** Four slices of shared code and the README, and a fifth (3b) since 2026-12-04; no
module, setting or deploy change.
**Biggest risk.** The check moves into the one place every permission decision is made, so a mistake
there shows on every page; the off switch still turns it all off. What a tab does while Active Directory
is down cannot be shown on dev; since 2026-12-04 it stops and asks for a reload (above). The timer is
removed last, after dev has shown an idle tab causes no check. **Approving authorises** those four slices
and their tests, no more; your answer of 2026-12-04 adds slice 3b and its tests.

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

Amended 2026-12-04. Slice 3b stays inside this scope: shared code, no page of any module. Slice 3c, which
is not approved, would edit the nine pages named in section 5.12, in the one way that section states, and
nothing else of any module.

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

### 4a. What exists after slice 3 (read at `46504a2d`, app 2.37.85, 2026-12-04)

Slices 1 to 3 and the repairs of their reviews are merged; no commit has touched the files below since
`82ed5c05`. This is the code the amendment of 2026-12-04 changes, and where the four problems put to the
owner sit.

- **The gate's order** (`Authorization/CircuitRevocationGate.cs` 146-163): an ended tab's message is
  dropped (148-149); with the switch on and a provider that is not this app's, dropped (152-153); before
  the open check has confirmed, held on it (155-156); with the switch off, or with nothing waiting and the
  tab fresh, handed on at once (159-160); otherwise `WaitForCheckAsync` (162).
- **A dropped message leaves no mark on the tab.** A message that must wait joins the queue, or starts
  one, under the gate's lock (177-195). `DecideWaitingAsync` (216-263) decides a batch by one check
  (235-237) and releases or drops each message (257:
  `next.Turn.TrySetResult(confirmed && !ended ? Start(next) : null);`), then goes round its `while (true)`
  (220): whatever arrived meanwhile, and whatever arrives later, is given a new check and runs if that one
  confirms. So a tick dropped by a failed check is followed by a click that passes once the directory
  answers. The test
  `AfterAFailedCheck_NothingIsRetried_ASecondFailureWritesNoLine_AndALaterConfirmationClearsTheNotice`
  (`ExchangeAdminWeb.Tests/CircuitRevalidationTests.cs` 1363-1403) pins exactly that: "dropped", "dropped
  again", then "confirmed" runs.
- **A lookup and two log lines for each message sent during an outage.** Each such check logs "Access
  check started for an open tab's activity (the tab was not fresh)" at Information (gate 272-273), and
  each lookup that fails logs "The directory lookup for {Account} failed: {Failure}" at Warning
  (`Authorization/OperatorAccessCheck.cs` 715-719). Only the audit line is held to one while the notice is
  up.
- **Where "could not be made" is applied.** In the provider
  (`Authorization/MembershipRevalidatingAuthenticationStateProvider.cs` 403-405:
  `RaiseNotice(user, result.Detail); return ActivityCheckOutcome.Unverified;`). `RaiseNotice` (411-436)
  raises the tab's `CircuitAccessNotice` and, only when it comes up, writes one warning and one audit line
  (reason `Unverified`, trigger `Activity`). The gate's own catch of a check that threw (gate 286-291)
  returns Unverified and raises nothing.
- **What takes the notice down.** The tab's next confirmed check (provider 392) and the timer's own
  confirmation of the tab's principal (provider 222-225, the repair merged at `82ed5c05`), both through
  `CircuitAccessNotice.Clear` (`Authorization/CircuitAccessNotice.cs` 50-62).
- **The notice is one object per tab** (`Program.cs` 181, `AddScoped<CircuitAccessNotice>()`). Its text is
  `CircuitAccessNotice.Message` (15-17: "... so what you asked for was not carried out. Try again in a
  moment. ..."). It reaches the screen only as a repaint: `Components/Shared/SessionEndedNotice.razor`
  33-36 draws it and 46-48 asks for the repaint (`_ = InvokeAsync(StateHasChanged)`). It is a status line
  beside the page (`SessionEndedNotice.razor.css` 12-21); the page behind it stays live.
- **A reconnect of the same circuit** hands the tab a principal (provider 147-161): a new hand-over, the
  tab no longer fresh; nothing else about the tab changes.
- **The retained timer** (`ValidateAsync`, provider 175-232) still asks for every open tab every interval,
  through the old revalidator, and still ends a session on its refusal.
- **Downloads.** Every file the app hands to a browser goes through one script function
  (`Components/App.razor` 102-120), which has started the download before it returns; the page's
  `await JS.InvokeVoidAsync("downloadFile", ...)` waits for the browser's answer to that call. Twelve
  exports write their audit line only after that await (5.12).

## 5. Design

Names below are suggestions. Behaviour is binding.

### 5.1 The one rule

An answer about an account - its group membership and whether it is enabled - may be used while less than
`Authentication:RevalidationInterval` has passed since the read that produced it STARTED, on the monotonic
clock. A decision that needs an answer and has no usable one reads the directory first. When the directory
cannot be read the decision is **unverified**: it is refused, in words that say so, and nothing else changes -
no session ends, no principal is replaced, and the account's recorded answer is left as it was. There is no
timer, no older answer to fall back to, and no count of failures. One thing does change since 2026-12-04,
at the gate alone: the tab whose browser sent the message takes nothing more until it is reloaded (5.11).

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
2. The tab has latched (5.11; added 2026-12-04): dropped. Nothing is checked, asked, logged or audited.
3. The off switch is set: passed, as today.
4. The tab has not been opened yet: held on the open check, as today (5.4).
5. The tab is fresh and nothing is waiting: passed, with no wait and no allocation.
6. Otherwise it waits for the tab's check - the one under way, or a new `CheckAsync` with the tab's captured
   grants:
   - Confirmed: the grants join the tab's captured set, the tab is fresh, the activity is run.
   - Refused: the provider revokes exactly as today - mark, warning, one audit line, anonymous principal -
     and the activity is dropped. "This session has ended" shows.
   - Unverified: every activity that was waiting on that check is dropped. The tab is not ended and its
     principal is untouched. The tab latches, and the notice of 5.7 is sent to the browser (5.11). Nothing
     is retried, and nothing the browser sends afterwards starts a check. (Amended 2026-12-04: as approved
     on 2026-12-02, the next thing the browser sent started a new check.)
   - The tab closed while it waited: dropped (the provider's disposal token ends the wait; the lookup goes
     on and records).

**Fresh** means all of: the tab's last check was Confirmed; the answer it rested on is still the account's
recorded answer; that answer's lookup started less than one interval ago; and the tab has not been handed a
principal since (a reconnect hands it one: the confirmation is dropped there, and a check that was under way
for the old principal confirms nothing). A tab with nothing to confirm is never fresh. A tab that has
latched is not fresh either: a failed check confirms nothing (5.11).

**Order.** Activities that waited on one check are handed on in the order they arrived, and one that arrives
while others wait goes behind them. Without this, text typed during the wait could be applied out of order.

**No activity is exempt.** The gate does not know, and does not try to learn, whether an activity is a click
or one of the browser's replies (aud-a29c, pipeline step 5, lists them). All are checked alike. Two things
follow, and both are stated limits rather than mechanisms:

- A tab that nobody touches but that the server is repainting - the status bar on every page
  (`GlobalProgress`, which repaints whenever any job of any operator moves), the job lists on Comms-10k,
  Conference Rooms and Admin Bulk Jobs - acknowledges each repaint, and an acknowledgement on a tab that is no
  longer fresh is checked. So such a tab costs at most one lookup per account per interval while updates
  arrive, and is ended when the directory says no. When the directory cannot be asked, the first such
  acknowledgement latches it (5.11). A tab that is sent nothing sends nothing.
- When a check is Unverified, a reply is dropped like a click. What that means for each kind:

| What the browser sent | Held while a check runs | Not run because the check was Unverified |
| --- | --- | --- |
| A click, typing, a form | Runs after it, in order | The operator repeats it |
| A navigation inside the tab | Runs after it | The page request for it is refused first by its own check. Where that request passes and the update that would make the new page live is not run, the page stays as the server first drew it and nothing on it works; only a new tab's first update, when it is not run, faults the tab (section 9; corrected 2026-12-04) |
| An acknowledgement of a repaint | The page's after-render work waits | That repaint's after-render work does not run; the framework keeps at most 10 unacknowledged repaints and then stops repainting the tab until one is acknowledged (section 9) |
| The result of a call the server made to the browser (a confirm prompt, a download) | The waiting code waits | The waiting call ends with the framework's time-out, one minute, as an error in that page's code |
| A piece of an upload | The upload waits | The upload fails; what its time-out then does to the tab is in 5.11 (2026-12-04) |

Every one of these is the closed direction: something stops; nothing runs unchecked. Since 2026-12-04 the
right-hand column is also what happens to everything a latched tab's browser sends, for as long as that
tab lives (5.11).

### 5.7 What the operator is shown

| Situation | Words |
| --- | --- |
| Session ended | `SessionEndedNotice`, `SessionEndedMessages`: unchanged |
| A page request, Unverified | The existing 403 page |
| A tab being opened, Unverified | The app's error banner with Reload, as today |
| An open tab, Unverified at the gate (amended 2026-12-04) | The tab latches (5.11). A notice that blocks the page, sent to the browser by a script call and not as a repaint, and never taken down: "Access could not be verified with Active Directory just now. Reload the page to continue. Work already started on this page may still be running, and reloading can stop it - check what it changed before repeating it." With a Reload link that needs nothing from the server |
| The shared ask could not be made, and no write of that action has been issued | "Authorization could not be re-checked. Nothing was written." (unchanged) |
| The shared ask could not be made after a write of that action was issued | "Access could not be verified for the next change. Check the results before retrying." (new; `WriteRefusal.CouldNotBeMade` is true of both) |
| A page's own ask (a page not on the shared ask) could not be made | The page's ordinary refusal - for the permission pages "Authorization denied. Nothing was written.", said of that row or side only (`SelfGrantRefusalRecord.cs` 62) - and the tab latches, with its notice, if the directory still cannot be asked when the browser next sends anything, its acknowledgement of the repaint that shows the refusal included |

The notice is one note, three sentences, under 350 characters; the mechanism is in README. "Nothing was
changed" is said nowhere by this plan about a tab as a whole. Nor, since 2026-12-04, is "was not carried
out": a download may have arrived (5.12).

### 5.8 Audit and log

- Refused: one warning and one audit line per tab, as today (action `SessionRevalidation`, category
  `Authentication`), trigger `Activity` in place of `Interval`; `CircuitOpened` and `PageRequest` as today.
- Unverified is recorded under its own reason, `Unverified` (today's `LookupFailed` under a truer name), never
  under a reason that means the directory said no. A page request: one line per refused request, as today. A
  tab being opened: one line, as today. An open tab: one line when the tab latches, carrying the lookup's
  account of the controllers, and none after it - one for the tab, not one per click and, since 2026-12-04,
  not one per outage either. Its action, category, reason (`Unverified`) and trigger (`Activity`) are the
  ones slice 3 built: the latch adds no audit name, field or value, and records nothing under a reason
  that means the directory said no.
- The handler writes no audit line of its own: the page or the shared ask that asked records its refusal as it
  does today. Each failed lookup logs its own warning, as today; a latched tab starts no lookup, so it
  logs none.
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

Added 2026-12-04 (5.11):

10. A tab that has latched hands on nothing its browser sends, starts no check and no lookup for it and
    writes nothing for it, until its circuit ends. Nothing un-latches a tab: not a later answer, not the
    timer, not a reconnect.
11. The latch is set before the first activity of the failed check is dropped. The gate reads it first
    for every activity, before it starts a check, and before each release. So no activity sent after one
    that a failed check dropped ever runs on that tab.
12. Latching ends no session, replaces no principal, cancels no work and disposes nothing.
13. The notice never depends on a repaint reaching the browser.

### 5.10 Settings

None added, none removed, none renamed. `Authentication:RevalidationInterval` (default `00:05:00`, bounds
`00:00:30` to `01:00:00`, validated at startup as today) now means how old an answer may be.
`Authentication:RevalidationEnabled` is the off switch, unchanged. The 60-second bound stays a constant.
The amendment of 2026-12-04 adds none either, and the off switch turns the latch off with the check that
sets it.

### 5.11 After a check that could not be made, the tab takes nothing more until it is reloaded (2026-12-04)

The owner's decision (`.agents/decisions.md` 2026-12-04, his answer "1"), in the words put to him: after a
failed check the tab accepts nothing more until it is reloaded, and the notice says "Reload the page to
continue"; no session is ended and nothing is audited as a removal; the cost is a reload of every tab that
tried something, or was being sent updates, during the failure.

It answers four problems that the review of slice 3
(`.agents/review/session-check-slice3-codex-2026-12-02.md`) found in "drop and carry on". All four follow
from one fact - the gate cannot tell a click from the browser's other messages, so a failed check drops
them all (section 4a has the code): (a) a box ticked or a value typed during the failure shows on screen
and never reached the server, so a later change goes out with the old value; (b) after ten dropped
acknowledgements the tab stops repainting for good while its buttons still act; (c) a download that
arrived is called "not carried out", and can miss its audit line; (d) every click during an outage starts
a lookup and writes a warning.

**The latch.**

- *Where it lives.* One flag per tab, in the per-circuit object that already holds "the notice is up"
  (`CircuitAccessNotice`). It goes one way: the member that takes the notice down is deleted, so no code
  can clear it. It ends with the circuit and is stored nowhere else.
- *What sets it.* The gate's check for an opened tab coming out "could not be made" - every cause alike:
  the lookup failed or was not answered, the wait's one deadline ran out, the access settings could not be
  read, a static group the directory cannot attest, a principal that cannot be read, is not authenticated
  or is not one identity's, an unexpected exception (provider 343-377). As today it is applied only while
  the principal the check was made for is still the tab's (provider 380-381); a check made for a principal
  since replaced latches nothing, and the new principal is checked. The gate's own catch (gate 286-291)
  latches too: it drops a batch, so it must mark the tab, and it writes the same one warning and one audit
  line.
- *What does not.* A confirmation; a refusal (the session is ended, as today); a tab that closed; the open
  check (a tab that cannot be confirmed when it opens is never initialized, 5.4); a page request; a policy
  decision. So neither a write's shared ask that could not be made nor a page's own ask latches the tab.
  Nothing the browser sent was dropped there: the click ran, the page refused the write in its own words,
  and screen and server agree, so none of (a) to (c) arises; and the handler knows no tab (5.5). What was
  put to the owner is the gate's check, and correctness needs no more: the tab that made such an ask is
  itself checked at the next thing its browser sends - its acknowledgement of the repaint that shows the
  refusal included - and latches then if the directory still cannot be asked.
- *What clears it.* Nothing. A reload is a new document and a new circuit, which is held on its own open
  check (5.4) after its own page request check.

**Once latched, nothing the browser sends runs, and nothing is asked for it.** The latch is the gate's
second test, after "the tab is ended". A latched tab's message is dropped at once: it reaches no page
code, starts no check (the gate's count of checks started does not move), starts no lookup, takes no
place in a queue, and writes no log line and no audit line - while the directory is down, and after it
answers again. The one warning and the one audit line were written when the tab latched.

**There is no window in which one message is dropped and a later one runs.** Three rules, each a test in
slice 3b:

1. The latch is set before the check's outcome is handed back to the gate, so before the first waiting
   message is dropped.
2. The gate reads the latch first, for every message (after "the tab is ended").
3. A message that got past that read just before the latch was set does not run either. It has to wait,
   and the loop that decides what waits (gate 216-263) reads the latch before it starts a check and
   again before each release (246-257): once latched it starts no check and releases nothing, and drops
   what is queued until the queue is empty. The release of a message that was held on the open check
   (356-362) reads the latch too.

Why that is enough. A message that arrives after a dropped one either finds the dropped one still queued,
and then it queues behind it, in arrival order, and is dropped with it or by rule 3; or it finds it
already dropped, and then the latch was set first (rule 1) and rule 2 drops it. It cannot go round the
queue: the fast path (159-160) and the pass taken under the gate's lock (183-187) both need a fresh tab
with nothing waiting, a failed check never makes a tab fresh, and nothing but a confirmed check does
(5.6). The messages that were waiting on the failed check, and those that arrived while it was in flight,
are the queue itself: all are dropped. A message handed on before the latch was set had arrived before
every message the failed check drops.

**The timer, until slice 4.** It still runs on a latched tab as on any open tab, and it still ends
sessions exactly as today: on a removal or a disabled account, and by its own rule that two failed reads
in a row end the session (provider 213-215, 230), which slice 4 deletes. So between slice 3b and slice 4
an outage that outlasts two of the timer's reads still ends sessions, latched tabs included, each with
its audit line, and "no session is ended" is whole only after slice 4. On a latched tab whose session
the timer ends, the browser goes on showing the reload notice, and the reload is decided by its own page
request. The timer's confirmation changes nothing on a latched tab: the line
that took the notice down on the timer's own confirmation (provider 222-225) is deleted. That line
repaired "a timer confirmation leaves the notice up", and it was right while the notice meant "try
again": a confirmation made that notice untrue. The notice now means "this tab dropped something and must
be reloaded", which no later confirmation undoes - the dropped tick is still lost, the screen may have
stopped repainting - so the notice must stay, and the test that pinned the repair is turned round (slice
3b).

**A reconnect of the same circuit** keeps the latch. The framework reconnects to the same circuit object
(section 9), so the per-circuit flag is still there, and the hand-over of a principal that a reconnect
makes (provider 147-161) touches freshness, not the latch. The framework then sends again every repaint
the browser has not acknowledged, and the browser acknowledges them again: dropped, like everything else.
The notice is sent again (below).

**Pause, resume and persisted circuit state** (.NET 10; the sources are in section 9). A paused or evicted
circuit is gone, and resuming "establishes a new circuit". Only what an app marks is carried into it:
properties marked `[PersistentState]` and services registered with `RegisterPersistentService`. The app
marks nothing, registers nothing and never pauses a circuit (none of `PersistentState`,
`RegisterPersistentService` and `pauseCircuit` occurs in its source at `46504a2d`), so in .NET 10 this
happens only when the framework evicts a circuit that stayed disconnected. The gate, the provider and the
latch are per-circuit objects and are not carried over: the resumed tab is a new circuit, held on its own
open check like a reloaded one, with page components that start from nothing. So on the server a resume
ends the latch exactly as a reload does. In the browser it does not, where the notice had arrived: no
document is loaded, so the browser's own flag is still set, the notice is still up, and the page stays
blocked until the operator reloads. Where the notice never arrived - the tab latched while its connection
was down, and the framework dropped the circuit before the browser came back - there is no flag: the tab
is resumed as a new circuit with nothing blocking it. That what it then shows is what the new circuit
holds rests on the framework drawing each interactive part again on a resume, which was read in its
source and not seen in a browser (section 9, assumptions). That case is a stated limit (section 15).
Slice 3b adds a test that the latch object is neither marked nor registered for persistence.

**A browser restoring form fields on reload.** A reload is a new document, and the page's interactive
parts are drawn again by the new circuit: "On the first render for each root component, clear any
existing content (e.g., prerendered)" (the framework's browser script, section 9). So whatever a browser
puts back into the fields of the page as the server first drew it is thrown away when the page becomes
live, and what the operator can act on shows what the new circuit holds. The notice's own Reload is a
link the browser follows as a new load, not a history reload. Not verified: that no browser puts a value
back after the page is live. Section 14, item 9 shows it in each browser the administrators use; if one
does, slice 3b is not done.

**The notice reaches the screen, and is true.**

- *Why it cannot travel as a repaint.* The hook is given nothing that tells one message from another
  (section 9: `CircuitInboundActivityContext`'s only public member is `Circuit`), and what an
  acknowledgement does when it is handed on is complete that repaint, which is what lets the page's
  after-render code run. So the gate can neither pick acknowledgements out nor let them through without
  running page code. The framework produces no further repaint once ten are unacknowledged
  (`MaxBufferedUnacknowledgedRenderBatches`, default 10, not set by the app; its own words are in section
  9). While a failing check is in flight - up to 60 seconds - the acknowledgements wait at the gate; a tab
  whose job repaints more than ten times in that wait has already stopped repainting when the check
  fails, and the failed check then drops those acknowledgements. A notice sent as a repaint, as built
  (`SessionEndedNotice.razor` 46-48), is then never produced.
- *How it travels.* As a call from the server to a small function in the page's own script, made through
  the circuit's script runtime when the tab latches. Such a call is sent on the connection directly and
  run by the browser when it arrives; only repaints go through the buffer and the browser's repaint queue
  (section 9). It is made by per-circuit code, not by a component, and needs nothing to be drawn or
  redrawn. The browser's answer to it comes back as a message and is dropped by the latch like any other:
  the wait for that answer is given its own short limit, and its ending is neither an error nor a log
  warning.
- *When the browser was not connected at that moment* the call is lost, so it is made again whenever the
  same circuit's connection comes up (the gate's `OnConnectionUpAsync`; the framework calls it on a
  reconnect, section 9). That hook never throws - "the exception is fatal to the circuit" - and does not
  wait for the browser's answer, because the framework waits for the hook before the reconnect completes.
  A browser that comes back after the framework has dropped the circuit is not sent the notice: the
  framework resumes it as a new circuit, or shows its own display's refusal if it cannot (section 9). That
  tab is the limit stated in section 15.
- *What the function does, all of it in the browser.* It sets a flag in page memory, shows the notice,
  and blocks the page's own content. The notice is an element that is part of every page as the server
  first draws it, outside every interactive part (as the error banner is,
  `Components/Layout/MainLayout.razor` 65-69), and hidden until then. The page's own content - what the
  layout draws, not the document's body - is made to take no click, no key and no focus (the HTML `inert`
  attribute) and is dimmed; it can still be scrolled and read, because the operator may need what a run
  left on it. The function never makes the framework's reconnect display inert: the framework adds that
  display to the document's body when the connection is lost, and its Retry has to go on working
  (section 9). The notice sits above the page's content and below that display. The function keeps all of
  this in place when the framework rewrites the page, the way the theme script already does
  (`Components/App.razor` 73-81: again on `blazor:enhancedload`, and from a `MutationObserver`). Only a
  document load clears the flag.
- *The Reload control* is an ordinary link to the page's own address that the browser follows as a full
  load (`data-enhance-nav="false"`, as the ended-session card's is, `SessionEndedNotice.razor` 29). It has
  no Blazor handler and needs nothing from the server.
- *The browser's own "leave this page?" question is a limit, not a guard.* Two components ask the browser
  to put it - for unsaved settings (`Components/Shared/UnsavedChangesGuard.razor` 11) and for foreground
  work still running (`Components/Shared/InFlightWorkGuard.razor` 28) - and the framework turns it on and
  off only in the after-render step of a repaint (section 9), which runs only when the browser's
  acknowledgement of that repaint is handed on. So on a latched tab the browser asks before the reload
  only if the page had turned the question on before the tab latched. A run whose first repaint was among
  those the latch dropped is not protected: the reload goes ahead unasked, and the run is asked to
  cancel. A value typed during the failure never reached the server, so no "unsaved" question is raised
  for it. And a question turned on before the latch stays on until the reload, also after the run it was
  put for has ended.
- *The words* - one note, three sentences, under 350 characters: "Access could not be verified with
  Active Directory just now. Reload the page to continue. Work already started on this page may still be
  running, and reloading can stop it - check what it changed before repeating it." It says nothing about
  what was or was not carried out (5.12).
- `SessionEndedNotice.razor` no longer draws this notice (33-36 and the subscription at 46-50 go). Where
  the timer ends a latched tab and that repaint does get through, the ended-session card is on top.

**Work already running on the server for that tab is not stopped by the latch.** The latch decides only
what the gate does with what the browser sends. It does not end the session, replace the principal,
cancel the tab's token, dispose the circuit or any component, or cancel any activity. So:

- A run under way goes on. Each of its writes is whole or not sent: one that asks while the directory
  cannot be asked is refused as section 8 says, with earlier rows standing, and once the directory
  answers its asks pass again. Writes that do not ask go out. Nothing is cut off in the middle of a write
  by this change.
- Page code that the server itself wakes - a job's movement, on the pages that list jobs (5.6, section 8)
  - still runs on a latched tab and still asks what it asked before.
- What the work loses is the browser. An answer it waits for never comes: to a prompt, to a download, the
  after-render step of a repaint. A call waiting for such an answer ends after the framework's minute as
  a cancellation in that page's code (section 9). What a page does with it is the page's: the navigation
  guard keeps the work running (`InFlightWorkGuard.razor` 178-184); a handler with no catch ends as a
  cancellation, which the framework ignores (section 9) - whatever followed the await in that handler is
  skipped, no repaint is made for it, the circuit stays up, and other work on the tab is not touched.
- An upload still streaming is the one loss that is not a cancellation. Its remaining pieces are dropped
  like everything else, and a minute after the last piece arrived the framework ends the read with a
  time-out that it treats as an unhandled error: it ends the circuit (section 9), which asks every
  activity still running on that tab to cancel (`Services/Progress/ActivityProgress.cs` 276-287). The
  same has followed a piece dropped by a failed check since slice 3. It cuts no write of the upload's own
  run: the two runs that write after an upload read the file whole before the first row
  (`Services/CalendarPermissionService.cs` 664, `Services/MailboxPermissionService.cs` 1986), and the
  other six upload reads feed a preview, an analysis or an eligibility check (the sweep of 5.12). Other
  foreground work running on that tab at that moment is asked to cancel: a stated limit (section 15).
  That an upload from a page is read through this stream is an assumption (section 9).
- Its progress may not reach the screen: repaints are no longer acknowledged, and after ten the framework
  sends no more. The page behind the notice can be out of date.
- A reload ends the old circuit, and that asks foreground work still running there to cancel, as leaving a
  page with running work does today. The browser asks first only where its question had been turned on
  before the tab latched (above). A queued job is not touched (section 8).
- The operator is told by the notice's third sentence. README says where to look: the module's own audit
  lines, and the target itself.

### 5.12 The record of a download (2026-12-04; slice 3c, not approved)

The browser's answer to a download is one of the messages a failed check drops, and one a latched tab
never takes. The file may have arrived: the script starts the download before it answers
(`Components/App.razor` 102-120). So the notice may not say that what was asked "was not carried out" -
5.11's words do not. Whether the record should go on depending on that answer is the question put to the
owner.

Every place the app hands a file to a browser, read at `46504a2d` (pages are under `Components/Pages/`):

| Kind | Where: the hand-over's line, then the audit's | When the browser's answer does not come |
| --- | --- | --- |
| The audit line is written only after the answer, and nothing stands in for it: nine exports | `BitLockerRecovery.razor` 529, 533-540; `BlockedSenders.razor` 279, 281-289; `Comms10k.razor` 484, 485 and 579-583, 584-585; `DhcpAuthorization.razor` 229, 231-239; `Migration.razor` 3366-3368, 3370-3381 and 4962, 4964-4972 and 5040-5041, 5043-5051; `NamedLocations.razor` 703, 705-713 | The await ends after the framework's minute as a cancellation, and the line after it is never reached: no audit line for a file that may have arrived. Comms-10k catches it and shows the exception's text (490, 589-593). The other seven have no catch: the handler ends as a cancellation, which the framework ignores (section 9), so the circuit stays up and the page says nothing |
| The same, with a failure line written in its place: three exports | `DefenderEndpointDevices.razor` 1082-1083, 1089-1091, catch 1107-1120; `MessageTrace.razor` 1343, 1347, catch 1362-1365; `MessageTraceReports.razor` 262-263, 285-290, catch 292-301 | The export is recorded as failed, and the page says so, for a file that may have arrived |
| Operator data with no audit line for the export at all: four | `AdminEventLog.razor` 1530; `CalendarPermissions.razor` 1075; `MailboxPermissions.razor` 1171; `MessageTrace.razor` 1144 | No record to make true. The handler ends as a cancellation, which the framework ignores |
| Static sample files: six | `CalendarPermissions.razor` 1091; `Comms10k.razor` 1142; `ConferenceRooms.razor` 2122, 2134; `MailboxPermissions.razor` 1182; `Migration.razor` 5099 | Nothing is recorded. The handler ends as a cancellation, which the framework ignores |

The activity's own "This did not finish." is shown to nobody (`Services/Progress/ActivityProgress.cs`
295-313: the result is dropped), so the status frame tells no operator that a download failed.

How this was read: the twelve exports of the first two rows, the four of the third and the two sample
sites in `CalendarPermissions.razor` and `MailboxPermissions.razor` line by line for this amendment; the
other four sample sites, the theme and time-zone calls below and the upload reads named in 5.11, from a
sweep of every `JS.Invoke` call and every `OpenReadStream` in the app made for it and not read again.

Other calls the server makes to the browser, and what a lost answer costs them; none carries an audit
line. The two confirm prompts: `Components/Shared/InFlightWorkGuard.razor` 176 is caught and fails closed
(no navigation, the work keeps running); `Components/Shared/UnsavedChangesGuard.razor` 34 is not caught,
and nothing is written either way. The theme: `Components/Layout/ThemePicker.razor` 39 and 54 (a usage
row after 54 is skipped, by that component's own choice) and `Components/Layout/UsageTracker.razor` 37.
The browser's time zone: `Services/BrowserTimeZone.cs` 30 and `RecipientLookup.razor` 242, both caught;
a Migration schedule whose zone cannot be read again is not run (`Migration.razor` 3695-3702). No page
takes a call from the browser's script.

**The rule.** An export's audit line is written when the file is sent - once the call to the browser has
been issued without an immediate fault - and not after the browser answers. It keeps its action, its
fields and `success: true`. What the line then records is that the app sent that file on the tab's
connection. It does not record that the browser received it: a call issued while the tab's connection is
down raises no fault and is lost (section 9), so the line can stand for a file that never arrived. That
is the trade, and it is the owner's to make. Written at the send, the line can record an export that
never arrived. Written after the browser's answer, as today, it can miss one that did - and the browser's
answer never meant "saved", only that the script ran.

- The answer comes: nothing else changes.
- No answer comes (the framework's time-out; the tab latched, or its connection or circuit went away,
  after the call was issued): the line stands. The handler does not end as a cancellation: the page says,
  in one sentence that is the same on every page, that the file was sent to the browser and its arrival
  was not confirmed. It does not say failed and writes no failure line. On a latched tab that sentence
  may not reach the screen.
- The call could not be issued (the circuit is gone for good, or the call faults before it is sent):
  nothing is recorded as sent, and the page does what it does today with that fault; the three pages
  that write a failure line write it.
- The browser answers that its script failed: the line that says the file was sent has been written, and
  the page does what it does today with that error. On the three pages that write a failure line today
  (`DefenderEndpointDevices.razor` 1118-1120, `MessageTrace.razor` 1365, `MessageTraceReports.razor`
  297-298) that leaves two lines for one export - sent, with `success: true`, then failed. On the other
  six pages it leaves the one line.

No audit action, field or value is added, renamed or re-typed (`.agents/decisions.md` 2026-09-10); what
changes is when an existing line is written, and so what it stands for: "sent", where today it stands
for "the browser answered". When no answer comes, a line that exists today is written where today there
is none (nine exports) or in place of a failure line (three). One hand-over helper in shared code holds
the order, so no page can drift from it. How the file travels is not changed
(`docs/DownloadMemoryRetention-Plan.md` is a draft and is not touched).

**Why this is the owner's.** It changes what an existing audit line stands for, edits nine pages, and
changes what they show an operator whose browser did not confirm a download. His answer of 2026-12-04
covers the tab and its notice; any other change of a page's behaviour goes back to him
(`.agents/decisions.md`, that entry). The question, with the trade, is in the exec summary.

**Without slice 3c** the notice is true, and this limit stays: a download whose answer meets a failed
check, or arrives at a latched tab, can lack its audit line or be recorded as failed. It is reachable
when an export takes long enough for the tab's answer to age out before the file is handed over, or when
the tab latches between the click and the browser's answer.

**The more exact record, not recommended:** a third outcome on the export's audit line - sent, arrival
not confirmed. It would tell a confirmed download from an unconfirmed one in the log, at the price of a
new value in a published interface on twelve actions. The rule above is true without it.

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
| No answer (no other controller, both silent, a controller that hangs for the 60 s, or the lookup returns too old to use) | 403 "could not be confirmed", audited | Not opened; error banner; audited | Fails as "could not be read": the shared ask says the check could not be made; a page's own ask refuses | Dropped with everything waiting on that check; the tab latches (5.11, amended 2026-12-04): the reload notice, one audit line for the tab; NOT ended |
| The check itself cannot be made (no account SID, unreadable settings store, a static group the directory cannot attest, an unexpected exception) | As the row above | As the row above | As the row above | As the row above |
| The tab has latched (5.11, added 2026-12-04) | A reload is a new request, checked as any other | A reload opens a new tab, checked as any other | Decided as on any tab; the handler knows none | Dropped: nothing checked, asked, logged or audited, whether or not the directory answers by then |
| The audit write fails | Logged; the refusal stands | Same | - | Logged; the refusal or revocation stands |
| Off switch set | Nothing read, nothing refused | Nothing held | Decided as today | Nothing read, held or refused; no check is made, so no tab latches |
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
During an outage the first acknowledgement after its answer has aged out latches the tab (5.11): it is
checked once, shows the reload notice, and nothing it sends afterwards is checked. Each ask its page makes
on a job's movement still tries the directory, one lookup at a time per account. (Amended 2026-12-04: as
approved, each acknowledgement tried the directory again and the tab stopped being repainted after the
framework's 10.)

**A tab that has latched** (2026-12-04) takes nothing more from its browser until it is reloaded (5.11).
Promised: nothing sent after a dropped message runs on that tab; no session is ended by it and no removal
is recorded; a reload works as soon as the directory answers. Not promised: that work already running
there finishes, or is seen to finish (5.11); that the browser asks before the reload ends it (5.11);
that the notice shows on a tab whose connection is down - it shows when the tab reconnects to the same
circuit, and a tab whose circuit the framework dropped meanwhile never shows it (section 15); that no
session is ended while the timer still runs (5.11); that a download's record is right when the browser's
answer was lost (5.12).

**What the comparison does not cover.** Self-Service Groups can allow a change through a group on the target
group's own access-control list, read from the sign-in at the moment of the call
(`SelfServiceGroupService.cs` 436-446, `GroupMembershipAce.cs` 126-176); those groups are not in the grant
inventory and are not compared. An account that holds none of the groups the app grants through is never
looked up, so nothing notices that it was disabled; it can reach only the home page.

**Access given back.** An ended tab stays ended; it needs a reload. The reload's page request reads again when
its recorded answer refuses, so it works as soon as the controller asked shows the access and the Windows
sign-in carries the group. A latched tab needs a reload too (5.11), and a failed lookup is tried again by
each page request, so that reload works at the first request the directory answers.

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

Added 2026-12-04, for 5.11 and 5.12. Documentation: learn.microsoft.com, the .NET 10 view. Framework
source: github.com/dotnet/aspnetcore, branch `release/10.0`, read through a fetch tool that returns the
file's text as quotations; the builder of slice 3b reads each quoted line again before relying on it.

- An acknowledgement is an inbound activity, and handing it on is what completes the repaint:
  `_ = HandleInboundActivityAsync(() => Renderer.OnRenderCompletedAsync(renderId, errorMessageOrNull));`
  (`src/Components/Server/src/Circuits/CircuitHost.cs`, `OnRenderCompletedAsync`). The same file sends
  through the hook: events and script-to-.NET calls, the answer to a call the server made
  (`EndInvokeJSFromDotNet`), byte arrays and upload chunks, location changes, root-component updates.
- When the buffer is full nothing more is rendered: `if (_unacknowledgedRenderBatches.Count >=
  _options.MaxBufferedUnacknowledgedRenderBatches)` ... `return;`, under the comment "the server would
  still process the events, but would not produce new renders until it gets an ack that frees up space
  for a new render" (`src/Components/Server/src/Circuits/RemoteRenderer.cs`, `ProcessPendingRender`).
- One later acknowledgement stands for the earlier ones: "we might receive an ack for a higher batch. We
  confirm all previous batches at that point" (same file, `OnRenderCompletedAsync`). That settles the
  third assumption of 2026-12-01 below, and shows why it does not help: with ten outstanding the server
  sends no later repaint, so no later acknowledgement exists. On a reconnect the server sends the
  outstanding ones again: "once it reconnects the server will re-send any unacknowledged batches ... The
  client handles those by re-acknowledging."
- A call from the server to the browser's script is not a repaint: `_clientProxy.SendAsync(
  "JS.BeginInvokeJS", ...)` (`src/Components/Server/src/Circuits/RemoteJSRuntime.cs`, `BeginInvokeJS`). In
  the browser `connection.on('JS.BeginInvokeJS', this._dispatcher.beginInvokeJSFromDotNet.bind(
  this._dispatcher))` runs it on arrival, while `JS.RenderBatch` goes through
  `this._renderQueue.processBatch` (`src/Components/Web.JS/src/Platform/Circuits/CircuitManager.ts`).
- A call whose answer does not come ends as a cancellation after the default time-out
  (`tcs.TrySetCanceled(cancellationToken)`), and a late answer is ignored
  (`src/JSInterop/Microsoft.JSInterop/src/JSRuntime.cs`); the server takes that time-out from
  `JSInteropDefaultCallTimeout` (`RemoteJSRuntime`'s constructor).
- A reconnect is the same circuit: `ConnectCircuit` finds the existing host, then
  `circuitHost.SetCircuitUser(Context.User); circuitHost.SendPendingBatches();`
  (`src/Components/Server/src/ComponentHub.cs`), and `CircuitRegistry.ConnectAsync` runs
  `await circuitHost.OnConnectionUpAsync(cancellationToken);` on the circuit's dispatcher
  (`src/Components/Server/src/Circuits/CircuitRegistry.cs`).
- A resume is a new circuit: "Resuming a circuit means to essentially create a new circuit"
  (`ComponentHub.cs`, above `ResumeCircuit`, which calls `CreateCircuitHostAsync` and `InitializeAsync`).
  A disconnected circuit that is evicted is persisted and then disposed (`CircuitRegistry.cs`,
  `OnEntryEvicted`, `PauseAndDisposeCircuitHost`).
- "Pausing a circuit stores details about the circuit in client-side browser storage and evicts the
  circuit, which frees server resources. Resuming the circuit establishes a new circuit and initializes
  it using the persisted state." "State persistence isn't automatic." "If the user refreshes the page
  (app), the persisted state is lost." What is persisted: properties annotated `[PersistentState]`, and
  scoped services registered with `RegisterPersistentService`.
  (learn.microsoft.com/aspnet/core/blazor/state-management/server, "Circuit state persistence" and
  "Pause and resume circuits")
- A page update that is not run is silent after a tab's first one. Only on the first update does the
  framework wait for the components it added (`CircuitHost.cs`, `PerformRootComponentOperations`:
  `var pendingTasks = shouldWaitForQuiescence ? new Task[operations.Length] : null;`), so only a new
  tab's first update, when it is dropped, faults the tab.
- "On the first render for each root component, clear any existing content (e.g., prerendered)"
  (`src/Components/Web.JS/src/Rendering/BrowserRenderer.ts`, `updateComponent`).
- A handler that ends as a cancellation is ignored. "Ignore errors due to task cancellations.":
  `if (!taskToHandle.IsCanceled) { HandleExceptionViaErrorBoundary(ex, owningComponentState); }`
  (`src/Components/Components/src/RenderTree/Renderer.cs`, `GetErrorHandledTask`, which
  `DispatchEventAsync` wraps an event handler's task in). "Ignore exceptions from task cancellations, but
  don't bother issuing a state change.": `if (task.IsCanceled) { return; }`
  (`src/Components/Components/src/ComponentBase.cs`, `CallStateHasChangedOnAsyncCompletion`). An async
  method that lets a cancellation escape returns a cancelled task: `exception is
  OperationCanceledException oce ? task.TrySetCanceled(oce.CancellationToken, oce) :
  task.TrySetException(exception)` (github.com/dotnet/runtime, `release/10.0`,
  `AsyncTaskMethodBuilderT.cs`, `SetException`). An exception that is not a cancellation and meets no
  error boundary is fatal: "It's unhandled, so treat as fatal" (`Renderer.cs`,
  `HandleExceptionViaErrorBoundary`).
- An upload read that gets no piece within the call time-out does not end as a cancellation: `var
  timeoutException = new TimeoutException("Did not receive any data in the allotted time.");` ...
  `_runtime.RaiseUnhandledException(timeoutException);`
  (`src/Components/Server/src/Circuits/RemoteJSDataStream.cs`, `ThrowOnTimeout`). The circuit host is
  subscribed to that event (`JSRuntime.UnhandledException += ReportAndInvoke_UnhandledException;`, under
  "We want to notify the client if it's still connected, and then tear-down the circuit", `CircuitHost.cs`),
  and the registry then disposes the circuit (`CircuitRegistry.cs`, `CircuitHost_UnhandledException`:
  "This will dispose the circuit and remove it from the registry").
- The browser's "leave this page?" question is turned on and off in the after-render step only: `await
  JSRuntime.InvokeVoidAsync(NavigationLockInterop.EnableNavigationPrompt, _id);` and its
  `DisableNavigationPrompt` twin are in `IHandleAfterRender.OnAfterRenderAsync`; the component's disposal
  turns it off too (`src/Components/Web/src/Routing/NavigationLock.cs`).
- A call issued while the connection is down raises no fault: `SendCoreAsync` throws only `if (Client ==
  null)`, and `SetDisconnected` clears `Connected`, not `Client`
  (`src/Components/Server/src/Circuits/CircuitClientProxy.cs`); `RemoteJSRuntime.BeginInvokeJS` throws only
  when `_clientProxy is null`, which is the circuit that is gone for good, and does not wait for the send.
- The framework's reconnect display is an element the framework itself adds to the document's body when
  the connection is lost - `this.document.body.appendChild(this.host);` - and it holds the Retry and
  Resume buttons (`src/Components/Web.JS/src/Platform/Circuits/DefaultReconnectDisplay.ts`). It is used
  when the page has no element of its own under the display's id
  (`src/Components/Web.JS/src/Platform/Circuits/DefaultReconnectionHandler.ts`, `onConnectionDown`); the
  app has none. When the server no longer has the circuit, the browser tries to resume, and shows that
  display's refusal if it cannot: "Try to resume the circuit if the reconnect failed" ...
  `this.reconnectDisplay.rejected();` (same file, `attemptPeriodicReconnection`).
- On a resume each interactive part is marked to have its content cleared at its next render, and is
  added again: `setClearContentOnRootComponentRerender(value.descriptor.start as unknown as
  LogicalElement);` (`src/Components/Web.JS/src/Services/WebRootComponentManager.ts`,
  `onComponentReload`).

Not in Microsoft's documentation, and therefore assumptions:

- That a tab nobody touches and the server does not repaint sends nothing through the gate. Section 14, item
  1 shows it on dev before the timer is removed; if it does not hold, slice 4 is not built.
- That a repaint which changes nothing on screen is still sent and acknowledged. It decides only how often an
  untouched tab is checked while jobs run, never whether something runs unchecked.
- That a later acknowledgement makes up for one that was not run. (Settled 2026-12-04 by the framework's
  source, above: it does, but a tab with ten outstanding is sent no later repaint to acknowledge. A latched
  tab is reloaded in any case.)

Added 2026-12-04:

- That the framework build the app runs matches `release/10.0` in the lines quoted above. The existing
  tripwire `TheTracedCircuitPipelineIsTheOneRunning` holds the major version.
- That a call to the browser's script may be issued from per-circuit code that is not on the circuit's
  dispatcher. Nothing in `RemoteJSRuntime.BeginInvokeJS` or `JSRuntime.InvokeAsync` asks for the
  dispatcher, and the documentation does not say. If the builder finds otherwise the call goes through
  the dispatcher; what 5.11 promises does not change.
- That a resumed circuit shows only what its new state holds. The browser's resume path marks each
  interactive part to be cleared and adds it again (above); what a browser then shows was not seen. The
  browser's own flag keeps this closed only where the notice had reached the browser (5.11); where it had
  not, this assumption is all there is (section 15). Section 14, item 14 shows it.
- That a file a page uploads is read on the server through the stream whose time-out is quoted above
  (5.11). The framework's upload component was not read.
- That no browser puts a value back into a field after the page has become live (5.11; section 14, item
  9).
- When a reloaded tab's old circuit ends: at once, if the browser tells the server it is leaving, or when
  the framework gives up on the disconnected circuit. It decides only how soon foreground work still
  running there is asked to cancel after a reload.

## 10. Slices

Each is built, reviewed and merged on its own, in this order. Each bumps the base app version at merge (shared
code; no module version changes). Every slice: `dotnet build ExchangeAdminWeb.slnx -c Release`,
`dotnet test ExchangeAdminWeb.slnx`, the format check, `git diff --check HEAD`. Fakes only: no test contacts a
directory. For every new test the builder shows the mutation that fails it, then restores. Slices 1 to 3 only
add; the timer runs until slice 4. Amended 2026-12-04: slices 3b and 3c come between slice 3 and slice 4 and
leave the timer running; slice 3c, if it is approved, also bumps each module whose page it edits.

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

Amended 2026-12-04: slice 3 is merged as written above (`4555a33f`, its review's repairs `82ed5c05`). Slice
3b replaces three of its behaviours: "the next activity starts a new check", "a later Confirmed clears the
notice", and one audit line per tab per outage, which becomes one per tab.

### Slice 3b - after a check that could not be made, the tab takes nothing more until it is reloaded

Authorised by the owner's answer of 2026-12-04. Shared code only; no page of any module is edited.

Build (5.11): the latch in the tab's notice object, one-way, with the member that clears it deleted; the
gate's test for it, second in its order; the loop that decides what waits reading it before a check and
before each release, and the open hold's release reading it; the gate's own catch latching; the timer's
confirmation no longer taking the notice down; the notice's new words; the script call when the tab
latches, and again when its connection comes up, under a function name held in one constant; the page's
script function of that name, the notice element and its Reload link; the notice's branch and its
subscription removed from `SessionEndedNotice.razor`, the notice object's `Changed` event kept.

Tests, through the real gate and the real provider with the fake directory, clock and audit store of
`CircuitRevalidationTests`, and a recording script runtime in place of the browser:

- A failed check latches. The activities that waited are dropped. A later activity is dropped with no
  check started, no lookup made, and no log line at Information or above from the gate, the provider or
  the access check (a capturing logger on all three). The tab is not ended; its principal and its captured
  grants are as they were; there is one audit line, reason `Unverified`, trigger `Activity`.
- The same after the directory answers again and after several intervals have passed: the activity is
  still dropped and the directory is not asked. (Rewrites the test at `CircuitRevalidationTests.cs`
  1363-1403.)
- No window: three activities waiting on a check that fails, one sent while that check is in flight, one
  sent from inside the notice object's `Changed` event, and one sent afterwards. None runs, with the
  directory answering "member, enabled" to anything asked after the failure. `Changed` is the seam: the
  event stays, raised once and outside the object's lock when the tab latches
  (`Authorization/CircuitAccessNotice.cs` 45), which is the earliest moment after the latch is set; no
  component subscribes to it any more, and the test does.
- What does not latch (5.11's list). An open check that could not be made: the tab is not opened, as
  today, its notice object is not raised and no script call is made. On an opened tab, a policy evaluated
  through the real handler - which is what a page's own ask is - and a write's shared ask, each coming
  out "could not be made": the refusal is the asker's, the tab's notice object is not raised and no
  script call is made.
- The latch is set first: when the provider's check returns "could not be made", the notice is already
  up. The same for the gate's own catch, with a provider whose check throws: the tab is latched, one audit
  line is written, and a later activity is dropped with no check.
- The gate reads the latch before it reads freshness: a fresh tab whose notice is raised passes nothing.
  The fast path of a tab that is not latched still allocates nothing (the existing test at 1202, kept).
- A message that got past the gate's first read before the latch was set: staged with a seam that only a
  test sets (as the provider's `HandingOver` is), the tab latches after the message has passed that read
  and before it takes the gate's lock. It is dropped, no check is started, and the directory - which
  would have answered "member, enabled" - is not asked.
- A check under way when the tab latches, which then confirms: what waited on it is not released.
- An activity held on the open check is not released onto a tab that has latched meanwhile.
- A failed check does not make the tab fresh, whatever answer is recorded for its account afterwards by
  another tab or a page request.
- The timer: its own confirmation of the tab's principal leaves a latched tab latched and its notice up,
  and an activity sent afterwards is dropped (the test at 1800 turned round; the one at 1815 kept). Its
  refusal on a latched tab ends the session and writes its one line with trigger `Interval`, as on any
  tab.
- A reconnect: a principal handed to a latched tab leaves it latched, and what it sends afterwards is
  dropped with no check.
- Work under way: an activity released before the latch and still running completes normally after it;
  the tab's token is not cancelled, the provider is not closed, the session is not ended.
- The notice's route: when the tab latches, exactly one call of the page's function is made through the
  script runtime, with no component subscribed to the notice and nothing rendered. `OnConnectionUpAsync`
  on a latched tab makes it again, and on a tab that is not latched makes none. A script runtime that
  throws, or never answers, leaves the tab latched, lets nothing throw from the gate's handler or from
  `OnConnectionUpAsync`, does not make `OnConnectionUpAsync` wait, and logs nothing at Warning or above.
- The latch object carries no `[PersistentState]` and is not registered with `RegisterPersistentService`.
- The off switch: nothing is checked and nothing latches (the existing test at 1540, kept).
- The words: the exact text of 5.11; under 350 characters; three sentences, "Reload the page to
  continue." one of them; neither "not carried out" nor "Try again" in it. (Rewrites the test at 1962. The
  test at 1975 becomes "raised once, and nothing takes it down".)
- The page as the server first draws it - the rendered layout, not a scan of its source: the notice
  element is there, hidden, with the words and a Reload link that is a plain link with
  `data-enhance-nav="false"` and no Blazor handler; `SessionEndedNotice` draws no access notice.
  (Replaces the source scan at 1992.)
- The function's name: the name the server calls is read from the one constant, and the root document as
  the server renders it (`Components/App.razor`) carries a script that defines a function of exactly
  that name. The notice-route test above reads the same constant, so a name changed on one side only
  fails here.

What the browser does with the call - the notice showing, the page blocked, the reload - cannot be tested
here. Section 14, items 8 to 11 show it.

Mutations that must fail: start a check for a message on a latched tab; clear the latch on a later
confirmation - the gate's, the timer's, or a hand-over; return "could not be made" from the provider
before the latch is raised; leave the gate's own catch unlatched; take the latch test out of the gate's
order, out of the loop before a check, out of the loop before a release, or out of the open hold's
release; mark the tab fresh on a failed check; log or audit for a dropped message; end the
session, replace the principal or cancel the tab's token on a latch; send the notice only as a repaint;
not send it again from `OnConnectionUpAsync`; wait there for the browser's answer, or throw on it; keep
"was not carried out" in the words; raise the latch when the open check could not be made, or where the
shared ask finds that its check could not be made; rename the function in `App.razor` only.

May not change: the open hold, its throw and its backstop; a refusal (mark, warning, one audit line,
anonymous principal); a confirmation, and the order of what waited; the fresh fast path; the off switch;
the audit line's action, category, reason and trigger; `OperatorAccessCheck`, the policy handler and the
shared ask, none of which is touched; the timer, which still runs and still ends sessions; any page of
any module.

Versions: the base app version, at merge. No module version. README: the bullet "What an open tab sends"
of "Session Revalidation" is rewritten for the latch (section 11). In-app help: the notice's words. No
write control is added, so `ClickGateRegistry` is not touched.

### Slice 3c - an export's audit line is written when the file is sent (approved by the owner 2026-12-04)

Approved by the owner's answer "A" of 2026-12-04 to the question in the exec summary (`.agents/decisions.md`).
SCOPE AS BUILT: the nine audited exports on the eight pages other than Migration. Migration's three exports
(`Migration.razor`, the three sites of 5.12's first row) are NOT touched: the module is closed by owner order
(2026-09-29) and he was not asked to open it for this; they keep today's behaviour and are a known limit.
Where the text below says twelve exports and nine pages, read nine exports and eight pages; the tripwire
names Migration's three as its one exception, with this reason.

Build (5.12): one hand-over helper in shared code. It issues the call, writes the page's audit line once
the call is issued, then waits for the browser's answer and tells the page whether one came. A fault
raised as the call is issued, and a script error the browser answers with, reach the page as the
exceptions they are today, so what each page does with them is unchanged. The twelve audited exports of
5.12 call the helper in place of their own `JS.InvokeVoidAsync("downloadFile", ...)`, each keeping its
audit action and fields. The ten hand-overs that write no audit line are not touched.

Tests. For the helper, with a script runtime that answers, never answers, faults at once, and answers
with a script error: the audit write happens before the answer is awaited, and exactly once; "no answer"
throws nothing and is reported as such; a fault at once writes no line and is thrown on; a script error
is thrown on after the line. For each of the nine pages, rendered with the test project's page harness
and the same four runtimes: answered - one line, with the action and fields it has today; never
answered - that same line with `success` true, no failure line, the "sent, not confirmed" sentence
shown, and the click handler ending normally, not as a cancellation; a fault at once - no line that says
sent, and what the page does today, the failure line included on the three pages that write one; a
script error - the line that says sent, then what the page does today: on the three pages that write a
failure line, that line too, so two lines; on the other six, the one line. One tripwire: none of the
twelve calls the script function directly.
Mutations that must fail: write the line after the answer; write a failure line when no answer comes; let
the cancellation end the handler; change an action name or a field; say "failed" or "downloaded" of a
hand-over that was not answered; write the line that says sent when the call faulted at once.

May not change: how the file travels to the browser; any export's action name, fields or values; the
exports that write no audit line today; anything else on those nine pages.

Versions: the base app version, for the helper, and each module whose page is edited, in
`Modules/ModuleCatalog.cs`. README and help, in the same slice: README says what an export's audit line
now stands for - the file was sent on the tab's connection, not that the browser received it - and each
of those modules' README text where it says its export is audited, and any page note that describes the
download, is brought into line with it.

Gate to slice 4: section 14, item 1. If an untouched tab that is sent nothing is seen to start a check, stop
and hand back; the timer is not removed on an assumption that did not hold. Slice 3b - and 3c, if it is
approved - merges before the dev deployment that gate needs, so that one deployment shows all of section
14.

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

Amended 2026-12-04: slice 4 is unchanged but for three things. Its test of a directory that fails every
lookup for several intervals also shows one check for each tab, not one for each activity, with every tab
latched and none ended. The two tests of slice 3b that drive the timer go with the timer. Its rewrite of
README's "Session Revalidation" carries slice 3b's text for an open tab.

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

Amended 2026-12-04. Slice 3b rewrites README's bullet "What an open tab sends" (lines 3100-3121 at
`46504a2d`); it does not add to it. The bullet says: when the check cannot be made, nothing that waited
runs, the session is not ended, and the tab takes nothing more until it is reloaded, so nothing it sends
is checked again and an outage costs one check and one audit line for each tab; the notice's words; that
the notice is sent to the browser outside the page's repaints and stays until the page is loaded again;
that a reload works once the directory answers and shows "This page was not shown" until then, each such
refusal audited as any page request's; that work already running is not stopped, may no longer be shown,
and can be ended by the reload as by leaving any page; that the browser's own "leave this page?" question
is asked before that reload only where the page had turned it on before the tab was blocked; that a
prompt or a download whose answer is lost simply does not finish, while an upload still streaming ends
the tab a minute later; that until the timer is removed it still ends a session after two failed reads
in a row; where to check what a run changed. It loses "until its next confirmed check" and "The next
thing the browser sends tries again". Its sentence on a tab that is only being repainted stays, and
gains: when the directory cannot be asked, that tab's first acknowledgement latches it. In-app help: the
notice is the help, and its words are 5.11's - one note, three sentences, under 350 characters. Slice
3c, if it is approved: README says once, under auditing, that an export's audit line is written when the
file is sent on the tab's connection, that it does not say the browser received it, and what the page
shows when the browser does not confirm it; each edited module's section points there.

## 12. Rollback

- At once, without code: the off switch (`Authentication:RevalidationEnabled=false` and a restart). It turns
  every check off - the handler's and the gate's included - as it does today, and is logged and audited at
  startup.
- By code: revert the slices' merge commits newest first. Slices 1 to 3 add; reverting slice 4 brings the
  timer back as it was. No setting, schema, stored data or deploy script changes, so nothing but code is
  rolled back.
- Slices 3b and 3c (2026-12-04) each revert on their own. Reverting 3b brings back "try again in a
  moment", and with it the four problems of 5.11. The off switch turns the latch off with the check that
  sets it.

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
| 11 | The queue defeats the wait and the audit during an outage | Confirmed | One failed check answers all its waiters, nothing is retried, one audit line per tab per outage (5.6, 5.8) - one per tab, and one check per tab, since 2026-12-04 (5.11); the 30-second bound is kept and said (5.5) |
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

Added 2026-12-04, for slice 3b (and 3c, if it is approved). Items 8 to 11 show the browser's half of 5.11
with no directory failure: the administrator calls the notice's script function by hand from the
browser's developer console, which is the call the server makes when a tab latches.

8. On a page with a value typed into a box and a box ticked, he calls the function. He sees the notice
   with "Reload the page to continue" and the page dimmed. Clicking and typing on the page do nothing,
   and the Tab key reaches only the notice and, in a browser that lets the keyboard reach a scroll area,
   the page's scroll area, which then scrolls with the arrow keys and does nothing else. On a page taller
   than the window, at full width and narrowed below 641 pixels, the wheel and the scrollbar still
   scroll the page and its lower part can be read. Its text cannot be selected or copied, and the
   browser's find does not find it (the HTML standard's rule for inert content). He presses Reload:
   the page loads again and works.
9. After that reload the typed value and the tick are gone - the page shows what the server holds - in
   each browser the administrators use. The same after the browser's own reload button.
10. With a job running and the status bar moving, he calls the function: the notice appears, and stays
    while the job runs. It stays when he uses the browser's back and forward buttons. It is still there,
    and the page still blocked, after the workstation's network has been off for more than ten minutes
    and is back (pressing Retry if the browser offers it). While the network is off the framework's own
    reconnect display shows above the notice, and its Retry answers a click.
11. On Admin Settings with an unsaved change, and on a page with a run under way, he calls the function
    and presses Reload: the browser asks its own "leave this page?" first, and then reloads. This shows
    one thing: a question the page had already turned on is still asked on a blocked page. Called by
    hand, the function blocks the screen while the server goes on taking what the browser sends, so this
    cannot show the two cases 5.11 states as limits - a run whose question was never turned on because
    the tab was blocked first, and a question left on after its run has ended.
12. (Slice 3c.) Each of the twelve exports still arrives, and the Event Log shows its one line, with the
    action and fields it had before.
13. From the first real failure: an audit line with reason `Unverified` and trigger `Activity` for a tab
    whose operator saw the notice, and for whom a reload worked once the directory answered; the log
    shows one failed lookup for that tab, not one for each click; no session was ended by that check.
14. A tab that comes back as a new circuit, with no failure and no call of the function: on a page with a
    value typed into a box and a box ticked, neither submitted, the workstation's network is taken off
    for more than ten minutes and put back. He writes down whether the tab comes back by itself, asks
    for Retry, or reloads, and whether the typed value and the tick are still on the screen afterwards.
    This is the one step of section 15's limit "a tab blocked while its connection was down" that can be
    shown: whether a tab the framework resumes shows only what its new circuit holds. If the value or
    the tick is still shown, that limit is real, and it is handed back before prod takes slice 3b. The
    limit as a whole - a failed check, a connection lost before the notice arrived, and a circuit
    dropped before the browser came back - cannot be staged.

Not reproducible on demand: a controller that does not answer, and so everything in the right-hand column of
the table in 5.6. Nothing may be done to a real controller to provoke it. The gate's own behaviour is pinned
by fakes; what the browser then does is read from the first real occurrence, in the log and the audit. That
includes whether the notice reaches a tab that had stopped repainting (5.11): the server's half is pinned
by fakes, the browser's half by items 8 to 11, and the two together are read from item 13.

## 15. Risks and known limits

- **The handler is on every permission decision.** A defect there denies everyone or grants on the sign-in
  alone. It adds one in-memory comparison when an answer is usable and waits only when none is; the tests of
  slice 2 pin both directions, and the off switch removes it.
- **A held action shows nothing while it waits.** Normally a second or three; up to 60 when a controller hangs
  without failing, and only then does the notice appear. Page loads already behave this way.
- **Steady work pauses once per interval.** The only remedy that needs no timer is a longer interval, which
  lengthens the removal window by the same amount.
- **An interval shorter than a lookup** makes every check Unverified, and since 2026-12-04 each tab so
  checked latches and must be reloaded, although the directory is healthy. A healthy lookup takes
  seconds and the minimum is 30.
- **A check made again inside an already long wait can run out of time** (2026-12-04). When a tab is
  handed a principal - a reconnect - while what waited is being decided or released, the check is made
  again for the new principal inside the same wait's 60 seconds (gate 246-251 and 275-280; provider
  380-381). If those are spent, the outcome is "could not be made" (provider 369-373) and the tab
  latches, although the directory had answered.
- **During an outage** a tab that sends anything latches and must be reloaded (5.11; amended 2026-12-04, in
  place of "a tab is inert ... each new browser message tries the directory again"). It is checked once.
  Reloads made during the outage are page requests, each refused with its own audit line; the four slots
  and the once-a-minute limit on rediscovery still bound what the server does to the directory.
- **One failed check costs a reload of every tab that sent something during it** (2026-12-04) - a
  passing failure included, and tabs that were only being repainted. What was typed and not submitted,
  and what a finished run left on the screen, go with the reload. This is the cost the owner accepted.
- **The notice depends on one script call reaching the browser** (2026-12-04). It is made again on a
  reconnect. Were the function missing from the page, or called by a name the page does not define, the
  tab would be dead with nothing to say why; slice 3b's tests of the rendered layout and of the
  function's name in the rendered root document, and section 14, item 8, guard that.
- **Work running on a latched tab can be asked to cancel** (2026-12-04): by the reload, as the notice
  says; and by an upload that was still streaming when the tab latched, whose time-out ends the circuit
  a minute later (5.11). A lost answer to a download or a prompt does not: the handler that waited for it
  ends as a cancellation, which the framework ignores, and the circuit stays up.
- **The browser's "leave this page?" question is not a guard on a latched tab** (2026-12-04). It is
  asked before the reload only if the page had turned it on before the tab latched. A run whose first
  repaint the latch dropped is reloaded away unasked; a value typed during the failure raises no
  question; and a question turned on before the latch stays on until the reload, also after its run has
  ended (5.11).
- **A resumed circuit no longer holds the latch on the server** (2026-12-04). It was checked when it
  opened. Where the notice had reached the browser it stays up, and the page blocked, until the reload
  (5.11).
- **A tab blocked while its connection was down, whose circuit the framework then drops, is never shown
  the notice** (2026-12-04). The call was lost, the resend has no circuit left to come from, and the
  browser has no flag. When the browser comes back the framework resumes the tab as a new circuit, which
  is checked when it opens, and nothing blocks the page. That a box ticked or a value typed during the
  failure cannot still show there rests on one assumption: that the framework draws each interactive
  part again on a resume (section 9). It needs a failed check, a connection lost before the notice
  arrived, and a disconnect long enough for the framework to drop the circuit. Section 14, item 14 shows
  the redraw; the case as a whole cannot be staged.
- **Without slice 3c** a download whose answer was lost can lack its audit line, or be recorded as failed
  (5.12). **With it** a line can stand for a file that never arrived, because the tab's connection was
  down when the file was sent, and three pages can write two lines for one export (5.12).
- **Page code the server wakes on a latched tab still asks the directory** during an outage - Comms-10k
  on every job movement - one lookup at a time for each account. Until slice 4 the timer does too.
- **Four exports of operator data write no audit line at all** (5.12, the table's third row). Found while
  reading for the amendment; not this plan's to add.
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

The owner's decision of 2026-12-04 - the two choices he did not take, as they were put to him:

- **Keep as built.** No reload is ever required. The four problems of 5.11 stay, as known limits.
- **Hold what was sent and run it when Active Directory answers.** Nothing is lost, but a click made
  during an outage can run minutes later, unannounced.

Within the choice he took, considered and not taken:

- **Send the notice as a repaint**, as built. It cannot be made certain: a tab that has stopped
  repainting never shows it (5.11).
- **Let acknowledgements through on a latched tab.** The gate cannot tell them from clicks, and handing
  one on runs the page's after-render code.
- **End the circuit, or make the browser reload at once.** Either ends the work running on that tab and
  throws away what its screen shows. The first shows the error banner in place of the notice, and a
  session ended is what he ruled out.
- **Latch the tab when a write's ask could not be made.** It is not what was put to him, and nothing the
  browser sent was dropped there (5.11).
- **Carry the latch into a resumed circuit** through the framework's persisted state. The server would
  then refuse a resumed tab too, the tab that never got its notice included (section 15). It would put
  the app's own state into the framework's persistence, which the tests cannot exercise, for a case that
  needs a failed check, a lost connection and a dropped circuit together.
- **A new audit value for an unconfirmed download** (5.12).
