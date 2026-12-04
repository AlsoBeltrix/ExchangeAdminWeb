Verbatim result of the cross-family general pass on package HH (one located writable controller per directory change), merged range 6398470c..d828177d, codex-commercial, gpt-6.2-astra, xhigh, 2026-12-03, name qhh. The narrow write pass of the same range follows it.

Triage and outcome: .agents/review/reviewer-comparison.md (PACKAGE HH).

1. The first heading in `AGENTS.md` at the head is `# Agent Guidance`.
2. `git rev-parse d828177d` printed `d828177d83c40690c3622194fc8fc9cfb9be835c`.

**The range is not clean.** The attribute re-read, schema query, write, and read-back carry the same `-Server` value once a save is prepared. The most consequential gaps are earlier in the operation. A protection decision can come from a different replica, and Event Log undo can report a successful reversal without issuing a write.

### HIGH — Event Log undo can report success while the original change survives

Undo executes `var lookupResult = await _editorService.LookupAsync(target)` and checks the audit event’s expected value against `lookupResult.CurrentValues`. That lookup sends `Get-ADUser` without `-Server`. Undo passes only the values to restore into `SaveAsync`. On the located controller, `PrepareSave` can return `new(true, "No changes to apply.", changes, ...)`, which undo records as a successful reversal. [Undo lookup and conflict check](D:/source/ExchangeAdminWeb/Services/ADAttributeEditorUndoService.cs:235) · [Unrouted lookup](D:/source/ExchangeAdminWeb/Services/ADAttributeEditorService.cs:1395) · [No-change result](D:/source/ExchangeAdminWeb/Services/ADAttributeEditorService.cs:1696) · [Successful undo audit](D:/source/ExchangeAdminWeb/Services/ADAttributeEditorUndoService.cs:369)

For example, controller A holds the forward edit from `Analyst` to `Lead`. Controller B still holds `Analyst`. Undo checks A, locates B, and B’s RootDSE read fails. The changed path stays on B, sees nothing to restore, and marks the operation reversed. The forward edit can subsequently replicate to B. If B instead holds a third, newer value, undo can overwrite it. Pass the event’s expected values into preparation and check them against the pinned re-read before declaring either a write or a no-op successful.

### HIGH — The write can use a protection decision from another controller

The save calls `await _protectedPrincipalService.CheckAsync(target)` before locating its controller. Group protection derives `targetServer` with `ServerFromDn(targetDn)` and calls `ReadMembership(targetDn, targetServer, ...)` using that domain name. The final authorization gate reuses `protectionResult.IsProtected` and can select `TargetProtection.NotProtected`. [Initial protection check](D:/source/ExchangeAdminWeb/Services/ADAttributeEditorService.cs:1254) · [Membership routing](D:/source/ExchangeAdminWeb/Services/ProtectedGroupMembership.cs:306) · [Final protection decision](D:/source/ExchangeAdminWeb/Services/ADAttributeEditorService.cs:1326)

Suppose the domain-routed protection reads reach A, while B already knows the account belongs to a protected group. If A already holds the proposed attribute value and B does not, the former domain fallback could finish as a no-op on A. The new unreadable-RootDSE path can write B using A’s stale protection decision, without requiring a servicer grant. The ordering also affects the promised refusal reason. With protected-group rules enabled, a DN naming no domain can fail group protection before the save reaches `DomainControllerLocation`. The new tests substitute a protection service that returns `NotProtected` by default. [Missing-domain branch](D:/source/ExchangeAdminWeb/Services/ProtectedGroupMembership.cs:307) · [Test substitute](D:/source/ExchangeAdminWeb/ExchangeAdminWeb.Tests/AttributeEditorHarness.cs:389)

Locate the controller before the decisive target check. Evaluate the re-read principal and its same-domain protection data there, under the protection service’s own credential. If required protection data cannot be established, refuse the write.

### HIGH — An errored pre-write account read can produce a false success

After `reReadResult = ps.Invoke()`, preparation clears the commands and checks only `reReadResult.Count == 0` before consuming `reReadResult[0]`. It never checks `ps.HadErrors`. The read-back already performs that check. [Pre-write read](D:/source/ExchangeAdminWeb/Services/ADAttributeEditorService.cs:1629) · [First row accepted](D:/source/ExchangeAdminWeb/Services/ADAttributeEditorService.cs:1647) · [Read-back error check](D:/source/ExchangeAdminWeb/Services/ADAttributeEditorService.cs:1899)

If `Get-ADUser` returns the correct GUID and a partial row alongside a non-throwing error, a missing attribute is treated as absent. A request to clear that attribute can therefore return “No changes to apply” while the directory still holds its value. This omission existed at the base and also affects the newly retained controller path after RootDSE failure. Check the invocation’s error state immediately, require exactly one usable row, and audit a failed pre-write read before computing changes.

### MEDIUM — A contradictory RootDSE hostname goes unnoticed

A clean RootDSE response is inspected for read-only capability and schema context, then the method returns `(controller, schema, null)` without inspecting `dnsHostName`. The mismatch message nevertheless asserts `"The read-back was answered by {server}"`. The base used the answering hostname when RootDSE supplied one. [Pin decision](D:/source/ExchangeAdminWeb/Services/ADAttributeEditorService.cs:2114) · [Administrator message](D:/source/ExchangeAdminWeb/Services/ADAttributeEditorService.cs:1873)

If a stale locator name resolves through an alias that reaches different controllers, RootDSE can identify the discrepancy before the write. Reusing the alias permits a landed write to be reported unconfirmed by a lagging replica. Refuse or repeat discovery when a clean RootDSE positively identifies a different host, accounting for equivalent DNS spelling. The new `EveryCallOfTheSave` test sets `_h.Ad.RootDseHost = server => server`, so the base implementation also passes its routing assertions. Give the locator and RootDSE distinguishable answers to test this case. [Test setup and assertions](D:/source/ExchangeAdminWeb/ExchangeAdminWeb.Tests/ADAttributeEditorPinAndSyntaxTests.cs:196)

### MEDIUM — A refused undo loses its refusal fields and misstates the reads performed

Location failure writes the correct `ADAttributeEdit_Refused` row, then returns `new(false, refused, null)`. Undo passes only `saveResult.RecheckRefusal` into its own audit writer. That value is null here, so the `ADAttributeEditor_Undo` row has neither `refusedAt` nor `mutationAttempted`, although it carries the proposed reversal’s `old_` and `new_` fields. Its error also says “the account was not read again” after undo’s execution-time account lookup succeeded. [Save refusal](D:/source/ExchangeAdminWeb/Services/ADAttributeEditorService.cs:1640) · [Undo result handling](D:/source/ExchangeAdminWeb/Services/ADAttributeEditorUndoService.cs:361) · [Undo audit fields](D:/source/ExchangeAdminWeb/Services/ADAttributeEditorUndoService.cs:529)

Carry the pre-write refusal step in the save result and use it in the undo row. Wording such as “The save stopped before its pinned account re-read. Nothing was written” is accurate in both entry points. The new undo test checks the refusal fields on the editor row and only `"Failed"` on the undo row, so it misses the discrepancy. [Undo test](D:/source/ExchangeAdminWeb/ExchangeAdminWeb.Tests/ADAttributeEditorPinAndSyntaxTests.cs:147)

### MEDIUM — A logging exception can undo a read-only refusal

After `IsReadOnlyDomainController(root[0])` succeeds, `_logger.LogWarning(...)` runs before `return (null, null, ReadOnlyController(controller))`. The enclosing `catch (Exception ex)` treats any exception as an unreadable RootDSE and returns `(controller, null, null)`. [Read-only branch and catch](D:/source/ExchangeAdminWeb/Services/ADAttributeEditorService.cs:2114)

If the refusal warning throws and the catch’s warning succeeds, preparation proceeds against a controller already identified as read-only. The administrator gets an attempted `Set-ADUser` and a write failure where the required outcome was a pre-write refusal. Narrow the catch to the directory read and make diagnostic logging unable to change its verdict.

### MEDIUM — A reported RootDSE transport error loses revalidation’s retry

The new throw constructs `DirectoryUnavailableException` from `rootDseResult.Error` alone. The PowerShell adapter retained only `Exception.Message`. Revalidation classifies a bare `DirectoryUnavailableException` as `Answered` and asks a second controller only for `DidNotAnswer`. [New throw](D:/source/ExchangeAdminWeb/Services/SectionAccessGroupDirectory.cs:125) · [Error reduced to text](D:/source/ExchangeAdminWeb/Services/PowerShellDirectoryCommands.cs:93) · [Classification](D:/source/ExchangeAdminWeb/Services/DirectoryFailure.cs:110) · [Retry decision](D:/source/ExchangeAdminWeb/Services/OperatorMembershipDirectory.cs:506)

When an uncached domain mapping gets a partial row and a **stream-reported** timeout or connection error, the row is correctly discarded. The lost error type makes revalidation count a failed read without trying a healthy second controller. Repeated failures can end the operator’s session. Preserve the structured cause in the command outcome and the exception so the existing retry policy can distinguish transport failures from permission denials. This finding concerns returned error records. Thrown transport exceptions already follow the structured path.

### LOW — The README promises a warning that some failed reads never log

The README says “a warning is logged” when RootDSE or schema cannot be read. For a non-throwing RootDSE error or zero rows, the code sets `clean` false, clears the error stream, and logs only `"pinned to domain controller"`. The schema reader likewise executes `if (!clean) return syntaxes;` without a warning. [README](D:/source/ExchangeAdminWeb/README.md:1327) · [RootDSE handling](D:/source/ExchangeAdminWeb/Services/ADAttributeEditorService.cs:2109) · [Schema handling](D:/source/ExchangeAdminWeb/Services/ADAttributeEditorService.cs:2193)

Capture the error before clearing it and warn that schema comparison was skipped on the named controller. This matters when a stored Boolean such as `TRUE` is compared as text with `true` and a landed save is reported unconfirmed.

### LOW — The shared authorization change ships under the previous app version

The module advances to `"1.7.29"`, while `<VersionPrefix>2.37.83</VersionPrefix>` and the assembly and file versions match the base. An administrator checking the sidebar cannot distinguish deployments with different operator-revalidation behavior. The constitution explicitly requires a base version bump for shared infrastructure changes. Advance the base version fields alongside the module version. [Module version](D:/source/ExchangeAdminWeb/Modules/ModuleCatalog.cs:908) · [App version](D:/source/ExchangeAdminWeb/ExchangeAdminWeb.csproj:11) · [Sidebar](D:/source/ExchangeAdminWeb/Components/Layout/NavMenu.razor:133) · [Versioning rule](D:/source/ExchangeAdminWeb/docs/ProjectConstitution.md:114)

### Checked and found sound

- On ordinary discovery, the locator requests `-Discover -Writable -Service ADWS` for the domain derived from the DN. The prepared commands retain the module credential and the located server. Replace and clear are sent in one `Set-ADUser` by verified GUID. Read-back requires one matching GUID and compares each changed attribute. Both read-back failure messages name the requested controller.
- On an ordinary location refusal, preparation returns no write object. The forward audit records `DomainControllerLocation` and `mutationAttempted: false`. The editor banner and administrator notice carry the returned reason. A discovery failure is local to that attempt. A later save can discover again.
- The section-access error check runs before the partition query. Startup migration catches the exception before changing grants, configuration verification reports the row unreadable, and operator revalidation does not cache a mapping from the failed read or continue to an account query with a null server. Discarding a row accompanied by an error is correct.
- By static inspection, the revised fallback tests distinguish the old behavior for failed discovery, missing domain, advertised read-only capability, and a throwing RootDSE. The section-access row-plus-error test detects the extra query the base would make. The no-row test distinguishes the new diagnostic. No in-app help text changed in the range. The module catalog diff changes only the version, and the existing page displays the service’s failure reason.

This was a local, read-only source review. I did not run builds, tests, scripts, or live directory checks.

---- The narrow write pass of the same range (name qhh-writes), verbatim ----

**Capability proof.** The first heading in `AGENTS.md` at the review head is `# Agent Guidance`. `git rev-parse d828177d` printed `d828177d83c40690c3622194fc8fc9cfb9be835c`.

I found five write-outcome issues. The first three involve existing result-handling code reached through the changed route. When the located controller’s RootDSE read fails, the head keeps using that controller. At the base, the domain name could route the operation to a different, healthy replica.

### 1. HIGH — Undo can mark an edit reversed without sending a write

Suppose a forward edit changed `title` from `Analyst` to `Lead`. The Event Log’s conflict check reads `Lead` from controller A. The save then locates controller B, where the forward edit has not yet replicated. B still holds `Analyst`. The save finds nothing to change and returns success. The Event Log marks the original edit **Reversed** and removes its Undo button. When the forward edit replicates to B, the account holds `Lead` and the audit still says the reversal succeeded.

The conflict check uses `lookupResult.CurrentValues.TryGetValue(attr, out var currentValue)`. The pinned re-read separately returns `new(true, "No changes to apply.", changes, ...)`. Undo then calls `LogUndoAudit(..., true, null, ...)` for all the original attributes. This also permits a multi-attribute undo to write only a subset and record the whole reversal as successful. [Undo conflict check](D:/source/ExchangeAdminWeb/Services/ADAttributeEditorUndoService.cs:295) · [Pinned no-change result](D:/source/ExchangeAdminWeb/Services/ADAttributeEditorService.cs:1696) · [Undo audit](D:/source/ExchangeAdminWeb/Services/ADAttributeEditorUndoService.cs:369) · [Event Log reversal marker](D:/source/ExchangeAdminWeb/Components/Pages/AdminEventLog.razor:1251)

Pass the original edit’s expected values into `PrepareSave` and compare **every** expected value on the located controller before computing changes. A disagreement should leave the edit eligible for Undo and explain which value the controller returned.

### 2. HIGH — An errored account re-read can silently drop a requested clear

The pinned `Get-ADUser` re-read does `reReadResult = ps.Invoke()` followed by `ps.Commands.Clear()`. It accepts the first row without checking `ps.HadErrors`. A row accompanied by a non-terminating error can therefore supply the values used to decide what gets written. The read-back already checks `if (ps.HadErrors)` for precisely this distinction. [Pre-write re-read](D:/source/ExchangeAdminWeb/Services/ADAttributeEditorService.cs:1629) · [First row accepted](D:/source/ExchangeAdminWeb/Services/ADAttributeEditorService.cs:1654) · [Read-back error check](D:/source/ExchangeAdminWeb/Services/ADAttributeEditorService.cs:1899)

For example, request a title change and a department clear. If the controller returns the GUID and title but omits the populated department alongside an error, `ComputeChanges` treats the department as already empty. Only the title is written and read back. The save succeeds with the old department still in AD. If the clear was the only request, the audit says nothing needed changing. [Missing property treated as absent](D:/source/ExchangeAdminWeb/Services/ADAttributeEditorService.cs:2259) · [Change selection](D:/source/ExchangeAdminWeb/Services/ADAttributeEditorService.cs:2358)

Check the invocation’s error state immediately and require one usable row before computing changes. An errored re-read should end the save before `Set-ADUser`, with the directory error and a record that no write was attempted.

### 3. MEDIUM — A lost write reply becomes a definite failure

On the new path that retains a controller after a RootDSE timeout, that controller can recover enough to accept `Set-ADUser` and then lose the reply. The exception handler calls `LogAudit(target, changes, ..., false, thrownMsg)` and immediately returns `new(false, thrownMsg, null)`. It skips the same-controller read-back. The audit records `Failed` alongside the proposed `old_` and `new_` values, and the administrator notice says `FAILED`. The directory may already hold the change. [Retained controller](D:/source/ExchangeAdminWeb/Services/ADAttributeEditorService.cs:2133) · [Write exception](D:/source/ExchangeAdminWeb/Services/ADAttributeEditorService.cs:1737) · [Audit fields](D:/source/ExchangeAdminWeb/Services/AuditService.cs:414) · [Notice status](D:/source/ExchangeAdminWeb/Services/EmailService.cs:171)

Preserve the exception and attempt a read-back by GUID on the same controller without resending the write. Report the values that can be confirmed. If the controller remains unreachable, record the attempted values and use the existing `NOT CONFIRMED` notice state.

### 4. MEDIUM — A readable RootDSE can identify a different controller and the save ignores it

The base used the answering RootDSE’s `dnsHostName`. The head reads `schemaNamingContext` and returns `(controller, schema, null)` without checking the answering host’s identity. Its mismatch message now asserts, “The read-back was answered by {server}, the domain controller the write was sent to.” [RootDSE handling](D:/source/ExchangeAdminWeb/Services/ADAttributeEditorService.cs:2122) · [Administrator message](D:/source/ExchangeAdminWeb/Services/ADAttributeEditorService.cs:1873)

This matters if a discovered name has stale or multiple DNS addresses and its readable RootDSE identifies a different DC. A write and read-back through that name can reach different replicas. The app can report a landed write as failed and tell the administrator that both calls reached the same controller. The new happy-path test makes `RootDseHost` echo its input, so it would also pass against the base implementation. [Test setup](D:/source/ExchangeAdminWeb/ExchangeAdminWeb.Tests/ADAttributeEditorPinAndSyntaxTests.cs:195)

When a clean RootDSE supplies a `dnsHostName`, compare it with the located host using DNS-name normalization. A positive mismatch should stop the save before the write and identify both names. An unreadable RootDSE can retain the specified behavior.

### 5. MEDIUM — The undo-specific audit row loses the controller refusal

When discovery fails during Undo, the editor correctly writes `ADAttributeEdit_Refused` with `mutationAttempted: false`, then returns `new(false, refused, null)`. The undo caller passes only `recheckRefusal: saveResult.RecheckRefusal`, which is null for this refusal. Its `ADAttributeEditor_Undo` row therefore omits both `refusedAt` and `mutationAttempted`, while populating `changedAttributes` and the reversal’s `old_` and `new_` fields. The error text correctly says nothing was written, but a reader filtering structured undo records cannot distinguish this refusal from a write that reached AD and failed. [Refusal result](D:/source/ExchangeAdminWeb/Services/ADAttributeEditorService.cs:1640) · [Undo result propagation](D:/source/ExchangeAdminWeb/Services/ADAttributeEditorUndoService.cs:361) · [Undo audit fields](D:/source/ExchangeAdminWeb/Services/ADAttributeEditorUndoService.cs:529)

Carry the pre-write refusal step in the save result and apply it to the undo row. The new test checks both refusal fields on the editor row but checks only `"Failed"` on the undo row. Assert the fields on that row too. [Undo refusal test](D:/source/ExchangeAdminWeb/ExchangeAdminWeb.Tests/ADAttributeEditorPinAndSyntaxTests.cs:147) · [README’s stated behavior](D:/source/ExchangeAdminWeb/README.md:1325)

**Checked and sound.** The shared locator requests a writable ADWS controller for the domain derived from the target DN. A missing domain, unsuccessful discovery, or clean read-only response exits preparation before a write can be built. On the ordinary path, the account re-read, schema query, single `Set-ADUser` carrying both replacements and clears, and GUID read-back all receive the same located host and save credential. The forward refusal banner, audit row, and notice agree that nothing was written. [Locator](D:/source/ExchangeAdminWeb/Services/DomainControllerLocator.cs:94) · [Write construction](D:/source/ExchangeAdminWeb/Services/ADAttributeEditorService.cs:1784) · [Forward banner](D:/source/ExchangeAdminWeb/Components/Pages/ADAttributeEditor.razor:678)

`ResolveDomainServer` checks the RootDSE error before consuming any row. Its callers propagate directory unavailability through migration, verification, and operator revalidation without continuing the failed lookup on a null server. I found no write-outcome defect in that change. The only in-app catalog change was the module version. [RootDSE guard](D:/source/ExchangeAdminWeb/Services/SectionAccessGroupDirectory.cs:122) · [Migration](D:/source/ExchangeAdminWeb/Services/SectionAccessSidMigration.cs:113) · [Verification](D:/source/ExchangeAdminWeb/Services/ModuleGroupVerifyAdapter.cs:201) · [Operator revalidation](D:/source/ExchangeAdminWeb/Services/OperatorMembershipDirectory.cs:680)

This was a blind, static review of the specified Git objects. No builds, tests, scripts, network calls, or repository changes were made.