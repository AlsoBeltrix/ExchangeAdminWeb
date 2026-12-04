# Package KK (a not-confirmed operation is not shown or counted as Failed), merge 0929b21d - same-family review, verbatim

Reviewer: a fresh Claude agent on Fable 5.2 (the author was Opus 5.5), read-only, blind; base 088fc706 .. head 0929b21d; 2026-12-04; one general pass. SAME-FAMILY: the Codex harness could not run (its settings file is damaged, `.agents/state.md` Blockers). Prompt: the session scratchpad's `codex\qkk-prompt.txt`. Triage: `.agents/review/reviewer-comparison.md`.

---

# Review of 088fc706162d2595e08b9a68fcb0c28a74d2d87d .. 0929b21d05510af88a0d15d87f2bc334beb52269

## Capability proof

1. AGENTS.md at the head (`git show 0929b21d:AGENTS.md`): its first heading is `# Agent Guidance`.
2. `git rev-parse 0929b21d` prints `0929b21d05510af88a0d15d87f2bc334beb52269`.

## How this was done, and two things to know before reading it

- Read-only. Nothing in the repository was modified, staged, committed or checked out. No build, test or script was
  run, so every statement below about what a test would do is from reading it, not from running it.
- The working tree is at 72d87f31, one commit past the head. `git diff --stat 0929b21d HEAD` shows that commit touches
  only `ExchangeAdminWeb.csproj`, `.agents/state.md` and `.agents/token-log.md`, so every source, test and README line
  quoted below is the head's. Line numbers are the head's.
- Disclosure: one of my searches (for `operation.complete`) was not scoped tightly enough and its result list included
  a handful of matching lines from `.agents/state.md`, `.agents/token-log.md` and two files under `.agents/review/`. I
  did not open any of those files, I narrowed every later search to source, tests and README, and nothing below rests
  on those lines - each finding is from the code quoted with it.

## Verdict

No CRITICAL or HIGH finding. One MEDIUM and six LOW. The code the range changed does what the range says for the paths
it names: I found no operation that failed and now reads not confirmed or succeeded, none that succeeded and now reads
not confirmed, no scope that can be completed twice, and no directory, Exchange, Graph or audit effect of any kind. The
MEDIUM is that the repair is not complete - a fifth module that opens its own trace scope was left behind - while the
README the range adds states the result as a rule with no exception.

---

## Finding 1 - MEDIUM - Conference Rooms still completes its own trace operation Failed for a change not confirmed, and README now says that never happens

Severity reason: no write is affected, but this is exactly the defect the range sets out to remove, left in one module,
and the range's new README text promises administrators and SIEM authors that it is gone. The three surfaces now
disagree for the same operation: the audit row says Undetermined, the Usage view counts it Not confirmed, the trace
says Failed.

Evidence (head):

- `Components/Pages/ConferenceRooms.razor:1193` and `:1615`: `op.Complete(r.Success, r.Message);`
- `Components/Pages/ConferenceRooms.razor:1203-1204`: `AuditFinderAction(email, r.Success, ticket, ... undetermined: r.Undetermined, actor: actor, address: actorAddress, applied: r);`
  (the Room Type handler passes `undetermined: r.Undetermined` the same way at `:1633-1635`).
- `Services/Jobs/ConferenceRoomBulkProcessor.cs:288`: `op.Complete(r.Success, r.Message);` followed at `:298-301` by
  `Audit(job, actionAudit, target, r.Success, ticket, ... undetermined: r.Undetermined,`.
- `Services/ConferenceRoomService.cs:5545`: `extra["result"] = nameof(AuditResult.Undetermined);` - what `undetermined: true` does to the row.
- `Services/ConferenceRoomService.cs:818-819`: `result.Success = false;` / `result.Undetermined = true;` (one of eight
  places that set it - `:819`, `:856`, `:996`, `:1062`, `:1462`, `:1551`, `:2330`, `:2518`; in those I read, an apply
  that is Undetermined is never a Success, so the scope completes Failed).
- `README.md:942-944`: "The trace's `Complete` row says the result the audit row was filed under: a change whose
  outcome could not be confirmed reads `Undetermined` in the same yellow badge, never a red `Failed`."
- `README.md:3406-3409`: "An operation whose audit row is `Undetermined` completes `Undetermined`, never `Failed` - so
  does one a module opens itself (...) - and a SIEM search for failed operations does not count a change that may have landed."

Trigger: a Room Finder or Room Type apply, on the page or as a bulk job row, whose outcome is not known - Set-Place
sent and not answered, a City/State/Country read-back that could not be made, a time zone or room-list add not confirmed.

Predicted failure: the audit row is filed `Undetermined`; the operation's `operation.complete` record is written
`Failed`. With "Show diagnostics" on, the Complete row beside that audit row carries the red `Failed` badge; the Result
filter set to Failed returns it; a SIEM search for `operation.complete` with `result="Failed"` counts a change that may
have landed. The Usage view counts the same action under Not confirmed.

The same gap for a cancel, same cause: `Components/Pages/BlockedSenders.razor:583` `scope.Complete(false, ex.Message);`
while `:619-620` files the row `AuditService.FiledCancelled(serviced)`; and `ConferenceRoomBulkProcessor.cs:344-345`
`op.Complete(false, said, ex);` beside `Audit(..., cancelled: byTheOperator)`. A cancelled Recipient Lookup's trace now
completes Cancelled (implicit scope); a cancelled Blocked Senders unblock's trace completes Failed. README's trace
section is careful here ("For the operation an audit row opens"), the Event Log bullet at 942-944 is not.

Why the new overload cannot close it as written: `OperationTraceService.cs:271` takes `AuditResult`, whose only values
are Success, Failed and Undetermined (`Services/AuditResult.cs:12-22`), so a module-opened scope has no way to complete
Cancelled although `CompletionResults` (`:144-145`) knows the word.

Better approach: complete the three Conference Rooms scopes as the four modules now do
(`r.Success ? Success : r.Undetermined ? Undetermined : Failed`), give a module-opened scope a way to complete in the
audit row's own word (the cancel), and add a source guard that fails on any `Complete(<bool>)` in a method that also
files a row Undetermined or Cancelled, so the next module cannot be missed. Until then README 942-944 and 3406-3409
should name the exception rather than say "never".

---

## Finding 2 - LOW - A Blocked Senders unblock not confirmed still writes its backend step as Failed

Severity reason: diagnostic only, and the line is not one the range changed; but it is the line directly above the one
it did change, and it leaves a red Failed row in the trace of an operation the range says is no longer shown as failed.

Evidence: `Components/Pages/BlockedSenders.razor:572-573`
```
OperationTrace.Step("BackendWrite", "Failed", backend: "ExchangeOnline", exception: ex);
scope.Complete(AuditResult.Undetermined, "Unblock not confirmed", ex);
```
The other three modules already trace such a step as not known: `EmergencyDisableService.cs:3612`
(`outcome == RevokeOutcome.Undetermined ? "Undetermined" : "Failed"`), `ADAttributeEditorService.cs:2690`.

Trigger: Exchange Online does not answer the unblock within its bound, or the operator leaves after it was sent.

Predicted failure: with diagnostics on, the operation shows Start, a `BackendWrite` row with the red `Failed` badge,
then Complete `Undetermined`. The Result filter set to Failed still returns a row for this operation, and a SIEM search
on `result="Failed"` that is not restricted to completion records still counts it.

Better approach: write that step `NotConfirmed`, as Emergency Disable's steps are.

---

## Finding 3 - LOW - Not-confirmed actions recorded before the upgrade stay under Failed for up to 90 days, and README says "never"

Severity reason: counts only, self-healing as rows age out, but the text is categorical and the administrator has no
way to tell which rows it does not apply to.

Evidence: `Services/Storage/UsageEventRepository.cs:133` `SUM(CASE WHEN kind = 'action' AND success = 0 THEN 1 ELSE 0 END) AS failed`
and `:135` `... AND success IS NULL THEN 1 ELSE 0 END) AS not_confirmed`. The build before this range stored such an
action with `success = 0` (the removed line passed `IsSuccessfulAuditResult(...)`, a bool). `README.md:953-956`: "An
action whose audit record is filed `Undetermined` ... is counted under "Not confirmed", never under "Failed"; it is
stored with no success flag, so a build from before that column counts it as an action and not as failed."

Trigger: open the Usage view over a date range that includes days before this build was deployed on that instance.

Predicted failure: every not-confirmed action from those days is in Failed and none is in Not confirmed, on a page whose
column tip and README say otherwise. README covers the other direction (an older build reading this build's rows) and
is silent on this one. The new test `AFileWrittenBeforeTheNotConfirmedCount_OpensAndShowsItsOldNumbers` shows the old
numbers are unchanged, which is the behaviour, not a statement of it to the reader.

Better approach: one clause in README ("actions recorded before this version keep the count they were stored with").
Nothing in code: the old rows cannot be told apart.

---

## Finding 4 - LOW - An eligibility check that threw is now Undetermined in the trace and Not confirmed in the Usage view

Severity reason: follows from the audit's own filing, which this range may not change, so it is by the stated rule;
reported because it is the one case I found where an operation that failed outright moved out of Failed, and because
the words on the page describe something else.

Evidence: `Services/AuditService.cs:179` `["result"] = status switch { "Eligible" => "Success", "Ineligible" => "Ineligible", _ => "Undetermined" },`;
`Components/Pages/Migration.razor:2070-2071` `Audit.LogMigrationCheck(currentUser, clientIpAddress, email.Trim(), "Error", ticket, ...)`
in the catch of a check that threw; `AuditService.cs:598-599` (Undetermined is stored with no success flag);
`Components/Pages/AdminEventLog.razor:145` tip "Actions whose outcome could not be confirmed (filed Undetermined)...";
`README.md:953-954` "a change whose outcome could not be confirmed". The changed expectation at
`UsageTelemetryServiceTests.cs:612-614` records the same thing for a status of "Ready".

Trigger: a Migration eligibility check that cannot sign in to Exchange Online, or returns no verdict.

Predicted failure: nothing was sent and nothing can have landed, yet the check's trace operation completes
`Undetermined` (it was `Failed`) and Migration's row in the Usage view gains one under Not confirmed. An administrator
reading "Not confirmed: 12" looks for twelve changes that may have landed; a SIEM search for failed operations no
longer sees a run of checks failing on a broken connection.

Better approach: say in the column tip and README that the count includes checks that reached no verdict; or decide
that a read with no verdict is not this column's business and count it apart.

---

## Finding 5 - LOW - Sign out again that stops on an error after its revoke was sent: the module's operation completes Failed and the Undetermined row lands under a different operation

Severity reason: rare, not introduced here and not made worse; reported because README now names Sign out again among
the operations that complete Undetermined, and this path is the exception.

Evidence: `Services/EmergencyDisableService.cs:3792-3794` `try { using var opScope = _operationTrace.BeginOperation(` -
the scope is declared inside the try, so it is disposed before the catch at `:4025` runs, and
`OperationTraceService.cs:292-293` then completes it `Failed` ("Operation scope disposed before explicit completion").
The catch at `:4042-4043` files the row `filedAs: sent ? AuditResult.Undetermined : null` with no operation open, so the
row opens an implicit operation of its own.

Trigger: an exception between the revoke's answer (`:3898`) and `settled` being set (`:3977`) - the read after the revoke, for one.

Predicted failure: two operations in the trace for one run. The one carrying the run's steps (the revoke among them)
completes `Failed`; the audit row, filed `Undetermined`, carries the id of a second operation that holds only its own
`AuditWritten` step and completes `Undetermined`. With diagnostics on, the row and the revoke it is about do not share
an operation id.

Better approach: declare the scope before the try and complete it in the catch from `revokeSent`, as the row is filed.

---

## Finding 6 - LOW - A standalone step traced Cancelled still completes its operation Success

Severity reason: behaviour unchanged by the range and README describes it accurately; reported because the range
rewrote this mapping, and the two paths it touches now answer a cancel differently.

Evidence: `Services/OperationTraceService.cs:156-160` - Failed, then Undetermined or NotConfirmed, `: "Success"` for
everything else; `Services/ExoConnectionPool.cs:321` and `:402` write `"Cancelled"` steps ("traced Cancelled, never
Failed"), which are standalone on every page that opens no scope of its own.

Trigger: the operator cancels while a page waits for an Exchange Online connection.

Predicted failure: the trace shows an operation whose only step is Cancelled completing `Success`, in green, beside an
audit row whose own implicit operation now completes `Cancelled`.

Better approach: carry Cancelled through `StandaloneCompletionResult` as the implicit path does. Also at `:129`: a
standalone step that ends not confirmed with an exception would complete `Undetermined` with the message "Backend
operation failed". No caller does that today (the one standalone Undetermined step, `ADAttributeEditorService.cs:2690`,
passes no exception), so this is latent.

---

## Finding 7 - LOW - One new test passes without the fix

Evidence: `ExchangeAdminWeb.Tests/UsageEventRepositoryTests.cs:131-152`,
`ANotConfirmedAction_ReadByTheCountOfABuildWithoutIt_IsAnActionAndNotAFailure`. It inserts a row with a null flag
through `Insert`, which already wrote null as NULL before this range, and runs a query typed into the test. No line the
range changed is on its path; it pins that SQLite does not treat NULL as 0.

Consequence: it would pass at the base commit, so it is not evidence for the fix. The claim it is named for is in fact
covered, by `UsageTelemetryServiceTests.ANotConfirmedChange_IsCountedNotConfirmed_NeitherFailedNorASuccess`, which goes
through the audit writer and would fail if the build stored 0. Not run - reasoned from the source.

Smaller gaps, no finding: nothing asserts the Not confirmed count on the non-catalog ("category") branch of
`BuildModuleRows` (`AdminEventLog.razor:1760-1767`), and nothing asserts the trace of an Emergency Disable run with one
step failed beside one not confirmed (the audit row's filing, which shares the expression, is what guards it).

---

## Checked and found sound

Trace completion, shared code (`OperationTraceService.cs`, `AuditService.cs`)
- `CompletionResultFor` returns the canonical spelling for Success, Failed, Undetermined, Cancelled, Ineligible whatever
  the case, and `Failed` for null, empty or any other word - as README 3404-3405 says. Nothing that was Failed before
  can now read Success: only a row whose result is "Success" completes Success, as before.
- The implicit operation's message is unchanged and still names the row's result.
- Completed twice or never: `CompleteAs` keeps the `_completed` guard, all three public entries go through it, and
  `Dispose` still completes an uncompleted scope Failed. `Dispose`'s own call binds to the bool overload. No new path
  around either.
- Overload resolution: every existing call passes a bool; the five new calls pass an `AuditResult`. No call is ambiguous.
- The new overload against the audit row, call by call: Blocked Senders completes Undetermined in the same catch that
  sets `outcomeUnknown`, which files the row Undetermined; the AD Attribute Editor undo and both Emergency Disable sites
  use the same expression for the scope as for the row's `filedAs`; Licensing has no run-level row. None can disagree.
- Standalone path: Failed stays Failed; only "Undetermined" and "NotConfirmed" move, from Success to Undetermined. I
  listed every literal step result in Services and Components (Failed, Success, NotConfirmed, Cancelled, Owed, Skipped,
  Warning): no failure word is caught by the new branch.

The four modules, for a failure now shown as not confirmed
- Licensing Updates (`LicensingUpdatesService.cs:268-273`): Undetermined needs `notConfirmed > 0` and no check failure,
  no Error, Refused or NotAttempted row and no refusal at the send. One failed row beside one not confirmed is Failed;
  a run stopped by a refusal is Failed; a throw or a busy throttle leaves the scope to `Dispose`, Failed. One nuance,
  not a defect by the module's own rule: an account refused as protected at the first check has an audit row filed
  Failed and does not stop the run completing Undetermined - as it has never stopped a run completing Success.
- AD Attribute Editor undo (`ADAttributeEditorUndoService.cs:357-370`): only inside `!saveResult.Success`, and
  `OutcomeUnknown` is set in one place (`ADAttributeEditorService.cs:1859-1863`), a write that reported an error and
  could not be read back. Read back unlike what was sent is Failed. Every refusal and the catch still complete Failed.
- Emergency Disable run (`EmergencyDisableService.cs:1776-1802`, `:1878-1880`): both flags require `!stopped` and
  `IsOverallSuccess` over every other step, so a step that failed before a later one was not confirmed is Failed, as is
  a run stopped by an error or a refusal. They cannot be true with `overallSuccess` (a revoke not answered has status
  UNDETERMINED, not OK) nor with a cloud account left untouched (nothing is sent to it, so no revoke is in doubt).
- Sign out again (`:4020-4022`): Revoked is Success, Undetermined is Undetermined, anything else Failed - the row's
  filing at `:3959-3960`. Every refusal goes through `NotRevoked`, Failed.
- Blocked Senders: refused, cancelled and the general catch are untouched and complete Failed.

Readers of the trace result and the usage flag
- The only reader of trace records is `AdminEventLog.razor` `ParseTraceLine`, which takes the result as text. The badge
  (`:293`) is green for Success, red for Failed, yellow for anything else, so Undetermined, Cancelled and Ineligible are
  yellow as README says. The Result filter (`:1017`) compares without case and already offered all five values. The CSV
  export passes the word through.
- Reversed operations and undo eligibility read audit rows only: a trace entry never has an `OriginalOperationId`, and
  `UndoRegistry.FindHandler` is only ever handed an audit row's fields (`ParseAuditLine` at `:842`; the preview and the
  undo at `:1074` and `:1181`, reached only from the Undo button, which is rendered for `Source == "Audit"`). Neither
  is affected.
- Two instances on different versions writing to one trace folder: either build's page shows the other's records
  correctly, because neither parses the word. An older instance's not-confirmed operations stay Failed, as written.
- Usage arithmetic: Actions counts every action row, Failed those with 0, Not confirmed those with NULL; the three
  cases are exclusive and the remainder is the successes, for every mix. Column order in the SELECT matches the reader
  and the record. `RecordAction` has one caller. No other code reads the flag. The schema text is unchanged.
- An older build reading this build's rows: `NULL = 0` is not true in SQLite, so the row is an action and not failed.

README against the code
- 941 (the five filter values), 950-960 (Usage view, storage of the flag, Cancelled and Ineligible counted failed),
  3404-3405 and 3409-3410 (implicit and standalone completion) match the code. 942-944 and 3406-3409 are Finding 1;
  953-956 is Findings 3 and 4.
- In-app help: the new column has a one-sentence hover tip that is true of rows this build writes. No other page or
  setting text describes the behaviour that changed.

Tests
- Reasoned to fail without their fix: the four changed rows of `TheRowsImplicitOperation_CompletesAsTheRowWasFiled`;
  the Undetermined and NotConfirmed rows of `AStepWithNoOperationOpen_...`; both new Event Log tests; the Blocked
  Senders, Licensing, AD Attribute Editor (both) and Emergency Disable (all three) trace assertions; the two changed
  usage expectations and `ANotConfirmedChange_...`.
- The changed expectations hide no regression that I can find. The trace theory still proves no non-Success row
  completes Success. The tripwire now lists the scope's third public method and can build its argument. The usage
  expectations move exactly the Undetermined rows from false to null and nothing else. The version assertion follows
  the catalog.

Versions: the five module versions are bumped in `Modules/ModuleCatalog.cs`. The range changes shared code and does not
bump the app version at its head; the next commit on master (72d87f31, outside the range) does.

Not checked: nothing was built or run; Razor compilation of `BlockedSenders.razor` and `AdminEventLog.razor` is
inferred from reading. The Constitution has no rule this range touches beyond "operation traces are for diagnostic
steps", which it keeps.
