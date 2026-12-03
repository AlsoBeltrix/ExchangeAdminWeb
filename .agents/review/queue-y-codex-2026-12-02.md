# Package Y, merge 5c3f21b2 - Codex review, verbatim (two passes)

Reviewer: codex-commercial / `gpt-6.2-astra` / xhigh; read-only, blind; base 7cbbd618 .. head 5c3f21b2; 2026-12-02; a general pass and a narrow write pass. Triage: `.agents/review/reviewer-comparison.md`.

---

## General pass

1. The first heading in `AGENTS.md` at the requested head is `# Agent Guidance`.
2. `git rev-parse 5c3f21b2` printed `5c3f21b26ba1e972c3b005ab2e1efbfdda492de4`.

**The range has one HIGH finding.** Cancelling a combined permission removal can now leave Send As in place after Full Access has been removed.

### 1. HIGH — Cancellation can split a combined Full Access and Send As change

Select both rights on a synced on-premises mailbox, then leave the page after Full Access is removed but before the Send As command. If authorization still passes, the new helper reaches `if (cancellationToken.IsCancellationRequested)` and returns `"the change was cancelled before {write}"` when `first` is false. The on-premises Send As removal is skipped, and its unsettled result also prevents the Exchange Online removal. The grantee retains Send As. The result does identify Full Access as applied, but the range introduces a partial removal where the base continued. The documented boundary is “A single change can be cancelled up to its first write.” [MailboxPermissionService.cs:931](<D:/source/ExchangeAdminWeb/Services/MailboxPermissionService.cs:931>) · [removal caller:3030](<D:/source/ExchangeAdminWeb/Services/MailboxPermissionService.cs:3030>) · [cloud decision:2636](<D:/source/ExchangeAdminWeb/Services/MailboxPermissionService.cs:2636>) · [README.md:460](<D:/source/ExchangeAdminWeb/README.md:460>)

Use `submission.Submitted` to decide whether cancellation still applies. Keep the authorization check before **every** write. Test both grant and removal with cancellation immediately after Full Access, asserting the resulting rights on both sides. Also cover the converse case: an on-premises read can return `Unchanged`, making Exchange Online the first actual write. Both cloud continuations already omitted the activity token at base, so that case can still write after cancellation. [Grant continuation:2927](<D:/source/ExchangeAdminWeb/Services/MailboxPermissionService.cs:2927>) · [removal continuation:3085](<D:/source/ExchangeAdminWeb/Services/MailboxPermissionService.cs:3085>)

### 2. MEDIUM — A configuration read failure is reported as a missing Graph secret ID

If a module has a valid secret ID but its configuration database becomes unreadable during an operation, `ReadModuleConfig` catches the exception and returns `new(StringComparer.OrdinalIgnoreCase)`. `GetClientAsync` interprets the empty dictionary as `GraphClientFailure.SecretIdNotSet`. The three changed callers now tell the operator to set the ID in Module Config. The write is safely refused, but the new diagnosis directs an administrator to change a valid credential setting during a database outage. Use `TryGetModuleConfig` once and distinguish a failed read from a successful read with no usable ID. [ModuleConfigService.cs:376](<D:/source/ExchangeAdminWeb/Services/ModuleConfigService.cs:376>) · [GraphClientFactory.cs:95](<D:/source/ExchangeAdminWeb/Services/GraphClientFactory.cs:95>) · [MfaResetService.cs:23](<D:/source/ExchangeAdminWeb/Services/MfaResetService.cs:23>) · [RiskyUsersService.cs:28](<D:/source/ExchangeAdminWeb/Services/RiskyUsersService.cs:28>) · [IntuneDeviceService.cs:27](<D:/source/ExchangeAdminWeb/Services/IntuneDeviceService.cs:27>)

### 3. LOW — The vault refusal names the wrong client on Delinea Platform

When a Platform vault does not return the configured secret, the new diagnostic tells the operator to verify that “the Delinea SDK client can view it.” The Platform request authenticates with `"client_id", _apiUsername` and scope `xpmheadless`. The `sdk-client-` identity belongs to the other vault mode. An administrator following the message can investigate or grant access to the wrong identity. Name the configured Platform client on that branch, or use “the configured vault client” for both. [GraphClientFactory.cs:46](<D:/source/ExchangeAdminWeb/Services/GraphClientFactory.cs:46>) · [DelineaService.cs:123](<D:/source/ExchangeAdminWeb/Services/DelineaService.cs:123>)

### 4. LOW — A logging failure can replace the MFA refusal

The new catch calls `_logger.LogWarning(..., ex.Message)` before `throw;`. If the warning provider throws, the original credential refusal never reaches the caller. A lookup then surfaces the logging error, and a reset can lose its specific “nothing was reset” result. Make this diagnostic write best-effort and preserve the original exception. [MfaResetService.cs:25](<D:/source/ExchangeAdminWeb/Services/MfaResetService.cs:25>) · [reset failure handling:111](<D:/source/ExchangeAdminWeb/Services/MfaResetService.cs:111>)

### 5. LOW — The new secret-disclosure test removes the value it claims to protect

The only new fixture that returns secret fields sets `["Client Secret"] = ""`. It then asserts `DoesNotContain(GraphVaultHarness.ClientSecretValue, refusal.Message)`. None of the three cases supplies that value to the failing lookup. The MFA log assertion also accepts any warning containing the refusal, including one with sensitive text appended. Keep a distinctive client-secret value, remove `Tenant ID` to trigger the incomplete-secret path, and check every captured warning as well as the exception. I found no secret value in the changed production messages or logging call. [GraphClientCallerRefusalTests.cs:78](<D:/source/ExchangeAdminWeb/ExchangeAdminWeb.Tests/GraphClientCallerRefusalTests.cs:78>) · [assertions:107](<D:/source/ExchangeAdminWeb/ExchangeAdminWeb.Tests/GraphClientCallerRefusalTests.cs:107>)

### 6. LOW — The README’s subject rule misses the Send As follow-up

The new text says “Every administrator mail has one shape” beginning `[Admin]`. When only one side of a synced mailbox’s Send As change is settled, the application also sends administrators a separate subject beginning `"[Exchange Admin] FOLLOW-UP - Send As"`. An inbox rule based on the README can miss the message naming the outstanding repair. Scope the README statement to ordinary operation notifications and document the follow-up prefix. [README.md:3286](<D:/source/ExchangeAdminWeb/README.md:3286>) · [follow-up dispatch:1144](<D:/source/ExchangeAdminWeb/Services/MailboxPermissionService.cs:1144>) · [EmailService.cs:1341](<D:/source/ExchangeAdminWeb/Services/EmailService.cs:1341>)

### 7. LOW — The displayed app version cannot distinguish the two builds

The shared mail renderer and navigation guard changed, but base and head both declare `<VersionPrefix>2.37.70</VersionPrefix>` and disable the source revision in the informational version. Both builds display `v2.37.70`, so an operator cannot use the sidebar to verify which shared behavior is deployed. Bump the base, assembly and file versions together as the repository’s shared-infrastructure rule requires. [ExchangeAdminWeb.csproj:11](<D:/source/ExchangeAdminWeb/ExchangeAdminWeb.csproj:11>) · [BuildInfo.cs:11](<D:/source/ExchangeAdminWeb/BuildInfo.cs:11>) · [ProjectConstitution.md:114](<D:/source/ExchangeAdminWeb/docs/ProjectConstitution.md:114>)

### Checked and sound

- All seven migrated calls preserve the configured administrator recipients, mailbox and affected-user ordering, permission text, ticket and error detail. Failed and unconfirmed permission operations retain `FAILED`, and unconfirmed actions retain `_UNCONFIRMED`. The shared renderer HTML-encodes row names, values and error text before inserting `<br>`. The grantee and mailbox-owner mail paths retain their previous behavior.
- The tripwire can fail on restoration of the deleted overload. Its parameter prefix matches the removed signature, its return type matches `Task`, and restoring the public overload also breaks the one-overload assertion. [SharedPieceTripwireTests.cs:423](<D:/source/ExchangeAdminWeb/ExchangeAdminWeb.Tests/SharedPieceTripwireTests.cs:423>)
- On the path that needs an on-premises Send As write, both grant and removal ask authorization after reading the entries. No await separates the final claim from issuing the command. An unreadable first-write check refuses with “Nothing was written.” An authorization refusal after Full Access preserves the applied right in the partial result.
- All three changed Graph services refuse before issuing a Graph write when no client is available. Both Account Lockout buttons use the trimmed, ordinal case-insensitive phrase and retain their ticket and scope checks. The revised leave-prompt sentence matches the README, and its selection still follows the activity’s cancellation setting.

This was a blind, static review of the local base-to-head range. I made no repository changes and ran no builds, tests, scripts or network operations.

---

## Narrow write pass

1. First heading in `AGENTS.md` at the reviewed head: `# Agent Guidance`
2. `git rev-parse 5c3f21b2` printed `5c3f21b26ba1e972c3b005ab2e1efbfdda492de4`

I found two write-reporting defects in the new administrator mail format. I found no newly introduced path that silently leaves a hybrid permission change half-written.

### 1. A lost Exchange reply enters the shared `[Admin]` mail format as `FAILED` — MEDIUM

If Exchange applies a calendar removal and the connection drops before the reply arrives, the audit row correctly records `Undetermined`. The administrator receives `[Admin] RemoveCalendar_UNCONFIRMED - FAILED`, with `FAILED` repeated in the Status row. The action suffix warns a reader, but an administrator triaging by Status sees a definite failure for a removal that may already have taken effect.

The changed notifier passes `action + UnconfirmedSuffix, false, ticket` and ends the call with `AdminMailRows(target, user, permissionType), detail)`. That leaves `outcomeUnknown` at its default of `false`. The shared renderer chooses `success ? "SUCCESS" : unconfirmed ? "NOT CONFIRMED" : "FAILED"`. The legacy permission mail already used `FAILED`; this range carries that ambiguity into the shared status field and adds a test explicitly requiring it. [PermissionChangeNotifier.cs, lines 49–52](D:/source/ExchangeAdminWeb/Services/PermissionChangeNotifier.cs:49) · [EmailService.cs, lines 169–175](D:/source/ExchangeAdminWeb/Services/EmailService.cs:169) · [PermissionChangeFailure.cs, lines 282–283](D:/source/ExchangeAdminWeb/Services/PermissionChangeFailure.cs:282) · [PermissionPagesSelfGrantTests.cs, line 2194](D:/source/ExchangeAdminWeb/ExchangeAdminWeb.Tests/PermissionPagesSelfGrantTests.cs:2194)

Pass `outcomeUnknown: true` from the undetermined notifier, `opResult.Unconfirmed` from single changes, and `bulk.AnyUnconfirmed` from CSV runs. Keep the per-row details. Update the test and README to expect `NOT CONFIRMED` for a lost reply. [CalendarPermissions.razor, lines 528–533](D:/source/ExchangeAdminWeb/Components/Pages/CalendarPermissions.razor:528) · [MailboxPermissions.razor, lines 808–812](D:/source/ExchangeAdminWeb/Components/Pages/MailboxPermissions.razor:808) · [README.md, lines 3286–3290](D:/source/ExchangeAdminWeb/README.md:3286)

### 2. The new action heading presents an already-absent Full Access entry as a completed removal — LOW

Remove Full Access on-premises when the trustee’s explicit entry is already absent. Exchange can return a warning that the entry could not be removed because it was absent. The service preserves that distinction with `RightOutcome.Ok(right, unchanged: ExchangeNoChangeWarning.SaysNothingChanged(ps))`. The page nevertheless sends `opResult.Success, ticket` and `opResult.Success ? null : opResult.Message`. For Full Access alone, the permission row says only `FullAccess`. The new heading consequently reads `✓ OnPrem_RemoveFullAccess`, with no indication anywhere in the mail that this run removed nothing. The directory is already in the requested state, which limits the impact to the administrator’s record of when access was removed. [MailboxPermissionService.cs, lines 1937–1942](D:/source/ExchangeAdminWeb/Services/MailboxPermissionService.cs:1937) · [MailboxPermissions.razor, lines 969–974](D:/source/ExchangeAdminWeb/Components/Pages/MailboxPermissions.razor:969) · [EmailService.cs, lines 171–176](D:/source/ExchangeAdminWeb/Services/EmailService.cs:171)

Use the existing `UnchangedRights` when composing the mail. Show `NO CHANGE` when every requested right was already in the desired state, and name the changed and unchanged rights separately for a mixed result. The existing on-premises test already supplies the absent-entry warning and expects the page to say `No change`. [MailboxPermissionSendAsOnPremMailboxTests.cs, lines 409–427](D:/source/ExchangeAdminWeb/ExchangeAdminWeb.Tests/MailboxPermissionSendAsOnPremMailboxTests.cs:409)

**Checked and found sound.** When the on-premises Send As read finds that a write is needed, cancellation during the final authorization check stops that first command before submission. If Full Access has already been written and the Send As check then refuses, the result preserves Full Access and identifies the unsent right. I also checked that MFA Reset, Risky Users, and Intune acquire their Graph client before issuing the affected write. If Intune succeeds and credential acquisition for the subsequent Entra removal fails, the page retains the Intune result and reports the Entra failure separately. The changed vault interactions read credentials. [MailboxPermissionService.cs, lines 926–941](D:/source/ExchangeAdminWeb/Services/MailboxPermissionService.cs:926) · [MailboxPermissionOutcome.cs, lines 123–134](D:/source/ExchangeAdminWeb/Services/MailboxPermissionOutcome.cs:123) · [IntuneDevices.razor, lines 1339–1362](D:/source/ExchangeAdminWeb/Components/Pages/IntuneDevices.razor:1339)

This was a local, read-only review of the specified Git objects. I ran no builds, tests, or scripts, used no network, and changed no files.
