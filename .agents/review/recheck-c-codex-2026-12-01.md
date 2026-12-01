# Re-check repairs (merge 802d745e) - two reviews by Codex, 2026-12-01

Reviewer: codex-commercial (codex-cli 0.172.0) / dispatched `gpt-6.2-astra` (the envelope carries no resolved
id) / xhigh / standard. Read-only, blind. Range: base 0becd00b .. head 791654bc1d13f3f00a659b5e184ca62ca29f5231.
Capability proof passed in both. General pass: 4.48M in (4.32M cached), 12.9K out; narrow pass on writes: 2.37M in (2.24M cached), 9.8K out.
The supervisor's triage is in `.agents/review/reviewer-comparison.md`. Both answers follow, verbatim.

---

## General pass
**Capability proof**

1. The first heading in `AGENTS.md` at the reviewed head is `# Agent Guidance`.
2. `git rev-parse 791654bc` printed `791654bc1d13f3f00a659b5e184ca62ca29f5231`.

**The range has defects.** The highest-impact findings concern which AD account receives a write, whether a revoked circuit can still issue one, and what an operator is told after a device wipe may already have been accepted.

### 1. HIGH — An AD save can modify a different account from the one it checked

The range adds value validation after the target has been re-read, widening the interval between identity verification and the write. The service retains the verified GUID, but `Set-ADUser` still uses `.AddParameter("Identity", target.DistinguishedName)`. Only the subsequent read-back uses `.AddParameter("Identity", objectGuid)`. If the original account is renamed and another account takes its DN during validation, the replacement receives the edit. The read-back then checks the original account and can report an unconfirmed save while the replacement remains modified. Require the verified GUID for the write, retain the search-base check, and refuse before issuing the command if identity or scope can no longer be established. [Final validation](/D:/source/ExchangeAdminWeb/Services/ADAttributeEditorService.cs:1309) · [Write identity](/D:/source/ExchangeAdminWeb/Services/ADAttributeEditorService.cs:1724) · [Read-back identity](/D:/source/ExchangeAdminWeb/Services/ADAttributeEditorService.cs:1853)

### 2. HIGH — Revocation and command submission can still occur in the wrong order

`SendAsync` reads `authority!.RefusalAtIssue()` at line 85 and calls `await send()` at line 88. The lock inside `IsRevoked` has already been released. There is real work in that interval before transport submission. For example, the Graph client calls `JsonSerializer.Serialize(body)` before `_httpClient.SendAsync(...)`, and the AD worker builds the PowerShell command before `ps.Invoke()`. Another thread can complete `TryRevoke` during that work, after which the privileged command still starts. Prepare the request first and order revocation and the final submission claim through the same synchronization mechanism. The lock need only cover handoff, not the remote operation. [Send helper](/D:/source/ExchangeAdminWeb/Services/AuthorizationRecheck.cs:85) · [Revocation lock](/D:/source/ExchangeAdminWeb/Authorization/CircuitRevocation.cs:57) · [Graph submission](/D:/source/ExchangeAdminWeb/Services/GraphTokenClient.cs:204) · [AD submission](/D:/source/ExchangeAdminWeb/Services/ADAttributeEditorService.cs:1744)

### 3. HIGH — A possibly accepted wipe tells the operator that nothing changed

If Graph accepts a wipe and the reply is lost, the new result has `OutcomeUnknown: true` and `Success == false`. With the user-notification box checked, the page passes only `applied.Success` to the notification decision. The screen and audit row then say **“the action did not succeed, so nothing changed for them.”** For a macOS wipe, `applied.Success ? wipeOptions?.MacOsUnlockCode : null` also suppresses the one-time recovery PIN, and cleanup clears the input. The device may subsequently wipe and require that PIN. Pass the full outcome through both decisions. Explain that user mail was withheld pending confirmation, and let the operator record the submitted PIN once when the wipe may have been accepted. [Outcome handling](/D:/source/ExchangeAdminWeb/Components/Pages/IntuneDevices.razor:1191) · [PIN handling](/D:/source/ExchangeAdminWeb/Components/Pages/IntuneDevices.razor:1202) · [Operator message](/D:/source/ExchangeAdminWeb/Components/Pages/IntuneDevices.razor:1407) · [PIN cleanup](/D:/source/ExchangeAdminWeb/Components/Pages/IntuneDevices.razor:726)

### 4. MEDIUM — An unconfirmed Entra deletion is displayed as an object that still exists

When the Intune record deletion succeeds and the accompanying Entra DELETE loses its reply, the page calls `IntuneMessageFor(action, applied.Message, entraResult?.Success == true)`. That selects the first action’s text, **“the device's Entra ID object still exists,”** directly above the second action’s message that removal could not be confirmed. An administrator cannot rely on the displayed directory state. Give the first result a neutral message about the confirmed Intune deletion whenever the separate Entra request has an unknown outcome. [Combined result](/D:/source/ExchangeAdminWeb/Components/Pages/IntuneDevices.razor:1197) · [Message selection](/D:/source/ExchangeAdminWeb/Components/Pages/IntuneDevices.razor:1449) · [Displayed claim](/D:/source/ExchangeAdminWeb/Services/IntuneDeviceService.cs:277)

### 5. MEDIUM — Administrator email labels unconfirmed Graph writes `FAILED`

Risky Users, the primary Intune action, and the accompanying Entra removal all omit the new email argument `outcomeUnknown`. Its default is `false`, and the formatter chooses `unconfirmed ? "NOT CONFIRMED" : "FAILED"`. A lost reply or HTTP 504 therefore produces an `Undetermined` audit row and a `FAILED` email subject and status for the same request. An administrator acting from email could repeat a write that landed. Pass each action’s own `OutcomeUnknown` to its notification, as MFA Reset already does. [Risky Users mail](/D:/source/ExchangeAdminWeb/Components/Pages/RiskyUsers.razor:1039) · [Intune mail](/D:/source/ExchangeAdminWeb/Components/Pages/IntuneDevices.razor:1273) · [Entra mail](/D:/source/ExchangeAdminWeb/Components/Pages/IntuneDevices.razor:1291) · [Email status](/D:/source/ExchangeAdminWeb/Services/EmailService.cs:233)

### 6. MEDIUM — A partial MFA reset can lose the grant that authorized its completed delete

`RefusalAtIssue()` executes `ServicedNote = null` when it observes revocation. If a protected user’s first method was deleted and revocation lands after the second authorization check grants but before its DELETE starts, stopping that second delete clears the evidence for the first. The page subsequently reads `servicedAuditDetail = authority.ServicedNote`, so the partial-reset row names the removed method but omits the group that authorized its removal. Keep the grant for the last **issued** delete in the reset result, independently of the current attempt’s decision. [Note cleared](/D:/source/ExchangeAdminWeb/Services/AuthorizationRecheck.cs:601) · [Delete issuance](/D:/source/ExchangeAdminWeb/Services/MfaResetService.cs:132) · [Audit attribution](/D:/source/ExchangeAdminWeb/Components/Pages/MfaReset.razor:494)

### 7. MEDIUM — The Graph exception handlers can discard a definitive refusal

The new Risky Users and Intune handlers turn `catch (Exception ex)` into `OutcomeUnknown: true`. A concrete case is HTTP 403 with a JSON body of `{"error":null}`. Graph has answered, but `error.TryGetProperty("code", ...)` throws `InvalidOperationException` on the null element. The parser catches only `JsonException`, so the service reports **“no answer came back from Graph”** and files the refusal as `Undetermined`. A DNS failure for the Graph host after token acquisition can likewise be described as a possibly applied write even though no connection was established. Preserve the HTTP status before parsing optional detail, tolerate unexpected JSON shapes, and distinguish known pre-send failures from lost replies. [Error parser](/D:/source/ExchangeAdminWeb/Services/GraphTokenClient.cs:277) · [Risky Users catch](/D:/source/ExchangeAdminWeb/Services/RiskyUsersService.cs:298) · [Intune catch](/D:/source/ExchangeAdminWeb/Services/IntuneDeviceService.cs:241)

### 8. MEDIUM — An undo can confirm one restored attribute and email that it confirmed none

For a two-attribute undo, suppose the read-back shows `title` restored and `department` different from the requested value. The comparison checks both attributes, but any mismatch returns `new(false, confirmError, null)`. The new notice then receives a confirmed list only when `result.Success` is true and prints **“None - no attribute was confirmed put back.”** That misstates the directory evidence available to the administrator deciding what to repair. Keep the individually confirmed names in the failed result and use them in the notice while retaining the overall failure. [Per-attribute comparison](/D:/source/ExchangeAdminWeb/Services/ADAttributeEditorService.cs:1894) · [Result discarded](/D:/source/ExchangeAdminWeb/Services/ADAttributeEditorService.cs:1777) · [Notice call](/D:/source/ExchangeAdminWeb/Services/ADAttributeEditorService.cs:2611) · [Notice wording](/D:/source/ExchangeAdminWeb/Services/ADAttributeEditorService.cs:116)

### 9. MEDIUM — An unreadable servicer grant still produces different diagnoses depending on when it fails

Blocked Senders’ first check reads only `if (servicer.Allowed)` and otherwise returns `Deny(ProtectedMessage, ...)`. The page records `WriteRefusal.ProtectedPrincipalStep`. The same store failure at the new final check yields `WriteRefusal.NotMade(...)`. AD Attribute Editor lookup and undo preview similarly discard the unreadable flag through `NoteFor(...)`; the preview can also call an unreadable enablement store a disabled module. A legitimate servicer can therefore be directed to investigate their permissions when the store needs repair. Carry the typed unreadable result through these entry points and keep the refusal fail-closed. [Blocked Senders gate](/D:/source/ExchangeAdminWeb/Services/BlockedSenderProtectionGate.cs:214) · [Audit classification](/D:/source/ExchangeAdminWeb/Components/Pages/BlockedSenders.razor:471) · [Final check](/D:/source/ExchangeAdminWeb/Services/AuthorizationRecheck.cs:549) · [Editor lookup](/D:/source/ExchangeAdminWeb/Components/Pages/ADAttributeEditor.razor:385) · [Undo preview](/D:/source/ExchangeAdminWeb/Services/ADAttributeEditorUndoService.cs:84)

### 10. MEDIUM — The MFA confirmation count does not describe the methods the reset will attempt

The changed prompt says **“This will attempt to remove @methods.Count authentication method(s)”**, and the README repeats that guarantee. Execution reads the methods again with `methods = await ReadMethodsAsync(client, userPrincipalName)` and skips methods with no delete endpoint. A newly registered method can be deleted without appearing in the displayed count, and a listed unsupported method receives no attempt. The promise of re-registration at next sign-in is also misleading when a usable method remains. Label the count as the last inventory and explain that execution re-lists supported methods, or bind execution to the reviewed method IDs and require confirmation if they change. [Confirmation](/D:/source/ExchangeAdminWeb/Components/Pages/MfaReset.razor:76) · [Fresh inventory](/D:/source/ExchangeAdminWeb/Services/MfaResetService.cs:84) · [Skipped methods](/D:/source/ExchangeAdminWeb/Services/MfaResetService.cs:109) · [README](/D:/source/ExchangeAdminWeb/README.md:815)

### 11. LOW — The README promises silence for refusals that send administrator mail

The MFA section says an unreadable servicer group **“at any of the checks”** is **“announced to nobody.”** After one DELETE has been sent, only `reset.RefusedBeforeAnyDelete` takes the silent path. The partial reset sends administrator mail. The Intune README makes the same promise, while `if (entraResult != null)` sends a separate Entra notice even for an unreadable-grant refusal before that DELETE. This affects what administrators should expect in their inbox. Document the partial-MFA notification explicitly and apply the intended refusal rule to the separate Entra notice while preserving the notification for the accepted Intune action. [MFA documentation](/D:/source/ExchangeAdminWeb/README.md:805) · [MFA branch](/D:/source/ExchangeAdminWeb/Components/Pages/MfaReset.razor:487) · [Intune documentation](/D:/source/ExchangeAdminWeb/README.md:1407) · [Entra notification condition](/D:/source/ExchangeAdminWeb/Components/Pages/IntuneDevices.razor:1287)

### 12. LOW — The new revocation tests do not reliably exercise the worker handoff

The fixture signals `_granted.Set()` inside the policy callback, then calls `_held.RunUntilHeldAfter(_granted)`. A fast authorization task can complete before its await posts a continuation, leaving the synchronous-send test waiting until `Take()` throws **“Nothing was posted.”** In the pool test, revocation occurs before the held continuation resumes, so moving the final check to immediately *before* queueing the worker would still pass. Use explicit barriers for a completed authorization decision and for a queued worker that has yet to issue the command. That makes the test deterministic and makes incorrect check placement observable. [Test sequencing](/D:/source/ExchangeAdminWeb/ExchangeAdminWeb.Tests/RevokedAfterTheAskTests.cs:29) · [Pool test](/D:/source/ExchangeAdminWeb/ExchangeAdminWeb.Tests/RevokedAfterTheAskTests.cs:75) · [Continuation wait](/D:/source/ExchangeAdminWeb/ExchangeAdminWeb.Tests/HeldContinuations.cs:79)

**Checked and found sound.** The dynamic group handler takes the enablement decision and its failure reason from the same read, and an unreadable section-access store yields an empty grant set. Missing target evidence and unsuccessful cloud-protection decisions are rejected when constructing an authority. The AD final check reuses the value validator for changed rows, including tightened length and clear rules. An unconfirmed primary Intune action skips the optional Entra DELETE. MFA checks each delete separately, and its unconfirmed email uses `NOT CONFIRMED` in both subject and body.

This was a blind static review of the named head against the named base. No files were changed, and no builds, tests, repository scripts, or network requests were run.

---

## Narrow pass: misreported success and half-written state

**Capability proof**

1. The first heading in `AGENTS.md` at the requested head is `# Agent Guidance`.
2. `git rev-parse 791654bc` printed `791654bc1d13f3f00a659b5e184ca62ca29f5231`.

I found six issues in the narrow pass. The most consequential is an Intune wipe whose audit row can say both `Undetermined` and “nothing changed for them.”

### 1. HIGH — A possibly queued wipe is reported as having changed nothing

If Intune accepts a wipe or retire and the reply is lost, the service returns `Success = false` and `OutcomeUnknown = true`. With “Email the user” selected, the page passes only `applied.Success` to the notification decision. It then displays and audits the explanation `"the action did not succeed, so nothing changed for them."` An administrator can give that assurance while the device is waiting to erase itself at its next check-in. [IntuneDevices.razor:1191](D:/source/ExchangeAdminWeb/Components/Pages/IntuneDevices.razor:1191) · [IntuneDevices.razor:1402](D:/source/ExchangeAdminWeb/Components/Pages/IntuneDevices.razor:1402) · [IntuneDevices.razor:1539](D:/source/ExchangeAdminWeb/Components/Pages/IntuneDevices.razor:1539)

Pass the full action outcome into the notification decision. For an unknown outcome, suppress the user email and record “No email was sent because Intune’s acceptance could not be confirmed.”

### 2. HIGH — Administrator mail labels unconfirmed Graph writes `FAILED`

A lost reply or HTTP 504 from a Risky Users remediation, an Intune action, or the optional Entra deletion produces an `Undetermined` audit row. All three administrator mail calls omit `outcomeUnknown`. The mail formatter defaults it to `false` and selects `success ? "SUCCESS" : unconfirmed ? "NOT CONFIRMED" : "FAILED"` for both subject and status row. An administrator triaging by email can retry a destructive action that Graph already accepted, even though the detail text advises checking first. [RiskyUsers.razor:1039](D:/source/ExchangeAdminWeb/Components/Pages/RiskyUsers.razor:1039) · [IntuneDevices.razor:1273](D:/source/ExchangeAdminWeb/Components/Pages/IntuneDevices.razor:1273) · [IntuneDevices.razor:1291](D:/source/ExchangeAdminWeb/Components/Pages/IntuneDevices.razor:1291) · [EmailService.cs:233](D:/source/ExchangeAdminWeb/Services/EmailService.cs:233)

Pass each write’s own `OutcomeUnknown` to its mail call, as MFA Reset already does. For a paired Intune and Entra action, verify each email against its corresponding audit row.

### 3. MEDIUM — AD undo mail discards attributes that the read-back confirmed

Suppose an undo restores `title` and `department`. The read-back finds the requested title, but another writer has already changed the department again. `UnconfirmedWrites` compares each attribute individually. One mismatch makes the save return `new(false, confirmError, null)`, and the notice receives confirmed names only when `result.Success` is true. It therefore says `"None - no attribute was confirmed put back"` even though the title was read back correctly. This hides which part of the reversal still needs attention. [ADAttributeEditorService.cs:1894](D:/source/ExchangeAdminWeb/Services/ADAttributeEditorService.cs:1894) · [ADAttributeEditorService.cs:1777](D:/source/ExchangeAdminWeb/Services/ADAttributeEditorService.cs:1777) · [ADAttributeEditorService.cs:2612](D:/source/ExchangeAdminWeb/Services/ADAttributeEditorService.cs:2612) · [ADAttributeEditorService.cs:116](D:/source/ExchangeAdminWeb/Services/ADAttributeEditorService.cs:116)

Carry the matching and mismatching attribute names out of the read-back. Keep the overall undo incomplete and name the confirmed restorations in the notice. Reserve “no attribute was confirmed” for cases where that is what the read-back established.

### 4. MEDIUM — A paired device deletion says the Entra object survives after its DELETE reply is lost

When deletion of the Intune record succeeds, the page formats its result using `entraResult?.Success == true`. An unconfirmed Entra DELETE takes the same branch as an unselected removal, preserving the sentence `"the device's Entra ID object still exists."` The adjacent Entra result says its removal could not be confirmed. If Graph applied the DELETE before the connection dropped, the first sentence gives the administrator the wrong directory state. [IntuneDevices.razor:1197](D:/source/ExchangeAdminWeb/Components/Pages/IntuneDevices.razor:1197) · [IntuneDevices.razor:1449](D:/source/ExchangeAdminWeb/Components/Pages/IntuneDevices.razor:1449) · [IntuneDeviceService.cs:277](D:/source/ExchangeAdminWeb/Services/IntuneDeviceService.cs:277)

When a companion removal was sent, have the first result say only that the Intune record was deleted. Let the second result report what is known about the Entra object.

### 5. MEDIUM — The Graph exception handlers can turn a definite refusal into a lost reply

A concrete trigger is HTTP `403` with the valid JSON body `{"error":"Forbidden"}`. The client has the response status, but `error.TryGetProperty("code", ...)` throws `InvalidOperationException` because `error` is a string. The parser catches only `JsonException`. The new Risky Users and Intune handlers catch the escaping exception and report `"no answer came back from Graph"` with `OutcomeUnknown: true`. The audit therefore implies the write may have happened when the service received an explicit refusal. The same broad catch also files a DNS failure before the first connection as an undetermined write. [GraphTokenClient.cs:174](D:/source/ExchangeAdminWeb/Services/GraphTokenClient.cs:174) · [GraphTokenClient.cs:212](D:/source/ExchangeAdminWeb/Services/GraphTokenClient.cs:212) · [GraphTokenClient.cs:277](D:/source/ExchangeAdminWeb/Services/GraphTokenClient.cs:277) · [RiskyUsersService.cs:298](D:/source/ExchangeAdminWeb/Services/RiskyUsersService.cs:298) · [IntuneDeviceService.cs:241](D:/source/ExchangeAdminWeb/Services/IntuneDeviceService.cs:241)

Preserve the HTTP status independently of optional error-detail parsing. Classify a proven pre-send failure separately, and use `Undetermined` when transmission may have occurred and no decisive response is available.

### 6. MEDIUM — The MFA confirmation and audit can describe a different set of methods from the one deleted

The changed prompt says `"This will attempt to remove @methods.Count authentication method(s)"`, and the README repeats that promise. Execution reads the methods again. If the administrator reviewed one phone method and the user registers an Authenticator method before execution, the service can delete both. The successful audit takes `removedCount` from the actual run but `methodTypes` from `methodsAtClick`, so it can record two removals while naming only the phone type. Even with a stable list, `if (endpoint == null) continue;` skips a listed kind with no supported DELETE endpoint. [MfaReset.razor:76](D:/source/ExchangeAdminWeb/Components/Pages/MfaReset.razor:76) · [README.md:815](D:/source/ExchangeAdminWeb/README.md:815) · [MfaResetService.cs:84](D:/source/ExchangeAdminWeb/Services/MfaResetService.cs:84) · [MfaResetService.cs:109](D:/source/ExchangeAdminWeb/Services/MfaResetService.cs:109) · [MfaReset.razor:335](D:/source/ExchangeAdminWeb/Components/Pages/MfaReset.razor:335) · [MfaReset.razor:503](D:/source/ExchangeAdminWeb/Components/Pages/MfaReset.razor:503)

Describe the displayed count as the methods found at lookup. If confirmation is meant to cover those specific methods, compare their IDs with the fresh list before deleting. Populate the completed audit from the methods the service actually processed.

**Checked and found sound.** An unconfirmed primary Intune action skips the optional Entra DELETE and records that it was skipped. A protected-user refusal on the second step preserves the accepted Intune result. MFA distinguishes confirmed removals, unknown outcomes, and unattempted methods after an interrupted sequence, and passes its unknown outcome through to the mail formatter. AD’s final validation refusal exits before `Set-ADUser`, and the new Exchange Online unblock refusal exits before `Remove-BlockedSenderAddress`. I found no changed on-premises Exchange or secret-vault write in the range. [IntuneDevices.razor:1178](D:/source/ExchangeAdminWeb/Components/Pages/IntuneDevices.razor:1178) · [MfaResetService.cs:285](D:/source/ExchangeAdminWeb/Services/MfaResetService.cs:285) · [MfaReset.razor:547](D:/source/ExchangeAdminWeb/Components/Pages/MfaReset.razor:547) · [ADAttributeEditorService.cs:1317](D:/source/ExchangeAdminWeb/Services/ADAttributeEditorService.cs:1317) · [ExchangeServiceBase.cs:71](D:/source/ExchangeAdminWeb/Services/ExchangeServiceBase.cs:71)

This was a static review of the specified head. I made no changes, ran no builds, tests, or scripts, and used no network access.