# Re-check batch 2: Cloud Password Reset, Out of Office and the family A repairs, range 008f7a53..ebc5faa0 - Codex review, verbatim

Reviewer: codex-commercial / `gpt-6.2-astra` / xhigh; read-only, blind; base 008f7a53 .. head ebc5faa0; 2026-12-02; a general pass and the narrow write pass. Triage: `.agents/review/reviewer-comparison.md`.

---

## General pass

1. The first heading in `AGENTS.md` at the requested head is `# Agent Guidance`.
2. `git rev-parse ebc5faa0` printed `ebc5faa085cacd16577974b09a785898100d092a`.

## Findings

### 1. HIGH — A reset can finish under a different operator’s authority

The reset starts with `var firstAsk = await permission.AskOperatorAsync()`. The later reveal check calls `await authority.AskAsync()`, which reads `var operatorNow = (await _authState.GetAuthenticationStateAsync()).User`. The circuit provider accepts a replacement principal on reconnect. Nothing compares that principal’s account SID with the operator who confirmed the reset. The audit still uses `currentUser`, captured when the page initialized. [CloudPasswordReset.razor, lines 279–295, 438–444 and 525–530](D:/source/ExchangeAdminWeb/Components/Pages/CloudPasswordReset.razor:525) · [AuthorizationRecheck.cs, lines 465–475](D:/source/ExchangeAdminWeb/Services/AuthorizationRecheck.cs:465) · [MembershipRevalidatingAuthenticationStateProvider.cs, lines 128–135](D:/source/ExchangeAdminWeb/Authorization/MembershipRevalidatingAuthenticationStateProvider.cs:128)

If an in-flight circuit reconnects as a different authenticated account, that account’s reset and reveal grants can complete the first operator’s request. The base used the initiating principal for the reveal decision. This matters because the operation can disclose a privileged account’s new password and attribute the disclosure to the wrong person. Capture the initiating account SID, require the same SID at each subsequent check, and continue evaluating that account’s current permissions.

### 2. HIGH — Named Locations can report a create that never completed

`SendForDocumentAsync` treats every HTTP success status as `Ok`, including `202 Accepted` with an empty body. The create handler checks only `if (!answer.Ok)` before calling `created(...)`. The returned `StatusCode` is available but unused. [GraphTokenClient.cs, lines 290–303](D:/source/ExchangeAdminWeb/Services/GraphTokenClient.cs:290) · [NamedLocationsService.cs, lines 104–121](D:/source/ExchangeAdminWeb/Services/NamedLocationsService.cs:104)

An empty `202` now produces a “Created” banner, a success audit, and a success email even if the accepted operation subsequently fails. The refresh does not verify that the location exists. An administrator can consequently rely on a Conditional Access location that was never created. Use the create endpoint’s completion status, `201 Created`, as confirmation. Handle an asynchronous acceptance as pending or unconfirmed until its outcome is known.

### 3. MEDIUM — A confirmed create can also be reported as failed if its response body breaks

The same method uses `await _httpClient.SendAsync(request, cancellationToken)` with default response buffering. It then calls `ReadAsStringAsync` outside the `try` that protects JSON parsing. If Graph sends `201 Created` and the body transfer breaks, buffering can throw before the method returns the status. An unsupported response charset can also throw during decoding. The page’s catch audits and emails failure. [GraphTokenClient.cs, lines 290–303](D:/source/ExchangeAdminWeb/Services/GraphTokenClient.cs:290) · [NamedLocations.razor, lines 478–490](D:/source/ExchangeAdminWeb/Components/Pages/NamedLocations.razor:478)

This leaves a real location in the tenant and gives the administrator a reason to retry. Capture the headers with `ResponseHeadersRead`, preserve the creation outcome, and treat reading the optional ID as best effort. The same client already uses that pattern at lines 353–379. Add a response-content test that throws during reading. The new tests supply fully readable strings, including the malformed JSON case. [GraphTokenClient.cs, lines 353–379](D:/source/ExchangeAdminWeb/Services/GraphTokenClient.cs:353) · [NamedLocationsCreateAnswerTests.cs, lines 32–49](D:/source/ExchangeAdminWeb/ExchangeAdminWeb.Tests/NamedLocationsCreateAnswerTests.cs:32)

### 4. MEDIUM — The new refusal-banner tests accept render trees that Blazor rejects

Both pages open `<div class="container-fluid">` and execute `return;` inside that element when the module is unavailable. That skips the generated close-element instruction. The new tests call `BuildRenderTree` directly and inspect `builder.GetFrames()`. They can find the expected words in a partially built tree even though Blazor’s renderer rejects the unclosed element. [NamedLocations.razor, lines 29–55](D:/source/ExchangeAdminWeb/Components/Pages/NamedLocations.razor:29) · [CloudPasswordReset.razor, lines 31–46](D:/source/ExchangeAdminWeb/Components/Pages/CloudPasswordReset.razor:31) · [NamedLocationsRefusalShownTests.cs, lines 99–110](D:/source/ExchangeAdminWeb/ExchangeAdminWeb.Tests/NamedLocationsRefusalShownTests.cs:99) · [CloudPasswordResetRecheckBeforeWriteTests.cs, lines 152–160](D:/source/ExchangeAdminWeb/ExchangeAdminWeb.Tests/CloudPasswordResetRecheckBeforeWriteTests.cs:152)

The early returns predate the range. The new tests certify precisely the path they break. During a configuration outage, an operator can lose the result of a write or refusal to a render error. Use `if`/`else` inside the container so it always closes, and exercise the unavailable branch through a Blazor renderer. For Cloud Password Reset, also cover a successful reveal followed by configuration loss. The new branch displays “is shown below” while returning before the password at line 219. [CloudPasswordReset.razor, lines 213–219 and 615–619](D:/source/ExchangeAdminWeb/Components/Pages/CloudPasswordReset.razor:615)

### 5. MEDIUM — An unreadable reset permission produces a false denial in the audit and admin email

`RefuseWriteAsync` falls back to `CloudPasswordResetRefusal.PermissionDenied` when `refusal.CouldNotBeMade` is true. That value becomes the audit’s `refusalReason` and the email’s `"Refused because"`. If the employee-ID save already succeeded, the page improves the banner with `StoppedPartWay(...)`, but the audit still uses `errorDetail: refusal.Recorded`, which includes **“Nothing was written.”** The new partial-reset test checks that phrase only in `run.ResultMessage`. [CloudPasswordReset.razor, lines 584–586, 698–711 and 869–870](D:/source/ExchangeAdminWeb/Components/Pages/CloudPasswordReset.razor:698) · [AuthorizationRecheck.cs, lines 29–33 and 295–297](D:/source/ExchangeAdminWeb/Services/AuthorizationRecheck.cs:295) · [CloudPasswordResetRecheckBeforeWriteTests.cs, lines 281–295](D:/source/ExchangeAdminWeb/ExchangeAdminWeb.Tests/CloudPasswordResetRecheckBeforeWriteTests.cs:281)

An access-store outage can therefore produce a saved directory attribute, a reset audit that says nothing was written, and an alert blaming the operator’s permissions. Preserve an explicit unreadable-check reason across the banner, audit, and mail. After a save, scope the refusal to the password PATCH and carry the employee-ID outcome into the audit explanation.

### 6. MEDIUM — Named Locations can tell an administrator to replace a correctly configured Secret ID

The page decides availability with `!LocationService.IsAvailable`, then makes a second database read through `LocationService.ConfigurationReadable`. If the first read fails transiently and the second succeeds, the page says “Set … in Module Config” even when the second read contains the configured ID. There is a second route to the same false diagnosis. `GetClientAsync` maps an unreadable `GetSecretId` result to `GraphClientFailure.SecretIdNotSet`, so a write-time configuration failure can put that message in the operation result itself. [NamedLocations.razor, lines 39–53](D:/source/ExchangeAdminWeb/Components/Pages/NamedLocations.razor:45) · [GraphClientFactory.cs, lines 68–80](D:/source/ExchangeAdminWeb/Services/GraphClientFactory.cs:68) · [ModuleConfigService.cs, lines 376–396](D:/source/ExchangeAdminWeb/Services/ModuleConfigService.cs:376)

Use one `TryGetModuleConfig` snapshot to distinguish configured, missing ID, and unreadable. Use the same distinction when building the client. This gives the administrator the right recovery action and avoids conflicting notices.

### 7. MEDIUM — The README overstates when directory group removal takes effect

Four changed passages say a removal “is seen at the next session re-check.” The revalidator can instead use `Compare(answer.Membership, ...)` against the last successful directory answer when the next lookup fails. One such failed lookup can preserve access. Revalidation can also be disabled. [README.md, lines 299, 831, 1744 and 1811](D:/source/ExchangeAdminWeb/README.md:299) · [CircuitMembershipRevalidator.cs, lines 290–308](D:/source/ExchangeAdminWeb/Authorization/CircuitMembershipRevalidator.cs:290) · [README.md, lines 2405–2411 and 2477–2481](D:/source/ExchangeAdminWeb/README.md:2477)

After removing an operator from a directory group, an administrator could assume the next scheduled check has ended password-reset, DHCP, or Exchange access while the circuit still permits writes. Say that removal is detected by a successful fresh directory revalidation, and point to the existing fallback and off-switch explanation.

### 8. LOW — An initial Out of Office denial omits the documented audit fields

The initial unreadable-permission branch calls `RefusePermission(firstAsk.Refusal)`. The adjacent ordinary-denial branch instead logs `"Authorization denied (re-check)"` without `refusal.Extra()`. An operator who loses the module permission before the first check gets a denial row missing both `refusedAt` and `mutationAttempted`. A search using the newly documented fields misses that event. Route the ordinary denial through the shared refusal writer, preserving the first-check distinction. [OutOfOffice.razor, lines 531–551](D:/source/ExchangeAdminWeb/Components/Pages/OutOfOffice.razor:531) · [README.md, lines 307–311](D:/source/ExchangeAdminWeb/README.md:307)

### 9. LOW — A token-endpoint outage is reported as a configuration or vault problem

Both new `TakeTokenAsync` catches return “Cloud Password Reset is not configured, or its Graph credentials could not be read.” At that point the client has already been built. A timeout or service error from the token endpoint reaches the same catch with valid configuration and readable credentials. The administrator is sent to the wrong system to investigate. Report that Graph sign-in failed before the relevant PATCH was sent, and keep the exception detail in the diagnostic log. [CloudPasswordResetService.cs, lines 989–999 and 1136–1146](D:/source/ExchangeAdminWeb/Services/CloudPasswordResetService.cs:989)

### 10. LOW — The updated developer guide omits Out of Office from the completed modules

The list ends with “Authorization and Cloud Password Reset. Every other mutating module is to be taken as not yet brought to it.” At this head, Out of Office passes `beforeFirstCommand: recheck` for Exchange Online and uses `SendOnPoolAsync` on-premises. A maintainer following the guide would classify that work as outstanding. Add Out of Office to the list. [AdminModuleDeveloperGuide.md, lines 996–1000](D:/source/ExchangeAdminWeb/docs/AdminModuleDeveloperGuide.md:996) · [OutOfOfficeService.cs, lines 522 and 594](D:/source/ExchangeAdminWeb/Services/OutOfOfficeService.cs:522)

## Checked and sound

- For a stable operator identity, each password-reset PATCH has its own authorization check after token acquisition and request preparation. A refusal before the employee-ID save stops both writes. A refusal after a successful save preserves that save, skips the password PATCH, and sends no password to the owner.
- The Exchange Online auto-reply retry checks authorization again on the newly borrowed connection. On-premises, the service checks after opening the session and preparing the command. On refusal, cleanup calls `ps.Commands.Clear()` before invoking `Remove-PSSession`, so cleanup cannot execute the queued write. [ExchangeServiceBase.cs, lines 62–80 and 1503–1513](D:/source/ExchangeAdminWeb/Services/ExchangeServiceBase.cs:1503)
- The added DHCP and Named Locations revocation tests set the circuit’s revocation mark while the policy still grants access, then inspect the command or Graph request collection. That isolates the revocation behavior they claim to guard.

This was a blind, static review of the specified Git objects. I made no repository changes, ran no builds, tests, or scripts, and used no network access.

---

## Narrow pass (writes)

1. The first heading in `AGENTS.md` at the reviewed head is `# Agent Guidance`.
2. `git rev-parse ebc5faa0` printed `ebc5faa085cacd16577974b09a785898100d092a`.

### 1. HIGH — A password can be reset and reported as revealed while the page hides it

If the Graph Secret ID is removed or its configuration becomes unreadable after Entra accepts a reveal-mode reset but before the result renders, the new unavailable branch displays `@resultMessage` and then executes `return;`. The message says the password **“was reset and is shown below.”** The only `<code>@revealedPassword</code>` is below that return. The audit records `delivery: "Revealed"`, and no owner email is sent. An administrator can therefore lose access to a privileged account while the page and audit both say the handoff succeeded. [Unavailable branch, lines 37–46](D:/source/ExchangeAdminWeb/Components/Pages/CloudPasswordReset.razor:37) · [Password display, lines 213–220](D:/source/ExchangeAdminWeb/Components/Pages/CloudPasswordReset.razor:213) · [Result and audit, lines 615–626](D:/source/ExchangeAdminWeb/Components/Pages/CloudPasswordReset.razor:615)

Render the completed result and its authorized one-time reveal together. Use configuration availability to gate starting another reset. Add a render test that removes the Secret ID between the successful PATCH and the result render.

### 2. MEDIUM — The reset audit can say “Nothing was written” after the employee ID was saved

Let the employee-ID PATCH succeed, then make the authorization store unreadable at the password PATCH. The banner correctly reports both outcomes. The audit takes a different path: `resultMessage = shown ?? refusal.Message` uses the partial-result wording, but `errorDetail: refusal.Recorded` stores **“Authorization could not be re-checked. Nothing was written.”** The same `CloudPasswordReset_Execute` row carries `employeeIdFill: Written` and `mutationAttempted: false`. There is a separate successful save row, but an administrator investigating the reset gets contradictory evidence within its own record. The new test checks `run.ResultMessage` only for this case. [Refusal recording, lines 696–711](D:/source/ExchangeAdminWeb/Components/Pages/CloudPasswordReset.razor:696) · [Audit fields, lines 818–831](D:/source/ExchangeAdminWeb/Components/Pages/CloudPasswordReset.razor:818) · [Refusal text, lines 29–33](D:/source/ExchangeAdminWeb/Services/AuthorizationRecheck.cs:29) · [Test, lines 282–295](D:/source/ExchangeAdminWeb/ExchangeAdminWeb.Tests/CloudPasswordResetRecheckBeforeWriteTests.cs:282)

Record “Password write was not attempted” alongside the employee-ID outcome. Assert the persisted error and attempt fields for both a confirmed save and a save whose answer was lost.

### 3. MEDIUM — A gateway timeout can conceal a partial password reset

Suppose Entra applies the employee-ID PATCH, its gateway returns HTTP 504, and the new password recheck then refuses. The save maps the 504 to `WriteRejected` with **“The employee ID was not saved.”** The new stop path appends that sentence to **“The password was not reset.”** The directory can now have the new employee ID and the old password while the banner, save audit, and save notice all describe the ID as unsaved. The repository’s own `LeavesTheOutcomeUnknown` explicitly includes `GatewayTimeout`. [Save classification, lines 1174–1183](D:/source/ExchangeAdminWeb/Services/CloudPasswordResetService.cs:1174) · [Password stop, lines 581–587](D:/source/ExchangeAdminWeb/Components/Pages/CloudPasswordReset.razor:581) · [Combined result, lines 665–674](D:/source/ExchangeAdminWeb/Components/Pages/CloudPasswordReset.razor:665) · [Graph status rule, lines 177–188](D:/source/ExchangeAdminWeb/Services/GraphTokenClient.cs:177)

Apply the shared status rule before returning `WriteRejected`. Preserve `WriteIndeterminate` through the banner, audit, and notice. A 504 followed by a password refusal should tell the administrator exactly which attribute to verify.

### 4. MEDIUM — Named Locations can announce a create before it completes

An empty `202 Accepted` now takes `return (true, response.StatusCode, null)`. The create handler checks only `answer.Ok` and calls `created(...)`. The page then audits and emails success. An administrator can be told a Conditional Access location exists while its creation is still pending or ultimately fails. This is a change from the base, where an empty response did not produce “Created.” [HTTP result, lines 290–295](D:/source/ExchangeAdminWeb/Services/GraphTokenClient.cs:290) · [Create decision, lines 113–121](D:/source/ExchangeAdminWeb/Services/NamedLocationsService.cs:113) · [Audit and notice, lines 457–466](D:/source/ExchangeAdminWeb/Components/Pages/NamedLocations.razor:457)

Use the create endpoint’s completion status, `201 Created`. Report `202` as pending until confirmed. Capture the status with `ResponseHeadersRead` before reading the optional ID. The new “whatever its body” test supplies only complete strings. A connection dropped during a `201` body can still make the buffered `SendAsync` throw and reach the page’s failed audit and notice. [Test inputs, lines 32–48](D:/source/ExchangeAdminWeb/ExchangeAdminWeb.Tests/NamedLocationsCreateAnswerTests.cs:32) · [Failure handling, lines 478–490](D:/source/ExchangeAdminWeb/Components/Pages/NamedLocations.razor:478)

### 5. LOW — A logging failure can turn a refused PATCH into a reported lost write

Both Graph write methods call `_logger.LogWarning(...)` **inside** the `try` that classifies send failures. If the warning provider throws after authorization has refused, the catch reports that the request **“was sent”** and its outcome is unknown. No PATCH was issued. On the employee-ID path this also drops `RecheckRefusal`, so the page proceeds to the password step and can send that PATCH if the next check passes. This requires a logging failure on the refusal path, but it changes both the record and subsequent execution. [Password path, lines 1009–1035](D:/source/ExchangeAdminWeb/Services/CloudPasswordResetService.cs:1009) · [Employee-ID path, lines 1156–1171](D:/source/ExchangeAdminWeb/Services/CloudPasswordResetService.cs:1156) · [Page stop condition, lines 554–559](D:/source/ExchangeAdminWeb/Components/Pages/CloudPasswordReset.razor:554)

Return the refusal independently of logging. The existing `AuthorizationRecheck.Report` helper already protects a refusal from a throwing logger. [Helper, lines 179–190](D:/source/ExchangeAdminWeb/Services/AuthorizationRecheck.cs:179)

**Checked and found sound.** I traced the Exchange Online Out of Office refusal and retry paths, the on-premises read-back, and their audit and notice handling. A refusal before issue sends no command. A lost Exchange answer is reported as unconfirmed, and an on-premises read-back showing differing settings identifies the partial change. Those outcomes match the changed README. I also checked that a fully received Named Locations `201` with an empty or malformed JSON body reports creation. The range changes no production DHCP/AD or vault write implementation.

This was a static review of the two local Git trees. I ran no builds, tests, or scripts, used no network, and made no repository changes.
