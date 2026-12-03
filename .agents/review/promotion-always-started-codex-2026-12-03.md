Verbatim result of the cross-family general pass on the promotion fix ON ITS BRANCH before merging (range 9b2ddc83..d30ad360, fix/promotion-prod-always-started), codex-commercial, gpt-6.2-astra, xhigh, 2026-12-03, name pt.

Triage and outcome: .agents/review/reviewer-comparison.md (PROMOTION: PROD IS ALWAYS STARTED).

1. The first heading in `AGENTS.md` at the specified head is `# Agent Guidance`.
2. `git rev-parse d30ad360` printed `d30ad360519d723f81b786f381bd18e3a5736267`.

The new `finally` condition removes the old rollback gate. On the ordinary failure paths I traced, the script calls the start helper once, after rollback finishes, and still throws. I found six defects in the recovery reporting, the restart path, and its tests.

### 1. HIGH — An unconfirmed start can direct an administrator to mirror over a running site

IIS can accept the start and then fail the state read. The helper explicitly throws `"Cannot read the state of app pool '$Name', so it cannot be confirmed running"`. The verdict turns that into `"prod is DOWN until it is started by hand"`. The instruction to stop the pool before copying appears only under `-not $poolStartError`. An administrator following the verdict can therefore mirror the backup over active production files. This path becomes reachable after an incomplete rollback in this range. [AppPoolControl.psm1, lines 344–356](D:/source/ExchangeAdminWeb/tools/AppPoolControl.psm1:344) · [promote-dev-to-prod.ps1, lines 661–672](D:/source/ExchangeAdminWeb/tools/promote-dev-to-prod.ps1:661)

Preserve the IIS error and report the pool state as unknown when verification fails. Whenever the verdict advises a manual mirror, tell the administrator to confirm the pool is stopped before copying and to start it immediately afterward. The README’s claim that prod is down after any start failure needs the same qualification. [README.md, lines 2621–2627](D:/source/ExchangeAdminWeb/README.md:2621)

### 2. HIGH — A rollback copy error can hide a missing production settings file

Suppose `appsettings.json` disappears after backup on a run without `-CopyAppSettings`. The settings step throws `"appsettings.json was not found"`. If the rollback then exits 8, its exit-code check throws **before** `$settingsMissingAtEnd = $true` can run. With the backup present, the final verdict advises `"Leave out its appsettings*.json files too"` and the pool is started. Following that advice leaves the required production file missing. If that file supplied `ConfigStore:Path`, the application can select its instance-local database. Starting the pool makes this earlier reporting gap materially worse. [promote-dev-to-prod.ps1, lines 177–181](D:/source/ExchangeAdminWeb/tools/promote-dev-to-prod.ps1:177) · [lines 568–578](D:/source/ExchangeAdminWeb/tools/promote-dev-to-prod.ps1:568) · [lines 653–666](D:/source/ExchangeAdminWeb/tools/promote-dev-to-prod.ps1:653) · [Program.cs, lines 49–61](D:/source/ExchangeAdminWeb/Program.cs:49)

Check the final settings-file state independently of the rollback exit code, while preserving the existing rollback-completion rule. If the file is missing, name the latest known-good production copy as the recovery source. If the check fails, tell the administrator to verify the file. Preserve the exclusions for other settings files.

### 3. MEDIUM — The missing-settings verdict says prod started even when the start failed

If robocopy exits 0–7, the settings check finds the file missing, and IIS then refuses the start, the same thrown verdict says both `"prod was started without it: put it back … then recycle the pool"` and `"prod is DOWN until it is started by hand"`. Recycling a stopped pool does not perform the required start. The new failed-start test misses this combination. Its negative assertion checks only `'was started again'`. [promote-dev-to-prod.ps1, line 655](D:/source/ExchangeAdminWeb/tools/promote-dev-to-prod.ps1:655) · [line 672](D:/source/ExchangeAdminWeb/tools/promote-dev-to-prod.ps1:672) · [AppPoolControl.Tests.ps1, lines 2263–2267](D:/source/ExchangeAdminWeb/tests/ps/AppPoolControl.Tests.ps1:2263)

Give the file-recovery instruction independently of the pool outcome. After restoring the file, recycle a confirmed running pool, start a stopped pool, or check an unknown state first. Exercise missing settings and failed start together.

### 4. MEDIUM — The verdict claims an exact file mixture and a serving application without establishing either

The unconditional success text for a restart after incomplete rollback says `"prod is now serving its folder as it is: part new build, part old, part restored."` The new unlaunchable-robocopy test supplies a direct counterexample. Its expected events are `'stop,start'` because neither copy ran. In that case this run changed no production binaries. Another test explicitly expects `'old build'` after the rollback copy succeeded and only the settings check failed. IIS returning `'Started'` also proves only the pool state. An application with unloadable binaries can still fail its first request. The README repeats the stronger claim. [promote-dev-to-prod.ps1, line 666](D:/source/ExchangeAdminWeb/tools/promote-dev-to-prod.ps1:666) · [AppPoolControl.Tests.ps1, lines 2256–2260](D:/source/ExchangeAdminWeb/tests/ps/AppPoolControl.Tests.ps1:2256) · [lines 2586–2592](D:/source/ExchangeAdminWeb/tests/ps/AppPoolControl.Tests.ps1:2586) · [AppPoolControl.psm1, line 356](D:/source/ExchangeAdminWeb/tools/AppPoolControl.psm1:356) · [README.md, lines 2619–2621](D:/source/ExchangeAdminWeb/README.md:2619)

Say that IIS confirmed the pool started against the production folder. Warn that it can serve a mixture when a copy may have partially run. Where the script knows neither copy launched, or knows the rollback copy succeeded and settings verification failed, say so explicitly.

### 5. MEDIUM — A host-output error can skip the IIS start or erase the verdict

`Start-AppPoolChecked` executes `Write-Step "Starting prod app pool: $Name"` before calling `Start-AppPoolVerified`. If the PowerShell host throws while writing that banner after rollback, the helper exits before issuing the IIS request. The `finally` catch then executes another unguarded `Write-Host`. If that write throws, execution never reaches `throw $verdict`. This range exposes incomplete rollbacks to both failure modes. [promote-dev-to-prod.ps1, lines 357–361](D:/source/ExchangeAdminWeb/tools/promote-dev-to-prod.ps1:357) · [lines 610–615](D:/source/ExchangeAdminWeb/tools/promote-dev-to-prod.ps1:610) · [line 675](D:/source/ExchangeAdminWeb/tools/promote-dev-to-prod.ps1:675)

Make restart logging best-effort so a banner cannot prevent the IIS call. Keep the `finally` catch to recording the start error. The final verdict already has a place to report it.

### 6. LOW — The failed-start test passes if the rollback verdict is discarded

The test asserts the exact event sequence, matches `"The prod app pool is also NOT running (rapid-fail protection)"`, and rejects `'was started again'`. Changing `$verdict +=` to `$verdict =` would discard the rollback failure and recovery instructions while satisfying all three assertions. That is the specific regression this test is meant to catch. [AppPoolControl.Tests.ps1, lines 2263–2267](D:/source/ExchangeAdminWeb/tests/ps/AppPoolControl.Tests.ps1:2263) · [promote-dev-to-prod.ps1, lines 670–675](D:/source/ExchangeAdminWeb/tools/promote-dev-to-prod.ps1:670)

Assert that the **same thrown message** contains the rollback exit code, the manual recovery instruction, and the start error.

### What checked out

- The start call uses `$ProdAppPoolName` and follows the synchronous rollback. I found no early return or second start in the changed control flow. Ordinary pre-stop refusals leave the flag clear, an `Absent` result clears it, and a stop timeout retains it. One pre-existing limit matters for the reverse check: the caller sets the flag before `Stop-AppPoolVerified` performs its existence probe. If that probe itself throws, a start can be attempted before an IIS stop was issued. [promote-dev-to-prod.ps1, lines 325–344](D:/source/ExchangeAdminWeb/tools/promote-dev-to-prod.ps1:325) · [AppPoolControl.psm1, lines 84–97](D:/source/ExchangeAdminWeb/tools/AppPoolControl.psm1:84)
- Dry-run start returns immediately after printing its plan. The rollback mirror arguments, settings exclusions, full-path database-backup exclusion, and completion checks are unchanged. Both copy paths accept 0–7 and treat negative values and 8 or greater as failures. The deployment pipeline still propagates the thrown verdict. The operations script is ASCII. [promote-dev-to-prod.ps1, line 128](D:/source/ExchangeAdminWeb/tools/promote-dev-to-prod.ps1:128) · [line 349](D:/source/ExchangeAdminWeb/tools/promote-dev-to-prod.ps1:349) · [line 563](D:/source/ExchangeAdminWeb/tools/promote-dev-to-prod.ps1:563) · [deploy-pipeline.ps1, line 322](D:/source/ExchangeAdminWeb/tools/deploy-pipeline.ps1:322)
- The exact event assertions would catch restoration of the old no-start condition, a duplicate start, or a start before rollback. Setting `$ErrorActionPreference = 'Stop'` in the lifted region matches production. The older refusal, timeout, and failed-mirror cases still use explicit throws and check their outcomes. The range changed dry-run help and README text. It changed no in-app help file. [AppPoolControl.Tests.ps1, line 2147](D:/source/ExchangeAdminWeb/tests/ps/AppPoolControl.Tests.ps1:2147) · [lines 2185–2228](D:/source/ExchangeAdminWeb/tests/ps/AppPoolControl.Tests.ps1:2185)

This was a static review of the requested Git objects. No builds, tests, or repository scripts were run.