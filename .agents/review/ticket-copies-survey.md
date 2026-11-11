# Ticket copies survey (plan phase 3, row 3.1)

Taken at master `06643267`, before any code of the slice. One row per page or service that handles a ticket.
Line numbers are of that commit.

## Counts (re-counted; the audit's numbers in brackets)

- Ticket boxes: 31 hand-written `<input>` tags on 24 pages [23].
- Enable predicates: 43 `TicketPresence.IsPresentAsTyped(...)` calls on pages [43]. `IsPresentAsTyped(x)` is
  `IsPresent(Sanitize(x))` and `IsPresent` sanitizes itself, so it is an alias of `IsPresent`.
- Sanitize calls: 46 `TicketPresence.Sanitize(...)` calls on pages, 7 in services and models [51].
- Check shapes: six - the audit's five (a)-(e) and the optional one of Comms-10k.
- Refusal wordings for a missing ticket, as the administrator reads them: nine (listed below) [6; the audit counted
  the words inside the message, not the message].
- Binding: 30 boxes bind on input; one binds on change (Message Trace, the optional box). The four the audit
  listed as bound on change were fixed before this slice.
- Placeholders: nine variants ("INC/REQ number", "INC0001234 or REQ0005678", "INC0000000", "Ticket #",
  "Ticket # (required)", "Required", "optional", "required to download", "INC/REQ number, if you have one"), and
  two boxes with none.

## Sanitizing

Every copy calls the one `TicketPresence.Sanitize`. No two copies differ for any input. One implementation; no stop.

## Check shapes

- (a) `TicketPresence.Refusal(ticket) ?? await ServiceNow.ValidateTicketAsync(ticket)` on the page.
- (b) the same through the alias `ConferenceRoomService.RequireTicket`.
- (c) `TicketPresence.Describe(ticket, <own words>)`, then `ServiceNow.ValidateTicketAsync`, on the page.
- (d) `ITicketValidator.ValidateAsync(moduleId, ticket)` in the service: presence, then the module's own
  `ValidateTickets` switch, which refuses (Unavailable) when it is on while ServiceNow is off, when its value is
  not true/false, and when the module config is unreadable.
- (e) presence only, in the service; ServiceNow is never asked, switched on or not.
- (f) optional: a non-empty ticket goes to ServiceNow; an empty one passes.

## Wordings a missing ticket is refused with today

1. "Ticket validation failed: Ticket number is required" - shape (a) and (b) pages.
2. "Ticket validation failed: Ticket number is required. Nothing was written." - Mailbox and Calendar Permissions,
   Conference Rooms bulk job rows.
3. "Ticket validation failed: Ticket number is required; nothing was done." - Migration batch and mailbox actions.
4. "A ticket number is required; nothing was created." - Migration create.
5. "A ticket number is required." - Intune Devices, Risky Users, M365 Groups, Named Locations, BitLocker, Cloud
   Password Reset.
6. "A ticket number is required for deauthorization. Enter one in the Authorize form." - DHCP deauthorize.
7. "Ticket Number is required for logoff execution." - Account Lockout.
8. "Ticket number is required for emergency disable operations." - Emergency Disable.
9. "Enter a ticket number before downloading. It is recorded with the download for audit." - Message Trace Reports.

A ServiceNow answer is shown as "Ticket validation failed: <answer>" on every page of shapes (a), (b), (c), (f),
with the page's own tail where it has one (". Nothing was written.", "; nothing was done.").

## Pages

| Page | Box(es) | Required? | Box shown | Predicate disables | Shape | Missing-ticket words | Ticket refusal audited | Ticket recorded on | Bulk path |
|---|---|---|---|---|---|---|---|---|---|
| ADAttributeEditor | :215 | required | in the edit pane | Save :218 | (a) :563, before the access check | 1 | no row | every audit row of the save, the undo record | none |
| AccountLockoutRemediation | :132 | required for an execute only; a dry run needs none | always | the two execute buttons (:214, :221) | (e) in the service :312 and :365, before the Logoff access check | 7 | no row; no mail for a missing ticket | audit rows, trace, mail | none |
| AdminEventLog (undo) | :434 | required | in the undo pane | Undo :454 | (a) :1187, after the handler lookup | 1 | no row | the undo's audit rows | none |
| BitLockerRecovery | :55, with Enter key | required | always | Search :62 and Enter :281 | (d) in the service :55 and :101 | 5 | page audits the failed search | search, reveal and export rows | none |
| BlockedSenders | :111 | required | in the unblock pane | Confirm :122 | (a) :383, before the access check | 1 | `UnblockSender_Denied`, refusedAt | audit rows, mail | none |
| CalendarPermissions | :62, :126 | required | single form; bulk form | Submit :253, Process :137 | (a) :379 and :646 | 2 | row with refusedAt | audit rows, mail, job record | bulk has its own box and field; same check |
| CloudPasswordReset | :144 | required | in the reset pane | none (the button is not gated on the ticket) | (d) through `ResetService.ValidateTicketAsync` :438, after the access check | 5 | refusal row and admin mail | audit rows, mails | none |
| Comms10k | :187 (a property, locked while a confirmation stands) | optional | always | nothing | (f) :740 | none | not audited | confirmation, job record, audit rows | the one path is a job |
| ConferenceRooms | :122, :139, :309, :326 | required | one per pane (finder single, finder CSV, type single, type CSV) | :125, :151 (a hint), :158, :312, :339 | (b) :1108, :1375, :1505, :1720; job rows: presence only `RequireTicket` (ConferenceRoomBulkProcessor :236) | 1 on the page, 2 on a job row | row with refusedAt | audit rows, job record | bulk has its own box; the job re-checks presence only |
| DhcpAuthorization | :117 (one box serves authorize and deauthorize) | required | in the Authorize form | Authorize :121, each Deauthorize :81 | authorize (a) :305; deauthorize (c) :426 then :444 | 1 authorize, 6 deauthorize | authorize: row without refusal fields; deauthorize: row with refusedAt, errorDetail "Ticket number not provided" | audit rows | none |
| EmergencyDisable | :151 | required | in the confirm step | Disable :179 | (e) in the service :187 | 8 | service refusal row and trace step | audit rows, trace, mail | none |
| GroupManagement | :100 (one box for every write) | required | when a group is loaded | Add :117, bulk add :141, bulk remove :190, each Remove :274; two hover tips :142, :191 | (a) :603, :793, :1132, :1297 | 1 | single: row without refusal fields; bulk: batch row with refusedAt | audit rows, mail | bulk shares the box and the check |
| IntuneDevices | :387 | required | in the action confirm bar | Confirm :403 | (c) :1034 then :1040, after the access check | 5 | `Refuse` row, errorDetail "Ticket number missing" | audit rows, mail | none |
| LicensingUpdates | :201 | required | when rows are ready | Apply :204 | (a) :381, before the access check | 1 | row with refusedAt | audit rows | the one path is a batch |
| M365GroupManagement | :122 (members and owners), :281 (group form) | required | when a group is open; in the form | :129, :148, :171, :190, :290, :300 | (c) in `TicketRefusalAsync` :937, called :595, :698, :841 | 5 | `AuditTicketRefusal`, refusedAt | audit rows, mail | none |
| MailboxPermissions | :74, :127 | required | single form; bulk form | Submit :255, Process :138 | (a) :401 and :690 | 2 | row with refusedAt | audit rows, mail, job record | bulk has its own box and field; same check |
| MessageTrace | :301, bound on change | optional, audit only | always | nothing | none | none | - | every lookup row, the detail-mail job record | the mail job carries the ticket |
| MessageTraceReports | :38 | required | always | each Download :93 | (e) in `MessageTraceExportListing.TryDownloadAsync` :182 | 9 | the download attempt row | download rows | none |
| MfaReset | :62 | required | when a user is loaded | Reset :105 | (a) :352, before the access check | 1 | row with refusedAt | audit rows, mail | none |
| Migration | :63, :237 (create, both with html `required`), :1504 (action confirm, with Enter key) | required | single tab, bulk tab, confirm bar | :67, :241, Confirm :1528, Enter :3371 | create: (e) `MigrationService.RefusesSingleCreate` / `RefusesBulkCreate` :1172, :1181; actions: (a) in `TicketRefusalAsync` :3421 | 4 create, 3 actions | create: not audited; actions: `_Denied` row, refusedAt | audit rows, batch records | bulk actions share the confirm box |
| NamedLocations | :186 | required | in the form | Delete :195, Save :205 | (c) in `TicketRefusalAsync` :678, called :400, :515 | 5 | `AuditTicketRefusal`, refusedAt | audit rows | none |
| OutOfOffice | :107 | required | in the set form | Set :223 | (a) :449, on `request.Ticket` | 1 | `OutOfOffice_Denied`, refusedAt | audit rows, mail | none |
| RiskyUsers | :336 | required | in the action confirm bar | Confirm :342 | (c) :884 then :890, after the access check | 5 | `Refuse` row, errorDetail "Ticket number missing" | audit rows, mail | none |

SelfServiceGroups, AdminBulkJobs, Home and the other pages have no ticket box and no ticket check.

## Services and models that sanitize or judge a ticket

| Where | What | Kind |
|---|---|---|
| `AuditService` :15, `OperationTraceService` :77 | sanitize at the sink; "" becomes null | the record, not a check |
| `LookupModels` :304 (the Out of Office request) | sanitize when the request is captured | capture |
| `AccountLockoutRemediationService` :141, :200 | sanitize at the public boundary | capture, then (e) |
| `EmergencyDisableService` :175 | sanitize, then (e) | (e) |
| `TicketValidationService` :79 | sanitize, then (d) | (d) |
| `ConferenceRoomBulkProcessor` :236 | presence only, per job row | (e) |
| `MigrationService` :1172, :1181 | presence only, in the create guards | (e) |
| `MessageTraceExportListing` :182 | presence only | (e) |

## Differences the slice's rules do not cover - not moved

- **Shape (d), BitLocker Recovery and Cloud Password Reset**: `not moved - the module's own ValidateTickets switch
  and its three fail-closed "unavailable" refusals`. The shared gate has no module argument and no such outcomes.
  Their boxes, predicates and missing-ticket words move; the service check stays on `ITicketValidator`.
- **Shape (e), Account Lockout, Emergency Disable, Message Trace Reports, Migration create, the Conference Rooms
  job row**: `not moved - presence only; ServiceNow is never asked on these paths, and the gate's check would ask it
  when it is switched on`. Their boxes, predicates and missing-ticket words move; the service check stays the
  presence rule alone.
- **Message Trace**: no check at all (optional, audit only). Only its box moves.

## Outcome (branch `refactor/p3-1-ticket`, tip of the code commits `8cecd337`)

- One box: `Components/Shared/TicketBox.razor`, on 23 pages (30 boxes). It binds on input and hands the page the
  ticket sanitized, so the pages no longer sanitize.
- One gate: `Services/TicketGate.cs` (`TicketPresence` renamed, with `CheckAsync` added). 17 pages call
  `Tickets.CheckAsync` at 29 points, each where the page's own check stood. The one extension point is
  `ITicketLookup`; `ServiceNowService` is registered as it and stays switched by `ServiceNow:Enabled`.
- A missing ticket is refused with "Ticket number is required" everywhere. A ServiceNow answer keeps
  "Ticket validation failed: <answer>". A page's own tail stays (". Nothing was written.", "; nothing was done.",
  "; nothing was created.").

Not moved, each for a difference the slice's rules do not cover:

- `not moved - Comms10k box: bound to a property that locks while a confirmation stands; the handler writes the
  cleaned ticket back into it, and the page's tests pin that on the rendered input`. Its optional check is on the gate.
- `not moved - presence only, ServiceNow never asked`: the service checks of Account Lockout Remediation, Emergency
  Disable, the Message Trace report download, Migration create, and the Conference Rooms bulk job row. They call
  the gate's presence rule (`TicketGate.Problem` / `IsPresent`), not `CheckAsync`, which would start asking
  ServiceNow on these paths when it is switched on.
- `not moved - per-module ValidateTickets policy`: BitLocker Recovery and Cloud Password Reset stay on
  `ITicketValidator` / `TicketValidationService`, which uses the gate's presence rule and wording.
