# Re-check before write, second half of the first batch (merge 3cdb1f88) - two reviews by Codex, 2026-12-01

Reviewer: codex-commercial (codex-cli 0.172.0) / dispatched `gpt-6.2-astra` (the envelope carries no resolved
id) / xhigh / standard. Read-only, blind (told not to read state, the token log, `.agents/review/` or any plan).
Range: base 76bc5df4 .. head f2b2103c00221fb214e701dc4daa0e3e92ca0281. Capability proof passed in both.
General pass finished 2026-12-01T17:14:14Z (3.64M in (3.46M cached), 12.1K out); narrow pass on writes finished 2026-12-01T17:21:17Z (3.21M in (3.07M cached), 9.8K out).
The supervisor's triage is in `.agents/review/reviewer-comparison.md`. Both answers follow, verbatim.

---

## General pass
1. The first heading in `AGENTS.md` at the requested head is `# Agent Guidance`.
2. `git rev-parse f2b2103c` printed `f2b2103c00221fb214e701dc4daa0e3e92ca0281`.

**I found two high-severity defects.** A queued Graph write can still run after its circuit is revoked, and an AD attribute save can combine permissions from two different allowlist configurations. I also found errors in refusal handling and administrator reporting.

### 1. HIGH — A Graph write can use an authorization decision made before circuit revocation

The final circuit check runs on a worker. The new helper uses `var asking = Task.Run(ask)` and `await asking.WaitAsync(bound)`. Its last revocation read is `return _revocation.IsRevoked ? Refused(_policies[0]) : new Decision(...)`. The Intune service subsequently resumes and executes `return await send(client, token)`. [AuthorizationRecheck.cs, lines 88–91](/D:/source/ExchangeAdminWeb/Services/AuthorizationRecheck.cs:88) · [Final revocation read, line 332](/D:/source/ExchangeAdminWeb/Services/AuthorizationRecheck.cs:332) · [IntuneDeviceService.cs, lines 235–238](/D:/source/ExchangeAdminWeb/Services/IntuneDeviceService.cs:235)

If the Blazor dispatcher is busy when the worker grants a wipe, the continuation that sends it can remain queued. Background revalidation can mark the circuit revoked during that interval. When the continuation resumes, it sends the wipe with the earlier grant. The inbound circuit gate checks incoming activities, so it does not intercept the continuation of this already-running event. Moving the formerly synchronous decision onto the pool introduces this scheduling window even when every store answers synchronously. [CircuitRevocationGate.cs, lines 120–129](/D:/source/ExchangeAdminWeb/Authorization/CircuitRevocationGate.cs:120)

Tie the final revocation check to request submission on the sending path. A regression test should hold the send continuation, mark the circuit revoked after the worker grants access, release the continuation, and assert that the HTTP handler received zero writes.

### 2. HIGH — An AD save can clear an attribute under a configuration that forbids clearing it

The save initially runs `ValidateProposedValues(proposedValues, allowlist)`. Its new final check receives only `prepared.Changes.Select(change => change.Name)`. It loads the current rows, checks presence and level, then sends the already-prepared values. The rule `if (!attr.AllowClear)` runs only against the initial rows. [ADAttributeEditorService.cs, lines 1138–1149](/D:/source/ExchangeAdminWeb/Services/ADAttributeEditorService.cs:1138) · [Initial validation, line 1195](/D:/source/ExchangeAdminWeb/Services/ADAttributeEditorService.cs:1195) · [Preparation and submission, lines 1267–1293](/D:/source/ExchangeAdminWeb/Services/ADAttributeEditorService.cs:1267) · [Clear validation, lines 2339–2345](/D:/source/ExchangeAdminWeb/Services/ADAttributeEditorService.cs:2339)

For example, a level-3 operator starts clearing a level-3 attribute that permits clearing. During preparation, the administrator changes the row to level 1 with clearing forbidden, and the operator loses level 3 while retaining level 1. The base would refuse because the operator no longer meets the original level. The head accepts the new lower level and sends the clear permitted by the old row. AD loses the value despite the current rule.

Validate the actual prepared names **and values** against the same fresh rows used for the final level decision. Cover a concurrent change to both `Level` and `AllowClear` in one test.

### 3. MEDIUM — The Entra removal can report that an already-accepted Intune action was refused

The protected-user refusal embeds `"{ActionLabel(action)} is not permitted."` The optional Entra removal reuses that message through `EntraRemovalPermission().ForTarget(primaryUser)`. Its audit writes `entraOutcome.Message` as the error, also discarding the matched-rule detail in `WriteRefusal.Recorded`. [IntuneDevices.razor, lines 1026–1029](/D:/source/ExchangeAdminWeb/Components/Pages/IntuneDevices.razor:1026) · [Second authority, lines 1164–1166](/D:/source/ExchangeAdminWeb/Components/Pages/IntuneDevices.razor:1164) · [Entra audit, lines 1208–1216](/D:/source/ExchangeAdminWeb/Components/Pages/IntuneDevices.razor:1208)

The new test demonstrates the exact condition. Intune accepts the retire, the servicer grant disappears before the Entra DELETE, and the Entra audit and screen both say **“Retire is not permitted.”** The device is queued for retirement and its Entra object still exists. The test explicitly requires the misleading sentence. [IntuneDevicesRecheckBeforeWriteTests.cs, lines 416–441](/D:/source/ExchangeAdminWeb/ExchangeAdminWeb.Tests/IntuneDevicesRecheckBeforeWriteTests.cs:416)

Give the second write its own refusal wording, preserve the matched rules in its audit, and assert both outcomes independently: retire queued, Entra object removal refused.

### 4. MEDIUM — An unconfirmed MFA deletion is still announced as a definite failure

The service supplies `"MFA reset finished without removing every method."` before it checks for unknown outcomes. It then appends `CouldNotBeConfirmed`. The mail receives `completedOk == false`, which renders `FAILED` in both the subject and the body’s Status row. The added Outcome row cannot resolve those contradictory verdicts. [MfaResetService.cs, line 183](/D:/source/ExchangeAdminWeb/Services/MfaResetService.cs:183) · [Message construction, lines 248–254](/D:/source/ExchangeAdminWeb/Services/MfaResetService.cs:248) · [MfaReset.razor, lines 533–541](/D:/source/ExchangeAdminWeb/Components/Pages/MfaReset.razor:533) · [EmailService.cs, line 215](/D:/source/ExchangeAdminWeb/Services/EmailService.cs:215) · [Mail status, line 241](/D:/source/ExchangeAdminWeb/Services/EmailService.cs:241)

If Graph applies a delete and its gateway returns 504, every method may be gone. The audit correctly files `Undetermined`, yet the banner asserts that some removal failed. The new test requires that assertion. The confirmation help also promises `"This will remove @methods.Count authentication method(s)"`, although the README describes partial and unknown outcomes. [MfaResetRecheckBeforeWriteTests.cs, lines 473–486](/D:/source/ExchangeAdminWeb/ExchangeAdminWeb.Tests/MfaResetRecheckBeforeWriteTests.cs:473) · [Confirmation help, line 76](/D:/source/ExchangeAdminWeb/Components/Pages/MfaReset.razor:76) · [README, lines 757–765](/D:/source/ExchangeAdminWeb/README.md:757)

Carry `Undetermined` through the banner and mail status, label the count as *confirmed removals*, and tell the operator to list the methods again. Describe the confirmation count as the number of methods the reset will attempt.

### 5. MEDIUM — A second store read can give the wrong reason for an authorization refusal

The handler first calls `_enablement.IsModuleEnabled(module.Id)` and, after a negative answer, calls `_enablement.TryGetModuleEnabled(module.Id, out _)`. It likewise calls `GetGroupsForSection(...)` and then, for an empty result, `TryGetSectionAccess(out _, out _)`. The second call reads the store again. [GroupAuthorizationHandler.cs, lines 70–86](/D:/source/ExchangeAdminWeb/Authorization/GroupAuthorizationHandler.cs:70) · [Section-access checks, lines 98–119](/D:/source/ExchangeAdminWeb/Authorization/GroupAuthorizationHandler.cs:98) · [SectionAccessService.cs, lines 191–196](/D:/source/ExchangeAdminWeb/Services/SectionAccessService.cs:191)

If the first read fails transiently and the second succeeds, an enabled module can be reported as disabled, or a populated section as having no groups. Access stays closed, but the operator and audit receive a definite denial for a check that could not be made. The new integration tests set `ReadsFail = true` across both calls, so they miss this case. [UnreadableAuthorizationStoreRecheckTests.cs, lines 90–95](/D:/source/ExchangeAdminWeb/ExchangeAdminWeb.Tests/UnreadableAuthorizationStoreRecheckTests.cs:90)

Return readability and the effective decision from one store snapshot. `TryGetModuleEnabled` already does this for the module and its parents. Test a single failed read followed by recovery.

### 6. MEDIUM — An unreadable servicer grant is recorded as a protected-target violation

The final target check uses `return note is null ? (null, _notServiced) : (note, null)`. The servicer lookup returns the same denial for an empty group list and a read exception. Consequently the new check cannot distinguish a withdrawn grant from a store it could not read. [AuthorizationRecheck.cs, lines 398–405](/D:/source/ExchangeAdminWeb/Services/AuthorizationRecheck.cs:398) · [ProtectedPrincipalServicerService.cs, lines 104–110](/D:/source/ExchangeAdminWeb/Services/ProtectedPrincipalServicerService.cs:104) · [Exception handling, lines 141–145](/D:/source/ExchangeAdminWeb/Services/ProtectedPrincipalServicerService.cs:141)

If the module policy read succeeds and the subsequent servicer read fails, MFA Reset records `ProtectedPrincipalCheck` and emails administrators about a protected-user attempt. The operator may still hold the grant. The new test explicitly expects `ProtectedPrincipalCheck` for that outage, while the README promises that unreadable access settings are reported as an uncompleted check. [AuthorizationRecheckTests.cs, lines 248–261](/D:/source/ExchangeAdminWeb/ExchangeAdminWeb.Tests/AuthorizationRecheckTests.cs:248) · [MfaReset.razor, lines 396–404](/D:/source/ExchangeAdminWeb/Components/Pages/MfaReset.razor:396) · [README, lines 747–754](/D:/source/ExchangeAdminWeb/README.md:747)

Return granted, denied, or unreadable from the servicer lookup. Both latter outcomes should stop the write, with the unreadable result using the authorization-check failure record.

### 7. MEDIUM — The editor and undo still discard unreadable results during their initial level checks

The editor calculates its initial level with `(await AuthorizationService.AuthorizeAsync(user, policy)).Succeeded`. Event Log does the same for `_undoMaxLevel`, outside the new bounded permission check. Undo also maps a false `IsModuleEnabled("ADAttributeEditor")` directly to `ModuleDisabled`. [ADAttributeEditor.razor, lines 459–461](/D:/source/ExchangeAdminWeb/Components/Pages/ADAttributeEditor.razor:459) · [Save path, line 592](/D:/source/ExchangeAdminWeb/Components/Pages/ADAttributeEditor.razor:592) · [AdminEventLog.razor, lines 1215–1221](/D:/source/ExchangeAdminWeb/Components/Pages/AdminEventLog.razor:1215) · [ADAttributeEditorUndoService.cs, lines 317–320](/D:/source/ExchangeAdminWeb/Services/ADAttributeEditorUndoService.cs:317)

If section access becomes unreadable after the page policy passes, the level checks can all return false. The save then records and announces an above-level refusal before it reaches the improved final check. A stalled initial level read also has no shared timeout. This contradicts the changed README’s promise that an unreadable check is identified wherever it occurs. [Level refusal, lines 1184–1189](/D:/source/ExchangeAdminWeb/Services/ADAttributeEditorService.cs:1184) · [README, lines 914–922](/D:/source/ExchangeAdminWeb/README.md:914)

Use the bounded, readability-aware policy evaluation for the initial level calculation as well. Use `TryGetModuleEnabled` for undo’s independent module check.

### 8. MEDIUM — The new authority API accepts missing or failed target evidence

`ForTarget(TargetProtection target) => new(this, target)` performs no runtime validation. `DecideAsync` skips protection entirely when `target` is null. Separately, `CloudUserDecision.ForRecheck` converts `MatchedRules.Count == 0` to `TargetProtection.NotProtected`, including failed resolutions, which also carry an empty rules list. [AuthorizationRecheck.cs, line 287](/D:/source/ExchangeAdminWeb/Services/AuthorizationRecheck.cs:287) · [Decision, lines 323–332](/D:/source/ExchangeAdminWeb/Services/AuthorizationRecheck.cs:323) · [ProtectedPrincipalServicing.cs, lines 109–113](/D:/source/ExchangeAdminWeb/Services/ProtectedPrincipalServicing.cs:109) · [Failed resolutions, lines 155–165](/D:/source/ExchangeAdminWeb/Services/ProtectedPrincipalServicing.cs:155)

A service caller supplying either form can receive a successful write authorization from the operator policy alone. The reviewed production pages check the protection result before conversion, which limits the current exposure to the shared API. Reject null at construction and allow conversion only from an explicitly successful protection decision. Test unavailable, ambiguous, and missing-target inputs directly.

### Checked and found sound

- The Graph writers take a token before the service authorization check and send with that token. The client rejects a token obtained from another client. [GraphTokenClient.cs, lines 301–310](/D:/source/ExchangeAdminWeb/Services/GraphTokenClient.cs:301)
- Blocked Senders asks again after borrowing the Exchange Online connection and on an eligible retry. The pool restricts replay to a pre-flight failure and excludes a lost response. [BlockedSenderService.cs, lines 111–126](/D:/source/ExchangeAdminWeb/Services/BlockedSenderService.cs:111) · [ExoConnectionPool.cs, lines 587–600](/D:/source/ExchangeAdminWeb/Services/ExoConnectionPool.cs:587)
- MFA orders the alternate mobile before the primary mobile, checks authority before each DELETE, and preserves separate per-method outcomes when it stops. The audit override files an unknown delete as `Undetermined`. [MfaResetService.cs, lines 116–147](/D:/source/ExchangeAdminWeb/Services/MfaResetService.cs:116) · [Phone ordering, lines 310–324](/D:/source/ExchangeAdminWeb/Services/MfaResetService.cs:310) · [MFA audit fields, lines 304–315](/D:/source/ExchangeAdminWeb/Components/Pages/MfaReset.razor:304)

This was a static review of the specified Git objects. I made no repository changes, ran no builds, tests, or scripts, used no network access, and did not consult the excluded records.

---

## Narrow pass: misreported success and half-written state

**Capability proof**

1. The first heading in `AGENTS.md` at the reviewed head is `# Agent Guidance`.
2. `git rev-parse f2b2103c` printed `f2b2103c00221fb214e701dc4daa0e3e92ca0281`.

I found five reporting defects in the narrow pass.

### 1. HIGH — An unconfirmed MFA reset still tells administrators that removal failed

Suppose a user has one MFA method. Graph deletes it, but the gateway returns `504`. The service correctly marks the method `OutcomeUnknown`, then opens the result with `"MFA reset finished without removing every method."` and reports `"Removed 0 of 1 method(s): none."` Both claims can be false. The audit row is filed `Undetermined`, but its error text repeats that message. The administrator email adds an uncertainty row while its subject and Status row both say `FAILED`. The new test explicitly expects the contradictory opening. An administrator deciding whether the user still has a sign-in method gets different answers from the same operation. [MfaResetService.cs:183](D:/source/ExchangeAdminWeb/Services/MfaResetService.cs:183) · [Removal count:280](D:/source/ExchangeAdminWeb/Services/MfaResetService.cs:280) · [MfaReset.razor:496](D:/source/ExchangeAdminWeb/Components/Pages/MfaReset.razor:496) · [Mail call:536](D:/source/ExchangeAdminWeb/Components/Pages/MfaReset.razor:536) · [Email subject:215](D:/source/ExchangeAdminWeb/Services/EmailService.cs:215) · [Email status:241](D:/source/ExchangeAdminWeb/Services/EmailService.cs:241) · [Test:477](D:/source/ExchangeAdminWeb/ExchangeAdminWeb.Tests/MfaResetRecheckBeforeWriteTests.cs:477)

Use the same three-state outcome for the banner, audit text, and mail. For this case, say “Removal could not be confirmed. Confirmed removals: 0. Unknown: 1. List the user’s methods again.” Test the rendered mail subject and Status row as well as the details passed to the mail service.

### 2. MEDIUM — A refused Entra deletion names the Intune action that already succeeded

Select **Retire** and **also remove the Entra ID device object** for a protected user’s device. If Graph accepts the retire and the servicer grant is withdrawn before the Entra DELETE, the device is queued for retirement and its Entra object remains. The refusal was built with `"{ActionLabel(action)} is not permitted."` for the first action. The second action reuses it through `EntraRemovalPermission().ForTarget(primaryUser)` and returns `refusal.Message` unchanged. The Entra banner, audit error, and notice therefore say **“Retire is not permitted.”** The new test confirms both that only Retire was sent and that the Entra error contains that wording. This can lead an operator to repeat the completed half. [IntuneDevices.razor:1028](D:/source/ExchangeAdminWeb/Components/Pages/IntuneDevices.razor:1028) · [Entra authority:1164](D:/source/ExchangeAdminWeb/Components/Pages/IntuneDevices.razor:1164) · [Refusal text:1313](D:/source/ExchangeAdminWeb/Components/Pages/IntuneDevices.razor:1313) · [Test:431](D:/source/ExchangeAdminWeb/ExchangeAdminWeb.Tests/IntuneDevicesRecheckBeforeWriteTests.cs:431)

Give the Entra step its own protected-target refusal. Report both facts explicitly: “Retire was queued. Entra ID device removal was refused before its DELETE was sent.”

### 3. MEDIUM — A refused AD undo emails a list of attributes as “Reverted”

Start an undo of `title`, then withdraw the operator’s attribute level while the undo prepares. The final check returns before `WritePrepared`, so the directory retains the edited title. This range newly sends a notice for that refusal through `IsTheSavesOwn(refusal)`. The notice builder unconditionally adds `["Reverted"] = string.Join(", ", RevertedAttributes)`. The administrator receives a failed-undo email that nevertheless says **“Reverted: title.”** The test verifies zero AD writes and a failed notice, but does not inspect that detail row. [ADAttributeEditorService.cs:1086](D:/source/ExchangeAdminWeb/Services/ADAttributeEditorService.cs:1086) · [Return before write:1287](D:/source/ExchangeAdminWeb/Services/ADAttributeEditorService.cs:1287) · [Notice detail:107](D:/source/ExchangeAdminWeb/Services/ADAttributeEditorService.cs:107) · [Test:499](D:/source/ExchangeAdminWeb/ExchangeAdminWeb.Tests/ADAttributeEditorRecheckBeforeWriteTests.cs:499)

Populate `Reverted` from confirmed applied changes. For a pre-write refusal, label the list `Requested attributes` and state that no attributes were reverted.

### 4. MEDIUM — The new audit guidance gives a false way to identify a sent Graph write

For protected targets, the README now says the audit row for a sent Risky Users or Intune action “names the grant that held at the last check.” If Graph accepts a remediation or queues a wipe and the connection drops before the response arrives, both pages skip `servicedAuditDetail = authority.ServicedNote`. Their catches call `Refuse(ex.Message, ex.Message)`, which writes a failed row without the grant. For a wipe with Entra removal selected, the wipe can consequently be queued while the Entra step is never reached. The binary transport-failure handling predates the range. The new guidance makes it worse by promising evidence of submission that this path never records. [README.md:1253](D:/source/ExchangeAdminWeb/README.md:1253) · [README.md:1344](D:/source/ExchangeAdminWeb/README.md:1344) · [RiskyUsers.razor:974](D:/source/ExchangeAdminWeb/Components/Pages/RiskyUsers.razor:974) · [Risky Users catch:989](D:/source/ExchangeAdminWeb/Components/Pages/RiskyUsers.razor:989) · [IntuneDevices.razor:1154](D:/source/ExchangeAdminWeb/Components/Pages/IntuneDevices.razor:1154) · [Intune catch:1222](D:/source/ExchangeAdminWeb/Components/Pages/IntuneDevices.razor:1222)

Carry the final grant into the result at the point of dispatch. A lost reply should produce an `Undetermined` row with that grant. When a second step was selected, also record whether it was sent.

### 5. LOW — The MFA README describes a mid-reset refusal as having attempted nothing

The README says permission can go “between deletes,” then says the audit record shows “that nothing was attempted (`mutationAttempted: false`).” If the first delete succeeds and the next authorization check times out, the code correctly preserves the first removal. Only `reset.RefusedBeforeAnyDelete` takes the plain-refusal path. The partial result instead records `removedMethods` and `notAttemptedMethods`. An administrator following the README could exclude this real partial reset from an audit query. [README.md:747](D:/source/ExchangeAdminWeb/README.md:747) · [MfaReset.razor:480](D:/source/ExchangeAdminWeb/Components/Pages/MfaReset.razor:480) · [Per-method audit fields:309](D:/source/ExchangeAdminWeb/Components/Pages/MfaReset.razor:309)

Limit the `mutationAttempted: false` description to refusals before the first DELETE. For a later refusal, direct readers to the per-method fields.

**Checked and found sound.** The MFA loop preserves earlier confirmed deletions when a later check refuses, and a token-renewal failure between deletes leaves the next method unattempted. Intune waits for first-step success before starting optional Entra removal and records the two steps separately when both return results. The AD editor reaches its single `Set-ADUser` command only after the final check and reads back the changed attributes. Blocked Senders distinguishes cancellation before submission from abandoning the wait after submission. I found no changed secret-vault write in the range.

This was a static, read-only review of the specified head. I ran no builds, tests, or repository scripts and used no network access.