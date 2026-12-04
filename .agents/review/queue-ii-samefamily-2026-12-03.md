Result of the SAME-FAMILY blind review of package II (Conference Rooms' on-premises room-list add on one located controller), merged range 713af62d..a5e80ff7, 2026-12-03. The cross-family harness could not run (its settings file was damaged - `.agents/state.md`, Blockers), so the guidance's fallback was used: two fresh Claude agents on Fable (the author was Opus), read-only, blind, given the same two prompts the harness would have had (general pass, then the narrow write pass). The text below is each reviewer's report as handed back, with the hand-back's indentation removed.

Triage and outcome: .agents/review/reviewer-comparison.md (PACKAGE II).

---- General pass ----

# Review of 713af62d..a5e80ff7 (Conference Rooms on-premises room-list add, module 2.22.15)

## Capability proof

1. `AGENTS.md` at the head: first heading is `# Agent Guidance`.
2. `git rev-parse a5e80ff7` prints `a5e80ff70185926419bbaed6e82871e713603dde`.

## Verdict

No CRITICAL, HIGH or MEDIUM findings. The range does what it claims, and I found no input or state where it misreports a write, sends after a refusal, or leaves the add half-written. There are two LOW findings about robustness and diagnosability, one pre-existing residual the range leaves in place, and a few test notes.

This was a static review. Nothing was built or run.

## Findings

### LOW 1 - The add's controller is first located, and first used, after the row's writes; nothing replaces one that does not answer

Severity reason: the outcome is told truthfully, nothing is sent and a re-run is safe, so this is a robustness regression and not a misreport.

Evidence, `D:\source\ExchangeAdminWeb\Services\ConferenceRoomService.cs`:
- Line 4566, the preflight before any write, passes no controller, so line 5328 falls back to the domain name:
  `var (memberError, _) = ReadOnPremListMembership(ps, groupGuid, groupDn, roomDn, list.Name, credential);`
  `var server = controller ?? GroupManagementService.ServerFromDn(groupDn);`
- Lines 4687-4693, the locate happens only at the add, after Set-Place and the time zone:
  `var (controller, notLocated) = GroupManagementService.LocateWritableControllerOf(ps, groupDn);` ... `return (none, null, null, OnPremListAddEnd.NotMade);`
- Line 4702 reads on that controller; a throw lands in the catch at 4818-4823:
  `return ($"Failed to add the room to the on-prem room list '{roomListName}': {step} failed: {ex.Message}", null, null, OnPremListAddEnd.AsSaid);`
- Contrast lines 4150-4191: the City/State/Country preflight of the same row locates its controller before any write and refuses with "Nothing was written." It replaces a controller that cannot be used once by a forced discovery, in its own words because "the locator can go on naming a controller that has stopped answering".

Triggers:
- **None located.** The locator names no writable ADWS controller of the group's domain. Every row for that list ends Partial after its metadata is written.
- **Located but unusable.** The locator names a controller that is down or does not yet hold the group at that DN. The preflight passed through the domain name, then the add's pre-write read throws on the pinned controller.

Observable failure:
- The row is "Partial: room metadata was set, but adding the room to its room list failed: ... reading the membership of the list's group failed: ... Re-run this row after fixing the cause."
- A re-run asks the same locator without forcing, so it gets the same controller for as long as Windows remembers it.
- In a bulk job, every synced-list row ends this way.
- Before the range, both the preflight and the add went through the domain name, so the preflight proved the route the add took.

Better approach:
- Prove before the writes that a writable controller can be located and answers the membership read, and refuse there with "Nothing was written."
- At the add, replace a located controller that fails the pre-write read once, by the rate-limited forced rediscovery the repo already has (`ForcedRediscoveryLimit`), and never after the write is sent.

The Partial for "none located" is the stated design, and the label is accurate. I report it because that state is knowable before the writes.

### LOW 2 - A failure on the located controller before the write does not say which controller; a clean add records it nowhere

Severity reason: diagnosability only.

Evidence, same file:
- `controller` appears only in the read-back sentences and their log lines (4789-4814).
- The pre-write failures do not name it: the catch at 4822-4823, the refusal at 4707-4708, and the reader's own messages at 5333 and 5338.
- No log line records the located controller on a successful add or on the already-a-member path.

Trigger: the locator names dc7 and the membership read on it fails.

Observable failure: banner, step, audit error and application log all carry Active Directory's words with no server. Before the range the server was the group's domain, readable from the DN shown; now it is whichever host the locator named at that moment, and it cannot be recovered afterwards.

Better approach: name the controller in the two pre-write failure sentences and in the catch's log line, and log one line when it is located.

### Residual, not added or worsened by this range (LOW)

The room's own object is still read off the located controller, and the DN from that read is what is compared and written.

Evidence, same file:
- Line 4655: `FindDirectoryObject(ps, roomGuid, roomEmail, credential, out var roomDn, out _)` runs with no `-Server`, or through the catalog. The new test pins this as `("Get-ADUser", null)`.
- Line 4724: `BuildMemberAttributeWrite(roomDn!)` writes that DN string.
- Line 5340 compares that DN string against the located controller's member list.

Trigger: the room account was renamed, moved or created on another controller and the located one has not replicated it.

Observable failure:
- For a new account the add fails truthfully.
- For a renamed room already in the group, the read does not match, the write errors, and the row says the group "does not hold the room as a member" while it does under the name that controller knows.

Better approach: do as `GroupManagementService.cs` lines 772-783 do - read the member by objectGUID on the located controller (or one located for its own domain) and write the `<GUID=...>` binding.

The comment at 4683-4685 says the pin avoids a controller "which may not yet hold the room's account". Nothing checks that.

## Test notes

- **Vacuous assertion.** `D:\source\ExchangeAdminWeb\ExchangeAdminWeb.Tests\ConferenceRoomRoomListPreflightTests.cs` line 990, `Assert.False(result.WriteSent);`, cannot fail. Nothing sets `WriteSent` on a Room Finder row's result; the only assignments are line 1552 on the list's own result and line 2317 for Room Type. The test's other assertions bite.
- **One member list for every server.** The stand-in keeps a single `DirectoryGroupMembers`, so no test can show a controller that lacks the add or a preflight/add disagreement. The tests pin `-Server` values instead, which is enough to fail if the fix is removed.
- **No test for a located controller that fails the pre-write read.** The stand-in can model it (name a controller, then change the locator's answer without listing it in `RediscoveredDomainControllers`), but no test does.
- **Audit fields not asserted.** The new tests do not assert `partiallyWritten` or `alreadyInPlace` for the no-controller end. From code they come out `true` and `[]`.
- **Stale comments, not defects.** `Models\ConferenceRoomModels.cs` lines 308-309 and `ConferenceRoomService.cs` line 1077 still describe "not made" as only the group-changed case.

## Checked and found sound

- **Behavioural diff is exactly the claim.** I listed the non-comment changed lines: one locate, the `controller` argument on the two reads, `-Server controller` on the write, and the wording. Everything else is comment edits.
- **Every call of the add after the locate goes to the one controller.** That covers the membership read (4702), `Set-ADGroup` (4725) and the single read-back call site (4780), which serves every write outcome. There is no retry, no second read, and no call falling back to the domain name; the already-a-member path returns after the controller read.
- **Located once, never reused.** There is one straight-line call site, the result is a local, and `ConferenceRoomDirectorySession` holds no controller. Nothing is static or cached, so no answer can cross rooms, groups or domains.
- **Refusal ordering.** The no-controller refusal returns before any read on a controller, before the write is built and before the permission ask. `LocateWritable` never throws and clears the pipeline's commands and error stream.
- **Group DN naming no domain.** It is refused at the locate ("its distinguished name names no domain") as not made. In practice the resolver's re-read refuses it earlier.
- **Consistent reporting of the no-controller end.**
  - Step: `Add to '<list>' (on-prem)` failed, carrying the sentence.
  - Row: Partial, not Undetermined, no recheck refusal, no written object, no confirmed membership.
  - Page: audited Failed with the message, `refusedAt` absent, one admin notice with the same error.
  - Bulk job: status Partial, facts "written; failed, refused or not attempted", not opened with the outcome-unknown lead.
  - Partial is the right label: metadata was written and the add was not.
- **Preflight and add disagreeing.** The preflight discards the membership answer and uses only readability.
  - Controller already holds the room: reported already in place, nothing written.
  - Controller lacks it while another has it: this row's write lands on that controller and is read back there, so "written" is true.
  - No combination reports written when nothing was.
- **Locate before the ask.** A permission withdrawn mid-add is not what the operator is told when no controller is located. Nothing is sent either way, and the group DN shown was already shown by earlier pre-ask refusals, so nothing new leaks.
- **Each new test fails without its fix.** I walked these removals: no locate, the locate after the read, the locate after the ask, a second locate, and the controller dropped from the read, the write or the read-back. Each trips an assertion.
- **The four changed expectations are strengthenings.** The preflight stays pinned to the domain name; the add's calls are pinned to the controller.
- **Stand-in locator.** It takes no credential or `-Server`, answers `HostName` as a collection, and fails or names none on request, as the real one does.
- **README lines 1712-1716 match the code,** including the quoted reason sentence. No in-app help text describes this mechanism, so none was left behind.
- **Rules.** The module version alone is bumped. Nothing names a domain, host or controller. No protected-principal check was added or expected.

## Not verified

- No build, test run or format check.
- No live Active Directory behaviour: how long Windows keeps naming a dead controller, whether the AD module fails over for a domain-name `-Server`, and the PowerShell `HadErrors` semantics the shared locator relies on.
- The mail's rendered body beyond the notice's error field.

## Process disclosures

- No tool call asked for approval or was refused.
- Only read-only git commands were run, through the ptk PowerShell session as the user's global instructions require; I otherwise used Read and Grep inside the repository.
- The shell showed diff output token-compressed, so I read the changed files from the working tree. I first confirmed with `git diff --stat a5e80ff7 HEAD` that the tree differs from the head only in three `.agents` record files, which I did not open.
- One file-name-only search of `docs\` returned names of plan and history files. I opened none of them, nor `.agents/state.md`, the token log, or anything under `.agents/review/`.

---- Narrow write pass ----

# Review of 713af62d..a5e80ff7 (narrow second pass: misreported success, half-written state)

## Capability proof
1. `AGENTS.md` at the head: first heading is `# Agent Guidance`.
2. `git rev-parse a5e80ff7` prints `a5e80ff70185926419bbaed6e82871e713603dde`.

## What kind of review this was
- **Static and read-only.** I ran no build, test, format check or script. Every statement about test behaviour comes from reading the tests and the stand-in harness.
- **Not verified live:** the real `Get-ADDomainController -Discover` answer shape, real AD replication behaviour, and `PowerShell.HadErrors` semantics.
- **Blind rules kept.** I did not read `.agents/state.md`, `.agents/token-log.md`, `.agents/review/*`, any `docs/*-Plan.md` or `docs/history/*`.
- **Head equals working tree for the files reviewed.** `git diff --stat a5e80ff7 HEAD` shows only three `.agents` record files differ (names seen, contents not read), so I read source and tests from the working tree.
- **One slip to disclose.** One shell call piped a `git diff` into `Out-File ... -WhatIf` aimed at the temp folder. `-WhatIf` writes nothing, so no file was created, but it was not a pure git command.
- No tool call was refused or asked for approval.

## Findings
**None at any severity that this range adds or makes worse.** On both questions, (a) success misreported and (b) half-written state not said, the range reads clean.

### Observation not charged to this range (LOW, already there, exposure unchanged)
The room's distinguished name is the one input all three calls share, and the located controller does not answer for it.

- **Evidence**, `D:\source\ExchangeAdminWeb\Services\ConferenceRoomService.cs`:
  - Line 4655: `var roomError = FindDirectoryObject(ps, roomGuid, roomEmail, credential, out var roomDn, out _);` reads with no `-Server` (the module default, or the global catalog).
  - Line 4724: `.AddParameter("Add", GroupManagementService.BuildMemberAttributeWrite(roomDn!))` writes the name string.
  - Line 5340: `...MemberDnsOf(found[0]).Contains(roomDn, StringComparer.OrdinalIgnoreCase)` compares by that string.
- **Trigger:** the room's account is renamed or moved, or its name is taken by another object, and the located controller has not yet replicated it.
- **Predicted failure, two forms:**
  - The controller still shows the room under its old name. The pre-write check says "not a member", the write errors on the unknown name, and the row fails with "does not hold the room as a member" although the group holds it.
  - The name is held by a different object on that controller. That object is added, the read-back finds the name, and the row succeeds with `WrittenDirectoryObject` naming the room's objectGUID.
- **Why it is not a finding here:** the exposure was the same when the group calls went to the domain name, and the prompt defines the change as the three group calls. The new test pins `("Get-ADUser", null)` as intended.
- **Better approach, if wanted:** Group Management's form: the member read on a located controller, and the value written as `<GUID=...>` through `BuildMemberAttributeWrite(Guid)` in `Services\GroupManagementService.cs` (lines 1512 and 1538).

## Checked and found sound

**One controller for the three calls**
- Line 4687 is the only locate in the add: `var (controller, notLocated) = GroupManagementService.LocateWritableControllerOf(ps, groupDn);`. It is a local of one add's lambda; nothing caches it in `ConferenceRoomDirectorySession`, a static or across rows.
- The same `controller` is passed to the pre-write read (4702), the write (4725, `.AddParameter("Server", controller)`) and the read-back (4780).
- There is no retry, no second read after a failed write and no second locate. The already-a-member return (4710-4711) follows the controller's own read.
- Line 5328, `var server = controller ?? GroupManagementService.ServerFromDn(groupDn);`, falls back to the domain name only for the preflight, which passes no controller. The add cannot reach the fallback: it returns at 4688 when `controller is null`, and the locator never returns a blank host (`FirstText` gives null for whitespace).
- The calls still sent elsewhere are the room read (above), the catalog lookup and search, and the group re-read by domain name. The last three are in the prompt's not-changed list.

**No controller located (4688-4693)**
- It returns before any read on a controller, before the write is built and before the permission ask at 4742. No path sends after it, and no refusal follows a send.
- `LocateWritable` (`Services\DomainControllerLocator.cs` 94-118) never throws, fails closed on an error record or an empty answer, and clears commands and the error stream in `finally`.
- A group name that names no domain is refused at `GroupManagementService.cs` 919-921. In practice it cannot get that far, because `ReadAdGroupInItsDomain` already refuses it.
- Reporting is consistent through the existing not-made end:
  - Step: `Add to '<list>' (on-prem)`, failed, carrying the sentence (1559-1563).
  - Row: `Partial: room metadata was set, but the room was not added to room list ...` (1078-1081).
  - Audit: `Failed`, with that error, no `writtenDirectoryObject`, no `membershipConfirmedPresent`, `alreadyInPlace` empty.
  - Job row: Partial, not "Outcome unknown".
  - `RecheckRefusal` stays null, because no ask was made.
- Partial is the right label: Set-Place and the time zone were written and the add was never sent, and the message says exactly that.
- The sentence does not claim the room is absent from the group, only that this row sent nothing. That matters for a re-run inside the sync window, which used to be a no-op success and is now this Partial when the locator fails.
- Because the preflight does not locate (excluded by the prompt), a locator that keeps failing makes every synced-list row Partial after its metadata is written. Each row says so, so it is not hidden half-written state.

**Preflight and add disagreeing**
- The preflight discards the on-prem membership answer (`var (memberError, _)`, line 4566) and uses only whether the read worked. No combination reports a write that was not made.
- If the controller already holds the room: no write, step "Already in ... (on-prem)", recorded as already in place.
- If the controller does not: it is written and read back on that same controller.
- If the controller cannot read the group or answers with another objectGUID: failed before anything is sent, and said as failed.

**Write outcomes (logic unchanged, now on one controller)**
- Lost answer or error, then read-back shows the room: success, with nothing recorded as written.
- Read-back cannot be made: not known (`Undetermined`, `WriteSent`).
- Read-back shows the room absent: failed.
- All "read back from" sentences and log lines name `controller` (4789-4814).

**Permission ask order**
- With permission withdrawn and no controller, the operator sees the no-controller sentence, not the permission refusal. Nothing is sent in either case, and earlier reads already surfaced their errors before the ask. Nothing is misreported.

## Tests (read, not run)
- **`NoWritableControllerOfTheGroupsDomain_...`** (`ExchangeAdminWeb.Tests\ConferenceRoomRoomListPreflightTests.cs` 974-1004) would fail without the fix: it requires exactly one locate, that locate to be the last AD call after Set-Place, one membership read in total, and the exact message.
- **`TheAddsMembershipRead_ItsWrite_AndItsReadBack_AllGoTo...`** (1009-1070) would fail on any call sent to the domain name or on a second locate. The "names another afterwards" case really does change the locator's answer mid-add.
- **`AJobsRoom_..._OrNotAtAll`** (`ConferenceRoomDirectoryAuditTests.cs` 257-297) and **`NoControllerLocatedForTheOnPremAdd_RefusesItBeforeItsAsk_AndSaysWhy`** (`ConferenceRoomRecheckBeforeWriteTests.cs` 310-325) pin the audit, job row, banner and mail. The second would fail if the locate moved after the ask.
- **The four changed expectations** hide no regression. The stand-in's default controller is `dc1.<domain>`, which differs from the domain name, so a call still sent to the domain name fails them.
- **Stand-in fidelity:**
  - It keeps one member list for every server, so replication disagreement cannot be modelled; only the `-Server` assertions guard it, and they exist.
  - It can answer an object with no host name, where the real cmdlet would throw. Both ends are covered.

## README
Lines 1712-1716 match the code, including the quoted reason string word for word. No Conference Rooms page help describes this add, so no in-app help was left behind.
