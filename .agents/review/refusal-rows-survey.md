# Refusal audit rows: every hand-built refusal dictionary, against the one builder

Surveyed at master 52c8f186 (2026-11-11) for plan `docs/SharedPiecesAndSlop-Plan.md` row 3.2. The owner has not ruled
on the audit convention (plan owner question 2), so nothing here picks a shape; it lists what each copy writes.

## The builder

`Services/SelfGrantRefusalRecord.cs`, `RefusalExtra(string step)`. It returns a new dictionary with exactly two keys,
in this order:

| Key | Value |
|---|---|
| `refusedAt` | the step, a string, as given |
| `mutationAttempted` | `false` (boolean) |

Order matters to the bytes of the row: `AuditService.MergeExtra` copies the dictionary's keys into the audit event in
the order they were added, and the event is written in that order.

Callers today (4): `MailboxPermissions.razor` (two), `CalendarPermissions.razor` (two).

## Hand-built dictionaries (24)

"Identical" means: a whole dictionary built at that spot, holding the same two keys in the same order, `refusedAt` a
non-null string, `mutationAttempted` the boolean `false`, nothing else in it. Those can call the builder with no change
to the row. Line numbers are at 52c8f186.

### Identical to the builder (14)

| # | File and handler | Audit action | `refusedAt` value | Verdict |
|---|---|---|---|---|
| 1 | `Components/Pages/BlockedSenders.razor:388`, the unblock's ticket refusal | `UnblockSender_Denied` | `"TicketValidation"` | identical to the builder |
| 2 | `Components/Pages/ConferenceRooms.razor:1014`, `AuditJobControl` | `ConferenceRooms_CancelBulkJob` and the other job controls | the caller's step (`"JobState"`, `"Authorization"`); no dictionary at all when the step is null | identical to the builder when a step is given; the null case passes no dictionary and stays as it is |
| 3 | `Components/Pages/ConferenceRooms.razor:1846`, `AuditRefusal` | the caller's action | the caller's step | identical to the builder |
| 4 | `Components/Pages/DhcpAuthorization.razor:310`, authorize, ticket refusal | `DHCP_Authorize` | `"TicketValidation"` | identical to the builder |
| 5 | `Components/Pages/DhcpAuthorization.razor:431`, deauthorize, ticket refusal | `DHCP_Deauthorize` | `"TicketValidation"` | identical to the builder |
| 6 | `Components/Pages/LicensingUpdates.razor:385`, bulk update, ticket refusal | `LicensingUpdates_Update` | `"TicketValidation"` | identical to the builder |
| 7 | `Components/Pages/M365GroupManagement.razor:937`, `AuditTicketRefusal` | the caller's action | `"TicketValidation"` | identical to the builder |
| 8 | `Components/Pages/MfaReset.razor:355`, execute, ticket refusal | `MfaReset_Execute` | `"TicketValidation"` | identical to the builder |
| 9 | `Components/Pages/NamedLocations.razor:677`, `AuditTicketRefusal` | the caller's action | `"TicketValidation"` | identical to the builder |
| 10 | `Components/Pages/OutOfOffice.razor:454`, ticket refusal | `OutOfOffice_Denied` | `"TicketValidation"` | identical to the builder |
| 11 | `Services/ADAttributeEditorService.cs:573`, `LogAllowlistSaveRefused` | the allowlist save's failure row | the caller's step | identical to the builder |
| 12 | `Services/ADAttributeEditorService.cs:2206`, `WriteRefusal` | `ADAttributeEdit_Refused` | the caller's step | identical to the builder |
| 13 | `Services/EmergencyDisableService.cs:1091`, `LogRefusal` | `EmergencyDisable_Refused` | the caller's step | identical to the builder |
| 14 | `Services/SettingsSaveAudit.cs:43`, `Refused` | the settings save's row | the caller's step | identical to the builder |

### Different from the builder (10) - these stay until the owner rules

| # | File and handler | Keys and values, in the order written | Exact difference |
|---|---|---|---|
| 15 | `Components/Pages/AdminBulkJobs.razor:503`, `WriteAudit` | `old_ModuleId`, `old_JobType`, `old_Status`, `old_SubmittedBy`, `old_SubmittedAtUtc`, `old_TotalRows`, then (refusals only) `refusedAt` = step, `mutationAttempted` = false | The two refusal fields are added to a dictionary that already holds six job fields. The builder returns a dictionary of its own and cannot add to one. |
| 16 | `Components/Pages/AdminEventLog.razor:1289`, `LogUndoNotRun` | `originalOperationId`, `mutationAttempted` = false (always), then `refusedAt` = step only when a step is given | Three differences: an extra key first; `mutationAttempted` comes before `refusedAt`; `refusedAt` is left out when there is no step, while `mutationAttempted` is still written. |
| 17 | `Components/Pages/GroupManagement.razor:611`, add member, ticket refusal | `member`, `memberDn`, `refusedAt` = `"TicketValidation"`, `mutationAttempted` = false | Two member keys precede the refusal fields in the same dictionary. |
| 18 | `Components/Pages/GroupManagement.razor:800`, remove member, ticket refusal | `member`, `memberObjectGuid`, `memberDn`, `refusedAt` = `"TicketValidation"`, `mutationAttempted` = false | Three member keys precede the refusal fields in the same dictionary. |
| 19 | `Components/Pages/GroupManagement.razor:1068`, `AuditBatch` | `requested`, `done`, `notDone`, `members`, then (refusals only) `refusedAt` = step, `mutationAttempted` = false | The refusal fields are added to the batch's own dictionary. |
| 20 | `Services/ADAttributeEditorService.cs:2309`, `LogNoChangeAudit` | the servicer note when there is one, `targetObjectGuid` when known, `mutationAttempted` = false, `detail` | Not a refusal: a successful "no change needed" row. It writes `mutationAttempted` alone, with no `refusedAt`. Listed because it uses one of the two keys. |
| 21 | `Services/ADAttributeEditorUndoService.cs:474`, `LogUndoAudit` | `originalOperationId`, `changedAttributes`, the servicer note when there is one, then (refusals only) `refusedAt` = step, `mutationAttempted` = false | The refusal fields are added to the undo's own dictionary. |
| 22 | `Services/ConferenceRoomService.cs:2961`, `WithRefusal` (used by the page's `AuditFinderAction` and `AuditTypeAction`) | whatever the dictionary handed in holds (the written identity, membership and attribute confirmations), then `refusedAt` = step, `mutationAttempted` = false; the dictionary handed in is returned untouched when the step is null | The refusal fields are added to a dictionary handed in. When none is handed in the result equals the builder's, but that is one branch of a method that also does the other. |
| 23 | `Services/MigrationService.cs:1114`, the authorization denial's row | `mutationAttempted` = false, then `targetCount` and `targets` when there are targets | No `refusedAt` at all; target keys follow. |
| 24 | `Services/MigrationService.cs:1145`, the ticket refusal's row | `mutationAttempted` = false, `refusedAt` = `"TicketValidation"`, then `targetCount` and `targets` when there are targets | The two keys are in the opposite order to the builder's, and target keys follow. |

## What the owner's ruling would have to settle for the ten

- Rows 15, 17, 18, 19, 21, 22: the same two fields in the same order, but after the module's own fields. Moving them
  needs a builder that adds to a dictionary (a second method or a parameter).
- Rows 16, 23, 24: the row itself differs - key order (16, 24), `refusedAt` missing (16 sometimes, 23 always). Moving
  them changes what is written.
- Row 20 is not a refusal and probably stays whatever is ruled.

## Not in this survey

Refusals that are filed with no refusal fields at all (for example the authorization refusal on MFA Reset, which
writes a plain failed row) build no refusal dictionary, so there is nothing to compare. The audit report's pattern B2
(`.agents/review/shared-and-unwired-audit-2026-11-10.md`) lists those shapes.

## What was moved

Rows 1 to 14 now call the builder (branch `refactor/p3-2-refusal-mail`, commits e08fa2f8, 350880c3, 8b943078,
8886a34e, c5a1520b). Rows 15 to 24 are as they were. Proof that the rows did not change: with the builder made to
drop `mutationAttempted`, 257 executed tests that read the recorded row failed, at least one for each of the eleven
files moved; restored, they pass.
