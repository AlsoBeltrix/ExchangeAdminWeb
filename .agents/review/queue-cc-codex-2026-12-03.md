Verbatim result of the cross-family general pass on package CC (the deploy and promotion scripts' five defects) ON ITS BRANCH before merging (range ea7330fd..f0da4a47, fix/queue-cc-ops-scripts), codex-commercial, gpt-6.2-astra, xhigh, 2026-12-03, name qcc.

Triage and outcome: .agents/review/reviewer-comparison.md (PACKAGE CC).

**Capability proof**

1. The first heading in `AGENTS.md` at the requested head is `# Agent Guidance`.
2. `git rev-parse f0da4a47` printed `f0da4a473cfc0dc0c65b2d3e4320dcfd39bac31a`.

**The range has production data-loss and false-success cases.** The most consequential are that the new check can approve the wrong database path, and rollback can report that production settings were restored while dev’s bytes are still in place.

### HIGH — Filesystem aliases defeat both the database check and the staging safeguard

The database check uses `[System.IO.Path]::GetFullPath($DbPath)` and returns success immediately when `-not $db.StartsWith($site + '\', ...)`. Suppose `D:\SharedData` is a directory junction to `D:\Web\Prod\data`, and the configured database is `D:\SharedData\live.db`. The strings have different prefixes. The mirror still encounters the actual file as `D:\Web\Prod\data\live.db` and can purge it. The installer can do this with `-SkipConfigBackup`.

The deploy normalizer has the same limitation. It checks `$folder -eq [System.IO.Path]::GetPathRoot($full).TrimEnd('\', '/')`. If the site path is a junction to its parent, `"$PublishPath.staging.$timestamp"` is physically **inside** the target. A junction to a volume root also passes the textual root check. Resolve existing directories by filesystem identity, including the nearest existing parent for a fresh install. Check the physical relationship between site, staging, and database before accepting the paths. The repo already has Windows handle-based resolution code. [Database comparison, lines 346–355](D:/source/ExchangeAdminWeb/tools/SqliteConfigBackup.psm1:346) · [Deploy normalization, lines 115–124](D:/source/ExchangeAdminWeb/deploy.ps1:115) · [Staging derivation](D:/source/ExchangeAdminWeb/deploy.ps1:938) · [Existing physical-path resolver](D:/source/ExchangeAdminWeb/tools/AppPoolControl.psm1:432)

### HIGH — A valid spelling of `ConfigStore:Path` makes all three scripts check the default database

The application reads `builder.Configuration[ExchangeAdminWeb.Services.Storage.ConfigStorePath.Key]`. A top-level JSON property such as `"ConfigStore:Path": "D:\\Web\\Prod\\data\\live.db"` supplies that key. The scripts look only for `$json.PSObject.Properties['ConfigStore']`, return `$null` when that object is absent, and fall back to `config\exchangeadmin.db`.

On an upgrade with that settings file, the new guard approves the excluded default location. The verified backup can also skip the actual database. The mirror can then delete `data\live.db`, leaving the preserved settings pointing at a missing file. Read the key with the application’s configuration semantics, or explicitly refuse a recognized spelling the scripts cannot resolve. Exercise this through a real `appsettings.json` fixture. The new lifted refusal test substitutes `Resolve-ConfigDbPath`, so it cannot catch this disagreement. [Application lookup](D:/source/ExchangeAdminWeb/Program.cs:59) · [Script lookup, lines 245–249](D:/source/ExchangeAdminWeb/tools/SqliteConfigBackup.psm1:245) · [Default path](D:/source/ExchangeAdminWeb/tools/SqliteConfigBackup.psm1:321) · [Test substitution](D:/source/ExchangeAdminWeb/tests/ps/DeployInvariants.Tests.ps1:4110)

### HIGH — Promotion can delete the database named by the settings it is about to install

The new preflight resolves only `Resolve-ConfigDbPath -PublishPath $prod`. With `-CopyAppSettings`, production later receives `Copy-FileChecked -Source $devAppSettings -Destination $prodAppSettings`. Suppose prod currently names a safe external database, while dev’s settings name an existing `D:\Web\Prod\data\live.db`. The check passes and the verified backup covers prod’s old database. If the file is deletable, the forward mirror purges it before installing dev’s settings. IIS can confirm the pool started and the promotion can report completion even though the application cannot open its newly configured database.

Check both the current production database and the database the incoming settings will select, before the backup. Resolve an absent incoming key against the **production** content root. [Preflight](D:/source/ExchangeAdminWeb/tools/promote-dev-to-prod.ps1:462) · [Backup selection](D:/source/ExchangeAdminWeb/tools/promote-dev-to-prod.ps1:481) · [Mirror and settings copy, lines 530–544](D:/source/ExchangeAdminWeb/tools/promote-dev-to-prod.ps1:530)

### HIGH — A settings edit during the build or backup invalidates the database check

Deploy checks `Resolve-ConfigDbPath -PublishPath $servingFolder` before publishing, then reads `$configDbPath = Resolve-ConfigDbPath -PublishPath $PublishPath` again after publishing. Promotion likewise reads the path again after its folder backup. Neither applies the mirror check to the later value. An administrator changing a safe path to an existing `Prod\data\live.db` during that interval leaves a run that can **read and back up the new path, then delete it**. Even a successful backup leaves an outage requiring recovery.

Keep the early refusal, bind the backup to the checked settings snapshot, and detect a changed configuration before the destructive mirror. A changed path needs fresh validation before the run can proceed. [Deploy preflight](D:/source/ExchangeAdminWeb/deploy.ps1:673) · [Deploy reread and backup, lines 1010–1020](D:/source/ExchangeAdminWeb/deploy.ps1:1010) · [Promotion preflight and reread](D:/source/ExchangeAdminWeb/tools/promote-dev-to-prod.ps1:462) · [Promotion reread](D:/source/ExchangeAdminWeb/tools/promote-dev-to-prod.ps1:482)

### HIGH — A missing settings backup can produce a successful rollback verdict

The named restore is conditional on `(Test-Path -LiteralPath $backupAppSettings -PathType Leaf)`. When that returns false, control still reaches `$rollbackCopySucceeded = $true`. Consider the equal-size, equal-timestamp case this change addresses. Robocopy skips dev’s file. If the backup file disappears after that comparison and before `Test-Path`, the named copy is skipped too. The final check establishes only that prod’s path is a file. The thrown verdict says the settings “were brought back from the backup” while dev’s bytes remain.

When production originally had a settings file and this run began replacing it, make a missing backup an explicit rollback failure. Verify restored content before declaring success. Keep the separate first-install case where the correct outcome is removal of the file the run created. [Conditional copy and success flag, lines 608–612](D:/source/ExchangeAdminWeb/tools/promote-dev-to-prod.ps1:608) · [Presence check and rollback verdict, lines 620–635](D:/source/ExchangeAdminWeb/tools/promote-dev-to-prod.ps1:620) · [Settings-restored message](D:/source/ExchangeAdminWeb/tools/promote-dev-to-prod.ps1:689)

### HIGH — The new forced copy can overwrite a newer production correction

The forward settings operation replaces just root `appsettings.json`. During rollback, line 592 drops the exclusion for **all** `appsettings*.json`, then line 610 unconditionally runs `Copy-Item ... -Destination $prodAppSettings -Force` when the backup exists. A production correction saved after the rollback mirror processed that file is overwritten by the second copy. With equal size and timestamp, the new forced write also overwrites a correction the old mirror would have skipped. Separately, the broad mirror can revert an edit to `appsettings.Production.json` even though the forward settings step never wrote that file.

Keep the settings wildcard excluded from the rollback mirror. Recover the one file this run changed separately. Record what the promotion wrote and detect an intervening edit before replacing or removing it. Report a conflict when a later production version is present. The changed README currently describes the broad rollback as expected behavior. [Forward copy](D:/source/ExchangeAdminWeb/tools/promote-dev-to-prod.ps1:539) · [Rollback exclusions and forced copy, lines 591–611](D:/source/ExchangeAdminWeb/tools/promote-dev-to-prod.ps1:591) · [README, lines 2605–2612](D:/source/ExchangeAdminWeb/README.md:2605)

### MEDIUM — A settings-only restore failure gives the wrong manual recovery instructions

A successful rollback robocopy passes the exit-code check at line 601. If the subsequent named settings copy throws, `$rollbackCopySucceeded` stays false. The verdict then says prod “may be a mixture of new and old files” and tells the administrator to make the whole folder match the backup “as a mirror does.” The script already knows the binary mirror succeeded. Worse, following those directions with robocopy can skip the same equal-size, equal-timestamp settings file again.

Record binary-mirror success immediately after its exit-code check. Report the settings restore outcome separately and identify the exact file to restore by name and verify. The new failure test expects the generic mixed-build verdict, so it preserves this defect. [Success flag and catch](D:/source/ExchangeAdminWeb/tools/promote-dev-to-prod.ps1:599) · [Manual instructions](D:/source/ExchangeAdminWeb/tools/promote-dev-to-prod.ps1:725) · [Folder verdict](D:/source/ExchangeAdminWeb/tools/promote-dev-to-prod.ps1:749) · [New test](D:/source/ExchangeAdminWeb/tests/ps/AppPoolControl.Tests.ps1:2676)

### MEDIUM — Promotion and installer previews terminate at the new refusal

Promotion calls `Write-Fail` unconditionally. The installer prints `Write-Plan "REFUSED: $mirrorRefusal"` and immediately calls `Write-Fail`. With an existing database at an unsafe path and otherwise valid inputs, both previews now terminate before showing the later steps. The README says a check’s refusal is printed and counted and “the plan goes on.” Deploy implements that behavior for this same check. The new installer test explicitly requires a throw for both values of `$PlanOnly`.

In preview mode, report the refusal and continue through the read-only plan. Keep the terminating error before the first mutation in apply mode. Test for both the refusal and a later plan line. [Promotion refusal](D:/source/ExchangeAdminWeb/tools/promote-dev-to-prod.ps1:462) · [Installer refusal](D:/source/ExchangeAdminWeb/tools/Install-ExchangeAdminWeb.ps1:939) · [Installer test](D:/source/ExchangeAdminWeb/tests/ps/DeployInvariants.Tests.ps1:4163) · [README plan contract](D:/source/ExchangeAdminWeb/README.md:2546)

### MEDIUM — A non-filesystem PowerShell path can become a deployment directory

`ConvertTo-DeployFolderPath` passes `GetUnresolvedProviderPathFromPSPath($Path)` straight into `[System.IO.Path]::GetFullPath(...)` without checking which provider resolved it. A registry path such as `HKLM:\Software\Example` yields a provider-native registry name. `GetFullPath` can interpret that name as a relative filesystem path under the process directory. A confirmed fresh install can consequently create staging and configure IIS at a disk location the operator never specified.

Use the resolver overload that returns the provider and require `FileSystem` before deriving the absolute path. Include a non-filesystem provider in the normalization test. [Normalizer, lines 113–124](D:/source/ExchangeAdminWeb/deploy.ps1:113) · [Normalization test inputs](D:/source/ExchangeAdminWeb/tests/ps/DeployInvariants.Tests.ps1:669)

### LOW — Promotion creates the backup root before the promised no-change refusal

With `-Apply` and a missing `-BackupRoot`, line 389 executes `New-Item -ItemType Directory -Path $BackupRoot -Force`. The database check is at line 462. An unsafe database therefore leaves a new directory behind. If the chosen backup root is under prod, even the message “prod is unchanged” is false. The ordering test checks only that the refusal precedes `Invoke-RobocopyChecked`, so it passes with this earlier write.

Move backup-root creation below the database preflight and test with a previously absent backup root. This also brings the implementation into line with the operations guide’s “before changing anything” statement. [First write](D:/source/ExchangeAdminWeb/tools/promote-dev-to-prod.ps1:387) · [Refusal](D:/source/ExchangeAdminWeb/tools/promote-dev-to-prod.ps1:462) · [Ordering test](D:/source/ExchangeAdminWeb/tests/ps/DeployInvariants.Tests.ps1:4147) · [Operations guide](D:/source/ExchangeAdminWeb/docs/ConfigDbOperations.md:82)

### Checked and sound

- The deploy plan’s exit-code wording agrees with both real deploy mirrors. All inspected robocopy checks still accept 0–7 and throw for negative values or values of 8 and above. [Plan line](D:/source/ExchangeAdminWeb/deploy.ps1:655) · [Upgrade mirror](D:/source/ExchangeAdminWeb/deploy.ps1:1129) · [Fresh-install mirror](D:/source/ExchangeAdminWeb/deploy.ps1:1479)
- For ordinary filesystem paths, deploy resolves relative input against PowerShell’s current location, removes dot segments and trailing separators, and rejects a literal drive or UNC-share root. The database check respects the site boundary, checks directory segments below it, catches a database directly in the site root, and distinguishes `config` from `configs`. An ancestor named `logs` above the site does not exempt the database. A missing settings file on an ordinary first install resolves to the excluded `config\exchangeadmin.db`. [Deploy normalizer](D:/source/ExchangeAdminWeb/deploy.ps1:107) · [Database resolver and comparison](D:/source/ExchangeAdminWeb/tools/SqliteConfigBackup.psm1:317)
- The rollback appends the database-backup **full path** to both `/XF` and `/XD` only when it has a value. `/XD` always has `logs` and `config`. A pre-existing build folder at the exact backup-artifact path causes the database backup to refuse the collision before the pool stop. The new folder-exclusion test places a real child in the replacement folder and checks its absence from prod. [Argument construction](D:/source/ExchangeAdminWeb/tools/promote-dev-to-prod.ps1:591) · [Backup collision check](D:/source/ExchangeAdminWeb/Services/Storage/ConfigDbMaintenance.cs:66) · [Regression test](D:/source/ExchangeAdminWeb/tests/ps/AppPoolControl.Tests.ps1:2830)
- The named settings copy is gated on both `-CopyAppSettings` and reaching the settings step. Its exception is caught, and the outer `finally` still attempts the requested pool restart. The equal-metadata test checks dev’s bytes **before** rollback and prod’s original bytes afterwards. The installer gets the new helper from its already-shipped sibling module. The changed PowerShell files are ASCII. [Restore and catch](D:/source/ExchangeAdminWeb/tools/promote-dev-to-prod.ps1:608) · [Pool restart](D:/source/ExchangeAdminWeb/tools/promote-dev-to-prod.ps1:670) · [Byte assertions](D:/source/ExchangeAdminWeb/tests/ps/AppPoolControl.Tests.ps1:2665) · [Installer import](D:/source/ExchangeAdminWeb/tools/Install-ExchangeAdminWeb.ps1:899)

This was a blind, static review of the specified Git objects. I made no changes and used no network. Builds, scripts, tests, and revert-to-prove checks were not run. Windows runtime behavior for trailing-dot and trailing-space path spellings remains unverified.