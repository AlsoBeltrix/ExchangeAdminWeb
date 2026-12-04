# One shared piece per shared behaviour; fix what the audit found; stop the slop at its sources

Status: Approved 2026-11-10 (owner: "approved"); all phases 0 to 5 authorised 2026-11-10 (owner: "go for all phases. once all are done, I'll do a dev deployment."). No dev deploy between slices or phases. In progress: phase 0; slices 0.1 (adfb2a89), 0.2 (8b0fbb28), 0.3 (5896bae9), 0.3b, 0.4, 0.5 (4d2bf4cf), 0.6, 0.7 (27f53db7) merged - all phase 0 fixes are on master; phase 0 Gemini review done, its findings fixed at 2b4cc462. Phase 1 merged at 4a2d01d2 (A40 waits on the owner). Phase 2 merged at 9b45441e. Phase 3 in progress: 3.1 merged at be63ea1c; 3.2 and 3.5 merged at 6a758c88 (partly, owner questions open); 3.7 and 3.8 merged at 8acbc251; 3.9 and 3.10 merged at 65faf7e5 (3.10 partly); 3.12 and 3.14 merged at e664c1a0 (3.12 partly); 3.11 and 3.13 merged at 903adf6a (both partly); 3.15 merged at 32879c7e (partly). Phase 3 is complete. Phase 4 stopped at its stop condition (survey merged, no runner): owner decisions needed, see `.agents/state.md` 2026-11-12. Phase 5: 5.1 and 5.2 merged ed8304d2; 5.3 merged 671b3118; 5.4 and 5.6 merged 5c6788cf as far as they do not depend on phase 4 (18 tripwires; no tripwire yet for the runner or the old notification overload); 5.5 approved by the owner's correct-thing ruling 2026-11-13, not yet written.
Owner: Michael
Last verified against code: `7aa3dd19` / 2026-11-10
Evidence: `.agents/review/slop-audit-report-2026-11-10.md` (combined report, two Gemini review rounds),
`.agents/review/shared-and-unwired-audit-2026-11-10.md` (rows A1-A46, patterns B1-B17),
`.agents/review/llm-slop-audit-2026-11-10.md` (categories 1-13).
Decisions it implements: `.agents/decisions.md` 2026-11-10 (shared piece, not a copy per module; unwired code is
wired in or removed), 2026-11-10 (ServiceNow possible later, required by nothing now), 2026-11-09 (ticket sanitized),
2026-11-09 (in-app help short).
Authority: subordinate to `docs/ProjectConstitution.md` and `AGENTS.md`. Standing mandate applies throughout: find and
fix bugs; do not remove or significantly change intended functionality.

## Exec summary

The audit found that the app's safety checks are sound where they exist, but that the same job is done by hand in
many places, and the copies have drifted. That drift is where the bugs are. Thirteen defects were confirmed by two
models reading the code. One is serious: for a user whose account lives in another domain of the forest and who has
no mailbox, four modules (MFA Reset, Risky Users, Intune Devices, M365 Groups) do not apply the protected-principal
rules. It is narrow, and nothing suggests it has been hit, but its only protection today is the shape of this forest.

This plan does five things, in this order:

1. **Fix the thirteen defects**, the serious one first. About two weeks of agent work.
2. **Delete the 46 pieces of code nothing uses**, including the ticket component written in May.
3. **Remove the line-number test pin** that has been forcing production code onto single lines over a thousand
   characters long, so that later page changes stop costing a re-anchoring pass each.
4. **Build one shared piece for each behaviour several modules need** - the ticket box, the refusal audit row, the
   admin mail, the job authorisation check, the protection check for cloud users, and ten smaller ones - and move every
   module onto it, deleting the copies. The ticket piece has one place where ServiceNow validation can be switched on
   later; nothing requires it now.
5. **Stop the slop at its sources**: move the work out of the pages into services so tests run behaviour instead of
   matching source text; delete the version-history comments; archive finished plans and closed findings; change the
   rules that produced the comment and paperwork sprawl.

What you get: one place to change each behaviour, modules that cannot drift from each other, tests that test, and a
repo an agent can read without loading twelve megabytes of history.

What it costs: the largest piece of work this repo has had. Roughly 40 to 55 slices, each one agent, each gated and
merged before the next starts. Every slice touches working code, so every slice can break something; the answer to
that is small slices, behaviour unchanged by rule, and a dev deploy with a short checklist at the end of each phase.

Biggest risk: step 5 moves the logic that authorises, protects, audits and mails out of 23 pages. Done carelessly it
is exactly the kind of rewrite that drops a check. The plan forbids changing behaviour while moving it, and requires
the old page tests to keep passing until the new behaviour tests replace them one for one.

Approving this authorises phases 0 to 2 in full. Phases 3 to 5 each start only after you have seen the phase before
on dev and said go. You can stop after any phase and keep everything landed so far.

## 1. Rules of the work (what keeps this from being slop)

These bind every slice. A slice that breaks one is not merged.

1. **Behaviour does not change** except where a slice is fixing a listed defect, and then only that defect. A message
   an administrator sees, an audit row's fields, who gets mail: unchanged unless the ledger row says otherwise. Where
   copies differ today, the slice lists the differences and the plan section or an owner ruling says which one wins;
   an agent never picks.
2. **Nothing new is left unwired.** A shared piece lands in the same slice as its first two callers at least, and the
   phase is not done until every caller in the ledger is on it and the copies are deleted. A helper with one caller is
   not written.
3. **Delete more than you add** in consolidation slices. The hand-back states lines added and removed in app code.
4. **Tests execute behaviour.** A new test that reads a source file as text is allowed only as a tripwire for a rule
   that cannot be executed, and says so in one line. Moving logic to a service comes with behaviour tests of that
   service; the source-scan tests it replaces are deleted in the same slice.
5. **Comments explain the code to a reader who has never seen `.agents/`.** No finding IDs, no history, no "used to",
   in any line a slice adds or edits. A slice strips such comments from the methods it touches and nowhere else.
6. **No abstraction ahead of need.** No interface without a second implementation or a test double that needs it; no
   option nobody sets; no base class.
7. **One finding or one consolidation step per commit; one agent at a time; one compile at a time.** Gates as in
   `.agents/repo-guidance.md`; new tests proven to bite.
8. **Help and README move with the behaviour** (Known Failure Class 5), within the length limits.
9. **Review.** The owner names the reviewer per phase. Today only Gemini through agy is available and the owner starts
   it. The orchestrator triages every reviewer claim against the code, records the ruling, and resubmits until no
   dispute remains.
10. **The ledger is the truth.** Section 8 lists every audit item with a status. An item is closed only with a commit.
    Anything deliberately not done is marked "declined" with the reason, by the owner.

## 2. Phase 0 - the thirteen defects

One finding record each under `.agents/review/findings/`, one fix commit each, guard proof each. Order is by severity,
then by shared root cause.

| Slice | Fixes | What changes |
|---|---|---|
| 0.1 | G1b HIGH, G2 MEDIUM, report 2 bug 8, pattern B3 | One service method for "is this cloud-addressed user protected". It takes the Graph object the write will touch, reads that object's on-premises SID from Graph (the existing SID source), binds the account by SID at the global catalog, and checks it. No SID reported by Graph for a synced account, or Graph not answering, refuses. A cloud-only account is checked as today. MFA Reset, Risky Users, Intune Devices and M365 Groups call it; their four hand-written blocks go. M365 Groups: blank identity refuses; "not found" no longer proceeds unchecked; remove checks the object id it deletes. Cloud Password Reset moves to the same method for consistency (it is not exposed today). |
| 0.2 | G1a MEDIUM | `ResolveWithExchangeFallbackAsync`: a synced recipient is bound by SID whether it was typed by primary address or alias, as `ResolveExchangeTargetAsync` already does. |
| 0.3 | #1 MEDIUM, pattern B4 | The job runner checks module enablement and the saved authorisation snapshot before every row for every processor; Message Trace detail and Migration report export save a snapshot when they queue. The two processors that check for themselves keep working and lose their private copies. |
| 0.4 | #3 MEDIUM | The three AD `-Filter` strings become `-LDAPFilter` with the existing escaper. |
| 0.5 | #2 MEDIUM | On-prem message trace: a failed or empty transport-server lookup is logged and shown as a warning on the result ("searched one server only"). The search still runs. |
| 0.6 | G3 LOW | Account Lockout: ticket and logoff-policy checks run before directory work on an execute request; `Executed` means a logoff was attempted. OWNER QUESTION 1 (section 7) decides whether a refused execute mails. |
| 0.7 | #4, #5, #6, #7 (closed by 0.1), #8, #9 LOW | Legend read logs and reports its failure; the four boxes bind on input (interim - phase 3 replaces the ticket boxes); Migration and Out of Office mail uses the dictionary-shaped notification with honest row labels; neutral placeholder; `-HybridEndpoint` removed. One commit each. |

End of phase: dev deploy, checklist of the user-visible changes (0.5 warning, 0.6 mail, 0.7 boxes and mail), Gemini
review of the phase range.

## 3. Phase 1 - remove what nothing uses

Rows A1-A46 of the unwired audit, all "remove". Grouped into about six slices by kind (components and policy; types;
members nothing calls; members only tests call, with their tests; unused injected dependencies; config keys, script
parameters, descriptor fields, route alias, orphan doc). Each slice re-runs the audit's grep for every row before
deleting, because the code has moved since, and declines any row that now has a caller. The five deliberate
test-seeding seams (one audit row) stay and are marked declined in the ledger. The eight legacy appsettings fallback
keys are removed only if no deployed `appsettings.json` on dev or prod still carries them: the slice lists the keys and
the owner checks both files first (OWNER ACTION, section 7).

No behaviour changes. No version bump unless a removed config key was documented, in which case base patch.

## 4. Phase 2 - retire the line-number pin

`ClickGateRegistry` keys 216 controls by page line number. It exists to prove every button that starts a write is
guarded against a double click. The guarantee stays; the key changes.

- 2.1 Re-key every entry by page plus a stable identity read from the markup (the handler name, plus the element's
  label or an explicit `data-gate` attribute where one handler serves several controls). `ProgressRegistry` is already
  keyed by method name and is the model. The scan fails on a write control with no entry and on an entry with no
  control, exactly as now.
- 2.2 Un-squash the production lines written to keep line numbers still (the audit lists them; search for the
  "so no line-keyed entry moves" comments and lines over 300 characters in pages). Formatting only.
- 2.3 Delete `.agents/playbooks/clickgate-reanchor.md` and the guidance sentence that points to it.

Guard proof for 2.1: remove a gate from three different controls and watch the scan fail for each; add an unregistered
write button and watch it fail.

## 5. Phase 3 - one shared piece per shared behaviour

Order is the audit's risk order. Each row is one to four slices. "Callers" counts are from the audit and are
re-counted by the slice.

| # | Shared piece | Replaces | Notes |
|---|---|---|---|
| 3.1 | **Ticket**: one component (the box, bound on input, required or optional by parameter) and one gate method in a service, `Check(typed)` returning the sanitized ticket or the refusal | 23 hand-written boxes, 43 enable predicates, 51 sanitize calls, five check shapes, six refusal wordings | The gate method is the single place a ticket passes before any write. It holds the presence rule today and one extension point where a validator can be registered later; with none registered it does nothing more. The existing ServiceNow call moves behind that point and stays switched as it is now. The unused May component is deleted in phase 1, not revived. Refusal wording: "Ticket number is required" everywhere, except where a module's own wording is listed in the slice and the owner keeps it. |
| 3.2 | **Refusal audit row**: the existing `RefusalExtra` builder, widened to cover every refusal | 18 hand-built dictionaries, mixed shapes on one page | Depends on OWNER QUESTION 2 (state item 44, the audit convention). Until ruled, the slice only replaces hand-built copies that already produce the builder's exact fields. |
| 3.3 | **Cloud-user protection check** | done in 0.1 | Ledger only. |
| 3.4 | **Job authorisation at run time** | done in 0.3 | Ledger only. |
| 3.5 | **Admin notification**: the dictionary-shaped call only | the mailbox-shaped overload and its remaining callers | After 0.7 only the permission modules use the old shape; they move and the overload is deleted. |
| 3.6 | **Operation trace scope**: opened by the shared operation runner of phase 4 | six modules open one by hand, the rest rely on the audit write | Folded into phase 4 for modules that move; no separate slice unless phase 4 is not approved. |
| 3.7 | Graph client and secret setup | 10 copies, two failure behaviours | The shared factory refuses a missing secret one way. |
| 3.8 | PowerShell credential building | 14 copies | One builder, with BitLocker's handling of a blank domain. |
| 3.9 | AD module import and runspace creation | partly adopted helper; 12 factories | Finish adoption. The 12 factories are consolidated only where they are identical. |
| 3.10 | Bulk CSV limits and parsing | partly adopted `BulkCsvRowLimit` | Finish adoption. |
| 3.11 | Module config defaults | written twice per module | One source. |
| 3.12 | Time-zone handling | several copies | One helper. |
| 3.13 | Graph user lookup and the OData literal escaper | several lookups; three escaping shapes | One escaper, value-only form. Before it lands, one live check on dev that group search and the risky-user filter return the same rows (this is G4's check). |
| 3.14 | LDAP filter escaper | 4 identical copies | One. |
| 3.15 | Confirm bars, result banners, identity entry, verify metadata | UI copies | Last. Components only where three or more pages share the markup. |

End of phase: dev deploy; checklist is one ticket-required write and one refusal in each of five modules of the
owner's choosing, plus one bulk job.

## 6. Phase 4 and 5 - the sources of the slop

**Phase 4 was WITHDRAWN by the owner on 2026-12-04** (`.agents/decisions.md`): the uniform order, the one
record for a check that fails before a write, the one trace shape and the runner are not built; the defects
the planning found are fixed as separate repairs. What follows on phase 4, and row 3.6 above, is history.

**Phase 4 - the work moves out of the pages.** Handlers of 250 to 360 lines in `.razor` files authorise, check
protection, audit, trace and mail. Nothing can execute a page, which is why about 850 tests match source text.

- 4.1 One operation runner in a service: given the acting user, the module, the ticket and the target, it runs the
  access check, the ticket gate (3.1), the protection check, the write, the audit row (3.2), the trace scope and the
  admin mail (3.5), in one fixed order, and returns one result the page displays. The three protected-principal
  exemptions are parameters of the module's registration, not branches a page writes.
- 4.2 Modules move one at a time, smallest first to prove the shape (Out of Office, Blocked Senders), then the rest,
  largest last (Migration). Per module: the handler becomes a call; behaviour tests of the service replace that
  module's source-scan tests one for one; the page keeps only what it displays.
- A module is not moved if its flow does not fit the runner without bending it; it is listed in the ledger with the
  reason and stays as it is. The runner does not grow options to fit one module.

**Phase 5 - comments, catalog, paperwork, rules.**

- 5.1 `ModuleCatalog.cs`: delete the per-version history comments (about a thousand lines; git has the history).
- 5.2 Fix the nine stale `file:line` comments and the false comment in Risky Users; elsewhere comments are cleaned only
  as rule 5 reaches them. No mass rewrite.
- 5.3 Move the 79 implemented plans to `docs/history/`; move closed finding files to `.agents/review/archive/` with
  the index rows; cut `.agents/state.md` to current work only (the `drift` playbook).
- 5.4 Re-verify `docs/AdminModuleSpec.md` and `docs/AdminModuleDeveloperGuide.md` against the code as it stands after
  phase 4, including "a new module uses the shared pieces; a copy is a defect".
- 5.5 Guidance changes so the sprawl does not return, each an owner decision recorded in `.agents/decisions.md`:
  comments rule (rule 5 above, permanent); module version comments are not kept; a closed finding's record is its
  commit message plus one index row, not a file, unless it is HIGH or CRITICAL.
- 5.6 A tripwire test per shared piece: a page that declares its own ticket string, builds its own refusal dictionary,
  or calls the removed notification shape fails the build. These are the legitimate source scans.

## 7. Owner decisions and actions

Asked one at a time, each when its slice is next.

1. (0.6) When Account Lockout refuses an execute request before anything is attempted - missing ticket, not allowed to
   log users off - should the administrators still get a mail? Recommendation: mail for "not allowed", none for a
   missing ticket.
2. (3.2) State item 44, the audit convention for refusals and results. The audit's pattern B2 lists what the copies do
   today.
3. (Phase 1) Check dev and prod `appsettings.json` for the eight legacy fallback keys before they are removed.
4. (5.5) The three guidance changes.
5. (Each phase) The reviewer for the phase, and go for the next phase.

## 8. Ledger

Kept in this section as slices land: one row per audit item (13 defects; A1-A46; B1-B17; slop categories 1-13) with
status `open`, `done <commit>`, or `declined <reason>`. Names are one line each; the evidence files hold the evidence.

| Item | Name | Status |
|---|---|---|
| #1 | Message Trace detail and Migration report export jobs run with no enablement or authorization check | done, merged 5896bae9 |
| #1b | A job that never ran a row (cancelled while queued, interrupted at start-up) delivers at completion with no check (slice 0.3b) | done, merged 4d2bf4cf |
| #2 | On-prem message trace narrows to one server silently when the transport-server lookup fails | done, merged 4d2bf4cf |
| #3 | Three AD `-Filter` strings built by quote-doubling | done, merged 4d2bf4cf |
| #4 | Attribute legend read returns empty on any failure with no log | done, merged 27f53db7 |
| #5 | Four ticket boxes (and the Migration email box) bind on change | done, merged 27f53db7 |
| #6 | Migration and Out of Office admin mail uses the mailbox-permission template | done, merged 27f53db7 |
| #7 | MFA Reset passes a null Entra object id to the protection check (bug 8) | done, merged adfb2a89 |
| #8 | Environment address as a placeholder in MFA Reset | done, merged 27f53db7 |
| #9 | `deploy.ps1 -HybridEndpoint` accepted and ignored | done, merged 27f53db7 |
| G1a | Synced out-of-domain user typed by its primary address is refused (fallback resolve binds by SID only for an alias) | done, merged 8b0fbb28 |
| G1b | Synced out-of-domain user with no Exchange recipient: protection rules not applied by the cloud-user modules | done, merged adfb2a89 |
| G2 | M365 Groups gate: blank identity and NotFound proceed unchecked; remove checks a string and deletes an id | done, merged adfb2a89 |
| G3 | Account Lockout: cheap refusals after directory work; `Executed` means "asked to execute" | done, merged 27f53db7 |
| A1 | `TicketNumberInput.razor` | done, merged 4a2d01d2 |
| A2 | `AuthorizationCheck.razor` | done, merged 4a2d01d2 |
| A3 | `"GroupPolicy"` authorization policy | done, merged 4a2d01d2 |
| A4 | `PermissionType`, `PermissionAction` enums | done, merged 4a2d01d2 |
| A5 | `RoomTypeDefinition`, `CalendarPermissionEntry` | done, merged 4a2d01d2 |
| A6 | `IExoRecipientCommands`, `PooledExoCommands` | done, merged 4a2d01d2 |
| A7 | `NamedLocationsService.GetByIdAsync` | done, merged 4a2d01d2 |
| A8 | `BulkJobProcessorRegistry.IsRegistered` | done, merged 4a2d01d2 |
| A9 | `BulkJobService.IsStalled` | done, merged 4a2d01d2 |
| A10 | `AuthorizationGroupInventory.GetConsultedSids` | done, merged 4a2d01d2 |
| A11 | `BulkJobService.GetRecentJobsBySubmitter` | done, merged 4a2d01d2 |
| A12 | `ProtectedPrincipalService.MatchesDnToProtectedGroup` | done, merged 4a2d01d2 |
| A13 | `ProtectedPrincipalService.ResolveDirectoryPrincipalAsync` | done, merged 4a2d01d2 |
| A14 | `ADDirectorySearchService.SearchUsers` | done, merged 4a2d01d2 |
| A15 | `MigrationReportStore.DeleteAll` | done, merged 4a2d01d2 |
| A16 | `ModuleAdminService.GetUnusableGrants` | done, merged 4a2d01d2 |
| A17 | `ModuleAdminService.IsModuleAdminForAny` | done, merged 4a2d01d2 |
| A18 | `AdminPageDirtyState.ClearSection` | done, merged 4a2d01d2 |
| A19 | `ModuleAdminRepository.GetForModule` | done, merged 4a2d01d2 |
| A20 | `SectionAccessService.GetSectionAccess` | done, merged 4a2d01d2 |
| A21 | `LicensingUpdatesService.ParseCsv` | done, merged 4a2d01d2 |
| A22 | `AttributeEditorRepository.TryReadAllowlist` | done, merged 4a2d01d2 |
| A23 | `ADAttributeEditorService.PreviewAsync` | done, merged 4a2d01d2 |
| A24 | `AuditFirstMerge.Merge` | done, merged 4a2d01d2 |
| A25 | `PermissionValidator.IsUserExcludedAsync` | declined by the agent, accepted by the supervisor, owner may overturn - the validator change-token reload tests (`PermissionValidatorTests`, subject stays) can only be driven through it; `ValidateTargetMailboxAsync` polls the watcher inside its first call. Tried again 2026-12-02 on the owner's go of 2026-11-13 and stopped: the public path spends the change watcher's first poll inside the first validation (the validator initialises twice per call), so "a change made before the first poll is seen" cannot be driven through it without changing the validator's polling - not worth doing to a fail-closed validator to delete a test seam |
| A26 | `ADAttributeEditorService.IsAllowlistCorrupt` | done, merged 4a2d01d2 |
| A27 | `AdSiteSubnetMap.FindSite` | done, merged 4a2d01d2 |
| A28 | `IActivityHandle.AsProgress` | done, merged 4a2d01d2 |
| A29 | Test-seeding seams (five) | declined - deliberate test seam |
| A30 | `Comms10kService._config` | done, merged 4a2d01d2 |
| A31 | `EmergencyDisableService._env` | done, merged 4a2d01d2 |
| A32 | `GroupManagementService._moduleConfig` | done, merged 4a2d01d2 |
| A33 | `M365GroupManagementService._audit`, `_operationTrace` | done, merged 4a2d01d2 |
| A34 | `ProtectedPrincipalService._env` | done, merged 4a2d01d2 |
| A35 | `RiskyUsersService._logger` | done, merged 4a2d01d2 |
| A36 | `ServiceHealthService._logger` | done, merged 4a2d01d2 |
| A37 | `ADAttributeEditor.razor` unused `OperationTrace` inject | done, merged 4a2d01d2 |
| A38 | `AdminEventLog.razor` unused `Config` inject | done, merged 4a2d01d2 |
| A39 | `Home.razor` unused `AuthorizationService`, `Navigation` injects | done, merged 4a2d01d2 |
| A40 | Legacy appsettings fallback keys (eight) | pending owner check of deployed appsettings |
| A41 | `deploy.ps1 -HybridEndpoint` | done, merged 27f53db7 |
| A42 | Unread PowerShell function parameters | done, merged 4a2d01d2 |
| A43 | `ModulePermission.Name` | declined by the agent, accepted by the supervisor, owner may overturn - `ModuleCatalogTests` guard reads it (a description must not restate the permission name, `docs/AdminModuleSpec.md` Permission Model); removing it weakens a test whose subject stays |
| A44 | `ConfigFieldType.AdUser` | done, merged 4a2d01d2 |
| A45 | Route `/message-trace` | declined by the agent, accepted by the supervisor, owner may overturn - a route an administrator can still reach by bookmark or typed address; `docs/MessageTracePermissionSplit-Plan.md` (in progress) and `ModuleCatalogTests.cs:799` treat it as the legacy alias |
| A46 | `tools/test-plan-bulk-csv.md` | done, merged 4a2d01d2 |
| B1 | Ticket box and its gate | partly done, merged be63ea1c - not moved: the Comms-10k box; the presence-only service checks (Account Lockout, Emergency Disable, Message Trace report download, Migration create, Conference Rooms job row); the per-module `ValidateTickets` policy (BitLocker Recovery, Cloud Password Reset). Differences in `.agents/review/ticket-copies-survey.md` |
| B2 | Audit rows: refusal shape and result values | partly done, merged 6a758c88 - moved: the 14 hand-built refusal dictionaries that were already the builder's exact fields. Not moved: the 10 that differ (Admin Bulk Jobs, Event Log undo, Group Management x3, AD Attribute Editor no-change row and undo, Conference Rooms `WithRefusal`, Migration x2), which wait on owner question 2; result values, the unwritten-row report and the exception guards are untouched. Differences in `.agents/review/refusal-rows-survey.md`. REFUSAL SHAPE DONE, merged 65e99fbc (2026-12-03, on the owner's go of 2026-11-13): the nine hand-built refusal rows are on the builder (`SelfGrantRefusalRecord.WithRefusalFields` added; the tripwire's allowed list is empty; AD Attribute Editor's no-change row is not a refusal and stays); two rows changed field order only (the Event Log undo's, Migration's ticket refusal). Result values and the unwritten-row report: still untouched |
| B3 | Protected-principal check for a cloud (Graph) user | done, merged adfb2a89 |
| B4 | Authorization of a queued job when it runs | done, merged 5896bae9 |
| B5 | Admin and user notifications | partly done, merged 27f53db7 (Migration and Out of Office on the row-shaped call) - not moved at 6a758c88: the seven permission callers (Mailbox Permissions x3, Calendar Permissions x3, `PermissionChangeNotifier`). The row-shaped call cannot send their mail unchanged: subject `[Exchange Admin] ...` becomes `[Admin] ...` and the heading "Permission Change Notification" becomes the action name. The mailbox-shaped overload stays until the owner rules on that. DONE, merged 5c3f21b2 with repairs aaebf99c (2026-12-03, on the owner's go of 2026-11-13): the seven callers are on the row-shaped call, the overload is deleted, a tripwire keeps it gone; an outcome not known is mailed NOT CONFIRMED; the Send As follow-up mail keeps its own `[Exchange Admin] FOLLOW-UP` subject (not one of the seven) |
| B6 | Operation trace scopes | open |
| B7 | Graph client and secret setup | partly done, merged 8acbc251 - moved onto `GraphClientFactory`: MFA Reset, Risky Users, Intune Devices, Emergency Disable, Named Locations, M365 Group Management, Service Health; each keeps its own refusal wording (one word added in Service Health). Not moved: Cloud Password Reset (keeps its client five minutes, own vault-read test seam and log lines), the True Last Logon cloud half and Defender for Endpoint Devices (another client type, base URL and HTTP client), the protected-principal Graph SID source (another setting, read fail-closed, client kept and dropped on an authorisation failure). Differences in `.agents/review/graph-setup-survey.md` |
| B8 | PSCredential from a vault secret | done, merged 8acbc251 - all thirteen builders on `VaultCredential.ToPSCredential`, with BitLocker Recovery's blank-domain rule; `DelineaService.Keep` is not a copy (it stores the raw name). Survey in `.agents/review/pscredential-survey.md` |
| B9 | Importing the ActiveDirectory module | done merged 65faf7e5 - all eleven hand-written imports of the ActiveDirectory module call `ActiveDirectoryModuleImport`; the nine identical runspace factories and the sixteen inline default runspaces go through `DirectorySessionPool.DefaultRunspace`. Not consolidated, each differs: the three factories that load the module in the session state (directory search, BitLocker Recovery, `PowerShellDirectoryCommands`), Conference Rooms' factory (it opens the runspace; it builds through the shared piece), and the imports of other modules (DhcpServer, ExchangeOnlineManagement). Six of the moved imports have no executed test of their own. Survey in `.agents/review/runspace-survey.md` |
| B10 | Bulk upload limits, CSV reading, results | partly done merged 65faf7e5 - moved: the reader and the capped read loop Mailbox Permissions and Calendar Permissions each held, onto `BulkCsvRowLimit.ReadRowsAsync`; cap, check point, message and counts unchanged. Not moved: Migration eligibility (no row cap), Licensing Updates (no header, bad data tolerated, by index, no cap), Conference Rooms x2 (no cap, skipped rows reported), Comms-10k (no cap by design, raw text kept), the pasted-list parser (another cap rule), and the upload size caps (four values at eight call sites). Differences in `.agents/review/bulk-csv-survey.md` |
| B11 | Module config defaults written twice | partly done merged 903adf6a - moved: fifteen reads whose fallback equalled the catalog default now take it from `ModuleCatalog.DefaultValue` (Account Lockout throttle and sweep limit, BitLocker and Intune search limits, Risky Users ceiling, Defender ceiling and discovery switch, Licensing allowed types, Migration endpoint, quota and two domains, usage telemetry, self-grant, Exchange Online certificate subject, Cloud Password Reset employee-ID fill). Not moved: the `ValidateTickets` read (serves any module id; no literal held) and Conference Rooms `RestrictedMailTip` and `ExecMailTip`, whose built-in text differs from the catalog default of blank - an owner decision; a stored blank mail tip reads as blank although the field says blank uses the built-in text (finding, unfixed). Survey: `.agents/review/config-defaults-survey.md` |
| B12 | Typed date and time and its zone | partly done merged e664c1a0 - moved: the five places that show a stored time on the server clock to the minute (Bulk Jobs, Conference Rooms, BitLocker Recovery table and CSV, Message Trace reports list, Event Log rotation warning) onto `ServerLocalTime.ToMinute`; text unchanged. Not moved: the zone readers - Out of Office refuses a schedule when the browser zone cannot be resolved, Recipient Lookup falls back to UTC, Migration reads a typed time in the server zone, Conference Rooms validates a picked id; one failure rule for all is an owner decision. Not moved, format or absent-text differs: Defender, Intune and Risky Users (dash for no time), Comms-10k, True Last Logon and the Event Log rows (seconds), Service Health and Account Lockout (culture format), the date-only cells, and the verify-metadata times (row 3.15). Survey: `.agents/review/timezone-survey.md`. |
| B13 | Looking up a Graph user by UPN, and the OData literal escaper | partly done merged 903adf6a - moved: Defender and Intune onto `ODataLiteral.String` (value-only), requests unchanged, two private copies deleted. Not moved: the builders that percent-encode the whole filter (Risky Users, M365 group search and address lookup, the sign-in queries), which wait on the dev check of row 3.13; and every Graph user lookup - no two handle not found or failure the same way. Weaker or unescaped builders listed, unfixed. Survey: `.agents/review/graph-lookup-survey.md` |
| B14 | Confirm before write | surveyed, nothing moved merged 32879c7e - twenty-two confirm steps on nineteen pages; no group reaches three pages with the same markup and rule. Identical pairs only: the on-premises mailbox warning (Calendar and Mailbox Permissions) and the Delete in the form row (M365 Groups and Named Locations). The two typed confirmations differ in the rule (Account Lockout: the exact phrase; Intune: the device name, trimmed, any case), an owner decision. Survey: `.agents/review/ui-confirm-survey.md` |
| B15 | Result banners, errors and "No change" | partly done merged 32879c7e - moved: the dismissible success-or-failure banner of AD Attribute Editor, Emergency Disable, Licensing Updates and Account Lockout Remediation onto `ResultBanner`; the HTML each page draws is unchanged, white space included. Not moved, each differs: MFA Reset (same element, eight more spaces of white space inside it and a row around it), DHCP and Named Locations (the close button can be disabled; two pages) and M365 Groups (a second flag in that rule), Calendar and Mailbox Permissions and Blocked Senders (label, detail line, `role`; white space differs on the third), Admin Settings, Module Config, Exchange Online Config and Migration (`fade show`, a third colour, a detail line), Group Management and Self-Service Groups (a spacing class), and the rest, one page each. The one-line banners (one element, one text) stay: a component call is as long as the element. The "No change" wordings differ module by module and stay. Survey: `.agents/review/ui-banner-survey.md` |
| B16 | Identity entry | surveyed, nothing moved merged 32879c7e - twelve raw-box entries on eleven pages; no two pages are identical (placeholder, input type, button word and class, busy rule, layout), and they accept different forms. Moving one onto a picker would add a search list the page does not have. Survey: `.agents/review/ui-identity-survey.md` |
| B17 | Verify metadata held beside the catalog | partly done merged 32879c7e - moved: the time of a Verify report, written six times on Admin Settings and Module Config, onto `VerifyReport.LocalTime`; and the "Last verified ..." line for a stored Verify, built three times with two copies of its time reader, onto `VerifyLastEntry.Summary`; text unchanged. The verified-settings table's separator (owner go 2026-11-13, item 13): its two separator characters are no longer written in the table - each setting reads its field's `ListSeparator` from the catalog (`ModuleCatalog.ListSeparator`), and what Verify splits, reports and stores is unchanged; the table keeps its rule, reach and last-entry flags, which the catalog does not hold. Not moved: the three summary methods (their first branches differ), the badge tips (different sentences per store), the badge element (three one-line copies) and the Verify bar markup (four copies on two pages). Survey: `.agents/review/ui-verify-metadata-survey.md` |
| S1 | History comments | open |
| S2 | Defensive code | open |
| S3 | Over-engineering | open |
| S4 | Size and sprawl (logic in pages) | open |
| S5 | Sibling inconsistency | open |
| S6 | Correctness smells | open |
| S7 | Hallucination residue | open |
| S8 | Tests that cannot fail (source scans) | open |
| S9 | Implementation pins (ClickGate line keys) | done, merged 9b45441e (2.1 re-key 5ed428ed, 2.2 un-squash eac6cad0, 2.3 playbook c9057c09) |
| S10 | PowerShell | open |
| S11 | Docs and process | open |
| S12 | User-facing text | open |
| S13 | Version noise | open |
| S5-ldap | LDAP filter escaper: four copies of one behaviour | done merged e664c1a0 - the three copies in AD Attribute Editor, BitLocker and Self-Service Groups deleted, every caller on `ProtectedPrincipalService.EscapeLdapFilter`; none left. Survey, with the filters built without the escaper: `.agents/review/ldap-escape-survey.md`. |
| D1 | Re-check before write: the last ask does not cover everything the write was allowed on | partly - merged 3cdb1f88 (app 2.37.33, 2026-12-01) from branch `fix/recheck-before-write-b`: one shared re-check (`WritePermission` / `TargetProtection` / `WriteAuthority`, `Services/AuthorizationRecheck.cs`) asks policies, module extras and the protected target's servicer grant afresh as one bounded, revocation-aware call; an unreadable authorization store is told apart from a denial; refusal rows carry `refusedAt`, `mutationAttempted`, `foundAtRecheck`; Graph writes send with the token taken before the ask. On it: Blocked Senders, MFA Reset, Risky Users, Intune Devices, AD Attribute Editor and its Event Log undo. Recipe: `docs/AdminModuleDeveloperGuide.md`, "Bringing a write to the rule". Every other mutating module open (`.agents/review/recheck-survey-2026-11-17.md`). DONE 2026-12-03 - batch 2 brought every write the survey lists to the rule, family by family, each merged with its own blind review and repairs (the list of modules is in the developer guide; the merges and reviews are in `.agents/state.md` and `.agents/review/reviewer-comparison.md`): the last were Conference Rooms (ed7aa620, repairs 42bad12a), Emergency Disable (2e98398a, repairs 04924890), the three admin pages (87bdab26, repairs a9e0758a) and the job controls of Admin Bulk Jobs and Comms-10k (65e99fbc). The rows a queued job writes after its submission are outside the rule by the owner's decision. |

## 9. Versions

Base app version bumps once per slice that changes shared behaviour (0.1-0.3, 3.x, 4.1); module patch bumps for each
module whose behaviour or page changes; pure deletions and formatting bump nothing. Stated per slice in its hand-back.

## 10. Not in this plan

Merging the 79 result types; rewriting the runspace factories beyond identical ones; mass-stripping finding IDs from
comments; the picker's fail-soft search; anything the two reports call sound. Both models advised against them as
churn without gain.
