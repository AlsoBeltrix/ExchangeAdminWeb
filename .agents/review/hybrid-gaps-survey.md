# Hybrid gaps survey - ExchangeAdminWeb

Read-only survey, 2026-11-12, of `D:\source\ExchangeAdminWeb` at master `e359aa12`. Nothing was built, run or
connected to. Every `file:line` below was read in this session. "Proven from code" means the code does or does not
make the call; "Exchange behaviour" means the consequence depends on how Exchange or directory sync behaves and is
not proven by this repo.

The line numbers handed over were checked and are correct: `Services/MailboxPermissionService.cs:106-111` (cloud
Send As), `:577` (on-prem Send As), `Components/Pages/MailboxPermissions.razor:493` (the branch),
`Services/ExchangeServiceBase.cs:912-927` (the location read).

## Summary

| # | Module | Operation | Gap | Severity | Confidence |
|---|---|---|---|---|---|
| 1 | Mailbox Permissions | Grant Send As, cloud mailbox (single and CSV) | Written in Exchange Online only; on-prem never touched; reported Success | Critical | Code: proven. Need for the on-prem half: Exchange behaviour, confirmed by the owner in production |
| 2 | Mailbox Permissions | Revoke Send As, cloud mailbox (single and CSV) | Removed in Exchange Online only; an on-prem Send As entry stays; reported Success | High | Code: proven. Consequence: Exchange behaviour |
| 3 | Mailbox Permissions | Grant/revoke Send As, on-prem mailbox | Written on-prem only; nothing written in Exchange Online for a cloud sender | High | Code: proven. Need for the cloud half: Exchange behaviour |
| 4 | Mailbox Permissions, Calendar Permissions | CSV runs | The CSV loop only ever calls the Exchange Online write; an on-prem mailbox row fails, and CSV has no on-prem branch or on-prem authorisation | Medium | Proven |
| 5 | Mailbox Permissions | Every grant and revoke | Success means "the cmdlet did not throw"; nothing reads the right back on either side | Medium | Proven |
| 6 | Conference Rooms | Set room type on a directory-synced room | CustomAttribute9 and MailTip are refused in the cloud and the on-prem write is a stub that always fails with "on-prem Exchange is decommissioned" | Medium | Stub: proven. Cloud refusal: Exchange behaviour (the code's own comments record it) |
| 7 | Out of Office | Set auto-reply for an on-prem mailbox | Exchange Online only; no location check, no on-prem path; fails with Exchange's raw error | Medium | Code: proven. Failure text: Exchange behaviour |
| 8 | Exchange Migration | Move a mailbox either way | Send As does not travel with the mailbox; the module neither re-creates it nor warns | Medium | Absence of any such step: proven. That Send As is lost: Exchange behaviour |
| 9 | Emergency Disable | Disable a synced user | Entra disable is skipped (correctly) and the run is Success while the Entra account stays enabled until the next sync; sessions are revoked before the cloud side has caught up | Medium | Code: proven. Size of the window: depends on sync and sign-in method |
| 10 | Mailbox Permissions | Grant Full Access, on-prem mailbox | The AutoMapping choice is ignored on the on-prem path | Low | Proven |
| 11 | Exchange Migration | Create batch with auto-start / auto-complete | Batch is created, a later step throws, result is a flat failure though the batch exists | Low | Likely (I did not read `RunAsync`'s body) |
| 12 | AD Group Management, Self-Service Groups, AD Attribute Editor, Licensing Updates | Any write | The on-prem write is real, but the page says done with no word that the cloud side follows at the next sync | Low | Proven (only Comms-10k says it) |
| 13 | Delegation Report | Read | Reads Exchange Online only, so it cannot show or confirm the on-prem half of a Send As | Low | Proven |

Counts: Critical 1, High 2, Medium 6, Low 4.

---

## Mailbox Permissions, fully traced

The module handles two rights only: Full Access and Send As. There is no Send on Behalf write anywhere in the app
(the only mention is a read in `Services/RecipientLookupService.cs:125`). There is no read-back of a permission in
this module: `Get-MailboxPermission` / `Get-RecipientPermission` appear only in
`Services/DelegationReportService.cs:21,38`, and `Get-ADPermission` appears nowhere.

### How the side is chosen

1. The target is validated first: `Validator.ValidateTargetMailboxAsync` (`MailboxPermissions.razor:414`). It asks
   Exchange Online (`Get-Recipient`, `Services/ExchangeIdentityResolver.cs:35`) and returns a `ValidatedMailbox`
   carrying Exchange's mailbox GUID and, when the recipient is directory-synced and the check bound one, the AD
   objectGUID of the account (`Services/ValidatedMailbox.cs:36-45`). The resolver already reads `IsDirSynced` and
   exposes it as `ExistsOnPrem` (`ExchangeIdentityResolver.cs:103-113`). A target with no mailbox GUID is refused
   (`Services/PermissionValidator.cs:581-588`).
2. `GetMailboxLocationAsync(validation.Mailbox)` (`MailboxPermissions.razor:479`) asks Exchange Online
   `Get-Mailbox -Identity <guid>` (`ExchangeServiceBase.cs:960-963`) and returns "Cloud" at once if it answers
   (`:924-925`). On-prem is asked only when Exchange Online has no mailbox: on-prem `Get-Mailbox` gives "OnPrem"
   (`:999-1000`), on-prem `Get-RemoteMailbox` gives "Cloud" (`:1003-1004`).
3. `if (location == "OnPrem")` (`MailboxPermissions.razor:493`): the operator must hold `MailboxPermissionsOnPrem`
   or is told to escalate (`:495-499`); otherwise a confirm prompt, then `ExecuteOnPrem` (`:751`). Anything else
   goes straight to the cloud write (`:512-514`).

So for a cloud mailbox, on-prem Exchange is never asked anything and no on-prem credential is fetched.

### What runs, per right and location

| Path | Full Access | Send As |
|---|---|---|
| Cloud mailbox, grant (`MailboxPermissionService.cs:47`) | `Add-MailboxPermission -Identity <guid> -User <typed> -AccessRights FullAccess -AutoMapping <bool>` in Exchange Online (`:92-98`) | `Add-RecipientPermission -Identity <guid> -Trustee <typed> -AccessRights SendAs` in Exchange Online (`:106-111`). Nothing on-prem |
| Cloud mailbox, revoke (`:122`) | `Remove-MailboxPermission` in Exchange Online (`:155-160`) | `Remove-RecipientPermission` in Exchange Online (`:168-173`). Nothing on-prem |
| On-prem mailbox, grant (`:531`) | `Add-MailboxPermission -Identity $Identity -User $User -AccessRights FullAccess` in the on-prem session (`:564`). No `-AutoMapping` | `Get-Mailbox -Identity $Identity` piped to `Add-ADPermission -User $Trustee -ExtendedRights 'Send As'` in the on-prem session (`:577`). Nothing in Exchange Online |
| On-prem mailbox, revoke (`:602`) | `Remove-MailboxPermission` on-prem (`:633`) | `Get-Mailbox` piped to `Remove-ADPermission ... 'Send As'` on-prem (`:646`). Nothing in Exchange Online |
| CSV, grant or revoke (`:252`) | Always the cloud methods (`:413-415`), whatever the mailbox | Same |

Before the cloud writes, `BindValidatedMailbox` re-reads the mailbox by GUID in Exchange Online and
`ValidateRecipient` runs `Get-Recipient` on the grantee in Exchange Online (`MailboxPermissionService.cs:68-69`,
`ExchangeServiceBase.cs:638-680`). The on-prem methods do neither: the grantee string goes straight to the on-prem
cmdlet.

### What "Success" rests on

Each right is one cmdlet inside `TryRight` / `TryRightOnPrem` (`MailboxPermissionService.cs:201-244`): no throw is
`RightOutcome.Ok`. `MailboxPermissionOutcome.ForGrant` returns Success when every attempted right did not throw
(`Services/MailboxPermissionOutcome.cs:63-103`); a mix is "Partial", Success false (`:71-82`). The only extra
signal is Exchange's "nothing changed" warning, read on the cloud path only (`MailboxPermissionService.cs:205-207`).
Nothing reads the permission back.

### What the record and the mail say

- Single cloud change: one audit row, action `AddSendAs` / `AddFullAccess+SendAs` etc., result = `opResult.Success`
  (`MailboxPermissions.razor:526-533`); an admin mail with the same action and result (`:535-538`); then a mail to
  the grantee and one to the mailbox owner for the applied rights (`:545-564`), subjects "Mailbox Access Granted"
  and "Access to Your Mailbox Has Been Granted" (`Services/EmailService.cs:265`, `:331-333`). The banner is
  "<user> has been granted <rights> rights to <mailbox>" plus an Outlook-on-the-web link
  (`MailboxPermissionOutcome.cs:96-103`). None of it says which side was written.
- Single on-prem change: one audit row per right, action `OnPrem_AddSendAs` etc.
  (`MailboxPermissions.razor:842-850`), admin mail `OnPrem_...` (`:856-859`), the same two person mails
  (`:866-884`), banner "... (on-premises)." (`MailboxPermissionOutcome.cs:94`).
- CSV: one audit row per row, `BulkAdd_<rights>` (`MailboxPermissionService.cs:417-426`), one summary row and one
  admin mail (`MailboxPermissions.razor:709-725`), and one digest mail per person after the loop
  (`MailboxPermissionService.cs:432`, `:472`).

### What the fix can reuse

- The on-prem credential: the module has its own on-prem Exchange secret, `DelineaSecretId`, marked
  `Required: false` (`Modules/ModuleCatalog.cs:218`), fetched by `GetModuleCredentialsAsync`
  (`ExchangeServiceBase.cs:742-751`, used at `MailboxPermissionService.cs:541`). The service is constructed with
  the module id and `OnPremExchange:ServerUri` (`MailboxPermissionService.cs:29-30`).
- The on-prem session: `OpenOnPremRunspace` and `ConnectOnPrem` (`ExchangeServiceBase.cs:187`, `:692-734`),
  throttled to two at a time (`_onPremThrottle`, `:19`). Nothing on the cloud path opens one today; the plumbing in
  `AddMailboxPermissionsOnPremAsync` (`MailboxPermissionService.cs:545-598`) can be lifted as it is.
- Whether an on-prem half exists at all, discovered at runtime: `ExistsOnPrem` (Exchange Online's `IsDirSynced`) on
  the resolved recipient, and `ValidatedMailbox.DirectoryObjectGuid` (the AD account found by its on-prem SID).
  Today `ValidatedMailbox` does not carry the synced flag itself, only the AD GUID when one was bound.
- Object identity on-prem. The existing Send As line pipes on-prem `Get-Mailbox` into `Add-ADPermission` (`:577`).
  On-prem, a cloud mailbox is a remote mailbox (a mail-enabled user), and on-prem `Get-Mailbox` does not return
  remote mailboxes, so that line as written will not find it (Exchange behaviour). On-prem `Add-MailboxPermission`
  has nothing to act on for a remote mailbox either, and is not needed: Full Access lives in the mailbox. What
  would work: `Get-RemoteMailbox` or `Get-User` piped to `Add-ADPermission`, or `Add-ADPermission -Identity <DN>`.
  The repo already assumes `Get-RemoteMailbox -Identity <mailbox guid>` resolves (`ExchangeServiceBase.cs:1003`),
  but that holds only when the remote mailbox carries the cloud mailbox's GUID on-prem, which is not guaranteed for
  a mailbox created in the cloud (Exchange behaviour); the AD objectGUID in `DirectoryObjectGuid` is the safer
  handle. One pipeline per call is required: the on-prem endpoint runs in restricted language mode
  (`MailboxPermissionService.cs:519-521`, `README.md:169`).

---

## The gaps

### 1. Send As granted on a cloud mailbox exists in Exchange Online only (Critical)

- What the user sees: the page, the audit row and three mails say granted; a sender on the on-prem side is refused
  until someone adds the right on-prem by hand. This is the owner's production case.
- Evidence: `Services/MailboxPermissionService.cs:106-111` `Add-RecipientPermission ... AccessRights SendAs` is the
  only Send As call on this path; `Components/Pages/MailboxPermissions.razor:512-514` reaches it for every location
  other than "OnPrem"; `Services/ExchangeServiceBase.cs:924-925` returns "Cloud" without asking on-prem. The CSV
  path is the same call (`MailboxPermissionService.cs:413-414`).
- Confidence: proven from code that nothing is written on-prem. That directory sync does not carry Send As and the
  on-prem entry is needed: Exchange behaviour, confirmed by the owner's incident.
- Smallest correct fix: when the validated mailbox is directory-synced, also add the Send As entry on-prem on the
  mailbox's AD account (by its AD objectGUID, not through `Get-Mailbox`), as a second right-outcome so a miss on
  either side is "Partial", never Success. A cloud-only mailbox has no on-prem half and stays as it is.

### 2. Send As revoked on a cloud mailbox is removed in Exchange Online only (High)

- What the user sees: "removed", mails sent, but an on-prem Send As entry (hand-added today, app-added after the
  fix to gap 1) stays, so an on-prem sender can still send as the mailbox. A revoke that leaves access behind.
- Evidence: `Services/MailboxPermissionService.cs:168-173` `Remove-RecipientPermission` only; CSV at `:415`.
- Confidence: proven from code; that the on-prem entry still lets an on-prem sender through is Exchange behaviour.
- Smallest correct fix: mirror gap 1 on revoke, and treat "was not there" on one side as unchanged rather than
  failed, so a mailbox fixed by hand can be cleaned up.

### 3. Send As on an on-prem mailbox is written on-prem only (High)

- What the user sees: "granted (on-premises)"; a grantee whose mailbox is in the cloud cannot send as the on-prem
  mailbox until the right is also added in Exchange Online on the mail user that stands for that mailbox.
- Evidence: `Services/MailboxPermissionService.cs:577` (grant) and `:646` (revoke) are the only Send As calls in the
  on-prem methods; neither method touches the Exchange Online pool. `MailboxPermissions.razor:833-835` calls only them.
- Confidence: proven from code that Exchange Online is not written. That the cloud needs `Add-RecipientPermission`
  on the mail-user object, and that Exchange Online accepts it for a mail user: Exchange behaviour, not proven here.
- Smallest correct fix: after the on-prem Send As, run `Add-RecipientPermission` / `Remove-RecipientPermission` in
  Exchange Online against the same validated GUID, as its own outcome. The existing cloud methods cannot be reused
  unchanged: `BindValidatedMailbox` insists on `Get-Mailbox` (`ExchangeServiceBase.cs:651-653`), which a mail user
  fails.

### 4. CSV runs never take the on-prem path (Medium)

- What the user sees: a CSV row naming an on-prem mailbox fails with Exchange Online's own "not found" text from the
  bind, with no hint that the mailbox is on-prem or that a power user could do it one at a time. Cloud rows carry
  gaps 1 and 2.
- Evidence: `Services/MailboxPermissionService.cs:413-415` and `Services/CalendarPermissionService.cs:443-444` call
  only the cloud methods; neither loop asks the location or checks the on-prem permission.
- Confidence: proven (the failing text itself is Exchange's).
- Smallest correct fix: have the CSV loop ask the location per row and either take the on-prem method when the
  operator holds the on-prem permission, or refuse the row in plain words.

### 5. No read-back; Success is "no error" (Medium)

- What the user sees: nothing today, but this is why gap 1 could say Success, and it means the fix cannot prove both
  halves landed unless it adds reads.
- Evidence: `Services/MailboxPermissionService.cs:201-209` and `:228-244`;
  `Services/MailboxPermissionOutcome.cs:63-103`. Contrast AD Group Management, which decides success only from a
  read-back (`Services/GroupManagementService.cs:752-768`).
- Confidence: proven.
- Smallest correct fix: after the writes, read each side once (`Get-RecipientPermission` in the cloud, the AD
  object's Send As entries on-prem) and report a side that does not show the right as unconfirmed.

### 6. Conference Rooms: room type on a synced room can never finish (Medium)

- What the user sees: every "set room type" on a room whose account is synced from on-prem ends "Partially
  configured ... step(s) failed: Set-RemoteMailbox", with the text "on-prem Exchange is decommissioned ... Migrate
  the room mailbox to Exchange Online" - false in a hybrid environment and wrong advice for a mailbox already in
  the cloud. It is reported as partial, not as success, so it is honest but permanently half-done.
- Evidence: `Services/ConferenceRoomService.cs:1247-1267` (cloud `Set-Mailbox -CustomAttribute9 ... -MailTip`,
  best-effort, classified as on-prem mastered); `:1322` calls `SetRemoteMailboxAsync`; `:1709-1720` that method
  writes nothing and returns a failed step when the cloud write was refused; the comment at `:1702-1708` gives the
  2026-06-12 decommission decision as the reason.
- Confidence: the stub is proven. That Exchange Online refuses these two attributes on a synced mailbox is Exchange
  behaviour, recorded in the code's own comments (`:1240-1245`, `:284-293`).
- Smallest correct fix: write the attribute on-prem for a synced room. The module already holds an AD credential
  and writes City/State/Country with `Set-ADUser` on the bound AD object (`:2004`); the custom attribute can go the
  same way, or through `Set-RemoteMailbox` with a new on-prem Exchange secret. This reverses a recorded decision,
  so it needs the owner's ruling (see constraints).

### 7. Out of Office has no on-prem path (Medium)

- What the user sees: setting an auto-reply for an on-prem mailbox fails with Exchange Online's own error; the page
  never says "this mailbox is on-premises".
- Evidence: `Services/OutOfOfficeService.cs:105-108` `Set-MailboxAutoReplyConfiguration -Identity <guid>` through
  the Exchange Online pool only; the service is built without module credentials (`:9`); a search of
  `Components/Pages/OutOfOffice.razor` for `GetMailboxLocation` or `OnPrem` finds nothing.
- Confidence: proven that only Exchange Online is asked; the wording of the failure is Exchange's.
- Smallest correct fix: ask the location before the write and either refuse plainly for an on-prem mailbox or add
  an on-prem method on the Mailbox/Calendar pattern (which needs an on-prem secret and permission for this module).

### 8. Migration does not carry or flag Send As (Medium)

- What the user sees: after a move in either direction, people who could send as the mailbox may no longer be able
  to, and nothing in the module said so.
- Evidence: a search of `Services/MigrationService.cs` for `sendas`, `send as`, `delegate`, `Get-ADPermission` and
  `FullAccess` finds nothing; batch creation is `New-MigrationBatch` only (`:876-893`).
- Confidence: the absence is proven. That Send As is not moved with the mailbox: Exchange behaviour.
- Smallest correct fix: at eligibility, read the mailbox's Send As entries on the source side and show them as a
  warning; re-granting automatically after completion is a larger piece that can reuse gap 1's two-sided write.

### 9. Emergency Disable: the cloud side lags and the run still says Success (Medium)

- What the user sees: Success, with the Entra step marked SKIPPED and the reason given. The Entra account stays
  enabled until the next sync, and sessions are revoked once (`:386`), before the cloud has the disabled state or
  the new password, so a sign-in in that window can succeed.
- Evidence: `Services/EmergencyDisableService.cs:393-397` (skip for synced users, with the explanation),
  `:417-419` (`IsOverallSuccess` accepts SKIPPED), `:386` (the single revoke).
- Confidence: code proven. How long the window is depends on the sync cycle and on whether sign-in is by password
  hash sync, pass-through or federation - not knowable from the repo.
- Smallest correct fix: state the lag in the result headline and the security mail for a synced user, and either
  revoke sessions a second time once Entra reports the account disabled or record that follow-up as owed.

### 10. AutoMapping ignored on-prem (Low)

- Evidence: the on-prem grant takes no `autoMapping` argument (`MailboxPermissionService.cs:531`) and sends
  `Add-MailboxPermission` without it (`:564`); the page passes none (`MailboxPermissions.razor:834`).
- Confidence: proven. Fix: pass the choice through, or hide the box for an on-prem target.

### 11. Migration batch created, later step fails, flat failure (Low)

- Evidence: `Services/MigrationService.cs:876-919`: `New-MigrationBatch`, then `Start-MigrationBatch`, then
  `Set-MigrationBatch -CompleteAfter`, all inside one `RunAsync`; the comment at `:866-867` accepts a failure there.
- Confidence: likely - I did not read `RunAsync`'s body to confirm what it reports when the second command throws.
- Fix: report "batch created, not started" as a partial result naming the batch.

### 12. On-prem-only writers that say done without mentioning the sync (Low)

- AD Group Management: `Set-ADGroup -Add/-Remove` with read-back, message "... (on-premises)."
  (`Services/GroupManagementService.cs:739-768`). Self-Service Groups: `Set-ADGroup`
  (`Services/SelfServiceGroups/SelfServiceGroupService.cs:607-615`). AD Attribute Editor: one `Set-ADUser`
  (`Services/ADAttributeEditorService.cs:1462-1468`). Licensing Updates: `Set-ADUser -Replace`, success on no error,
  no read-back (`Services/LicensingUpdatesService.cs:383-401`).
- Only Comms-10k tells the operator the cloud count follows at the next sync (`Components/Pages/Comms10k.razor:286`);
  a search of Components, Services and Modules for sync wording finds no other page saying it.
- Confidence: proven. Fix: one short line in each result or page note (the help-length rule applies).
- Side note, not a gap by itself: the AD Attribute Editor's hard denylist (`ADAttributeEditorService.cs:135-144`)
  does not include mail attributes, so an admin could allowlist `proxyAddresses` or `targetAddress` and write them
  around Exchange. Whether any are allowlisted is runtime configuration I did not read.

### 13. Delegation Report is cloud-only (Low)

- Evidence: `Services/DelegationReportService.cs:21-38` reads `Get-MailboxPermission` and `Get-RecipientPermission`
  in Exchange Online only.
- Why it matters here: it is the app's only view of who holds Send As, and it cannot show the on-prem half, so it
  cannot confirm gap 1's fix or find mailboxes that were fixed by hand.
- Fix: add the on-prem Send As read for a synced mailbox (needs an on-prem credential for that module), or say on
  the page that on-prem entries are not shown.

---

## Rulings that constrain a fix

- Credential isolation: "Module credentials are per-module. Do not borrow another module's secret."
  (`docs/ProjectConstitution.md:50`) and "AD/on-prem modules use per-module AD or on-prem Exchange secrets. Use
  `DelineaSecretId` for those credentials." (`:52`). Mailbox Permissions already has its own on-prem Exchange secret
  (`Modules/ModuleCatalog.cs:218`, `Required: false`), so gaps 1 to 3 need no new secret - but an unset secret or an
  unset `OnPremExchange:ServerUri` must then give a partial or failed result, not a silent skip. Out of Office,
  Delegation Report and Conference Rooms have no on-prem Exchange secret today.
- The on-prem write is a separately permissioned action: "Regular users see an escalation message ..." and "Power
  users (members of the `MailboxPermissionsOnPrem` or `CalendarPermissionsOnPrem` section-access groups) are
  prompted with a confirmation dialog and can proceed." (`README.md:165-166`); "On-prem sections ... are always
  fail-closed" (`README.md:1202`). A fix that writes on-prem for a cloud mailbox on behalf of an ordinary operator
  crosses that gate. This needs an owner decision: either the on-prem half of a cloud-mailbox Send As belongs to the
  ordinary permission, or ordinary operators are refused plainly for synced mailboxes.
- Authorisation and protection before every write: "Every mutating operation must re-check authorization
  immediately before the write." (`docs/ProjectConstitution.md:28`); "No module may perform a mutating operation
  whose target is a protected principal ... The guard binds to the target of the write" (`:86`);
  "Protected-principal checks must fail closed" (`:90`). The second-side write must be bound to the same validated
  object: "A write never falls back to the typed string." (`Services/ValidatedMailbox.cs:19`).
- Audit: "Every successful or failed user-facing mutation must write an audit event."
  (`docs/ProjectConstitution.md:69`). The on-prem path already writes one row per right
  (`MailboxPermissions.razor:842-850`); a two-sided Send As should record each side.
- Environment neutrality: `.agents/decisions.md:1794` "No ADI-specific assumption anywhere, including in reasoning";
  the operative text is repo-guidance Architectural Invariant 7. So "we are hybrid" cannot be a setting or an
  assumption: decide per mailbox from what Exchange and the directory report (`IsDirSynced`, a bound AD object),
  fail closed when that cannot be read, and keep a cloud-only mailbox working with no on-prem server configured.
- On-prem Exchange was recorded as going away: "on-prem Exchange is being decommissioned this year and all
  conference rooms are cloud mailboxes, so the dead ConferenceRooms on-prem credential path is retired, not
  repaired" and the non-goal "No repair or extension of on-prem Exchange code paths"
  (`docs/history/ProdReadiness-Plan.md:28-30`, `:38-40`; that plan's status is Implemented, so it is history); and
  `.agents/decisions.md:3071` "on-prem Exchange is slated for decommission (next year)", inside the active
  2026-06-18 entry that makes room lists cloud-only. The owner's order today contradicts that premise, and gap 6
  reverses it outright. Record a new decision before building on-prem Exchange paths back.
- The standing mandate: "the mandate was FIND AND FIX BUGS ... DO NOT REMOVE OR SIGNIFICANTLY CHANGE ANY INTENDED
  FUNCTIONALITY" (`.agents/decisions.md:340-341`).
- Partial results are a recorded rule for multi-step writes: "Partial Room Finder applies are reported and audited
  as partial, not as plain failures" (`.agents/decisions.md:3074`), and repo-guidance Known Failure Classes 1 and 2.
- Help: a change to what a page does changes its in-app help and README in the same slice, within the
  three-sentence / 350-character limit (repo-guidance Known Failure Class 5; `.agents/decisions.md:103`, `:286`).
  `README.md:8-11` and `:160-170` describe today's one-sided behaviour and will need rewriting.
- `docs/AdminModuleSpec.md` says nothing on hybrid or remote mailboxes; it only names the on-prem permission shape
  (`:88`, `:129`) and the shared helpers `ThrottledAsync` and `ConnectOnPrem` (`:274-276`).
- On-prem session mechanics: one command per call (`README.md:169`; `MailboxPermissionService.cs:519-521`); two
  concurrent on-prem operations (`ExchangeServiceBase.cs:19`).

---

## Modules checked, no hybrid gap found

- Exchange Online (config): settings for the connection; no directory or mailbox write.
- Calendar Permissions, single change: calendar rights live in the mailbox itself, so one side is the whole job;
  cloud by `Set-/Add-MailboxFolderPermission` (`CalendarPermissionService.cs:82,106`), on-prem by the same cmdlets
  in the on-prem session (`:630-632`), chosen by the same location read (`CalendarPermissions.razor:446-460`). Its
  CSV path is in gap 4.
- Blocked Senders: `Remove-BlockedSenderAddress` (`BlockedSenderService.cs:105`), an Exchange Online-only concept.
- M365 Group Management: Graph, and its search is limited to Microsoft 365 groups
  (`M365GroupManagementService.cs:47`), which are cloud objects.
- Comms-10k: on-prem AD `Set-ADGroup` (`Comms10kService.cs:576,596`), and the page states the sync delay.
- Conference Rooms, Room Finder apply: already hybrid-aware - synced attributes go on-prem by `Set-ADUser`
  (`ConferenceRoomService.cs:2004`), a synced room list takes the member on-prem (`:2357`), a cloud list in the
  cloud (`:934`), both proven before the first write (`:663-693`), partial reported when a later step fails
  (`:803`, `:831`), and the sync delay is in the message (`:843`). Room type is gap 6.
- Cloud Password Reset: refuses a synced account in plain words (`CloudPasswordResetService.cs:400-405`) and
  refuses when the sync state is unreadable (`:407-415`).
- MFA Reset: Graph authentication methods (`MfaResetService.cs:86`), cloud by nature.
- Account Lockout Remediation: reads lockout events and logs off sessions on domain machines; on-prem by nature.
- Named Locations, Risky Users, Intune Devices, Defender for Endpoint Devices: Graph / Defender, cloud by nature.
- DHCP Authorization: `Add-/Remove-DhcpServerInDC` (`DhcpAuthorizationService.cs:106,171`), AD by nature.
- Message Analysis, Recipient Lookup, True Last Logon, BitLocker Recovery, Service Health, and Delegation Report
  apart from gap 13: reads only.
- Admin Settings, Event Log, Bulk Jobs: the app's own store.

## Not determined, and why

- Whether Exchange Online accepts `Add-RecipientPermission` for a mail user, whether on-prem `Get-RemoteMailbox`
  resolves a cloud mailbox by the GUID this app carries, and whether Full Access granted across premises works
  without a second write: all Exchange behaviour; no remoting session was opened, by instruction.
- `RunAsync`'s exact result when a later command in one call throws (gap 11): its body was not read.
- The bodies of the Calendar on-prem methods beyond their cmdlet lines, the Self-Service Groups and M365 Groups
  write paths beyond their cmdlets, and the Intune / Defender action code: surveyed by outline, not line by line.
- Which attributes the AD Attribute Editor allowlist holds, and which attribute Licensing Updates writes: runtime
  configuration, not in the repo.
- Whether any module's on-prem Exchange secret or `OnPremExchange:ServerUri` is set in this deployment: runtime
  configuration.
- Location detection for a mailbox in mid-move was reasoned, not tested: Exchange Online would not yet hold a
  mailbox, so the read falls to on-prem and answers "OnPrem" (`ExchangeServiceBase.cs:999-1000`).
