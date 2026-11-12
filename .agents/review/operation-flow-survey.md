# Operation flow: what each write handler does today, step by step

Surveyed at master 6776c55d (2026-11-12) for plan `docs/SharedPiecesAndSlop-Plan.md` rows 4.1 and 4.2 (the first two
modules). Nothing here picks an order or a shape; it lists what runs today. Line numbers are at 6776c55d.

Pages surveyed: Out of Office and Blocked Senders (the two modules row 4.2 moves first), and three comparison pages
read only to see whether one runner shape would fit later modules: MFA Reset (a Graph module), AD Attribute Editor (an
Active Directory module) and Mailbox Permissions.

**Result of the survey: Out of Office and Blocked Senders do not run their steps in the same order, and they do not
audit and mail on the same paths. One runner with one fixed order cannot keep both modules' audit rows, mails and
trace as they are. The differences are in section 3; the runner was not written.**

Terms used in the tables. "Implicit trace operation": `AuditService.WriteAuditEvent` opens an operation of its own
(`operation.start`, one `AuditWritten` step, `operation.complete`) whenever no operation scope is current, so a page
that opens no scope still leaves one three-record trace per audit row. "Progress" is the page's `IActivityProgress`
activity (the status bar), which is not the operation trace.

## 1. Out of Office - `OutOfOffice.razor`, `SetOof` (lines 379-611)

The only write handler on the page. `CheckStatus` is a read (one `LogLookupAction` row, `CheckOutOfOffice`).

| # | Step | What runs today |
|---|---|---|
| 0 | Page authorization | `[Authorize(Policy = "OutOfOffice")]` and `AuthorizeAsync(user, "OutOfOffice")` in `OnInitializedAsync`; failure navigates to `access-denied`. |
| 1 | Re-entry guard and capture | `if (isSetting) return; isSetting = true;` then every input captured once into `OutOfOfficeRequest.FromForm(...)` before the first await. `target = request.Mailbox`. |
| 2 | Input validation | `ValidateOofSchedule(state, start, end, zone)`. A refusal sets `setValidationError`, lowers `isSetting`, returns. **No audit row, no mail, no trace, no progress activity.** |
| 3 | Progress opened | `Progress.Begin("Out of Office", label, ActivitySize.Steps(5))`, completed once, in the `finally`, from `setResult`. |
| 4 | Ticket gate | `Tickets.CheckAsync(request.Ticket)` (required). Refusal: banner = the gate's words; audit `OutOfOffice_Denied`, category `OutOfOffice`, target as typed, `Failed`, ticket, error = the gate's words, extra `RefusalExtra("TicketValidation")` (`refusedAt`, `mutationAttempted: false`). No mail. |
| 5 | Target resolution and protected-principal check | Progress step "checking the target". A fresh `GetAuthenticationStateAsync()`, then `Validator.ValidateTargetMailboxAsync(target, user, "OutOfOffice")`: resolves through Exchange, checks protection, applies the servicer grant of module `OutOfOffice`, returns the `ValidatedMailbox` the write is bound to. An unreadable config or directory comes back as a denial (fail closed). Refusal: banner = the validator's error; audit `OutOfOffice_Denied`, `Failed`, error = the validator's error, **no extra**. No mail. |
| 6 | Re-authorization | Progress step "checking your permission". A second `GetAuthenticationStateAsync()`, `AuthorizeAsync(user, "OutOfOffice")` (the main policy). Refusal: banner "Authorization denied."; audit `OutOfOffice_Denied`, `Failed`, error "Authorization denied (re-check)", **no extra**. No mail. |
| 7 | Read before the write | Progress step "reading the current auto-reply state". `OofService.GetOutOfOfficeAsync(validated mailbox)`; a failure or a throw is logged and the previous state is recorded as "Unknown". The write goes on either way. |
| 8 | The write | Progress step "disabling the auto-reply" or "writing the auto-reply". `OofService.SetOutOfOfficeAsync(request, validated mailbox)`. The service refuses a null mailbox and a schedule that names no instant, before a connection is borrowed. A failed cmdlet comes back as a failed result; a busy pool or a cancellation throws. |
| 9 | Read-back | None. |
| 10 | Audit of the outcome | `OutOfOffice_Set` or `OutOfOffice_Disable`, category `OutOfOffice`, target as typed, result from the write, ticket, error = the write's message when it failed. Extra, in this order: `previousState`, `newState`, `protectedPrincipalServiced` (only when a servicer overrode a refusal), then the written identity (`ValidatedMailbox.WithWrittenIdentity`). In its own try/catch; a throw is logged. |
| 11 | Admin mail | Progress step "sending notifications". The row-shaped `SendAdminNotificationAsync`: action `DisableOutOfOffice` or `SetOutOfOffice_<State>`, success from the write, ticket, rows `{ Mailbox = target }`, error = the write's message when it failed. **Sent on a successful write and on a write that returned a failed result.** In its own try/catch. |
| 12 | User mail | `SendOofNotificationAsync(target, currentUser, request)` to the mailbox owner, on success only. In its own try/catch. |
| 13 | Trace | **No operation scope is opened.** Each audit row leaves its implicit trace operation. No `Reauthorized` or `BackendWrite` step is written by the page. |
| 14 | Any exception inside the try (steps 4-12) | Banner = `ex.Message`. Audit `OutOfOffice_Set` or `OutOfOffice_Disable` (**not** `_Denied`), `Failed`, error = `ex.Message`, extra `{ newState }` only. **No admin mail.** This is also where a throw from the ticket lookup, the validator or the authorization service lands - a failed preflight is recorded under the write's action name. |
| 15 | Finally | `isSetting = false`; the progress activity completes with `setResult`. |

What the operator sees: the schedule refusal in `setValidationError`; every other outcome as the `setResult` banner
(success message from the service, or the refusal or failure text above).

## 2. Blocked Senders - `BlockedSenders.razor`, `ConfirmUnblock` (lines 308-595)

The only write handler on the page. The list load and the CSV export are not writes (`ListBlockedSenders` lookup row;
`ExportCsv` row).

| # | Step | What runs today |
|---|---|---|
| 0 | Page authorization | `[Authorize(Policy = "BlockedSenders")]` and `AuthorizeAsync(user, "BlockedSenders")` in `OnInitializedAsync`. |
| 1 | Re-entry guard and capture | `if (isLoading) return; if (confirmAddress is null) return;` then address, ticket and trimmed reason captured before `await Task.Yield()`. |
| 2 | Input validation | None on the page. The service refuses a blank address ("A sender address is required.") at the write. |
| 3 | Progress opened | `Progress.Begin("Blocked Senders", "Unblocking <address>", ActivitySize.Steps(3).TakingTheCancel())`. The write is handed `activity.CancellationToken`. Completed once on the straight-line path after the mail; a refusal ends it by disposing. The method has no `finally` (a test forbids one: `isLoading` must be lowered before the trailing list refresh). |
| 4 | Ticket gate | Progress step "checking whether this sender may be unblocked". `Tickets.CheckAsync(ticket)` (required). Refusal: audit `UnblockSender_Denied`, category `BlockedSenders`, `Failed`, error = the gate's words, extra `RefusalExtra("TicketValidation")`; banner = the gate's words. No mail. |
| 5 | Re-authorization | `GetAuthenticationStateAsync()`, `AuthorizeAsync(user, "BlockedSendersUnblock")` - the **granular** policy, not the page's. Refusal: audit `UnblockSender_Denied`, `Failed`, error "Authorization denied (BlockedSendersUnblock).", no extra; banner "Authorization denied. You do not have permission to unblock senders." (the banner and the row differ). No mail. |
| 6 | Target resolution and protected-principal check | `ProtectionGate.EvaluateAsync(address, authState.User)` - the module's own gate, not the mailbox validator: resolves through Exchange always, **allows an address no directory knows** (after checking the protected rows against the raw string), applies the servicer grant of module `BlockedSenders`. Returns no bound identity: the write is by SMTP address. Refusal: audit `UnblockSender_Denied`, `Failed`, error = `gate.AuditDetail ?? gate.Reason` (the row names the matched rules; the banner does not), no extra; banner = `gate.Reason ?? "Access denied."`. No mail. |
| 7 | Trace scope | `OperationTrace.BeginOperation("BlockedSenders", "UnblockSender", user, ip, target: address, ticket: ticket)`. Opened after the three checks, so a refusal's row carries an implicit operation instead. The scope is never disposed: it stays current for the rest of the handler, the outcome's audit row and the trailing list refresh included. |
| 8 | Any exception in steps 4-7 | Logged as an error. Audit `UnblockSender_Denied`, `Failed`, error "Preflight failed before the write: <message>", no extra. Banner "Could not verify whether <address> may be unblocked, so nothing was changed: <message>". No mail. |
| 9 | The write | Progress step "unblocking the sender in Exchange Online". Trace steps `Reauthorized` (written here; no check runs at this point - the check was step 5) and `BackendWrite` (backend `ExchangeOnline`, command `Remove-BlockedSenderAddress`, target). `BlockedSenderSvc.UnblockSenderAsync(address, reason, activity.CancellationToken)`, bounded by the service. `scope.Complete(success, message)`. |
| 10 | Exceptions of the write | Three catches, each turns the throw into a result and goes on to audit and mail. `BlockedSenderUnblockUnconfirmedException`: trace step `BackendWrite` `Failed`, scope completed "Unblock not confirmed", result = the service's sentence, row filed `Undetermined`. `OperationCanceledException` when the activity's token is cancelled: scope completed with the message, result = the message, row filed `Cancelled`. Anything else: trace step `BackendWrite` `Failed`, scope completed "Unblock failed", result "Unblock failed: <message>". |
| 11 | Read-back | None. On success the list is reloaded at the end, which is a display refresh with its own activity and lookup row. |
| 12 | Audit of the outcome | `UnblockSender`, category `BlockedSenders`, target = address, result from the write, ticket, error when it failed. Extra: `protectedPrincipalServiced` when a servicer overrode a refusal - on every outcome; plus `result: Undetermined` or the `FiledCancelled` fields. Null extra otherwise. Written after `scope.Complete`, under the still-current scope, so its `AuditWritten` step follows `operation.complete` in the trace. |
| 13 | Admin mail | Progress step "sending the notification". Row-shaped `SendAdminNotificationAsync`: action `UnblockSender`, success, ticket, rows `{ Sender Address, Reason (or "(none)") }`, error when it failed. **Sent on every outcome that reached the write: success, failed result, a write that threw, unconfirmed, cancelled.** |
| 14 | User mail | None. |
| 15 | End | Progress completed from the local result; `result` set; `isLoading = false`; on success the confirm state is cleared and `LoadBlockedSenders()` runs. |

## 3. Where the two modules differ

Each row is a difference a single fixed-order runner would have to settle one way. Settling any of them changes an
audit row, a mail or a trace for one of the two modules, so each is an owner decision.

| # | What | Out of Office | Blocked Senders | What changes if one is made to follow the other |
|---|---|---|---|---|
| D1 | **Order of the protection check and the re-authorization** | ticket, **protection, then re-authorization**, read, write | ticket, **re-authorization, then protection**, write | For an operator who has lost access and a target that is refused, the row written differs (which denial is recorded, and its error text), and whether the directory is asked at all for an operator with no access. The developer guide's write sequence (protection, then "re-check authorization immediately before the write") is Out of Office's order; in Blocked Senders the protection gate - an Exchange round trip - runs between the re-check and the write. |
| D2 | Which policy the re-check asks | the page's main policy `OutOfOffice` | the granular policy `BlockedSendersUnblock` | A runner input (the policy name), not a conflict, but the registration must carry it. |
| D3 | The protection check itself | the shared mailbox validator: refuses an address no directory knows; returns the mailbox the write is bound to | the module's own gate: allows an address no directory knows; returns no identity | Not interchangeable. The check must stay with the module and be handed to the runner; its result types differ (`TargetValidation` with a mailbox and a note; `BlockedSenderGateDecision` with a banner reason and a separate audit detail). |
| D4 | Banner and row text of a refusal | the same string in both, except the re-check (banner "Authorization denied.", row "Authorization denied (re-check)") | differ for the re-check and for a protected target (the row names the rules) | The runner cannot derive one from the other; each refusal needs both texts from the module. |
| D5 | **A throw before the write** (ticket lookup, validator, authorization service) | audit `OutOfOffice_Set` / `OutOfOffice_Disable`, `Failed`, extra `{ newState }`; banner = the message | audit `UnblockSender_Denied`, `Failed`, error "Preflight failed before the write: ...", no extra; own banner sentence | Different action name, error text and extra for the same event. |
| D6 | **A throw from the write** | same catch as D5: audit with `{ newState }` only (no `previousState`, no servicer note, no written identity), **no admin mail** | turned into a result; the normal outcome row (servicer note kept) **and the admin mail** | Whether administrators are mailed when the write throws, and what the row carries. The Constitution says every mutating action notifies; Out of Office does not on this path today. |
| D7 | Outcome results | `Success` or `Failed` | `Success`, `Failed`, `Undetermined`, `Cancelled` | The cancel and the unconfirmed outcome exist in one module only (it alone hands the write a token and a bound). |
| D8 | Trace | no scope; one implicit operation per audit row; no `Reauthorized` / `BackendWrite` steps | explicit scope opened after the checks, steps `Reauthorized` and `BackendWrite`, completed before the audit row, never disposed | A runner that opens one scope for both adds trace records to Out of Office and moves Blocked Senders' (plan row 3.6 expects the runner to open the scope; that is a trace change for every module that opens none today). |
| D9 | A step between the re-check and the write | reads the current auto-reply state (feeds `previousState`) | none | Module work inside the runner's sequence; the runner would need a place for it or the module's write delegate would hold it. |
| D10 | Refusal before any audit | the schedule refusal writes no row | none | Stays on the page or in the module's service, outside the runner. |
| D11 | Progress | five steps, completed in a `finally` | three steps, no `finally`, cancel taken, token handed to the write | The status-bar steps are interleaved with the checks; a runner in a service must report them back or the pages lose them. `ProgressRegistry` and `ClickGateStuckFlagTests` read the handlers' source for these. |
| D12 | User mail | mailbox owner, on success | none | Module-specific; after the admin mail. |

D1, D5 and D6 are the differences the brief names as stop conditions: order, and which paths are audited or mailed.

## 4. Comparison pages (read only)

### 4.1 MFA Reset - `MfaReset.razor`, `ExecuteReset` (lines 291-480) - a Graph module

| # | Step | What runs today |
|---|---|---|
| 1 | Guard and capture | `isLoading` / `resetInProgress`; UPN, ticket and the listed methods captured; a blank UPN refuses with a banner and **no audit row**. |
| 2 | Ticket gate | Refusal: `LogMfaResetAction` (a typed audit method, not `LogModuleAction`) `MfaReset_Execute`, `Failed`, `RefusalExtra("TicketValidation")`. The action name is the same for refusals and outcomes; there is no `_Denied` action. |
| 3 | Re-authorization | `AuthorizeAsync(user, "MfaReset")`. Refusal: same action, error "Authorization denied", no extra. |
| 4 | Protection check | `ProtectedPrincipalServicing.ForCloudUserAsync(...)` with module `MfaReset`; five refusal kinds with their own banner and row texts; rows carry `methodTypes`. A throw is caught here and refused ("Protection check error: ..."). |
| 5 | The write | `MfaService.ResetAllMethodsAsync(upn)`. |
| 6 | Audit of the outcome | Same action, with `removedCount`, `totalMethods`, `methodTypes`, servicer extra. **Not in a try/catch of its own**: a throw from the audit write reaches the outer catch, which writes a second, failed row. |
| 7 | Admin mail | In the `finally`, **on every path once the re-authorization passed** - so a protection refusal mails administrators, which neither first module does. |
| 8 | Trace | No scope. |

Order: ticket, re-authorization, protection (Blocked Senders' order).

### 4.2 AD Attribute Editor - `ADAttributeEditor.razor`, `ConfirmSave` (lines 490-644) with `ADAttributeEditorService.SaveAsync`

Already mostly in a service. The page does the ticket gate and the re-authorization and records their refusals through
the service (`LogSaveRefused`, with steps `Lookup`, `TicketValidation`, `Authorization`); the service does the rest.

| # | Step | What runs today |
|---|---|---|
| 1 | Page | capture; no target refuses with a row (`Lookup`); ticket gate; re-authorization (`ADAttributeEditor`); the operator's level is read (`DetermineMaxLevelAsync`). |
| 2 | Service, before the write | allowlist read (refuses when corrupt), level check, value validation, hard denylist, then `ProtectedPrincipalService.CheckAsync(target)` with the servicer note, credentials, a throttle. Each refusal is a row of the edit's own audit method (`LogADAttributeEdit`) with a step name. |
| 3 | Service, the write | pins a domain controller, **re-reads the object by its bound identity and refuses when it is gone or changed**, one `Set-ADUser`, **reads the written attributes back**, and reports an unconfirmed write as its own outcome. Opens trace steps of its own. |
| 4 | Audit and mail | In the service: the audit row carries the old and new value of every attribute (it feeds undo); the admin mail is sent by `NotifyAdministratorsAsync` after the save, with the reversal note when the save is an undo. The page mails only from its own catch. |

Order: ticket, re-authorization, module validation, protection, re-read, write, read-back.

### 4.3 Mailbox Permissions - `MailboxPermissions.razor`, three write handlers

`SubmitSingle` (347-646):

| # | Step | What runs today |
|---|---|---|
| 1 | **Re-authorization first** | `ReauthorizeAsync()` before the ticket gate. Refusal row: the change's own action (`AddFullAccess` ...), `LogMailboxPermission`, `RefusalExtra("Authorization")`; the banner says when the row could not be written. |
| 2 | Ticket gate | Refusal text re-worded (`TicketRefused`); same row shape, `RefusalExtra("TicketValidation")`. |
| 3 | Protection check | The shared mailbox validator, module `MailboxPermissions`. Refusal row action `Add_Denied` / `Remove_Denied`. |
| 4 | Self-grant check | Adds only; row action `Add<rights>_SelfGrantAttempt`. A second check of the acting user that the first two modules do not have. |
| 5 | Location read | Decides cloud or on-premises. On-premises: a second authorization (`MailboxPermissionsOnPrem`), then the handler **stops and waits for the operator's confirmation**; the write happens in another handler. |
| 6 | The write | Cloud add or remove, with an on-premises SendAs side that is handed `ReauthorizeAsync` to call again inside the service. |
| 7 | Audit | One or two rows (the change, and the on-premises SendAs side), each filed `Success`, `Failed` or `Undetermined` per right; the banner gains a sentence when a row was not written. |
| 8 | Mail | The mailbox-shaped admin mail (the other shape), with an `_UNCONFIRMED` action suffix; then the affected user, then the mailbox owner, for the rights that applied; then a further admin mail when the on-premises half is owed. |
| 9 | Exceptions | A staged catch: cancelled before the send (filed `Cancelled`), or failed before, at or after the write (filed `Failed` or `Undetermined`), with an admin mail only when unconfirmed. |

`ExecuteOnPrem` (766-960): the second half of a confirmed on-premises change. On-premises authorization, the target
validation again, the self-grant check again (`..._SelfGrantAttemptAtWrite`), the write, **one audit row per right**,
admin mail (suffix `_PARTIAL` or `_UNCONFIRMED`), user and owner mail. No ticket gate (the ticket was checked before
the confirmation).

`ProcessBulk` (654-765): re-authorization, ticket gate, then the whole CSV is handed to
`MailboxPermissionService.ProcessMailboxPermissionsCsvAsync`, which validates, re-authorizes, writes, audits and mails
per row; the page then writes one summary row and sends one summary admin mail. A failed summary mail changes the
banner.

Order: re-authorization, ticket, protection, self-grant, location, [confirmation], write.

## 5. What a runner could hold, and what must stay with the module

Common to both first modules, and so able to live in one place once section 3 is settled:

- the ticket gate call and its refusal row (`<Action>_Denied`, `RefusalExtra("TicketValidation")`) - identical in both;
- the re-authorization call against a policy the module names, and its refusal row;
- calling the module's protection check and writing its refusal row;
- writing the outcome row through `LogModuleAction` in a guard of its own;
- sending the row-shaped admin mail in a guard of its own;
- never reaching a success row, a mail or a success result when a check refused or threw.

Must stay with the module (handed to the runner or run by the module's service around it):

- the protection check itself and the texts of its refusals (D3, D4) - a delegate returning allowed or refused with a
  banner text, a row text, a servicer note and whatever the write is bound to;
- the write, and whatever must run between the re-check and the write (D9);
- the outcome row's action name and extra (state transition and written identity; servicer note; filed result);
- the mail's action name and rows; any user mail (D12);
- refusals that write no row (D10);
- outcome kinds beyond success and failure (D7);
- progress steps and the cancel token (D11) - the runner would have to report its stage to a callback the page
  supplies.

How the three protected-principal exemptions could be parameters of a module's registration without a branch in a
page: the registration names the protection check to run (for a module with a check, its own delegate), and a module
under an owner-ruled exemption registers the exemption by name instead of a check, so "no check" is never a default
or a null and is visible in one list. Not built: neither first module uses an exemption.

ServiceNow: the ticket gate already holds the one `ITicketLookup` extension point. A runner that calls
`TicketGate.CheckAsync` and nothing else for the ticket keeps it, and requires nothing.

## 6. What does not fit, in the comparison pages

- **Order.** Three orders exist across five pages: ticket, protection, re-authorization (Out of Office); ticket,
  re-authorization, protection (Blocked Senders, MFA Reset, AD Attribute Editor); re-authorization, ticket,
  protection (Mailbox Permissions). One fixed order changes the refusal recorded for some operator on every page that
  does not already use it.
- **Audit method.** Out of Office and Blocked Senders write through `LogModuleAction`. MFA Reset, AD Attribute Editor
  and Mailbox Permissions each use a typed audit method with its own fields (`removedCount` and `methodTypes`; old and
  new values per attribute; `affectedUser`, `permissionType`, `autoMapping`, `filedAs`). A runner that writes the row
  itself cannot produce those; the module would hand it the row writer.
- **Refusal action names.** `<Action>_Denied` (the two first modules), the outcome's own action with a step in the
  extra (MFA Reset, AD Attribute Editor), and both on one page (Mailbox Permissions). The owner has not ruled on the
  convention (plan owner question 2).
- **Which paths mail.** MFA Reset mails administrators on a protection refusal; the two first modules mail on no
  refusal; Mailbox Permissions mails on a failure only when the outcome is unconfirmed.
- **A write that is not one step.** Mailbox Permissions stops for a confirmation between the checks and the write and
  repeats the checks in a second handler; its bulk path runs the whole sequence per row inside a service; AD
  Attribute Editor re-reads before and reads back after the write, inside its service, and has more refusals between
  the re-check and the write than the runner has steps.
- **More than one row or mail per operation.** Mailbox Permissions writes one row per right on-premises and up to
  four mails; a runner returning one result with one row and one mail does not describe it.
- **A banner that depends on the audit write.** Mailbox Permissions appends "The audit row could not be written." to
  the banner; the first two modules only log an audit failure. The runner's result would need to say what became of
  the row for that page and for no other surveyed.
- **A second check of the acting user.** The self-grant check (Mailbox Permissions) has no counterpart in the others.

## 7. Findings met while reading (not fixed)

- Blocked Senders writes the trace step `Reauthorized` at the write, but the re-check ran before the protection gate
  (D1); and its operation scope is never disposed, so the outcome's `AuditWritten` step follows `operation.complete`.
- Out of Office sends no admin mail when the write throws (D6), and records a failed preflight under the write's
  action name (D5).
- MFA Reset's outcome audit write has no guard of its own: a throw from it is recorded as a failed reset after the
  reset happened.

## 8. Not read

`CalendarPermissions.razor`, the bulk service `ProcessMailboxPermissionsCsvAsync`, and `ADAttributeEditorService`
below `SaveAndAuditAsync` were read by search, not line by line. `EmailService` was read for the two admin
notification signatures only.
