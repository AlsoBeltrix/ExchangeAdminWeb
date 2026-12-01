# Permissions: the OnPrem removal and the bare-name repair (merge 1c09e867) - two reviews by Codex, 2026-12-01

Reviewer: codex-commercial (codex-cli 0.172.0) / dispatched `gpt-6.2-astra` (the envelope carries no resolved
id) / xhigh / standard. Read-only, blind. Range: base 06a86d84 .. head 9f37993d314566cfa10fbec67603774a1b0c13ed.
Capability proof passed in both. General pass: 3.73M in (3.58M cached), 10.4K out; narrow pass on writes: 3.14M in (3.01M cached), 11.5K out.
The supervisor's triage is in `.agents/review/reviewer-comparison.md`. Both answers follow, verbatim.

---

## General pass
**Capability checks**

1. The first heading in `AGENTS.md` at the requested head is `# Agent Guidance`.
2. `git rev-parse 9f37993d` printed `9f37993d314566cfa10fbec67603774a1b0c13ed`.

**I found three HIGH-severity defects.** An on-premises CSV write can proceed after access is withdrawn, a denied Send As check can leave later rows free to write, and a bare group name can reach a Windows principal that Prevent Self-Grant would otherwise refuse.

### 1. HIGH — Revocation during mailbox lookup can leave an unauthorized write in place

`RouteCsvRowAsync` checks `await permission.RefusalAsync()` at line 1276, then awaits `GetMailboxLocationAsync(mailbox)` at line 1282. The on-premises lookup can wait for a throttle slot and open a remote session. If an administrator disables Calendar Permissions during that wait, the row can subsequently call `SetCalendarPermissionOnPremAsync(...)` and reach `Invoke(ps, set)` without another authorization check. The base revision checked the on-premises policy, which included the main module requirement, **after** the location lookup. This range widens the revocation window. [ExchangeServiceBase.cs:1276](D:/source/ExchangeAdminWeb/Services/ExchangeServiceBase.cs:1276) · [Remote lookup:1380](D:/source/ExchangeAdminWeb/Services/ExchangeServiceBase.cs:1380) · [CalendarPermissionService.cs:612](D:/source/ExchangeAdminWeb/Services/CalendarPermissionService.cs:612) · [Write issued:837](D:/source/ExchangeAdminWeb/Services/CalendarPermissionService.cs:837)

Keep the early refusal for rows that must stop. Pass the live authorization check to the write service as well, and check it after routing, binding, and connection waits, immediately before issuing the mutation. A regression test should withdraw access while the location lookup is suspended and assert zero write commands.

### 2. HIGH — A Send As authorization refusal fails to stop later CSV writes

The run remembers refusals through `var permission = new CsvRunPermission(reauthorize, _logger)`. Both Send As branches instead pass the raw `reauthorize` delegate to `new SendAsOnPrem(...)`. If the first side succeeds and the second side’s authorization read times out, the row correctly reports a partial change. But the run has forgotten the refusal. If the store recovers before the next row, that row can write, despite the in-app promise that a refusal stops the rest. The changed second-side test supplies just one CSV row, so it cannot detect the later write. [MailboxPermissionService.cs:1710](D:/source/ExchangeAdminWeb/Services/MailboxPermissionService.cs:1710) · [On-premises branch:1879](D:/source/ExchangeAdminWeb/Services/MailboxPermissionService.cs:1879) · [Cloud branch:1903](D:/source/ExchangeAdminWeb/Services/MailboxPermissionService.cs:1903) · [Single-row test:2824](D:/source/ExchangeAdminWeb/ExchangeAdminWeb.Tests/MailboxPermissionSendAsOnPremMailboxTests.cs:2824)

Have row and side checks record their bounded authorization result in the same run state. Preserve the first side’s actual outcome. Test a second-side refusal followed by a healthy authorization store and a second valid row.

### 3. HIGH — A bare name can still select a built-in AD group and evade its grant refusal

`WellKnown` now requires `p.Name.Contains('\\')` and an exact full-name match for its name path. That correctly lets an ordinary account named `network` reach account binding. But AD also exposes actual built-in groups as directory objects. The forest binder accepts `found.Where(candidate => !string.IsNullOrWhiteSpace(candidate.ObjectSid))`, and the caller reduces a resolved object to `OnPremGrantee.Bound(account.ObjectGuid)`. Its well-known SID is lost. [ExchangeServiceBase.cs:885](D:/source/ExchangeAdminWeb/Services/ExchangeServiceBase.cs:885) · [ProtectedPrincipalService.cs:1523](D:/source/ExchangeAdminWeb/Services/ProtectedPrincipalService.cs:1523) · [PermissionValidator.cs:449](D:/source/ExchangeAdminWeb/Services/PermissionValidator.cs:449)

Consider a forest where `Administrators` resolves uniquely to `CN=Administrators,CN=Builtin` with SID `S-1-5-32-544`, a directory result already modeled in the repository. With Prevent Self-Grant enabled, an operator outside that group can pass the ordinary membership check and submit an on-premises Full Access grant for the built-in group’s GUID. The explicit `BUILTIN\Administrators` spelling would be refused outright. This makes the protection depend on how the operator spelled the same trustee. [Directory fixture:186](D:/source/ExchangeAdminWeb/ExchangeAdminWeb.Tests/ConfigDbIdentifierTests.cs:186) · [Well-known refusal:1033](D:/source/ExchangeAdminWeb/Services/PermissionValidator.cs:1033) · [Full Access command:2472](D:/source/ExchangeAdminWeb/Services/MailboxPermissionService.cs:2472)

Check the resolved SID before accepting a bare-name binding. If it identifies a listed Windows principal, require the explicit spelling and apply its protection rules. Keep accepting ordinary domain accounts with colliding names. Test both cases with distinct SIDs.

### 4. MEDIUM — Rows after a refusal can still query the directory and expose a different failure

The README promises that “every later row of the run is refused in the same words.” Both loops call `ValidateTargetMailboxAsync(...)` before they consult the remembered refusal. A later row naming a missing target can therefore query Exchange and AD and report that the target was absent. A protected target can likewise produce an `ExcludedTarget` audit entry. The operator continues receiving directory-derived results after the module has denied access, and the audit gives the wrong reason for stopping that row. [README.md:345](D:/source/ExchangeAdminWeb/README.md:345) · [Mailbox validation:1800](D:/source/ExchangeAdminWeb/Services/MailboxPermissionService.cs:1800) · [Mailbox authorization:1852](D:/source/ExchangeAdminWeb/Services/MailboxPermissionService.cs:1852) · [Calendar validation:500](D:/source/ExchangeAdminWeb/Services/CalendarPermissionService.cs:500) · [Calendar authorization:578](D:/source/ExchangeAdminWeb/Services/CalendarPermissionService.cs:578)

At row entry, check whether the run already holds a refusal. Record that reason and skip validation for the remaining rows. Test a missing or protected target after denial and assert both the audit reason and zero resolver calls.

### 5. LOW — The Windows-principal spelling hint is missing or misleading on common paths

For an on-premises grant to `network` with no matching account, the README says the refusal explains how to name the Windows principal. With the default Prevent Self-Grant setting, the validator returns early with “neither Exchange Online nor the on-premises directory holds” the name. The new hint test explicitly sets `["PreventSelfGrant"] = "false"`. Conversely, the cloud binder appends `WellKnownSpellingHint(identity)` when Exchange Online has no recipient, inviting a retry with a SID or full name that the cloud path also submits to `Get-Recipient`. [README.md:439](D:/source/ExchangeAdminWeb/README.md:439) · [PermissionValidator.cs:1303](D:/source/ExchangeAdminWeb/Services/PermissionValidator.cs:1303) · [Hint test:368](D:/source/ExchangeAdminWeb/ExchangeAdminWeb.Tests/PermissionCsvRowsByLocationTests.cs:368) · [ExchangeServiceBase.cs:830](D:/source/ExchangeAdminWeb/Services/ExchangeServiceBase.cs:830)

Give guidance specific to the requested operation. For confirmed absence, explain where explicit Windows principals are supported and whether Prevent Self-Grant will refuse the grant. For a cloud mailbox, explain the Exchange Online recipient requirement.

### 6. LOW — The concurrent-save test lost coverage of an editable permission

`ModuleConfig_AGrantMadeElsewhereOnAnAliasThePageDidNotEdit_SurvivesTheSave` still uses `OnPremAlias = "MailboxPermissionsOnPrem"` and calls `OtherInstanceGrants(OnPremAlias, GroupC)`. The page now loads only its current catalog aliases and servicer alias. A regression that overwrote every visible permission from a stale page snapshot could pass this test because the concurrently edited alias never entered that snapshot. The production consequence the test used to guard is a lost access grant. [SettingsConcurrentSaveTests.cs:27](D:/source/ExchangeAdminWeb/ExchangeAdminWeb.Tests/SettingsConcurrentSaveTests.cs:27) · [Concurrent save:200](D:/source/ExchangeAdminWeb/ExchangeAdminWeb.Tests/SettingsConcurrentSaveTests.cs:200) · [ModuleConfig.razor:1403](D:/source/ExchangeAdminWeb/Components/Pages/ModuleConfig.razor:1403)

Use an active pair such as `GroupManagement` and `GroupManagementOnPrem`, and assert that both were loaded before changing one through the other instance. The retired-row preservation case can stand separately.

### 7. LOW — The README overview still implies a separate on-premises access tier

Both feature summaries still say “On-premises mailbox support for authorized power users.” An administrator assessing an upgrade from the overview could reasonably believe the former restriction still applies. The catalog now gives every holder of the respective module permission access to both locations. Replace both bullets with that access rule. [README.md:18](D:/source/ExchangeAdminWeb/README.md:18) · [README.md:29](D:/source/ExchangeAdminWeb/README.md:29) · [Mailbox policy:208](D:/source/ExchangeAdminWeb/Modules/ModuleCatalog.cs:208) · [Calendar policy:230](D:/source/ExchangeAdminWeb/Modules/ModuleCatalog.cs:230)

**Checked and found sound.** Both main module permissions remain fail-closed. The retired aliases are absent from policy registration, and the inventory and startup SID migration explicitly skip them. Confirming a staged on-premises change asks the main permission again. A missing, throwing, or timed-out row authorization callback produces a refusal. For the traced two-sided Send As failure, the result identifies the side already written and counts the row as failed. [ModuleCatalog.cs:150](D:/source/ExchangeAdminWeb/Modules/ModuleCatalog.cs:150) · [AuthorizationGroupInventory.cs:94](D:/source/ExchangeAdminWeb/Authorization/AuthorizationGroupInventory.cs:94) · [SectionAccessSidMigration.cs:94](D:/source/ExchangeAdminWeb/Services/SectionAccessSidMigration.cs:94) · [AuthorizationRecheck.cs:126](D:/source/ExchangeAdminWeb/Services/AuthorizationRecheck.cs:126) · [Send As result:2291](D:/source/ExchangeAdminWeb/Services/MailboxPermissionService.cs:2291)

This was a static, read-only review of the specified head. No builds, tests, scripts, or network operations were run.

---

## Narrow pass: misreported success and half-written state

1. The first heading in `AGENTS.md` at the review head is `# Agent Guidance`.
2. `git rev-parse 9f37993d` printed `9f37993d314566cfa10fbec67603774a1b0c13ed`.

I found three write-reporting defects in the requested range.

### 1. HIGH — A bare `Users` can grant Full Access to `BUILTIN\Users`

The revised help tells the administrator to select a Windows principal “by its SID or full name.” Consider an on-premises Full Access grant with Prevent Self-Grant off and `Users` entered as the grantee. If the only matching security principal in the forest is `CN=Users,CN=Builtin`, the lookup accepts that group. Exchange receives its GUID, and the success banner says `Users has been granted FullAccess`. An administrator expecting an ordinary group can grant mailbox access to the built-in group without the banner identifying it. [MailboxPermissions.razor:69](D:/source/ExchangeAdminWeb/Components/Pages/MailboxPermissions.razor:69) · [MailboxPermissionService.cs:2472](D:/source/ExchangeAdminWeb/Services/MailboxPermissionService.cs:2472) · [MailboxPermissionOutcome.cs:144](D:/source/ExchangeAdminWeb/Services/MailboxPermissionOutcome.cs:144)

The code knows `S-1-5-32-545` is `BUILTIN\Users`, but checks only the typed spelling. The subsequent directory search includes `"(name={escaped})"`, keeps candidates with `!string.IsNullOrWhiteSpace(candidate.ObjectSid)`, and returns `OnPremGrantee.Bound(account.ObjectGuid)` without checking that SID against the known-principal list. Check the resolved SID before accepting a bare-name binding. If it identifies a built-in principal, refuse the write and show its full name and SID. [ExchangeServiceBase.cs:866](D:/source/ExchangeAdminWeb/Services/ExchangeServiceBase.cs:866) · [SelfGrantDirectory.cs:218](D:/source/ExchangeAdminWeb/Services/SelfGrantDirectory.cs:218) · [ProtectedPrincipalService.cs:1523](D:/source/ExchangeAdminWeb/Services/ProtectedPrincipalService.cs:1523) · [PermissionValidator.cs:449](D:/source/ExchangeAdminWeb/Services/PermissionValidator.cs:449)

### 2. MEDIUM — A mailbox CSV can keep writing after a permission refusal the help says stops the run

The page says permission, “once refused, refuses the rest.” Only the row-routing check remembers a refusal, through `_refusal = await AuthorizationRecheck.RefusalAsync(ask, logger, "a CSV row")`. Both hybrid Send As paths pass the original `reauthorize` callback into `new SendAsOnPrem(...)`, bypassing that stored result. [MailboxPermissions.razor:109](D:/source/ExchangeAdminWeb/Components/Pages/MailboxPermissions.razor:109) · [ExchangeServiceBase.cs:1256](D:/source/ExchangeAdminWeb/Services/ExchangeServiceBase.cs:1256) · [MailboxPermissionService.cs:1879](D:/source/ExchangeAdminWeb/Services/MailboxPermissionService.cs:1879) · [MailboxPermissionService.cs:1903](D:/source/ExchangeAdminWeb/Services/MailboxPermissionService.cs:1903)

For example, row one grants Send As on-premises, then the permission check before its Exchange Online half times out. If the permission service recovers before row two, row two can write. The first row reports its half-applied state, but the documented assurance that later rows were never sent is false. This matters when deciding which rows to retry. Route every per-side check through the same per-run refusal state, and limit “nothing was written” to the side or row it describes. The existing second-side refusal test supplies only one CSV row, so it cannot detect the later write. [README.md:345](D:/source/ExchangeAdminWeb/README.md:345) · [MailboxPermissionService.cs:2212](D:/source/ExchangeAdminWeb/Services/MailboxPermissionService.cs:2212) · [MailboxPermissionSendAsOnPremMailboxTests.cs:2822](D:/source/ExchangeAdminWeb/ExchangeAdminWeb.Tests/MailboxPermissionSendAsOnPremMailboxTests.cs:2822)

### 3. MEDIUM — An unchanged calendar permission can generate a fresh grant notice for a newly supported bare account

Take a real Exchange Online recipient named `network` that already has `Reviewer`. With Prevent Self-Grant enabled and the operator distinct from that recipient, the revised spelling rule lets the single Set proceed. Exchange can explicitly answer that nothing changed. The service preserves that answer with `setResult.WithUnchangedRights([CalendarRight])`, but its message still says `"{user} granted {accessRight} permission"`. The page tests only `if (opResult.Success)` and calls `SendUserNotificationAsync`. The grantee notice is newly reachable for this spelling, and the administrator sees a grant that did not occur. [ExchangeServiceBase.cs:885](D:/source/ExchangeAdminWeb/Services/ExchangeServiceBase.cs:885) · [CalendarPermissionService.cs:147](D:/source/ExchangeAdminWeb/Services/CalendarPermissionService.cs:147) · [CalendarPermissionService.cs:154](D:/source/ExchangeAdminWeb/Services/CalendarPermissionService.cs:154) · [CalendarPermissions.razor:524](D:/source/ExchangeAdminWeb/Components/Pages/CalendarPermissions.razor:524)

Use the existing `UnchangedRights` result for the single-change banner, audit detail, and notification decision. The calendar CSV path already shows the intended behavior with “No change” and suppresses the change notice. [CalendarPermissionService.cs:652](D:/source/ExchangeAdminWeb/Services/CalendarPermissionService.cs:652) · [CalendarPermissionService.cs:668](D:/source/ExchangeAdminWeb/Services/CalendarPermissionService.cs:668)

**Checked and found sound.** In both CSV services, a refusal at the row-routing check precedes the write, records `mutationAttempted = false`, and leaves earlier successful rows counted. For hybrid Send As, the second-side transport-loss path preserves an unknown outcome, and the side audit files it as `Undetermined`. I found no changed Microsoft Graph or secret-vault mutation in this range. This was a static, read-only review. No builds, tests, scripts, or network calls were run.