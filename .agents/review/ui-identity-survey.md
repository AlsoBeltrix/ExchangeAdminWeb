# Identity entry: the copies as they stand

Surveyed at `ed587221` for plan row 3.15 (`docs/SharedPiecesAndSlop-Plan.md`), ledger row B16. One row per copy; line
numbers are those of `ed587221`, files under `Components/Pages/`. An "identity entry" is a box an administrator types
a person, mailbox or account into, with the button that looks it up or acts on it. Filter boxes over rows already
loaded, and boxes for a group, device, server or key, are not identity entries and are not listed. No copy sets focus
or carries an ARIA attribute; `id` and `for` are shown where a label is tied to its box. No copy carries `data-gate`.

## 1. Raw text boxes

| # | Page, lines | Wrapper | Label | Input: type, classes, binding, key handler, placeholder, `disabled` | Button: classes, text, handler, `disabled` | Message after a failed lookup | Nearest sibling and the difference |
|---|---|---|---|---|---|---|---|
| I1 | `ADAttributeEditor.razor` 49-57 | `div.card.mb-3 > div.card-body > div.input-group` | none | `type="text"`, `form-control`, `searchIdentity` on input, `OnSearchKeyDown`, "UPN, email, sAMAccountName, or employee ID", `@isLoading` | `btn btn-primary`, "Search", `PerformSearch`, `isLoading \|\| blank` | `div.alert.alert-danger` `@searchError` | I2: placeholder; button class and word; both `disabled` rules |
| I2 | `EmergencyDisable.razor` 49-57 | as I1 | none | `type="text"`, `form-control`, `searchIdentity` on input, `OnSearchKeyDown`, "UPN or email of the account to disable", `isLoading \|\| isDisabling` | `btn btn-danger`, "Lookup", `PerformLookup`, `isLoading \|\| isDisabling \|\| blank` | `div.alert.alert-danger` `@lookupError` | I1, as listed there |
| I3 | `MfaReset.razor` 47-58 | `div.mb-3 > div.input-group` | `label.form-label.fw-semibold` "User Principal Name" | `type="email"`, `form-control`, `userPrincipalName` on input, `HandleKeyDown`, "user@example.com", `@isLoading` | `btn btn-primary`, "List Methods", `ListMethods`, `isLoading \|\| blank` | the result banner | I1: a label; `type="email"`; placeholder; button word; no card |
| I4 | `DelegationReport.razor` 24-38 | `div.row.g-3.mb-3`, box in `div.col-md-5`, button in `div.col-md-2.d-flex.align-items-end` | `label.form-label` "Email Address" | `type="email"`, `form-control`, `emailAddress` on input, `HandleKeyDown`, "user@example.com", `@isLoading` | `btn btn-primary`, "Check", `RunReport`, `blank \|\| isLoading` | `div.alert.alert-danger` `@result.Error` | I5: `type="email"` not `"text"`; button word "Check" not "Lookup"; attribute order |
| I5 | `RecipientLookup.razor` 26-41 | as I4 | as I4 | `type="text"`, `form-control`, `emailAddress` on input, `HandleKeyDown`, "user@example.com", `@isLoading` | `btn btn-primary`, "Lookup", `RunLookup`, `blank \|\| isLoading` | `div.alert.alert-danger` `@result.Error` | I4, as listed there |
| I6 | `Migration.razor` 49-52 | `div.row.g-3.mb-3`, box in `div.col-md-4`; direction and ticket columns follow before the button | `label.form-label` "Email Address" | `type="email"`, `form-control`, `singleEmail` on input, no key handler, "user@example.com", `@isLoading` | "Check Eligibility", four columns on, gated on the address and the ticket | the eligibility banner | I4: column width; no key handler; the button is not beside the box and needs a ticket |
| I7 | `CloudPasswordReset.razor` 42-53 | `div.border.rounded.p-3.mb-3 > div.row.g-3.align-items-end`, box in `div.col-lg-6`, button in `div.col-auto` | `label.form-label` "Cloud account (UPN)" | no `type`, `form-control`, `upnInput` on input, no key handler, "user@tenant.onmicrosoft.com", `@isBusy` | `btn btn-primary`, "Check account" or "Checking...", `LookupAsync`, `isBusy \|\| blank` | `div.alert.alert-danger` `@errorMessage` | I8: no `id`; columns; the button word changes while busy; no key handler; no Clear |
| I8 | `RiskyUsers.razor` 61-76 | `div.row.g-2.align-items-end`, box in `div.col-md-6`, two buttons in `div.col-md-3` each | `label.form-label.mb-1[for=lookupUpn]` "User principal name" | no `type`, `id="lookupUpn"`, `form-control`, `lookupUpn` on input, `OnLookupKeyDown`, "Full user principal name", `@isLoading` | `btn btn-primary w-100`, "Look up", `LookupUserAsync`, `isLoading \|\| blank`; and `btn btn-outline-secondary w-100` "Clear" | `div.alert.alert-danger.mt-2.mb-0` `@lookupError` | I9: a Clear button; column widths; label and placeholder words |
| I9 | `TrueLastLogon.razor` 50-70 | `div.card.mb-3 > div.card-body > div.row.g-2.align-items-end`, box in `div.col-md-8`, button in `div.col-md-4`, help text in `div.col-12` | `label.form-label.mb-1[for=identity]` "User principal name or sAMAccountName" | no `type`, `id="identity"`, `form-control`, `identity` on input, `OnIdentityKeyDown`, "UPN or sAMAccountName", `@IsBusy` | `btn btn-primary w-100`, "Look up", `SearchAsync`, `IsBusy \|\| blank` | `div.alert.alert-danger` `@searchError` | I8, as listed there; and a help line under the box |
| I10 | `M365GroupManagement.razor` 125-132 | `div.input-group.input-group-sm.mb-2` | none (an `h6` above) | `type="text"`, `form-control`, `addMemberIdentity` on input, no key handler, "UPN, email or alias address to add...", `@IsBusy` | `btn btn-outline-primary`, "Add", `AddMember`, `IsBusy \|\| blank \|\| no ticket` | the result banner | `identical to I11` (same page) |
| I11 | `M365GroupManagement.razor` 167-174 | as I10 | none | as I10 with `addOwnerIdentity` | as I10 with `AddOwner` | the result banner | `identical to I10` (same page) |
| I12 | `AccountLockoutRemediation.razor` 44-45, 110-111 | `div.col-md-8` in a row; and a second box in the sweep card | `label.form-label` "User Filter" | no `type`, `form-control`, `sourceUsers` / `sweepUsers` on input, no key handler, "admin_jdoe, svc_backup", `@busy` | several buttons below, none beside the box | the result banner | takes a list of names, not one identity |

## 2. Pages already on a shared picker

| Picker | Page, lines | Parameters given | Button beside it |
|---|---|---|---|
| `RecipientAutocomplete` | `CalendarPermissions.razor` 46-48, 54-56 | `@bind-Value`, `Placeholder`, `Disabled="@IsBusy"` | none beside; form buttons below |
| `RecipientAutocomplete` | `MailboxPermissions.razor` 58-60, 66-68 | as Calendar Permissions | none beside |
| `RecipientAutocomplete` | `OutOfOffice.razor` 42-44, 101-103 | `@bind-Value`, `Placeholder="user@example.com"`, `Disabled` | "Check" beside the first; none beside the second |
| `RecipientAutocomplete` | `ConferenceRooms.razor` 69, 259 | `@bind-Value`, `Placeholder="room@company.com"`, `Disabled="@IsBusy"` | none beside |
| `ADIdentityAutocomplete` | `GroupManagement.razor` 110-115 | `ObjectKind="Any"`, `Value`, `ValueChanged`, `OnResultSelected`, `Placeholder`, `Disabled` | "Add" |
| `ADIdentityAutocomplete` | `SelfServiceGroups.razor` 225-228 | `ObjectKind="User"`, `ReturnValueKind="UPN"`, `@bind-Value`, `Placeholder`, `Disabled` | "Add" and "Remove" |
| `ADIdentityAutocomplete` | `AdminSettings.razor` 146, 196, 236, 276, 336 | kind and value kind per list, `@bind-Value`, `Placeholder`, `Disabled` | "Replace" / "Add" |
| `ADIdentityAutocomplete` | `ModuleConfig.razor` 286, 383, 765 | `ObjectKind="Group"`, `ReturnValueKind="SID"`, `@bind-Value`, `OnResultSelected`, `Placeholder` | "Add" |
| `ADGroupAutocomplete` | `ModuleConfig.razor` 535 | `Value`, change handler, `Placeholder` | none |

These are the shared pieces already; nothing to move.

## 3. Groups

| Group | Copies | Pages | Outcome |
|---|---|---|---|
| Box and button in one `input-group` inside a card | I1, I2 | 2 | differ: placeholder, button class and word, the busy rule |
| Labelled box in `col-md-5`, button in `col-md-2` | I4, I5 | 2 | differ: input type, button word |
| Labelled box with `id`, full-width button in a column | I8, I9 | 2 | differ: a Clear button, column widths, words |
| Add box in a small `input-group` | I10, I11 | 1 | identical, one page |
| Everything else | I3, I6, I7, I12 | 1 each | each its own shape |

## 4. Result

No group reaches three pages, and no two pages are identical. The raw boxes also differ in what they accept (a UPN
only; a UPN or email; a UPN, email, sAMAccountName or employee ID; an email address; a list of names), which each
page's service decides. No identity-entry component is created; nothing moved.

Moving a raw box onto a picker (`RecipientAutocomplete` or `ADIdentityAutocomplete`) would add a search-as-you-type
list to a page that has none today, which is a visible change and not part of this row.
