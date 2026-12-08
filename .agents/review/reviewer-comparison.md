# Reviewer comparison: cross-family (while it lasts) against blind same-family

Purpose (owner, 2026-11-12): measure what is lost when the only reviewers left are Claude models. Each range goes
to both reviewers with the same prompt and nothing else; the supervisor triages every finding against the code.
"Real" means confirmed by reading the code, not that it is fixed.

## Range 3977b896..3b67b92e - Delinea Platform slices 1 and 2 (author: Claude Fable 5.2)

Reviewers: agy / gemini-4-argon-high (cross-family), result `delinea-platform-codereview-gemini.result.txt`;
Claude Opus, blind, read-only (same-family), result in the session transcript. codex could not run (access ended).

| # | Finding | Severity claimed | Gemini | Claude blind | Triage |
|---|---|---|---|---|---|
| 1 | `ModuleConfigService` and `DelineaService` each decide "Platform or not" on their own, at different times, from reloadable settings; an edit to `appsettings.json` without a recycle can send old-vault IDs to the new vault (or the reverse) | MEDIUM, could be HIGH | no | yes | Real. `ModuleConfigService.cs:20` at start-up, `DelineaService.cs:74` on first use, lazy singleton |
| 2 | Admin Settings audit rows name the old-vault key when the Platform key was the one changed | MEDIUM/LOW | no | yes | Real. `AdminSettings.razor:1885`, `:1956` are constants |
| 3 | A token reply that is not JSON is logged as "secret N could not be read" | LOW | no | yes | Real (the new catch wraps the token call) |
| 4 | On a Platform instance `IsModuleConfigured` looks at the old key, so the "required fields not configured" notice is wrong both ways; refusal messages name `DelineaSecretId` | LOW | yes (the notice) | yes (the notice and the messages) | Real. `ModuleConfigService.cs:110-119` |
| 5 | Module version bumps inconsistent with the scope of the change | LOW | no | yes | Not a defect: the base bump covers the shared change; the six module bumps follow "a module whose own file changed" |
| - | `deploy.ps1` / installer ignore `-DelineaPlatformTokenUrl` on an upgrade without saying so | noted | no | yes | Real, minor; README documents it |

Tally for this range: real findings 4 (+1 minor). Gemini found 1 of them; Claude blind found all 4 and the minor
one, plus one non-defect. Nothing was found by Gemini alone. One range is not a trend.

## Earlier ranges (not a controlled comparison: one reviewer each)

- f362844b..390da741, Send As slice 1: codex found 2, both real (grantee could differ between the two sides;
  help text missing Group.Read.All). No second reviewer ran.

## Range 79f5bc36..755cee6f - Send As review repairs (author: Claude Fable 5.2)

Reviewers: agy / gemini-4-argon-high (cross-family, owner-launched), result
`sendas-repairs-codereview-gemini.result.txt`; Claude Opus blind general review (same-family); plus a Claude Opus
narrow pass over the whole Send As write path at 8b1aa6f0 (same-family; a different mandate, so not part of the
like-for-like tally).

| # | Finding | Severity claimed | Gemini | Claude blind | Triage |
|---|---|---|---|---|---|
| 1 | Full Access granted with Send As on a synced mailbox still names the typed grantee, and the pre-write check of that name was dropped | MEDIUM | no | yes | Real |
| 2 | Audit rows record the typed grantee, not the recipient written | LOW | no | yes | Real |
| 3 | A bound grantee that Exchange Online no longer holds is reported as "Exchange refused the mailbox GUID identity" (the refusal describer treats any `-Identity` GUID as the mailbox), and the test for that case never reaches it because the stand-in `Get-Recipient` invents a recipient | MEDIUM | yes | no | Real. `MailboxGuidIdentityRefusal.MailboxValues`, `ExchangeWriteHarness.cs` stand-in |

Like-for-like tally for this range: 3 real findings; Claude blind found 2, Gemini found 1, no overlap. The one
Gemini found alone is a misreported error text plus a vacuous test - found by reading the test harness, which the
Claude reviewer said it did not review in depth.

Narrow pass (Claude, own mandate): no path reports a half-done Send As as done; seven narrower gaps, six accepted
(deny entry counted as confirmed; inherited entry survives a removal unreported; a write that errored after
commit filed as failed; unread read-back filed Failed not Undetermined; CSV audit-write failure unreported; plus
finding 1 again), one turned into an owner ruling (who is mailed when only the cloud half applied).

## Running totals (like-for-like ranges only)

| Range | Real findings | Gemini | Claude blind | Gemini only | Claude only | Both |
|---|---|---|---|---|---|---|
| Delinea Platform | 4 | 1 | 4 | 0 | 3 | 1 |
| Send As repairs | 3 | 1 | 2 | 1 | 2 | 0 |
| Total | 7 | 2 | 6 | 1 | 5 | 1 |

## Phase 3 merges 65faf7e5, e664c1a0, 903adf6a, 32879c7e - same-family only (no agy run)

codereview Claude Opus (blind, read-only, same-family) over the four merge ranges, 2026-11-12: clean, no findings.
It read the tests it named; it did not read four test harness bodies (listed in its report) and it opened one
excluded record by accident (`archive/findings/psl-7.md`, about an earlier change) and said so. Notes, not findings:
`DefaultRunspaceTests` pins five of the moved factories, not all; `VerifySummaryTests` builds its expected time
with the invariant culture while the code uses the current one (would only matter on a host whose time separator
is not a colon). Not part of the like-for-like tally: no cross-family reviewer ran on these ranges.

## Phase 5 merges ed8304d2, 671b3118, 5c6788cf - same-family only (no agy run)

codereview Claude Opus (blind, read-only, same-family) over 7eb0b91f..5c6788cf, 2026-11-13: no CRITICAL or HIGH.
The comments-only claim holds (950 deleted lines in the catalog, all comment lines); every tripwire's allowed
count matches the source; nothing resolves a moved document by path. Findings, triaged by the supervisor:

- MEDIUM, real (banner case checked against `AdminSettings.razor`; the rest taken from the reviewer's quoted
  evidence): several tripwires match one exact spelling, so a reworded copy passes - a target-typed or fully
  qualified `new`, a lower-case `import-module`, a missing-ticket message written in markup, an `<InputText>`
  ticket box, a banner with a reversed ternary or an extra class (four such banners exist today, neither caught
  nor listed: Admin Settings, Exchange Online Config, DHCP Authorization, M365 Groups), `PowerShell.Create()`
  beside `InitialSessionState.CreateDefault`, an LDAP escaper that does not write `\5c`. The spec and the guide
  say the test fails any copy, and the guide's table has rows with no scan. To repair: widen each scan where it
  can be done without false hits, list what cannot be seen, and make both documents say what is covered.
- LOW: two tripwires with no allowed entry cannot tell when their scope matches no file. To repair with the above.
- LOW: the test's remark "comments are not read" is not true of HTML comments and comments inside markup blocks
  (can only fail loudly). To repair with the above.
- LOW: 543 references to moved plan paths remain in code comments, test messages and script comments (known,
  recorded at 5.3). To repair: its own records slice.
- LOW: the guide says every `GraphTokenClient` method has a `...WithStatusAsync` form; `PostAsync` has none.

Not reviewed by it: half of the guide's added lines; the seven-module re-check order beyond two pages; the moved
records themselves (excluded by the blind rule). Not part of the like-for-like tally.

## Hybrid slice 2, range 8bd56407..dfc3eecf (merged 767d77ef) - same-family only (no agy run)

Two Claude Opus passes, blind and read-only, 2026-11-13: the general pass and the narrow write-path pass
(misreported success, half-written state). No CRITICAL or HIGH from either. Triage by the supervisor:

- MEDIUM, real (both passes; `SecondSideOutcome` and `Settled` read by the supervisor): a grantee with no
  on-premises account whose Exchange Online write fails or is unknown gets "Send As was granted on-premises but
  NOT in Exchange Online ... The on-premises grant was left in place", though nothing was written on-premises
  (the on-premises side is NotNeeded, which counts as settled). Flags, audit rows and people mails are right;
  the page and the admin mail's error text are wrong. No test asserts the message.
- MEDIUM, real (general pass only; `Get-ADUser` filter read by the supervisor): a grantee Exchange Online does
  not hold is looked up on-premises with `Get-ADUser` in one domain, so an on-premises group, or a user in
  another domain of the forest, is refused with "neither Exchange Online nor the on-premises directory holds"
  and nothing is written - a change that went through before the range. Also weakens "exactly one account" to
  one domain (Invariant 7).
- LOW, taken as real from the quoted evidence: an on-premises side already in place is worded "was granted" and
  "confirmed" in the message and the follow-up mail; "(on-premises)" tag beside "on-premises: not needed"; a
  re-run after a half-applied grant mails the people again as if new; the cancel token is not checked before
  the first write on the cloud-only-grantee shortcut; "not in Exchange Online" rests on absence under four names,
  not an anchored identity; the confirmation note's sentence is no longer true for a grantee Exchange Online
  does not hold; the Exchange Online audit row's `writtenIdentity` is the mailbox ExchangeGuid while the write
  named the mail user's GUID; page tests are source pins.
- LOW, belongs to the D1 repair: no re-authorization immediately before the on-premises write; the range puts
  more lookups between the entry check and that write.

Overlap: the first MEDIUM, the cancel token, the four-names inference and the re-authorization gap were found by
both passes; the group refusal by the general pass only; the already-in-place wording and the repeat mail by the
narrow pass only. Not part of the like-for-like tally.

## Hybrid slice 3 merge a6256ab8 - same-family only (no agy run)

Two codereview passes, Claude Opus (blind, read-only, same-family) over 616be2a0..1039551f, 2026-11-16: a general
defect hunt and the narrow write-path pass. Neither found a CRITICAL, HIGH or MEDIUM. Both traced routing as
fail-closed, the counts as adding up, the on-premises rows as calling the single change's own writes and bindings,
and no mail telling a person of a right they do not have. LOW findings, triaged by the supervisor:

- LOW, real (read at `CalendarPermissionService` bulk loop; `LogCalendarPermission` returns a `JsonlWriteOutcome`
  that the loop throws away): a calendar CSV row whose audit record was not written is shown as a plain success;
  the single calendar change and the Mailbox CSV loop both say it. Older for cloud rows; the range extends it to
  on-premises rows. Found by both passes (the general pass as a possible throw, unconfirmed).
- LOW, real (`CalendarAccessRight` has no explicit values; `Enum.Parse` takes numeric text): a level typed as a
  number is written as the named level, or sent to Exchange as a number it refuses, while the audit row, the
  entry and the mail carry the typed text. Older. Found by both passes.
- LOW, not checked beyond the reviewer's quoted evidence: a CSV row whose outcome is unknown gets no unconfirmed
  alert to the admins, only the summary's "N failures" (older; joins the supervisor's item on the run's admin
  mail); a throw before an on-premises write is recorded as a generic `Bulk..._Error` row, not the single
  change's nothing-written record (older, fail-safe); a recipient with no validated mailbox is now refused in
  the "no mailbox was found" words rather than "no mailbox identity was validated" (new, still a refusal); the
  Calendar tests never show a later row WRITTEN after a failed on-premises row, and the page wiring is a source
  pin (new); the page note and README say "handled as the same single change would be" where the CSV run has
  no confirmation prompt, no per-row admin mail and no unconfirmed alert (new).
- Inherited, unconfirmed, not this range: a raw throw after a cloud bulk write is filed Failed, not
  Undetermined; an on-premises Send As removal that leaves an inherited entry mails "removed" (same on the
  single change).

All to repair in the one round with the slice 2 review items. Overlap: the calendar audit and the numeric level
by both passes; the rest by the general pass only. Not part of the like-for-like tally.

## Repair-round merge bce60b6a (slices 2 and 3 review repairs) - same-family only (no agy run)

Two codereview passes, Claude Opus (blind, read-only, same-family) over 0922840d..c7e5f062, 2026-11-16: a general
defect hunt and the narrow write-path pass. No CRITICAL or HIGH from either. Both traced every first-side by
second-side Send As combination, the pre-read's Deny and inherited-only handling, the LDAP escaping, the
`DOMAIN\name` domain filter and the CSV counts as sound. Findings, triaged by the supervisor:

- MEDIUM, real (`SendAsSide.Attempted` excludes Unchanged; read at `Models/SendAsSide.cs`): when an Exchange
  Online Send As write is sent and Exchange answers "nothing changed", that side's audit row says
  `mutationAttempted=false`, carries the mailbox GUID rather than the recipient the command named, and has no
  `writtenRecipient`/`writtenGrantee`. Page and mails are right. Narrow pass only.
- MEDIUM, real in mechanism, reach unconfirmed: "the grantee is not in Exchange Online" still rests on lookups
  under names (UPN, mail, account name). A grantee Exchange Online holds under other names has the Exchange
  Online side skipped as not needed and the change reported complete. An Invariant 7 concern (the safety rests
  on how accounts are named). Needs a lookup anchored to the object, not its names - design first. Narrow pass.
- MEDIUM in the general pass, LOW in the narrow, reach unconfirmed by both: a CSV row that throws after its
  write was sent is filed and mailed as FAILED, not UNCONFIRMED (the single change files such a throw
  Undetermined). Both passes; older, and already in section 5 from slice 3.
- LOW, real (read at the exclusion-list load in `PermissionValidator`): several rows for one identity now throw,
  and the exclusion-list load does not catch it, so one configured exclusion entry that Exchange answers with
  more than one recipient fails the whole protected-user list closed, app-wide. Before, the first row was
  taken. General pass only.
- LOW, live behaviour unverified: "no such recipient" now needs an error record about the identity asked; a
  not-found that arrives without one, or echoes the identity differently, reads as a failed lookup - grantee
  binding, Conference Rooms and the exclusion-list load would refuse. Fail-closed; dev check. General pass.
- LOW, not checked beyond quoted evidence: the pre-read can take an inherit-only explicit allow as "in place"
  (the read-back has the same blind spot); a removal's half-owed mail says the settled side "was already in
  place" where it was already absent; an oversized CSV's admin mail has no reason line; a succeeded CSV row
  whose audit row was not written is not named in the run mail; `DOMAIN\name` for a same-named account of
  another domain is refused as a self-grant, with a self-grant audit row (fail-closed; clause older); a pre-read
  that died with its session leads to a write filed Unknown; "row N" in the run mail counts data rows, not file
  lines.
- Out of range, noted by the narrow pass, unconfirmed: on a synced on-premises mailbox, Full Access for a
  grantee Exchange Online holds with no on-premises account names the grantee on-premises as typed.
- Observation: the on-premises-only path now accepts any SID-holding object (computers, service accounts,
  built-in groups); whether the self-grant expansion covers a primary group is unverified.

All to repair in a second round after hybrid slice 4; the anchored lookup gets a short design first. Overlap:
the CSV throw-after-write by both; the rest by one pass each. Not part of the like-for-like tally.

## Hybrid slice 4 merge 0b3d7bc3 (Conference Rooms room type) - same-family only (no agy run)

Two codereview passes, Claude Opus (blind, read-only, same-family) over 70accfd1..11be0873, 2026-11-16: a general
defect hunt and the narrow write-path pass. The narrow pass disclosed that a grep showed it two one-line matches
in `.agents/state.md` (one naming its first finding as known); it opened neither file. Both passes traced the
refusals as coming before any write, the AD write as bound to the validated object GUID and read back for the
value this run asked for, and a cloud-only room as opening nothing on-premises. Findings, triaged by the supervisor:

- HIGH (narrow pass), real, older and carried: on a room that is not synced, the Exchange Online `Set-Mailbox`
  that writes the room type tag and mail tip runs with `-ErrorAction SilentlyContinue` through
  `InvokeBestEffort`, which reads only the error stream; a suppressed error leaves none (the base's own
  `ErrorNotSurfaced` comment records it), so a refused write is a successful step and the room is reported
  "Configured as ...", bulk row Success, audit Success. The slice 4 agent reported the same, unfixed. Supervisor:
  mechanism read in `ExchangeServiceBase`; the call site taken from the two independent reports.
- MEDIUM (both passes): a synced room's mail tip is sent only to Exchange Online, where it is expected to be
  refused; every synced Video, Restricted or Executive apply then ends not-success and can never go green. If
  Exchange Online accepts it, a later sync may undo it. Live behaviour unconfirmed; the owner's dev check and
  ruling decide where the mail tip is written.
- MEDIUM (narrow): on a cloud-only room, a terminating failure after the tag step reports only the error; the
  message, status and audit do not say the tag and earlier steps were already written.
- MEDIUM (narrow) / LOW (general): status inverted - a synced row whose tag WAS written but an Exchange Online
  step failed softly is Failed (red), while one whose tag failed is Partial (amber); the tag is written
  on-premises even after soft Exchange Online failures, so it can name a configuration not fully in place.
- MEDIUM (general): README says the read-back is "from the same domain controller"; the write and the read-back
  each pass the domain's DNS name as `-Server`, so two controllers may answer and a write that landed can read
  back as not confirmed (fails safe; same on the older Room Finder path). README claim untrue as written.
- LOW: an Undetermined row counts as partial in bulk totals; the page's admin mail for "confirmed in place"
  drops the qualifier; a mail tip from a previous type is never cleared; one operation now writes two audit rows
  under one action; the sync interval "typically ~30 min" is stated in the message (older pattern); a synced
  room with no AD credential is now refused before the Exchange Online steps (deliberate, documented); no test
  of the page wiring, of a write-time refusal after a passing pre-check, or of a credential lookup that throws.

All to repair in a Conference Rooms round after the second permissions repair round. Overlap: the mail tip and
the inverted status by both; the HIGH by the narrow pass (and the author). Not part of the like-for-like tally.

## Second repair-round merge b1582384 - same-family only (no agy run)

Two codereview passes, Claude Opus (blind, read-only, same-family) over d6fb9993..955c8caa, 2026-11-16: a general
defect hunt (told the self-grant narrowing is security-sensitive) and the narrow write-path pass. No CRITICAL or
HIGH from either; no MEDIUM from the general pass. Both traced "Exchange Online not needed" as reached only on a
full, determinate answer; every caller of the typed ambiguous-recipient exception as still refusing; the
self-grant narrowing as refused by the directory half under every spelling tried; no new credential use.
Findings, triaged by the supervisor (none re-read in code beyond the reviewers' quotes):

- MEDIUM (narrow), unconfirmed, older in kind: a synced security group that is not mail-enabled has no
  Exchange Online recipient, so its Send As is on-premises only and reported complete. Correct only if Exchange
  Online cannot name such a group as a Send As trustee - a dev check, not a code change on a guess.
- LOW (both): a throw after the write stage of a CSV row whose result was a refusal says "the change was
  written" and UNCONFIRMED; near unreachable (every record write there is guarded).
- LOW (general), real, older: Full Access ALONE for a grantee with no on-premises account on a synced
  on-premises mailbox is still written for the name as typed, while the combined change is now refused for that
  very reason, and README says the typed name is never handed to on-premises Exchange.
- LOW (general), unconfirmed: the self-grant string pre-check no longer refuses `X\name` for a domain spelling
  the forest does not match (trailing dot, alias suffix, external trust); the refusal then rests on the
  directory half. No exploit found.
- LOW (general), policy: the protected-user list failure names the ambiguous entry to any operator. Owner asked
  2026-11-16 whether that list is confidential.
- LOW (narrow): an Exchange Online side that ends Unknown through the outer catch carries no recipient or
  grantee, so its Undetermined audit row names the mailbox, not the recipient the command named.

To repair in a small third round (Full Access alone bound or refused; the pre-check refusing a domain the
forest does not hold; the Unknown side carrying what was sent; the after-write wording). Not part of the
like-for-like tally.

## Conference Rooms repair-round merge 7601bd71 - same-family only (no agy run)

Two codereview passes, Claude Opus (blind, read-only, same-family) over b1582384..c1825d44, 2026-11-16: a general
defect hunt and the narrow write-path pass. No CRITICAL or HIGH from either. Both traced the ledger's ordering as
sound for writes that returned, "Configured as ..." as reached only when no step failed, the withheld tag and
its audit row as agreeing, and the one located controller as taking the pre-check, the write and the read-back
with no fallback to the domain name. Findings, triaged by the supervisor (taken from the reviewers' quoted
code; none re-read):

- MEDIUM (narrow): an Exchange Online write whose send threw (timeout, dropped session) stays pending and is
  listed "Not written", or the apply "Failed", when its outcome is unknown; `InvokeBestEffort` swallows
  transport throws and its callers settle the write as refused. The Exchange Online side has no Unknown state.
- MEDIUM (general): on a room that is not synced, a type with no mail tip now clears ANY tip, a hand-written
  one included, with no old value in the audit, no word in the result and a blank preview column. A consequence
  of the supervisor's brief ("clear it in the same write"); to be narrowed to tips the module's own types set.
- LOW: the clear bundled into the tag write can fail the tag; "Not written" can name a clear that would not
  have been sent; `Add-MailboxFolderPermission` swallowed then reported not written; an interrupted job's
  completion mail drops the unknown count (both passes); the locator has no rediscovery and trusts `-Writable`
  without the RootDSE check the AD Attribute Editor precedent makes; Room Finder's unreadable read-back is a
  plain Partial though README says it goes the room type's way; a credential lookup that throws is a plain
  failure, not a refusal; test gaps (the `HostName` collection branch, partial removal, partial permission
  count); the page note is silent on the mail tip and the withheld tag.
- Unconfirmed, older, a possible environment-neutrality defect: the pre-check's first AD read passes no
  `-Server`, so a room account in another domain of the forest may be refused before the locator is reached.

All sent to the agent already working in the module (`cr2`, the synced mail tip through on-premises Exchange).
Overlap: the interrupted-job count by both. Not part of the like-for-like tally.

## Message Trace timing-test merge 5339f889 - same-family only (no agy run)

codereview Claude Opus (blind, read-only, same-family) over a785b652..8c0393d4, 2026-11-16, one general pass (no
write path): no CRITICAL, HIGH or MEDIUM. Both diagnoses confirmed as test-side races (the old poll matched the
operation-trace line written before the audit row; a handler whose only await was a connect that could finish
first); no product race hidden; no test deleted, skipped or weakened; the repaired tests still fail for the
reason they exist; `StartupCompletions` adds no wait to start-up and surfaces no new exception. LOW, triaged by
the supervisor from the quoted code: the new property's doc overstates it when `InitializeAsync` runs twice;
older and outside the range - `EmailSelectedDetails` ("Export details as a job") has no busy guard and clears
`detailActionBusy` in its finally, so a stale click during a download lets a second download run beside the
first (duplicate reads, nothing misfiled); stale "no handle to await" comments in `BulkJobServiceTests`;
`MigrationSubmittedValueTests` has the same held-await shape, unlikely to bite. Queued as a small follow-up
with the sweep of the other `*SubmittedValue*` / `*BusyGuard*` test files. Not part of the like-for-like tally.

## Hybrid slice 7 merge 6de95b05 (Emergency Disable) - same-family only (no agy run)

Two codereview passes, Claude Opus (blind, read-only, same-family) over a785b652..20a9a1ed, 2026-11-16: a general
defect hunt and the narrow write-path pass. No CRITICAL or HIGH from either. Both found the new write's guards
on a par with the disable's (authorization re-check before the service call, ticket, protected-principal check
failing closed, the module's own Graph client, busy guard, values copied before the yield), the cloud-state
read failing closed, "owed" recorded only after a successful on-premises disable with no exception able to skip
the record, and the generalised dispatch dropping no recipient. Findings, triaged by the supervisor from the
reviewers' quoted code:

- MEDIUM (both passes), real, the supervisor's own design gap: when the disable's first revoke fails, the owed
  record and the page send the operator to "Sign out again", which refuses until the cloud shows the account
  disabled; the sessions that existed before the disable are never ended. New rule sent to the agent: revoke
  at once when the account is disabled on-premises though the cloud still shows it enabled (still owed after
  the sync); refuse only when the account is not disabled anywhere or a state cannot be read.
- MEDIUM (narrow) / LOW (general): the disable's own notice and audit row say SUCCESS for a run the page calls
  not complete; a failed owed follow-up mail leaves only a log warning.
- LOW: `secondSignOutDone` not reset by a new disable (both); a revoke that timed out after sending is filed
  Failed, not unknown; refusals with no audit row (authorization denied, missing ticket, a throwing protection
  check) against README's "every run is audited"; the confirm-card control lacks a confirmation; the checkbox
  still promises an immediate lockout; a missing sync flag is read as cloud-only, so an owed sign-out can be
  missed; the Graph read and revoke address the UPN string, not an object bound to the on-premises account
  (older; unconfirmed reach); the owed decision uses a cloud read taken before the on-premises disable; the
  window sentence states sign-in remains possible as fact; a second sign-out's notification gap reuses the
  disable's gap action; test gaps.

All sent back to the slice's agent (resumed, same branch). Overlap: the first MEDIUM, the stale done flag, the
gap-row ambiguity and the missing audit rows by both. Not part of the like-for-like tally.

## Deploy pre-mirror backup, branch `fix/deploy-premirror-backup` at e3d46893 - reviewed BEFORE merge, same-family only

Two codereview passes, Claude Opus (blind, read-only, same-family) over 1709262f..e3d46893, 2026-11-16, run on the
branch before merging because the range changes the prod promotion script: a general defect hunt and the narrow
pass on misreported outcomes. NOT MERGED. The narrow pass found one HIGH; the general pass found none (it rated
the fresh-install case MEDIUM and did not find the re-run case). Both found every `/MIR` the right way round
with its exclusions, every exit code checked, no manifest or success line reachable after a failed mirror, the
installer unchanged, the scripts ASCII and 5.1-compatible, and nothing that makes the promotion less safe than
it was. Findings, triaged by the supervisor from the reviewers' quoted code:

- HIGH (narrow), a regression: the backup is taken of whatever the publish folder holds. After a failed deploy
  that could not roll back (or was interrupted), a re-run copies the MIX as if it were the previous build;
  a second failed mirror restores the mix, reads it back equal, STARTS the pool over it and says "the site runs
  the build it ran before this deploy". Before the range a second failure left the pool stopped. The mixed copy
  is also kept by retention.
- MEDIUM (both), a regression: in the fresh-install / re-point branch a rolled-back mirror starts the pool on
  leftover binaries in the new folder and says the site runs the build it ran before.
- LOW: the read-back walks `logs\` and `config\` and can fail a correct restore; the verdict says the copy "is
  still at" a path that does not exist; a relative `-BackupRoot` acts on two folders; the drive-root refusal is
  bypassed by trimming; dev and prod backups are kept apart only by folder names; an interrupted backup leaves
  a partial folder under a valid name; the plan does not predict an uncreatable backup root; robocopy exit
  codes below 8 are trusted on the forward mirrors and the promotion's rollback (older); a failed sweep fails a
  completed promotion (older); the promotion checks the backup location against prod only (older); its rollback
  copies a config database backup into the prod folder (older, unconfirmed); free-space edge cases; test gaps.

All sent back to the agent (D1-D15), resumed on the same branch; the branch is re-reviewed before it merges.
Not part of the like-for-like tally.

## Hybrid slice 6 merge 7dd04d11 (Migration) - same-family only (no agy run)

Two codereview passes, Claude Opus (blind, read-only, same-family) over a785b652..cfd99294, 2026-11-16: a general
defect hunt and the narrow write-path pass. Both found the in-place generalisation of the Send As reading
behaviour-identical for Mailbox Permissions, every create / start / auto-complete combination mapped correctly
(no step sent after a failure, Partial only when a batch exists), counts and exclusions right, re-authorization,
ticket and protection unchanged in place. Findings, triaged by the supervisor from the reviewers' quoted code:

- HIGH (general), real, from the supervisor's brief ("inherited ... entries are not shown as holders"): the
  holders list keeps only own allows, so a group granted Send As on the container holding the mailboxes is not
  listed and the check says "No one holds Send As" though that holder can send today and loses it at the move.
- MEDIUM (narrow), APP-WIDE: `OutcomeUnknown` / `IsConnectionError` tell a lost answer from a refusal by words
  in the error text; in REST mode a timeout without those words is a refusal, so a batch that may exist is a
  plain failure (and a refusal that carries the words is Undetermined - general pass, LOW). Its own shared fix.
- MEDIUM (general): a cancellation-type exception from the Send As read escapes, turning the mailbox
  Undetermined and failing a whole bulk file; each eligible move to Exchange Online opens a second on-premises
  session (double time, and the two-slot on-premises throttle held twice as long).
- MEDIUM (narrow) / LOW (general): an unknown create does not say auto-start and auto-complete were not sent.
- LOW: well-known principals recognised by English names (Invariant 7; real grants to built-in groups
  dropped); an allow beside a Deny lists the trustee; full-control entries not listed (unconfirmed); remoted
  rows read through `Unwrap` may lose the trustee or the inheritance type (unconfirmed); groups not marked;
  `Get-RecipientPermission` without `-ResultSize`; records show requested options as applied; a partial
  result drops Exchange's secondary error lines; nothing stops a resubmit after an unknown outcome; a create
  that throws before any write leaves no audit row or mail (older); test gaps.

Sent back to the slice's agent (F1-F14), resumed on the same branch; the shared lost-answer rule is queued
separately. Overlap: the unknown-create message and the words rule by both. Not part of the like-for-like tally.

## Hybrid slice 5 merge e23c9d06 (Out of Office) - same-family only (no agy run)

Two codereview passes, Claude Opus (blind, read-only, same-family) over a785b652..e35a0ec8, 2026-11-16: a general
defect hunt and the narrow write-path pass. No CRITICAL or HIGH from either. Both found no path that reports a
refused, unsent or unknown write as a success; the owner mailed only on success; "Nothing was written" never
said after a send; the location read, previous-state read, write and read-back all on the validated GUID on
the side the location read found; nothing read on-premises before the ticket, protection and authorization
checks pass; the credential the module's own, with no fallback; the moved base helpers byte-identical for their
existing callers. The Constitution does not require a separate on-premises permission (general pass). Findings,
triaged by the supervisor from the reviewers' quoted code:

- MEDIUM (both): the read-back's message comparison decodes entities and then strips `<[^>]+>`, so a message
  with a lone "<" compares different and an applied write is filed Failed, the owner never told.
- MEDIUM (narrow) / LOW (general): a read-back that differs after Exchange accepted the write is filed Failed,
  which elsewhere means nothing was written, while the auto-reply is already on.
- LOW: the write-that-throws row carries `writtenIdentity` and no `mutationAttempted:false` for a change never
  sent (both); a cloud write whose session breaks after sending is plain Failed (older); the comparison is also
  too loose (all white space and markup removed; a markup-only message equals an empty body); a missing
  `AutoReplyState` defaults to Disabled and can confirm a Disable; a blank External box leaves the old external
  message live and the external audience is never set or compared (older); the authorization re-check now sits
  minutes before the write (three on-premises sessions follow it); the owner's notice goes to the typed string,
  and a new test pins that (older); zone-less schedule times would make every on-premises schedule
  Undetermined (unconfirmed, a dev check); README silent on one refusal; test gaps.

Sent back to the slice's agent (O1-O11), resumed on the same branch. Overlap: the lone "<", the Failed filing
of a differing read-back and the write-that-throws row by both. Not part of the like-for-like tally.

## Re-check-before-the-write merge 6862b375 (first batch) - same-family only (no agy run)

Two codereview passes, Claude Opus (blind, read-only, same-family) over 1709262f..5e42be17, 2026-11-16: a general
defect hunt and the narrow write-path pass. No CRITICAL or HIGH from either. Both found no production path in
the six places that writes without the new check, no always-allow delegate outside tests, no answer inverted,
ignored or cached; a null, throwing or cancelled delegate refuses; the AD save's halves close the session and
release the throttle on every exit; refusals recorded and shown as refusals with nothing sent. Findings,
triaged by the supervisor from the reviewers' quoted code:

- MEDIUM (general): the Event Log undo's re-check asks only the Event Log's own permissions - the AD Attribute
  Editor's permission, enablement and the attribute's level are decided once before minutes of waits; the
  forward save's level and servicer grants likewise; Intune's Entra removal checks a principal captured before
  the Intune write's awaits; "immediately before" is not met inside the services of Blocked Senders (a pool
  borrow of up to two minutes and a connect after the last ask), Risky Users, Intune and each MFA delete (vault
  and token fetches after the ask); the spec and guide now claim only three modules differ, which is false
  (Cloud Password Reset and Group Management also do; more unverified).
- MEDIUM (narrow) / LOW (general), older: an MFA reset that throws after some deletes loses the removed count.
- LOW: "Not removed" mixes never-attempted, refused, already-gone and unknown; same-type methods
  indistinguishable; a second ask that throws on three pages is filed and mailed as a failed action; the undo
  refusal writes a row under the editor's category; MFA authorization refusal rows lack `refusedAt` /
  `mutationAttempted`; the delegate has no time bound while a throttle slot is held; a transient store read
  denies mid-reset indistinguishably; README's "in one operation"; no test proves the operator is read afresh,
  and the tripwire reads page text only.

Sent back to the batch's agent (K1-K15), resumed on the same branch, with a read-only survey of every mutating
module's last ask as the second batch's work list. Overlap: the MFA throw mid-loop, the "Not removed" grouping
and the throwing second ask by both. Not part of the like-for-like tally.

## Third permissions round merge ec08796f - same-family only (no agy run)

Two codereview passes, Claude Opus (blind, read-only, same-family) over 1709262f..6f860029, 2026-11-16: a general
defect hunt (told the self-grant check is security-sensitive) and the narrow write-path pass. No CRITICAL or
HIGH from either. The narrow pass found no reachable path that misreports a write: every refusal of a Full
Access-only change returns before a credential or session, the unknown Exchange Online side carries what its
command named, every row adds one entry and one count. Findings, triaged by the supervisor from the reviewers'
quoted code:

- MEDIUM (general), security: the new self-grant pre-check can be skipped - its string gate does not trim
  where the directory parser does (`corp\ jdoe`, or a trailing space in an untrimmed CSV cell), it compares
  with the logon string rather than the account's real sAMAccountName, and a group the operator belongs to
  under an unresolved domain is not covered. It bites on writes that hand the typed string to Exchange.
- MEDIUM (general): Full Access alone on a synced on-premises mailbox can no longer be removed for a grantee
  the host-forest lookup cannot find (an orphaned SID entry of a deleted account, a trusted-forest principal).
- LOW (both): a written change followed by a later throw is a red failure on a single change and a SUCCESS row
  in a CSV run - the write was made, so the CSV is the truthful one; both stay silent about the notices
  skipped. The whole path needs the record guard's own logger to throw (latent).
- LOW: the Full Access row does not name the bound account; the confirmation note exceeds 350 characters for
  a long target and its test measures source text; the "audit row" note and NOT RECORDED flag in the CSV
  catches can refer to the wrong record; one directory refusal no longer exercised by a test; a namesake grant
  from an operator with no on-premises account is refused (not reachable today).

Sent back to the round's agent (V1-V8), resumed on the same branch, with the root cause named: the write must
name the object the self-grant check examined on every path. Not part of the like-for-like tally.

## Deploy pre-mirror backup, branch at 11202f59 - second pre-merge review, same-family only

Two codereview passes, Claude Opus (blind, read-only, same-family) over 1709262f..11202f59, 2026-11-16: a general
defect hunt and a narrow pass told to trace SEQUENCES of runs. Still NOT MERGED. Both: the dev deploy is clean of
the earlier HIGH (no path restarts the pool over a mix under a "previous build" verdict); no `Remove-Item`,
sweep, restore or `/MIR` can act on a folder other than the publish folder or the backup it names; scripts
ASCII and 5.1-compatible; tests stay in `TestDrive:`. Findings, triaged by the supervisor from the quoted code:

- HIGH (narrow) / MEDIUM (general), older, deliberate and tested, no owner ruling found: the PROMOTION starts
  prod after a rollback that failed or did not read back equal, and the verdict does not say prod is running
  on that folder. Put to the owner 2026-11-16 (leave stopped, recommended, or start as today); held.
- HIGH (narrow): the earlier dev defect's class on prod - the promotion backs up whatever prod holds as a
  good copy, never reads prod's pool state, treats an already-stopped pool as one it stopped; a re-run after a
  failed promotion restores the mix, starts prod and says it was restored from backup.
- MEDIUM: the promotion never reads dev's incomplete-mirror record, so a dev mix can be promoted and read
  back "equal" (both); a record that cannot be written is handled as a failed mirror, restoring over an
  untouched folder and, when that fails too, leaving an intact build down under a "may hold a mix" verdict
  (both); after a failed re-point the "re-run" advice can take an old `appsettings.json` in the new folder as
  the site's own and open another config database (narrow); no lock against two runs at once (both).
- LOW: a record outliving a verified mirror tells the operator to restore an older backup over a complete
  build; folder identity is lexical (8.3 names, junctions); the record is looked for only under the run's own
  backup root and an unreachable root reads as no records; a restore is checked against the backup as it is
  now, not against its record; the refusal can loop when a backup's record was deleted; plan gaps; the
  ACL-based prediction can be wrong; the printed robocopy commands hide the summary they tell the operator to
  read; an unreadable record of another folder breaks record removal; a 32-bit hash in the record name; exact
  file times fail on coarse file systems.

Sent back to the agent (P1-P17; P0 held for the owner), resumed on the same branch; a third review before any
merge. Not part of the like-for-like tally.

## Lost-answer rule merge c110ca19 - same-family only (no agy run)

Two codereview passes, Claude Opus (blind, read-only, same-family) over 47885fe6..2d90126f plus 8e8e0797,
2026-11-16: a general defect hunt and the narrow write-path pass. Both: no stale reading (every caller reads a
tracker made for that one command); the pool is unchanged and never re-sends after a lost answer; the shared
helpers behave as before for modules that do not ask the question; the calendar Set -> Add fallback never
follows a typed lost answer. Findings, triaged by the supervisor from the quoted code:

- HIGH (general, unconfirmed shape) / MEDIUM (narrow): the evidence for "Exchange answered" is the response
  envelope (an error id carrying Server= / RequestId= / TimeStamp= / FailureCategory=, or any id beginning
  with a bracket), which a 5xx after the back end committed, a proxy timeout or a throttling answer would
  also carry - read Answered, reported Failed, the operator repeats the write. It also now overrides the
  dead-session words. Invariant 7: an environment fact is verified or the code fails closed; this fails
  toward "refused".
- MEDIUM (both, confirmed by reading): Send As in Exchange Online judges an undecided error by ONE immediate
  read-back; a committed grant that lags reads absent and is filed Failed (on a synced mailbox the on-premises
  half is then skipped and nobody is told).
- MEDIUM (both, unconfirmed shape): on-premises, any `RemoteException` / `RemotingErrorRecord` is a refusal
  and the words fallback is gone, so on-premises Exchange reporting its own downstream timeout is Failed.
- LOW: the pre-flight words outrank a lost answer's structure (a write with `allowRetry: true` could be
  re-sent); a failure before the send, or a file-load exception, read as a lost answer; Migration's wording
  says no answer was received and then quotes one; the test stand-ins do not match production shapes (the
  rule is tested against itself); README inconsistencies.

Sent back to the agent (A1-A8), resumed on the same branch. The dev check for this rule (provoke a refusal,
a timeout and an on-premises refusal; see how each is reported) is required before prod. Not part of the
like-for-like tally.

## Message Analysis permission split merge c0b897c4 - same-family only (no agy run)

codereview Claude Opus (blind, read-only, same-family) over 3e0f11c9..37be77ca, 2026-11-16, one pass told the
range is an authorization boundary: no CRITICAL or HIGH. No path lets an operator holding only the module
permission read, show, export or queue trace data; the granular policy requires the main permission and
module enablement; unknown policy names throw; jobs are refused for every snapshot state that should be;
other modules' snapshots serialise and behave as before. MEDIUM: no base app version bump in the range (the
supervisor's at merge - done, 2.37.16). LOW, queued as a Message Analysis follow-up slice: the refusal audit
call on the main page is unguarded (a failing audit store ends the circuit); "This did not finish." in the
status bar on every refusal; `RunTrace` reads its search values after the check's await; successful Export CSV
and reports views write no audit row though the Constitution says all reads audit (older); a job refusal's
row lacks `refusedAt`; the Denied text names Trace Search whatever the cause; jobs in flight at deploy are
refused with no mail; a header-only operator still triggers the directory lookup and sees "Notifications will
go to ..."; two-sentence permission descriptions; README's Background Jobs section does not mention
job-required granulars; the drawing conditions are source assertions; an error is logged on every page open
until Trace Search has a group. Not part of the like-for-like tally.

## Hybrid slice 6 repair-round merge 02a6d2a0 - same-family only (no agy run)

codereview Claude Opus (blind, read-only, same-family) over the branch's 18 own commits in db91238f..e8912699,
2026-11-16, one pass (the round fixed a HIGH and changed reading pieces Mailbox Permissions shares): no CRITICAL
or HIGH. Mailbox Permissions regression check: every changed helper compared row shape by row shape - the
read-back changes only toward the right answer (a remoted child-only inheritance no longer applies; a remoted
Deny now reads Deny; remoted extended-right items now read by name); no shape gains a false allow or loses a
real one. The shared on-premises session: no leak, no effect on sizes or verdicts. Findings, triaged by the
supervisor from the quoted code:

- MEDIUM, from the supervisor's repair instruction: any Deny, inherited or not, drops the trustee from the
  holders list, though an explicit allow beats an inherited Deny - "deny on the container, allow the exception
  on the mailbox" gives a false "no one". Mailbox Permissions' own `SendAsReading.Grants` has the same order
  blindness (an explicit grant beside an inherited Deny is reported not confirmed when it works) - older, the
  safe direction, a finding for its own slice.
- LOW: merging a trustee's entries loses the "(inherited)" mark; "no one is granted by name" stated on an
  incomplete list; the bulk mail says "not as requested" for an undetermined create; a throw after a write may
  have been sent shows a plain failure on the page while the record is Undetermined (believed unreachable);
  the Send As read runs and is waited on for mailboxes then found ineligible; the page note overclaims; the
  full-control sentence on nearly every on-premises mailbox (put to the owner); no Mailbox Permissions version
  bump for the changed reading.
- Unverified assumptions about real `Get-ADPermission` / `Get-RecipientPermission` output, listed for the dev
  check (eight).

Sent back to the agent (G1-G7; G8 held for the owner). This second repair round closes on guard proofs and is
not re-reviewed. Not part of the like-for-like tally.

## Hybrid slice 7 repair round, branch at b095b213 - reviewed BEFORE merge, same-family only

codereview Claude Opus (blind, read-only, same-family) over the branch's 15 own commits in 6de95b05..b095b213,
2026-11-16, one pass told to weigh failing to act as well as acting wrongly. NOT MERGED (trial merge passed:
10459 xUnit on master before the Conference Rooms merge). No CRITICAL: every cloud write goes to the id that
was bound, and an empty identifier never equals an empty one. Findings, triaged by the supervisor:

- HIGH, a regression of the round's own binding (E9): the whole disable is refused before the on-premises
  write when the cloud object cannot be bound by on-premises SID - an out-of-scope on-premises account with a
  separately created same-named cloud account, a synced object reported with no SID, a SID of another object;
  the code at 6de95b05 disabled these, and no other module can (`userAccountControl` is denied in the AD
  Attribute Editor). Older and the same class: a definite 404 (no cloud account at all - on-premises-only and
  service accounts) refuses the whole disable; a Graph 429/5xx on the first read does too (put to the owner).
- HIGH: after a disable with the lockdown-OU move, "Sign out again" reads the on-premises state by the old
  distinguished name and is refused on every retry, in the case the run says to sign out now.
- MEDIUM: with the cloud showing disabled, "Sign out again" reports done without reading the on-premises
  state; an account re-enabled on-premises before the sync comes back at the next sync.
- LOW: an unknown revoke plus another failed step mails an amber notice with no FAILED; the owed read comes
  after the revoke; the texts overclaim what a revoke ends and contradict the window sentence; revoke outcome
  classes (a pre-send failure filed as sent, a 5xx filed Refused); a 404 by name read as "no sign-out owed";
  a cloud-only enabled account told "disable it first" though the module cannot; the notice outcome set before
  the owed row; stale page note; a throwing protection check leaves no row (older); tests hide the HIGH.

Sent back to the agent (H1, H1b, H1c, H2, M1, L1-L10; the unreadable-cloud case held for the owner), resumed on
the same branch; the branch is reviewed again before it merges. Not part of the like-for-like tally.

## Conference Rooms mail tip merge f1e971d4 - same-family only (no agy run)

Two codereview passes, Claude Opus (blind, read-only, same-family) over the branch's 19 own commits in
1dcf9ac6..f7bebb97, 2026-11-16: a general defect hunt and the narrow write-path pass. No CRITICAL. Both: no
write goes to the wrong recipient or object, none to a global catalog, nothing on-premises for a room that is
not synced; the ledger never lists a refused, undecided or unsent write as written; every unanswered write
stops the apply; the controller is replaced only before any write; credential isolation holds; no injection;
bulk counts come from stored rows. Findings, triaged by the supervisor from the quoted code:

- HIGH (general, rests on an unverified shape): the permission step now sends `Add-MailboxFolderPermission
  -ErrorAction Stop` first and lets its answer decide; `Anonymous` and `Default` always exist, so the Add is
  refused on EVERY apply, and if that refusal is not recognised as answered every Room Type apply stops
  Undetermined at "Permission: Anonymous" with earlier steps written. Calendar Permissions sends the Set first
  and does not depend on the marks. ON MASTER NOW; repair sent.
- MEDIUM (general): every synced apply is refused whole when on-premises Exchange is unset, unreachable or
  holds no recipient, even with no mail tip to write - the tag used to be written through AD; a tip a type
  set under an earlier setting is never cleared and the result says "not one a room type sets"; a room
  account in another domain is probably refused by the on-premises Exchange lookup's scope, with wrong advice
  (unconfirmed).
- MEDIUM (narrow): the on-premises mail tip write and read-back name no controller, so an accepted write can
  read back old and be filed "NOT written" rather than unknown (unconfirmed); administrator notices say FAILED
  for Partial and Undetermined outcomes (Undetermined-as-FAILED is new).
- LOW: the audit row's old/new tip values come from the plan whatever the outcome; a tip set on a room that
  held none is not recorded; the main row can contradict itself about the written directory object; a clear's
  read-back cannot tell no tip from tip not reported; an apply that is complete can stop as Partial; a Room
  Finder row stopped at City/State/Country does not say what was skipped; the Add's own refusal reason is
  dropped; the global-catalog fallback runs on any failure; the preview plans an unread sync state as not
  synced; translated tips may survive a clear (unconfirmed); two tests assert on source text; a list of
  unverified Exchange/AD shapes for the dev check.

Sent back to the agent (R1-R13), resumed in a new worktree (`cr3`); the notice labels wait for the shared mail
shape another branch adds. Not part of the like-for-like tally. Repairs merged bef471c5 (2026-11-17); one blind
review of the repair commits dispatched, because the round fixes a HIGH - its result gets its own section.

## Lost-answer repair-round merge d946a51e - same-family only (no agy run)

codereview Claude Opus (blind, read-only, same-family) over the branch's own commits in 8e8e0797..06ee78a8,
2026-11-17, one pass: no CRITICAL. It took as its premise the one Exchange Online refusal shape recorded from
production (a rethrown RuntimeException, category NotSpecified, reason "Exception", an id of response ids and
no type), which the tightened rule now reads Undecided. Findings, triaged by the supervisor from the quoted code:

- HIGH, ON MASTER until repaired, confirmed by two independent passes (this one and the Conference Rooms
  review): the Conference Rooms room-type apply sends `Add-MailboxFolderPermission` first; Anonymous and
  Default always exist; the Add's refusal reads Undecided; the apply stops at the first permission on every
  run (a CEO conversion has by then removed the other editors). The tests pass only because the refusal
  stand-ins were given `-Category InvalidArgument`, which production has never been seen to carry.
- MEDIUM: a Migration create refused for a name that already exists is "could not be confirmed" and tells the
  operator the batch listed under that name "is the batch that was asked for" - it is somebody else's;
  "from the far end" is read from records the module's own proxy builds, so a local post-response failure
  may pass as a refusal (unconfirmed); refusal marks are not tied to the write's own target, so a later step
  of a multi-effect cmdlet failing can file a committed change as Failed (unconfirmed); Send As's ANSWERED
  refusal path is still judged by one immediate read; nothing in the module suites drives the recorded shape.
- LOW: the calendar Set -> Add fallback reads dead-session words in text that quotes the grantee, so a
  grantee named with "session" or "connection" never gets an Add; the pool's retry is withheld for a READ
  when a transport type appears in a pre-flight failure; stream records skip the throw-statement guard; a
  stale pre-flight flag makes an undecided failure "known" (latent); a Send As confirmed by read-back drops
  the error and mails an already-present state as new; four seconds of read-backs on every undecided Send As
  error; README overstates in three places; the language-mode refusal is still matched by words.

Sent to three agents: the lost-answer agent (B1-B10, new worktree `lost2`, including tests of every module's
ordinary flows under the recorded shape - the rule "no normal path may depend on a refusal being recognised"),
the Migration agent (the name collision, G9), the Conference Rooms agent (R1 sharpened). Not part of the
like-for-like tally.

## Deploy pre-mirror backup, branch at 92c52f8a - third pre-merge review, same-family only

Two codereview passes, Claude Opus (blind, read-only, same-family), 2026-11-17: a general defect hunt over
11202f59..92c52f8a and a narrow pass tracing sequences of runs. Still NOT MERGED. Both: the dev deploy handles
every interruption, crash point and record state traced; no delete, sweep, restore or mirror can act on the
wrong folder on one host; the first dev deploy and first promotion after the merge are not blocked on a host
with only old-style state; 5.1 and ASCII clean. Findings, triaged by the supervisor from the quoted code:

- SAFETY OF THE TEST SUITE (general pass, listed under tests; raised to the first item by the supervisor): a
  Pester test creates a junction to the DRIVE ROOT inside `TestDrive:` and relies on `rmdir` in a `finally`;
  a failed removal followed by a recursive cleanup that follows junctions (Windows PowerShell 5.1 does) would
  recurse into the drive root of the production host. No incident occurred. The agent is told to fix this
  before any further Pester run and to report any junction left on disk.
- HIGH (narrow; the general pass has it LOW, unconfirmed): Ctrl+C during a promotion's mirror skips `catch`
  and `trap`, the restart decision reads "no failure recorded" as Complete and STARTS prod on a partial
  mirror, bypassing the held rule. The dev deploy keys on proof of success and gets it right.
- MEDIUM: a re-run with another backup root after a failed rollback records the mix as known-good (narrow);
  a pool left stopped may be started again by IIS at boot if `autoStart` stays true (narrow, unconfirmed);
  on a backup root shared by several hosts one host takes another's records, backups and locks as its own
  (general).
- LOW: the `trap` runs before the module is imported and replaces the real error; a Ctrl+C run keeps the lock
  until its console closes; a backup the re-run will reject is still offered as the way back (a loop); an
  unreadable pool state is said as "was not running" and a pool the run stopped is left down; several message
  and ordering items; a warning about unrecorded older backups on every run.

Sent back to the agent as round 4 (Z, Q1-Q18; P0 still held for the owner). Not part of the like-for-like tally.

## Conference Rooms repairs, third round, merge bef471c5 - same-family only (no agy run)

codereview Claude Opus (blind, read-only, same-family) over the branch's own commits in 4bf069c0..e6268208,
2026-11-17, one pass (the round fixed a HIGH): no CRITICAL. Checked and found sound: the shared members made
internal change nothing for Calendar Permissions; the `AddOnPremRead` overload passes values only as arguments;
"synced" for a list is Exchange Online's own flag and an unread flag is refused; the mail tip outcome and the
audit's `mailTipChange` agree with what was sent and read back; the global-catalog fallback runs only on a
definite not-found; the page note is within its limit. Findings, triaged by the supervisor from the quoted code:

- HIGH (confirmed in the code; the common case is closed, an edge is not): a FIRST grant (a group with no entry
  yet - a new room, every group after a removal, the CEO group on every CEO apply) proceeds from the Set to the
  Add only when Exchange's own sentence ("no existing permission entry") is recognised, and the recogniser
  refuses its own reading when the failure's text carries the words "session", "connection" or "runspace" -
  which the sentence does when the GRANTEE's name carries them ("Training Session Bookers"). Then the Set is
  read as unanswered, the read-back meets the same sentence, and the apply stops Undetermined on every run.
  The same exposure is in Calendar Permissions (older code). The name case is already repaired on the
  lost-answer follow-up branch (the words are read outside the user the sentence names); what remains is that
  the Add rests on Exchange's English sentence, which README must say (it says failures are never read by
  their words) and a test must pin under the recorded refusal shape.
- MEDIUM: with on-premises Exchange unusable, "nothing to clear" is decided from Exchange Online's copy of the
  tip, which can be behind a write the module made minutes earlier, and the apply is a green success with no
  audit detail (the supervisor's brief asked for this; it was wrong). MEDIUM (tests): the stand-in folder
  cannot produce a first grant (the Set succeeds for any user, the Remove takes nothing away), so the CEO test
  asserts that no Add is sent - a sequence production cannot produce.
- LOW: refusal-path tests pass only with a refusal category the recorded shape lacks; `-DomainController` is
  accepted by on-premises Exchange only by assumption (dev check) and a role without the parameter is told as
  "may not run Get-RemoteMailbox"; "the answer was not received" is said for an error that did come back; the
  audit rows are inconsistent when on-premises Exchange is unusable; a hand-written tip that fits a built-in
  template is cleared (documented; left).

A fourth round goes to the agent once the lost-answer follow-ups are merged (same function). Not part of the
like-for-like tally.
## Migration second repair round, merge 6f3fe979 - same-family only (no agy run)

One blind review (Claude Opus, read-only) of the branch's own commits in 5866115e..9c847716 dispatched 2026-11-17,
because the round adds a name read before the batch create.

Result (2026-11-17, one Opus pass with the misreported-outcome lens): no CRITICAL, no HIGH. Confirmed sound by
reading: the name read runs in the create's own session before anything marks the create as sent, never
throws, and cannot make the pool re-send the create; no throw before the first send reaches the
undetermined-create path; no duplicate audit rows; every unknown-create arm puts start, complete and delete
behind "if it is this one"; the time is taken before the send, the count is the count after protection
exclusions; the Deny weighing matches Windows' order in every combination worked; the other callers of the
size read are unchanged; no new write and no check removed; the page note is within its limits. Findings,
triaged by the supervisor from the quoted code:

- MEDIUM: a batch name already taken is refused before anything is sent but recorded and mailed exactly like a
  create that was sent and refused (no `mutationAttempted: false`, no `refusedAt`, no "Applied: Nothing").
- LOW: the undetermined-create result drops the protected-principal exclusions and what `progress` already
  knows, and gives no time; "the name was free" rests on a loose not-found reading and no found batch is
  compared with the name asked; the free path is tested only in a shape production has not shown and the time
  test cannot tell before-the-send from after; the hover tip, two README lines and "It is not this one"
  overstate; the create is still sent on a session the name read found dead; `sendAsHeldByName` says "yes"
  for a holder carrying only the doubt mark; a row with no `IsInherited` value is read as written on the
  mailbox; Mailbox Permissions' read-back still reads "any Deny overrides" and now contradicts the Migration
  listing; the switch-off wording is not what README says. Unconfirmed shapes for the dev check: the Kind of
  `CreationDateTime`, property-set-scoped Deny rows, wildcard or GUID identities, the real not-found text.

Third round (N1-N8) sent to the agent; it closes on guard proofs. Not part of the like-for-like tally.
N1-N8 merged 7e524c89 (2026-11-17) on the agent's guard proofs. N6 (no create on a session the name read found
dead) and N8 (Mailbox Permissions' Send As read-back takes Migration's Deny weighing) change behaviour: they are
in the scope of the blind review that follows the third permissions round's merge; until then unreviewed.
## Lost-answer follow-ups, merge 3ab3a7d3 - same-family only (no agy run)

One blind review (Claude Opus, read-only, with the misreported-outcome lens) of the branch's own commits in
fb5dbd8a..a88aacc9 dispatched 2026-11-17, because Send As is now read back after any error and reported "in
place" when the mailbox shows it.

Result (2026-11-17): no CRITICAL, no HIGH. Checked and found sound: every caller of the declared-read entry
point runs Get- commands only and a retried read can neither cause nor observe a half-done state; the
thrown-text guard loses no genuine refusal; both recorded-shape stand-ins are faithful; the Send As
combinations otherwise say no more than is known. Findings, triaged by the supervisor from the quoted code
(the bulk-row and the cloud-only claims were re-read in the code):

- MEDIUM, four about the new Send As "found in place after an error" outcome, which is told truthfully only
  in the banner of a synced mailbox's single change: on a cloud-only mailbox it is told as "has been granted",
  the audit row is a plain success without Exchange's error, the administrators' mail has no error, and the
  grantee and the owner are mailed as for a new grant (README says the opposite); a bulk row says "No change:
  ... already had ... (Exchange reported nothing to grant)" and drops the error; the half-owed mails say "was
  already in place ... where this change wrote nothing". And a calendar removal answered "no existing
  permission entry" is filed Failed though the module's own re-send may have removed the entry (end state as
  asked; the record and the notice are what is off).
- MEDIUM (the object rule): a genuine refusal naming the object in another form than the command sent reads
  "could not be confirmed" (noise, safe direction); values nested in an argument list or a hashtable are
  compared as type names (a plain defect); the rule's protection against a later step's error is weak (not a
  regression).
- LOW: one commit does not compile alone; the pool's retry for a call that may write still reads a flag summed
  over earlier commands while the outcome reads the failure in hand (latent, no reachable caller found); the
  name cut from the no-entry sentence can hide dead-session words after ", " or ")" and still holds back a
  name with a full stop and a space; the language-mode id is unverified from the remote endpoint.

Second round (C1-C7) sent to the agent; it closes on guard proofs. Not part of the like-for-like tally.
C1-C7 merged 7a87af60 (2026-11-17) on the agent's guard proofs; not re-reviewed (MEDIUM and LOW repairs).
## Emergency Disable second repair round, branch tip 1f931ae9, BEFORE merge - same-family only (no agy run)

Two Claude Opus passes (blind, read-only, same-family) over the unmerged branch against its merge-base
58bd4680, 2026-11-17: a general pass and the narrow misreport pass. No CRITICAL. Confirmed sound by one or
both: every green or "done" claim; every refusal that says nothing was written comes before any write, and
"is still enabled" is read; "none" comes only from answers received in full; the SID filter cannot be
injected and is compared canonically; no Graph write is ever re-sent; a 4xx is refused and a 5xx or 408
undetermined; a moved account is re-checked before any write; the page note is within its limits. Findings,
triaged by the supervisor from the quoted code:

- HIGH (general pass): a cloud account found only by its name (no on-premises identifier on it) is signed
  out and disabled and the run is green. Under a reused name that is another person's account; in a tenant
  that does not populate the identifier it is every name collision. The safety rests on the tenant's shape.
  (The supervisor's brief for this round asked for the automatic write, to stop the earlier whole-disable
  refusal; wrong.) Repair: the operator is shown the cloud account before Confirm and a name-only match is
  included only by an explicit tick; the write goes only to the object that was confirmed.
- MEDIUM: a not-synced cloud account whose cloud disable failed is recorded as owing nothing (both passes);
  "no cloud account, no sign-out is owed" says more than "this app found none in the tenant it reads"; the
  mail's lockdown line says DISABLED when the on-premises disable failed (older code); several accounts
  under the SID, and "not touched", are recorded as nothing owed; a synced account matched by name is told
  to wait for a sync that may never come; a run stopped by the process ending mid-write leaves no audit row.
- LOW: a JSON answer of an unexpected shape throws after the on-premises writes and leaves no audit row or
  mail; writes sent and not answered are FAILED rather than read back; Sign out again with the on-premises
  state unread is filed like a completed sign-out; a not-synced account is revoked before it is disabled;
  the protection check when the on-premises read fails (unconfirmed); headline and other texts that say more
  than is known; notices and rows that can fail silently; an ungated "New Operation" button; tests asserting
  on source text.

NOT merged. Third round sent (scratchpad `brief-h7-r3.md`); because it repairs a HIGH and changes the page,
the branch is reviewed once more before any merge. Not part of the like-for-like tally.
## Deploy pre-mirror backup, round 4, branch tip 0c00990f, BEFORE merge - same-family only (no agy run)

Fourth pair of Claude Opus passes (blind, read-only, same-family; nothing run) over 92c52f8a..0c00990f,
2026-11-17. General pass: no CRITICAL, no HIGH. Narrow pass (it completed its whole method for both scripts):
no CRITICAL, ONE HIGH. Confirmed sound by one or both: the write order record, marker, mirror and the settle
order; every single cut of that life cycle ends in a refusal, a leftover clean-up or a confirmed state; every
proof flag defaults false and is set last; plan and dry-run modes write nothing; no non-ASCII and nothing
Windows PowerShell 5.1 lacks; nothing decides from `autoStart` or an unread pool state; the dev deploy handles
an interruption during its own rollback correctly; the promotion refuses a dev folder marked incomplete; the
new tests stay inside TestDrive. Findings, triaged by the supervisor from the quoted code:

- HIGH (narrow; the general pass rated the same finding MEDIUM): a PROMOTION stopped with Ctrl+C during its
  rollback - or after the failure and before the rollback began - starts prod on a partial restore or the
  partial mirror, and the last lines printed are "Starting prod app pool" and "confirmed running". The
  promotion takes "no failure recorded" as its test for an interruption and records the failure before the
  rollback runs.
- MEDIUM (both passes): runs on one folder given different backup roots do not exclude each other (the lock
  is under the backup root); the machine-wide marker is overwritten by the second and cleared by the first; a
  promotion and a dev deploy with different roots can run at once and "Promotion complete" be said over a
  mix (timing, unconfirmed).
- MEDIUM (narrow): when NO rollback ran at all (no backup; the restore refused the backup before copying)
  the verdict says the rollback "did not complete" and tells the operator to restore from the refused backup;
  prod is started on the untouched partial mirror under the held switch. Latent: the rollback-failed verdict
  that leaves prod stopped omits the note about IIS starting the pool by itself.
- LOW: a record can match on spelling alone and skip the machine check; the marker is deleted though the
  record's removal failed; a cut between settling the record and the marker, or a half-written file, is
  refused as "may hold a mix"; the promotion's refusal reads the pool before IIS is loaded; a dev deploy
  stopped during the pool stop gets no message; an unwritable state root is found only after the pool is
  stopped; the way back offered can be several builds old; restore verifies against the backup as it is, not
  its record; the link guard in the test suite is a source-text match; the lock stays held by a stopped run's
  console; two inaccurate messages.

NOT merged. Findings sent to the agent already working on the branch (scratchpad `brief-dep5-review.md`):
the HIGH first. A fifth review before any merge. Not part of the like-for-like tally.
## Re-check before write, repairs, merge 0fcaafe1 - same-family only (no agy run)

One blind review (Claude Opus, read-only, fail-closed lens) of the branch's own commits in
869662cf..dd0d0790 dispatched 2026-11-17, because the round moves the last authorization ask into five
services and adds a hook to the shared Exchange run.

Result (2026-11-17): no CRITICAL, no HIGH; in none of the six modules is there a path where a refused,
missing, throwing, timed-out or unreadable re-check lets the write go out. Confirmed true by reading: every
caller of each write method passes a check; Blocked Senders asks on every pool attempt and a refusal is never
retried or read as a connection failure; existing callers of the shared Exchange run are unchanged; the AD
prepared change set is a subset of what was confirmed; an undo refused at the save's re-check leaves one row;
every MFA method lands in exactly one group and no personal data reaches rows or mails; no reader of the old
audit fields remains. Findings, triaged by the supervisor from the quoted code:

- MEDIUM: Blocked Senders, MFA Reset, Risky Users and Intune Devices never re-ask the protected-principal
  servicer grant - an administrator removing the grant while the write waits is not seen, the write goes out
  and its row records a grant that no longer exists; the spec and the guide claim the grant is covered.
- LOW: the 30-second bound never fires in production (every ask completes synchronously); a token can still
  be fetched between the ask and the send, and a failed fetch is then filed as an unknown delete; MFA lists a
  5xx answer as refused; service-level refusal rows lack their fields in three modules and the AD re-check
  labels every refusal "Authorization"; a refused undo can carry a "serviced" note; three pages still ask
  outside the shared piece (the AD page mails the administrators as if a write might have run); an ask can
  pass in the short window while a circuit is being revoked; the AD level re-check uses levels read at the
  start; the servicer tests withdraw the grant in a way production never does.

Second round sent to the agent (scratchpad `brief-d1b.md`): the servicer grant becomes part of one shared
"everything this write was allowed on" ask, which the modules of the survey will then use. It adds new shared
behaviour, so it is reviewed once more after merge. Not part of the like-for-like tally.
## Session re-check retries another domain controller, merge b312c95e - same-family only (no agy run)

One blind review (Claude Opus, read-only, fail-closed and worse-than-before lens) of the branch's own commits
in 3e0f11c9..83c08dc3, 2026-11-17.

Result (2026-11-17): no CRITICAL, no HIGH, no fail-open path. Confirmed by reading: every step of a located
attempt names the located host; a host equal to the failed one is refused; the read by the domain's name runs
only when no controller was located on either attempt; exactly one failure per read; a timeout is charged once
and a closing circuit is not; the token reaches every command; a cancelled route lookup caches nothing; every
changed caller is updated. Its case-by-case answer to "worse than before": no case found where the located
host fails and the old read by name would have worked (both use the same locator), which settles the
supervisor's reservation. Findings, triaged by the supervisor from the quoted code:

- MEDIUM (both rest on real cmdlet behaviour, unconfirmed): the second attempt can lose its whole time budget
  to session start-up against the stale controller, so a powered-off first controller can still end as a
  timed-out read; the forced rediscovery, which rewrites the controller Windows remembers for every program on
  the server, runs after EVERY kind of first failure and is not rate-limited.
- LOW: a definite answer (no such account, no such domain, an attribute denied) is retried and reported as a
  controller failure, and a lagging second controller can then answer for a DELETED account and keep the
  session open (narrow; did not exist before); an attempt that failed at the route lookups rediscovers twice
  and can re-draw the failed controller; the audit and log texts count controllers differently; a fourth copy
  of controller discovery; a comment contradicts the code; the stand-in directory is one domain and its
  failures are instant; new log lines can carry the operator's SID.

Repair round sent to the agent (scratchpad `brief-dc2.md`): a second controller is asked only when the first
did not ANSWER; rediscovery rate-limited and once per attempt; the first attempt gets its own time bound. It
changes behaviour on the authorization path, so it is reviewed once more after merge. Not part of the
like-for-like tally.
## Deploy pre-mirror backup, branch tip 90674905, BEFORE merge - same-family only (no agy run)

Fifth pair of Claude Opus passes (blind, read-only, same-family; nothing run) over 0c00990f..90674905,
2026-11-17. BOTH passes: no CRITICAL, no HIGH - the first round of this branch in which the narrow pass
("can a pool be started on a mix") came back clean; it completed its whole method for the promotion and both
regions of the dev deploy and wrote out the restart decision's full truth table. Confirmed by one or both: the
fourth review's Ctrl+C-in-rollback path is closed (every cut point of the promotion's catch gives Interrupted,
no start); the trap neither swallows nor replaces the error and the tests use the scripts' own trap text; the
two locks are taken in one order and a run never waits, so no deadlock; the pipeline's release cannot release
a run still going; the new marker refusal cannot block the ordinary re-run that recovers a folder; nothing is
refused for ever; a dry run writes nothing; no 7-only syntax and no non-ASCII; the tests' child processes
write only under TestDrive. Findings, triaged by the supervisor from the quoted code:

- MEDIUM (both passes): when a run finds a marker it did not write - evidence that something outside the lock
  began a mirror of the folder after this run read it - it refuses to mirror, then STARTS the pool and says
  the files are unchanged; the same on the clear path after a completed mirror or a rollback. Needs a writer
  outside this machine's lock (an older copy of the scripts; a hand-written marker).
- ASSUMPTION to measure (narrow): that under PowerShell 7 a command started inside a catch that a stop entered
  is cut. If not, an interrupted run could be read as a rollback that ran to its end and failed, after which
  the held rule starts prod. Sent to the agent to measure first; a HIGH if it measures the other way.
- LOW: interrupted notes that misstate the folder on some paths (all leave the pool stopped); the
  no-rollback verdict contradicts itself; some pre-copy refusals unmarked; no pool note when the held rule's
  start fails; a stop after the dev deploy's read-back still starts the pool, on a fresh install before its
  settings file is written; a lock handle can be open and unrecorded in two short windows; a lock can be
  taken over from a nested prompt of the same session; a dry run's probe can block a real run; stale words in
  README and a script header; the dev deploy's real regions are never stopped by a test.

Findings sent to the fourth agent on the branch (scratchpad `brief-dep6-review.md`). The condition for merge -
a review with no HIGH - is met for 90674905; the merge waits for the measurement, the MEDIUM and the open LOW
list. Not part of the like-for-like tally.
## Conference Rooms repairs, fourth round, merge 8d0d20c7 - not yet reviewed

Merged 2026-11-17 on the agent's guard proofs and the supervisor's own gates on the merged tree. A fifth,
small round follows; the fourth and fifth are to be reviewed blind together once the fifth merges. Until that
review's result is added here, the fourth round's commits (a747f144..5b050219, first-parent, no merges) are
recorded as unreviewed.

Fifth round merged 40266ab1 (2026-12-01). One blind review (Claude Opus, read-only, with the misreported-outcome
lens) of both rounds' own commits (a747f144..5b050219 and 8d0d20c7..446c37a1), the same day.

Result (2026-12-01, one Opus pass with the misreported-outcome lens over both rounds): no CRITICAL, no HIGH,
no MEDIUM. No path was found that reports a step done when the state asked for is absent: the removal's
re-listing compares one form on both sides and every doubt counts as a failed removal; a refused Add reads
back in place only at exactly the right asked for; Room Finder's membership is read by the list's GUID and a
failed or stale read rethrows the failure; a read after a failed write never re-sends it. Verified as claimed:
the not-checked and not-managed outcomes and their statuses, the audit rows carrying no unread mail tip
values, the stop wording, the page note (347 characters), the arrange-only changes in other modules' tests
(ten spot-checked). LOW, triaged by the supervisor from the quoted code:

- an Add answered "already exists" in the recorded shape is counted as written by the apply while the same
  answer in a recognised shape is "not counted as written" - opposite attributions for one state (status and
  counts right either way); README says "never as written";
- Room Finder says "Exchange answered that it is already in place" for any failed add that is not a lost
  answer, though this row's add most likely made it; the run-wide tracker may also carry an earlier read's
  lost answer into that wording (unconfirmed);
- the arbiter's display name is removed from the whole failure text, so a name such as "ON" or "Session"
  blanks the dead-session words and an Add can go out on a dead session (it then fails and the apply stops
  Undetermined; no false success);
- with no on-premises Exchange server set, a no-tip type is a green success even when Exchange Online's copy
  shows a room-type tip; the clear-by-hand sentence is not in the apply's own audit row or the job's notice;
- the server setting is read once per circuit or job, not per apply (README's wording).

Both rounds are REVIEWED. The LOW items are queued as one small follow-up with the shared-names repair of the
permissions round (same recogniser). Not part of the like-for-like tally.
## Session re-check, second domain controller - review repairs, merge 3d1b5c02 - same-family only (no agy run)

One blind review (Claude Opus, read-only, fail-closed lens) of the branch's own commits in 85343efb..c1abf398
dispatched 2026-11-17, because the repair changes which failures ask a second controller and abandons a
first attempt that runs out of time.

Result (2026-11-17): no CRITICAL, no HIGH. Checked without a defect: one failure per failed read; the
fallback untouched and nothing from an abandoned attempt reaches it; the slot's acquire and release balanced
on every path; the rediscovery limit's check-and-set under one lock; only three services use the shared
directory session class and none changes behaviour with the new exception type; the new log lines carry no
operator detail. Findings, triaged by the supervisor from the quoted code:

- MEDIUM, fail-open (new): a first controller that is SLOW but answering is given up at 30 seconds and its
  late true answer ("no such account", disabled, a smaller membership) is thrown away, while a second
  controller that has not replicated the change answers and resets the failed-read count. Before the slices
  the read waited up to 60 seconds and saw the change.
- MEDIUM, worse than before the slices (new): with one reachable controller, or one the locator names again,
  an attempt that takes 30-60 seconds now FAILS for every operator at once, where it used to succeed.
  Both come from the 30-second abandonment, which the supervisor's brief asked for; wrong.
- LOW: reads inside the rediscovery window ask unforced before the forced discovery has run and fail; an
  abandoned attempt can still write the report and the route cache; a transport marker anywhere in a failure
  beats an answer type; texts that say more than is known; lost slots are not logged (unchanged from before);
  the caller's cancel is proven for the first attempt's commands only.

Third round sent to the agent (scratchpad `brief-dc3.md`): at 30 seconds a second controller is asked AS
WELL, the first is never abandoned before the read's bound, and its answer stands. It changes behaviour on
the authorization path again, so it is reviewed once more after merge. Not part of the like-for-like tally.
## Third permissions round, repairs, merge d9b5a43e - same-family only (no agy run)

Two Claude Opus passes (blind, read-only) dispatched 2026-11-17 over the branch's own commits in
481e1bf0..76e6db7b: a general pass (which also reads the Migration round's f6d3abce and 834d3656) and the
narrow misreport pass (with 834d3656).

Results (2026-11-17), both passes: no CRITICAL, no HIGH. The general pass found NO path on any of the nine
write paths where the gates examine one object and the write names another (the forest binding reads with
the same filter, domain rule and credential as the self-grant check; the Exchange Online binding asks what
the check asked; the SID path is reached only from removals; the built-in calendar names cannot reach their
path with the check on; no typed text reaches a filter unescaped). The narrow pass completed all seven of its
steps: on the main ends the code says what it knows. Findings, triaged by the supervisor from the quoted code:

- MEDIUM (general): the on-premises Send As read-back ignores a Deny that carries Send As without naming it
  (full control, all extended rights), so it confirms a grant Windows denies, and disagrees with the listing
  the Migration round said it shares; an orphaned calendar entry on-premises can no longer be removed and the
  SID way out the refusal names may not match what the folder shows.
- MEDIUM (narrow): the half-owed follow-up says "NOT completed", "recorded as failed" and "run the change
  again" when the other side's outcome is unknown or accepted-but-unconfirmed (older code); an Exchange Online
  Send As that was ACCEPTED but could not be confirmed is filed Failed, a refusal, and one text says the user
  "cannot send"; a removal mails the grantee and owner "removed" when an inherited entry still grants it
  (older code).
- LOW: well-known principals (SELF, Authenticated Users, Everyone) cannot be removed on-premises any more;
  "already in place" is decided by a looser question than the confirmation; binding refusals are recorded like
  a failed write (no refused-before-write mark); the identity written is recorded in two cases where no
  command named it; the CSV later-step row shares an action name with the pre-write error row and replaces the
  write's own message; the Migration name check stops creates on words in an error; the "not sent" list is
  inexact in two places; a SID removal on a synced mailbox writes one side silently; help and README mismatches
  (page notes grow past the limit with a long address); test gaps.

Fourth round sent to the agent (scratchpad `brief-r4.md`), with the queued repair for commands that send
GUIDs (the names a bound identity stands for are handed to the shared readings). The Migration round's N6 and
N8 are covered by these passes: N8's weighing is right for the rows it reads (finding above is about the rows
it does not read); N6 has one LOW (the word-based stop). Not part of the like-for-like tally.
## Migration: the Send As listing removed, merge bf82300f - same-family only (no agy run)

One blind review (Claude Opus, read-only; the code commit f61a2391 was written by Fable) dispatched 2026-12-01,
looking both for anything of the listing left behind and for anything else lost by the removal.

Result (2026-12-01): no CRITICAL, HIGH or MEDIUM. The removal is clean: the eligibility check (single and
bulk), its verdicts, its audit call and its mail rows, the models and `GetOnPremMailboxSizeAsync` are
byte-identical to their state before the listing existed (478f2221^); nothing the rounds in between improved
in that code was lost; no Send As read is sent in either direction; the page, the records, the mails, the
README's Migration section and the module's help say nothing of Send As; the batch-name check, the create
outcomes and their tests are intact; the new tests can fail and reach the real read-back. LOW: one stale
sentence in README's Mailbox Permissions section and a code comment still mention Migration's listing; the
listing-only pieces in `MailboxPermissionService.cs` are dead and untested (both already with the
permissions agent); no test runs an archive over the limit through the full check any more, and the session
count of the check is no longer asserted (queued as a two-test follow-up). REVIEWED.
## Session re-check, third round, merge 35b8bcec - same-family only (no agy run)

One blind review (Claude Opus, read-only, fail-closed lens) of the round's code commits (da4880ab, d8635038,
2ca11b7a, b3189798 written by Fable; 9c3f7317 written by Opus), 2026-12-01.

Result (2026-12-01): no CRITICAL; ONE HIGH, on master (not deployed); one MEDIUM; four LOW. Checked sound:
the report is per read; one charge per check; the slot counting on every path; the loop; the gate; the
classifier's precedence; a single reachable controller behaves as before the work. Findings, triaged by the
supervisor from the quoted code:

- HIGH, fail-open: at 30 seconds the second attempt starts on the timer alone - no evidence the first is down
  - and FORCES a rediscovery, which replaces the controller Windows remembers for the whole server. From then
  on every re-check asks the second controller first; if it has not yet heard of a deletion, a disable or a
  group removal it answers "member" each time, nothing is charged, and a removed operator stays signed in for
  as long as replication takes (seconds in one site; hours across sites; without limit if that controller's
  replication is broken). Also at the 60-second bound the second's held "member" is taken as the read's answer
  while the first, which would say "no such account", is still working. Before any of this work the remembered
  controller did not change and the session ended at the second failed check. A test masked it by resetting
  the stand-in's remembered controller before its assertion.
- MEDIUM: README claims "a controller that has not heard of a deletion never answers for a deleted account
  while the first can still say so"; untrue in both cases above.
- LOW: a held answer can be taken an instant after the first contradicted it; with no `Domain` in the locator's
  answer a discovery for one domain is handed to a read of another; a forced discovery whose command never
  returns blocks second-controller asks for that domain for good; a controller that answered one command and
  times out on the next is treated as not answering.

CAUSE, the supervisor's own: the owner asked for a retry on another controller "if one call fails"; the
supervisor's briefs twice asked for more - a time limit on a slow first controller, then a second controller
asked beside it - and each time the result let a removed operator keep a session. Fourth round sent (scratchpad
`brief-dc4.md`): the timer-started second attempt and the held answer are REMOVED; a second controller is asked
only when a call to the first fails to be answered; slowness and silence are a failed read as before the work.
Reviewed again after merge. Not part of the like-for-like tally.
## Delegate Settings plan, 1e7648d2 - cross-family (Codex), the first review under the owner's ruling of 2026-12-01

Reviewer: codex-commercial (codex-cli 0.172.0) / dispatched `gpt-6.2-astra` (the envelope carries no resolved
id) / xhigh / standard. Read-only; base 7e84a0ab .. head 1e7648d2; finished 2026-12-01T17:05:10Z; capability
proof passed. Verbatim: `.agents/review/delegate-settings-plan-codex-2026-12-01.md`.

Result: RETURN FOR REVISION - 15 HIGH, 3 MEDIUM. Triage by the supervisor (2026-12-01): every finding's
plan-side evidence read in the plan and found as quoted; code-side evidence spot-checked and found as quoted
for four (the folder path falling back to `\Calendar` on a blank answer, `CalendarFolderIdentity.Build`; the
Send As engine refusing before either write when the on-premises credential is missing,
`PrepareOnPremHalfAsync`; the spec's credential-isolation rule against a shared secret; `beforeFirstCommand`
running before the whole operation, not before each write command). None declined. The rest of the code-side
evidence is to be confirmed, finding by finding and with quoted lines, by the planning agent that revises the
plan; a finding it disputes comes back to the supervisor and is not dropped silently. Grouped:

- What the page would claim and cannot deliver: "Remove this person" with inherited or uncertain rights left in
  place (7); a reverse look-up that can miss Send As and on-premises-only entries (11); cloud unaffected by a
  missing on-premises credential, and "any mailbox" for one with no cloud counterpart (12); Send on Behalf
  written only where the mailbox lives (10); on-premises private-items access reaching the whole mailbox and a
  fourth meeting-delivery state (8).
- Authorization and credentials: the Exchange Web Services address as an ordinary module setting (1); the same
  vault record as Mailbox Permissions allowed, against credential isolation (2); the summary's group lists not
  matching the descriptor (3); a multi-part change resting on the first target and self-grant decision (4); the
  Default / Anonymous exemption claimed as already ruled and already built for this module (5 - the owner's
  words are unscoped, the record's "Calendar Permissions only" was the supervisor's reading against Mailbox
  Permissions; the code part is real and is with the permissions agent); the re-check hook asked before the
  whole operation rather than before each write (6).
- Outcomes: "Add a delegate" presets `None` over existing access (13); audit rows written once at the end of
  a multi-part change (14); the Exchange Web Services failure table calling a lost answer "nothing written"
  (15); the wrong folder on an incomplete folder answer (9).
- MEDIUM: notification status the helpers cannot report (16); the Delegation Report gaining reads and
  credentials (17); acceptance checks placed in the wrong slices (18).

Reviewer's eight owner questions: two are answered by standing rulings and are not re-asked (Default and
Anonymous; test mailboxes are a dev-check matter); one is stated in the summary rather than asked (the Full
Access and Send As list stands on its own, as on Mailbox Permissions); the rest are put to the owner with the
plan's own three decisions. Not part of the like-for-like tally (no Claude reviewer ran on this range).
## Re-check before write, second half of the first batch, merge 3cdb1f88 - cross-family (Codex), two passes

Reviewer: codex-commercial (codex-cli 0.172.0) / dispatched `gpt-6.2-astra` / xhigh / standard; read-only,
blind; base 76bc5df4 .. head f2b2103c; 2026-12-01T17:14Z and 17:21Z; capability proof passed in both. Verbatim:
`.agents/review/recheck-b-codex-2026-12-01.md`. Commits written by Fable (earlier rounds) and Opus (finish).

Result: no CRITICAL. General pass: 2 HIGH, 6 MEDIUM. Narrow pass on writes: 1 HIGH, 3 MEDIUM, 1 LOW (two of
them the general pass's 3 and 4 again). Triage by the supervisor (2026-12-01): the quoted lines of every
finding read in the code; each is as quoted; all ADMITTED, none declined. Severities as the supervisor holds
them, with the reason where they differ from the reviewer's:

- G1 (reviewer HIGH, supervisor MEDIUM, must fix - fail-open direction): the ask runs on a pool thread and reads
  the revocation mark last; the caller's continuation then sends. A revocation landing between the answer and
  the send is not seen. The gap is one scheduling hop, and a gap between the last check and the request leaving
  exists in any design; this branch widened it by moving the ask to the pool. Repair: the mark is read
  synchronously as the last thing before the call that issues the write, in the shared piece.
- G2 (reviewer HIGH, supervisor MEDIUM): AD Attribute Editor's last ask re-reads the attributes' levels, not
  their clear and value rules; a rule changed while the save prepares is not applied. The case where the merge
  is worse than before needs two changes at once (the operator's level and the row).
- G3 = W2 MEDIUM: Intune's Entra removal refused after the retire was accepted says "Retire is not permitted";
  a test requires the sentence.
- G4 = W1 (MEDIUM / HIGH in the narrow pass): an MFA reset whose delete's answer was lost opens with "finished
  without removing every method", counts "Removed 0 of 1", and its mail says FAILED - while the audit row is
  Undetermined. A misreport; a test requires the opening.
- G5 MEDIUM: `GroupAuthorizationHandler` reads each store twice; a read that fails once and then answers gives
  a definite "disabled" / "no groups" for a check that could not be made. Access stays closed.
- G6 MEDIUM: an unreadable servicer entry is a plain deny, recorded and mailed as an attempt on a protected
  account.
- G7 MEDIUM: the editor's and the undo's first level checks, and the undo's module check, still lose "could
  not be read".
- G8 MEDIUM (hardening; no present caller is exposed): `ForTarget` takes null; a failed cloud-user resolution
  converts to "not protected".
- W3 MEDIUM: a refused undo's notice lists the attributes under "Reverted".
- W4 MEDIUM: Risky Users and Intune record a reply lost after the request was sent as a plain failure with no
  grant; README now promises the grant on a sent write.
- W5 LOW: README says a mid-reset refusal attempted nothing.

Checked sound by the reviewer: the token taken before the ask and used to send; Blocked Senders asking again
with the connection held and on an eligible retry; MFA's order, per-delete ask and per-method outcomes; the AD
editor's single write after the last ask with read-back. Repairs: an Opus agent, worktree `d1c`, branch
`fix/recheck-codex-repairs` (scratchpad `brief-d1c.md`), one finding per commit. First review of this range by
any reviewer; not part of the like-for-like tally.
## Promotion swap, branch feat/promotion-swap at 722a9c41 (NOT merged) - cross-family (Codex), two passes before merge

Reviewer: codex-commercial (codex-cli 0.172.0) / dispatched `gpt-6.2-astra` / xhigh / standard; read-only,
blind; base bfb64380 .. head 722a9c41; 2026-12-01T17:28Z and 17:37Z; capability proof passed in both. Verbatim:
`.agents/review/promotion-swap-codex-2026-12-01.md`. Code written by Opus from a Fable plan.

Result: BLOCKED. First pass: 3 CRITICAL, 11 HIGH, 4 MEDIUM and a table of seven tests that cannot fail. Second
pass (narrow): 1 CRITICAL, 8 HIGH, 5 MEDIUM, most of them the first pass's again from a second trace. Triage by
the supervisor (2026-12-01): the script read at the quoted lines for the four worst - each as quoted:

- retention (and the repair's removal of the staged folder) runs AFTER the journal is released, so a second
  run can hold the lock while the first deletes a folder the second is using;
- a stop while a dead journal is being adopted reaches the clean-up with no record and `$whole = $true`: the
  journal is deleted; before the stop obligation is set, the start is skipped as well;
- a failed start marks the run closed, the outer `finally` does not try again, the journal is deleted on the
  folder outcome alone, and the repair then says "Nothing to repair" with prod down;
- the journal does not record the pool; the repair starts the pool named on its own command line.

The rest (a backup root created beside prod; the publication check passing an unresolvable path; folders owned
by name; a repair that calls an incomplete folder whole; a swap back to an unstartable version; an earlier
transaction's result reported as this run's; kept versions ordered by the wall clock; a settle that could not
read the state ending in exit 0; staging dropping an explicit grant on a file; untrue sentences) is to be
confirmed finding by finding, with quoted lines, by the planning agent; a dispute comes back to the supervisor.
None declined. One finding is not a defect of the code but a limit of any script: a process killed between two
renames cannot start prod. Put to the owner as one question (a temporary scheduled task that finishes or
undoes the swap and starts prod, or none).

Next: a Fable xhigh planning agent amends `docs/PromotionSwap-Plan.md` on the branch with one coherent design
answer (scratchpad `brief-swap-plan2.md`); then Opus builds it in slices; then two Codex reviews again. First
review of this range by any reviewer; not part of the like-for-like tally.
## Permissions round, first part, merge ea03df81 - cross-family (Codex), two passes

Reviewer: codex-commercial (codex-cli 0.172.0) / dispatched `gpt-6.2-astra` / xhigh / standard; read-only,
blind; base 26693a91 .. head 60f37dbf; 2026-12-01; capability proof passed in both. Verbatim:
`.agents/review/permissions-r4-codex-2026-12-01.md`. Code written by Fable (first agent) and Opus.

Result: no CRITICAL. General pass 3 HIGH, 5 MEDIUM, 1 LOW; narrow pass 3 HIGH, 4 MEDIUM; twelve distinct. Triage
by the supervisor (2026-12-01): four read in the code at the quoted lines and found as quoted (the CSV re-asks
permission once and hands the row loop only the on-premises check; "The removal was written" said of a read-back
that still shows the entry; `var isGrant = isSet`; the on-premises removal read-back). All ADMITTED:

- P1 HIGH: a running calendar CSV keeps writing cloud rows after the module is disabled or the operator loses
  it - the permission is asked once before the file. Older than this range (which makes built-in entries
  reachable by it). ROUTED to the second re-check batch, where Calendar Permissions' writes come to the shared
  ask, with the row loop named.
- P2 HIGH: a Send As removal that leaves an inherited allow on the first side and is unconfirmed on the second
  mails the owner and the grantee "has been removed" for the first side.
- P3 HIGH: on-premises, a grantee's inherited full control is dropped from the removal read-back, so the
  notice is an ordinary "removed" though the grantee can still send.
- P4 HIGH/MEDIUM: "The grant / removal was written" says more than Exchange established (an answer of "nothing
  changed" is discarded; a test whose stand-in drops the write requires the sentence).
- P5 MEDIUM: a cloud-only CSV removal with nothing to remove and an inherited allow says "did not have".
- P6 MEDIUM: differing inherited outcomes on the two sides are told as one.
- P7 MEDIUM: the follow-up mail says "It works now when you send from ..." on a confirmed entry a group Deny can
  still stop, and "will be refused" where the entry may exist.
- P8 MEDIUM: setting an entry to None (the help's advice for taking access away) mails "Access ... Granted".
- P9 LOW: removing an orphaned entry by SID tries to mail the SID as the grantee.
- P10 HIGH (reviewer) / MEDIUM (supervisor: the calendar Set was never read back for any grantee; this range
  makes `Default` reachable in the cloud): a Set that returns normally and changes nothing is reported done.
- P11 MEDIUM: a removal by SID whose first send was lost and whose replay answers "no entry" is filed failed.
- P12 MEDIUM: re-applying the level an entry already has announces a change (single change; on-premises).

Repairs: P2-P12 by a fresh Opus agent after the remainder agent (`r5`) hands back - same files. First review of
this range by any reviewer; not part of the like-for-like tally.
## Emergency Disable, branch fix/hybrid-7-emergency-disable (NOT merged) - cross-family (Codex), two passes before merge

Reviewer: codex-commercial (codex-cli 0.172.0) / dispatched `gpt-6.2-astra` / xhigh / standard; read-only,
blind; base bbaeca70 .. head 6fb39731 (the supervisor's trial merge of 14e776f0 with master); 2026-12-01;
capability proof passed in both. Verbatim: `.agents/review/emergency-disable-h7-codex-2026-12-01.md`.

Result: HOLD. General pass 10 HIGH, 4 MEDIUM; narrow pass 5 HIGH, 7 MEDIUM; twenty distinct (W1 = G5, W2 = G9,
W4 = G7, W5 = G6, W10 = G13, W12 = G10). Triage by the supervisor (2026-12-01): four read in the code at the
quoted lines and found as quoted - `WhereItIsNow` refreshes only the DN (G1); `disabledOnPremises` is this
run's write outcome, not the account's state (G7); a success status alone is "revoked" (G9); `preEntraEnabled =
cloud?.Enabled ?? false` reaches the snapshot (G11). All ADMITTED, none declined; the rest to be confirmed with
quoted lines by the repair agent. Groups: identity and authorization (G1-G4); what is owed and for which cloud
object (G5-G7); read-backs from another controller and unconfirmed writes called OK or FAILED (G8, W3, W6, W7);
the revoke's answer not read (G9); the audit row's failure not reaching the page (G10); the snapshot, the
recipient lists and five sentences (G11-G14, W8, W9, W11). Earlier same-family rounds had passed most of this.
Repairs: an Opus agent on the branch (scratchpad `brief-h7-codex.md`); then a new trial merge, the gates, and
Codex again before any merge. Not part of the like-for-like tally.
## Session re-check, fourth round, merge d0c85e40 - cross-family (Codex), one pass with the fail-open lens

Reviewer: codex-commercial (codex-cli 0.172.0) / dispatched `gpt-6.2-astra` / xhigh / standard; read-only,
blind; base 8c799105 .. head bd4ef281; 2026-12-01; capability proof passed. Verbatim:
`.agents/review/session-recheck-dc4-codex-2026-12-01.md`. Code written by Opus.

Result: the round's rule holds (no second attempt and no forced rediscovery on slowness or silence; the held
answer is gone; a timeout is one charge) - the third round's HIGH is closed. Remaining: 1 HIGH, 3 MEDIUM, 1
LOW, and one classifier point from the reviewer's table. Triage by the supervisor (2026-12-01): finding 1
read in the code and found as quoted. All ADMITTED except one half of finding 1:

- F1 HIGH, admitted in its first half: the first lookup's answer is used for its distinguished name only; if it
  already said the account is disabled and the group read that follows then fails as not answered, the read
  goes to a second controller, and a stale "enabled, member" from it stands. Repair: what a controller has
  answered within a read is kept; "disabled" in the first answer is the read's result at once. DECLINED, its
  second half ("a successful failover must not reset the first controller's failure count"): that is the
  owner's request itself - "if one call fails, does it try a different one" - with the replication lag it
  implies, said in README's limits. Reason recorded here; no contested file (a plan-level choice, not a defect).
- F2 MEDIUM: one physical domain asked unnamed and by its DNS name gets two forced discoveries inside a window;
  a test requires it; README promises one. (The agent had flagged the cost itself.)
- F3 MEDIUM: the late-answer test never reaches an account answer; and, older than this range, a check settled
  as timed out can still publish its late answer to the cache, which the next page request then uses.
- F4 MEDIUM: the age of a discovery under way is read from the wall clock; a clock step fails a waiting check.
- F5 LOW: "was not waited for" said of a caller who waited; README's "as it always did".
- Table: every non-fault `CommunicationException` is read as "did not answer", a protocol error on a received
  reply included.

Repairs: an Opus agent, worktree `dc5`, branch `fix/session-recheck-dc-retry-5` (scratchpad `brief-dc5.md`).
Not part of the like-for-like tally.
## Delegate Settings plan, revision 2 (2138728e, branch only) - cross-family (Codex), second review

Reviewer: codex-commercial / dispatched `gpt-6.2-astra` / xhigh; read-only; base bbaeca70 .. head 2138728e;
2026-12-01; capability proof passed. Verbatim: `.agents/review/delegate-settings-plan-r2-codex-2026-12-01.md`.

Result: NOT ready - 2 CRITICAL, 13 HIGH, 5 MEDIUM. The two CRITICAL: the first write is not bound to the
mailbox and person the confirmation showed (a re-resolution between preview and submit can land on another);
the protection and self-grant decisions are made once per part and can be stale at a later write inside it.
The rest cluster where the first review's did: Exchange Web Services (whole-object updates overwriting a
concurrent edit; failure rules), Send on Behalf across the two sides, what a removal can leave or even raise
(removing a `None` entry or a Deny), read-backs promised and not designed for folder levels and Full Access,
the Send As reader losing entries, credentials the summary omits, slice order. Supervisor's triage (2026-12-01):
plan-side evidence accepted as quoted for the two CRITICAL and findings 3, 4, 5, 19 (read against the
planner's own hand-back, which states the same design); code-side evidence not yet checked. One finding
answered by record: 20's first half (Default / Anonymous "as you ruled") - the record was corrected the same
day, the owner's words being unscoped. NOT yet sent back for a third revision: three of the five owner
decisions (the Graph app, the web-services account, where Send on Behalf is written) decide whether the parts
most of these findings sit in are built at all, so the owner is asked first and the revision follows his
answers. Supervisor's recommendation to the owner changed after this review: a smaller first version without
the Graph and web-services parts.
## Permissions round, second part, merge 019a0854 - cross-family (Codex), two passes

Reviewer: codex-commercial (codex-cli 0.172.0) / dispatched `gpt-6.2-astra` / xhigh / standard; read-only,
blind; base 10be8937 .. head 30364225; 2026-12-01; capability proof passed in both. Verbatim:
`.agents/review/permissions-r5-codex-2026-12-01.md`. Code written by Opus.

Result: no CRITICAL. General pass 2 HIGH, 6 MEDIUM, 2 LOW; narrow pass 2 HIGH, 4 MEDIUM; W1 = G1, W2 = G2,
W4 = G8, W5 = G5, and W6 is the earlier P8. Triage by the supervisor (2026-12-01): G1 read in the code and
found as quoted. All ADMITTED:

- G1 = W1 HIGH, FAIL-OPEN, ON MASTER (2.37.36, not deployed): `ExchangeServiceBase.WellKnown` matches the bare
  half of a well-known name (`network`, `system`, `users`, `administrators`, `self` ...) and the two names with
  no authority half (`Everyone`, `CREATOR OWNER`). A real mailbox, account or group so named, typed as the
  grantee of an on-premises change, is silently taken for the Windows principal: with Prevent Self-Grant off,
  Full Access goes to every account signed in over the network; the same word binds the real recipient on a
  cloud row. Repair rule: text that could name a directory account is never taken for a Windows principal - a
  principal is selected only by its SID or its full name with the authority; a bare word is bound like any
  grantee; where nothing binds, the refusal says to type the SID or the full name.
- G2 = W2 HIGH: a Send As removal for a well-known trustee on a synced mailbox skips the read-back and says
  "removed" while an inherited allow remains.
- G3 MEDIUM: validation, record and notices use the typed text, not the trustee selected. G4 MEDIUM: the
  categorical self-grant refusal depends on how the group was typed. G5 = W5 MEDIUM: an unknown sync state is
  let through for a well-known trustee. G6 MEDIUM: a principal typed by SID is sent by an English name.
  G7 MEDIUM: the help promises a first-time calendar grant the tests do not establish. G8 = W4 MEDIUM: a retry
  can leave `mutationAttempted: false` beside a written grantee. W3 MEDIUM: an on-premises "nothing changed"
  is announced as a change. G9, G10 LOW.

CAUSE for G1, the supervisor's: the brief for B3 said "well-known principals" without saying how one is told
from an account that carries the same word; the agent's hand-back said "bare name" plainly and the supervisor
merged it without asking what a bare `network` binds to. Repairs: sent to the Opus agent already in those
files (`r6`) as a new Part 0, G1 first and alone in its commit. Not part of the like-for-like tally.
## Session re-check, fifth round, merge 91343c79 - cross-family (Codex), one pass with the fail-open lens

Reviewer: codex-commercial / dispatched `gpt-6.2-astra` / xhigh; read-only, blind; base 086f4fd7 .. head
b4de05e1; 2026-12-01; capability proof passed. Verbatim: `.agents/review/session-recheck-dc5-codex-2026-12-01.md`.

Result: the sequencing is sound (the first attempt awaited before its ending is read; slowness and silence
start nothing; a first answer of "disabled" ends the session at once). 2 HIGH (reviewer), 1 MEDIUM, 1 LOW.
Triage by the supervisor (2026-12-01), findings 1 and 2 read in the code and found as quoted; all ADMITTED:

- F2 (reviewer HIGH; supervisor MEDIUM - the shape is not shown to occur, the direction is fail-open and the
  repair is small): the walk of what a failure carries follows `InnerException` only, so a refusal in a later
  child of an aggregate is missed and a socket error beside it reads as "did not answer".
- F1 (reviewer HIGH; supervisor LOW - what is accepted is a real directory answer that arrived at the very end
  of the bound, not a stale one; still one decision should make it): a publication that takes the lock after
  the 60-second wait expired, before the timeout handler, is recorded and returned uncharged.
- F3 MEDIUM: a forced discovery is counted under the request's key, not the domain the answer named; an unnamed
  request then suppresses a forced discovery in every other domain for a window.
- F4 LOW: "no second domain controller was available" says more than was established.

The reviewer repeats that a failover to a stale second controller can extend a session past what a single
controller allows: declined before as the owner's request itself; unchanged. Repairs: an Opus agent, worktree
`dc6`, branch `fix/session-recheck-dc-retry-6` (scratchpad `brief-dc6.md`) - a deliberately small round. Not
part of the like-for-like tally.
## Delegate Settings plan, revision 3 (c171dc3f, branch only) - cross-family (Codex), third review

Reviewer: codex-commercial / dispatched `gpt-6.2-astra` / xhigh; read-only; base 2138728e .. head c171dc3f;
2026-12-01; capability proof passed. Verbatim: `.agents/review/delegate-settings-plan-r3-codex-2026-12-01.md`.

Result: NOT ready - 1 CRITICAL, 15 HIGH, 2 MEDIUM. Three reviews: 18, 20 and 18 findings; each revision was a
near-total rewrite and each review found about twenty problems in the new text. The supervisor's reading
(2026-12-01): the document is not converging under rewrites, and several findings exist because the plan
promises more than the application's shared pieces give and then invents machinery to keep the promise (a
write journal, a per-write directory membership read, a lock on a room's approver list). METHOD CHANGED for
revision 4: a delta - change only what a finding requires, prefer refusing or stating a limit to adding a
mechanism, promise no more than the shared pieces deliver - and the next Codex pass reads the DIFF and checks
each finding closed. Triage: the plan-side evidence accepted as quoted; findings 2 (two definitions of Send on
Behalf's success), 5 (a room approver list replaced whole) and 16 (slice order) read against the planner's own
hand-back, which states the same design. Finding 3 (the servicer grant read from the session's token) is the
application's behaviour in every module: answered by saying so, not by a new read. Of the reviewer's seven
owner questions one is the owner's alone - which command he uses on-premises today to set Send on Behalf on a
cloud mailbox (he said he sets it on both sides, always) - and is put to him; the rest are design.
## Re-check repairs, merge 802d745e - cross-family (Codex), two passes

Reviewer: codex-commercial / dispatched `gpt-6.2-astra` / xhigh; read-only, blind; base 0becd00b .. head
791654bc; 2026-12-01; capability proof passed in both. Verbatim: `.agents/review/recheck-c-codex-2026-12-01.md`.
Code written by Opus.

Result: no CRITICAL. General pass 3 HIGH, 7 MEDIUM, 2 LOW; narrow pass 2 HIGH, 4 MEDIUM, every one of them one
of the general pass's (W1 = G3, W2 = G5, W3 = G8, W4 = G4, W5 = G7, W6 = G10): twelve distinct. Triage by the
supervisor (2026-12-01): G1, G3 and G5 read in the code and found as quoted. All ADMITTED:

- G1 HIGH: the AD save writes by distinguished name and reads back by GUID; an account renamed and another put
  at its name between the check and the write receives the edit. Older than the range, which widened the gap.
- G3 = W1 HIGH: an Intune wipe or retire whose reply was lost says "did not succeed, so nothing changed for
  them" and withholds the macOS recovery PIN.
- G5 = W2 HIGH/MEDIUM: Risky Users, the Intune action and the Entra removal mail FAILED for an outcome the row
  files as not known (the last round added the flag and passed it for MFA Reset only).
- G2 (reviewer HIGH; supervisor LOW - the gap left is the request's own preparation, and a revocation landing
  in it is the same as one landing after the send; admitted because one lock closes it): the mark is read, then
  the request is serialised and handed over.
- G4, G6, G7, G8, G10 MEDIUM; G9 MEDIUM (three entry points of modules already on the shared ask; the other
  callers of `NoteFor` stay with the second batch); G11, G12 LOW.

Seven of the twelve are in code the first repair round wrote. Repairs: an Opus agent, worktree `d1d`, branch
`fix/recheck-codex-repairs-2` (scratchpad `brief-d1d.md`), told to change nothing beyond the findings. Not part
of the like-for-like tally.
## Delegate Settings plan, revision 4 (29456a0e, branch only) - cross-family (Codex), closure review of the diff

Reviewer: codex-commercial / dispatched `gpt-6.2-astra` / xhigh; read-only; base c171dc3f .. head 29456a0e, the
plan file; 2026-12-01; capability proof passed. Verbatim:
`.agents/review/delegate-settings-plan-r4-codex-2026-12-01.md`.

Result: NOT ready. Of revision 3's 18 findings: 4 closed, 13 closed in part, 1 not closed (a room's approver
list replaced whole). 8 regressions in the changed text, 7 of them HIGH. Blockers in four groups: authority and
credentials; accurate write outcomes (Send on Behalf above all); permissions and rooms; audit recovery.

The supervisor's reading (2026-12-01): four reviews, and the document still does not converge. The findings
that keep coming back sit in machinery the owner never asked for, added by earlier revisions to answer
findings: a journal of writes in flight with a recovery pass (audit duplicates across midnight; ownership of a
live operation), an override for the Exchange Web Services address (a dev address promoted to prod; where the
key lives), a second route for Send on Behalf by writing the directory attribute (a different authority). The
Constitution asks for an audit event per mutation and says an audit failure must not make a completed
operation look failed; it asks for no crash recovery. REVISION 5: remove those three and state the limit each
leaves, then close the rest in the smallest way (scratchpad `brief-plan-delegates-5.md`). Nothing the owner
asked for is removed. Of the reviewer's four owner questions: the first (how he sets Send on Behalf on-premises
for a cloud mailbox today) is already put to him; the second falls with the removed route; the third and
fourth are answered by stating the limit and by the Send on Behalf contract.
## Session re-check, sixth round, merge 94cdeca4 - cross-family (Codex), one pass with the fail-open lens

Reviewer: codex-commercial / dispatched `gpt-6.2-astra` / xhigh; read-only, blind; base 19392aa0 .. head
27b72eac; 2026-12-01; capability proof passed. Verbatim: `.agents/review/session-recheck-dc6-codex-2026-12-01.md`.

Result: 3 HIGH (reviewer), 2 MEDIUM, 1 LOW. Triage by the supervisor (2026-12-01):

- F1 (reviewer HIGH): DECLINED. A second controller's "member" after a real failure of the first stands,
  replication lag included: it is the owner's request ("if one call fails, does it try a different one") and
  README's limits say so. The reviewer has raised it in three reviews; here it follows from the sixth round's
  repair that the reviewer itself asked for (a forced discovery counted under the domain it names). Reason
  recorded here; the next dispatch states the ruling so that it is not reported again.
- F3 (reviewer HIGH; supervisor MEDIUM): ADMITTED. The sixth round decides "inside the deadline" when the
  publication holds the lock, so a timely answer that waited for the lock is a timeout - and a timely DENIAL
  can then be covered by the older answer. A consequence of the fifth round's finding 1 repair.
- F2 (reviewer HIGH; supervisor LOW-MEDIUM, the shape is not shown to occur): ADMITTED. With every aggregate
  child walked, a transport error in one child makes "did not answer" of a failure whose other child shows a
  reply that is not a recognised answer. A consequence of the fifth round's finding 2 repair.
- F4 MEDIUM: ADMITTED in the small (a discovery is shared with a named waiter only when its answer's domain is
  the waiter's). F5 MEDIUM (the bound test can pass without proving which path settled): ADMITTED, repaired
  with F3's tests. F6 LOW (README): ADMITTED.

Three of the six follow from the previous round's repairs. SEVENTH ROUND, held to four narrow changes: an Opus
agent, worktree `dc7`, branch `fix/session-recheck-dc-retry-7` (scratchpad `brief-dc7.md`). Not part of the
like-for-like tally.
## Delegate Settings plan, revision 5 (1fee14ad, branch only) - cross-family (Codex), closure review of the diff

Reviewer: codex-commercial / dispatched `gpt-6.2-astra` / xhigh; read-only; base 29456a0e .. head 1fee14ad, the
plan file; 2026-12-01; capability proof passed. Verbatim:
`.agents/review/delegate-settings-plan-r5-codex-2026-12-01.md`.

Result: NOT ready, and CONVERGING. The three removals are accepted (the audit rule is met without a journal:
"None of this calls for a new journal"; no override; no direct directory write). Of the rows left open by the
fourth review most are closed. Ten findings remain, F1-F10 (6 HIGH, 4 MEDIUM), which the reviewer calls
bounded changes to the draft. The supervisor's triage (2026-12-01): accepted as written; two are decided by
recorded rulings and need no question - F1 (a side that sync already brought to the asked-for state: "both.
always both." means the second command is still sent, so revision 5's exception goes) and F4 (the
directory-read prerequisite binds every grant, built-in entries included; their exemption is from Prevent
Self-Grant only). The reviewer's two owner questions: the first is already with the owner (how he sets Send on
Behalf on-premises for a cloud mailbox today); the second is answered by the ruling. REVISION 6: ten bounded
changes and three wordings (scratchpad `brief-plan-delegates-6.md`), then a closure review again.
## Permissions: the OnPrem removal and the bare-name repair, merge 1c09e867 - cross-family (Codex), two passes

Reviewer: codex-commercial / dispatched `gpt-6.2-astra` / xhigh; read-only, blind; base 06a86d84 .. head
9f37993d; 2026-12-01; capability proof passed in both. Verbatim:
`.agents/review/permissions-r6-codex-2026-12-01.md`. Code written by Opus.

Result: no CRITICAL. General pass 3 HIGH, 1 MEDIUM, 3 LOW; narrow pass 1 HIGH, 2 MEDIUM (W1 = G3, W2 = G2, W3
is the earlier P12). Triage by the supervisor (2026-12-01), all ADMITTED:

- G3 = W1 HIGH, FAIL-OPEN, ON MASTER: the last repair stopped a bare word being taken for a Windows principal
  by its spelling, but the forest binder still resolves `Users` or `Administrators` to the built-in group's own
  directory object and binds it by GUID - the grant goes to `BUILTIN\Users`, the banner says "Users", and the
  categorical Prevent Self-Grant refusal is skipped. Repair: the SID of whatever was bound is checked against
  the list; a listed principal reached by a bare word is refused, naming what it resolved to.
- G1 HIGH: a CSV row's permission is asked before the mailbox's location is read; the on-premises write that
  follows the wait for a session is not asked again. (Before the removal, the on-premises check sat after the
  location read.) Repair: asked again immediately before the mutation, through the shared re-check piece.
- G2 = W2 HIGH/MEDIUM: the Send As side checks use the raw ask, not the run's remembered refusal; a refusal at
  a side does not stop later rows.
- G4 MEDIUM: rows after a refusal are still validated against the directory before being refused.
- G5, G6, G7 LOW.

Sent to the Opus agent in `r7` as a new Part 0, G3 first and alone in its commit. Not part of the tally.
## Emergency Disable, branch at 2af53163 (NOT merged) - cross-family (Codex), second pair of passes before merge

Reviewer: codex-commercial / dispatched `gpt-6.2-astra` / xhigh; read-only, blind; base d6f0c3b6 .. head
2af53163; 2026-12-01; capability proof passed in both. Verbatim:
`.agents/review/emergency-disable-h7b-codex-2026-12-01.md`.

Result: REQUEST CHANGES. General pass 6 HIGH, 8 MEDIUM, 3 LOW; narrow pass 5 HIGH, 6 MEDIUM, 2 LOW; about
twenty-two distinct (W1 = G1, W2 = G3, W4 = G5, W6 = G7, W7 = G9, W9 = G17, W10 = G13). The first pair found
twenty; this pair's are narrower and most sit at the edges of the first round's repairs: the cloud account
matched before the directory account is re-read (Sign out again); an account held without a GUID; the last
cloud read before the revoke not classified again; a source matched by a distinguished name, which can be
reused; one read after a lost answer making OK or FAILED; the controller located after the first read; the
sign-out's audit row; the stamp read-back; sentences. Triage by the supervisor (2026-12-01): ADMITTED as
written, none declined; evidence to be confirmed finding by finding by the repair agent, disputes back to the
supervisor. Direction given: the smallest correct change, and "NOT CONFIRMED with the sign-out owed" in
preference to new machinery. Repairs: an Opus agent on the branch (scratchpad `brief-h7-codex-2.md`); then the
trial merge, the gates and Codex again. Not part of the like-for-like tally.

OUTCOME (2026-12-01): every finding of this pair repaired on the branch (three Opus agents, one commit each
with a guard proof; G8 committed by the supervisor after its filtered tests passed), supervisor-gated at
055cf50d (11872 xUnit) and MERGED 91f3d488, app 2.37.45. The "Codex again" above was NOT run: the supervisor's
spend rule of 2026-12-01 (a repair of review findings is verified by gates and guard proofs, no further full
pass). So the repair range 2af53163..055cf50d is recorded UNREVIEWED, not clean.
## Session re-check, seventh round, merge ae05a111 - cross-family (Codex), one pass - AND THE LINE IS STOPPED HERE

Reviewer: codex-commercial / dispatched `gpt-6.2-astra` / xhigh; read-only, blind; base f448e540 .. head
e48cf3e1; 2026-12-01; capability proof passed. Verbatim: `.agents/review/session-recheck-dc7-codex-2026-12-01.md`.

Result: 3 HIGH (reviewer), 2 MEDIUM, 2 LOW - every one at the edge of the seventh round's own repairs. It is
the fifth review in a row of which that is true: rounds five, six and seven each repaired the previous
review's finding about a check at its 60-second bound, and each repair opened the next (decide under the lock
-> a timely answer lost to the lock -> an arrival time taken before the lock -> an older answer settling after
a newer one). THE SUPERVISOR STOPS THE ROUNDS HERE (2026-12-01) and records the triage; no eighth round is
dispatched. Reasons, finding by finding:

- F1 (reviewer HIGH), DECLINED as a defect to repair now: two tabs read the same account; A's "member" arrives
  just inside its 60 seconds, B's later read records "disabled" first, A settles on its own answer and stays
  open until its next check. What A keeps is one more interval (five minutes by default) on an answer that was
  true when it was read. The design's granularity is the interval: a tab whose check completed one second
  before the disablement keeps the same five minutes. Not a new exposure.
- F2 (reviewer HIGH), DECLINED likewise: an abandoned page request records a positive answer that arrived
  inside its bound; later page requests use it within the interval. That is what the answer cache is for; the
  answer is at most 60 seconds older than one recorded by a live request.
- F3 (reviewer HIGH), QUEUED LOW, not repaired: an aggregate of a received-reply protocol error and a reset,
  carried by an error record categorised ConnectionError, reads as "did not answer". No evidence the directory
  module produces the shape; the consequence is the accepted failover.
- F4 MEDIUM, QUEUED LOW: a discovery that omits its domain is still shared with a named waiter while the
  host's learned domain is stale - it needs the server's own domain to change while the app runs.
- F5 MEDIUM, QUEUED LOW: the classifier's walk can repeat work on aggregates whose children share exceptions.
- F6, F7 LOW (two sentences): queued; to be corrected with the next change that touches those files.

Why stopping is the correct thing and not a shortcut: four consecutive repair rounds each produced a HIGH in
the code they had just written; the remaining findings are bounded by one re-check interval or rest on shapes
not shown to occur; another round would again rewrite the same forty lines of the revalidator. The owner has
been asked (2026-12-01) whether to KEEP the retry or REMOVE it and has not answered; a removal would delete
most of the code these findings sit in. If he keeps it, the queued items stand as known limits in
`docs/SessionRecheckDcRetry-Plan.md` and README; if he removes it, the session re-check goes back to the
deployed behaviour. Not part of the like-for-like tally.
## Check-on-action plan, 4710017c (branch only) - cross-family (Codex), its one review

Reviewer: codex-commercial / dispatched `gpt-6.2-astra` / xhigh; read-only; base c2eb5148 .. head 4710017c;
2026-12-01; capability proof passed. Verbatim:
`.agents/review/session-check-on-action-plan-codex-2026-12-01.md`.

Result: NOT ready - 1 CRITICAL, 8 HIGH, 5 MEDIUM; no owner question. The supervisor's triage (2026-12-01):
accepted. The core of it: the draft gives one assurance for two things - an action refused before it starts,
and work already started that can still read or write - and its "unverified" (an anonymous principal handed to
callers) does not fail closed everywhere (finding 1: a calendar removal reaches Exchange after the check
failed). The supervisor's own error to record: he told the owner the change was "mostly removal"; without the
timer nothing cuts off work already admitted unless each write path asks again itself, and not every module is
on the shared ask yet (the second re-check batch). ONE revision by the planning agent (scratchpad
`brief-plan-session-check-2.md`): re-examine where the check lives - at the points where the application
already decides access (the policy handler, the shared ask, the page-request middleware) rather than in front
of every browser call - and state the limits truthfully. By the supervisor's spend rule the revision is
verified by the supervisor against the fourteen findings and is NOT reviewed again; then its exec summary goes
to the owner.
## Test temp cleanup, branch at 51cad915 (NOT merged) - cross-family (Codex), its one review

Reviewer: codex-commercial / dispatched `gpt-6.2-astra` / xhigh; read-only, blind; base 7382b6e9 .. head
51cad915; 2026-12-01; capability proof passed. Verbatim: `.agents/review/test-temp-cleanup-codex-2026-12-01.md`.

Result: BLOCK. 1 CRITICAL, 2 HIGH, 4 MEDIUM, 3 LOW, on a test-project-only change that deletes folders on a
host that also serves production. Triage by the supervisor (2026-12-01), each checked against the finding's
quoted lines:

- 1 CRITICAL (a suite root that is itself a junction sends the sweep into its target): ADMITTED IN PART. The
  precondition is a junction somebody made at `%TEMP%\ExchangeAdminWebTests` under the same account - the old
  code would already write test files into its target - so the severity is the reviewer's, not mine; the check
  costs three lines and is made. DECLINED: holding the directory identity against replacement during the
  sweep (an actor who can swap a folder in this account's temp can already do anything as this account).
- 2 HIGH (a matching name is taken for ownership; an untrusted temp location becomes the search root):
  ADMITTED. Exact shapes only, and a temp location that is not a plain local folder means no redirect, no
  sweep, no delete.
- 3 HIGH (a second run can delete a first run that is paused or old): ADMITTED. Each run holds an open lease
  file for the life of its process; a run folder is swept only when it is old AND the lease can be opened
  exclusively. Legacy `<guid>` folders (made by the old code, whose runs last under half an hour) stay on age.
- 4 MEDIUM (a failed environment update leaves a partial redirect): ADMITTED, as cheap hardening.
- 5 MEDIUM (teardown removes storage a child or exit handler still uses; the exit handler runs after a normal
  disposal): ADMITTED the run-once teardown. DECLINED a lease for child processes: no test starts a process
  that outlives the run.
- 6 MEDIUM (the redirect test fails on the fallback the fixture supports): ADMITTED.
- 7 MEDIUM (the boundary test can swallow its own assertion; two mutations it misses; no link case): ADMITTED.
- 8 LOW (the sweep can go on after disposal): ADMITTED - it stops between entries.
- 9 LOW (removal counts can be wrong under concurrency): DECLINED - nothing reads them.
- 10 LOW (the tripwire exempts the whole fixture file): ADMITTED - one call, in the teardown.

Repairs: the same Opus agent, resumed (scratchpad `brief-tmpfix-2.md`). By the spend rule the repair is
verified by gates and guard proofs, with no further Codex pass; the supervisor reads the delete guard and its
tests before the merge. Not part of the like-for-like tally.

OUTCOME (2026-12-01): the eight admitted items repaired by the same agent, one commit each with a guard proof
(each of the five safety checks removed in a mutation that failed a test), plus a warning fix and one defect the
first gate run exposed (the teardown loaded SQLite in a process that never used it and slowed its exit; fixed,
reproduced 1 in 25 before and 0 in 40 after, no mutation test). Agent-gated at e3ac0eed (11935 xUnit), the
supervisor read the delete guard, MERGED 6aacb272. No further Codex pass (spend rule): the repair range
51cad915..e3ac0eed is recorded UNREVIEWED, not clean.

## Re-check batch 2, family A first half, merge 7741de26 - cross-family (Codex), general pass and narrow write pass

Reviewer: codex-commercial / dispatched `gpt-6.2-astra` / xhigh; read-only, blind; base 6f56d317 .. head
7741de26; 2026-12-02; capability proof passed in both. Verbatim: `.agents/review/recheck-2a-codex-2026-12-02.md`.

Result: no CRITICAL. General: 1 HIGH, 3 MEDIUM, 3 LOW. Narrow: 1 MEDIUM (the general pass's 4 again), no
half-written state. Both found the placement sound: every Named Locations write and both DHCP changes are built
in full before the service's ask, and a refusal returns before anything is sent. Triage by the supervisor
(2026-12-02), the quoted lines read in the code:

- G1 (reviewer HIGH; supervisor LOW, DECLINED): a module disabled, or section access removed, between the
  ask's answer and the queued worker (or the dispatcher's continuation) is not caught - only the circuit's mark
  is read synchronously at the issue. True as quoted, and it is the shared piece's design, not this range's: the
  gap is one scheduling hop after a fresh read of the stores, a gap between the last check and the request
  leaving exists in any design, and the 2026-12-01 review (recheck-b, G1) settled that the synchronous last
  read is the mark. Before this merge these two modules asked once at the top of the click. Not changed.
- G2 (MEDIUM): ADMITTED - the Named Locations page returns from its markup at the availability guard before it
  renders the operation result, so a refusal for an unreadable store can show as "module is not configured".
- G3 (MEDIUM): ADMITTED - both README descriptions say an operator who lost access meanwhile is refused; the
  ask does not re-read directory group membership. Wording corrected; the rule added to the batch's common
  brief.
- G4 / narrow 1 (MEDIUM): ADMITTED - a 201 whose id is not a string throws in the shared create path and a
  country location that exists is audited and mailed as failed (the base did not read the id there).
- G5 (LOW): ADMITTED - the revocation case makes the operator anonymous, so a page wired to the wrong
  revocation object would pass; a case driving the real mark is added. Added to the common brief.
- G6 (LOW): DECLINED - refusals mailed no one before or after; the note is not made less true by this range.
- G7 (LOW): NOT APPLICABLE - the supervisor bumps the base version in the commit after the merge (0ac58f88).

Repairs: G2, G3, G4, G5 by the family A2 agent as four commits on `fix/recheck-before-write-2a2` (scratchpad
`brief-d2a-repairs.md`); by the spend rule they are verified by gates and guard proofs, no further pass. The
lessons (a reshaped send keeps the old outcome; test what the administrator sees; do not overstate what is
re-read; drive the real mark) are in `brief-d2-common.md` for the families still to come.

## Hybrid slice 8, branch at 337f1009 (NOT merged) - cross-family (Codex), its one review

Reviewer: codex-commercial / dispatched `gpt-6.2-astra` / xhigh; read-only, blind; base 3f3d504f .. head
337f1009; 2026-12-02; capability proof passed. Verbatim: `.agents/review/hybrid-8-codex-2026-12-02.md`.

Result: defects; 4 HIGH, 8 MEDIUM, 1 LOW. Found sound: the on-premises command is bound to the AD object GUID,
never the typed address; no fallback to Mailbox Permissions' secret; Mailbox Permissions unchanged; a
cloud-only mailbox opens nothing; a thrown remote error reaches "could not be read"; the sentence is withheld
on failed, partial-read-back and no-change results. Triage by the supervisor (2026-12-02):

Delegation Report (new in this slice):
- 1 (reviewer HIGH; supervisor MEDIUM, ADMITTED in part): the page asks its policy at load only, so an open
  page still reads after the module is disabled. Older than the slice for the cloud read; the slice adds a
  privileged on-premises read to it. Repair: the report asks its policy on submission, fail closed, before any
  read. DECLINED: a second ask before the session opens (a read, seconds later).
- 2 (reviewer HIGH; supervisor LOW, ADMITTED conditionally): the two sides are resolved separately from the
  typed address, so an alias moved between the reads mixes two mailboxes. A rename race inside one report run on
  a read-only page; repaired only if the binder's resolved identity can be handed to the cloud reads with a
  small change, otherwise recorded and left.
- 3 (MEDIUM, ADMITTED): the binder (shared directory-read credentials, Graph and the global catalog) runs
  before the module's own configuration is checked; README's prerequisites omit those credentials; the secret
  test replaces the whole binder. Repair: synced-or-not first, then the module's configuration, then the
  binding; README names the shared credentials; one test with the production binder and recording backends.
- 4 (MEDIUM, ADMITTED): a binding failure can be reported as "not configured", and the configuration is read
  twice, so a failed second read becomes "secret not set". Repair follows 3's order; one configuration snapshot.
- 5 (reviewer MEDIUM; supervisor LOW, ADMITTED in part): the credential is fetched before the throttle wait.
  Repair: fetched once the slot is held. DECLINED: a module-enabled check before connecting.
- 6 (MEDIUM, ADMITTED in part): a `Get-User` stage that yields nothing without an error would read as "no
  entries". Repair: the read establishes that the account resolved before an empty list is believed.
  DECLINED: rows missing `ExtendedRights` or `Deny` (shapes not shown to occur; the reader is Mailbox
  Permissions' and stays as it is).
- 7 (MEDIUM, ADMITTED): the cloud column drops Allow/Deny (older than the slice), so a denied trustee reads as
  a holder beside the new on-premises column. Repair: the cloud entry carries it; the note says "entry".
- 8 (MEDIUM, ADMITTED): README says every report is audited; a pool time-out leaves no row (older catch path).
  Repair: the failed lookup is recorded in the catch.

The sync sentence (new in this slice):
- 12 (MEDIUM, ADMITTED): "if <the object> is synced" does not establish that THIS change syncs (an attribute
  outside the mappings, a member out of scope). Repair: one plain sentence, true either way, no subject.
- 13 (LOW, ADMITTED): a mixed batch says "10 member(s) added" when one was added and nine were already there
  (older count); the changed count is used and the already-satisfied rows said apart.
- 11 (MEDIUM, DECLINED): a Licensing run with one protected row skipped and one updated shows the sentence. It
  is true of the row updated, and the banner counts the protected row.

Older defects the review found beside the slice, NOT the slice's - ADMITTED and ROUTED to re-check family G
(which reshapes those writes anyway), each a misreported or misdirected write:
- 9 (HIGH): both group modules' removal read-back filters by the group's DN and reads "no row" as "not a
  member", so a group renamed after the pre-check makes a failed removal read as done. Bind the write and the
  read-back to the group's GUID; establish the group was read.
- 10 (HIGH): Licensing checks the account by GUID and then writes by distinguished name with no read-back, so a
  DN reassigned in between gets the attribute. Write and read back by the verified GUID.

Repairs to the slice: a fresh Opus agent on the branch (scratchpad `brief-h8-repairs.md`); verified by gates
and guard proofs, no further Codex pass (spend rule). Not part of the like-for-like tally.

## Re-check batch 2: Cloud Password Reset, Out of Office, the family A repairs (008f7a53..ebc5faa0) - cross-family (Codex), general pass and narrow write pass

Reviewer: codex-commercial / dispatched `gpt-6.2-astra` / xhigh; read-only, blind; 2026-12-02; capability proof
passed in both. Verbatim: `.agents/review/recheck-2a23-codex-2026-12-02.md`.

Result: no CRITICAL. General: 2 HIGH, 5 MEDIUM, 3 LOW. Narrow: 1 HIGH, 3 MEDIUM, 1 LOW. Found sound by both:
each password-reset PATCH has its own ask after the token and the request are ready; a refusal before the save
stops both writes, one after it keeps the save and skips the password; Out of Office's retry asks again on the
new connection, its on-premises ask sits after the session and the command, and a refused write's cleanup
cannot run the queued command; the new revocation tests drive the real mark. Triage by the supervisor
(2026-12-02), quoted lines read in the code:

- G1 (reviewer HIGH; supervisor LOW; ADMITTED, ROUTED): the ask reads the circuit's current principal, and
  nothing compares it with the account that began the operation, so a circuit that reconnected under another
  account could finish the first operator's reset and reveal under its own grants, audited under the first.
  A property of the shared piece (every module's ask), not of this range; it needs a circuit taken over by a
  second authenticated account that itself holds the grants. Repair: `WritePermission` binds to the account of
  its first ask and refuses a later ask by another - its own small shared-piece slice.
- G2 / W4 (HIGH/MEDIUM): ADMITTED - the last repair made any success status a "Created"; only 201 confirms.
- G3 (MEDIUM): ADMITTED - a 201 whose body breaks in transfer throws and is audited as failed.
- G4 / W1 (MEDIUM/HIGH): ADMITTED - both pages `return;` inside an open element when unavailable (older than
  the range; the real renderer rejects the tree), the new tests read frames and so pass on it, and after a
  reveal-mode reset the page says the password "is shown below" without showing it. A sweep of every page for
  the same shape is asked for, report only.
- G5 / W2 (MEDIUM): ADMITTED - an unreadable check is recorded as `PermissionDenied` in the row and the mail,
  and a refusal after the employee-ID save stores "Nothing was written".
- W3 (MEDIUM): ADMITTED - a 504 on the save is "not saved" (older; the shared rule calls it outcome-unknown).
- G6 (MEDIUM): ADMITTED in part - the Named Locations guard decides from two reads; one snapshot. The Graph
  client factory's wording of an unreadable configuration is the owner's go item 6 (name the cause), not here.
- G7 (MEDIUM): ADMITTED - "is seen at the next session re-check" overstates (a failed directory read keeps the
  last answer; revalidation can be off): "detected by the next successful session re-check".
- G8 (LOW), G9 (LOW), G10 (LOW), W5 (LOW): ADMITTED - the first ordinary Out of Office denial lacks the refusal
  fields; a token failure is worded as "not configured"; the guide's list omits Out of Office; a logger that
  throws inside the classifying `try` turns a refusal into "sent".

Repairs: a fresh Opus agent, branch `fix/recheck-before-write-2-repairs` (scratchpad
`brief-d2a-repairs-2.md`), ten commits and the sweep; verified by gates and guard proofs, no further Codex pass
(spend rule). The lessons are item 11 of `brief-d2-common.md` and were sent to the family B agent in flight.

OUTCOME, hybrid slice 8 (2026-12-02): the ten admitted items repaired on the branch by one Opus agent (item 2
included: one recipient for both columns), supervisor-gated at 08eb5264 (12109 xUnit) and MERGED f6a0834b, app
2.37.51. No further Codex pass (spend rule): the repair range 337f1009..08eb5264 is recorded UNREVIEWED, not
clean. Findings 9 and 10 remain routed to re-check family G.

OUTCOME, re-check batch 2 review of 008f7a53..ebc5faa0 (2026-12-02): the ten admitted items repaired by one
Opus agent, supervisor-gated at b9eeacc4 (12194 xUnit), MERGED 6f837e35, app 2.37.52. No further Codex pass
(spend rule): the repair range is recorded UNREVIEWED, not clean. Its report-only sweep found six more pages
with a `return;` inside an open element; their repair is its own small slice (`brief-unavail.md`). G1 (the
write permission bound to the account of its first ask) is still queued as its own shared-piece slice.

OUTCOME, finding G1 of the review of 008f7a53..ebc5faa0 (2026-12-02): repaired in the shared piece by one Opus agent (the write's permission is bound to the account of its first ask), agent-gated at 7f25460b (12277 xUnit), MERGED 8466efaf, app 2.37.55. No Codex pass (spend rule): recorded UNREVIEWED, not clean.

## Re-check batch 2, families B and G (0d81722f..5906d1be) - cross-family (Codex), general pass and narrow write pass

Reviewer: codex-commercial / dispatched `gpt-6.2-astra` / xhigh; read-only, blind; 2026-12-02; capability proof
passed in both. Verbatim: `.agents/review/recheck-2bg-codex-2026-12-02.md`.

Result: no CRITICAL. General: 8 HIGH, 10 MEDIUM, 2 LOW. Narrow: 8 HIGH, 3 MEDIUM, 1 LOW (seven of them the
general pass's again). Found sound: the shared send returns before the write on a refusal; the account binding
carries through `Requiring`, `Also`, `ForTarget`, refuses a different SID and fails closed on none; the batch
loop stops at an operator-level refusal and keeps earlier outcomes; Licensing's acknowledged path writes and
reads back by GUID on one controller; the six not-configured pages close their containers. Triage by the
supervisor (2026-12-02), the quoted lines read:

THE COMMON CAUSE of the directory findings: the group modules and Licensing were moved to a GUID-addressed
WRITE while the checks around it still go by distinguished name, and the reads go to the domain name, not to
one controller. ADMITTED as one repair: everything about one operation - the group, the member, the access
list read, the cycle probe, the write and the read-back - is bound by objectGUID on ONE located writable
controller, and a bound object whose distinguished name is no longer the one its protection was checked on is
refused.
- G1 (HIGH): Self-Service Groups reads the group's access list by DN and writes by GUID. ADMITTED.
- G2 (HIGH): a GUID write follows an object moved into a protected OU on its earlier "not protected" answer
  (group modules, Licensing). ADMITTED - refuse when the bound object's DN changed since the check.
- G3 / W1 (HIGH): the member is still named by DN in the write and the read-back. ADMITTED.
- G4 (HIGH): the nesting-cycle probe filters by the target's DN. ADMITTED.
- W2 (HIGH): a batch resolves the group from its DN on every row. ADMITTED - the GUID once per batch.
- G9 / W3 (MEDIUM/HIGH): the read-back is two reads and any controller. ADMITTED.
- G8 (HIGH): a stopped batch reloads the member list on the refused operator's authority. ADMITTED - no
  reload after an operator-level refusal.
- G10 / W4 (MEDIUM/HIGH): Licensing returns "Error" on a write error without the read-back. ADMITTED.
- G11 (MEDIUM): a Licensing run whose writes were all refused at the send reports success. ADMITTED.
- W12 (LOW): a stopped batch's "not attempted" leaves out the refused item. ADMITTED.

Account Lockout Remediation (parked): G5 (HIGH; the first check is not the shared permission's, so the binding
starts at the send), G12 (MEDIUM), G13 / W10 (MEDIUM/HIGH; a mixed run drops the blocked user's row and mails
"0 failures"), W11 (MEDIUM). ALL ADMITTED.

Graph modules and Cloud Password Reset:
- G16 / W5 / W6 (MEDIUM/HIGH): M365 reads a 202 two ways and a lost reply as failed. ADMITTED.
- W7 (HIGH): an outcome the code knows to be unknown is still audited "Failed", mailed as a failure and
  listed "Not done" (Cloud Password Reset, Named Locations, M365, both group pages). ADMITTED - the audit's
  `Undetermined` and the outcome-unknown mail already exist.
- G17 (MEDIUM): the headers-first create waits without limit for its optional body. ADMITTED (the last repair
  introduced it).
- G7 (reviewer HIGH; supervisor MEDIUM): the revealed password is published without a check that the account
  is still the one that asked. ADMITTED - one ask through the bound permission before it is shown.
- G18 / W8 (MEDIUM/HIGH), G19 / W9 (LOW/MEDIUM), G20 (LOW): ADMITTED.
- G14, G15 (MEDIUM): Message Analysis queues under the asking operator's authority but the page-load
  account's name; an unreadable snapshot read queues a job with no grants. ADMITTED.

DECLINED: G6 (reviewer HIGH) - an account change after the final ask's answer and before the queued worker
issues the write. The same one-hop gap as the 2026-12-02 family A finding G1 and the 2026-12-01 recheck-b G1:
the synchronous last read at the issue is the circuit mark, by decision.

Repairs: three Opus agents, the group modules first (`brief-d2bg-ra.md`; it lifts the writable-controller
locate into one shared place), then Licensing with Account Lockout (`-rb`), and the Graph modules, Cloud
Password Reset and Message Analysis (`-rc`). Verified by gates and guard proofs; no further Codex pass (spend
rule). Lessons added to `brief-d2-common.md` as item 12 for the families still to come.

## Session check on action, slice 1, merge 17591c90 - cross-family (Codex), its one review

Reviewer: codex-commercial / dispatched `gpt-6.2-astra` / xhigh; read-only, blind; base c95379af .. head
17591c90; 2026-12-02; capability proof passed. Verbatim:
`.agents/review/session-check-slice1-codex-2026-12-02.md`.

Result: no CRITICAL; 2 HIGH, 5 MEDIUM, 4 LOW. Found sound: the reader is sent the requested SID and no
ordinary path serves one SID's answer to another; a disabled answer outranks retained groups; the interval is
measured on a monotonic clock from the lookup's start and expires at equality; a failed lookup does not refresh
an old answer; joined waiters share an outcome and one waiter's cancellation leaves the lookup to the others;
the sweep skips active lookups; an Unverified or Refused page request is a 403 that never initialises the page.
Triage by the supervisor (2026-12-02), the quoted lines read:

- 1 (HIGH, ADMITTED): the plan kept two sets of recorded answers until slice 4 (the page requests' new store
  and the old revalidator's). So a refusal one path has just seen - the account disabled - does not unseat the
  other path's older confirmation: a tab is ended and every reload still prerenders until the page answer ages
  out; and the reverse through the circuit's fallback. Before this slice both paths read the same facts. The
  plan's stated cost of two stores was "one extra lookup"; this cost it did not state. Repair, inside the
  plan's scope (no change to what the owner approved): a newer directory observation for a SID supersedes the
  older one in BOTH stores, whichever path made it; the timer, the fallback and the count stay as they are.
- 2 (HIGH, ADMITTED): a caller's time-out clears the per-account lookup while the directory reader still holds
  its slot until the native command exits; four such reads for one account take all four slots. Repair: the
  per-account reservation is kept until the reader has let go; each caller is still Unverified at its own
  deadline.
- 3 (MEDIUM, ADMITTED): the 60 seconds start when the queued worker runs, not when the lookup was stamped, so
  an answer can be published - and reused - more than 60 seconds after its recorded start. One absolute
  deadline from creation.
- 4 (MEDIUM, ADMITTED): a request that timed out or disconnected while its preparation was blocked still starts
  a lookup when the preparation returns, and the audit detail blames the directory. Check the caller before
  admitting new work; name a preparation time-out as that.
- 5 (MEDIUM, ADMITTED): a reload that arrives during another's re-read of a recorded refusal takes the recorded
  answer, then starts a second lookup instead of sharing the first's outcome.
- README overstates what follows a removal, and its "at most one read per account per interval" (MEDIUM, LOW):
  ADMITTED - both rewritten to what the code does.
- Tests (MEDIUM, LOW, LOW): several page tests still drive the retired entry point; two timing tests can pass
  for the wrong reason; the two-account test cannot see a lookup sent with the wrong SID. ADMITTED.
- Base version (LOW): NOT APPLICABLE - bumped in the commit after the merge (676988d0).
- Noted by the reviewer as older than the range and left: an account holding none of the app's groups is never
  looked up (the plan's exec summary says so); the refusal writer re-reads the identity's name.

Repairs: a fresh Opus agent, branch `fix/session-check-slice1-repairs` (scratchpad `brief-sca1r.md`), before
slice 2 starts (slice 2 builds on the piece these change). Verified by gates and guard proofs; no further Codex
pass (spend rule). Slice 2 gets its own one review.

## Re-check batch 2: Migration and family F (4980e5f8..455a465c) - cross-family (Codex), general pass and narrow write pass

Reviewer: codex-commercial / dispatched `gpt-6.2-astra` / xhigh; read-only, blind; 2026-12-02; capability proof
passed in both. Verbatim: `.agents/review/recheck-2cf-codex-2026-12-02.md`.

Result: no CRITICAL. General: 3 HIGH, 8 MEDIUM, 2 LOW. Narrow: 3 HIGH, 5 MEDIUM (five of them the general
pass's again). Found sound: `MigrationCreate` and `MigrationManage` require the main permission too; a refusal
before `New-MigrationBatch` sends nothing and one after it keeps the batch and names the option left unapplied;
a lost reply on the create is told from a refusal; the approval checks before each planned command and keeps the
applied and unattempted steps; a two-sided Send As whose second side is refused keeps and names the first; the
Calendar fallback asks again before the Add; Out of Office carries the validator's matched rules.
Triage by the supervisor (2026-12-02), the quoted lines read:

MIGRATION
- General HIGH 1, first half (the queued worker issues on the circuit mark only after the ask's answer):
  DECLINED - the one-hop gap, as in the three earlier reviews. Second half (the create copies the servicer
  notes and builds the CSV bytes AFTER its ask, before `New-MigrationBatch`): ADMITTED - the payload is built
  first, the ask is the last step.
- W1 (HIGH): the create's `Start-` and `Set- -CompleteAfter` address the batch by NAME after a wait; a batch
  deleted and its name reused meanwhile is started or set to auto-complete. ADMITTED - the follow-ups use the
  identity the create returned; without one the create is reported and the options are left unapplied.
- G / W2 (MEDIUM/HIGH): a completion time checked before the ask can be past when sent, which Exchange takes
  as "complete at once", while the page says scheduled. ADMITTED - checked again on each issuing attempt.
- W3 (HIGH): a stopped bulk run counts a part-way approval and a lost reply as "refused". ADMITTED - separate
  counts.
- G (MEDIUM): a stopped run skips the reload that also invalidated cached reports, so a report from before an
  accepted write stays downloadable. ADMITTED.
- G (MEDIUM): a refusal before the create drops the protected-mailbox exclusions already found. ADMITTED.
- G (MEDIUM), two: the report export queues a job when its snapshot read fails; its owner falls back to the
  page-load account when the asked operator has no name. ADMITTED.
- G (LOW): a known protected mailbox whose servicer entry cannot be read is filed "could not be verified as
  unprotected", with the wrong advice. ADMITTED.
- G / W5 (LOW/MEDIUM): a row refused mid-run says "nothing was done" to the whole selection; README promises
  `refusedAt` on the first denial too. ADMITTED.

CALENDAR AND MAILBOX PERMISSIONS
- General HIGH 2: a Send As whose cloud command is the change's first write checks the cancellation token
  before the new ask, not after: cancelled during the ask, it still writes. ADMITTED.
- General HIGH 3 / W4: both CSV loops wrap one 30-second bound in another; the outer can time out with the
  row's refusal still unset, the run is not stopped and later rows write. ADMITTED - one typed refusal, kept.
- G / W7 (MEDIUM): a Send As that was withheld is recorded `Failed` ("sent and refused"). ADMITTED -
  `NotAttempted`.
- W6 (MEDIUM): in a partial result a Full Access that Exchange answered unchanged is said as granted or
  removed. ADMITTED.
- G / W8 (MEDIUM): a refusal before the Add that follows a Set "no entry" records `mutationAttempted` false
  though the Set was sent. ADMITTED.
- G (reviewer MEDIUM; supervisor LOW): one final servicer note is recorded for both rights though the grant may
  have changed between them. ADMITTED - the note that held at each right's ask.

Repairs: two Opus agents - Migration (`brief-d2cf-rd.md`) and the permissions modules (`brief-d2cf-re.md`,
which also takes the takeover agent's two stated gaps where they are small). Verified by gates and guard
proofs; no further Codex pass (spend rule). New lessons added to `brief-d2-common.md` as item 13.

OUTCOME, session check slice 1 review (2026-12-02): the seven admitted items repaired by one Opus agent,
supervisor-gated at f3c100f6 (12445 xUnit), MERGED 22d4b924, app 2.37.58. No further Codex pass (spend rule):
the repair range is recorded UNREVIEWED, not clean. Slice 2 is built on it and gets its own one review.

OUTCOME, families B and G review, the group modules (RA) (2026-12-02): the ten admitted items repaired, then
corrected by the supervisor's order after reading [MS-ADTS] 3.1.1.3.1.2.4 (the alternative DN form `<GUID=...>`
kept only as the member value of the write; every filter and search base by the object's current name read by
objectGUID, re-read once after the search). Supervisor-gated at fa0b6735 (12544 xUnit), MERGED 5dbc7727, app
2.37.59. No further Codex pass (spend rule): recorded UNREVIEWED, not clean. RB (Licensing, Account Lockout)
and RC (the Graph modules, Cloud Password Reset, Message Analysis) are still in flight.

OUTCOME, Migration and family F review, the permissions modules (RE) (2026-12-02): six of the seven items
repaired (the servicer note per right is queued LOW: it needs a field on the shared `PermissionResult`),
supervisor-gated at a524c429 (12564 xUnit), MERGED 5bb1d5b5, app 2.37.60. No further Codex pass (spend rule):
recorded UNREVIEWED, not clean. The Migration half (RD) and the Graph modules' half of the families B and G
review (RC) are complete on their branches and in the supervisor's combined trial gate.

OUTCOME, the Graph modules (RC, families B and G review) and Migration (RD, Migration and family F review)
(2026-12-02): every admitted item repaired on each branch, gated together by the supervisor on one trial tree
(12626 xUnit), MERGED 966a576b and 238edc9d, app 2.37.61. No further Codex pass (spend rule): recorded
UNREVIEWED, not clean.

## Session check on action, slice 2, merge 68fa4902 - cross-family (Codex), its one review

Reviewer: codex-commercial / dispatched `gpt-6.2-astra` / xhigh; read-only, blind; base 25f91d00 .. head
68fa4902; 2026-12-02; capability proof passed. Verbatim:
`.agents/review/session-check-slice2-codex-2026-12-02.md`.

Result: no CRITICAL; 7 HIGH, 5 MEDIUM. Found sound: for a single-identity principal both module grant paths
reach the directory check; empty group lists and disabled modules refuse early; a missing or malformed account
SID is unreadable; a disabled account or absent membership is an ordinary denial; failed, cancelled and
timed-out lookups never fall through to a grant; the off switch is honoured; no current caller passes a page's
`HttpContext` as its resource to reach the page-request exemption; no `AuthorizeAsync` exception handler grants
on the exception; the changed Migration and CSV assertions check real command counts.
Triage by the supervisor (2026-12-02), the quoted lines read:

IN THE SHARED CODE OF THE SLICE (repair agent A):
- 1 (HIGH, ADMITTED): an admin policy passed on the sign-in by a NAME-form group claim is granted when the
  directory confirms any OTHER grant the token holds: the confirmed grants are not required to include a SID of
  the admin list. With SID-form claims the session comparison already refuses a removed admin group; the gap is
  the name form. Repair: the directory's confirmation must include a group that satisfied this policy.
- 2 (reviewer HIGH; supervisor MEDIUM, ADMITTED): the name, the primary SID and the group claims are read
  across all of a principal's identities. The app's principals carry one Windows identity, so this is not
  reachable today; it is made fail closed (an ambiguous account is unreadable), in the handler and in the
  shared re-check's account read.
- 3 (HIGH, ADMITTED): a waiter of a lookup is handed that lookup's own answer even when the store has since
  recorded a newer one (the account disabled, read by another path meanwhile). Waiters get the winning answer.
- 4 (HIGH, ADMITTED): module enablement and the section's groups are read before the directory wait and not
  again after it, so a module disabled or a grant removed during the wait still authorises. Re-read after a
  wait that really waited.
- 9 (MEDIUM, ADMITTED): a granular policy whose granular requirement is definitely denied is reported
  unreadable when the main requirement's lookup failed. A definite denial takes precedence.
- 11 (MEDIUM, ADMITTED in part): every admin-policy evaluation prepares the whole grant inventory (store
  reads, synchronous name translation) on a new pool thread; under a stalled name lookup these pile up.
  Concurrent preparations are shared and bounded. DECLINED: the synchronous ask inside an Exchange command
  worker (bounded at 30 seconds, immediate on a usable answer; the re-check's design).
- 12 (MEDIUM, ADMITTED): README says every permission decision needs the directory's answer; a queued job's
  per-row check and a protected-principal servicer grant are decided on the sign-in's groups. README scoped.
  QUEUED as its own piece: the servicer grant decided on the directory's answer.

IN PAGES, OPENED BY THE SLICE (repair agent B):
- 7 (HIGH, ADMITTED): the handler can now make a page's own `OnInitializedAsync` check WAIT; controls rendered
  before that verdict can be used meanwhile - Migration's status tab issues an Exchange read; the recipient
  autocomplete on Calendar and Mailbox Permissions issues `Get-Recipient`. Every page is swept for a control
  reachable before its own verdict, and gated.
- 6 (HIGH, ADMITTED): Bulk Jobs marks its check complete on failure, which removes its only render guard and
  exposes a refresh that reads every module's jobs.
- 5 (HIGH, ADMITTED): Module Config's delegated module-admin branch decides on the sign-in's groups alone, so
  a save refused by the directory-backed admin check is still allowed through it.

NOT REPAIRED HERE:
- 8 (MEDIUM, DECLINED AS THE PLAN STATES IT): pages that test only `Succeeded` say "denied" for a check that
  could not be made. The plan's exec summary, which the owner approved, says exactly this ("Outside those six
  pages a check that could not be made reads as 'denied'; the notice gives the reason"); the notice is slice 3,
  and the re-check batch is moving those pages to the shared permission one by one.
- 10 (MEDIUM, ADMITTED, ROUTED): Mailbox Permissions' Send As alone on a synced on-premises mailbox claims
  the write before its reads, so the after-a-write wording can appear before any mutation (and a cancel during
  the second ask is not seen - the permissions repair agent's stated gap). Its own small repair in that module.

Repairs: two Opus agents (`brief-sca2r.md`, `brief-sca2p.md`), before slice 3 starts. Verified by gates and
guard proofs; no further Codex pass (spend rule). Slice 3 gets its own one review.

OUTCOME, families B and G review, Licensing Updates and Account Lockout Remediation (RB) (2026-12-02): all ten
items repaired, none disputed; the supervisor read the two services' diffs against the brief. Supervisor-gated at
3ee6d7b5 (master 2.37.62 merged; 12653 xUnit = 12645 + 8), MERGED 50a08f00; Licensing Updates 1.1.21, Account
Lockout Remediation 1.3.12; no base app version (no app-wide code changed). No further Codex pass (spend rule):
recorded UNREVIEWED, not clean. With this the 2bg review's repairs are complete (RA, RB, RC).

## Re-check batch 2, family E, Emergency Disable, merge 2e98398a - cross-family (Codex), its one review

Reviewer: codex-commercial / dispatched `gpt-6.2-astra` / xhigh; read-only, blind; base 282e4b4b .. head
2e98398a; 2026-12-02; a general pass (G) and a narrow write pass (W); capability proof passed in both. Verbatim:
`.agents/review/recheck-2e-codex-2026-12-02.md`.

Result: no CRITICAL. General: 5 HIGH, 5 MEDIUM, 2 LOW. Write pass: 4 HIGH, 4 MEDIUM (six of the eight are the
general pass's, seen from the outcome side). Found sound: a missing authority, an unreadable store, a timed-out
or cancelled ask refuse the write; after an earlier write the refusal reaches the closing path and the AD slot
is released; a refusal at the first write closes the begun operation under its operation id with
`mutationAttempted` false and no notice; a refusal at the stamp keeps the move and gives the stamp its own NOT
MADE row; Sign out again refused sends nothing and says the sign-out is still owed; each Graph write is prepared
before its ask and handed straight to the send; a revoke needs `value: true`.
Triage by the supervisor (2026-12-02), the quoted lines read:

- G1 / W1 (HIGH, ADMITTED): the four directory writes are verified, then built with the account's distinguished
  name as their identity, then the ask is awaited, then they are sent: an account renamed and its name reused
  during the ask is written to in place of the checked one. Before the range verification and send were one
  step on one worker. Repair: every write by the objectGUID, and the account verified by objectGUID with its
  name compared on the issuing worker with nothing awaited before the send.
- G2 (HIGH, ADMITTED; the supervisor had noted it at the merge): the new moved-account comparison reads the
  account BY the name it compares, so an ordinary move makes the read fail instead - the step is FAILED, no
  refusal is set, and the run goes on to the cloud writes on a protection decision made where the account no
  longer is. Its test's stand-in resolves the old name before it changes the answer. Repair with G1; the
  stand-in moves the object first.
- G3 (HIGH by the reviewer; DECLINED, the fifth time): a grant removed between the ask's answer and the queued
  worker. The synchronous last read at issue is the circuit's mark, by design; the store is not read on the
  issuing thread.
- G4 / W3b (HIGH, ADMITTED): a refusal's owed decision takes "the cloud disable step is not OK" for "the cloud
  account is enabled", so a cloud account already disabled whose revoke was withheld can end `NotNeeded`.
- G5 / W3a (HIGH, ADMITTED): `syncStopped` is applied after the revoke's refusal exit, so a refused run tells
  the security team to wait for a sync the service has just seen stopped.
- G6 / W2 / W6 (ADMITTED): refusal rows built before `disabledOnPremises` is set say "The on-premises disable was
  NOT made" beside `DisableAD = OK`; the directory-change refusal says "nothing was written" after a write.
- G7 (MEDIUM, ADMITTED; older than the range on the stopped path, now reachable by a refusal): a sign-out owed
  BY HAND is recorded but not shown - the step is added only for the states the page's button can settle.
- G8 / W7 (MEDIUM, ADMITTED): the lockdown stamp replaces Notes with a value built before the ask; an edit made
  during the ask is erased and the stamp reports success.
- G9 (MEDIUM, ADMITTED): the closing audit names the servicer grant captured before the first write, not the
  one the writes' asks actually held.
- G10 (MEDIUM, ADMITTED): a Graph request is counted as a send of the run before its stage is known; one
  proven not sent turns a nothing-written refusal into a partial-run notice.
- G11 (LOW, ADMITTED in part): README says an ask does not re-read directory membership; since the session
  check's slice 2 a policy evaluation may. README corrected. DECLINED: a change to the confirmation text (the
  result says it when it happens; the mechanism is README's).
- G12 (LOW, NOT A DEFECT): the base version was bumped after the merge (27fe426b, 2.37.63), outside the range.
- W4 (HIGH by the reviewer; supervisor MEDIUM, ADMITTED): Sign out again says Done on a revoke that succeeded
  though the account it assessed as disabled was re-enabled during the ask. The disabled condition is read
  again before the obligation is closed.
- W5 (MEDIUM, ADMITTED): a refusal's closing audit row carries the refusal as its detail and drops the per-step
  summary, so a password reset not confirmed is not on the row. Per-step outcomes go in the row's own fields.
- W8 (MEDIUM, ADMITTED): a first-write refusal says "It is still enabled on-premises" from the snapshot taken
  before it. It says what this run did not do and the state as last read.
- OLDER THAN THE RANGE, the reviewer's three: `AttemptAsync` inherits an unbounded response-body read (a stalled
  body after an AD write would hold the closing row) - ADMITTED into this repair, since the module now depends
  on it; the begun row's audit write is not checked, and a locator failure still permits writes that are not
  pinned to a controller - QUEUED (the second is the module's choice for an emergency: it writes rather than
  refuse).

Repairs: one Opus agent (`brief-d2e-repairs.md`). Verified by gates and guard proofs; no further Codex pass
(spend rule): the repair range will be recorded UNREVIEWED, not clean.

OUTCOME, session check slice 2 review, the pages (findings 6 and 7) (2026-12-02): repaired on every page that
needed it (Migration, Calendar Permissions, Mailbox Permissions, Out of Office, Recipient Lookup, Message
Analysis, Bulk Jobs), all 36 pages swept; the supervisor read the Bulk Jobs and Migration diffs. Gates on the
merged tree at f27f8529 (12690 xUnit), MERGED ccd4d6ae, app 2.37.64. No further Codex pass (spend rule):
recorded UNREVIEWED, not clean. The shared-code repairs of the same review (agent A) are still in flight.

## Re-check batch 2, family D, Conference Rooms, merge ed7aa620 - cross-family (Codex), its one review

Reviewer: codex-commercial / dispatched `gpt-6.2-astra` / xhigh; read-only, blind; base a3c8c8a7 .. head
ed7aa620; 2026-12-02; a general pass (G) and a narrow write pass (W); capability proof passed in both. Verbatim:
`.agents/review/recheck-2d-codex-2026-12-02.md`.

Result: no CRITICAL. General: 3 HIGH, 7 MEDIUM, 1 LOW. Write pass: 2 HIGH, 4 MEDIUM, 1 LOW (five of the seven
are the general pass's). Found sound: Room Type's Exchange writes, the fallback from Set- to
Add-MailboxFolderPermission included, each check the built command before the invoke; the on-premises mail
tip, AD attribute and synced-list writes check after credential, session and target resolution; a lost
list-create reply stops the add; both CSV submits take owner and snapshot from the account the final ask read
and an unreadable store queues nothing; a refusal before the first Set-Place sends nothing; a synced Room Type
apply refused at the tag keeps the completed mail tip; the protection exemption and the runner's own per-row
check were respected.
Triage by the supervisor (2026-12-02):

- G1 (HIGH by the reviewer; supervisor MEDIUM, ADMITTED): Set-Place and the time zone are claimed by the
  shared runner before the callback, and the callback writes its trace step (a synchronous file write under a
  lock) before the invoke. The claim moves to immediately before the invoke, on every retry too.
- G2 (HIGH by the reviewer; supervisor MEDIUM, ADMITTED): Cancel and Remove reduce their ask to a bool and
  then write the job store on the dispatcher's continuation with no claim at issue. They go through the
  shared send, as the CSV submits do.
- G3 / W1 (HIGH, ADMITTED): Room Type decides "refused before any write" from what was WRITTEN or UNKNOWN, so
  a removal command Exchange refused, or one answered already-gone after a retry, is forgotten: the audit says
  `mutationAttempted` false and no notice is sent though a command went out. Commands issued are tracked apart
  from their outcome; a removal whose follow-up read failed gets its own outcome, not "not removed".
- W2 (HIGH, ADMITTED): a room-list add whose reply was lost is filed failed, with advice to change two AD
  attributes, when its error text carries the non-room-mailbox wording. The structure of a lost reply takes
  precedence; the AD advice is for a confirmed refusal only.
- G4 / W5 (MEDIUM, ADMITTED): the time zone and the working hours share one tracker, which keeps its strongest
  reading - a lost-then-confirmed time zone makes a definite refusal of the working hours read "not known".
  One tracker per write, as Room Type's `SendWrite`.
- G5 / W3 (MEDIUM, ADMITTED): the Set-Place read-back takes a property the answer omits for an empty value,
  and compares text ("02" against 2). A property sent must be present and compare as its type; otherwise not
  confirmed.
- G6 (MEDIUM, ADMITTED): a CSV submit can queue a job whose snapshot holds none of the operator's groups (the
  grant removed between the policy read and the snapshot read); every row is then refused by the runner while
  the page said submitted. An empty snapshot queues nothing and is a refusal. The same question is put to the
  two references (Message Analysis, Migration's report export): reported, not repaired here.
- G7 (MEDIUM, ADMITTED): the page's `currentUser` field is rewritten by any click's ask; an operation in
  flight then audits and mails under another name. Each operation carries the actor its first ask read.
- G8 / W4 (MEDIUM, ADMITTED): partial messages say "City/State/Country were set" when none were asked for and
  no directory write was sent.
- G9 / W6 (MEDIUM, ADMITTED): a room list created and then an add not confirmed: the creation is only in the
  step list (a queued row drops it), and a membership read that failed reads as "the list did not show the
  room". Present, absent and unreadable are three answers; the creation is in every later summary.
- G10 (MEDIUM, ADMITTED): the read-backs use a tracker that is thrown away, so a session they found broken
  goes back to the pool. Its health flags are carried to the run's tracker.
- G11 / W7 (LOW, ADMITTED): README says every click asks before the room is read (the CSV preview reads
  without it) and that a lost Finder reply is mailed NOT CONFIRMED (a CSV job's completion mail says FAILED
  with zero failed rows). README scoped; the job's completion mail says NOT CONFIRMED when its only incomplete
  rows are outcomes not known; a hover tip on the "?" step marker.

Repairs: one Opus agent (`brief-d2d-repairs.md`). Verified by gates and guard proofs; no further Codex pass
(spend rule): the repair range will be recorded UNREVIEWED, not clean.

OUTCOME, session check slice 2 review, the shared code (findings 1, 2, 3, 4, 5, 9, 11 in part, 12) (2026-12-02):
all eight items repaired, one commit each; the supervisor read the account rule, the unreadable/denial
classification and how a denial is recorded. One combined supervisor gate at d83e084c (12772 xUnit), MERGED
193f0501, app 2.37.65. No further Codex pass (spend rule): recorded UNREVIEWED, not clean. Open from this
review: finding 10 (QUEUED, Mailbox Permissions) and the servicer grant on the directory's answer (QUEUED);
finding 8 is slice 3's notice. Slice 3 is built on this and gets its own one review.

## Session check on action, slice 3, merge 4555a33f - cross-family (Codex), its one review

Reviewer: codex-commercial / dispatched `gpt-6.2-astra` / xhigh; read-only, blind; base e0444cd3 .. head
4555a33f; 2026-12-02; one general pass with the fail-open lens; capability proof passed. Verbatim:
`.agents/review/session-check-slice3-codex-2026-12-02.md`.

Result: no CRITICAL; 5 HIGH, 3 MEDIUM, 2 LOW. Found sound: with a stable principal and answer the fast path
checks the exact recorded answer and its age, and expiry at the interval forces a check; overlapping waiters
share one check and start once, in order; a directory refusal marks the revocation before it audits and signs
out; an ordinary could-not-be-made drops the batch, keeps the principal and grants, writes one audit line
while the notice is up; disposal releases a wait; a provider that is not this app's is refused; the off switch
bypasses the check.
Triage by the supervisor (2026-12-02):

IN THE CODE, REPAIRED NOW (one Opus agent, `brief-sca3r.md`):
- 1 (HIGH, ADMITTED): the host's hand-over of a principal raises the generation before it publishes the new
  authentication state, so a check started in between reads the NEW generation with the OLD principal and can
  mark the tab fresh for the replacement on the old account's answer; and a refusal is applied with no
  generation test, so an old account's "no" can end the replacement's session. Generation and state are
  published as one snapshot; every outcome is applied only if its snapshot still owns the tab.
- 2 (HIGH, ADMITTED): a batch keeps taking arrivals while it drains on a verdict computed once; an activity
  that arrives after a removal was recorded elsewhere, or after the principal was replaced, runs on the old
  confirmation. Membership closes when the verdict arrives; what arrives later is decided afresh, behind the
  drain, in order.
- 3 (HIGH, ADMITTED): an opened tab whose principal is not authenticated is answered Confirmed; an
  authenticated principal whose account is ambiguous is released though nothing was confirmed for it
  (`Prepare` still reads the primary SID across identities). Nothing is released for a principal with no one
  identifiable account.
- 7 (MEDIUM, ADMITTED): the 60 seconds are per step (the state read, then the directory check, both again on a
  replaced principal), not for the wait as a whole. One deadline per batch.
- 9 (LOW, ADMITTED): the timer's genuine confirmation does not take the notice down.
- 10 (LOW, ADMITTED): the new tests leave live providers (and their timers) behind.

A DESIGN QUESTION FOR THE OWNER (not repaired until he answers; recorded whole in `.agents/state.md`):
- 4, 5, 6 and 8 are one thing. The gate cannot tell a click from the browser's other messages, so when a check
  could not be made it drops them all - as the plan states. What the plan did not weigh: (4) a dropped tick or
  typed value leaves the form on screen out of step with what the server holds, and a later confirmed write
  uses the server's value (Cloud Password Reset's "require a change at next sign-in" box is the reviewer's
  example); (5) ten dropped repaint acknowledgements stop the tab repainting for good - the browser never
  sends them again - while clicks on that tab still run once the directory answers; (6) a dropped reply to a
  download makes the server report a delivered file as failed and skip its audit row; (8) during an outage
  every click or acknowledgement starts another lookup and another warning line. The supervisor's
  recommendation: after a check that could not be made, the tab takes nothing further until it is reloaded,
  and the notice says so. That changes what the owner approved ("try again in a moment"), so it is his.

Repairs of 1, 2, 3, 7, 9, 10: verified by gates and guard proofs; no further Codex pass (spend rule):
recorded UNREVIEWED, not clean.

OUTCOME, family E review, Emergency Disable (2026-12-02): the twelve admitted items repaired, none disputed, and
one correction ordered by the supervisor on the hand-back (a directory that cannot be REACHED fails that
on-premises step and the cloud containment still goes; only a directory that ANSWERS with a change stops the
run). Gates on the merged tree at 1164da4c (12816 xUnit), MERGED 04924890, app 2.37.67, Emergency Disable 1.9.2.
No further Codex pass (spend rule): recorded UNREVIEWED, not clean. Queued from this review, older than the
range: the begun row's audit write is not checked; writes not pinned to a controller when the locator fails.

OUTCOME, family D review, Conference Rooms (2026-12-02): the twelve admitted items repaired, none disputed.
Supervisor-gated at 48acef5a (12849 xUnit), MERGED 42bad12a, app 2.37.68, Conference Rooms 2.22.5. No further
Codex pass (spend rule): recorded UNREVIEWED, not clean. Found by the repair in two other modules and queued:
a job submitted on a snapshot that holds none of the operator's groups (Message Analysis, Migration's report
export).

OUTCOME, session check slice 3 review, findings 1, 2, 3, 7, 9, 10 (2026-12-02): repaired, one commit each, none
disputed. Gates on the merged tree at 88a028f3 (12864 xUnit), MERGED 82ed5c05, app 2.37.69. No further Codex
pass (spend rule): recorded UNREVIEWED, not clean. Findings 4, 5, 6 and 8 wait on the owner's decision about
what a tab does after a check that could not be made (`.agents/state.md`, "OPEN OWNER DECISION").

## Re-check batch 2, family H, the admin pages, merge 87bdab26 - cross-family (Codex), its one review

Reviewer: codex-commercial / dispatched `gpt-6.2-astra` / xhigh; read-only, blind; base 3a0bf5ea .. head
87bdab26; 2026-12-02; one general pass with the fail-open lens; capability proof passed. Verbatim:
`.agents/review/recheck-2h-codex-2026-12-02.md`.

Result: no CRITICAL; 1 HIGH, 6 MEDIUM, 5 LOW. Found sound: the global-only saves use the plain policy; for the
three stand-alone either-or uses a genuine alternative grant is enough, two definite denials refuse, an
unverified alternative cannot grant; no page path gives a delegated module admin the global-only status,
section-access or module-admin saves; each Verify retry asks afresh after the first transaction rolled back; a
refusal before the first Secret ID skips the second; a refused pool drain keeps the saved connection settings
and warns; the tripwire's new matcher finds the wrapped declaration and all 14 saves.
Triage by the supervisor (2026-12-02):

- 1 (HIGH, ADMITTED in part): the delegated grant is confirmed against the list of the module's admin groups
  captured BEFORE the directory wait; a grant removed during the wait still confirms. The list is read again
  after a wait and the confirmation held against it. DECLINED (the sixth time): the hop between the ask's
  answer and the queued worker, and a check inside the write's transaction.
- 2 (MEDIUM, ADMITTED): `RequiringEither` installs its either-or as the authorization service of the WHOLE
  derived permission, so a second, plain requirement of the same policy name (or an `Also` that asks it) is
  answered by the either-or too. No page composes them today. The alternative is held on its own requirement.
- 3 (MEDIUM, ADMITTED): a module-admin store that cannot be read is answered "refused" and shown as a denial.
  It is "could not be re-checked".
- 4 (MEDIUM, ADMITTED): a Verify press writes its audit row and then its last-verified line, and a failure of
  that write is only logged. The line is written first and the row and the page say whether it was saved.
- 5 (MEDIUM, ADMITTED): section access's display-name write swallows a store failure (the page says "Section
  access saved.") and after a partial save the baseline moves, so Save cannot retry the names. The real outcome
  is returned and the names stay pending.
- 6 (MEDIUM, ADMITTED): a pool drain refused at its ask is audited by the general settings-refusal helper
  under another action name, as a failed settings change. It is recorded under the drain's own action.
- 7 (MEDIUM, ADMITTED): the audit row's IP is looked up by the page-load account's name while the row names
  the account the ask read. The circuit's own address is used.
- 8 (LOW, ADMITTED): the log-level save's "previous value" is read before the ask.
- 9 (LOW, ADMITTED): the Graph Secret ID refusal does not say the first Secret ID was saved.
- 10 (LOW, ADMITTED): README says an ask does not re-read directory membership (it may, since the session
  check's slice 2); the Verify tips say "Reads only" though a press saves its summary.
- 11, 12 (LOW, ADMITTED): the audit tripwire skips refusal returns that carry a value; a test takes an
  unreadable store for "nothing written".

Repairs: one Opus agent (`brief-d2h-repairs.md`). Verified by gates and guard proofs; no further Codex pass
(spend rule): the repair range will be recorded UNREVIEWED, not clean.

## The phase 4 plan (docs/OperationRunner-Plan.md, draft 03e26e24) - cross-family (Codex) plan review

Reviewer: codex-commercial / dispatched `gpt-6.2-astra` / xhigh; read-only, blind; base def601fa .. head
03e26e24; 2026-12-02; capability proof passed. Verbatim:
`.agents/review/operation-runner-plan-codex-2026-12-02.md`.

Verdict: DO NOT APPROVE THIS DRAFT. 14 HIGH, 1 MEDIUM, against the plan's claims and its exec summary: the
inventory count (49 / 9 / 40) does not add up and mixes units; "permission, then ticket" opens a window on
pages that asked the permission after the awaited ticket check (a protection verdict disclosed, a mail sent,
on a permission since withdrawn) and loses the plain missing-ticket message during a directory outage; the
"refuse what needs no lookup first" step would drop audit rows some pages write today; the runner's ticket
switch could weaken a gate, and Cloud Password Reset's own validator is not the ordinary gate; the owner's
recorded words are "one action name for a check that throws before the write" and the draft standardises a
field instead; a raw exception message in the banner and audit discloses what some modules withhold; "nothing
was changed" is untrue after a job was queued, after a first of two writes, or after a password was changed
and its delivery failed; the runner can turn a known outcome into "not confirmed" (a throw while building the
mail) or invent uncertainty before a request was sent; none of the nine "fits as it is" without changing a
row, a mail or a timing (Risky Users and Out of Office least of all); the summary's "you stop getting failed
mails" is untrue of several paths and one gains a mail; the trace change can record success for a failed
Account Lockout sweep and let steps follow the completion; the trace and the audit can name different
operators; the runner under `Services/` fails the existing tripwire that no service asks a permission on its
own. Found sound: permission before an external ticket lookup as an opening; keeping the service's own last
ask; keeping multi-write, staged and job-owned work out of a simple runner; the three protection exemptions
exactly as ruled. The reviewer adds that the owner's November ruling and the approved outline's limit ("a
module is not moved if its flow does not fit") already decide the question the draft puts to him as A or B.

Supervisor (2026-12-02): the draft is NOT put to the owner. It goes back to the planner for revision 2: each
finding checked against the code by the planner (accepted, or disputed with the lines), the supervisor then
checks the disputed ones; the corrected plan gets one more plan review before its exec summary goes to him.

## Package W, deploy.ps1's binaries backup and rollback, merge 74361f57 - cross-family (Codex), its one review

Reviewer: codex-commercial / dispatched `gpt-6.2-astra` / xhigh; read-only, blind; base 69d543ce .. head
74361f57; 2026-12-02; one general pass; capability proof passed. Verbatim:
`.agents/review/deploy-binaries-backup-codex-2026-12-02.md`.

Result: 1 CRITICAL, 7 HIGH, 4 MEDIUM, 1 LOW. Found sound: for ordinary disjoint folders the copy directions
and the exclusions are right; the backup is taken before the pool stops and its ordinary failure throws before
a stop is asked; an ordinary failed mirror reaches the rollback, leaves the pool stopped and fails the deploy;
a failure after a complete mirror is not rolled back; the fresh-install branch is untouched; `-PlanOnly`
copies nothing; ASCII; no environment literal added.
Triage by the supervisor (2026-12-02): every finding is ADMITTED in substance - none depends on this
environment's shape, and the script runs on a host that serves production.
- 1 (CRITICAL): retention deletes, recursively and with no exclusions, any sibling folder whose NAME matches
  `<site leaf>.binaries.<14 digits>` - one an administrator made, or one another site is served from.
- 2 (HIGH): a site path spelled with a dot segment puts the backup inside the folder being mirrored.
- 3 (HIGH): the copies follow junctions out of the site folder.
- 4 (HIGH): two deploys of one site can prune each other's rollback copy; a name collision within a second.
- 5 (HIGH): after a failed restore, a retry backs up the mixed folder and can later "restore" it as good.
- 6 (HIGH): a restore from a backup that lost a file deletes the live copy and still says restored.
- 7 (HIGH): a config database kept inside the site folder outside `config\` is copied and can be written
  back over the live one.
- 8 (HIGH): a negative native exit code (a crashed robocopy) passes the "8 or more" test as success.
- 9 to 13 (MEDIUM, LOW): restored files lose explicit permissions; a mirror that never launched triggers the
  rollback; the failure message can name a backup that is not there and prints an unquoted command; retention
  runs before the last checks that can still fail the deploy; the plan and README overstate "nothing changed".

OUTCOME: NOT repaired in place. The merge was REVERTED on master (b86272e7): the tree outside `.agents` is
again what it was at 69d543ce, and `deploy.ps1` is the script the owner has been running. The item (the
owner's go-item 15) stays owed and is redone on a written plan that answers these thirteen findings (a record
of the backups the script itself made, bound to the site; resolved paths and refusal of overlap; a
reparse-point policy; one deploy of a site at a time; an inventory checked before a destructive restore; the
database's resolved path; exit codes 0 to 7 only), with a plan review and a code review before it merges.
The branch `fix/queue-w-deploy-backup` is kept as the starting point.

## The phase 4 plan, revision 2 (c5cd8a3a) - cross-family (Codex) plan review, second round

Reviewer: codex-commercial / dispatched `gpt-6.2-astra` / xhigh; read-only, blind (the first review not
shown); base 98cfe8f0 .. head c5cd8a3a; 2026-12-02; capability proof passed. Verbatim:
`.agents/review/operation-runner-plan-r2-codex-2026-12-02.md`.

Verdict: NOT READY FOR OWNER APPROVAL. 13 HIGH, 1 MEDIUM - different findings from the first round, one layer
deeper, and nearly every one is about a particular module: moving the permission ask in front of the ticket
REMOVES a check that today protects a read, a credential fetch or a disclosure in Out of Office, AD Group
Management, Conference Rooms, Licensing Updates, DHCP and Migration (the safe change is to ADD the opening ask
and KEEP the later one wherever something lies behind it); the two on-premises confirmations of the
permission pages validate with a principal read apart from the one just authorised; the summary's sentence
about a blank ticket during an outage is wrong; Comms-10k can still mail "refused before any change" for a job
whose insert committed before the enqueue returned; the password-reset change starts an alert and could
misreport a password that was delivered; a generic catch placed first swallows a deliberate cancellation
(Mailbox and Calendar Permissions), doubles a row (Comms-10k's job control writes in `finally`) and does not
stop the mail three modules send from `finally`; a method-local flag does not describe a click that runs rows
or dry runs; the one fixed record drops the Event Log undo's `originalOperationId` and the audit-loss warning,
and logging an arbitrary exception message breaks the Constitution; the trace promises (duration, order) do
not hold across scopes and the proposed tests miss a real disposal race; the six runner actions differ in
their progress and completion timing, so they are candidates, not certainties; several must-fail mutations
cannot fail; the summary omits scope limits, the effect on searches and usage counts, and the help that must
change. Found sound: the count of 19 ticket-first handlers; five handlers serving the six named actions;
keeping Named Locations' save, Blocked Senders, Out of Office and Risky Users off the runner; no change to
the three protection rulings; the slice dependency order.

Supervisor (2026-12-02): two rounds, each about fourteen HIGH, the second module by module. The lesson is
structural: the three "one rule everywhere" fixes are in fact a different small change in each module, and a
plan that states them once and applies them everywhere keeps being wrong in the particulars. Revision 3 is
asked for on that footing - the rules stated once, then a table per module of exactly what changes and what
is kept (an ask ADDED in front, none removed unless nothing lies behind it; the unexpected-failure record
with each module's own precedence for cancellation, its `finally` mail and its row evidence; traces promised
only within one scope), slices by module family as the re-check batch was done, each with its own review, and
the runner's six actions as candidates that must reproduce their page in tests or stay. If revision 3's
review again blocks, the obstacle goes to the owner as it is, with the supervisor's recommendation.

## Package Y, merge 5c3f21b2 - cross-family (Codex), its one review

Reviewer: codex-commercial / dispatched `gpt-6.2-astra` / xhigh; read-only, blind; base 7cbbd618 .. head
5c3f21b2; 2026-12-02; a general pass (G) and a narrow write pass (W); capability proof passed in both.
Verbatim: `.agents/review/queue-y-codex-2026-12-02.md`.

Result: no CRITICAL. General: 1 HIGH, 1 MEDIUM, 5 LOW. Write pass: 1 MEDIUM, 1 LOW. Found sound: the seven
moved mails keep recipients, the order of mailbox and affected user, the permission text, the ticket and the
error detail; the renderer HTML-encodes names, values and error text before it inserts `<br>`; the grantee
and mailbox-owner mails are untouched; the tripwire can fail; on a Send As write the ask comes after the
entries are read and nothing is awaited between the claim and the command; an unreadable first-write check
says "Nothing was written."; a refusal after Full Access keeps the applied right in the partial result; the
three Graph services refuse before any Graph write; no secret value in a message or a log; Account Lockout's
buttons keep their ticket and scope checks.
Triage by the supervisor (2026-12-02):

- G1 (HIGH, ADMITTED): the new Send As helper honours a cancellation that arrives AFTER Full Access was
  written - the Send As removal is then skipped (and with it the Exchange Online side), leaving a combined
  removal half done where the base carried on. README's rule: a single change can be cancelled up to its
  first write. The cancellation applies only while nothing of the change has been submitted. The converse
  case the reviewer names (the on-premises read says unchanged, so the cloud write is the first, and its
  continuation takes no cancellation) is looked at and tested with it.
- W1 (MEDIUM, ADMITTED): a lost reply is mailed in the shared shape as FAILED with `_UNCONFIRMED` on the
  action. The old mail had no other status; the shared one has NOT CONFIRMED, which every other module of
  this batch uses, and the audit row already says Undetermined. The permission mails pass the outcome-unknown
  flag (single changes, CSV runs, the notifier).
- G2 (MEDIUM, ADMITTED): a module configuration that cannot be READ reaches the Graph client lookup as an
  empty one and is now named "no Secret ID is set - set it in Module Config". A failed read is its own cause.
- G3 (LOW, ADMITTED): the not-returned sentence names "the Delinea SDK client", wrong on the Platform vault:
  "the configured vault client".
- G4 (LOW, ADMITTED): MFA Reset's new warning is logged unguarded before the rethrow.
- G5 (LOW, ADMITTED): the new secret-disclosure test supplies no secret value to the path it checks.
- G6 (LOW, ADMITTED): README says every administrator mail begins `[Admin]`; the Send As follow-up still
  begins `[Exchange Admin] FOLLOW-UP - Send As` (not one of the seven the owner ruled on - it keeps its
  prefix; README says so).
- W2 (LOW, ADMITTED): a removal of a right that was already absent is mailed as a plain success; the page
  says "No change". The mail names the rights that were already as asked.
- G7 (LOW, NOT A DEFECT): the base version was bumped after the merge (50d2f532, 2.37.71), outside the range.

Repairs: one Opus agent (`brief-qy-repairs.md`). Verified by gates and guard proofs; no further Codex pass
(spend rule): the repair range will be recorded UNREVIEWED, not clean.

## The deploy-backup plan (docs/DeployBinariesBackup-Plan.md, draft 576daa4e) - cross-family (Codex) plan review

Reviewer: codex-commercial / dispatched `gpt-6.2-astra` / xhigh; read-only, blind; base d9f64ce6 .. head
576daa4e; 2026-12-02; capability proof passed. Verbatim:
`.agents/review/deploy-binaries-backup-plan-codex-2026-12-02.md`.

Verdict: NOT READY FOR APPROVAL. 6 CRITICAL, 11 HIGH, 2 MEDIUM - against the plan, not against code (nothing
is built). The criticals: the database the script checks need not be the database the running app uses (an
environment-specific settings file or an IIS override), so the mirror can still purge the live one; a
protected folder NAME does not protect every path to its contents (a file that is itself a link, a junction
named `config`, hard links, a UNC spelling); the script validates one path and keeps acting on another
spelling of it; a folder's name is still taken as proof that the deploy owns it (the state folder, and the
plan's advice that leftover copies "may be deleted" by hand); the link scan is made long before the mirror
and the restore that rely on it; the death of the PowerShell process does not prove the death of the robocopy
it started, so a retry can run beside a copy still writing. The highs include: audit logs and the verified
backup can sit inside the purge target; the losing run of two has already changed IIS and permissions before
it meets the lock; a missing record can certify a mixed folder; an inventory taken before the pool stops is
not a point-in-time copy; "every file checked" leaves out alternate streams, attributes and the order of
access entries; a robocopy success code is not proof the new build is whole; restarting the pool on a record
written by another day's run; the exit table; and an exec summary whose terms differ from the design. Found
sound: no automatic pruning of siblings; a non-purging backup copy; the system copy program; checking the
copy before a restore and the folder after; failing the deploy even after a good rollback.
The reviewer's own answer to the question the brief asked: keeping a verified copy and leaving a failed
mirror stopped is the safer change - and it is not what the recorded decision says, so adopting it needs the
owner to change that decision.

Supervisor (2026-12-02): one implementation reverted and one plan blocked with six criticals. What the
recorded one-line decision asks for - an elevated script that deletes and restores a site's files by itself
on a host that serves production - cannot be made safe by a contained change; done properly it is a large
piece of operations work with real risk of its own, to save re-running a dev deploy after a failed mirror.
No third attempt is made on the supervisor's own authority: the choice goes to the owner
(`.agents/state.md`, "OPEN OWNER DECISIONS"), with the recommendation to leave the script as it is.

## The phase 4 plan, revision 3 (82fcbc4f) - cross-family (Codex) plan review, third round

Reviewer: codex-commercial / dispatched `gpt-6.2-astra` / xhigh; read-only, blind (neither earlier review
shown); base c312fcd2 .. head 82fcbc4f; 2026-12-02; capability proof passed. Verbatim:
`.agents/review/operation-runner-plan-r3-codex-2026-12-02.md`.

Verdict: RETURN FOR AMENDMENT BEFORE APPROVAL. 11 HIGH, 4 MEDIUM - fewer and narrower than the first two
rounds (the inventory, the count of nineteen opening asks, the six candidates and the three protection
rulings now check out), and again each about one module: asking the permission on both sides of the ticket
builds a NEW permission each time, so a second permitted account can become the actor (Conference Rooms, AD
Group Management); the permission pages would validate a protected mailbox with the previous account's grant
after a switch during the ticket check; Out of Office cannot pass its own withdrawal test; a password mail
SMTP accepted can still be reported as not delivered (the mail method returns false when its own success
logger throws), and the password table has gaps on both sides of the write; finding a committed Comms-10k job
does not prove it will run (the pump is started after the change event) and a job that already finished and
was removed reads as "never queued"; Blocked Senders still files a fault in the last steps before its call as
a failed unblock; an oversized CSV and a Graph time-out are ordinary routes to the "it takes a fault in the
app" record; the runner's admission test can pass a handler whose success behaviour changed, and DHCP cannot
fit; several must-fail mutations still cannot fail; the summary misdescribes Usage counts and omits two new
audit field values; slice 9 can start before the normalisation it depends on is complete.

Supervisor (2026-12-02): three rounds - 14, 13 and 11 HIGH. The plan converges slowly and every finding is a
real hazard in one module's particulars; an implementation of forty-odd edits would meet the same in code.
As recorded after round two, no fourth revision is made on the supervisor's authority. What goes to the
owner (`.agents/state.md`, "OPEN OWNER DECISIONS", item 3) is the obstacle and a recommendation: withdraw the
three uniform changes and the runner; keep, as ordinary bounded bug fixes each with its own review, the
DEFECTS the three rounds of planning and review established regardless of any uniform rule - Comms-10k
reporting a submission refused after its job was committed (and the pump started only after the change
event); Cloud Password Reset reporting "not attempted" after the password changed, and "not delivered" for a
mail SMTP accepted; Blocked Senders' trace scope never ended; the permission pages' confirmation validating
with a principal read apart from the one the click authorised; Out of Office telling an operator without
permission whether a mailbox is protected; a successful attribute undo recorded failed when its log line
throws; a Migration action whose write throws mailing no one; Message Analysis showing a submitted notice
with stale recipients after a fault. The plan branch stays unmerged as the record of the analysis.

OUTCOME, family H review, the admin pages (2026-12-03): the eleven admitted items repaired, none disputed
(item 7's second half - naming the account read on a refusal at the first ask - left: it needs the shared
piece). Gates on the merged tree at da6349df (13093 xUnit), MERGED a9e0758a, app 2.37.72. No further Codex pass
(spend rule): recorded UNREVIEWED, not clean.

OUTCOME, package Y review (2026-12-03): the eight admitted items repaired, none disputed. Gates on the merged
tree at 0c4202db (13118 xUnit), MERGED aaebf99c, app 2.37.73. No further Codex pass (spend rule): recorded
UNREVIEWED, not clean.

## Package X, merge 65e99fbc - cross-family (Codex), its one review

Reviewer: codex-commercial / dispatched `gpt-6.2-astra` / xhigh; read-only, blind; base 87381a1a .. head
65e99fbc; 2026-12-03; a general pass (G) and a narrow write pass (W); capability proof passed in both.
Verbatim: `.agents/review/queue-x-codex-2026-12-03.md`.

Result: no CRITICAL. General: 7 HIGH, 4 MEDIUM, 3 LOW (one more MEDIUM on README). Write pass: 2 HIGH, 2
MEDIUM, 1 LOW. Found sound: the job-store calls of Admin Bulk Jobs and Comms-10k are inside the shared send
with no await between the claim and the write, the owner and snapshot come from the final ask, no operator
can control another's Comms-10k job; the three empty-snapshot refusals come before the enqueue; Migration's
zone conversion direction, its refusal of skipped and repeated times and of a zone that cannot be read; the
nine refusal rows keep their action, result, error and own fields; the Comms-10k exemption is untouched.
Triage by the supervisor (2026-12-03):

THE CATALOG SEARCHES (the package's item 4, the owner's go-item 20) - REVERTED, NOT REPAIRED IN PLACE. Sending
an empty search base to the global catalog makes objects in the forest's OTHER trees reachable, and six
findings are what then goes wrong in the code that uses the result - four of them fail-open where the old,
narrower search failed closed:
- G2 (HIGH): Migration reads `memberOf` on the user's own controller; a direct membership in a domain-local
  group of another domain, and the primary group, are not there - an excluded mailbox is judged eligible
  where the old search answered "undetermined".
- G3 (HIGH): Migration re-reads the user by distinguished name and takes whatever object now has it.
- G5 (HIGH): AD Group Management's nesting-cycle check asks a controller of the TARGET's domain, which does
  not hold a remote universal group's member links - a cycle across trees passes.
- G6 (HIGH): a protected-user entry written `DOMAIN\name` is searched by the name alone across the forest -
  a namesake in another tree is stored as the protected account.
- G1 / W2 (HIGH): Conference Rooms can add a room to an unrelated group in another tree that now carries the
  list's address.
- G8 (MEDIUM): two groups of the same name in different trees show identical rows and Manage buttons.
The four widening commits (24127464, fbfd1436, 7ac5c73a, 73858754) are taken back out; the item stays owed
and is redone on a plan that hardens each consumer first.

REPAIRED FORWARD (older in kind than the widening, or independent of it) - one Opus agent
(`brief-qx-repairs.md`):
- G4 / W1 (HIGH): AD Group Management's bulk add hands the previewed member's distinguished name, not its
  objectGUID, to the add; an account moved after the preview with its name reused is added in its place.
- W2 (HIGH), the same-domain half of G1: Conference Rooms resolves the room list's group twice, at preflight
  and again at the write; the group bound at preflight is the group written, or the row is a partial.
- W3 (MEDIUM): the on-premises room-list add whose read-back fails is filed failed, not outcome unknown.
- W4 (MEDIUM): AD Group Management reports "added" when its own write errored and the read-back shows the
  member present (another administrator's write) - and notifies the group's manager.
- G7 (MEDIUM): the name-based group resolver walks on to its next candidate after an ambiguous match.
- G11 (MEDIUM): Migration reads the browser's zone once per page; a zone changed while the tab is open.
- G13 / W5 (README): the "search that misses nothing" misses an incomplete Comms-10k replacement and a
  self-nesting refusal; `foundAtRecheck` is promised for a control refused at its first ask.
- G14, G15 (LOW): the Conference Rooms stand-in returns the forest when no base is sent; two assertions that
  accept what they guard against; source-position checks of "inside the send".
GIVEN TO THE AGENT ALREADY IN `Components/Pages/Comms10k.razor` (package Z):
- G9 (HIGH): a Comms-10k job control whose page is left during the final ask still cancels or deletes the
  job and then skips its audit row because the component is disposed.
- G12 (LOW): an ordinary job-control denial's audit error text changed from "Job unavailable or this action
  is no longer allowed." to "Authorization denied.".
QUEUED AS ITS OWN SMALL PIECE (it has now been found three times - the admin pages, Comms-10k, Migration's
export): G10 - a click refused at its first ask is recorded under the account that opened the page, because
the shared piece returns no operator on a refusal.

Repairs verified by gates and guard proofs; no further Codex pass (spend rule): UNREVIEWED, not clean.

## Package Z, merge ceba0a29 - cross-family (Codex), its one review

Reviewer: codex-commercial / dispatched `gpt-6.2-astra` / xhigh; read-only, blind; base e6dadc41 .. head
ceba0a29; 2026-12-03; a general pass (G) and a narrow write pass (W); capability proof passed in both.
Verbatim: `.agents/review/queue-z-codex-2026-12-03.md`.

Result: no CRITICAL. General: 3 HIGH, 4 MEDIUM, 2 LOW. Write pass: 2 HIGH, 1 MEDIUM (all three are the
general pass's). Found sound: the insert precedes the new `finally`, the pump flag is locked and a row is
claimed by its status, so nothing runs twice; Comms-10k consumes the confirmation on both exception outcomes
and its recovery query is scoped to id, module, job type and owner; a returned refusal exits before the
enqueue; all six permission-page paths refuse a different or missing account before the target or CSV is
handed on; Out of Office keeps one permission instance; Migration's throwing path mails once; Blocked
Senders' trace, the undo's guarded log and Message Analysis's notice are as stated.
Triage by the supervisor (2026-12-03):

- G1 / W2 (HIGH, ADMITTED): after a Comms-10k submission whose outcome is not known the page still shows the
  validation panel - "The distribution list has not changed", "fix the file and re-upload" - beside the
  warning, and a failed Preview replaces it with "Nothing was changed."
- G2 / W3 (HIGH by the general pass, ADMITTED): the job runner is started in a `finally`, but an exception
  from the change event's reporting (a subscriber and its warning logger both throwing) still leaves
  `Enqueue`: Conference Rooms' two CSV submits and Message Analysis's export then record a FAILED submission
  while the job runs, with the same file still offered. Reporting after the durable insert must not throw;
  every caller gets the committed id.
- G3 / W1 (HIGH, ADMITTED): the new Migration mail says FAILED for a command the audit files `Undetermined`
  (sent, then a throw while signing in for the retry).
- G4 (MEDIUM, ADMITTED): a Comms-10k cancel or delete that committed is audited as refused-or-failed when the
  change event's reporting throws after it - the same root as G2.
- G5 (MEDIUM, ADMITTED): Out of Office asks first now, then reads the circuit's principal AGAIN and hands
  that one to the validator; a second account gets the protected-mailbox answer.
- G6 (MEDIUM, ADMITTED): the permission pages compare account SIDs and then validate with the FIRST ask's
  principal - stale group claims if the circuit reconnected as the same account (a servicer grant removed or
  added). A fresh ask on the click's own permission gives both the account check and the current principal.
- G7 (MEDIUM, ADMITTED): a recovered Comms-10k job id can be shown above another operator's job list when
  the page was re-bound to a second account while the first's submission was pending.
- G8 (LOW, ADMITTED): the two on-premises confirmation handlers record an account-change refusal without
  `refusedAt` and `mutationAttempted`.
- G9 (LOW, NOT A DEFECT): the base version was bumped after the merge (6c893ef1, 2.37.75), outside the range.

Repairs: one Opus agent (`brief-qz-repairs.md`). Verified by gates and guard proofs; no further Codex pass
(spend rule): the repair range will be recorded UNREVIEWED, not clean.

OUTCOME, package X review (2026-12-03): the forest-wide catalog searches reverted (general 2, 3, 5, 6, 8 and
the cross-tree half of 1 go with them) and the nine forward items repaired, none disputed. Supervisor-gated
at a6eaae20 (13194 xUnit), MERGED 53755d24, app 2.37.76. No further Codex pass (spend rule): recorded
UNREVIEWED, not clean. General 9 and 12 went to package Z's agent (9 done there; 12 dropped - a permission
refusal); general 10 is queued as its own piece.

OUTCOME, package Z review (2026-12-03): six items repaired on `fix/queue-z-repairs` (3f7e2275, 7fcf203b,
6997d866, 923f630c, 7e4f878a, b539229d), none disputed. Gated by the agent on the branch with master merged
(13210 xUnit; master's code unmoved since), MERGED e6a82451, app 2.37.77. No further Codex pass (spend rule):
recorded UNREVIEWED, not clean.

## Package U, the ops scripts' robocopy exit-code test (branch, before merge) - cross-family (Codex)

Reviewer: codex-commercial / dispatched `gpt-6.2-astra` / xhigh; read-only, blind; base 55c568d3 .. head
b1611ae3; 2026-12-03; one general pass, made before the merge; capability proof passed. Verbatim:
`.agents/review/robocopy-exit-codex-2026-12-03.md`.

Result: THE CHANGE ITSELF IS FOUND CORRECT - "All five exit-code checks are correct": five direct robocopy
calls in the repository's scripts, each reading the exit code at once in the invoking scope, 0 to 7 still
success, a null rejected, no path feeding a string or array; both `deploy.ps1` branches and the installer
throw before the mirror is marked successful (pool left stopped, no manifest); a crash during the
promotion's first backup aborts before prod is stopped; the tests use the real function bodies and would
fail on the old predicate; ASCII; `-PlanOnly` untouched (its preview line still says "8 or more").
It then reports four defects that are NOT of this change - they are how `tools/promote-dev-to-prod.ps1`
already recovers from a failed forward mirror (exit 8 or more), which a crash now also reaches:
- 1 (HIGH, ADMITTED, older than the range): the promotion's rollback mirror does not exclude
  `appsettings*.json` (the forward mirror does): a settings edit made on prod after the backup - a group
  removed from the admin list - is overwritten with the earlier file, though the promotion never reached its
  own settings step. Architectural Invariant 3 says a deploy never overwrites runtime configuration.
- 2 (HIGH, ADMITTED, older): after a rollback that did NOT complete, the `finally` still starts prod's pool
  over the partial restore (the new test pins that sequence).
- 3 (MEDIUM, ADMITTED, older): the verified database backup is written INTO the binary backup folder, so a
  rollback mirrors a copy of the configuration database into prod's publish root.
- 4 (LOW, ADMITTED, older): the recovery warning names a verified database backup by a constructed path even
  when there was no database to back up.
Supervisor: the reviewed change merges as it is (a crash is better failed and rolled back than taken for a
success). The four promotion-recovery defects become their own package (T), reviewed on its branch before it
merges - they concern the PROD promotion and are to be repaired before the owner next promotes.

OUTCOME, package U (2026-12-03): MERGED 9660660b as reviewed (no repair; the review's verdict on the range was 'all five exit-code checks are correct'). Supervisor-gated on the branch with master merged, f0f21a76: build 17 warnings, xUnit 13210, format, diff-check, ASCII, Pester 707 passed. No app version change (scripts and their Pester tests only). The four older promotion-recovery defects are package T.

## Package T, the promotion's recovery from a failed copy (branch, before merge) - cross-family (Codex)

Reviewer: codex-commercial / dispatched `gpt-6.2-astra` / xhigh; read-only, blind; base 3ae3b5e3 .. head
22fb2abc; one general pass (the range writes to prod's site folder, not to AD, Exchange, Graph or the vault;
the prompt asked for misreported success and half-written state). Verbatim:
`.agents/review/promotion-recovery-codex-2026-12-03.md`. NOT CLEAN: 5 HIGH, 9 MEDIUM, 3 LOW. Triage, each
checked against the code at 22fb2abc; the branch stays unmerged:
- 1 (HIGH, ADMITTED, narrow): the settings file gone when the snapshot is read - the rollback is called
  complete and prod restarted with no settings file. Repair: a rollback is complete only if the settings file
  that existed when the promotion started is still a file.
- 2 (HIGH, ADMITTED as hardening) and 6 (MEDIUM, ADMITTED - the supervisor's own instruction caused it): the
  put-back through a temporary file and a move accepts a directory as its destination, replaces the file's
  permissions, and can leave a copy of the settings in the site folder. Repair: written in place, read back
  and compared before anything is called put back; no temporary file.
- 3 (HIGH, ADMITTED): the undo is gated on the settings step having started, which is before its first
  read - a step that wrote nothing can still overwrite an edit made meanwhile. Repair: gated on a write to
  the file having been attempted by this run. LEFT, recorded: an attempted write that failed whole, with an
  edit landing during the rollback, is still put back.
- 4 (HIGH, ADMITTED): a failed mirror back skips the settings undo and the in-memory copy is lost. Repair:
  the undo is attempted on its own; the rollback is complete only if both succeeded.
- 5 (MEDIUM, NOT REPAIRED): robocopy that cannot be launched leaves an untouched site stopped. Left as it
  is: robocopy has just run for the backup, and stopped is the safe side when the script cannot tell.
- 7 (MEDIUM, ADMITTED): two messages can name a copy that does not exist. Repair: built from what is there.
- 8 (HIGH), 9, 10 (MEDIUM), all ADMITTED - the class that sank the deploy-backup change: retention deletes a
  database backup found by a derived name. Repair: item 3 is REDONE - the database backup stays inside the
  binary backup folder as on master, retention is untouched, and the rollback mirror excludes that one file
  by name. The three findings go with the relocation.
- 11 (MEDIUM, ADMITTED, older than the range): `-PlanOnly -CopyAppSettings` with no prod settings file fails
  in the settings step before it prints its plan. Repair in this package.
- Tests (3 MEDIUM, 2 LOW) and README (LOW): all ADMITTED - a stub that writes the file the test says the copy
  made; assertions that cannot see a leftover file or a byte-level change; a fixture that omits a variable;
  equal-size fixtures robocopy may skip; path patterns that break on a space; two backup locations in README.
Supervisor: repairs go to the same agent. Because this is the PROD promotion and the repair redoes two of
the four items, the repaired branch gets ONE more Codex pass before it merges (an exception to the spend
rule, which would record a repair unreviewed).

SECOND PASS, package T repaired (2026-12-03; base 3ae3b5e3 .. head 0c6d90b2; verbatim
`.agents/review/promotion-recovery-r2-codex-2026-12-03.md`). NOT CLEAN: 2 HIGH, 6 MEDIUM, 3 LOW. The four
original defects and the first pass's findings are reported sound; what is new sits in the settings undo the
supervisor asked for and in the printed manual command:
- HIGH (ADMITTED): the settings undo sits inside the "backup folder exists" branch, so a backup folder gone
  mid-run leaves dev's settings on prod though the original bytes were in memory.
- HIGH (ADMITTED): the manual robocopy command printed in the verdict is not safe to paste for a path
  holding `$` or an apostrophe, and lacks the bounded retries.
- MEDIUM (ADMITTED): the write-attempted flag is set before a copy that can return without copying; two
  probes outside any catch can lose the verdict; the database exclusion by leaf name matches a same-named
  file anywhere in the tree; a stale static guard (`$verifiedDb`) and a test that supplies the decision it
  claims to verify. MEDIUM (NOT REPAIRED, second time raised): a robocopy that cannot be launched.
- LOW (ADMITTED): messages can name an artifact that has since gone; the dry-run line and README inexact.
Supervisor: every finding of both passes is in code that exists only because prod's settings file is put
back from memory. THE DESIGN IS REPLACED, not patched a third time: no in-memory copy, no undo block, no
flag in the writers. The rollback is one mirror whose exclusions say everything - the settings files are
excluded unless this run was told to replace them (`-CopyAppSettings`) and had reached that step, in which
case they come back from the backup as on master; the database backup excluded by its full path; complete
only if the mirror succeeded and the settings file that was there is still a file; the verdict in words, no
command to paste. One fresh agent, then ONE last Codex pass. If that pass has a finding that stands as
HIGH, the branch stays unmerged and the question goes to the owner (`.agents/state.md`, open decisions).

## Package V, merge f4d237a7 - cross-family (Codex), its one review

Reviewer: codex-commercial / dispatched `gpt-6.2-astra` / xhigh; read-only, blind; base b25a5af6 .. head
f4d237a7; one general pass (the range changes who a refusal is recorded under, not any write). Verbatim:
`.agents/review/queue-v-codex-2026-12-03.md`. 1 HIGH, 4 MEDIUM, 5 LOW. Triage against the code:
- 1 (HIGH, ADMITTED): the account's name is read from the live identity AFTER the bounded ask returns, in
  the shared ask and the shared send. A name read that throws (a Windows identity can) now escapes the check;
  at Cloud Password Reset's re-check before the write that is reported as "sent to Entra ID but no response
  came back" for a write never sent. A name read that blocks is outside the ask's time limit.
- 2 (MEDIUM, ADMITTED): Group Management and Self-Service Groups use the new actor also for a batch
  member's RE-ask, so a member row can name an account that never clicked (or "Unknown") while the batch
  row names the clicker. Only a first-ask refusal takes the new actor.
- 3 (MEDIUM, ADMITTED as LOW in effect): a read that answers during the timeout's log call can still
  supply the name. The name would be the true one; repaired if contained, else the comment made exact.
- 4 (MEDIUM, ADMITTED) and 9 (LOW, ADMITTED): with no circuit address, a refusal row pairs the clicker's
  name with the page-opener's cached address; and the tripwire's pattern can be dodged and fails a
  legitimate spelling. Repair: one method on the client-info service gives the audit address for an
  account; pages call it and never the by-name cache; the tripwire becomes "no page calls the cache".
- 5 (MEDIUM, ADMITTED): README says every row's user is the account the click's check read; a SUCCESSFUL
  row on Cloud Password Reset (and possibly other pages) still names the account that opened the page.
  README made exact; the success rows are their own queued item, not changed here.
- 6 (LOW, ADMITTED): the send reads the account from a property on the authority that a second ask can
  overwrite. 7 (LOW, ADMITTED): a whitespace-only name is recorded as a blank actor. 8 (LOW, ADMITTED):
  Event Log undo writes "unknown" where README documents "Unknown".
- 10 (LOW, NOT A DEFECT): the base version was bumped to 2.37.78 in the commit after the merge (3c6a7a3d),
  outside the reviewed range.
Supervisor: one Opus repair agent on `fix/queue-v-repairs`; no further Codex pass (spend rule).

THIRD AND LAST PASS, package T made simpler (2026-12-03; base 3ae3b5e3 .. head ac01cbda; verbatim
`.agents/review/promotion-recovery-r3-codex-2026-12-03.md`). The reviewer finds the exit-code check, the
exclusion arguments (none, one, both; a path with a space), the restart gate, the successful path, the
refusal before the mirror and retention SOUND, and the tests real. Its eight findings are about what the
script SAYS, one dry-run condition and one test filter - none about what the rollback does on disk or when
the pool is started. Triage against the code:
- 1 (reviewer HIGH; ADMITTED, rated MEDIUM by the supervisor): after a completed rollback the verdict says
  "Prod has been restored from backup" although the settings files are deliberately left as they are; if
  the settings step failed because prod's own `appsettings.json` does not parse, prod will not start and
  the verdict does not say so. Master says the same words when the file was already broken before the
  backup. Repair: the verdict says what was restored and what was left, and carries the settings step's
  error. The pool is still started (stopped or started, prod is down until the file is corrected; nothing
  of this run's is on disk).
- 2 (reviewer HIGH; ADMITTED, rated MEDIUM): the by-hand instruction says "copy", which leaves files the
  promotion added, and has no word for a settings file this run created where prod had none. Repair: it
  says to make prod's folder match the backup (a mirror) with the named exceptions, and names that file.
- 3 (MEDIUM, ADMITTED): when the blocker is the missing settings file the verdict says not to copy settings.
- 4 (MEDIUM, NOT REPAIRED in code): robocopy may skip a settings file of equal size and equal last-write
  time; as on master. README no longer promises more than "the mirror includes them".
- 5 (LOW, ADMITTED): the dry run's skipped not-found check is scoped to a file a planned copy would supply.
- 6, 7, 8 (LOW, ADMITTED): path type in the existence checks; one README sentence; the static guard's
  filter for a quoted destination.
Supervisor: no finding stands as HIGH after triage - the two so labelled are repaired as wording. The
repair is verified by its gates and guard proofs and gets no fourth pass; the branch then merges after the
supervisor's gate on it with master merged in. Recorded: three passes, the last repair UNREVIEWED.

OUTCOME, package V review (2026-12-03), FIRST PART: findings 1, 2, 3, 6, 7, 8 repaired on
`fix/queue-v-repairs` (35e1d4cc, 89551eb1, d348bccc, db25a482), finding 9 by a new tripwire and finding 4
for Cloud Password Reset (3d2cd602, 6970dd81); none disputed. Gated by the agent on the branch with master
merged (13322 xUnit; master's code unmoved since), MERGED 15221e88, app 2.37.79. No further Codex pass
(spend rule): recorded UNREVIEWED, not clean. STILL OPEN from this review: finding 4 on the other pages and
finding 5 (README; success rows under the page-load account) - both go into package V2, a new change with
its own review, which makes every row of a click name the account that clicked.

OUTCOME, package T (2026-12-03): the third pass's findings 1, 2, 3, 5, 6, 7, 8 repaired on the branch
(6ff558ef, 8842f7c0, bacd8ed4, 22fb2501, e4789fe6, 925d59d1, 6367910d; README be7ed09a, a27d1309); finding 4
left in code, README made exact. Supervisor-gated on the branch with master merged, 76d57920: xUnit 13322,
Pester 724, format, diff-check, ASCII. MERGED 439143bf, no app version change. Three Codex passes in all;
the last repair is recorded UNREVIEWED, not clean.

PACKAGE V2 (2026-12-03), range 94b633d5..1252bbb8 - every row, mail and alert of a click names the account
the click's first check read and carries that account's address, on all write pages. Authors: four Opus
agents (seven pages; eight pages and README; ten pages; Migration). Gates: agent-run on the merged tip
(xUnit 13671). Review: ONE cross-family general pass dispatched (codex-commercial, gpt-6.2-astra, xhigh,
name `qv2`); result and triage follow below when it returns.

PACKAGE V2 - RESULT AND TRIAGE (2026-12-03). Verbatim: `.agents/review/queue-v2-codex-2026-12-03.md`. Not clean:
2 HIGH, 7 MEDIUM, 3 LOW. Each checked against the code by the supervisor:
- HIGH 1, Self-Service Groups: CONFIRMED, older than the range. The write's eligibility check takes the
  individual SID read when the page OPENED and the group SIDs of the account that CLICKED; a new test pinned a
  write made on the opener's right. REPAIR: both come from the account the click's check read; a click by an
  account that does not itself hold the right writes nothing.
- HIGH 2, Intune Devices: CONFIRMED, older than the range. The Entra device removal asks through a second,
  separately created permission that is not tied to the account of the retire or wipe, and its row names the
  first account. REPAIR: the removal's check is tied to the click's account; a different account is refused
  and the accepted Intune action and the refused removal are reported apart.
- MEDIUM 3, Message Trace job owner: CONFIRMED, made by the range. With no name read, the job is queued under
  the page-opener even when a different account clicked. REPAIR: the opener's name only when the checked SID
  is the opener's; otherwise the submission is refused.
- MEDIUM 4, self-grant check reads the live name: CONFIRMED. REPAIR: the check takes the name the click's
  check read. MEDIUM 5, the servicer check's log line reads the live name inside the decision's try:
  CONFIRMED. REPAIR: the log names the account without a read that can change the decision.
- MEDIUM 6, Comms-10k's owned-jobs refresh and Account Lockout's own policy checks read the name outside a
  bound: TRUE, older than the range, LEFT. The refresh is the list's own read of the CURRENT account, not a
  click's row; the lockout service re-asks a policy of the principal the click's check already read.
- MEDIUM 7, a write's automatic refresh files its lookup row under the opener (Blocked Senders, M365 Group
  Management): CONFIRMED. REPAIR. MEDIUM 8, a page that adopts the clicker's name keeps the opener's address
  for later rows with no check: CONFIRMED. REPAIR: name and address are adopted together; README says so.
  MEDIUM 9, a click's diagnostic log lines still name the opener: CONFIRMED. REPAIR.
- LOW 10 (manager-mail assertion checks nothing), LOW 11 (CSV success tests cannot tell the two addresses
  apart), LOW 12 (README promises name and address in recipient mails that carry neither): CONFIRMED. REPAIR.
Repairs: two Opus agents on disjoint files; verified by gates and guard proofs; no further pass (UNREVIEWED).

PROMOTION: PROD IS ALWAYS STARTED (2026-12-03), branch `fix/promotion-prod-always-started`, range
9b2ddc83..d30ad360, reviewed ON THE BRANCH before merging. Author: one Opus agent. Why: commit 5aca650f of
package T made the promotion leave prod's pool stopped after a rollback that did not complete - against the
owner's ruling of 2026-12-01 (the supervisor's error). Verbatim review:
`.agents/review/promotion-always-started-codex-2026-12-03.md`. Result: the mechanism is sound (one start, after
the rollback, on every traced failure path; the run still throws); six findings in what the verdict SAYS and
in the tests, each checked against the code by the supervisor and CONFIRMED:
- HIGH 1: when the start cannot be confirmed the verdict says prod is down, and the advice to stop the pool
  before a hand copy is printed only after a confirmed start. REPAIR: the pool's state is reported as
  started / not started / unknown, and every hand-copy instruction says to make sure the pool is stopped first.
- HIGH 2 (older, from package T): a rollback copy that fails hides that prod's settings file is missing, and
  the verdict then says to leave settings files out. REPAIR: the file is checked whatever the copy answered.
- MEDIUM 3: the missing-settings sentence says prod was started even when the start failed. REPAIR.
- MEDIUM 4: "part new, part old, part restored" is said even where no copy ran or the old build was fully
  restored. REPAIR: the verdict says what the script knows in each case.
- MEDIUM 5: an error writing to the console can skip the start or lose the verdict. REPAIR: that output is
  best-effort around the start.
- LOW 6: the failed-start test would pass if the rollback verdict were dropped. REPAIR: it asserts the whole
  message.
Noted, left: the stop flag is set before the stop's existence probe, so a probe that throws leads to a start
request for a pool that was never stopped (harmless: a start of a running pool).
Repairs by the same agent; verified by gates and guard proofs; no further pass (UNREVIEWED).

OUTCOME (2026-12-03): all six repaired by the same agent, one commit each on the branch (`094a02cc` console
output best-effort; `f5174e4c` the failed-start test pins the whole message; `1f80a587` start outcome
started / not running / unknown, and a hand copy stops the pool first; `48030c25` the settings file is checked
whatever the rollback copy answered; `0877a371` the put-back sentence no longer assumes a started pool;
`56ec39af` the folder is said as unchanged, restored or possibly mixed). Each new test was shown to fail with
its fix undone. Supervisor read the final script against each finding: borne out. Agent-run gates on
`56ec39af`: Pester 734 / 0 failed, ScriptAnalyzer counts equal to the base, diff-check and ASCII clean. Merged
`97458486` (master's code had not moved; merged tree equals the gated tip). No further pass: the repairs are
UNREVIEWED. Left: the stop flag before the existence probe; the completed-promotion start errors are pinned by
source tests only; the settings-file put-back does not say to stop the pool first (one file, not a mirror).

PACKAGE V2 - OUTCOME OF THE REPAIRS (2026-12-03), merged `8ebdbc07`, app 2.37.81 (`ef66da3b`)
R1 `fix/queue-v2-repairs-authz` (Opus): HIGH 1 Self-Service Groups `2f537d40` - the write takes the SID of the
principal the click's check read, and the service refuses a caller SID that is not the acting principal's own
before anything is read; HIGH 2 Intune `f27c2da1` - one additive member on the shared permission
(`HeldToTheAccountOf`) holds the Entra removal to the account the retire or wipe was allowed on, fail-closed when
that ask read no account, and the completion log line names the clicker; MEDIUM 3 Message Trace `fedabdd9` - with
no name read, the job is queued under the page's name only when the checked SID is the page's, else nothing is
queued; MEDIUM 4 with finding 8 and LOW 11 `37d6ca60` - the self-grant check reads no name from the principal
and takes the click's, and both permission pages adopt the address with the name; MEDIUM 5 `fb73dc25` - the
servicer decision is made before its log line, which names the account by SID and cannot change it.
R2 `fix/queue-v2-repairs-rows` (Opus): MEDIUM 7 `3ae048d1` + `c27c3a5c` - the refresh a write triggers is
recorded under the click's account (a one-shot page field, so the pinned method names stay); MEDIUM 8
`84a27036` - four pages adopt the address with the name, and a queued job's submitted address stays the
page's; MEDIUM 9 `27540235` - three click log lines name the clicker; LOW 10 `1c00bd1e` and the Migration batch
action cases `a5d53296` - test gaps closed; LOW 12 `88c48f0a` - README's Audit Logging rewritten.
Supervisor read the two HIGH repairs, the shared permission member and the one-shot field against the code:
borne out. One build warning the repairs added (a nullable argument in a new test) removed by the supervisor
(`cd99a75c`). Combined with master and gated by the supervisor on `cd99a75c`: build 17 warnings, xUnit 13712
(13671 + 24 + 17), format, diff-check, ASCII clean; Pester 734 on the commit before. Each new test was shown by
its agent to fail with its fix undone. No further pass: the repairs are UNREVIEWED. LEFT: finding 6. One commit
message says M365 Group Management 1.9.16; the catalog, which is right, says 1.9.15.

PACKAGE CC (2026-12-03), branch `fix/queue-cc-ops-scripts`, range `ea7330fd..f0da4a47`, reviewed ON ITS BRANCH
before merging (cross-family: codex-commercial, gpt-6.2-astra, xhigh, general pass, name `qcc`; verbatim in
`.agents/review/queue-cc-codex-2026-12-03.md`). One Opus agent; five items (the deploy plan line; the publish
path normalised once; a folder where the database backup file was; the settings file copied back by name; a
refusal when the config database lies inside the mirrored folder). Result NOT CLEAN: 6 HIGH, 3 MEDIUM, 1 LOW.
Supervisor's triage against the code:
- HIGH 1 (a junction defeats the new database check and the staging safeguard): the check is lexical. CONFIRMED
  as a gap of the new guard, not a regression (master has no guard). REPAIR: compare physical paths through the
  resolver the repo already has, falling back to the lexical comparison where a path cannot be opened.
- HIGH 2 (a top-level "ConfigStore:Path" property is read by the app and not by the scripts' reader, which then
  takes the default database): CONFIRMED against the reader (`Get-ConfigStorePathSetting` looks only for a
  nested object); older than the range, and it also makes the verified backup take the wrong file. REPAIR in
  the one reader. Report only: other sources the app's configuration reads the key from.
- HIGH 3 (with -CopyAppSettings the promotion checks prod's current database, not the one dev's settings will
  name): CONFIRMED. REPAIR: both are checked, the incoming one resolved against prod's folder.
- HIGH 4 (the path is read again after the check and the later value is not checked): CONFIRMED. REPAIR in the
  small form: the check is applied to the value read last before the mirror.
- HIGH 5 (a backup settings file that is missing at the named copy-back still ends as a complete rollback):
  CONFIRMED (the copy is conditional on the file being there). REPAIR: where prod had the file at the start and
  the run began replacing it, a missing backup copy is a rollback that did not complete; the copy is verified.
- HIGH 6 (the copy-back, and the rollback mirror restoring every settings file, can overwrite an edit made to
  prod's settings during the rollback): LEFT. The run was told to replace prod's settings and is undoing that;
  the mirror restoring the settings files after such a run is package T's reviewed design and README says so;
  without a hand edit in the seconds of a rollback the two shapes end the same.
- MEDIUM 7 (the named copy failing after the mirror succeeded is said as a mixed folder with advice to mirror
  again, which can skip the same file): CONFIRMED. REPAIR: said as what it is, with the one file named.
- MEDIUM 8 (the promotion's and installer's plan ends at the new refusal): each follows the refusal beside it
  in its own script (the missing-database check ends a plan there too). REPAIR the README sentence only.
- MEDIUM 9 (a non-filesystem path given as -PublishPath becomes a folder under the current directory):
  CONFIRMED. REPAIR: the normaliser requires the FileSystem provider.
- LOW 10 (the promotion creates a missing backup root before the new refusal): CONFIRMED. REPAIR: the refusal
  comes first.
Repairs by the same agent; verified by gates and guard proofs; no further pass (UNREVIEWED).

PACKAGE BB (2026-12-03), merged `84a8c7e2`, range `1a7abc5c..84a8c7e2` (cross-family: codex-commercial,
gpt-6.2-astra, xhigh; general pass `qbb` and narrow write pass `qbb-writes`; both verbatim in
`.agents/review/queue-bb-codex-2026-12-03.md`). One Opus agent. Both passes NOT CLEAN and they agree.
Supervisor's triage against the code:
- A part-written apply is filed Failed in the audit and mailed FAILED (both passes, HIGH): CONFIRMED and older
  than the range - it is the item the package's agent stopped on. The audit `result` field is a published
  interface (decision 2026-09-10) with three values, so it is NOT given a fourth here. NEXT PACKAGE (DD): the
  mail says PARTIAL through the existing notice states; the audit row keeps its result and says in a field of
  its own that part was written; the summary counts refused and not-attempted apart; a success that rests on
  "already in place" says so in the row and the mail.
- A matching read-back after a lost reply counts the permission as written by this apply (both, HIGH): LEFT -
  the app's rule for a lost answer everywhere (the read-back reconciles it); not this range's.
- The shared recogniser matches the sentence anywhere in the error text, and misses a duplicate carried only in
  the server exception's class name (both, HIGH): LEFT - the recogniser is Calendar Permissions' reviewed
  piece and the examples are constructed; the real shape is dev check 104.
- A rights list with one unreadable element among readable ones passes (both, HIGH): CONFIRMED. REPAIR: any
  element that cannot be read makes the entry unreadable.
- Rights returned as the individual rights of a role are read as another level (both, MEDIUM): LEFT until the
  dev check of what Exchange returns (the recorded assumption that a level is answered by its name).
- "Nothing was written by this apply." on a step after earlier writes (both): CONFIRMED. REPAIR: the sentence
  speaks of this permission.
- The unconfirmed step and the "Stopped at" step show a failure mark (both, MEDIUM): CONFIRMED. REPAIR.
- Room Finder: a structured "already a member" refusal quoting the room and the list is now said as an unknown
  outcome, and a plain refusal followed by a positive read is prefixed "already in place" (both, MEDIUM):
  CONFIRMED. REPAIR both, keeping all three fixtures.
- The new refusal tests make the write they call refused (both, MEDIUM): CONFIRMED. REPAIR the tests.
- README's two sentences (tag "left written"; "next page load") are broader than the code (both, LOW): REPAIR.
Repairs by the same agent on `fix/queue-bb-repairs`; verified by gates and guard proofs; no further pass
(UNREVIEWED).

PACKAGE AA (2026-12-03), merged `80638b4c`, range `a0981a6e..80638b4c` (cross-family: codex-commercial,
gpt-6.2-astra, xhigh; general pass `qaa` and narrow write pass `qaa-writes`; both verbatim in
`.agents/review/queue-aa-codex-2026-12-03.md`). One Opus agent, two rounds. Both passes NOT CLEAN.
Supervisor's triage against the code:
- General 1, HIGH (Downloadable Reports: an earlier Refresh or download still waiting on its check can show
  the list or hand over the file after a later click was refused): CONFIRMED as possible (Refresh sets no busy
  flag); the new catch keeps the page alive where the throw used to end the handler. REPAIR, small: a later
  refusal makes earlier outstanding reads stale, checked just before the list is shown or the file is sent.
- General 2, HIGH (a check that could not read any account files its refusal under the page opener): CONFIRMED,
  and it is the SUPERVISOR'S BRIEF ERROR - the second-round instruction said to name the page's account there;
  README "Audit Logging" says `Unknown` when the check read none, as the write pages do. REPAIR: `Unknown` at
  the address for no account; the opener stays only for rows that come before any check.
- General 3 / write pass 1, HIGH (the reset service's own log calls sit unguarded in the delete loop, and the
  range sends a 202 through one: a logger that throws stops the reset part-way and the page replaces the
  result): CONFIRMED. REPAIR: the service's per-method and summary log lines are best-effort.
- General 4, MEDIUM (Admin Event Log now reads the opener's name at page load with no guard, so a name that
  throws stops the page opening, and a blank name is kept): CONFIRMED. REPAIR.
- General 5, MEDIUM (the report pages read the optional name before clearing the list on a refusal, with no
  bound on a stalled read): PART. REPAIR the order (a refusal clears what is shown before any name read). The
  missing bound is LEFT: these pages keep their own unbounded check, as recorded.
- General 6, MEDIUM (a Graph status whose body breaks is read as no answer, so README's "goes on to the next
  method" is too broad): the transport is older than the range and LEFT (recorded); REPAIR the README sentence.
- General 7, LOW (after a refusal the page says no exports have been produced; a test requires that sentence
  with an export seeded): CONFIRMED. REPAIR.
- General 8 / write pass 3, LOW (a log line and README say "did not remove" for a delete that may have landed;
  the general mail section's subject rule does not match MFA's): REPAIR the wording.
- Write pass 2, MEDIUM (the diagnostics trace row and the usage counts show any not-confirmed operation as
  Failed): CONFIRMED and app-wide - every module's Undetermined goes through the same two conversions. LEFT,
  recorded; it belongs with the uniform changes of owner decision 3.
Repairs by the same agent on `fix/queue-aa-repairs`; verified by gates and guard proofs; no further pass
(UNREVIEWED).

OUTCOME of PACKAGE CC (2026-12-03): all nine repaired by the same agent, one commit each plus two small follow-ups (`78eb98cf` the reader takes both spellings and refuses both at once - checked against the installed .NET JSON provider; `ec752f6a` paths compared on disk through the existing resolver, exported; `42dfd8f1` the incoming settings with -CopyAppSettings; `440567de` the check on the value read last before the mirror, each before the stop; `e309e120` a missing backup copy or a byte difference is an incomplete rollback; `5950e26c` the verdict when only the copy-back fails; `2d40ef44` and `618c4aab` a non-filesystem path refused; `8732e0f9` the refusal before the first write; `50ffed92` README's plan paragraph). Supervisor read the comparison and refusal functions and their call sites: borne out. Merged with master and gated by the supervisor on `38c098a7`: Pester 752 / 0 failed, xUnit 13756, format, diff-check, ASCII clean; ScriptAnalyzer counts equal to the base (agent-run). Merged `57883a68`. No further pass: the repairs are UNREVIEWED. Left: the hand edit during a rollback; retention by name pattern; the other configuration sources.

OUTCOME of PACKAGE BB's repairs (2026-12-03): all six by the same agent, one commit each (`809d6d56` any unreadable element makes the entry unreadable; `5d9a0503` the step sentence speaks of its own permission; `ab6b8d63` the not-confirmed flag on four not-known steps, with a rendered page test; `f3521614` Room Finder - a duplicate refusal quoting the names this apply resolved is "already in place", another refusal is said in Exchange's words with what the read found; `26dfe83c` the tests install the competing entry and keep the applies-then-errors case apart; `85126495` README's two sentences), Conference Rooms 2.22.12. No shared code changed. Merged with master and gated by the supervisor on `166b3730`: build 17 warnings, xUnit 13764 (13756 + 8), Pester 752, format, diff-check, ASCII clean. Merged `13452261`. No further pass: UNREVIEWED. Left by the agent: the not-answered mail tip clearing step still shows a failure mark (taken into package DD).

OUTCOME of PACKAGE AA's repairs (2026-12-03): all seven by the same agent, one commit each (`7e25be5d` a check that read no account names Unknown at the address for no account; `b3d24378` a later refusal makes earlier outstanding list reads and downloads of Downloadable Reports stale - a download read but not handed over is recorded as a failed download saying so; `d745ae67` the refusal is on the page before the name is read; `9e10fc13` the empty-list sentence only after a list read that found none; `09b32f7d` the Event Log opener's name read best-effort; `8ec3fd6b` the MFA service's five log lines best-effort; `2d46ed3c` the summary line logs the computed outcome, README says only what is known). Not borne out: the "re-register" sentence is reached only when every method was confirmed removed. Agent-run gates on `c4a4fda4` (master merged in, no code moved after): build 17 warnings, xUnit 13777 (13764 + 13), format, diff-check, ASCII clean. Merged `639bde12`. No further pass: UNREVIEWED.

PACKAGE EE (2026-12-03), merged `71f917bd`, range `b42d195d..71f917bd` (cross-family: codex-commercial,
gpt-6.2-astra, xhigh; general pass `qee` and narrow write pass `qee-writes`; both verbatim in
`.agents/review/queue-ee-codex-2026-12-03.md`). One Opus agent. Both passes NOT CLEAN and they agree.
Supervisor's triage against the code:
- Out of Office mails a write whose answer was lost as FAILED (both, HIGH): CONFIRMED, older than the range, and
  against README's own rule (a change whose only outcome not done is not known is NOT CONFIRMED); the range's
  new test pinned the wrong status. REPAIR.
- Named Locations decodes the new location's id for its log line before the guarded log, so an id that cannot
  be decoded turns a confirmed create into a failure (both): CONFIRMED (the hole left by the five-call repair).
  REPAIR.
- The diagnostics trace's completion row says Failed for Undetermined (general 3): app-wide, already recorded;
  LEFT.
- Named Locations' name box binds on change, and the new test sets the field directly and checks only the
  request's method and path (both, MEDIUM): CONFIRMED - the app's other write pages bind such a box on input.
  REPAIR the binding and the test (through the rendered control; the request body asserted).
- The five Named Locations success log lines do not name the clicking account (general 5): LEFT (log content,
  older). The throwing-logger test skips the two country operations and would pass if the log calls were
  deleted: REPAIR the test.
- Comms-10k's sync sentence sits on a banner a queued run never shows (both): CONFIRMED - a real run's result
  is read in "Your jobs". REPAIR: the sentence goes with the confirmed Replace stage.
- A Comms-10k download error outlives the file or run it was about, and is hidden when the module's
  configuration is removed meanwhile (both; general 7 and 8): CONFIRMED, in the range. REPAIR both.
- A catalog declaration missing for a Verify setting would stop Verify for every module (general 9): LEFT -
  the table and the catalog are both compiled in and every Verify test initialises the table, so a mismatch
  fails the suite before it can ship.
- Out of Office's lost-answer-then-refused branch can be reached when an error log call itself throws (write
  pass 3), and the shared time-zone reader logs before it returns its refusal (both, under "checked"):
  CONFIRMED as narrow. REPAIR: both log calls best-effort; an attempt whose answer was lost keeps the outcome
  not known whatever a later attempt answers.
Repairs by the same agent on `fix/queue-ee-repairs`; verified by gates and guard proofs; no further pass
(UNREVIEWED).

PACKAGE FF (2026-12-03), merged `e68e1da6`, range `421f177d..e68e1da6`, TEST CODE ONLY (cross-family:
codex-commercial, gpt-6.2-astra, xhigh; general pass `qff`; verbatim in
`.agents/review/queue-ff-codex-2026-12-03.md`; no write pass - the range writes to nothing). One Opus agent.
Result NOT CLEAN: 1 HIGH, 8 MEDIUM, 5 LOW, all about what the strengthened tests still miss or misreport; no
product behaviour changed. Supervisor's triage:
- 1 HIGH (the refusal-log scan accepts a log call nested in the statement before the return, so a log inside a
  condition that is false passes): CONFIRMED - the scan looks at descendants of the previous statement. REPAIR:
  the statement before a refusal return IS the log call; the two Attribute Editor branches whose caller owns
  the row are named exceptions with their own tests.
- 2 MEDIUM (a refusal in a switch expression, a local function or another overload is not seen): REPAIR the
  three named shapes; a refusal built by a helper method stays unseen (recorded).
- 3 MEDIUM (the older count tests use one-line patterns and can fail on correctly logged, wrapped code; a
  refusal directly in a `case` is rejected): REPAIR - the counts come from the same parsed inventory; a switch
  section is a statement list.
- 4, 5 MEDIUM and 6 LOW (two tests can hang on an unreleased gate; a faulted second click passes as a refusal;
  a gate that opens itself after 30 seconds): CONFIRMED. REPAIR.
- 11 LOW (the ticket-box scratch proof uses a copy of the matcher), 12 MEDIUM (a singleton registered as
  interface-and-implementation is not inspected), 13 MEDIUM (a second, undisposed `Progress.Begin` on a page is
  not seen): CONFIRMED. REPAIR.
- 7 LOW (the confirmation control checks a field, not the rendered prompt), 8 and 9 MEDIUM, 10 and 14 LOW (the
  text-matching tripwires can still miss or misattribute some spellings: target-typed `new()`, aliases and
  static imports in other files or Razor, method groups, argument order, a nested return): LEFT and recorded -
  these scans match source text and are approximate by construction; exact attribution needs a compiled
  semantic model, which is not worth building for tripwires. Each is better than before the range.
Repairs by a fresh agent (the author's context was full); verified by gates and guard proofs; no further pass
(UNREVIEWED).

PACKAGE DD (2026-12-03), merged `53ffa245`, range `8bd82179..53ffa245` (cross-family: codex-commercial,
gpt-6.2-astra, xhigh; general pass `qdd` and narrow write pass `qdd-writes`; both verbatim in
`.agents/review/queue-dd-codex-2026-12-03.md`). One Opus agent. Both passes NOT CLEAN and they agree; neither
found a change to what is written or when. Supervisor's triage against the code:
- A job's room that was part-written AND has an unknown outcome is stored as one status, so the completion
  mail loses its written and refused parts (both, HIGH): CONFIRMED. REPAIR: each room's facts are kept apart in
  its stored row and added up at completion.
- An interrupted job counts every unrecorded room as "not attempted", the one in progress when the run stopped
  included (both, HIGH): CONFIRMED. REPAIR: for an interrupted job the first unrecorded room is "not
  confirmed"; "not attempted" is for rooms known never to have started.
- Rows that cannot be read (or do not add up to the job's counts) are turned into a claim that something was
  written (both, HIGH): CONFIRMED; a changed test pinned it. REPAIR: no positive claim from rows that were not
  read.
- A step satisfied only by a read-back after a lost reply sets `partiallyWritten` and counts as "Written", and
  elsewhere the same evidence is called "already in place" (both; general 4 and 6, write 6 and 7): CONFIRMED as
  inconsistent. The app's rule for the APPLY's outcome (a matching read-back reconciles a lost reply) stays;
  but the two NEW published fields and the mail's rows must say only what is known. REPAIR: a kind of its own
  for "in place after a lost reply"; `partiallyWritten` is true only for a write this apply's own answer
  confirmed; `alreadyInPlace` only for what was seen in place before this apply sent anything for it.
- A stop at an unknown write keeps the subject at NOT CONFIRMED though later steps were never attempted, and a
  mail tip that could not be checked is dropped from the breakdown on that path (both, MEDIUM): CONFIRMED.
  REPAIR: the subject comes from every recorded outcome.
- Room-list membership: a pre-existing membership found on the on-premises path is not recorded; the appended
  sentence says "nothing was written" after a metadata write (general 6, write 8): CONFIRMED. REPAIR.
- A refusal of the very first write returns the raw error without the "Not written / Not attempted" detail in
  the row and banner (both, MEDIUM): CONFIRMED. REPAIR.
- A queued job cancelled before it starts reports zero rooms (both, MEDIUM): CONFIRMED (the total is set at
  start). REPAIR within Conference Rooms.
- The job mail drops "already in place" findings of successful rooms (both, MEDIUM): REPAIR with the same
  per-room facts.
- An on-premises command that was never sent is counted "failed or refused" (write 10): CONFIRMED. REPAIR.
- The shared test harness counts a stated notice whatever its recipient (both, MEDIUM): CONFIRMED. REPAIR.
- LOW: the page's job summary omits rooms not attempted; README's rule for side rows; a test that would accept
  SUCCESS; the on-premises mail tip clearing still shows a failure mark when not answered: REPAIR.
- Older, surfaced by both: a job that could not start (its payload could not be read) ends Completed with no
  rows and is mailed SUCCESS. REPAIR in Conference Rooms' completion; other job kinds reported only.
- Older, noted: the Conference Rooms audit record already has a FOURTH `result` value, `Cancelled` (a Room
  Finder apply cancelled before its first write). The supervisor's brief said three; the package preserved the
  fourth. Recorded; nothing changed.
Repairs by the same agent on `fix/queue-dd-repairs`; verified by gates and guard proofs; no further pass
(UNREVIEWED).

OUTCOME of PACKAGE EE's repairs (2026-12-03): the same agent; Out of Office's NOT CONFIRMED mail (`36ca3d91`), Named Locations' id read (`87a3b07d`) and name box (`f0a38637`), Comms-10k's sync sentence (`62805ee7`) and download errors (`5eaf0975`, `d5a2f588`), the lost answer that stays not known (`4be3f433`, reworked `1a4df589` + `c0d8801d`), the shared time-zone reader's warnings (`592ad2a7`). The repair that made the shared Exchange base's failure log best-effort failed five Migration create tests at the gate (they reach their case through that line); the agent stopped; the supervisor had that one change taken back out (`6c4e93ee`) and the finding recorded as left. One commit (`1a4df589`) went in with a guard-proof mutation and was corrected by the next. Agent-run gates on `012a6421` (master merged in; no code moved after): build 17 warnings, xUnit 13850 (13836 + 14), format, diff-check, ASCII clean. Merged `7045efee`, app 2.37.83. No further pass: UNREVIEWED.

PACKAGE HH (2026-12-03), merged `d828177d`, range `6398470c..d828177d` (cross-family: codex-commercial,
gpt-6.2-astra, xhigh; general pass `qhh` and narrow write pass `qhh-writes`; both verbatim in
`.agents/review/queue-hh-codex-2026-12-03.md`). One Opus agent. Both passes NOT CLEAN; both found the pin
itself sound (the re-read, the schema read, the one write and the read-back carry the located controller).
Supervisor's triage against the code:
- An undo from the Event Log can be recorded as done without a write (both, HIGH): the undo checks the value
  it expects on an unpinned look-up, the save then finds "nothing to change" on the located controller and
  answers success. CONFIRMED; older than the range. REPAIR: the undo hands the values it expects to the save,
  and they are checked on the pinned re-read.
- The protection check runs before the controller is located and reads through the domain name, so its answer
  can come from another controller than the write goes to (general, HIGH): CONFIRMED and older; it is the
  app's own rule (every check of one change on the one located controller). REPAIR if the protection check can
  be made on the located controller the way a finished group module does it; otherwise the agent stops on it.
- The pre-write re-read accepts a row that came with an error, so a missing value reads as empty and a
  requested clear can be dropped (both, HIGH): CONFIRMED; older. REPAIR.
- A write whose reply is lost is filed Failed with no read-back (write 3): CONFIRMED; older; against the app's
  rule. REPAIR: read back on the same controller; not confirmed when that cannot be read.
- A readable RootDSE that names another host than the one located is ignored (both, MEDIUM): CONFIRMED.
  REPAIR: a positive mismatch refuses before the write.
- The undo's own audit row drops the refusal's fields, and its sentence says the account "was not read again"
  after the undo did read it (both, MEDIUM): CONFIRMED. REPAIR.
- A log call between the read-only verdict and its return can throw into a catch that then lets the save go on
  (general, MEDIUM): CONFIRMED. REPAIR.
- The new throw in the section-access directory carries only the error's text, so the session re-check takes a
  timeout reported on the error stream for an answer and does not try a second controller (general, MEDIUM):
  CONFIRMED and introduced by the range - repeated failures could end an operator's session. REPAIR: the cause
  travels with the exception so the existing retry rule sees it.
- README promises a warning some failed reads never log (general, LOW): REPAIR.
- The base version (general, LOW): bumped by the supervisor after the merge (`e5f90044`, 2.37.84); the range
  the reviewer saw ended before it.
Repairs by the same agent on `fix/queue-hh-dhcp-writable` (with its DHCP follow-up); verified by gates and
guard proofs; no further pass (UNREVIEWED).

OUTCOME of PACKAGE FF's repairs (2026-12-03): a fresh agent, nine commits, test code only (`e5120071` the log must be the statement before the return, two named exceptions each with its own test; `d5f1934e` every declaration, local function and switch arm, and a parse failure fails the test; `916a1b86` the older counts from the parsed inventory; `c92deaf5`, `af765f19`, `170e586f` the three gate tests; `8ccf73e4` one ticket-box finder; `9af1516d` every singleton registration form; `0bfe4282` every Progress.Begin). No stricter scan found a product defect. The supervisor checked the branch holds no product change, merged master in and gated `36ad918b`: build 17 warnings, xUnit 13866 (13856 + 10), format, diff-check, ASCII clean. Merged `fed70def`. No further pass: UNREVIEWED.

OUTCOME of PACKAGE HH's repairs (2026-12-03): the same agent, one commit each (`fc88e79a` a directory command's error keeps its cause, so the session re-check's retry rule sees a time-out reported on the error stream; `aa89479a` the pre-write re-read; `ff467fec` the read-only verdict and its log; `10bae0d3` a RootDSE that names another host refuses; `62613a10` the warnings README promises; `f718fda7` the undo's row and sentence; `2ba6993f` the undo's expected values checked on the pinned controller; `1b02ce91` a write that ended in an error is read back), AD Attribute Editor 1.7.30. STOPPED: the protection check on the located controller - the shared protected-principal check takes no controller, and the finished group module does not route it either; recorded as an open finding that needs its own plan. With them, a NEW change by the same agent: DHCP Authorization sends a change only through a writable controller (`86dd88f8`, 1.9.14) - reviewed on its own (`qhd`). Agent-run gates on `7234fadc` (master merged in; no code moved after): build 17 warnings, xUnit 13903 (13866 + 37), format, diff-check, ASCII clean. Merged `a9474507`, app 2.37.85. The review repairs: no further pass, UNREVIEWED.

DHCP AUTHORIZATION, WRITABLE CONTROLLER (2026-12-03), the one commit `86dd88f8` (merged within `a9474507`;
cross-family: codex-commercial, gpt-6.2-astra, xhigh; general pass `qhd` and narrow write pass `qhd-writes`;
both verbatim in `.agents/review/dhcp-writable-codex-2026-12-03.md`). Both passes NOT CLEAN; neither found a
change sent after a refusal. Supervisor's triage:
- The discovery call passes `-Discover` together with `-Credential`, which the cmdlet's discover parameter
  set does not take, so on a real host the discovery cannot bind and every change goes through the list; the
  new test's stand-in accepts the pair, and README says discovery runs under the module's credential
  (general 1, MEDIUM): CONFIRMED against the cmdlet's documented syntax and against the repo's other harness,
  which models the restriction; older than the commit. REPAIR: discovery without the credential, as the
  app's shared locator does it; the stand-in models the two parameter sets; README says what runs as whom.
- The controller's host name is read with a plain text conversion: a list-valued name becomes a type name
  and is used, a blank name ends the search though a later row is usable, a whitespace name is used (write
  pass; general 3): CONFIRMED. REPAIR: the first row that gives BOTH a confirmed writable flag and a usable
  name.
- A writable flag wrapped by PowerShell is not recognised, so a writable controller is refused (general 2):
  CONFIRMED. REPAIR.
- A read error that leads to the refusal is cleared without a log line (general 4, LOW); the page's note does
  not say a writable controller is needed (general 5, LOW): REPAIR both.
Repairs by the same agent on `fix/queue-hh-dhcp-repairs`; verified by gates and guard proofs; no further pass
(UNREVIEWED).

OUTCOME of the DHCP change's repairs (2026-12-03): the same agent, one commit each (`dac69a72` the writable discovery asked without a credential, the three stand-ins refuse the pair - with the credential put back thirty DHCP tests fail; `953f50c6` the first row that is both writable and named; `183bfbec` a wrapped flag; `fbbdc33e` a discarded answer's error logged; `a225c085` the page note), DHCP Authorization 1.9.15. Not established by the agent: that the directory cmdlet's error text never carries a credential (recorded unverified). Agent-run gates on `e9394a1e` (master merged in; no code moved after): build 17 warnings, xUnit 13916 (13903 + 13), format, diff-check, ASCII clean. Merged `6c029fc0`. No further pass: UNREVIEWED.

OUTCOME of PACKAGE DD's repairs (2026-12-03): thirteen items, one commit each - the first by the package's own agent (`69e563ac`, the shared test harness), the other twelve by a fresh agent (`96781654` the fields, the tally and the mail rows say only what is known; `26cccec1` per-room facts in the stored row; `6b0e1fad` rows not read prove nothing; `d984d65d` an interrupted job; `39d1d9b1` a queued job cancelled before it starts; `32d67343` a job that could not start; `d9cbd971` the page's job summary; `71ea922b` the single-room subject; `61fb3735` room-list membership; `299f9ddd` the first write refused; `47a1fe51` an on-premises command never sent; `cb8f9d0b` the small ones and Conference Rooms 2.22.14). No other job kind was found with the could-not-start-is-success predicate (Comms-10k sends its own result; the message-trace job's completion was not read in full - recorded unverified). The supervisor checked the audit calls are as many as on master, merged master in twice (it moved) and gated `7a35d453`: build 17 warnings, xUnit 13942 (13916 + 26), format, diff-check, ASCII clean. Merged `47b41588`. No further pass: UNREVIEWED.

PACKAGE II (2026-12-03), merged `a5e80ff7`, range `713af62d..a5e80ff7`: the cross-family review COULD NOT RUN. Both Codex runs (general `qii`, write pass `qii-writes`) exited at once: the harness's settings file was damaged by the supervisor starting the two in the same second (`.agents/state.md`, Blockers). Per the guidance's fallback the range is reviewed SAME-FAMILY: two fresh Claude agents on Fable (author Opus), read-only, blind, on the same two prompts. Results and triage follow below when they return.

PACKAGE II - RESULT AND TRIAGE (2026-12-03), SAME-FAMILY (two fresh Claude agents on Fable, the author on
Opus; read-only, blind; general pass and narrow write pass; both reports in
`.agents/review/queue-ii-samefamily-2026-12-03.md`). No cross-family result exists for this range: the harness
could not run. General pass: no CRITICAL, HIGH or MEDIUM; two LOW; one older residual; test notes. Write
pass: no finding at any severity; the same older residual as an observation. Both verified from the code that
the add's membership read, the write and the read-back carry the one located controller, that it is located
once and never reused, and that the no-controller refusal precedes anything sent and the permission ask.
Supervisor's triage against the code:
- LOW 1 (the controller is located only at the add, AFTER the row's metadata is written, while the preflight
  still goes through the domain name; so a row can end Partial for a reason that was knowable before any
  write, and a located controller that does not answer is not replaced): CONFIRMED. REPAIR: the room-list
  preflight locates the controller before any write, refuses there with nothing written when none is located,
  reads on it, and hands it to the add. A forced rediscovery when the located controller fails its first read
  only if the shared locator offers a rate-limited one on this path; otherwise reported.
- LOW 2 (a failure on the located controller before the write does not name it, and a clean add logs it
  nowhere): CONFIRMED. REPAIR.
- Test notes (an assertion that cannot fail; no test for a located controller whose first read fails; the two
  audit fields not asserted at the no-controller end; two stale comments): REPAIR.
- Older residual, both passes (the room is found by a read that is not on the located controller and is added
  by its distinguished NAME; a room renamed or moved and not yet replicated there is not found, and a name
  taken by another object would add that object): LEFT and recorded. The cure is Group Management's form (the
  member read by GUID on the located controller and written as a GUID binding), whose own acceptance by the
  directory module is still an open dev check.
Repairs by the package's agent on `fix/queue-ii-repairs`; verified by gates and guard proofs; no further pass
(UNREVIEWED).

OUTCOME of PACKAGE II's repairs (2026-12-04): the package's agent, three commits (`1efddc4f` the controller located in the room-list preflight before any write and handed to the add, with a refusal when the group changed domain in between; `dfa4cb3d` failures before the write name the controller, the located controller is logged, the missing test, Conference Rooms 2.22.16; `f5c7ab7a` the two stale comments). A forced rediscovery is not offered on this path without changing shared code - reported, not done. The supervisor checked that the stored controller lives for one room's apply only. Agent-run gates on `29b37991` (master merged in; no code moved after): build 17 warnings, xUnit 13956 (13950 + 6), format, diff-check, ASCII clean. Merged `e541181d`. No further pass: UNREVIEWED. Then the supervisor's full gate on master itself at `e541181d`: xUnit 13956, Pester 752, build 17 warnings, format, diff-check and ASCII clean.

## The reload-required amendment to the session-check plan (cc8cccd5) - same-family (Opus; the author Fable), one pass, 2026-12-04

Verbatim: `.agents/review/session-check-reload-plan-samefamily-2026-12-04.md`. The Codex harness could not run
(its settings file is damaged). No CRITICAL or HIGH; the fail-open analysis was found sound against the code.

Supervisor's triage:
- F1 MEDIUM (a lost download answer ends the handler as a cancellation, which the framework ignores - the
  circuit stays up; the plan says in 5.11, 5.12 and 15 that it ends the circuit): ADMITTED; the planner
  re-checks the two framework lines the reviewer quotes. REPAIR - blocks the build.
- F4 MEDIUM (the exec summary does not say that the reload stops what is left of a run and loses what a
  finished run showed): ADMITTED. REPAIR - blocks; and it is told to the owner.
- F2 MEDIUM (the browser's "leave this page?" prompt depends on an acknowledged repaint): ADMITTED, as a
  stated limit.
- F3 MEDIUM (nothing guards the name of the browser function the server calls): ADMITTED - a test and its
  mutation in slice 3b.
- F5 MEDIUM (slice 3c: the line would say "released to the browser" when the connection was down; three pages
  would write a success line and then a failure line): ADMITTED - slice 3c and the owner's question are
  reworded before he is asked.
- F6 to F9 LOW (the reconnect display against the inert page; tabs blocked while the directory is healthy when
  the interval is shorter than a lookup or a reconnect falls inside a long wait; one audit line per blocked
  tab and the timer's two-failures rule until slice 4; two missing tests): ADMITTED as plan edits.
- The reviewer's owner question 1 (should the notice tell the operator to wait for a running job): NOT put.
  The supervisor keeps the planner's three-sentence notice, which says a run may still be going and that
  reloading can stop it; the consequence is told to the owner. Question 2 belongs to owner item 7.
Repairs by the planner in one further commit on the branch; no further pass (UNREVIEWED).

OUTCOME of the reload-required plan's repairs (2026-12-04): the planner, one commit (`d2ace908`), all nine
findings and the reviewer's first dangerous assumption written into the plan in place; it re-read the
reviewer's framework quotations and found none wrong, and added what the reviewer could not check (an upload
stream's time-out does end the circuit). Its own first hand-back's claim that an unanswered interop call tears
the circuit down was the error F1 found. Merged `6bf2b748`. No further pass (UNREVIEWED).

## Package JJ (Cloud Password Reset answers by how far the reset got), merge dd52d289 - same-family (two Fable agents; the author Opus), general and write pass, 2026-12-04

Verbatim: `.agents/review/queue-jj-samefamily-2026-12-04.md`. The Codex harness could not run. No CRITICAL or
HIGH from either pass; both found the handler sound (stage placement, rows and alerts once on every path, no
new route for the password).

Supervisor's triage:
- MEDIUM, both passes (a password mail whose answer was lost is reported "could not be delivered ...
  discarded", `SendFailed`, FAILED, though the owner may hold the password; README and the module's document,
  as the package wrote them, call that case `Unconfirmed`; the test that pins `Unconfirmed` gets there with a
  throwing substitute): CONFIRMED in `Services/EmailService.cs` - the catch of `SendCloudPasswordResetAsync`
  turns every exception of the send, `client.SendAsync` included, into false. Older than the range; the range's
  own text makes it its defect. REPAIR: three answers from the password mail (accepted / not sent / not
  known), "discarded" only when it is certain the owner did not get it.
- LOW, both (the failure log in that catch is unguarded - a throwing logger turns a refused mail into
  `Unconfirmed`): CONFIRMED by reading. REPAIR.
- LOW, general (the mail client's disposal runs after the acceptance outside every guard; not verified against
  MailKit): PLAUSIBLE. REPAIR (guard it).
- LOW, general (the once-only flags and the catch's Delivered arm on the mail route are held by no test - the
  named test passes on the alert sender's own guard): ADMITTED. REPAIR.
- LOW, both (the two new alerts do not say the password was changed; the NOT CONFIRMED subject is the same as
  the one for a password write whose reply was lost): ADMITTED. REPAIR through the alert's existing result
  text.
- LOW, general (the document's "What is audited" names only `Indeterminate` as filed Undetermined): REPAIR.
- Process, both reviewers: each wrote one scratch file outside its permitted report (one into the user temp
  folder, one into the session scratchpad) and deleted it; the repository was not touched. Recorded.
Repairs by the package's agent on `fix/queue-jj-repairs`; gates and guard proofs; no further pass (UNREVIEWED).

OUTCOME of PACKAGE JJ's repairs (2026-12-04): the package's agent, six commits (`64388110` the three answers
of the password mail; `d1cbb014` the failure log guarded; `cab98607` the client's disposal after an accepted
send absorbed; `5c7b34fa` the once-only test on the mail route; `23f5e09a` the alerts' Result row; `20559a3d`
the documents; Cloud Password Reset 1.2.18), nothing admitted left. Classification read from MailKit 4.16.0's
own XML documentation in the local package cache. Agent-run gates on the merged tip (13988 xUnit), merged
`edf2d2df`, app 2.37.88. No further pass (UNREVIEWED).

## Package KK (a not-confirmed operation is not shown or counted as Failed), merge 0929b21d - same-family (one Fable agent; the author Opus), one general pass, 2026-12-04

Verbatim: `.agents/review/queue-kk-samefamily-2026-12-04.md`. The Codex harness could not run. No CRITICAL or
HIGH. Found sound: no failure in the four modules now reads not confirmed or succeeded; no scope completes
twice or never; the usage counts add up and are safe across versions; filters, badges, the export, the undo
and reversed checks are unaffected.

Supervisor's triage:
- MEDIUM (Conference Rooms opens its own trace scope and completes it with a yes/no, so an apply filed
  Undetermined completes Failed; README, as the package wrote it, says that never happens): CONFIRMED -
  `ConferenceRooms.razor`, `op.Complete(r.Success, r.Message)` twice; the bulk processor's row. REPAIR, from
  the same determination the audit row uses; one more sweep of every self-completed scope.
- A cancel filed Cancelled completes Failed (Blocked Senders' unblock; the Conference Rooms bulk row); the new
  completion cannot say Cancelled: CONFIRMED for Blocked Senders by reading. REPAIR; with it the older
  standalone step traced Cancelled that completes Success.
- LOW (Blocked Senders' not-confirmed unblock writes its `BackendWrite` step as Failed one line above the
  fix): CONFIRMED by reading. REPAIR.
- LOW (actions recorded before the build stay under Failed until they age out; README says "never"): ADMITTED.
  REPAIR the text.
- LOW (a Migration eligibility check that could not be made is filed Undetermined, so it now counts as Not
  confirmed though nothing was sent; the tip and README say "a change"): ADMITTED. REPAIR the wording only -
  no Migration code.
- LOW (one usage repository test would pass without the fix): ADMITTED. REPAIR.
- LOW, older (Emergency Disable's "Sign out again" that errors after its revoke completes its own operation
  Failed and files the Undetermined row under a second operation): LEFT and recorded.
- Process: one loosely scoped search of the reviewer listed matching lines from files it was told not to
  read; it opened none. Recorded.
Repairs by the package's agent on `fix/queue-kk-repairs`; no further pass (UNREVIEWED).

OUTCOME of PACKAGE KK's repairs (2026-12-04): the package's agent, five commits (`45659238` Conference Rooms'
scopes complete as their audit row is filed; `b6dd604b` a cancel completes Cancelled; `741575ac` Blocked
Senders' not-confirmed step; `8c831268` the test that could not fail; `edafb0b8` the usage tip and README),
with a sweep of every self-completed trace scope. Not repaired because not admitted: the reviewer's suggested
source guard against a yes/no completion beside an Undetermined or Cancelled filing; two smaller test gaps.
Agent-run gates on the merged tip (13991 xUnit), merged `4dc8d521`, app 2.37.89. No further pass (UNREVIEWED).

## Package LL (Conference Rooms: an empty mail tip setting always means no mail tip), merge 3fe87386 - same-family (one Fable agent; the author Opus), one general pass, 2026-12-04

Verbatim: `.agents/review/queue-ll-samefamily-2026-12-04.md`. The Codex harness could not run. No CRITICAL,
HIGH or MEDIUM. Found sound: both settings read with no fallback; never saved, saved blank and white space all
make a type with no mail tip; no room is given a wrong tip, written or cleared; synced and unsynced rooms and
the preview use the same plan; nothing says a tip was set when none was.

Supervisor's triage:
- LOW 1 (both settings are still required by default, so a blank one shows the red asterisk and "required
  fields that are not yet configured" although the help says to leave it blank): CONFIRMED -
  `Modules/ModuleConfigField.cs` `Required = true`; `Services/ModuleConfigService.cs` reads it. REPAIR.
- LOW 2 (a room holding the setting's own earlier text is left in place once the setting is blanked; README's
  "changed since" does not plainly cover "blanked"): ADMITTED. REPAIR README; the helps stay.
- LOW 3 (no test pins the named site's own mail tip; the theory's row passes either way): ADMITTED. REPAIR.
- LOW 4, older cause (the Type CSV's Site is compared exactly, so "adgt" is outside the site; with the setting
  empty that room's site tip is now cleared, not replaced): ADMITTED - repaired only if every other reader of
  the site treats such a value as that site; otherwise handed back as its own piece.
- Noted by the reviewer, not counted: the tip is read from settings more than once per apply over a config
  read that fails open (older); a mock-up still says "built-in default" (recorded in state section 5).
Repairs by the package's agent on `fix/queue-ll-repairs`; no further pass (UNREVIEWED).

OUTCOME of PACKAGE LL's repairs (2026-12-04): the package's agent, three commits (`b139ce47` the two settings
optional; `00e9e889` README; `fec1e5d1` the ADGT site's test; Conference Rooms 2.22.19). LOW 4 NOT repaired:
the agent's list showed no reader treats "adgt" as the site and the tag builder disagrees with the rest, so
the brief's condition for a small repair was not met - recorded as an open finding. Agent-run gates on the
merged tip (14020 xUnit), merged `2c9d7391`. No further pass (UNREVIEWED).

## Session check slice 3b (reload required), merge aebfbd8c - same-family (one Fable agent; the author Opus), one general pass with the fail-open lens, 2026-12-04

Verbatim: `.agents/review/session-check-slice3b-samefamily-2026-12-04.md`. The Codex harness could not run. No
CRITICAL, HIGH or MEDIUM. Found sound: no path on which a marked tab hands a message to page code or starts a
check; no message that now passes unchecked; no tab marked by anything but its own failed activity check; the
script call cannot throw into or block the gate or the reconnect hook and its unanswered task is observed; the
test seams are null in production; nothing left expects the notice to come down; framework claims checked
against the public source.

Supervisor's triage:
- LOW 1 (a marked tab disconnected longer than the framework keeps its circuit resumes on a new, unmarked
  circuit with no page load; the browser stays blocked, but README's "nothing it sends afterwards is run or
  checked again" is untrue of it): ADMITTED - the plan's section 15 already states the limit. REPAIR README.
- LOW 2 (`inert` is on `.app-shell`, which contains the only scroll container on the desktop layout, so the
  blocked page cannot be scrolled; the stylesheet's comment says it can; from the HTML standard, not seen in
  a browser): ADMITTED, and it matters - the notice tells the operator to check what a run changed and the
  reload loses what the screen shows. REPAIR: the block goes on the content, not the scroll container.
- LOW 3 (no test executes the browser function - removing a step fails nothing; one freshness assertion
  passes without its term): ADMITTED. REPAIR as far as the project can without a browser runner: a test over
  the rendered root document that holds each step's text, said to be text; the assertion made to bite.
- LOW 4 (`document.addEventListener('blazor:enhancedload', ...)` never fires; the observer covers it): ADMITTED.
  REPAIR - the documented registration or removal.
Repairs by the slice's agent on `fix/session-check-3b-repairs`; no further pass (UNREVIEWED).

OUTCOME of SLICE 3b's repairs (2026-12-04): the slice's agent, five commits (`eda8de46` the blocked page can
still be scrolled; `38a0e7ef` the documented `enhancedload` registration; `18f676fa` a test that holds the text
of the script's steps and its style rule; `f8d16720` the freshness assertion bites; `b49d8f19` README). All
four findings addressed; finding 1 by README's clause, not by a change of behaviour. The supervisor's full gate
on the tip with master merged in (14065 xUnit), merged `32b9973e`, app 2.37.92. No further pass (UNREVIEWED);
what the browser does is the owner's dev check.

## Session check slice 3c (an export's audit line is written when the file is sent), merge 2250f6e4 - same-family (one Fable agent; the author Opus), one general pass, 2026-12-04

Verbatim: `.agents/review/session-check-slice3c-samefamily-2026-12-04.md`. The Codex harness could not run. No
CRITICAL, HIGH or MEDIUM. Found sound: the helper tells a fault at once from a sent call correctly; one
callback per send; the operator's cancel cannot be swallowed; every line's action, target, counts, ticket,
actor and extra match the base and come from locals taken before the first await; no line on any refused or
not-built path; sent-then-failed cannot invert; busy flags, activities and the held file are released.

Supervisor's triage:
- F1 LOW (README says a call that faults as it is made records nothing; Defender, the detail download and
  Downloadable Reports write their failure line for it): ADMITTED. REPAIR README.
- F2 LOW (the replaced time-out test no longer holds the filter that tells the operator's own cancel from a
  time-out in the detail download's catch): ADMITTED. REPAIR - the old case back as a second test.
- F3 LOW (the tripwire is complete today but would miss a bypass through the helper's public constant, a file
  outside the pages folder, or an audit in a helper method): ADMITTED. REPAIR what is cheap; the rest said in
  the test's comment.
- F4 LOW (the "sent, not confirmed" sentence is cleared only by the next export click on four pages; on
  BitLocker Recovery it can sit above a later search's keys that were never exported): ADMITTED. REPAIR.
- Not counted by the reviewer: Message Trace's audit callback is the only one not wrapped, as at the base.
Repairs by the slice's agent on `fix/session-check-3c-repairs`; no further pass (UNREVIEWED).

OUTCOME of SLICE 3c's repairs (2026-12-04): the slice's agent, four commits (`2f90be4d` README; `9021b152` the
cancel filter's test; `8656573c` the tripwire over the whole app and the private constant; `8e79dcb9` the
notice cleared where the content is replaced, on four pages), all four findings addressed. Agent-run gates on
the merged tip (14075 xUnit), merged `59ebcdc1`, app 2.37.93; then the supervisor's full gate on master itself
at `bb3c30d4` (14075 xUnit, 752 Pester). No further pass (UNREVIEWED).

## The dev fix (a held inbound activity runs on the context it arrived on), 9bc58b5d..4d2ae9c2 - same-family (one Fable agent; the author Opus), one general pass, 2026-12-07

Verbatim: `.agents/review/dev-fix-gate-release-context-samefamily-2026-12-07.md`. The Codex harness could not run. No
CRITICAL, HIGH or MEDIUM. Found sound: the claim about the framework (the root-component batch is sent through the
inbound pipeline from inside the dispatcher with no second marshal; the renderer asserts access; the failure is
logged at Debug); the decision and the run are one synchronous stretch on the arrival context, the re-decide path
included; order across mixed batches; no thread waits on the context; faults reach the awaiter once; the fast path
unchanged. No other handler in the app invokes `next` off its arrival context.

Supervisor's triage (each checked against the code at the head):
- LOW 1 (`ReleaseOnAsync` posts `released.SetResult(Release(...))`; a throw there, or a post the context never
  runs, leaves the decider waiting for ever): ADMITTED for the throw - REPAIR: the decider is always answered, the
  throw is logged, what waits is dropped. NOT REPAIRED for a post the context never runs: a context that stops
  pumping is a tab that is gone.
- LOW 2 (test gaps: a hand-over or a close while a release waits on the context; the production pipeline composed
  with the usage handler; rows that pass before the fix; the execution-context test does not show a check ran):
  ADMITTED for the hand-over, the close and the execution-context assertion - REPAIR. The composed pipeline is the
  page-load check's job (`docs/PageLoadCheck-Plan.md`); the rows that pass before the fix are held by the agent's
  own mutations.
- LOW 3 (the version is unchanged at the head): NOT A FINDING - the supervisor bumps the base version at merge.
- LOW 4 (two sentences of the class remarks are true only in part): ADMITTED. REPAIR.
- Pre-existing, outside the range, recorded as open in `.agents/state.md`: a dropped first batch ends the circuit at
  Debug with no notice a root component could show; the open hold checks no hand-over or closed tab.
- The reviewer's note for the page-load check: include an enhanced navigation on a tab that is no longer fresh.
Repairs by the fix's agent on the same branch; no further pass (UNREVIEWED).

## The page-load check's plan, docs/PageLoadCheck-Plan.md at 1459ea25 - same-family (one Opus agent; the planner Fable), 2026-12-07

Verbatim: `.agents/review/page-load-check-plan-samefamily-2026-12-07.md`. The Codex harness could not run. Nothing
CRITICAL. The reviewer redid the load-path survey: no route out of the process on a page load today, as the check
configures the app. Found sound: the DHCP seam's timing, the Exchange Online and Graph refusals, the LSA rule, the
warm-up, the runspace counter, the loopback listener and cookie, the freshness scenario, hosting through the
host's diagnostic events, the gate integration; the check would fail on the dev defect through several signals.

Supervisor's triage:
- F1 HIGH (the exec summary says every outside service is replaced and the check fails if anything reaches
  outside; in fact Exchange Online is closed by blank settings, the AD search and OU services and about 80
  PowerShell sites stay real, and a non-PowerShell directory read on a load path would pass unseen): ADMITTED - true
  by the plan's own construction (three detectors: stand-in calls, runspaces, named log lines). REPAIR the summary;
  the owner is told the correction.
- F2 HIGH (the residual is an exception to the owner's rule and is not said to be one; part is preventable with no
  shipped change by hiding the ActiveDirectory and DhcpServer modules from the check's process and refusing to
  start otherwise): ADMITTED. REPAIR: the planner probes the measure (listing modules only), designs a call-site
  guard for the routes it does not cover, and rewrites the owner's choice. The child-process idea is not taken now.
- F3 MEDIUM (environment variables supply unset keys; a name entry reaches `Program.cs` 157-158's Windows name
  lookup before Build): ADMITTED - the supervisor read those lines. REPAIR: an allow-listed environment and proofs.
- F4 MEDIUM (the proofs run after start-up; a missed hook fails open): ADMITTED. REPAIR.
- F5 MEDIUM (the "live" criteria test only the layout; a dead page body passes): ADMITTED. REPAIR, with the fix
  reviewer's scenario (an enhanced navigation on a tab that is no longer fresh).
- F6 MEDIUM (the proof's must-fail tests must not start the program a second time): ADMITTED. REPAIR.
- F7 to F10 LOW: left to the planner, each answered in its hand-back.
Repairs by the planner on the same branch; no further pass (UNREVIEWED).

## The page-load check, part one (the safety layers), 490d97c6..b4445923 - same-family (one Fable agent; the author Opus), one general pass, 2026-12-07

Verbatim: `.agents/review/page-load-check-part1-samefamily-2026-12-07.md`. The Codex harness could not run. No
CRITICAL, no HIGH. Found sound: the blank audit-root dead-man, Stage B refusing without Stage A, the second-host
refusal, A1 to A3, B1 and B2, every stand-in, the scanner's opcode decoder and its folding, every non-PowerShell
row except the credential-locker rows. Not confirmed by the reviewer (it ran nothing): the PowerShell rows' counts
against the compiled app, the `Closed(C3)` proof, the third-party "cannot reach outside" markings.

Supervisor's triage:
- M1 (the credential-locker rows say "only for a module with a secret ID"; the vault client's constructor reads the
  locker at construction under the default target): ADMITTED - the supervisor read `DelineaService`'s constructor
  (`LoadCredentials()` under `vault.CredentialTarget`) and `VaultSettings.FromConfiguration` (default
  `Delinea_Client`). REPAIR: a run-unique target, proved; and a search for the same shape at start-up.
- M2 (nothing makes Stage 0 a condition of the start; Stage 0c undoes 0a's proof once PowerShell rewrites the
  environment): ADMITTED. REPAIR: the hook cannot be armed without a passed Stage 0; the names PowerShell sets are
  named with their exact values.
- M3 (`StandInTests` calls the real DHCP list method on the strength of a seal it does not first verify): ADMITTED -
  the supervisor read the test. REPAIR: safe by construction, and the same shape hunted in the rest of the range.
- M4 (the module proof looks for two names; auto-loaded commands leave no import evidence): ADMITTED. REPAIR: an
  allow-list of what a runspace may list.
- M5 (free-text classifications; the "reached only from" claims are not pinned): ADMITTED. REPAIR: a closed set
  that refers to proofs that exist; direct callers pinned for the rows that rest on them.
- M6 (the runspace tripwire's window): ADMITTED. REPAIR: one baseline before the entry point; its limits stated.
- L7 (data-protection keys under the user's profile despite the ephemeral provider): to be verified against the
  framework and closed. L8 to L14: left to the agent, each answered in its hand-back.
Repairs by part one's agent; no further pass on them alone - part two's review covers the whole range.

## The page-load check, the whole range 490d97c6..082c9bae - same-family (one Fable agent; the author Opus), one general pass, 2026-12-07

Verbatim: `.agents/review/page-load-check-whole-samefamily-2026-12-07.md`. The Codex harness could not run. No
CRITICAL. The reviewer: no path found by which the check as written reaches anything real; the live start's order
is sound; the repairs made after part one's review are real. Not confirmed without running: the race with the main
suite in a shared temp folder, the hosted runner's module folders, the framework's event order for the roots line.

Supervisor's triage:
- H1 (a page whose own body is not interactive passes: the status frame and the theme picker are the layout's, and
  the circuit's "Update root components succeeded." is written whether or not the page is one of the roots):
  ADMITTED - true by construction of the three signals. REPAIR: a static proof over the compiled routes and a
  per-visit proof that the page's body is among the roots added.
- M2 ("nothing new beside the run's root" reads a shared temp folder): ADMITTED and ALREADY REPAIRED after the
  reviewed head (`2428cb59`, the run's own parent folder); it is what stopped the build agent in the full run.
- M3 (the browser's complaints while the new document loads are filed as not judged, and late ones are cleared at
  the next visit): ADMITTED. REPAIR.
- M4 (a PowerShell call site needs no proof; hiding the modules does not stop engine-only reach, and the runspace
  tripwire reports afterwards; the developer guide over-claims): ADMITTED as stated. The text is repaired. Whether
  to accept "one call, then red" or to build a reachability proof is the owner's: it is an exception to his rule
  of the kind he accepted on 2026-12-07 and not the one he was told. PUT TO HIM.
- L5 to L12 (a failed step swallows its window; the stop is not verified; a start that fails late leaves the app
  running unread; Stage 0 creates before it judges where; the enhanced navigations ask for no click; nothing
  proves the live project ran a test; the module rule's edges; README wording): left to the agent, each answered.
Repairs by the check's agent; no further pass (UNREVIEWED).

## The plan for the deploy to apply the vault settings (7da4fa4e) - same-family (one Opus agent; the author Fable), 2026-12-08

Verbatim: `.agents/review/deploy-vault-settings-plan-samefamily-2026-12-08.md`. The Codex harness could not run. No
CRITICAL; 1 HIGH, 3 MEDIUM, 6 LOW. Found sound: where the write sits, the account of `finally` and the manifest
flag, "no rollback in deploy.ps1", the preview staying read-only, the request rule against `VaultSettings.cs`.

Supervisor's triage (F1's and F2's cited lines read in the scripts; they hold):
- F1 HIGH (a replace that fails part-way leaves an unchecked file or none, the pool is started on it, the next
  deploy reads "no file" as a fresh install and refuses, and the mirror deletes the saved copy): ADMITTED.
  `deploy.ps1`'s `finally` starts the pool whenever the mirror succeeded; `/XF appsettings*.json` does not match
  `appsettings.json.<guid>.old`. REPAIR: an unverified write leaves the pool stopped; the saved copy survives the
  mirror; the deploy itself can put it back.
- F2 MEDIUM (between the slices `-Prod -CopyAppSettings` carries dev's vault lines to prod unchecked): ADMITTED,
  `promote-dev-to-prod.ps1` copies dev's file when the switch is given. REPAIR in slice 1: that promotion refuses
  when the two files differ in any of the three keys.
- F3 MEDIUM (slice 2's proof starts from a file the path-base step has already rewritten): ADMITTED; written into
  slice 2, which now needs its own go.
- F4 MEDIUM (the Exec summary says more than the body does: "dev up on the new vault", "three lines and nothing
  else"; leaves out the two directory-read credential IDs, the copy-settings gap, the whole deploy needed to go
  back, the new refusal of partial values; asks for prod and the installer too): ADMITTED. The summary is rewritten
  and asks for slice 1 alone. THE SUPERVISOR HAD ALREADY RELAYED the two over-statements to the owner and corrects
  them to him.
- F5, F6, F7, F9, F10 LOW: taken. F8 is moot: slice 3 (the installer's wording) is dropped - the installer is the
  environment-neutral tool and the ruling is about this owner's deployed copies.
Repairs by the planner; no further pass (UNREVIEWED).

## The plan for the Platform-only vault (36a05455) - same-family (one Opus agent; the author Fable), 2026-12-08

Verbatim: `.agents/review/platform-only-vault-plan-samefamily-2026-12-08.md`. The Codex harness could not run. No
CRITICAL; 2 HIGH, 4 MEDIUM, 5 LOW. Found sound: prod through the shared database (saves are upserts of named
keys, Module Config saves only changed keys, nothing copies between the plain and the Platform keys; removing the
start-up key remap does not touch prod); nothing at start-up reads a secret; the lock-out path; every secret-ID
setting covered.

Supervisor's triage (H1's lines read in `Services/DelineaService.cs`: the token request posts the client ID and
secret to the token address):
- H1 HIGH (anyone with Admin Settings can now point the vault login - client secret and token - at an address of
  their choosing, and the name box at any stored login of the pool account; today that takes write access to the
  server's file): ADMITTED as a real change of who is trusted. REPAIR: every change audited and mailed to the
  administrators; user-info, query string and fragment refused; said plainly in the Exec summary. WHETHER THAT IS
  ENOUGH IS THE OWNER'S: put to him.
- H2 HIGH (the Exec summary omits that the Platform login must already be stored for dev's pool account under the
  name typed; "In use" would show before any read worked): ADMITTED. The record says it is stored
  (`Delinea_Platform_Client`, 2026-11-12, unverified on the host).
- M1 (with the fallback gone, every protection-checked write on dev is refused until both Directory Read boxes
  are filled; an empty module box refuses): ADMITTED, into the Exec summary.
- M2 (the tests cover one constructor; a `GetSection("Delinea")` slips the search): ADMITTED, tripwires added.
- M3 (five hours is not credible): ADMITTED IN PART - the whole-tree wording ban, the comment sweep and the
  Constitution line are cut; operator-visible text stays (Known Failure Class 5).
- M4 (on promotion day dev and prod share one vault connection): ADMITTED, into the Exec summary.
- L1 to L5: taken (L1 held to "audit events are additive only"; L4 to "Later" unless it is new behaviour).
Repairs by the planner; no further pass (UNREVIEWED).

## The Platform-only vault change, the core ff5d661e..f91287a1 - same-family (two Fable agents; the author Opus), a defect hunt and a narrow pass, 2026-12-08

Verbatim: `.agents/review/platform-only-vault-core-samefamily-2026-12-08.md` (the hunt: no CRITICAL, no HIGH, 1
MEDIUM, 10 LOW) and `.agents/review/platform-only-vault-core-writes-samefamily-2026-12-08.md` (the narrow pass: 5
LOW). The Codex harness could not run. Both found sound: every secret ID is read through the one resolver under its
Platform key; nothing reads, writes, renames or deletes an old key, at a save or at start-up; nothing falls back; no
constructor or registration reads the file or the credential store; a missing or invalid file refuses every read and
the application still starts; with no Directory Read ID every protection-checked write is refused; no secret, token
or body is logged; the saves are one transaction each and report a partial save as one.

Supervisor's triage (lines read in `Services/DelineaService.cs` and `Services/VaultConnectionSettings.cs` at the
branch's tip):
- Hunt F1 MEDIUM (the two Directory Read saves now always audit under `ProtectedPrincipals:PlatformDirectoryReadSecretId`
  and `...PlatformGraphDirectoryReadSecretId`; the plain section names can no longer be written by this build): NOT A
  DEFECT, BY DESIGN. The section names the row that was written, which is the rule an earlier review made the code
  keep (`AdminSettingsSecretAuditKeyTests`); both names are ones a Platform instance already wrote, so nothing is
  invented; filing under the plain name would record a change to a row this build never writes and the older build
  reads. README states it. FOR THE OWNER when natural, not asked now: a reader that filters on the plain names sees
  the older build's rows only.
- Hunt F6 / narrow F1 LOW (the token is dropped outside its lock; `TokenExpiry.AddMinutes(-5)` on `MinValue` throws,
  and one interleaving leaves every later read throwing until a restart; the same shape before the change):
  CONFIRMED from the lines. REPAIR R1.
- Hunt F5 / narrow F2 LOW (the last-read record names the wrong cause: a login that could not be reached recorded as
  "the vault did not return the secret", a 5xx as "did not accept the login", a returned but incomplete secret as
  "not returned", an unreadable credential store as "no stored login"): CONFIRMED; the status line shows it. REPAIR
  R2. A cancelled read recording nothing is left; the summary is made to say "the last read that finished".
- Hunt F2, F3 / narrow F3 LOW (`Read()` can throw on an unpaired surrogate and the throw is cached; a file-level
  failure with a passing cause is kept for the life of the process): CONFIRMED. REPAIR R3 - a connection or a refusal
  about the file's content is kept; a missing or unreadable file is looked for again at the next secret read. THIS
  CHANGES THE AMENDMENT'S "once per process" for those two cases, on the supervisor's judgement: the owner rules out
  recycling a deployed instance by hand, so a passing lock at the first read must not need one.
- Hunt F4 LOW (a log provider that throws turns a refused read into an exception): CONFIRMED. REPAIR R4.
- Hunt F8 LOW (the "values in no other file" test walks the disk, so an ignored local file can fail it on one
  machine - the main checkout holds ignored logs and tool folders): CONFIRMED. REPAIR R5 (the tracked files only;
  fails if the list cannot be had). Its third point (the login's name in README) is gone since the docs merge.
- Hunt F11 LOW (no guard for a third secret-ID name): REPAIR R6, a catalog test only.
- Narrow F5 LOW (Admin Settings: when one Save changes both IDs and only the Graph one is written, the message
  leaves out that it was; not changed by the range): REPAIR R7 if small, else handed back.
- Hunt F7 LOW (the client follows redirects, so a 307/308 from the token address re-posts the client secret; the
  same before the change): NOT REPAIRED NOW, OPEN. The Platform login has never run in the application on the host;
  if the real token address answers with a redirect, refusing it would break the login on the day of the deadline.
  To be decided after dev is seen working.
- Hunt F9 LOW (source-text tests a rename would satisfy; start-up's "old rows untouched" is pinned by text, not by
  behaviour): NOT REPAIRED, OPEN (test strength; both reviewers read the start-up path and found no write).
- Hunt F10 / narrow F4 LOW (the deploy script, the installer and the test tool still take and describe `Delinea:*`
  settings the application no longer reads): KNOWN, OPEN - the plan leaves the scripts for a later slice. The deploy
  the owner runs passes none of those parameters, so its false warning is not printed.
Repairs by one Opus agent (`brief-plat-e.md`); no further pass (UNREVIEWED).

## The Platform-only vault change, the later part f91287a1..0da55398 - same-family (one Fable agent; the author Opus), one pass, 2026-12-08

Verbatim: `.agents/review/platform-only-vault-tail-samefamily-2026-12-08.md`. The Codex harness could not run. No
CRITICAL, no HIGH; 2 MEDIUM, 7 LOW. Found sound: the status line reads no file and no stored login and sends
nothing, holds no control, sits inside the page's authorisation, and says "worked" only from a recorded outcome; no
secret, token or file content can reach it; the version is 2.37.95 in all three properties and no module version
moved; README's new section checked claim by claim and true but for one cell; the range changes no secret-ID read
or write, no audit name, no request and no protection check.

Supervisor's triage (F1 and the spec's header read with git at `0da55398`):
- F1 MEDIUM (the wording commit glued words in the secret-ID help strings - "Delinea secret IDfor the ...",
  "Delinea secretcontaining ..." - shown under every secret-ID box on Module Config; the range's own test only
  looked for "Secret Server"): CONFIRMED. REPAIR R8, with a test that fails on the glued forms.
- F2 MEDIUM (the module spec's header was stamped 2.37.95 "verified against" while its next line says it was last
  verified at a 2.37.4 commit; the spec, the developer guide and three module docs still say "Secret Server"; the
  Constitution says Secret Server is the only backend implemented): CONFIRMED - the stamp was the plan's and the
  supervisor's instruction, and it was wrong: nothing re-verified the document. REPAIR R9 - the header goes back
  to 2.37.4, the false sentences in the spec, the guide and the three module docs are corrected (words only). THE
  HEADER'S DRIFT (2.37.4 against 2.37.95) STAYS VISIBLE, as it was before this change. The Constitution is the
  owner's: the drift stays recorded for him.
- F3 LOW (eight log messages still say "Secret Server", in the log the status line sends the reader to): REPAIR
  R10. The constant's name `SecretIdFieldLabelOnOldVault` is left.
- F4 LOW (the set-up scripts' warning is false on this build and points at a README heading that is gone; a Pester
  test passes on a keyword): KNOWN, OPEN with the scripts' later slice. The owner's deploy passes none of those
  parameters.
- F5 LOW (a test's "does not contain" became vacuous when the thrown text changed): REPAIR R11.
- F6 LOW (the values test requires the login's name on exactly two fixture lines, so cleaning the fixture fails
  it): REPAIR R12 - at most two, only there.
- F7 LOW (a lone-surrogate escape in the file makes the read throw and the status say "not read yet"): the same
  as the core's F3; REPAIR R3.
- F8 LOW (the status is what was true when the page was drawn; "No secret read has asked the vault yet." is false
  after a read that asked and was cancelled): the sentence becomes "No secret read has finished yet." (with R2);
  that a page left open shows what was true when it was drawn is NOT REPAIRED - it is true of the whole page.
- F9 LOW (README says VaultUrl must be "The same as TokenUrl"): REPAIR R13.
Repairs by the same Opus agent, as an addendum to `brief-plat-e.md`; no further pass (UNREVIEWED).
