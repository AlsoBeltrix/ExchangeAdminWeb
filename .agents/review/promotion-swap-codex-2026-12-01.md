# Promotion swap (branch feat/promotion-swap, NOT merged) - two reviews by Codex before merge, 2026-12-01

Reviewer: codex-commercial (codex-cli 0.172.0) / dispatched `gpt-6.2-astra` (the envelope carries no resolved
id) / xhigh / standard. Read-only, blind (told not to read state, the token log, `.agents/review/` or any plan).
Range: base bfb643803bfea2b6cabf5ee672d1a816e78b0afa .. head 722a9c4195a39b590b6b5d77564eaca61521d560.
Capability proof passed in both. First pass (general, with the two owner rules) finished 2026-12-01T17:28:22Z (1.36M in (1.25M cached), 16.7K out);
second pass (narrow: prod left stopped or not whole, a misreported state, anything beside prod) finished 2026-12-01T17:37:12Z (0.96M in (0.87M cached), 14.6K out).
Result: BLOCKED. The supervisor's triage is in `.agents/review/reviewer-comparison.md`. Both answers follow, verbatim.

---

## First pass
**Capability proof**

1. The first heading in `AGENTS.md` at the review head is `# Agent Guidance`.
2. `git rev-parse 722a9c41` printed `722a9c4195a39b590b6b5d77564eaca61521d560`.

**Verdict — I would block production deployment.** A completed promotion can delete production’s runtime data while a concurrent swap-back is moving it. An interrupted repair can erase the only journal while the live folder is absent. Both binding rules also have direct counterexamples.

This was a blind, read-only review of the base-to-head diff and the source at the pinned head. I did not run scripts, builds, tests, or network commands. The failures below are predictions from the code, not results observed on IIS.

## Production availability and recovery

**1. CRITICAL — Retention can delete production’s runtime data during another run.** The outer `finally` calls `Exit-PromotionRun` at line 983. That releases the journal at line 929. Only afterward does line 1052 call `Remove-OldKeptVersion`, which selects folders with `Select-Object -Skip $Retention` and recursively deletes them. Consider retention 1. Promotion A releases its journal. Swap-back B takes it, moves live to a new kept folder, and carries `config` and `logs` into the older kept folder it is about to make live. A’s retention now sees two kept folders and deletes the older one. B can rename the version it set aside back to live, but the runtime files already carried into the deleted folder are gone. This can lose the jobs database and, on a per-instance deployment, the config database. There is a second race at lines 605–609, where repair releases its journal **before** removing the common staged path. It can remove the next run’s stage. Hold one deployment lock through repair cleanup, version selection, retention, and the final release. [promote-dev-to-prod.ps1, lines 605–609, 929, 983, 1049–1054](D:/source/ExchangeAdminWeb/tools/promote-dev-to-prod.ps1:983) · [PromotionSwap.psm1, lines 750–781, 829–833](D:/source/ExchangeAdminWeb/tools/PromotionSwap.psm1:829)

**2. CRITICAL — Killing the promoting process can leave the pool stopped indefinitely.** The run calls `Stop-AppPoolVerified`, then renames live to outgoing, and only later renames incoming to live. Both restart calls are in `finally` blocks in that same process. Kill it after the confirmed stop and before the first rename, and the old folder is intact but the pool stays stopped. Kill it after the first rename, and the live path is absent too. T10 explicitly asserts `Test-Path -LiteralPath $fixture.Prod | Should -BeFalse` and then invokes a **separate** repair. The README acknowledges the outage at lines 1865–1873, whereas the pipeline help promises “Whatever happens, prod is started again on one whole version.” The absolute restart rule needs a recovery owner that survives the promoting process and resumes on host startup. If the live path must also remain continuously present, the two-directory-rename design needs a different cutover mechanism. [promote-dev-to-prod.ps1, lines 359–360, 978–983](D:/source/ExchangeAdminWeb/tools/promote-dev-to-prod.ps1:978) · [PromotionSwap.psm1, lines 745–760](D:/source/ExchangeAdminWeb/tools/PromotionSwap.psm1:745) · [T10](D:/source/ExchangeAdminWeb/tests/ps/PromotionSwap.Tests.ps1:831) · [pipeline help](D:/source/ExchangeAdminWeb/tools/deploy-pipeline.ps1:15) · [README](D:/source/ExchangeAdminWeb/README.md:1865)

**3. CRITICAL — Ctrl+C during journal takeover can destroy the only recovery record.** Line 643 takes the dead journal. Line 578 sets the restart obligation inside a later function call, and line 590 assigns `$script:swapRecord` only after reading and validating it. Meanwhile, `Exit-PromotionRun` initializes `$whole = $true` and changes it only `if ($null -ne $script:swapRecord)`. Ctrl+C after takeover and before assignment therefore reaches `Exit-PromotionJournal -Keep:(-not $whole)` with permission to delete the journal. If cancellation precedes line 578, it also skips the restart. A prior run can already have left live absent. A syntactically valid JSON `null` gives another path through the same default when mandatory record binding fails. Default a taken journal to **keep**, establish recovery responsibility at acquisition, and authorize deletion only after a positive folder verdict and verified restart. [promote-dev-to-prod.ps1, lines 578–592, 641–652, 922–929](D:/source/ExchangeAdminWeb/tools/promote-dev-to-prod.ps1:922)

**4. HIGH — A failed restart is marked closed, and repair loses the ability to retry it.** `Complete-ProdSwap` catches the start failure into `$script:poolStartError` and then sets `$script:swapClosed = $true`. The outer `finally` consequently skips the second attempt. Journal deletion depends only on `Swapped` or `Unchanged`. A concrete case is a stop timeout while IIS still reports `Stopping`. `Start-AppPoolVerified` makes **one** start request, then polls. If IIS refuses that request while stopping and subsequently reaches `Stopped`, no new start request is issued. The run exits with prod down and removes the journal. `-ProdRepair` then says “Nothing to repair.” Some verdicts also say “its app pool was started again” before appending that it is down. Retry a transient refusal after the pool reaches a startable state, retain the restart obligation until IIS confirms `Started`, and construct the verdict from that confirmation. [promote-dev-to-prod.ps1, lines 908–929, 1017–1029](D:/source/ExchangeAdminWeb/tools/promote-dev-to-prod.ps1:908) · [AppPoolControl.psm1, lines 343–363](D:/source/ExchangeAdminWeb/tools/AppPoolControl.psm1:343)

**5. HIGH — Repair can start the wrong pool, report success, and delete the journal.** The record at lines 668–678 contains the folder paths, computer and process, but no pool. Repair calls `Start-AppPoolChecked -Name $ProdAppPoolName` using the current invocation and then deletes the journal. Supply the correct site and backup root with the name of a different existing pool. Repair can restore the folders, confirm that other pool is running, and tell the administrator prod is running while prod’s actual pool stays stopped. Even a rejected foreign or malformed journal sets `$script:prodStopRequested = $true` before it is read, so its refusal can start a pool. Persist the validated site and pool identity and the stop intent. Verify ownership from IIS configuration during recovery, including when the physical live path is missing. [promote-dev-to-prod.ps1, lines 576–605, 668–679](D:/source/ExchangeAdminWeb/tools/promote-dev-to-prod.ps1:576)

**6. HIGH — Two runs against the same production site can both acquire a lock.** The lock name is `Join-Path $root "$leaf.promotion-journal.json"`. Two invocations with the same `-ProdPath` and different valid, same-volume backup roots get different locks. Both can stage, both can confirm the same pool stopped, and either can restart it while the other still owns a swap. Two applications sharing one pool have a related conflict even when their folder names differ. T13 exercises contention on one identical journal path. Use an exclusive lock keyed to the canonical live site and serialize stop/start ownership for a shared pool. The backup root can still hold the journal. [PromotionSwap.psm1, lines 167–175](D:/source/ExchangeAdminWeb/tools/PromotionSwap.psm1:167) · [promote-dev-to-prod.ps1, lines 641–679](D:/source/ExchangeAdminWeb/tools/promote-dev-to-prod.ps1:641) · [T13](D:/source/ExchangeAdminWeb/tests/ps/PromotionSwap.Tests.ps1:877)

## Folder placement, ownership, and access

**7. HIGH — An accepted backup root can create a new folder beside prod.** Layout validation checks whether backup and live are “inside one another.” With prod at `D:\inetpub\ExchangeAdminWeb`, a missing `D:\inetpub\PromotionBackups` passes that check. Where IIS publishes individual application folders, it can also pass the publication check. Line 641 then executes `New-Item -ItemType Directory -Path $layout.BackupRoot -Force`, creating a direct child of `D:\inetpub`. This also happens on `-Repair -Apply` with no journal, despite the README’s “Without a journal it changes nothing.” Check every directory component that would have to be created against prod’s physical parent, and perform the no-journal repair check without creating the root. [PromotionSwap.psm1, lines 238–246](D:/source/ExchangeAdminWeb/tools/PromotionSwap.psm1:238) · [promote-dev-to-prod.ps1, lines 641–658](D:/source/ExchangeAdminWeb/tools/promote-dev-to-prod.ps1:641) · [README](D:/source/ExchangeAdminWeb/README.md:1874)

**8. HIGH — The IIS publication check fails open for a new folder reached through an alias.** `Resolve-FinalPhysicalPath` returns `$null` when the target does not exist or cannot be opened. `Assert-FolderNotPublished` performs its physical comparison only `if (-not $under -and $null -ne $targetFinal)`. A new backup directory below an existing junction into an IIS-published tree therefore passes when the two lexical paths differ. The next step creates it and puts the journal, staged application, settings, and backups there. The same comparison gap applies to an unresolved IIS path whose physical relationship is unknown. Resolve the nearest existing ancestor on both sides, append the missing components, and refuse when the relationship cannot be established. Recheck the resulting physical directory before writing sensitive content. [AppPoolControl.psm1, lines 432–452, 923–946](D:/source/ExchangeAdminWeb/tools/AppPoolControl.psm1:923)

**9. HIGH — A matching name is treated as ownership for deployment and deletion.** Staging unconditionally calls `Remove-SwapFolder -Path $staged` when that ordinary directory already exists. Kept-version discovery accepts every ordinary directory matching `^<leaf>\.previous\.\d{14}$`. Swap-back picks `$kept[0]`, and retention recursively deletes older matches. Two sites called `ExchangeAdminWeb` in different parents can use the same backup root sequentially. The second can deploy the first site’s binaries and settings or prune its rollback copy. An unrelated ordinary folder named `ExchangeAdminWeb.staged` is deleted on the first promotion. There is a smaller instance at module line 485, which deletes the temp pathname even when `CreateNew` failed before this attempt owned it. Bind artifacts to a canonical deployment identity, use run-unique staging names, and require an ownership record before consuming or deleting a folder or temp file. [promote-dev-to-prod.ps1, lines 687–698, 828–833](D:/source/ExchangeAdminWeb/tools/promote-dev-to-prod.ps1:828) · [PromotionSwap.psm1, lines 480–486, 795–810, 829–833](D:/source/ExchangeAdminWeb/tools/PromotionSwap.psm1:795)

**10. HIGH — Repair can certify an incomplete or redirected folder as a whole version.** The `Complete` predicate is just live folder present, outgoing folder present, incoming absent. Although the code has already read `$itemsOut`, it does not even require that list to be empty. `Between` checks for duplicate runtime names, with no recorded inventory of what should exist. A recovered live folder missing `appsettings.json`, or a `config` directory still stranded in outgoing, can produce `Swapped` and journal deletion. A directory junction at a journal-named incoming or outgoing path also passes `Directory.Exists`; repair lacks the reparse-point exclusion used by ordinary kept-version discovery. Record the directory identities, required version files, and runtime inventory before stopping. Verify them before a recovery rename and before declaring either direction complete. [PromotionSwap.psm1, lines 579–595, 649–668, 739–745](D:/source/ExchangeAdminWeb/tools/PromotionSwap.psm1:649) · [promote-dev-to-prod.ps1, lines 592–605](D:/source/ExchangeAdminWeb/tools/promote-dev-to-prod.ps1:592)

**11. HIGH — Swap-back can install an unstartable application or restore obsolete permissions.** Its content checks are `File.Exists(... $VersionFileName)` and an empty runtime-name list. A kept folder with invalid JSON or a missing `ExchangeAdminWeb.dll` passes. IIS can report the pool `Started` while requests to the application fail. The ACL check likewise compares only the two root folders after `Copy-FolderAccess`. The module’s own test establishes that existing children keep their previous ACLs. A pool identity changed since promotion can therefore lack read access to the returned DLLs, or a principal whose access was removed can regain access to those files. Verify a retained build manifest, parse its settings, and reconcile inherited child permissions with current production policy while preserving intended explicit entries. Distinguish pool state from application health in the success message. [promote-dev-to-prod.ps1, lines 717–736, 1058–1059](D:/source/ExchangeAdminWeb/tools/promote-dev-to-prod.ps1:717) · [ACL test](D:/source/ExchangeAdminWeb/tests/ps/PromotionSwap.Tests.ps1:242) · [AppPoolControl.psm1, line 356](D:/source/ExchangeAdminWeb/tools/AppPoolControl.psm1:356)

**12. HIGH — Verification does not protect staged content against subsequent changes through the backup root.** The preflight checks volume and IIS publication. It does not establish who can replace entries in the backup root. The staged bytes and ACLs are checked at lines 840–847. After the stop, the only hash rechecked is **live prod’s** `appsettings.json`. On a backup root writable by another account or maintenance service, the incoming folder or its contents can change after verification and the changed build can become production. Copying prod’s DACL onto the child does not remove another account’s delete-child rights on its parent. Require trusted ownership and write/delete permissions on the storage path, and bind the verified incoming directory and manifest to the subsequent rename. [promote-dev-to-prod.ps1, lines 467–469, 834–859, 970–973](D:/source/ExchangeAdminWeb/tools/promote-dev-to-prod.ps1:840)

## Wrong version and wrong verdicts

**13. HIGH — Finishing an earlier run can be reported as successfully performing the requested promotion.** Repair assigns the earlier record to `$script:swapRecord`. If its folders are already swapped but its first start attempt throws, the outer cleanup can see `Swapped` and successfully start the pool on retry. Lines 1002–1006 then clear `$promotionFailed` because the *requested* mode is not `repair`. The requested run can exit successfully without ever staging its dev build or creating its advertised outgoing folder. The recovered record can even describe a **swap-back** while the caller reports a promotion. Keep the earlier transaction’s outcome separate and allow success only for the transaction ID created for the current request. Also gate normal completion on the final settle result. Currently a settle exception caught at lines 896–899 does not itself set `$promotionFailed`. [promote-dev-to-prod.ps1, lines 590–596, 892–901, 1002–1006, 1058–1064](D:/source/ExchangeAdminWeb/tools/promote-dev-to-prod.ps1:1002)

**14. HIGH — A clock rollback can immediately prune the version just displaced.** The outgoing name uses local `Get-Date -Format "yyyyMMddHHmmss"`. Both rollback selection and retention sort the names descending. During the repeated daylight-saving hour, or after a clock correction, the newest operation can have an earlier name than an existing kept version. With retention 1, a successful promotion can delete the version it just promised the operator they could restore. With larger retention, swap-back can return the wrong version. Store an explicit last-successful predecessor and allocate a monotonic sequence under the lock. Pin that predecessor during retention. [promote-dev-to-prod.ps1, lines 470–472, 687–698](D:/source/ExchangeAdminWeb/tools/promote-dev-to-prod.ps1:470) · [PromotionSwap.psm1, lines 795–800, 828–833](D:/source/ExchangeAdminWeb/tools/PromotionSwap.psm1:795)

**15. MEDIUM — The ordinary promotion can refuse before repairing the outage it says it will repair first.** Direct promotion resolves dev at line 445 and checks backup publication at line 504 before reaching the dead journal. The pipeline also requires dev’s DLL, manifest, and acceptable provenance first. After a kill between renames, an unavailable or stale dev deployment can therefore leave live missing and the pool stopped. The dry run has a related contradiction. It reads and reports the dead journal, then continues into initialization, which can say “no promotion journal says why” because live is missing. Another recovery input is a short-form prod pathname. The leaf is expanded only while live exists, so the same short pathname can select a different journal name once live is absent. Identify recovery from stable deployment metadata before dev-specific preflight, and make the dry run report the recovery that would precede a new transaction. [promote-dev-to-prod.ps1, lines 435–447, 504, 625–638, 705–706, 742–743](D:/source/ExchangeAdminWeb/tools/promote-dev-to-prod.ps1:625) · [PromotionSwap.psm1, lines 154–174](D:/source/ExchangeAdminWeb/tools/PromotionSwap.psm1:154) · [deploy-pipeline.ps1, lines 278–295](D:/source/ExchangeAdminWeb/tools/deploy-pipeline.ps1:278)

**16. MEDIUM — An explicitly supported promotion can create a version that cannot be swapped back.** Line 748 permits missing prod `appsettings.json` with `-CopyAppSettings`. The outgoing folder then has no such file. The promotion prints a swap-back command, but line 718 unconditionally rejects that kept version. This is reproducible without corruption or concurrency. Either prepare a restorable representation of the old configuration or refuse before the stop when the requested promotion cannot meet its rollback promise. [promote-dev-to-prod.ps1, lines 717–724, 745–750, 1060–1062](D:/source/ExchangeAdminWeb/tools/promote-dev-to-prod.ps1:748)

**17. MEDIUM — The capacity check can measure the wrong volume.** Layout validation uses a volume GUID, but available space comes from `DriveInfo([System.IO.Path]::GetPathRoot($probe))`. For a backup directory on a volume mounted below a drive-letter directory, this measures the drive-letter root. A full mounted volume can pass preflight and fail during backup or staging. Conversely, a full host drive can reject a mounted volume with sufficient capacity. The required-size calculation also counts dev’s excluded `logs` and `config`. Query available bytes for the resolved destination volume and size the files actually being staged. [promote-dev-to-prod.ps1, lines 97–102, 110–130](D:/source/ExchangeAdminWeb/tools/promote-dev-to-prod.ps1:116)

**18. MEDIUM — The final instructions can send the operator to the wrong site or to a nonexistent backup.** After a custom-target promotion, the pipeline’s last line prints the bare `.\tools\deploy-pipeline.ps1 -ProdSwapBack`. That command uses the default site, pool, and backup root. The direct script prints the target-specific command earlier. The pipeline also prints “backup taken first,” and the direct script prints `Backup: $backup`, even though the supported no-database case returns `$null` before creating the destination. Conversely, an exception pruning an old read-only folder occurs *after* the swap and verified restart but before the success report, so the caller sees a failed invocation for a deployment already applied. Print the actual target and returned backup path, and report retention failure separately from the deployment outcome. [deploy-pipeline.ps1, lines 398–401](D:/source/ExchangeAdminWeb/tools/deploy-pipeline.ps1:398) · [promote-dev-to-prod.ps1, lines 784–788, 1049–1064](D:/source/ExchangeAdminWeb/tools/promote-dev-to-prod.ps1:1049) · [SqliteConfigBackup.psm1, lines 369–380](D:/source/ExchangeAdminWeb/tools/SqliteConfigBackup.psm1:369)

## What the tests establish, and what would still pass

| Test or claim | Defect the test would miss | Better check |
|---|---|---|
| **T1, backup before stop.** The assertion is `IndexOf(..., 'backup') \| Should -BeLessThan ... 'stop'`. | Removing the backup call produces index `-1`, which is less than the stop index. The test can pass with no backup. | Assert the backup event exists exactly once and that its verified output exists before comparing order. [T1, lines 506–516](D:/source/ExchangeAdminWeb/tests/ps/PromotionSwap.Tests.ps1:506) |
| **T3/T6/T7, confirmed restart.** The stand-in calls `$log.Add('start')` **before** its cancellation gate and before `if ($v.StartFails) { throw ... }`. | T7’s last event can be `start` even though no IIS state was observed. T3 cannot detect IIS refusing a start while the pool is still stopping. | Model `Stopping`, `Stopped`, failed start, and confirmed `Started` as distinct events. Assert the last observed state and preservation of the journal after failed confirmation. [harness, lines 78–99](D:/source/ExchangeAdminWeb/tests/ps/PromotionRegionHarness.ps1:78) · [T7, lines 814–821](D:/source/ExchangeAdminWeb/tests/ps/PromotionSwap.Tests.ps1:814) |
| **T6/T10, the new version has its own settings.** The expected-tree builder uses `Copy-Item -LiteralPath (Join-Path $Live 'appsettings.json') -Destination $expected`. | Those whole-tree comparisons can pass with the wrong settings because expected and actual use the same resulting file. T1 separately checks `Marker` and `PathBase`, but that does not check all other settings. | Construct expected settings from the pre-run source and intended patches. Compare all properties, including unrelated configuration. [fixture, lines 88–104](D:/source/ExchangeAdminWeb/tests/ps/PromotionSwapFixture.ps1:88) · [T6](D:/source/ExchangeAdminWeb/tests/ps/PromotionSwap.Tests.ps1:805) |
| **T10, crash recovery.** The child calls `GetCurrentProcess().Kill()` after a progress gate. | This tests process death at selected boundaries. It leaves the OS and filesystem cache running and starts recovery explicitly. It cannot prove power-loss durability, automatic restart, or cancellation during journal takeover. `Flush($true)` is applied to the temporary journal before its rename. | Exercise acquisition and release boundaries separately. Treat storage durability and boot-time IIS recovery as distinct properties requiring host-level evidence. [child harness, lines 93–99](D:/source/ExchangeAdminWeb/tests/ps/StoppedRun.ps1:93) · [journal writer, lines 456–462](D:/source/ExchangeAdminWeb/tools/PromotionSwap.psm1:456) |
| **T13/T16, exclusion and retention.** T13 holds one known journal. T16 runs retention sequentially. | Both can pass with the data-loss race in finding 1, with distinct roots for the same prod, and with two same-named sites sharing kept versions. | Interleave retention and runtime carries in two processes. Exercise alternate roots, shared pools, and same-leaf sites. [T13](D:/source/ExchangeAdminWeb/tests/ps/PromotionSwap.Tests.ps1:877) · [T16](D:/source/ExchangeAdminWeb/tests/ps/PromotionSwap.Tests.ps1:757) |
| **T12/T15, access rights.** T12 compares the returning **root’s** rules. The child check in T15 looks for explicit entries. | A returned DLL can retain stale inherited permissions. T12’s `icacls /grant` also lacks an exit-code or changed-ACL precondition, so a failed grant can leave the comparison trivially equal. | Verify the ACL change took effect and check effective read/write access on a returned binary and settings file for both the current and removed identities. [T12, lines 942–954](D:/source/ExchangeAdminWeb/tests/ps/PromotionSwap.Tests.ps1:942) · [T15, lines 743–754](D:/source/ExchangeAdminWeb/tests/ps/PromotionSwap.Tests.ps1:743) |
| **T14/T18/T19, dry run, parent cleanliness, and publication.** T14 snapshots two fixture trees. T18 samples the site parent at the stop and at the end. T19 supplies virtual-directory stand-ins. | These pass with a newly created sibling backup root, unresolved IIS aliases, or transient writes outside the snapshots. Under the literal “writes anything” rule, the first Windows PowerShell 5.1 preflight also reaches `Add-Type -TypeDefinition`, whose desktop compiler uses temporary files. | Exercise the actual entry-point preflight with a missing root and an aliased ancestor. Use a precompiled interop helper if zero filesystem writes, including compiler scratch files, is required. [T14](D:/source/ExchangeAdminWeb/tests/ps/PromotionSwap.Tests.ps1:700) · [parent assertions](D:/source/ExchangeAdminWeb/tests/ps/PromotionSwap.Tests.ps1:495) · [T19](D:/source/ExchangeAdminWeb/tests/ps/PromotionSwap.Tests.ps1:452) · [native initialization](D:/source/ExchangeAdminWeb/tools/PromotionSwap.psm1:86) |

## What I checked and found sound

- For an ordinary, trusted, same-volume layout with one writer, the forward and reverse loops use same-volume directory/file moves, refuse an existing destination, and carry the top-level runtime items separately from the version-owned `appsettings.json`. The first live rename in the normal path follows the confirmed stop and settings recheck. [swap routine](D:/source/ExchangeAdminWeb/tools/PromotionSwap.psm1:680) · [promotion ordering](D:/source/ExchangeAdminWeb/tools/promote-dev-to-prod.ps1:970)
- Staging compares relative names, file/directory types, lengths, and SHA-256 bytes. The native robocopy wrapper captures `$LASTEXITCODE` immediately and throws for codes 8 and above. The root DACL comparison checks explicit and inherited entries and the inheritance-protection flag. These checks have value for the snapshot actually inspected. [staged comparison](D:/source/ExchangeAdminWeb/tools/PromotionSwap.psm1:351) · [robocopy wrapper](D:/source/ExchangeAdminWeb/tools/promote-dev-to-prod.ps1:163) · [ACL comparison](D:/source/ExchangeAdminWeb/tools/PromotionSwap.psm1:423)
- The pipeline enforces exactly one mode. `-PlanOnly` omits `Apply` and the overwrite-consent switch for all three prod operations. I found the ordinary dry-run deployment mutations gated in the reviewed flow. All changed PowerShell files, including the test helpers, contained only ASCII. Actual IIS apply behavior already differs by edition because the script expressly refuses a missing `IIS:` drive under PowerShell 7. [mode and argument construction](D:/source/ExchangeAdminWeb/tools/deploy-pipeline.ps1:178) · [IIS provider guard](D:/source/ExchangeAdminWeb/tools/promote-dev-to-prod.ps1:493)
- No application UI, Exchange, Graph, AD authorization, or session code changed in this range. The changed operator help is in the pipeline, README, and database operations guide. Two additional documentation corrections matter during recovery. README line 1893 gives the `LogRoot` backup location for every deployment, although promotion uses `BackupRoot`. The operations guide says staged and kept versions “hold no database,” although between renames either can hold the only copy of production’s runtime `config` directory. [README](D:/source/ExchangeAdminWeb/README.md:1893) · [database operations guide](D:/source/ExchangeAdminWeb/docs/ConfigDbOperations.md:259) · [runtime carries](D:/source/ExchangeAdminWeb/tools/PromotionSwap.psm1:752)

The first corrective slice should serialize the full transaction, including repair cleanup and retention, and make journal deletion conditional on verified folders **and** a verified production restart. The hard-kill guarantee also requires recovery outside the promoting process.

---

## Second pass (narrow)

1. The first heading in `AGENTS.md` at the requested head is `# Agent Guidance`.
2. `git rev-parse 722a9c41` printed `722a9c4195a39b590b6b5d77564eaca61521d560`.

**The range is not clean.** The most serious finding is a race that can delete production’s runtime files during a swap-back. I also found paths where repair discards its journal while production is down, and where the pipeline reports a successful promotion that never began.

## Findings

**1. CRITICAL — Retention can delete production’s runtime files during the next swap-back.** The outer `finally` calls `Exit-PromotionRun` at line 983. That releases the journal at line 929. Retention runs later, at line 1052. Its deletion is recursive. [promote-dev-to-prod.ps1](D:/source/ExchangeAdminWeb/tools/promote-dev-to-prod.ps1:983) · [PromotionSwap.psm1](D:/source/ExchangeAdminWeb/tools/PromotionSwap.psm1:829)

```powershell
Exit-PromotionJournal -Keep:(-not $whole)
```

```powershell
$old = @(Get-KeptVersion -BackupRoot $BackupRoot -Leaf $Leaf | Select-Object -Skip $Retention)
```

With `-BackupRetention 1`, pause promotion A after it releases the journal. Swap-back B takes the journal, renames live to a newer `previous` folder, and carries `config` into the older `previous` folder it is returning to live. A resumes and deletes that older folder. B’s next rename fails. Its rollback enumerates the now-missing incoming folder as empty, restores the outgoing folder, and can report `WentBack` with production’s `config` gone. The lost data can include the jobs database. Repair has the same race with staging: line 605 releases its journal before lines 608–609 delete the shared staged path. Hold the lock through both cleanup operations and exclude every directory referenced by an active transaction from retention. [PromotionSwap.psm1, missing-folder return](D:/source/ExchangeAdminWeb/tools/PromotionSwap.psm1:275) · [rollback](D:/source/ExchangeAdminWeb/tools/PromotionSwap.psm1:770) · [repair cleanup](D:/source/ExchangeAdminWeb/tools/promote-dev-to-prod.ps1:605)

**2. HIGH — Ctrl+C during journal adoption can destroy the only automatic recovery record.** Repair takes the existing journal at line 643, validates it at line 585, and only then assigns `$script:swapRecord` at line 590. Cleanup starts from the following default. [journal adoption](D:/source/ExchangeAdminWeb/tools/promote-dev-to-prod.ps1:643) · [validation](D:/source/ExchangeAdminWeb/tools/promote-dev-to-prod.ps1:585) · [cleanup](D:/source/ExchangeAdminWeb/tools/promote-dev-to-prod.ps1:922)

```powershell
$whole = $true
if ($null -ne $script:swapRecord) {
```

If the original process died after moving live aside, a pipeline stop during that validation runs both `finally` blocks with a null record. Neither settles the folders. Cleanup deletes the held journal because `$whole` is still true. A validation **throw** takes the same path, for example when a syntactically valid JSON record contains a path on which `GetFullPath` throws. Production can remain without its live folder, and the next repair cannot identify the transaction. An adopted journal should default to *keep* until recovery positively establishes a terminal state. [path conversion](D:/source/ExchangeAdminWeb/tools/PromotionSwap.psm1:582) · [journal deletion](D:/source/ExchangeAdminWeb/tools/PromotionSwap.psm1:615)

**3. HIGH — A failed IIS restart deletes the journal and makes the next repair return success.** `Complete-ProdSwap` catches the restart throw. Journal deletion then considers only the folder outcome. [restart catch](D:/source/ExchangeAdminWeb/tools/promote-dev-to-prod.ps1:909) · [journal decision](D:/source/ExchangeAdminWeb/tools/promote-dev-to-prod.ps1:924)

```powershell
$script:poolStartError = $_.Exception.Message
```

```powershell
$whole = ($null -ne $script:swapOutcome -and ($script:swapOutcome.Outcome -eq 'Swapped' -or $script:swapOutcome.Outcome -eq 'Unchanged'))
```

If IIS leaves the pool stopped, the first command correctly throws a restart failure, but its journal is already gone. After the IIS problem is corrected, `-ProdRepair` sees the live directory, prints `Write-Ok "Nothing to repair: there is no promotion journal at $journal"`, and returns without starting the pool. Keep the journal while a verified restart is outstanding. Also use the restart result when formatting the failure verdict. Lines 1018–1028 can currently say both that production is running and that its pool is down. [no-journal return](D:/source/ExchangeAdminWeb/tools/promote-dev-to-prod.ps1:658) · [failure verdict](D:/source/ExchangeAdminWeb/tools/promote-dev-to-prod.ps1:1018)

**4. HIGH — Repair can start the wrong pool and declare production recovered.** The journal records the three folder paths at lines 671–673 but omits the pool identity. Repair uses the argument supplied to the *new* command. [journal fields](D:/source/ExchangeAdminWeb/tools/promote-dev-to-prod.ps1:668) · [repair restart](D:/source/ExchangeAdminWeb/tools/promote-dev-to-prod.ps1:594)

```powershell
Start-AppPoolChecked -Name $ProdAppPoolName
```

If the interrupted deployment used a custom pool and the repair uses the default name of another existing pool, verification returns `Started` for that other pool. Repair announces that production’s pool is running, deletes the journal, and exits successfully. The actual production pool stays stopped. Record the pool whose binding was verified before the stop, and verify the recovery target against IIS before clearing the journal. [original binding check](D:/source/ExchangeAdminWeb/tools/promote-dev-to-prod.ps1:347) · [repair success and release](D:/source/ExchangeAdminWeb/tools/promote-dev-to-prod.ps1:603)

**5. HIGH — Finishing yesterday’s swap can report today’s unattempted promotion as successful.** An automatic repair assigns the earlier transaction to `$script:swapRecord`. If its first restart throws at line 594, execution never reaches the assignments that clear the old transaction, or the initialization of today’s build. The outer `finally` can then settle the old record as `Swapped` and successfully retry the restart. [repair](D:/source/ExchangeAdminWeb/tools/promote-dev-to-prod.ps1:590) · [new promotion entry](D:/source/ExchangeAdminWeb/tools/promote-dev-to-prod.ps1:959)

```powershell
if ($promotionFailed -and $finalOutcome -eq 'Swapped' -and $mode -ne 'repair' -and -not $poolStartError) {
```

```powershell
$promotionFailed = $false
```

Those lines convert the caught repair failure into success for the **requested** mode. The pipeline can exit 0 saying production runs today’s dev build even though that build was never staged. Keep the adopted transaction’s outcome separate and require the requested transaction’s identity before converting its failure to success. [failure conversion](D:/source/ExchangeAdminWeb/tools/promote-dev-to-prod.ps1:1002) · [pipeline success message](D:/source/ExchangeAdminWeb/tools/deploy-pipeline.ps1:401)

**6. HIGH — Repair accepts a live directory that is visibly missing its runtime files.** The state reader enumerates what remains in outgoing, but its `Complete` branch ignores that result. [state classification](D:/source/ExchangeAdminWeb/tools/PromotionSwap.psm1:660)

```powershell
elseif ($l -eq 'folder' -and $o -eq 'folder' -and $i -eq 'absent') { $kind = 'Complete' }
```

```powershell
if ($state.Kind -eq 'Complete') { return (New-SwapResult -Outcome 'Swapped' -Where $state.Where) }
```

For example, after a process dies following the first rename, an operator puts the staged folder at the missing live path before running repair. `config`, `logs`, and the production settings override are still in outgoing. Repair takes the early `Swapped` return, starts the pool, and erases the journal. At minimum, refuse `Complete` while outgoing contains runtime items. Recording the runtime inventory before the first rename would also let repair verify what actually reached live. [early return](D:/source/ExchangeAdminWeb/tools/PromotionSwap.psm1:740) · [journal release](D:/source/ExchangeAdminWeb/tools/promote-dev-to-prod.ps1:605)

**7. HIGH — Two backup roots give two runs independent locks on the same live folder.** The lock name comes entirely from the caller’s backup root and the live folder’s leaf. [layout](D:/source/ExchangeAdminWeb/tools/PromotionSwap.psm1:174)

```powershell
JournalPath     = Join-Path $root "$leaf.promotion-journal.json"
```

Two commands with the same `-ProdPath` and different valid backup roots can both pass staging and the verified stop. Pause A immediately after its incoming-to-live rename. B can complete its own swap, then A can resume. A sees live present, its own outgoing present, and its own incoming absent. It returns `Swapped` and reports A’s build live while production holds B’s. No rename needs to throw. Serialize by canonical production identity independently of `-BackupRoot`, and associate that identity with its active journal location. [stop and swap](D:/source/ExchangeAdminWeb/tools/promote-dev-to-prod.ps1:971) · [completion inference](D:/source/ExchangeAdminWeb/tools/PromotionSwap.psm1:667)

**8. HIGH — Swap-back can publish an unstartable kept version.** Its content checks require `appsettings.json` and the absence of runtime items. A kept folder with an intact `web.config` and settings but a missing `ExchangeAdminWeb.dll` passes. The final verification checks the IIS pool state. [kept-version checks](D:/source/ExchangeAdminWeb/tools/promote-dev-to-prod.ps1:717) · [IIS start verification](D:/source/ExchangeAdminWeb/tools/AppPoolControl.psm1:356)

```powershell
if (-not [System.IO.File]::Exists((Join-Path $kept $VersionFileName))) { $problems += "it holds no $VersionFileName" }
```

```powershell
if ($state -eq 'Started') { return 'Started' }
```

An on-demand pool can reach `Started` before the first request tries to load the absent assembly. Swap-back exits successfully, and the first request fails. Verify the kept build against a manifest before stopping production. Reserve the claim that the application runs for an application-level check. [swap-back success message](D:/source/ExchangeAdminWeb/tools/promote-dev-to-prod.ps1:1059)

**9. HIGH — Staging can remove the pool’s only read access to an application binary.** The staged ACL comparison uses the production **root** as its reference, then rejects explicit permissions on staged children. [staging checks](D:/source/ExchangeAdminWeb/tools/promote-dev-to-prod.ps1:841)

```powershell
$problems += @(Compare-FolderAccess -Reference $prod -Difference $staged)
```

Consider a working deployment where the pool can traverse the root and has an explicit read grant on a required binary. The staged file inherits the root permissions and loses that grant. Verification passes, the swap succeeds, and the worker cannot read the binary. The README confirms that the prior mirror preserved such an entry on an overwritten file. Check the pool identity’s effective access to required files before stopping it, or preserve the necessary child grants. [child ACL check](D:/source/ExchangeAdminWeb/tools/PromotionSwap.psm1:444) · [README](D:/source/ExchangeAdminWeb/README.md:1840)

**10. MEDIUM — A final state-read failure can produce both an outage message and exit 0.** If both final settle attempts throw, the catch records the exception and clears the outcome. It never sets the main failure flag. [settle catch](D:/source/ExchangeAdminWeb/tools/promote-dev-to-prod.ps1:891)

```powershell
$script:swapOutcome = $null
$script:swapSettleError = $_.Exception.Message
```

For example, let the last rename succeed and then deny enumeration of outgoing during both final reads. The script prints `PROD IS NOT SERVING`, retains the journal, successfully starts the pool, and can still print `Promoted: prod now runs the new version` and exit 0. The read failure established neither verdict. Require a confirmed final folder outcome for success, and report an unreadable state as unknown. [unknown-state message](D:/source/ExchangeAdminWeb/tools/promote-dev-to-prod.ps1:549) · [success path](D:/source/ExchangeAdminWeb/tools/promote-dev-to-prod.ps1:1061)

**11. MEDIUM — Swap-back can select the wrong predecessor after the clock moves backward.** Selection and retention use local wall-clock names. [timestamp](D:/source/ExchangeAdminWeb/tools/promote-dev-to-prod.ps1:470) · [ordering](D:/source/ExchangeAdminWeb/tools/PromotionSwap.psm1:799)

```powershell
$timestamp = Get-Date -Format "yyyyMMddHHmmss"
```

```powershell
} | Sort-Object -Property Name -Descending)
```

If one promotion finishes at 01:55 before a daylight-saving clock change and the next at 01:05 afterward, the second promotion’s outgoing version sorts behind the first. With retention 1, the second promotion deletes the version it has just told the administrator it kept. With greater retention, swap-back can select the wrong predecessor. Record an explicit predecessor under the lock and order retention by a monotonic sequence. The swap-back selection at line 663 should also happen after acquisition at line 679 so another run cannot invalidate it. [selection and acquisition](D:/source/ExchangeAdminWeb/tools/promote-dev-to-prod.ps1:663) · [retention](D:/source/ExchangeAdminWeb/tools/PromotionSwap.psm1:829)

**12. MEDIUM — A no-journal repair creates a directory beside production.** The layout rejects a backup root inside live or containing live. A sibling passes. Apply mode creates the backup root before taking the no-journal repair return. [layout guard](D:/source/ExchangeAdminWeb/tools/PromotionSwap.psm1:238) · [directory creation](D:/source/ExchangeAdminWeb/tools/promote-dev-to-prod.ps1:641)

```powershell
if (-not [System.IO.Directory]::Exists($layout.BackupRoot)) { New-Item -ItemType Directory -Path $layout.BackupRoot -Force | Out-Null }
```

With live at `D:\inetpub\ExchangeAdminWeb`, `-Repair -Apply -BackupRoot D:\inetpub\PromotionBackups` creates and leaves `D:\inetpub\PromotionBackups`, then says there is nothing to repair. This contradicts both README claims about the parent and no-journal repair. Check for a journal without creating its parent, and reject backup-root creation that would add an entry to production’s parent. [README parent guarantee](D:/source/ExchangeAdminWeb/README.md:1832) · [README repair guarantee](D:/source/ExchangeAdminWeb/README.md:1874)

**13. MEDIUM — A refused second run reports the first run’s production state incorrectly.** A held journal causes `Write-Fail` to throw. Since the *second* run never requested a stop, its final verdict uses this line. [held-journal refusal](D:/source/ExchangeAdminWeb/tools/promote-dev-to-prod.ps1:643) · [verdict](D:/source/ExchangeAdminWeb/tools/promote-dev-to-prod.ps1:1022)

```powershell
"$runName refused before anything was changed: $promotionError Prod was not touched: it is still $wasName and was never stopped."
```

If the holder is between renames, production’s pool is stopped and its live folder is missing. The same reporting mistake appears in dry-run repair: line 635 prints “Nothing to repair” for a missing journal even when live is absent, a condition apply mode correctly refuses at line 656. Report only what the refused run changed and make dry-run repair perform the same live-directory check. [dry-run branch](D:/source/ExchangeAdminWeb/tools/promote-dev-to-prod.ps1:635) · [apply branch](D:/source/ExchangeAdminWeb/tools/promote-dev-to-prod.ps1:654)

**14. MEDIUM — A persistent rename refusal leaves live missing despite the stated whole-folder guarantee.** After the first rename, a persistent open handle in outgoing `config` can block both carrying that directory forward and renaming outgoing back to live. The helper catches the filesystem exceptions, exhausts both directions, and returns the following result. [rename catch](D:/source/ExchangeAdminWeb/tools/PromotionSwap.psm1:697) · [terminal result](D:/source/ExchangeAdminWeb/tools/PromotionSwap.psm1:787)

```powershell
return (New-SwapResult -Outcome 'InBetween' -Refusal ($refusals -join '; ') -Refusals $refusals.ToArray() -Where $now.Where)
```

The script retains the journal and asks IIS to start while live is absent. That recovery behavior is described accurately later in the README, but the earlier README guarantee says “always on a folder that is one whole version,” and the pipeline help makes the same unconditional promise. The state message at line 568 also says the pool “was started” **before** line 909 attempts the start. Qualify the help and emit the pool result after verification. [README guarantee](D:/source/ExchangeAdminWeb/README.md:1812) · [documented exception](D:/source/ExchangeAdminWeb/README.md:1870) · [pipeline help](D:/source/ExchangeAdminWeb/tools/deploy-pipeline.ps1:17) · [premature restart message](D:/source/ExchangeAdminWeb/tools/promote-dev-to-prod.ps1:568)

## Paths checked and found sound

- With one run and the default layout, staging, settings preparation, database backup, and their temporary files target the backup root. The renames touch only production’s own entry in its parent. A staging failure, database-tool failure, or robocopy exit code of 8 or higher occurs before the pool stop. [staging](D:/source/ExchangeAdminWeb/tools/promote-dev-to-prod.ps1:828) · [robocopy exit handling](D:/source/ExchangeAdminWeb/tools/promote-dev-to-prod.ps1:172)
- A binding refusal occurs before the stop-request flag is set. A stop request that subsequently throws leaves the flag set, so cleanup attempts a restart. A changed production settings hash throws before the first rename. [stop ordering](D:/source/ExchangeAdminWeb/tools/promote-dev-to-prod.ps1:347) · [settings check](D:/source/ExchangeAdminWeb/tools/promote-dev-to-prod.ps1:857)
- For a single transaction with intact inputs, I traced a refused first rename, failure after each runtime carry, rollback after a refused incoming-to-live rename, a pipeline stop in the swap body, and a single stop during the inner restart. The outer `finally` re-enters settlement and restart when the inner one was interrupted. A hard process kill between renames leaves a journal from which a later uninterrupted repair can finish or reverse the swap. [rename sequence](D:/source/ExchangeAdminWeb/tools/PromotionSwap.psm1:745) · [nested cleanup](D:/source/ExchangeAdminWeb/tools/promote-dev-to-prod.ps1:975)
- The pipeline forwards the three production modes and lets a terminating child-script error propagate before printing its own success message. It does not mistake a successful robocopy’s residual native exit code for a failed promotion. No in-app UI help changed in this range. [pipeline invocation](D:/source/ExchangeAdminWeb/tools/deploy-pipeline.ps1:387)

This was a static review of the specified Git objects. I ran no builds, tests, deployment scripts, or network commands, and made no repository changes.