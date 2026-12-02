# Hybrid completeness: a change is done on both sides, or the page says which side is missing

Status: Implemented, not deployed (all eight slices merged as of 2026-12-02; the dev checks are the owner's) - slice 1 merged 390da741 2026-11-12 (owner: "fix this", P0), not deployed; slices 2 to 8 approved 2026-11-13 by the owner's ruling "do the correct thing, regardless of time or effort" (`.agents/decisions.md`); slice 2 merged 767d77ef 2026-11-13 (single changes; CSV routing is slice 3), not deployed; slice 3 merged a6256ab8 and reviewed; review repairs for slices 2 and 3 merged bce60b6a and b1582384 (reviewed), a third round ec08796f (reviewed) and its repairs d9b5a43e 2026-11-17 (review in progress); slice 4 merged 0b3d7bc3, its review repairs 7601bd71, a synced room's mail tip through on-premises Exchange f1e971d4 (owner ruling 2026-11-16) and a third repair round bef471c5 2026-11-17 (reviewed), a fourth 8d0d20c7 2026-11-17 and a fifth 40266ab1 2026-12-01 (both reviewed 2026-12-01: nothing above LOW; a small follow-up queued); slice 7 merged 6de95b05 (reviewed; repairs in progress); slice 6 merged 7dd04d11, reviewed, its repairs merged 2026-11-16 (reviewed) and a second repair round 6f3fe979 2026-11-17 (reviewed) and a third 7e524c89 2026-11-17, and the Send As listing withdrawn by the owner and removed bf82300f 2026-12-01 (reviewed: nothing above LOW); slice 5 merged e23c9d06, reviewed, its repairs merged 2026-11-16; slice 8 merged f6a0834b 2026-12-02 (reviewed once before the merge - `.agents/review/hybrid-8-codex-2026-12-02.md`; its repairs verified by gates and guard proofs, not re-reviewed), not deployed. Owner rulings 2026-11-12 are in `.agents/decisions.md` and bind this plan.
Owner: Michael
Last verified against code: `e359aa12` / 2026-11-12
Evidence: `.agents/review/hybrid-gaps-survey.md` (13 gaps, each with file and line; what is proven from code and what
rests on Exchange behaviour is marked there).
Authority: subordinate to `docs/ProjectConstitution.md` and `AGENTS.md`. Standing mandate applies: find and fix
bugs; do not remove or significantly change intended functionality.

## Exec summary

**What is wrong.** When an operator grants Send As on a cloud mailbox, the app writes the right in Exchange Online
only and reports success. In a hybrid environment a sender whose mailbox is on-premises is refused until someone adds
the same right on-premises by hand. That is the reported failure. The survey found the same kind of half-done work in
other places: 1 critical, 2 high, 6 medium, 4 low.

**What this plan does.**

1. Send As (grant and remove, single and CSV) is written on both sides whenever the mailbox has an on-premises
   account, and the app reads the right back on each side. If one side fails, the page, the audit record and the
   mails say the change FAILED and name the side that is missing and the side that was written. A mailbox that exists only in the cloud works as today.
2. The same in the other direction: Send As on an on-premises mailbox is also written in Exchange Online.
3. CSV runs stop failing on on-premises mailboxes with a raw Exchange error: each row goes to the right side, or is
   refused in plain words.
4. Conference Rooms can set the room type on a synced room (today that step always fails with a message saying
   on-premises Exchange is gone).
5. Out of Office says plainly that a mailbox is on-premises, and can set the reply there when the module is given
   an on-premises account.
6. Withdrawn by the owner on 2026-12-01: Migration was to warn, before a move, who holds Send As on the mailbox, on
   the premise that the move does not carry it. The premise is untrue, so the warning is gone and nothing tells an
   admin to grant Send As again after a move.
7. Emergency Disable says that a synced account stays enabled in the cloud until the next sync, and signs the
   person out a second time once the cloud shows the account disabled.
8. Small items: the auto-mapping box on an on-premises grant, a migration batch that was created but not started,
   a line on pages that write on-premises only saying the cloud follows at the next sync, and the Delegation Report
   showing (or saying it does not show) the on-premises Send As entries.

**What you get.** No more Send As tickets coming back, and no page that says "done" when one side is missing.

**What it costs.** Eight slices, the first one (Send As on a cloud mailbox) alone fixes the reported failure and can
go to dev by itself. It goes ahead of the remaining shared-pieces work. Three steps depend on how Exchange itself
behaves and cannot be proven by tests here; each needs a short check on dev before it reaches prod (listed in
section 8).

**Biggest risk.** The app starts writing on-premises permissions for operators who today may only write in the
cloud. That is the first decision below.

**Decisions I need from you** (my recommendation first in each):

1. *Who may trigger the on-premises half of a Send As on a cloud mailbox?* Recommended: any operator who may already
   grant Send As on that mailbox - it is the same grant, finished. The power-user gate stays for mailboxes that live
   on-premises. Alternative: only power users; ordinary operators are refused for synced mailboxes and told to
   escalate.
2. *On-premises Exchange is staying.* Two earlier records say it is being decommissioned and that its code paths are
   not to be repaired. Your order today ("we are in a hybrid environment, so anything done needs to work in that
   environment") replaces them; I will record it as a decision that supersedes both.
3. *Out of Office on an on-premises mailbox.* Recommended: add the on-premises write (needs an on-premises account in
   the vault for that module; until one is set the page refuses plainly). Alternative: plain refusal only.

**Approving this authorises:** the eight slices in section 7, in order, each on its own branch with the usual gates,
merged to master, not pushed, not deployed; the decision record in item 2; and decisions 1 and 3 as recommended
unless you say otherwise.

## 1. Goal

Every write the app makes in a hybrid environment is complete on both sides or is reported as failed, naming
the side that is missing. Whether a mailbox or account has an on-premises half is discovered per object at run time
from what Exchange and the directory report, never configured or assumed (Architectural Invariant 7). A cloud-only
object keeps working with no on-premises server configured.

## 2. Non-goals

- No Send on Behalf feature (the app has none).
- No re-grant of Send As after a migration. Slice 6's Send As warning was withdrawn by the owner on 2026-12-01: its
  premise, that a move does not carry Send As, is untrue.
- No repair of permissions granted before this change; the Delegation Report change (slice 8) lets an operator find them.
- No change to the three protected-principal exemptions or to credential isolation: each module uses its own secret.
- No change to modules the survey found single-sided by nature.

## 3. Acceptance criteria

- A1. Send As grant on a synced cloud mailbox runs the Exchange Online write and an on-premises write bound to the
  account's AD object GUID; result is Success only when both sides are confirmed by a read-back.
- A2. Either side failing, unconfirmed, or not attempted (no on-premises secret or server set) makes that right a FAILURE (owner: a Send As missing its on-premises half is a failed operation):
  page text, audit rows (one per side) and admin mail name the side. The grantee and owner mails are sent for a right
  that is complete; and, when only the Exchange Online half is confirmed, they are mailed that it works from cloud
  mailboxes and is not yet complete for on-premises senders, and the admins get a separate follow-up mail (owner
  ruling 2026-11-12).
- A3. Revoke mirrors A1 and A2; "was not there" on a side is unchanged, not failed.
- A4. A cloud-only mailbox (not synced) behaves exactly as today and opens no on-premises session.
- A5. If the synced state cannot be read, the write is refused before anything is written.
- A6. The authorisation re-check and the protected-principal check run before each side is written, bound to the
  validated object; no write falls back to the typed string.
- A7. CSV rows follow the same rules as single changes, per row.
- A8. Each later slice: its gap in the survey no longer reproduces, proven by an executed test with fakes.
- A9. In-app help and README are rewritten in the same slice, within the length limits.

## 4. Failure behaviour

- On-premises session cannot be opened, secret unset, server unset: the cloud half stands, that right is Failed, message
  "Granted in Exchange Online. The on-premises half was not written: <reason>."; audit row for the on-premises side
  with result Failed and `mutationAttempted=false` where nothing was sent.
- Cloud half fails: the on-premises half is not attempted; result Failed as today.
- Read-back does not show the right: that side is "unconfirmed", that right is Failed.
- No side effect (mail to the grantee, success banner) is reachable on a failure path (Known Failure Class 1); loops
  aggregate per row and per side (Class 2); an unreadable authorisation, protection or sync state refuses (Class 3).

## 5. Rollback and blast radius

Each slice is one merge; reverting the merge restores the previous behaviour. Slice 1 touches Mailbox Permissions
only. No schema change. The on-premises write adds or removes one Send As entry on one AD object per call; a wrong
entry is removed with the module's own revoke.

## 6. Design sketch

- `ValidatedMailbox` carries the synced flag the resolver already reads (`ExistsOnPrem`), beside
  `DirectoryObjectGuid`.
- Mailbox Permissions gains an on-premises Send As step for a remote mailbox: one pipeline, bound by AD object
  GUID (the existing `Get-Mailbox | Add-ADPermission` line does not find a remote mailbox). It reuses the module's
  own on-premises secret, `OpenOnPremRunspace`/`ConnectOnPrem` and the two-at-a-time throttle.
- Each side is its own outcome; a Send As counts as applied only when both sides are confirmed. "Partial" keeps its existing meaning only: one right (say Full Access) applied and another (Send As) failed.
- Read-back: `Get-RecipientPermission` in Exchange Online; the Send As entries of the AD object on-premises.
- Reverse direction (slice 2): `Add-/Remove-RecipientPermission` in Exchange Online against the validated GUID,
  without the `Get-Mailbox` bind a mail user fails.
- Nothing here is added to another module by copy: if slice 6 or 8 needs the on-premises Send As read, it calls the
  same piece (shared-pieces rule, decision 2026-11-10).

## 7. Slices, in order

| # | Slice | Survey gaps | Module version |
|---|---|---|---|
| 1 | Send As grant and revoke on a synced cloud mailbox: both sides, read-back, failed unless both sides are confirmed, audit per side, CSV included, help and README | 1, 2, 5 (cloud path) | Mailbox Permissions minor |
| 2 | Send As on an on-premises mailbox also written in Exchange Online; read-back; auto-mapping passed through or hidden | 3, 5 (on-prem path), 10 | Mailbox Permissions patch |
| 3 | CSV rows by location, Mailbox and Calendar Permissions | 4 | both, patch |
| 4 | Conference Rooms: room type on a synced room written on-premises; the "decommissioned" text removed | 6 | Conference Rooms minor |
| 5 | Out of Office: location read; plain refusal or on-premises write per decision 3 | 7 | Out of Office minor |
| 6 | Migration: batch created but not started reported as partial (the Send As warning at eligibility was withdrawn by the owner on 2026-12-01: its premise is untrue) | 8, 11 | Migration patch |
| 7 | Emergency Disable: lag stated; second sign-out when the cloud shows the account disabled, or recorded as owed | 9 | Emergency Disable patch |
| 8 | Sync-delay line on the four on-premises-only writers; Delegation Report on-premises Send As read or a plain note | 12, 13 | each, patch |

Base app version bumps once per slice that changes shared code. One implementation agent at a time; each slice
starts with reading the code it changes, not this plan's line numbers.

## 8. Test plan and what tests cannot prove

Executed tests with fakes for every acceptance criterion; each new test proven to bite by reverting the fix. No test
or guard proof may open a real session, directory, vault or mail.

Dev checks only the owner can run, before the slice reaches prod:

- Slice 1: grant Send As on a synced cloud mailbox to an on-premises user; confirm the on-premises entry exists and
  the send works; revoke and confirm both sides are clean. Confirms the AD object GUID binding works on the
  restricted on-premises endpoint.
- Slice 2: Exchange Online accepts `Add-RecipientPermission` for the mail user that stands for an on-premises mailbox.
- Slice 4: the room type attribute written on-premises reaches the cloud mailbox after a sync.

## 9. Traceability

Filled when the work ends.

## 10. Review log

- 2026-11-12: drafted from the survey. Not reviewed.
