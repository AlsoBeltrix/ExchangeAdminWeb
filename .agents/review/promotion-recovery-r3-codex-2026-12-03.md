# Package T made simpler (branch fix/queue-t-promotion-recovery) - third and last Codex review, verbatim

Reviewer: codex-commercial / `gpt-6.2-astra` / xhigh; read-only, blind; base 3ae3b5e3 .. head ac01cbda; 2026-12-03; one general pass on the branch, made BEFORE the merge. Triage: `.agents/review/reviewer-comparison.md`.

---

1. First heading in `AGENTS.md` at the reviewed head: `# Agent Guidance`
2. `git rev-parse ac01cbda` printed `ac01cbda1f758725a9bbecc0c3c7d7afa06c2049`

**The recovery is not fully sound.** The native exit-code check, exclusion arguments, and restart gate are sound for the stated conditions. The clearest false verdict is in the new Pester fixture itself. It leaves production with malformed settings, requests a pool start, and expects “Prod has been restored from backup.”

### 1. HIGH — Recovery declares prod restored with settings known to prevent startup

Without `-CopyAppSettings`, an administrator’s edit after the backup can leave `appsettings.json` truncated. `ConvertFrom-Json` throws during the settings step. The rollback correctly preserves the edit, but its only settings check is `Test-Path -LiteralPath $prodAppSettings -PathType Leaf`. It then sets `$rolledBack = $true`. The new test explicitly expects both `'stop,mirror,rollback,start'` and `'Promotion failed and was rolled back. Prod has been restored from backup.'` for these malformed bytes. [Promotion script, line 574](D:/source/ExchangeAdminWeb/tools/promote-dev-to-prod.ps1:574) · [Pester case, line 2432](D:/source/ExchangeAdminWeb/tests/ps/AppPoolControl.Tests.ps1:2432)

This leaves a production outage behind a restoration verdict. IIS can report the pool `Started` before the application loads the malformed file through `WebApplication.CreateBuilder(args)`. Preserve the administrator’s bytes and report that the binaries were restored. If the preserved settings still cannot be loaded, keep the pool stopped and include the parsing error in the verdict. [IIS check, line 356](D:/source/ExchangeAdminWeb/tools/AppPoolControl.psm1:356) · [Application startup, line 24](D:/source/ExchangeAdminWeb/Program.cs:24)

### 2. HIGH — Following the manual instructions can leave new-build files and dev settings in prod

The verdict says **“copy the binaries from the backup folder”** and, after the opted-in settings step, **“Copy its appsettings\*.json files too.”** Copying files over prod omits the deletion part of `/MIR`. If the forward mirror installs `added.dll` and the rollback exits 8 before removing it, following the instructions leaves that DLL in prod. More seriously, if prod originally had no `appsettings.json`, the settings step created dev’s file, and rollback failed, there is no backed-up file to copy over it. Dev’s settings survive the manual procedure. The automatic-recovery tests explicitly expect both kinds of destination-only file to disappear. [Manual verdict, lines 637–645](D:/source/ExchangeAdminWeb/tools/promote-dev-to-prod.ps1:637) · [DLL assertion, line 2425](D:/source/ExchangeAdminWeb/tests/ps/AppPoolControl.Tests.ps1:2425) · [Settings assertion, line 2454](D:/source/ExchangeAdminWeb/tests/ps/AppPoolControl.Tests.ps1:2454)

Tell the administrator to reconcile the included files to the backup, including removal of files introduced by the promotion. Call out the newly created `appsettings.json` explicitly. Keep the exclusions for `logs`, `config`, the database backup, and settings outside the opted-in case.

### 3. MEDIUM — The missing-settings verdict gives no way to clear its own restart blocker

The rollback can throw that prod’s `appsettings.json` **“was a file when this promotion started and is not one now.”** If settings were excluded, the same verdict then says **“Do not copy its appsettings\*.json files.”** The new test exercises exactly this state. Following the instructions leaves the required production file missing. [Rollback check, line 575](D:/source/ExchangeAdminWeb/tools/promote-dev-to-prod.ps1:575) · [Manual instruction, line 640](D:/source/ExchangeAdminWeb/tools/promote-dev-to-prod.ps1:640) · [Pester case, line 2478](D:/source/ExchangeAdminWeb/tests/ps/AppPoolControl.Tests.ps1:2478)

For this failure, tell the administrator to recover the latest known-good **production** `appsettings.json`, reconcile any post-backup edits, and confirm the file is present before starting the pool. Other settings files can stay untouched.

### 4. MEDIUM — The new README promises a settings restoration that `/MIR` can skip

The README says settings **“come back from the backup.”** After `-CopyAppSettings`, dev’s file can have different contents but the same size and last-write time as the backed-up prod file. If the settings patch then fails, for example on a sharing violation before replacement, ordinary robocopy comparison can skip that file. The leaf check passes, and prod can restart with dev’s bytes. The new byte-comparison test uses different-sized prod and dev fixtures, so it does not cover this case. [README, line 2609](D:/source/ExchangeAdminWeb/README.md:2609) · [Rollback invocation, line 568](D:/source/ExchangeAdminWeb/tools/promote-dev-to-prod.ps1:568) · [Test fixtures, line 2237](D:/source/ExchangeAdminWeb/tests/ps/AppPoolControl.Tests.ps1:2237)

The metadata-based skip already existed at the base. The range adds the unconditional operator assurance. To support that assurance, compare the included settings with the backup before declaring recovery complete and cover equal timestamps and lengths with different bytes.

### 5. LOW — The dry run skips the missing-file check even when no copy will supply the file

`Set-AppsettingsPathBase` now returns from `if (-not $Apply)` before its `Test-Path` check. Without `-CopyAppSettings`, if prod’s file disappears after preflight, the dry run prints the patch plan and can finish normally. A real run encountering the same state throws and leaves the pool stopped after rollback. Scope the dry-run exception to a settings file that the preceding planned copy would supply. [Dry-run return, lines 179–188](D:/source/ExchangeAdminWeb/tools/promote-dev-to-prod.ps1:179)

### 6. LOW — Recovery messages can identify the wrong kind of object as an available backup

`Get-RecoveryPathState` uses `Test-Path -LiteralPath $Path` without a path type. If the backup folder is replaced by a regular file after the initial folder check, robocopy can fail and the verdict still directs the administrator to copy from a backup folder **“which is there.”** A directory at the database backup path likewise qualifies for **“A verified pre-promotion backup is at”** that path. The opposite branch also reuses `$noBackupForRollback` to assert present-tense absence without checking again. [Path helper, line 228](D:/source/ExchangeAdminWeb/tools/promote-dev-to-prod.ps1:228) · [Database message, line 590](D:/source/ExchangeAdminWeb/tools/promote-dev-to-prod.ps1:590) · [Manual verdict, line 628](D:/source/ExchangeAdminWeb/tools/promote-dev-to-prod.ps1:628)

Probe for `Container` or `Leaf` as appropriate when composing the verdict. Give copy instructions only when the source folder can be confirmed.

### 7. LOW — The README promises a restart after a refusal that never requested a stop

The new wording says **“After a failure before the mirror … prod is started again.”** An IIS ownership refusal at `Assert-AppPoolServesPath` occurs before `$script:prodStopRequested = $true`. The `finally` correctly skips the start. If the pool was already stopped, it stays stopped despite the README’s assurance. Qualify the sentence with “after the promotion requested a stop.” [README, lines 2616–2617](D:/source/ExchangeAdminWeb/README.md:2616) · [Ownership check, line 324](D:/source/ExchangeAdminWeb/tools/promote-dev-to-prod.ps1:324) · [Restart gate, line 613](D:/source/ExchangeAdminWeb/tools/promote-dev-to-prod.ps1:613)

### 8. LOW — The new live-database test misses an ordinary quoted destination

The test titled **“never writes any database backup, or anything else, onto the live config database”** discards every `$prodConfigDbPath` whose parent is an `ExpandableStringExpressionAst`. That includes a quoted destination such as `-Destination "$prodConfigDbPath"`. Its second filter only recognizes statements containing `$prodDbBackup` or a matching database filename. A copy from another source variable to that quoted destination passes both filters. Inspect the enclosing command and argument position before exempting a string as message text. [AST exclusion, line 3180](D:/source/ExchangeAdminWeb/tests/ps/DeployInvariants.Tests.ps1:3180) · [Second filter, line 3197](D:/source/ExchangeAdminWeb/tests/ps/DeployInvariants.Tests.ps1:3197)

**Checked and found sound**

- The rollback builds zero, one, or two exclusion operands correctly. It omits `/XF` when the array is empty and passes the database backup’s full path as one argument, including spaces. `/XD logs config` remains independent. I found no real-folder test combining `-CopyAppSettings`, a reached settings step, and no database backup, so the empty-array case is verified by inspection.
- A negative robocopy exit or an exit of 8 or higher throws inside the rollback `try`. A terminating backup-folder or settings probe error reaches the same catch. Those paths leave `$rolledBack` false, preserve the reason, suppress the restart, and reach the incomplete verdict. A restart failure is recorded separately.
- The forward mirror, successful apply path, pre-mirror refusal gate, and retention call retain their base behavior. The intended dry run with `-CopyAppSettings` and no initial prod settings file reaches its plan. The README’s named backup directories match the scripts. No in-app help changed.
- The Pester fixtures lift the actual recovery statements and forward the rollback arguments to `robocopy.exe` in the real-folder cases. The assertions inspect bytes, timestamps, destination-only files, and restart events. The changed PowerShell files are ASCII, and I found no PowerShell 7-only syntax in the changes.

This was a static, local review of the specified Git objects. I ran no builds, tests, or repository scripts and made no changes.