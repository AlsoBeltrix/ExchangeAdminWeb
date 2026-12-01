# Delegate Settings: one page to see and change who can act for a mailbox, and what a person can act on

Status: Draft - awaiting owner approval
Owner: Michael
Requested: 2026-12-01 (verbatim in section 1)
Last verified against code: `7e84a0ab` / 2026-12-01 (app 2.37.31). Every statement about existing code in sections 6
to 8 was read at that commit; nothing was run against Exchange, the directory, Graph or IIS (this host is production).
Authority: subordinate to `docs/ProjectConstitution.md` and `AGENTS.md`. Standing rules that bind it are listed in
section 3.3 with their decision dates.
Module name: `DelegateSettings`, shown as "Delegate Settings", at `/delegate-settings`. It is the owner's own phrase
("managing delegate settings"), it lists directly above Delegation Report in the Exchange section of the sidebar
(lists are alphabetical by display name), and nothing in the repo's naming suggests a better one. "Mailbox
Delegation" was considered and dropped: it reads as a second Delegation Report and hides that the page also changes
things.

## Exec summary

**What it is.** A new page, Delegate Settings, for the support staff who look after other people's mailboxes. It
works on any mailbox - a person, a shared mailbox, a room - in Exchange Online and on the on-premises servers alike.
Nothing in it is specific to executives. The Mailbox Permissions, Calendar and Delegation Report pages stay.

**What the support person sees and does.**

- *Who can act for this mailbox.* They type a mailbox and get one list of everyone with access to it: each person's
  level on the Calendar, Inbox, Tasks, Contacts and Notes; whether they are an Outlook delegate who receives the
  meeting requests; whether they see private items; and who holds Send on Behalf, Full Access and Send As. Each line
  can be changed or removed. "Add a delegate" sets a person up in one go, and "Remove this person" takes away
  everything listed for them. Every change needs a ticket number. Each part of a change is reported on its own, so a
  half-done change is never shown as done.
- *What this person can act on.* They type a person and get a quick answer, usually within seconds: the mailboxes
  that person holds Send As or Send on Behalf on. Exchange cannot answer that question for Full Access or folder
  access without asking every mailbox one at a time, so for those the support person names the mailboxes to check
  (for example the executives an assistant supports) and gets the answer for each, a few seconds per mailbox. Each
  result opens that mailbox's list, where it can be changed. Two limits, said on the page: access a person has only
  through a group they belong to is not shown as theirs, and Send As that exists only on the on-premises side shows
  only when the mailbox is named.

**Protected people.** A protected mailbox is refused for every change, unless the support person is in the group
you name for this module as allowed to service protected people - the breakout the other modules already have, with
its own group list here. The person being given access is not checked: a protected person can be made someone's
delegate. Looking is not restricted, and every look is recorded.

**Who may use it.** Four group lists, all empty until you fill them, so nobody can do anything on day one: who may
look; who may change delegate settings; who may also give or remove Full Access and Send As; who may do those things
on protected mailboxes. Each list covers on-premises and cloud together. The module ships switched off.

**Rules it inherits from Mailbox Permissions.** Nobody can give access to themselves or to a group they are in
(the same on/off setting; the calendar's Default and Anonymous entries are exempt, as you ruled). Every change is
recorded and mails the administrators, the person given access and the mailbox owner. A change whose result could
not be confirmed is reported as unconfirmed and mails the administrators only.

**What you get.** One place to see and fix who acts for whom, instead of Outlook on the executive's own machine
plus three pages.

**What it costs.** Eleven slices, each built, reviewed and merged on its own. The first is read-only. One early
slice changes the code behind Mailbox Permissions and Calendar so the new page can use it instead of copying it. The
last feeds the Delegation Report from the same reader the new page uses; what that page shows does not change.

**Biggest risk.** That early slice touches working code behind two pages people use every day. It must leave both
behaving exactly as before, proven by their existing tests, before anything new is built on it.

**What it puts where.** Nothing new on the web server's disks: its settings and group lists are rows in the existing
settings database and its records go to the existing audit log. In the vault: an on-premises Exchange account for
this module (it may be the record Mailbox Permissions uses, entered again). Decisions 2 and 3 would each need one
more thing from you, named there. The module creates nothing in the directory by itself; it changes only the
permissions and settings it is asked to change.

**Decisions I need from you** (my recommendation first in each):

1. *How far "what this person can act on" goes.* Recommended: as described above - a quick answer for Send As and
   Send on Behalf, and a check of the mailboxes the support person names for everything else. Alternative: a
   background sweep of every mailbox in the organisation for one person. It would find everything, could take
   hours, and is the kind of whole-directory sweep your rule of 2026-09-22 forbids, so it would need you to make an
   exception.
2. *"Who gets the meeting requests" on a cloud mailbox* (delegates only, delegates and the owner, or delegates with
   an information copy to the owner). The Exchange commands the app uses cannot show or change this choice.
   Microsoft offers it only through Microsoft Graph, which needs an app registration allowed to read and change
   mailbox settings on every mailbox (MailboxSettings.ReadWrite), with its secret in the vault. Recommended: yes, as
   its own slice. Without it the page shows and changes everything else, and this one choice stays in Outlook.
3. *The Outlook-only options on a mailbox that still lives on-premises.* Three things cannot be read or set by
   Exchange's on-premises commands at all: being a delegate who receives the meeting requests, seeing private items,
   and who gets the meeting requests. They can be reached only through Exchange Web Services, which needs the
   module's on-premises account to be allowed to act as any mailbox (the ApplicationImpersonation role) and the
   address of that service as a setting. Your rule is that on-premises must work, so recommended: build it, as the
   last feature slice. Alternative: for on-premises mailboxes the page does folder levels, Send on Behalf, Full
   Access and Send As, and says plainly that those three are set in Outlook.

**What this plan assumes about Exchange.** These come from Microsoft's documentation, or from my own reading where
it is silent - not from you and not from anything observed in this environment. Correct any that is wrong before it
is built on.

- A. It assumes no single question tells what Full Access or folder access one person holds across all mailboxes,
  on either side. Decision 1 rests on this.
- B. It assumes Send on Behalf is written where the mailbox lives: in Exchange Online for a cloud mailbox,
  on-premises for an on-premises mailbox, from where the directory sync carries it to the cloud. For a cloud mailbox
  with a synced account it assumes the on-premises directory learns of it only if your directory sync writes it back
  (the "Exchange hybrid" option); if it does not, a delegate whose own mailbox is still on-premises cannot send on
  behalf until it is added there too. The module writes the one side, shows what both sides hold, and does not write
  the other side itself.
- C. It assumes that in Exchange Online the app can see who is a meeting-request delegate and who sees private
  items, and can set either only while that person's Calendar level is Editor. The page offers those two options
  only then.
- D. It assumes folder access between a mailbox on one side and a person on the other behaves for this module as it
  does for you today. Microsoft documents it as "not fully supported". The module makes the change and says nothing
  about it, as Calendar does now.
- E. Decisions 2 and 3 rest on Microsoft's statements that those options cannot be reached with the Exchange
  commands: the meeting-request choice on neither side, the other two not on-premises.
- F. The speeds above are estimates, not measurements: one mailbox's list in about 5 to 20 seconds in the cloud and
  somewhat longer on-premises.

**Not included.** Folders other than those five, and sub-folders. CSV or bulk changes (Mailbox Permissions and
Calendar keep theirs). Who approves the bookings of a room (that stays with Conference Rooms).

**Approving this authorises:** the slices in section 7, in order, each on its own branch with the usual gates and a
blind review, merged to master, not pushed and not deployed; the four group lists and the inherited rules above; and
decisions 1 to 3 as recommended unless you say otherwise. Slice 9 is built only if decision 2 is yes and slice 10
only if decision 3 is yes. It does not authorise a whole-organisation sweep.

## 1. Goal

The owner's request, 2026-12-01, verbatim:

> we also need to plan a new module specifically for managing delegate settings. this will allow white glove support
> to modify executive resources, set up delegates, view and edit mailbox, calendar, and other delegate permissions
> for a user, etc. this will protect protected principals (as targets, not as users being granted access to other
> users' data) but have the permission breakout for users who can use it to modify protected principals' mailboxes.

His answers to three clarifying questions the same day, verbatim:

1. Asked what "executive resources" covers: "why do you need to know that? the module works for all resources. the
   only reason we care about what's an exec is because of who requested this module and who protected principals
   are. is there confusion about that?"
2. Asked whether this list of delegate settings is right and what "etc." adds - Outlook-style delegates (who is a
   delegate, their level on each folder: Calendar, Inbox, Tasks, Contacts, Notes; whether they see private items;
   whether meeting requests go to the delegate); Send on Behalf; Full Access and Send As (also in Mailbox
   Permissions today); calendar sharing permissions (also in Calendar Permissions today): "that looks right."
3. Asked which direction "for a user" means - everyone who has access to this person's mailbox, and/or everything
   one assistant has access to across other people's mailboxes: "yes both ways".

Read as: the module works on any mailbox or resource; nothing is specific to executives. Executives matter only as
the people who asked for it and as the protected principals.

## 2. Scope and non-goals

In scope: one module, one page, two views (section 3), on mailboxes in Exchange Online and on-premises Exchange,
discovered per mailbox at run time.

Non-goals. Anything a builder proposes later that is not traceable to section 1 lands here or is cut.

- No change to what the Mailbox Permissions, Calendar Permissions or Delegation Report pages show or do. Slice 2
  changes code behind the first two and slice 11 the read behind the third; each is behaviour-neutral for them.
- No folders beyond Calendar, Inbox, Tasks, Contacts and Notes. No sub-folders, no secondary calendars, no Journal.
- No CSV upload, no bulk job, no "apply to many mailboxes" action. A change is one mailbox at a time.
- No whole-organisation sweep (decision 1; `.agents/decisions.md` 2026-09-22 "No tooling enumerates the directory").
- No room booking delegates (`ResourceDelegates` and the other booking rules): Conference Rooms sets those as part
  of a room type.
- No separate on-premises permission. One permission covers both sides (`.agents/decisions.md` 2026-12-01).
- No protected-principal check on the person being given access (the request, and the standing rule).
- No following of group membership in "what this person can act on": direct entries only.
- No Send on Behalf write on the side the mailbox does not live on (assumption B; appendix B, P10).
- No warning or notice built on a premise about how Exchange behaves that the owner has not confirmed
  (`.agents/decisions.md` 2026-12-01, the lesson of the withdrawn Migration listing).
- No ServiceNow validation or writeback beyond what the shared ticket gate already does.
- No use of Exchange Web Services against Exchange Online (Microsoft is disabling it there; appendix A, D15).

## 3. What the page shows and does; proposals; acceptance criteria

### 3.1 Direction 1 - who can act for this mailbox

The support person types or picks a mailbox (the shared recipient box) and presses Show. The page resolves the name
to one mailbox as Exchange names it, reads where it lives, and shows:

- A header: the mailbox's display name and primary address, its kind (user, shared, room, equipment), and where it
  lives (Exchange Online; Exchange Online with an on-premises account; on-premises).
- One table per kind of access. A section is rows, or "None", or "Could not be read: <reason>". "None" is shown only
  when the read answered; a failed read is never "none" (the Delegation Report's A18 rule).

| Section | Columns | Change controls (holders of the permission named in 3.3) |
|---|---|---|
| Folder access | Person or group; level on Calendar, Inbox, Tasks, Contacts, Notes | Set level per folder; Remove from a folder |
| Outlook delegate options | Per person with a Calendar entry: receives meeting requests; sees private items | Two tick boxes, offered only while the Calendar level is Editor |
| Meeting requests go to | One mailbox-wide choice (decision 2 for cloud, decision 3 for on-premises) | A three-way choice |
| Send on Behalf | Person or group; for a synced mailbox, what each side lists | Add, Remove |
| Full Access | Person or group; inherited or not | Add (with auto-mapping), Remove |
| Send As | Person or group; which side holds the entry, as the Send As engine reads it | Add, Remove |

- "Add a delegate": pick a person; choose a level per folder (preset as Outlook presets them: Calendar and Tasks
  Editor, the rest None); tick or untick "receives meeting requests", "sees private items" and "Send on Behalf";
  enter the ticket; confirm. The parts are written one after another and each part's outcome is listed.
- "Remove this person": lists every entry the page shows for that person on this mailbox, asks for the ticket and a
  confirmation, removes each in turn and lists each outcome. Parts the operator's permissions do not cover are
  listed as left in place.
- The built-in `Default` and `Anonymous` entries are shown on every folder. They can be changed on the Calendar
  only, where the owner's rulings of 2026-12-01 cover them; on the other four folders they are read-only here.
- For a mailbox on-premises, the Outlook delegate options and the meeting-request choice read "Cannot be read for an
  on-premises mailbox here; set in Outlook" unless slice 10 is built. Never shown as "not a delegate".

Speed (estimates, to be measured on dev, check V9): about ten read commands on one pooled Exchange Online
connection, 5 to 20 seconds; on-premises each lookup opens a remote session first (at most two at a time app-wide),
10 to 40 seconds. Progress shows in the global status bar and the lookup can be cancelled between commands.

### 3.2 Direction 2 - what this person can act on

The support person types or picks a person or group and presses Show.

Quick answer (each line below is one question about the one named person):

| Kind | Exchange Online | On-premises |
|---|---|---|
| Send As | One query by trustee, seconds to a minute or two | No such query exists; not covered by the quick answer |
| Send on Behalf | Two filtered queries (mailboxes; mail users), seconds | Two filtered queries (mailboxes; remote mailboxes), seconds plus the session |
| Full Access | No such query exists | No such query exists |
| Folder access, delegate options | No such query exists | No such query exists |

The page states under the quick answer, in one sentence, what it does not cover.

Named-mailbox check: the support person pastes up to 25 mailboxes; the page asks each named mailbox what the person
holds there (Full Access, Send As on the side the mailbox lives on, Send on Behalf, the five folders, delegate
options where readable), lists results as each mailbox finishes, shows progress, and can be cancelled. A mailbox
that cannot be read is listed as such and does not stop the rest. Estimate 3 to 10 seconds per mailbox.

Every result row links to that mailbox's direction 1 list. Nothing is changed from direction 2.

Not delivered, said plainly on the page: a complete answer for Full Access and folder access without naming the
mailboxes; access held only through a group; Send As entries that exist only on-premises, unless the mailbox is
named.

### 3.3 Proposals

| Topic | Proposal | Authority |
|---|---|---|
| Enablement | `EnabledByDefault = false` | Constitution, Module System; Guide, Descriptor Rules |
| Dependency | `DependsOn = "ExchangeOnline"` | Guide: Exchange-backed modules declare it |
| Main permission | `DelegateSettings`, shown as "View", fail-closed: open the page and both views | Guide |
| Granular | `DelegateSettingsEdit` ("Change delegate settings"), fail-closed: folder levels, delegate options, the meeting-request choice, Send on Behalf, Add a delegate, Remove this person | Guide |
| Granular | `DelegateSettingsMailboxRights` ("Full Access and Send As"), fail-closed: those two rights | Blast radius: these open the whole mailbox or let someone send as it, and Mailbox Permissions holds them behind its own group list today |
| Protected breakout | The existing servicer grant: section-access key `ProtectedServicer:DelegateSettings`, shown on the module's Access tab once the module id joins the servicer list in `Components/Pages/ModuleConfig.razor`. Empty means no bypass. A servicer still needs Edit or MailboxRights for the change itself. It is not a `ModulePermission` and is not in the descriptor (appendix C, item 2) | `Services/ProtectedPrincipalServicerService.cs` |
| On-premises | No on-premises permission. Where the mailbox lives decides only which side is written | `.agents/decisions.md` 2026-12-01, 2026-11-12 |
| Ticket | Required for every change (shared `TicketBox` and `TicketGate.CheckAsync`). Not asked for a look-up | Guide, Ticket Handling |
| Protected principals | The TARGET mailbox of every change goes through `PermissionValidator.ValidateTargetMailboxAsync(target, user, "DelegateSettings")`: protected and unserviced refuses and is audited; check failed refuses; serviced proceeds with the note in the audit row's `extra`. The grantee is never put to the check. Reads are not gated | Constitution, Protected Principals; the request |
| Prevent Self-Grant | The same rule and the same switch as Mailbox Permissions (`PermissionValidator.ValidateSelfGrantAsync`, and `ValidateCalendarSelfGrantAsync` for a Calendar entry): every grant and every level change, of every kind this module writes; not for removals. `Default` and `Anonymous` on the Calendar are handled as Calendar Permissions handles them when the slice is built (appendix C, item 6) | brief; `.agents/decisions.md` 2026-12-01 |
| Notifications | Administrators on every change that was sent (the dictionary-shaped `SendAdminNotificationAsync`); the grantee and the mailbox owner on every applied change (`SendUserNotificationAsync`, `SendOwnerNotificationAsync`, under the app's existing user-notification switch); administrators only, marked unconfirmed, when the outcome is unknown (`PermissionChangeNotifier`). Look-ups audit and do not mail (non-alerting, like Delegation Report) | Constitution, Notifications; `.agents/decisions.md` 2026-10-27, 2026-06-30 |
| Config fields | `DelineaSecretId` (on-premises Exchange account, optional: unset refuses on-premises mailboxes and leaves cloud working); `GraphDelineaSecretId` (decision 2 only, optional); `OnPremEwsUrl` (decision 3 only, optional) | section 6.5 |
| Audit | Category `DelegateSettings`; actions in section 6.6 | Guide, Auditing; `.agents/decisions.md` 2026-09-10 |

### 3.4 Acceptance criteria

- AC1: The module is off after install. Switched on with no groups set, nobody can open the page, by menu or by
  direct address.
- AC2: A View holder types any mailbox - cloud-only, cloud with a synced account, on-premises - and gets the
  sections of 3.1, each as rows, "None", or "Could not be read" with the reason, with where the mailbox lives.
- AC3: A View holder with no other permission sees no change control, and a change invoked without one is refused
  and recorded.
- AC4: An Edit holder sets, changes and removes a person's level on each of the five folders, on a cloud mailbox
  and on an on-premises one, with a ticket; the page says what was written; an audit row exists; the administrators
  are mailed; the grantee and the owner are mailed for an applied change.
- AC5: A change to a protected mailbox is refused, recorded as denied, and writes nothing. The same change by a
  member of the module's servicer group goes through and its record names the group and the rules it overrode.
  A protected person as the grantee changes nothing.
- AC6: With Prevent Self-Grant on, a grant to the operator or to a group holding them is refused and recorded; the
  Calendar's `Default` and `Anonymous` follow Calendar Permissions' handling; `Default` and `Anonymous` on the other
  four folders offer no change control.
- AC7: An operator who loses the permission the change needs (or the servicer grant it rested on, or the module
  itself) after opening the form is refused at the write and nothing is written. In a multi-part change the check is
  asked before each part.
- AC8: On a cloud mailbox an Edit holder ticks and unticks "receives meeting requests" and "sees private items" for
  a person whose Calendar level is Editor; for anyone else the boxes are not offered and say why; lowering such a
  person below Editor turns both off first and says so.
- AC9: Send on Behalf is added and removed on the side the mailbox lives on without disturbing the other entries;
  for a synced mailbox the page shows what each side lists.
- AC10: Full Access and Send As need MailboxRights and behave as they do on Mailbox Permissions, including Send As
  on both sides of a synced mailbox and the report of a side that is owed.
- AC11: "Add a delegate" and "Remove this person" list each part's outcome; a run with any part failed or unknown is
  not reported as a success; the people affected get one mail each, not one per part.
- AC12: A write whose answer was lost is reported as "could not be confirmed", filed Undetermined, mails the
  administrators only, and tells the operator to check before trying again. A write that was never sent says
  nothing was written.
- AC13: For a named person the quick answer lists Send As (Exchange Online) and Send on Behalf (both sides), says of
  each source whether it could be read, and says what it does not cover.
- AC14: The named-mailbox check takes at most 25 mailboxes, reports each on its own, survives one failing, can be
  cancelled, and sends no command that lists mailboxes it was not given.
- AC15 (decision 2): on a cloud mailbox the meeting-request choice is shown and can be changed; with no Graph secret
  the row says it is not available and why, and everything else works.
- AC16 (decision 3): on an on-premises mailbox the three Outlook-only options are shown and can be changed; without
  slice 10 they read as not readable here and nothing is offered.
- AC17: Everything on-premises runs under this module's own vault secret. With none set an on-premises mailbox is
  refused with the reason and cloud mailboxes are unaffected. No other module's secret is read on its behalf.
- AC18: Mailbox Permissions, Calendar Permissions and Delegation Report behave as before; their existing test
  suites pass unchanged through slices 2 and 11.
- AC19: Each slice changes the page's help and the README section with the behaviour (Known Failure Class 5): the
  page note is at most three short sentences and under 350 characters.

## 4. Failure behavior

| Step / dependency | If it fails | The user sees | System state afterward |
|---|---|---|---|
| Section access or enablement store unreadable | Policies deny (fail-closed) | Access denied | Nothing read or written |
| Authorization re-check before a write: missing, throws, or no answer in 30 s | Refused (`AuthorizationRecheck`) | "Authorization could not be re-checked. Nothing was written." | Nothing written; refusal audited |
| Ticket gate refuses | Refused before the target is looked up | The gate's wording | Nothing written; refusal audited with `RefusalExtra` |
| Protection rules, directory or Exchange cannot say which mailbox this is | Refused (fail-closed) | The validator's refusal | Nothing written; denial audited |
| Mailbox is protected, operator is not a servicer | Refused | "...is protected and cannot be modified through this interface." | Nothing written; denial audited |
| Directory-read credential unavailable (self-grant check, grantee binding) | Every grant refused (owner ruling 2026-10-26) | The check's own refusal | Nothing written; refusal audited |
| Location read fails, or neither side holds the mailbox | Refused before any write | "Could not determine mailbox location ... Nothing was written." | Nothing written; refusal audited |
| On-premises server, credential or session unavailable | That change refused; cloud mailboxes unaffected | Which of the three is missing | Nothing written |
| Grantee not found, ambiguous, or not bound to one object on the side being written | Refused | Why it could not be bound | Nothing written |
| Exchange refuses the write | Failed | Exchange's reason, naming the part | That part not written; earlier parts of the same change stand and are listed |
| Connection or session dies after the command was sent | Unknown | "Could not be confirmed ... Check before trying again." | Possibly written; filed Undetermined; administrators mailed, marked unconfirmed |
| One part of a multi-part change fails | Remaining parts still run unless the failure was a refusal of the operator (then the run stops) | Per-part list; overall "Partial" | Applied parts stand, each audited |
| Read-back disagrees with the write (engines that read back) | Not a success | What is in place and what was asked | As Exchange holds it |
| Send As written on one side only | Failed, naming the side owed | The engine's existing wording | One side written; follow-up mail to administrators (owner ruling 2026-11-12) |
| Graph secret missing or Graph call fails (decision 2) | That one choice unavailable or failed | Reason; other sections unaffected | Nothing written, or Undetermined on a server error or timeout |
| Exchange Web Services unreachable or impersonation refused (decision 3) | Those three options unavailable or failed | Reason | Nothing written |
| One section's read fails | That section only | "Could not be read: <reason>" | Look-up audited as not fully read |
| Audit write fails after a change | The change's result stands | The result, plus that the record could not be written | Failure logged separately |
| A notification fails | The change's result stands | The result, plus which notice was not sent | Failure logged; a later-step record is written |
| Operator cancels or leaves before the command is sent | Cancelled | "Cancelled ... before the change was sent. Nothing was written." | Nothing written; filed Cancelled |

## 5. Rollback / blast radius

- Off switch: disabling the module in Admin Settings removes the page and denies its policies at once, no restart.
- What a wrong change touches: one mailbox's permissions or delegate settings, of the same kinds Mailbox Permissions
  and Calendar Permissions write today, each recorded with the ticket and the operator. Each is reversible from the
  same page, or from those two pages.
- Slices 1 and 3 to 10 add code only the new module reaches; reverting the slice removes it. No schema change, no
  migration step, nothing stored outside the existing configuration rows (module enablement, access groups, the
  module's settings). A servicer group left in the store after a revert grants nothing (no gate reads it).
- Slice 2 changes the two shared engines; slice 11 changes the Delegation Report's read. If either regresses an
  existing page, that slice is reverted alone; the new module's later slices depend on slice 2 and are reverted
  with it.
- Vault secrets, the Graph app registration (decision 2) and the impersonation role (decision 3) are created by the
  owner and removed by the owner; the app neither creates nor deletes them.

## 6. Design sketch

### 6.1 Reference modules

- The write contract (order of checks, the re-check asked with the connection held, the servicer note, an operation
  trace scope): **Blocked Senders**. It is on the Guide's list of modules brought to the re-check rule.
- One permission for both sides, routed by a location read, with an on-premises credential that says what is
  missing: **Out of Office**.
- Mailbox Permissions and Calendar Permissions are engines this module calls, not pages to copy. The Guide and the
  Spec both say they are not yet on the re-check list and that "a new module follows the rule, not an existing
  page".

### 6.2 What is reused, and what is new

Reused as it stands (read at `7e84a0ab`):

| Need | Existing piece |
|---|---|
| Target check, protection, servicer decision, the mailbox a write is bound to | `PermissionValidator.ValidateTargetMailboxAsync` -> `TargetValidation`, `ValidatedMailbox` |
| Servicer decision and audit note | `ProtectedPrincipalServicerService.Evaluate`, `ProtectedPrincipalServicing.NoteFor` / `Extra` |
| Self-grant | `PermissionValidator.ValidateSelfGrantAsync`, `ValidateCalendarSelfGrantAsync` (the switch is Mailbox Permissions' `PreventSelfGrant`, which the validator already reads for Calendar) |
| Grantee and mailbox bound to one object per side | `BindGranteeOnPremAsync`, `BindGranteeOnBothSidesAsync`, `BindGranteeInForestAsync`, `BindMailboxOnPremAsync`, `BindMailboxOnBothSidesAsync`; in-session `BindValidatedMailbox`, `BindGranteeByName` |
| Where a mailbox lives | `ExchangeServiceBase.GetMailboxLocationAsync(ValidatedMailbox)`, `LocationReadFailure`, `LocationUnknown` |
| Full Access and Send As, both sides, read-back, half-owed follow-up | `MailboxPermissionService.Add/RemoveMailboxPermissionsAsync` and the `...OnPremAsync` pair, `SendAsOnPrem`, `HalfOwed`, `NotifyHalfOwedAsync` |
| Send As holder reading on each side | `MailboxPermissionService.ExchangeOnlineSendAsHolders`, `OnPremSendAsHolders` |
| Folder permission write: Set, Add only on "no entry", lost-answer handling, folder identity from the mailbox's own folder statistics | `CalendarPermissionService.Set/RemoveCalendarPermissionAsync` and the `...OnPremAsync` pair, `CalendarFolderIdentity`, `ExchangeNoChangeWarning` |
| A write whose outcome is unknown; sent or not sent | `ExchangeServiceBase.OutcomeUnknown`, `PermissionWriteSubmission`, `PermissionWriteNotSubmittedException`, `RightOutcome`, `AuditResult.Undetermined` |
| Refusal rows, later-step failures, cancel | `SelfGrantRefusalRecord`, `PermissionChangeFailure` |
| Re-check before the write | `AuthorizationRecheck.RefusalAsync`; `ExchangeServiceBase.RunAsync(... beforeFirstCommand)` |
| Ticket | `TicketBox`, `TicketGate` |
| Mails | `EmailService` (dictionary-shaped admin notice; user and owner notices), `PermissionChangeNotifier` |
| Graph client (decision 2) | `GraphClientFactory.GetClientAsync("DelegateSettings")` |
| Page pieces | `RecipientAutocomplete`, `ResultBanner`, `ModuleVersion`, `IActivityProgress`, `InFlightWorkGuard`, an entry per write control in `ClickGateRegistry` |

Changed in place, behaviour-neutral for today's callers (slice 2):

1. The two engines learn which module is calling. Both are built with their own module id hard-wired
   (`"MailboxPermissions"`, `"CalendarPermissions"`), and that id selects the on-premises vault secret
   (`ExchangeServiceBase.GetModuleCredentialsAsync`). Called as they stand, this module would run on another
   module's secret, which the Constitution forbids. The module id becomes a construction parameter and the new
   module gets its own instances.
2. The folder engine learns which folder. Today it is Calendar only (`GetCalendarFolderName`,
   `OnPremCalendarFolder`). It takes the folder kind (Calendar, Inbox, Tasks, Contacts, Notes; Calendar by default),
   resolves the folder's path from the mailbox's own folder statistics by that kind on either side, and offers only
   the levels valid for it (`AvailabilityOnly` and `LimitedDetails` are Calendar-only). Calendar Permissions' calls
   and results do not change.
3. The engines take the caller's re-check and ask it through `AuthorizationRecheck` with the connection or session
   held, immediately before each write command. `RunAsync` offers this already; `RunPooledQueryAsync`, which the
   mailbox-rights engine uses, does not. If the already authorised re-check work for these two modules
   (`docs/SharedPiecesAndSlop-Plan.md` phase 4, D1; `.agents/decisions.md` 2026-11-13) has landed first, this item
   is done; otherwise slice 2 adds it and the two existing pages pass the re-check they already have.

New:

- `DelegateSettingsService`: the one place that holds the order of a change (6.3) for every kind this module
  writes. The page calls it and displays its result. If the shared operation runner of
  `docs/SharedPiecesAndSlop-Plan.md` 4.1 exists when slice 3 starts, the service runs its changes through it;
  if not, the service is entered in that plan's ledger as a caller to move (risk R3).
- One shared reader of "who holds what on this mailbox", bound to the mailbox's GUID, both sides, every kind in
  3.1, each section reporting its own failure. The Delegation Report's read moves onto it in slice 11.
- Send on Behalf read and write (the app has none; Recipient Lookup only displays the cloud list).
- The Outlook delegate options in Exchange Online (the `SharingPermissionFlags` of a Calendar entry).
- Direction 2: the two reverse queries and the named-mailbox check.
- A typed audit method for this module's rows that can file Undetermined and Cancelled (appendix C, item 4).
- Decision 2: the Entra object of the checked mailbox, bound as the other binders bind; the Graph read and PATCH of
  the mailbox setting; an owner notice for a setting that has no grantee, if `EmailService` has no shape for it (a
  host change in its own commit with its own test, as the Guide requires).
- Decision 3: a small Exchange Web Services client for four operations (get, add, update, remove delegate) with
  impersonation of the bound mailbox, over `HttpClient`, under the module's own on-premises secret.

### 6.3 Order of a change

The Guide's nine steps, held once in `DelegateSettingsService`:

1. Capture the form's values and the ticket before the first await; refuse a second click while one runs.
2. Page-side check of the permission the change needs (Edit or MailboxRights), so nothing is looked up for an
   operator who may not act. Refusal recorded.
3. Ticket gate.
4. Target check with module id `"DelegateSettings"`: refusal recorded as denied; a serviced allow keeps its note.
5. For a grant or a level change: the self-grant check.
6. Location read by the mailbox's GUID; then the grantee bound on the side being written.
7. The write, through the engine, which asks the re-check as the last thing before each command. The re-check reads
   the operator afresh and asks again everything the change was allowed on: View, the granular permission, and the
   servicer grant when the target was protected.
8. The outcome per part: applied, unchanged, refused by Exchange, or unknown; read back where the engine reads back.
9. Audit rows; then the administrators' notice; then the grantee's and the owner's for what was applied. A failure
   in 9 never changes the result of 8 and is recorded as a later-step failure.

A multi-part change (Add a delegate, Remove this person) opens one operation trace scope, runs steps 2 to 6 once,
then steps 7 and 8 per part, then step 9 once with the per-part list.

### 6.4 Where each setting is read and written

| Setting | Mailbox in Exchange Online | Mailbox on-premises |
|---|---|---|
| Folder level (5 folders) | `Get-`/`Set-`/`Add-`/`Remove-MailboxFolderPermission` on the pooled connection | The same cmdlets in the module's on-premises session |
| Receives meeting requests; sees private items | The Calendar entry's `SharingPermissionFlags` (`Delegate`, `CanViewPrivateItems`), Editor only | Not available to on-premises PowerShell (appendix A, D1). Exchange Web Services only (slice 10) |
| Meeting requests go to | Not available to PowerShell (D2). Graph `mailboxSettings` (slice 9) | Exchange Web Services only (slice 10) |
| Send on Behalf | `Get-Mailbox` / `Set-Mailbox -GrantSendOnBehalfTo @{Add=...}` / `@{Remove=...}` in Exchange Online; the on-premises list is read and shown for a synced mailbox, not written | The same in the on-premises session; the cloud list is read and shown |
| Full Access | Existing engine | Existing engine |
| Send As | Existing engine: both sides when the mailbox has an on-premises account | Existing engine: both sides |

Rules that follow from the table:

- A plain level change sends no flags parameter, so an existing delegate stays a delegate (D1's description).
- Turning the delegate option on or off is its own write: Editor plus the flags wanted. "Sees private items" is
  sent only with `Delegate`.
- Lowering a delegate below Editor, or removing their Calendar entry, first writes Editor with flags `None`, then
  the level or the removal (P13).
- Send on Behalf is always added or removed with the hash form, never by replacing the list.
- Where a section cannot be read on a side, it says so; an unread flag is never shown as "off".

### 6.5 Configuration and credentials

| Side | Credential | Used for |
|---|---|---|
| Exchange Online | The shared pool of the Exchange Online parent module (no setting here) | Every cloud read and write except slice 9 |
| On-premises Exchange | This module's own vault secret, `DelineaSecretId` (username, password, domain). The account needs what the Mailbox Permissions and Calendar Permissions accounts need between them (the mailbox permission, Active Directory permission and folder permission cmdlets), plus `Set-Mailbox` for Send on Behalf | Every on-premises read and write; the location read |
| On-premises Exchange Web Services (decision 3) | The same secret; the account then also needs the ApplicationImpersonation role | Slice 10 only |
| Microsoft Graph (decision 2) | This module's own app registration, `GraphDelineaSecretId` (Tenant ID, Application ID, Client Secret), application permission `MailboxSettings.ReadWrite` | Slice 9 only |
| Directory read for protection, self-grant and binding | The existing protected-principal directory-read credential (shared infrastructure, not this module's) | Steps 4 to 6 |

The operator may enter the same secret id Mailbox Permissions uses; nothing falls back to it. Prevent Self-Grant
has no field here: the validator reads the one switch on Mailbox Permissions, as it does for Calendar today.

### 6.6 Audit actions

Look-ups go through `LogLookupAction`, whose category is `Lookup` for every module (the Delegation Report's rows
are there too): `DelegateSettings_ViewMailbox`, `DelegateSettings_ViewPerson`,
`DelegateSettings_CheckNamedMailboxes` (target: the person; the mailboxes named in `extra`). A look-up with a
section that could not be read is filed as not successful, with the reason.

Changes go through the new typed method, category `DelegateSettings`: `target` the mailbox as typed, `affectedUser`
the grantee, plus the bound identities through `ValidatedMailbox.WithWrittenIdentity` and the engines'
written-grantee field. Slice 3 checks that the Event Log's category list and the usage view pick the new category
up from the catalog id.

| Action | Extra fields |
|---|---|
| `SetFolderPermission`, `RemoveFolderPermission` | folder, level, previous level, side |
| `SetDelegateOptions` | receives meeting requests, sees private items, previous values |
| `SetMeetingRequestDelivery` | choice, previous choice, side |
| `AddSendOnBehalf`, `RemoveSendOnBehalf` | side written |
| `AddFullAccess`, `RemoveFullAccess`, `AddSendAs`, `RemoveSendAs` | the engines' existing fields (auto-mapping, the Send As side fields) |
| `AddDelegate`, `RemoveDelegate` | one summary row naming the parts and each outcome, beside each part's own row |

Results: Success, Failed, Undetermined, Cancelled. Refusals carry `SelfGrantRefusalRecord.RefusalExtra(step)`; a
protected-target refusal is `<Action>_Denied`; a self-grant refusal `<Action>_SelfGrantAttempt`; a serviced change
carries `protectedPrincipalServiced` in `extra`; a later-step failure `<Action>_Error`. The convention is the one in
`.agents/review/refusal-rows-survey.md`; if the owner has ruled on a single convention by then, that ruling wins.

### 6.7 Draft descriptor

For `Modules/ModuleCatalog.cs`, `RegisterAll()`. Lines marked with a decision are included only if it is yes.

```csharp
new()
{
    Id = "DelegateSettings",
    DisplayName = "Delegate Settings",
    Description = "See and change who can act for a mailbox - Outlook delegates, folder access, Send on Behalf, Full Access and Send As - and what one person can act on in other mailboxes, in Exchange Online and on-premises.",
    Route = "delegate-settings",
    IconCss = "bi bi-people-fill-nav-menu",
    Category = ModuleCategories.Exchange,
    EnabledByDefault = false,
    IsSystemModule = false,
    Version = "1.0.0",
    DependsOn = "ExchangeOnline",
    MainPermission = new(
        "Access",
        "DelegateSettings",
        "Open the module and read, for any mailbox, who holds folder access, delegate options, Send on Behalf, Full Access and Send As on it, and for any person what they hold on other mailboxes, in Exchange Online and on the on-premises Exchange servers alike; read-only on its own.",
        FailClosed: true,
        DisplayName: "View"),
    GranularPermissions = [
        new("Edit", "DelegateSettingsEdit",
            "Add, change and remove a person's access to another mailbox's Calendar, Inbox, Tasks, Contacts and Notes, their Outlook delegate options and Send on Behalf, on any mailbox that is not protected, wherever it lives. Works only for members who also hold View above.",
            FailClosed: true,
            DisplayName: "Change delegate settings"),
        new("MailboxRights", "DelegateSettingsMailboxRights",
            "Grant and remove Full Access (read and act on everything in the mailbox) and Send As (send mail that appears to come from it) on any mailbox that is not protected, wherever it lives. Works only for members who also hold View above.",
            FailClosed: true,
            DisplayName: "Full Access and Send As")
    ],
    ConfigFields = [
        // Optional on purpose: unset, an on-premises mailbox is refused with the reason and cloud mailboxes work.
        new("DelineaSecretId", "On-Prem Exchange Delinea Secret ID",
            "Secret Server ID of the on-prem Exchange credential used to read and change delegate settings on on-premises mailboxes; until it is set, an on-premises mailbox is refused.",
            Required: false),
        // Decision 2 only.
        new("GraphDelineaSecretId", "Graph App Delinea Secret ID",
            "Secret Server secret (Tenant ID, Application ID, Client Secret) of an app holding MailboxSettings.ReadWrite; unset, who receives a cloud mailbox's meeting requests is neither shown nor changed.",
            Required: false),
        // Decision 3 only.
        new("OnPremEwsUrl", "On-Prem Exchange Web Services URL",
            "Address of Exchange Web Services on the on-premises servers, used with the on-prem credential above (which then needs the ApplicationImpersonation role) for the Outlook delegate options of on-premises mailboxes; unset, those options read as not available.",
            Required: false)
    ]
}
```

Not in the descriptor: the servicer grant (3.3), and the Delinea Platform counterparts of the two secret-id fields,
which the catalog adds by itself.

### 6.8 Versions

The module starts at 1.0.0 in slice 1 and takes a minor bump with each later slice that changes what it does.
Adding the module does not bump the base app. Slice 2 (the shared engines and `ExchangeServiceBase`), the
servicer-list line in slice 3 and any new `EmailService` or `AuditService` shape are changes outside the module:
each is bumped by the two versioning rules as they apply when it lands (the base app patch version for shared code,
from what master then holds; the owning module's version where one module owns the file). Mailbox Permissions and
Calendar Permissions (slice 2) and Delegation Report (slice 11) each take a patch bump for the code behind them.

## 7. Task breakdown

Each slice is one branch, one agent, the usual gates (build, test, format, `git diff --check`), a blind review, and
is merged before the next starts. Each lands its help text, its README lines and its tests with it. Tests named
here are proven to bite (revert the change, watch them fail, restore).

1. **The page, read-only: direction 1.** Descriptor (without the decision-only fields), page with the Guide's auth
   block and `<ModuleVersion />`, DI, the shared reader for folder access (five folders, with the Calendar entry's
   flags in Exchange Online), Send on Behalf, Full Access and Send As on the side or sides the mailbox has, look-up
   audit, page note and README section. No write cmdlet anywhere. Serves AC1, AC2, AC3, AC17, AC19.
   Tests: catalog (count moves by one, route, page policy, aliases); disabled and no-groups denied; the reader
   against stand-in cmdlets - each section's rows, "none" only on an answered read, "could not be read" on a failed
   one, an entry with no flags property is unread and never "off", identity passed is the mailbox GUID never the
   typed string, on-premises routed to the on-premises session with this module's secret, no secret refuses
   on-premises only; a recording runspace proves no `Set-`, `Add-` or `Remove-` command is built.
2. **The engines learn their caller, their folder and their re-check** (6.2, "changed in place"). Behaviour-neutral
   for Mailbox Permissions and Calendar Permissions. Serves AC17, AC18, AC7.
   Tests: both modules' existing suites pass unchanged; a credential fetch made through an engine built for
   `DelegateSettings` names `DelegateSettings`; the folder path for Inbox, Tasks, Contacts and Notes comes from that
   mailbox's own folder statistics on each side (a localized name is used as given); a Calendar-only level is
   refused for another folder before anything is sent; a re-check that refuses, throws or is missing sends no write
   command, on the pooled path and on the on-premises path, and is asked again on a retry.
3. **Folder levels: the first write.** `DelegateSettingsService` with the order of 6.3; `DelegateSettingsEdit`;
   ticket; the module id added to the servicer list in the same commit as its first servicer decision; self-grant;
   binding; the folder engine on both sides; the typed audit method; the three notices; click-gate entries.
   Serves AC4, AC5, AC6, AC7, AC12.
   Tests: the Guide's security list (disabled, no section access, missing or corrupt config, missing credential,
   protected target, ambiguous identity, bound-object mismatch - each "no backend write"); servicer allowed writes
   and carries the note in `extra` on the success row; a servicer who lost the grant before the write is refused;
   self-grant refused, removal not asked; Calendar built-ins as Calendar Permissions; other folders' built-ins have
   no control and a forged call is refused; unknown outcome filed Undetermined with the administrators' notice only;
   not-sent says nothing was written; audit or mail failure leaves the result standing; the Access tab shows the
   servicer key for this module.
4. **Outlook delegate options on cloud mailboxes.** The two tick boxes; the rules of 6.4. Serves AC8.
   Tests: flags are sent only for the Calendar, only with Editor, private items only with Delegate; a plain level
   change sends no flags parameter; lowering below Editor and removing each send Editor with `None` first and stop
   if that fails; an on-premises mailbox offers no control and reads "cannot be read here".
5. **Send on Behalf.** Read and write on the side the mailbox lives on; the other side's list shown. Serves AC9.
   Tests: the hash add and remove forms are what is sent, never a replacement list; the grantee is the bound object;
   read-back decides the result; a synced mailbox shows both lists and a failed read of one says so; protected,
   self-grant and re-check as slice 3.
6. **Full Access and Send As through the existing engine.** `DelegateSettingsMailboxRights`. Serves AC10.
   Tests: without the permission the controls are absent and a forged call refused; the engine is called with this
   module's identity and the validated mailbox; the both-sides Send As outcomes, the half-owed follow-up and the
   read-back wording are the engine's own, asserted through this module's path; rows carry this module's category.
7. **Add a delegate; Remove this person.** One trace scope, per-part outcomes, one set of notices. Serves AC11.
   Tests: a part that fails or is unknown makes the run Partial, never Success; the re-check is asked before each
   part and a refusal there stops the run with earlier parts listed as applied; parts outside the operator's
   permissions are listed as left in place; one mail per affected person names every applied part.
8. **Direction 2.** The two reverse queries and the named-mailbox check. Serves AC13, AC14.
   Tests: the filter value is the bound distinguished name, quoted for the filter; each source failing is "could
   not be read", not "none"; the list is capped at 25 and a longer paste is refused whole with the count; one
   mailbox failing does not hide the rest; cancel stops before the next mailbox; a source scan and a recording
   runspace both prove no unfiltered `Get-Mailbox` or `Get-Recipient` and no `-ResultSize Unlimited`.
9. **Meeting requests go to, on cloud mailboxes** (decision 2). Graph read and PATCH bound to the checked mailbox's
   Entra object; token taken, then the re-check, then the request. Serves AC15.
   Tests: no secret -> the row says not available and nothing is called; the object id is the checked mailbox's, a
   mismatch refuses; a refused re-check sends nothing; a server error or timeout is Undetermined; the owner is
   notified of an applied change and nobody else beyond the administrators.
10. **Outlook-only options on on-premises mailboxes** (decision 3). The Exchange Web Services client; read of
    delegates and the three options; write of each. Serves AC16.
    Tests: no address or a refused impersonation -> the options read as not available with the reason; requests
    impersonate the bound mailbox only; a refused re-check sends nothing; a fault after the request was sent is
    Undetermined; the same rules as slice 4 hold (Editor, delegate before private items).
11. **Delegation Report reads through the shared reader.** Its page, its three sections and its audit row are
    unchanged. Serves AC18.
    Tests: the report's existing tests pass unchanged; its three sections come from the reader; nothing new is shown.

After the last slice: `docs/AdminModuleSpec.md` and `docs/AdminModuleDeveloperGuide.md` are re-verified where this
work changed what they say (the engines' module parameter, the servicer list as a file a module edits).

## 8. Test plan and dev checks

### 8.1 Criteria to tests

| AC | Proven by (slice) |
|---|---|
| AC1 | Catalog and policy tests (1) |
| AC2 | Reader tests per section and per side (1); meeting-request row (9, 10) |
| AC3 | Page tests: no controls without Edit; forged call refused and recorded (3, 6) |
| AC4 | Service tests of the folder write on each side; audit and notice tests (3) |
| AC5 | Protected-target and servicer tests (3), repeated per kind of change (4 to 7, 9, 10) |
| AC6 | Self-grant and built-in entry tests (3) |
| AC7 | Re-check tests in the engines (2) and per part (7) |
| AC8 | Flag rule tests (4) |
| AC9 | Send on Behalf tests (5) |
| AC10 | Engine-through-module tests (6) |
| AC11 | Multi-part tests (7) |
| AC12 | Unknown-outcome and not-sent tests (3), repeated per kind |
| AC13, AC14 | Direction 2 tests (8) |
| AC15 | Graph tests (9) |
| AC16 | Web-services tests (10); the "not readable here" test (1, 4) |
| AC17 | Credential tests (1, 2) |
| AC18 | Existing suites unchanged (2, 11) |
| AC19 | Reviewer check per slice (Known Failure Class 5); note length asserted where the help system offers a test |

### 8.2 What only the real environment can show (dev, by the owner or with him)

Each is a premise from documentation or inference (appendix B). None is built into what an admin reads until it has
been seen on dev; a check that fails goes back to the owner before the slice ships to prod.

- V1 (slice 1): `Get-MailboxFolderPermission` in Exchange Online returns each Calendar entry's sharing flags, and a
  known Outlook delegate shows as one.
- V2 (slices 1, 2): on-premises Exchange answers the folder cmdlets for Inbox, Tasks, Contacts and Notes by the
  mailbox GUID and the folder path from its own folder statistics, as it does for Calendar.
- V3 (slice 4): after ticking "receives meeting requests" here, Outlook shows the person as a delegate and a test
  meeting request reaches them; after unticking and after "Remove this person" it stops.
- V4 (slice 4): changing a delegate's level here, with no flags, leaves them a delegate in Outlook.
- V5 (slice 5): Exchange Online accepts a Send on Behalf change on a cloud mailbox whose account is synced; what the
  on-premises directory shows afterwards, and after the next sync. This settles assumption B for this environment.
- V6 (slice 5): the Exchange Online application and the on-premises account may each run the Send on Behalf change.
- V7 (slice 8): the Send As query by trustee returns a known grant, and how long it takes here.
- V8 (slice 8): the Send on Behalf filter returns a known grant on each side.
- V9 (slices 1, 8): measured times for one mailbox's list on each side and per mailbox in the named check.
- V10 (slice 9): the Graph setting reads and changes for a user mailbox and for a shared mailbox, and Outlook's
  delegate dialog shows the same choice.
- V11 (slice 10): the web-services calls read and change the three options on an on-premises mailbox, and Outlook
  agrees.
- V12 (slice 3): a servicer group set on the module's Access tab lets its member change a protected mailbox, and
  the record names the group.

## 9. Traceability check

To be filled by the builders when iteration ends: every element of sections 6 and 7 not traceable to an acceptance
criterion. Known at drafting: none intended; slice 11 traces to AC18 and the repo rule that a second copy of a
shared behaviour is a defect (`.agents/decisions.md` 2026-11-10), not to the request itself.

## 10. Review log

To be appended by each round: round, reviewer, findings (file and line quotes, named mechanisms), resolution.
No review has been run on this draft.

## 11. Risks

- R1. A premise about Exchange is wrong (the failure this owner has just had removed). Mitigation: appendix B lists
  each premise with its source; the ones the design rests on are in the exec summary (A to F); section 8.2 checks each on
  dev before it reaches prod; nothing an admin reads asserts a premise the owner has not confirmed.
- R2. Slice 2 regresses Mailbox Permissions or Calendar Permissions. Mitigation: no behaviour change for them by
  rule; their suites pass unchanged; the slice is small and reviewed alone before anything depends on it.
- R3. The order of a change is written a third time (two pages hold it today) until the shared operation runner
  exists. Mitigation: it is written once for all of this module's changes, in a service, not in the page, and is
  entered in the SharedPiecesAndSlop ledger as a caller to move. If the runner lands first, the module starts on it.
- R4. A multi-part change is reported as done when a part is not (Known Failure Class 2). Mitigation: per-part
  outcomes are the result type; there is no code path that reports the run without them.
- R5. The Graph permission of decision 2 covers every mailbox's settings, not only the meeting-request choice.
  Mitigation: the module's own app registration, used by one slice and refused cleanly when absent. Exchange Online
  can limit an application to named mailboxes; whether to do so is the owner's, and was not looked into here.
- R6. The impersonation role of decision 3 lets the module's on-premises account act as any on-premises mailbox.
  Mitigation: that account can already grant itself Full Access to any on-premises mailbox, so the reach is not
  new; the client impersonates only the bound mailbox of the change in hand; built last and only on a yes.
- R7. Calendar's built-in entries and the self-grant exemption are in flight elsewhere (appendix C, item 6).
  Mitigation: this module calls Calendar's handling, it does not restate it; slice 3 asserts the two behave alike.
- R8. The named-mailbox check is slow for a long list. Mitigation: a cap of 25, progress, cancel, results as they
  arrive; the cap is a constant to revisit with V9's numbers.

## Appendix A - Microsoft documentation relied on

Fetched 2026-12-01 from learn.microsoft.com, or from the page's source file in Microsoft's public documentation
repositories where the page was too long to fetch whole. Quotes are exact.

- D1. Set-MailboxFolderPermission, `-SharingPermissionFlags`
  (learn.microsoft.com/powershell/module/exchangepowershell/set-mailboxfolderpermission): "This parameter is
  available only in the cloud-based service." "The SharingPermissionFlags parameter assigns calendar delegate
  permissions. This parameter only applies to calendar folders and can only be used when the AccessRights parameter
  value is Editor." "Delegate: The user is made a calendar delegate, which includes receiving meeting invites and
  responses. If there are no other delegates, this value creates the meeting message rule. If there are existing
  delegates, the user is added to the meeting message rule without changing how delegate messages are sent."
  "CanViewPrivateItems: The user can access private items on the calendar. You must use this value with the Delegate
  value." "None: Removes delegate permissions and updates the meeting message rule so the user stops receiving
  meeting invites and responses for the mailbox." And from its description: "if the user is an existing delegate,
  and you change their permissions to Editor without using the SendNotificationToUser or SharingPermissionFlags
  parameters, the user remains a delegate."
- D2. Add-MailboxFolderPermission (.../add-mailboxfolderpermission): "You can't configure the **Deliver meeting
  requests addressed to me and responses to meeting requests where I am the organizer to** Outlook setting in
  PowerShell. But, you can configure the setting using Exchange Web Services (EWS)."
- D3. Remove-MailboxFolderPermission (.../remove-mailboxfolderpermission): "You can't use this cmdlet to selectively
  remove permissions from a user on a mailbox folder. The cmdlet removes all permissions that are assigned to the
  user on the specified folder."
- D4. Get-MailboxFolderPermission (.../get-mailboxfolderpermission): `-Identity` is mandatory; "The Identity
  parameter specifies the mailbox folder that you want to view. The syntax is `MailboxID:\ParentFolder[\SubFolder]`."
  The page does not describe the output's properties.
- D5. Get-MailboxPermission (.../get-mailboxpermission): "The User parameter filters the results by who has
  permissions to the mailbox that's specified by the Identity parameter."
- D6. Get-RecipientPermission (.../get-recipientpermission): "This cmdlet is available only in the cloud-based
  service." Of its example 1, `Get-RecipientPermission -Trustee "Kim Akers"`: "This example lists the recipients for
  whom the user Kim Akers has SendAs permission." And its note: "This cmdlet doesn't return expected results when
  the recipient specified by the Trustee parameter has multiple `SecurityPrincipalIdParameter` (Sid) values."
- D7. Filterable properties for the Filter parameter (learn.microsoft.com/powershell/exchange/filter-properties),
  GrantSendOnBehalfTo: applicable to Exchange Server and Exchange Online; cmdlets include Get-Mailbox, Get-MailUser
  and Get-RemoteMailbox; "This filter requires the distinguished name or canonical distinguished name of the
  mail-enabled security principal (mailbox, mail user, or mail-enabled security group)." "Although this property is
  multi-valued, the filter returns a match if the property _contains_ the specified value."
- D8. Set-Mailbox, `-GrantSendOnBehalfTo` (.../set-mailbox), applicable to Exchange Server 2010 to SE and Exchange
  Online: "The GrantSendOnBehalfTo parameter specifies who can send on behalf of this mailbox." "To add or remove
  one or more values without affecting any existing entries, use the following syntax:
  `@{Add="Value1","Value2"...; Remove="Value3","Value4"...}`."
- D9. Set-RemoteMailbox, `-GrantSendOnBehalfTo` (.../set-remotemailbox): "Applicable: Exchange Server 2010, Exchange
  Server 2013".
- D10. Permissions in Exchange hybrid deployments (learn.microsoft.com/exchange/permissions): "Some changes are
  needed on your Microsoft Entra Connect server for Send on Behalf permissions to sync between your on-premises
  Exchange servers and Exchange Online." Under "Mailbox permissions and capabilities NOT supported in hybrid
  environments" it lists Send As - "Microsoft Entra Connect doesn't automatically synchronize Send As permission
  between on-premises Exchange and Microsoft 365 or Office 365." - and "**Folder permissions**: Grants access to the
  contents of a particular folder."
- D11. Overview of delegation in a Microsoft 365 hybrid environment
  (learn.microsoft.com/troubleshoot/exchange/send-emails/overview-delegation-office-365-hybrid): Send on Behalf -
  "Permissions must exist in the sending user's forest." "By default, the `PublicDelegates` attribute (also known as
  the `GrantSendOnBehalfTo` attribute in Exchange on-premises) is synchronized to Exchange Online by Microsoft Entra
  Connect." "Additional configuration is required to synchronize the `PublicDelegates` attribute with on-premises AD
  DS. This configuration requires enabling Exchange hybrid deployment settings in Microsoft Entra Connect." Folder
  access - "Folders can be accessed cross forest in many scenarios, but they aren't fully supported by Microsoft".
  Delegates - "Some of these rights can be seen and managed by an administrator (such as Folder and Send on Behalf of
  rights). However, some are stored only in the Exchange mailbox (such as meeting-related messages, forwarding
  rules, and private item visibility)."
- D12. Delegate can't send on behalf of after migration
  (.../send-emails/delegate-cannot-send-on-behalf-of-after-migration): "This issue occurs because the
  `publicDelegates` attribute (`GrantSendOnBehalfTo`) is not currently written back to the on-premises Active
  Directory Domain Services. This is by default."
- D13. Microsoft Entra Connect Sync: attributes synchronized, "Exchange hybrid writeback"
  (learn.microsoft.com/entra/identity/hybrid/connect/reference-connect-sync-attributes-synchronized): "These
  attributes are written back from Microsoft Entra ID to on-premises Active Directory when you select to enable
  **Exchange hybrid**." publicDelegates: "Allows an Exchange Online mailbox to be granted SendOnBehalfTo rights to
  users with on-premises Exchange mailbox."
- D14. Microsoft Graph, mailboxSettings and Update user mailbox settings
  (learn.microsoft.com/graph/api/resources/mailboxsettings, .../graph/api/user-update-mailboxsettings): of the
  property `delegateMeetingMessageDeliveryOptions`, "If the user has a calendar delegate, this specifies whether the
  delegate, mailbox owner, or both receive meeting messages and meeting responses. The possible values are:
  `sendToDelegateAndInformationToPrincipal`, `sendToDelegateAndPrincipal`, `sendToDelegateOnly`." It is in the list
  of settings the update call can change. Permissions tables: application `MailboxSettings.ReadWrite` to update,
  `MailboxSettings.Read` to read.
- D15. Deprecation of Exchange Web Services in Exchange Online
  (learn.microsoft.com/exchange/clients-and-mobile-in-exchange-online/deprecation-of-ews-exchange-online): "**October
  2026**: EWS starts to be disabled globally for all organizations." "**April 2027**: EWS is fully disabled." The
  page is about Exchange Online; it does not say Exchange Server loses the service.
- D16. Delegate access and EWS in Exchange
  (learn.microsoft.com/exchange/client-developer/exchange-web-services/delegate-access-and-ews-in-exchange) and the
  AddDelegate, DelegateUser and DeliverMeetingRequests reference pages: "You can use the EWS Managed API or EWS to
  enable the mailbox owner or an administrator to add a delegate, specify what folders the delegate can access, and
  then specify permissions for that folder." The ViewPrivateItems element "is a global setting that affects all the
  mailbox owner's folders, including all Mail, Contacts, Calendar, Tasks, Notes, and Journal folders. You cannot
  allow access to private items in only one folder." DeliverMeetingRequests takes `DelegatesOnly`, `DelegatesAndMe`,
  `DelegatesAndSendInformationToMe` or `NoForward`. AddDelegate takes an ExchangeImpersonation header, which
  "Identifies the user whom the client application is impersonating."
- D17. Get-MailboxFolderStatistics, `-FolderScope` (.../get-mailboxfolderstatistics), on-premises and Exchange
  Online: valid values include Calendar, Contacts, Inbox, Notes and Tasks.

## Appendix B - Assumptions register

Every premise about Exchange or the directory this plan uses that does not come from the owner or from a recorded
observation in this repo. "Doc" cites appendix A; "inference" is this draft's own reasoning and is weaker.

| # | Premise | Source | What rests on it | Checked by |
|---|---|---|---|---|
| P1 | Full Access can be read only one mailbox at a time, on both sides | Doc D5 | Decision 1; slice 8 | - (a negative; the owner may know a way) |
| P2 | Folder permissions can be read only one mailbox folder at a time, on both sides | Doc D4 | Decision 1; slice 8 | - |
| P3 | Exchange Online can list the recipients one trustee holds Send As on; results can be wrong for a trustee with several SIDs | Doc D6 | Slice 8 quick answer | V7 |
| P4 | On-premises has no such query for Send As (it is a directory permission read per object) | Inference from the cmdlets the existing engine uses | Slice 8 says on-premises Send As is not in the quick answer | - |
| P5 | Send on Behalf can be found by a filter on the grantee's distinguished name, on both sides | Doc D7 | Slice 8 quick answer | V8 |
| P6 | The delegate and private-items flags can be set by PowerShell only in Exchange Online, only on the Calendar, only with Editor | Doc D1 | Slices 4 and 10; assumption C; decision 3 | V3 |
| P7 | In Exchange Online the folder permission read returns those flags per entry | Inference (D4 does not describe the output) | Slice 1 shows delegate options; fail-closed to "could not be read" if absent; assumption C | V1 |
| P8 | The meeting-request choice cannot be set by PowerShell on either side | Doc D2 | Decisions 2 and 3; assumption E | - |
| P9 | Graph reads and changes that choice for cloud mailboxes, shared mailboxes included | Doc D14; shared mailboxes are inference | Slice 9 | V10 |
| P10 | Send on Behalf: synced on-premises to cloud by default; cloud to on-premises only with Exchange hybrid write-back; Exchange Online accepts the change on a synced cloud mailbox; writing the on-premises list ourselves when write-back is off could replace the cloud list at the next sync | Doc D10 to D13 for the first two; inference for the last two | Slice 5 writes one side and shows both; assumption B | V5 |
| P11 | Folder permissions and Full Access live with the mailbox, so they are written only where it lives | The existing engines' behaviour at `7e84a0ab`; D11 for the delegate details | 6.4 | Existing behaviour |
| P12 | Folder access across the on-premises / cloud line is "not fully supported" | Doc D10, D11 | Nothing is built on it; assumption D | - (owner's knowledge) |
| P13 | Whether lowering a delegate's level or removing their Calendar entry also ends their delegate status is not documented | Gap in D1, D3 | 6.4 turns the option off first | V3, V4 |
| P14 | On-premises Exchange takes the folder cmdlets and folder statistics for the other four folders as for Calendar | Doc D1, D17 (applicability lines) | Slices 2 and 3 on-premises | V2 |
| P15 | Whether making someone a delegate in Exchange Online also adds Send on Behalf is not documented | Gap | "Add a delegate" writes Send on Behalf as its own part and reads it back | V3 |
| P16 | The Exchange Online application's role and the on-premises account may run every cmdlet named in 6.4 | Environment fact, not assumed: refused cleanly if not | All write slices | V6 |
| P17 | Exchange Web Services stays available on the on-premises servers | Doc D15 (scope), inference | Slice 10 | V11 |
| P18 | Web services can read and set the three Outlook-only options under impersonation | Doc D16 | Slice 10 | V11 |
| P19 | Both sides accept the mailbox GUID as the mailbox part of a folder identity | Already relied on by the Calendar engine (aud-a2d) | Every folder read and write | Existing behaviour; V2 |
| P20 | The times in 3.1 and 3.2 | Estimate | What the page tells the operator to expect; the cap of 25 | V9 |

## Appendix C - Where the module contract and the code disagree (found while drafting)

1. Version headers. `docs/AdminModuleSpec.md` says "Version: 2.37.4" and the Guide "Host baseline: ExchangeAdminWeb
   2.37.4", both verified at `71f5ede5` (2026-11-13). The csproj is at 2.37.31. Their content was used as read;
   the re-verification is the last step of section 7.
2. The servicer grant is not in the catalog. The Constitution calls `ModuleCatalog` the source of truth for a
   module's permissions, and the Guide's descriptor section and required-files list say nothing of it; the grant is
   a section-access key that exists for a module only when its id is in a hand-kept set inside
   `Components/Pages/ModuleConfig.razor`. No descriptor carries a servicer permission. A new module must edit that
   page.
3. One permission for both sides. The owner's rule of 2026-12-01 is that on-premises and cloud are never
   permissioned apart. Mailbox Permissions and Calendar Permissions each still carry an `...OnPrem` granular
   permission, the ruling of 2026-11-12 kept the first, and the Guide and the Spec both use
   `MailboxPermissionsOnPrem` as their example of a granular policy. This plan follows the newer rule and changes
   neither module.
4. No generic audit call can file "could not be confirmed". The Guide documents `LogModuleAction`, which files
   Success or Failed only and returns nothing; the modules that file Undetermined each have a typed method. A new
   module that obeys the unknown-outcome rule cannot do it through the documented generic call.
5. The reference module. `.claude/commands/new-module-command.md` names Calendar Permissions as the reference for an
   Exchange-backed module; the Guide and the Spec list Calendar Permissions among the modules not yet brought to the
   re-check rule and say a new module follows the rule, not an existing page. The same command and the
   Constitution's verification baseline name the project files where `.agents/repo-guidance.md` says to target the
   `.slnx`; both run the tests, the wording differs.
6. The calendar's built-in entries. `.agents/decisions.md` 2026-12-01 records that `Default` and `Anonymous` are
   changeable on cloud mailboxes ("a gap, now closed") and exempt from Prevent Self-Grant. At `7e84a0ab`
   `CalendarPermissionService.SetCalendarPermissionAsync` still refuses a built-in entry in Exchange Online and
   `PermissionValidator.ValidateCalendarSelfGrantAsync` still refuses one while self-grants are prevented. The
   change is evidently not on master yet; this module calls those two pieces and inherits whatever they do.
7. Engines bound to one module. `MailboxPermissionService` and `CalendarPermissionService` hard-wire their own
   module id for the on-premises credential, so no other module can call them without borrowing a secret. The
   Guide's shared-pieces table does not list them, yet a module that needs what they do must call them or copy them.
   Slice 2 settles it.
8. The comment on `ModulePermission.Name` says "all 29 main permissions are called Access"; the catalog holds more
   modules than that. A count copied into a comment.
