# The plan for the deploy to apply the vault settings (7da4fa4e) - same-family review, 2026-12-08

One Opus agent (the author Fable), read-only, blind, one pass. The Codex harness could not run. The prompt is the
scratchpad's `codex\dvs-plan-review-prompt.txt`. Triage: `reviewer-comparison.md`. The report follows verbatim.

---

# Blind review: docs/DeployAppliesVaultSettings-Plan.md at 7da4fa4e

Reviewer: Claude (Opus 5.5), read-only. Record it as same-family.

## Capability proof

1. AGENTS.md, first heading: `# Agent Guidance`.
2. `git rev-parse 7da4fa4e` printed `7da4fa4e4d029526b4683c60dbd29033a46036db`. HEAD of the worktree is the same commit, on branch `plan/deploy-vault-settings`.

Read: the plan (whole); `deploy.ps1` 1-120, 240-1330, 1525-1650; `tools/deploy-pipeline.ps1` (whole); `tools/promote-dev-to-prod.ps1` 1-240 and 380-740; `Services/VaultSettings.cs`; `Program.cs` 24-70 and 230-250; `web.config`; `appsettings.json.sample` 70-80; `tools/Install-ExchangeAdminWeb.ps1` 385-400 and its `-RegenerateAppSettings` lines; README 2695-2720 and 3490-3545; `.agents/decisions.md` (top entry); `.github/workflows/ci.yml` 40-150; `tools/Test-AsciiOnly.ps1`; `docs/DelineaPlatform-Plan.md` (the lines that match grep); the test lines the plan cites in `tests/ps/DeployInvariants.Tests.ps1`, plus greps of `tests/ps/*`. I ran nothing except git and read-only text commands. I contacted nothing and wrote nothing other than this file.

## Findings, heaviest first

### F1. A failed replace can leave dev with a settings file nobody has checked, or with none, and the plan starts the pool on it anyway. With no file, the deploy cannot put dev back. (HIGH)

Why HIGH: it breaks the standing rule that an instance is never left half-changed. On the worst branch of this case, getting back means copying a file by hand, which the 2026-12-08 ruling forbids.

Evidence:
- The plan, §4, the "after the replace" row: "new build; pool started on whatever the file holds; no manifest; run failed". §6.4 step 3: "If the replace throws and the file is no longer at its name while the `.old` sibling is, the sibling is moved back". §6.5 step 9 leaves the `finally` unchanged.
- The `finally` in `deploy.ps1:1206-1216` starts the pool whenever the mirror succeeded: `if ($mirrorSucceeded) { ... Start-AppPoolWithRetry -Name $AppPoolName`. Nothing there looks at how the vault write ended.
- If the move back fails, there is no `appsettings.json` at its name. The next deploy, which is the plan's only way back, takes `$isUpgrade = (Test-Path $configPath) -and (-not $Force)` (`:400`) as false and refuses at `:407-409` ("No existing deployment ... FRESH INSTALL"). With `-ConfirmFreshInstall` it refuses at `:485-487` (cdt-55: "Restore that appsettings.json - earlier deploys keep copies of it under ..."). Either way the cure is a copy by hand.
- The `.old` sibling the plan keeps as evidence (§6.4 step 3; §8.1, "the `.old` sibling is kept") is named `appsettings.json.<guid>.old`. That name does not match the mirror's `/XF appsettings*.json` (`deploy.ps1:1145`), so the next deploy's `/MIR` deletes it.
- A started pool with no settings file: `Audit:LogRoot` is required at start-up (`Services/AuditLogRoot.cs`, "The app will not start without it"), so dev is down. And the run reports a failure that only names files.

What goes wrong: on the UNVERIFIED branch the instance is started on bytes nobody has proven. On the no-file branch it is down, it cannot be repaired by a deploy, and the next deploy deletes its own copy of the old file.

Change to the plan:
- When `Set-VaultSettings` ends UNVERIFIED, the pool is not started. The `finally` must also depend on a flag that the write sets, for example `$vaultWriteSettled`, true for "not attempted", "written and verified" and "NOT changed". It then leaves the pool stopped with a `LEFT STOPPED` message, as a failed mirror does.
- Name the backup sibling so the mirror keeps it, for example `appsettings.vault-<guid>.json`. That name matches `/XF appsettings*.json`; A11's scan must then skip it, and the app loads only `appsettings.<Environment>.json`. Or put the backup in `$BackupDir`, on the same volume.
- Teach the request step to recover: when `appsettings.json` is missing and exactly one such backup sibling exists, refuse with the exact go-back command. Or have the deploy restore it, previewed by `-PlanOnly`.
- Add a test: an injected replace that leaves no file, plus a failed move back, must give a pool left stopped.

### F2. Between slice 1 and slice 2, `-Prod -CopyAppSettings` silently carries dev's new vault lines to prod. (MEDIUM)

Evidence:
- `tools/deploy-pipeline.ps1:318-320` passes `CopyAppSettings`.
- `tools/promote-dev-to-prod.ps1:558-560`: `if ($CopyAppSettings) { Copy-FileChecked -Source $devAppSettings -Destination $prodAppSettings }`, followed only by the PathBase patch.
- The plan refuses the four inputs with `-CopyAppSettings` only in slice 2 (B4). In slice 1 only the four inputs with `-Prod` are refused (§6.8).

What goes wrong: once dev is switched, one `-Prod -CopyAppSettings` moves prod to the Platform. Nothing proves the write, the preview says nothing about it, and prod's Credential Manager entry may not exist. That is prod switched without the slice the owner has not yet approved.

Change: in slice 1, the pipeline's `-Prod` path refuses `-CopyAppSettings` when dev's and prod's files differ in any of the three keys, in the dry run too. Or move B4 into slice 1. Say this in the Exec summary.

### F3. Slice 2's proof starts from a file the promotion has already rewritten, and on the UNVERIFIED branch the rollback breaks B3. (MEDIUM)

Evidence:
- The plan, §6.9 item 2: "compute the change again from prod's file as the PathBase step has just left it".
- `Set-AppsettingsPathBase` (`tools/promote-dev-to-prod.ps1:200-221`) reads with `Get-Content -Raw | ConvertFrom-Json`, which is ANSI under 5.1 for a file with no byte-order mark. It writes `ConvertTo-Json -Depth 20 | Set-Content -Encoding UTF8`, which adds a mark, and then `Move-Item -Force`.
- B3: "so a build that was rolled back never runs on new vault lines". But a vault write that throws after the replace (UNVERIFIED) is caught by `:576`, and the rollback restores the old binaries while `appsettings*.json` stays excluded (`:609-610`). Prod's older build then runs on whatever the file holds, possibly the new lines. AS5 says prod runs an older build.

What goes wrong: on prod, "nothing else changed" is proven only against the PathBase writer's output, not against prod's file as it was. Any damage that writer does (misreading the encoding, the depth limit, re-spelled numbers) passes the proof. The UNVERIFIED branch also contradicts B3.

Change: compute the slice 2 baseline from prod's bytes before the PathBase step. Prove that the final file differs from that baseline only in `Application:PathBase`/`PublicBaseUrl` and the three keys. Or move the PathBase patch into the module under the same proof. Treat UNVERIFIED on prod as F1 does, and say in B3 what rollback plus UNVERIFIED leaves.

### F4. The Exec summary promises more than the body delivers and leaves out costs the owner needs. (MEDIUM)

Evidence and gaps:
- "Real run: ... and dev up on the new vault." The body says the deploy cannot confirm this: §6.1, last bullet, and §6.7 "Cannot: that the application loaded; that the vault answers". It confirms only that IIS reports the pool Started.
- "The deploy proves it changed three lines and nothing else". §6.4 says "The file's layout is rewritten in the shell's JSON style", and AS1 about the layout is unverified. What is proven is that the three values changed and no other value did. If AS1 is wrong, every line of the file can change, and the preview (A3) does not show that.
- "Still yours" leaves out §10 item 3: until dev's two Directory Read Credential Platform IDs are entered, "every protection-checked change to a synced mailbox or to an Entra user is refused" (`AdminSettings.razor:769-770`, as the plan quotes it).
- It leaves out F2's gap. It leaves out that going back means a full rebuild and redeploy from whatever HEAD is checked out at the time: a broken build or a moved HEAD blocks going back. And the remove switch is temporary (§6.11).
- It leaves out the behaviour change: `-DelineaUrl` or `-DelineaTargetName` on an upgrade used to be ignored and now refuse unless the whole set is given (§6.3).
- "Approving authorises three reviewed pieces (dev, prod, a reworded installer warning)". The ruling's urgency is dev ("I need dev working with platform. immediately"). Approving prod and the installer here goes beyond what he asked for now.

Change: let the summary authorise slice 1 alone, with slices 2 and 3 as separate gos. Say "the three values change and no other value; the file's spacing may be laid out again". Say "dev's pool started; whether the vault answers is your check". Add the Directory Read IDs, the full rebuild needed to go back, and the `-CopyAppSettings` gap.

### F5. The write is not the last statement that can throw before the manifest flag. (LOW)

Evidence: §6.5 step 8, `Set-VaultSettings -Change $vaultChange; <print the result and the go-back arguments>`, followed by "It is the last statement that can throw before the flag". In `deploy.ps1` the print helpers are bare `Write-Host` (`:70-75`). The promotion wraps its helpers in `try` because "a host that cannot be written to must not skip the step" (`promote-dev-to-prod.ps1:31-37`).

What goes wrong: if printing or building the go-back text throws after a successful write, the file is changed and the run reports failure with no manifest.

Change: build the go-back text in `Get-VaultSettingsChange`, before anything is written. Then print it after `$deploymentReadyForManifest = $true`, or after the `finally`, where a print failure cannot undo the outcome.

### F6. The bare-literal comparison (A4b) needs a defined rule for the three keys and for comments. (LOW)

Evidence: A4(b), "every bracket and every bare literal ... is spelled and ordered exactly as before". §6.4 step 4 says the scanner "skips string contents".

What goes wrong:
- If an existing three-key value is a bare literal, for example `"PlatformTokenUrl": null` or a numeric `CredentialTarget`, then removing or replacing it changes the literal sequence. A4(b) then refuses a valid request, unless the scanner excludes the three keys' value tokens. The plan does not say it does.
- The app's JSON configuration reader is believed to skip comments and accept trailing commas. I recall that, but did not verify it. Whether 5.1's `ConvertFrom-Json` accepts them is also unverified. If it does, they are dropped without notice. That is harmless to the values, but the scanner should refuse any `/` outside a string rather than depend on how the parser behaves.

Change: specify that the scanner compares the literal sequence with the three keys' value tokens left out. It refuses comments and characters it does not recognise, and it fails closed.

### F7. The deploy can see more overrides than the plan says it can. (LOW)

Evidence: §6.7, "Nor can it see an app-pool environment variable that overrides a key". The deploy runs elevated with the `IIS:` drive loaded (`deploy.ps1:62-66`), so it can read the pool's `environmentVariables` collection, and it can read machine environment variables `Delinea__*`. The source `web.config` sets none, and the mirror replaces it on every deploy.

Change: A11 also warns about a pool or machine environment variable that sets one of the three keys, in the preview too.

### F8. Slice 3's wording sends the operator to a switch that regenerates every value. (LOW)

Evidence: §9.4 names `-RegenerateAppSettings`. The installer's own help says it "regenerates every other value" (`tools/Install-ExchangeAdminWeb.ps1:56`).

What goes wrong: a three-line change becomes a whole-file rewrite, and hand-set keys may be lost.

Change: the sentence states that cost, or slice 3 is dropped (AS3).

### F9. Gaps in the tests. (LOW)

- No row tests that `-RemoveDelineaPlatformTokenUrl` is refused with `-Force` or `-ConfirmFreshInstall` (§6.3).
- The region-harness row "writer throws -> calls are `robocopy,vault,start`" fixes in a test the behaviour F1 says is wrong. After F1, it becomes UNVERIFIED -> `robocopy,vault` with the pool left stopped.
- For the must-fail change "read the file with `Get-Content`" to bite, the 5.1 child test needs a fixture with no byte-order mark and a non-ASCII character. Say so in the row.
- No row tests the behaviour change for `-DelineaUrl` or `-DelineaTargetName` alone on an upgrade.
- On `TestDrive:`, .NET calls such as `[IO.File]::Replace` need `$TestDrive` file-system paths, not `TestDrive:\` paths.

### F10. A later `-Force` deploy quietly undoes the switch. (LOW)

Evidence: `deploy.ps1:1570` adds `PlatformTokenUrl` only when the parameter is given, and `-Force` regenerates the whole file (`:400`). §2 lists `-Force` as unchanged. But the README text proposed in §9.1 does not warn that a later `-Force` without the three values takes the instance back to the old vault.

Change: README 3544's new wording says so. Optionally, `-Force` on a switched instance without `-DelineaPlatformTokenUrl` prints a warning.

## What an instance is left with: the upgrade path traced with the plan's write in place

| Point of failure | Files | Settings file | Pool | Printed | Next run / `-Prod` |
|---|---|---|---|---|---|
| Request refused (new step 1, before `:431`) | untouched | untouched | running | `X ... Nothing was deployed.` | normal / unaffected |
| Proof refused (step 3, before `:698`) | untouched; no backup folder | untouched | running | `X ... Nothing was deployed.` | normal |
| Publish, db tool or db backup (`:966-1042`) | staging removed by the outer `finally` (`:1644-1646`) | untouched | running | existing messages | normal |
| Backup copy differs (new, after `:1010`) | untouched | as found | running | `Nothing was deployed` | normal |
| Stop refused (`:1098-1128`) | untouched | untouched | as IIS reports | existing messages | normal |
| Mirror fails (`:1152`) | mixed builds | untouched (write not reached) | stopped (`:1228-1230`) | `LEFT STOPPED` | re-run; `-Prod` refuses (the mirror's `/MIR` deleted the old manifest, which is not in staging) |
| Write NOT changed | new build | old bytes | started | NOT changed, run failed | re-run; `-Prod` refuses (no manifest) |
| Write UNVERIFIED | new build | unknown, possibly missing | started (F1) | UNVERIFIED | if the file is missing, the deploy refuses (F1) |
| Write OK, then print throws | new build | new | started | failed (F5) | re-run changes nothing in the file |
| Pool start fails (`:1237`) | new build | new | down | existing DOWN message | re-run: the file is already as asked |
| Manifest fails (`:1241`) | new build | new | running | existing message | re-run; `-Prod` refuses until it succeeds |
| Read back differs (A9) | new build | changed by something else | running | `POST-DEPLOY CHECK` warning; the run still succeeds | - |

The plan's account of the `finally`, of `$deploymentReadyForManifest`, of the pipeline having no `catch` (`tools/deploy-pipeline.ps1:180`, `:195`), and of "no rollback in deploy.ps1" matches the lines. The robocopy throw text at `:1152` and the README quote say the same. One addition: the plan says `-Prod` refuses because there is no manifest. That holds partly because the mirror deletes the previous manifest; the plan does not mention this, and its conclusion stands.

`-Prod` after a dev switch, in slice 1: a plain promotion mirrors with `/XF appsettings*.json` (`promote-dev-to-prod.ps1:552`) and patches only PathBase, so prod stays on the old vault and nothing crosses. `-CopyAppSettings` is the exception (F2).

## What I checked and found sound

- Placing the write after the reconcile and before the flag is right. Every placement earlier would reach a state write on a failure path, as §6.5 argues.
- A2's position: after the mode is known (`:400-409`) and before the IIS application read (`:431`). Reading "given" from the bound parameters is necessary because of the `Delinea_Client` default at `:28`.
- The plan block ends with `return` (`:682`) before `$BackupDir` (`:698`), which the existing test pins (`DeployInvariants.Tests.ps1`, "one plan block ... before the first write"). The new `Get-VaultSettingsChange` only reads, so it can run in the preview.
- The pipeline's pass-through rule, each input only when bound, and the slice-1 refusal on `-Prod` are needed and enough for `-Dev`.
- The test pins the plan names exist at the cited lines: the three function lists at 2432, 2577 and 2864; `$script:Writers` at 2825-2830; 3540-3593; 3806; ci.yml 129-134. `InstallerConfigBackup.Tests.ps1:200` keeps the installer's copy of the function. CI runs `tools/Test-AsciiOnly.ps1` (ci.yml:46) and the analyzer over the whole repository, so a new `.psm1` is covered once it is added to the 5.1 parse list and to the 3806 pin.
- The app reads the three keys only through `VaultSettings.FromConfiguration` (grep of `"Delinea` across the C# sources). The request rule matches `VaultSettings.cs:47` and `:50` and is stricter than it (https and no user-info on both addresses), so the deploy cannot write a file the app refuses to start on.
- Neutrality: the plan adds no address and uses test values under `example.test`.
- A11's premise holds: the mirror's `/XF appsettings*.json` keeps any old `appsettings.<Env>.json` in the folder.
- Versioning (§6.12): the change is script-only, so no app version bump is consistent.

## Not confirmed without running or fetching

- Whether 5.1's `ConvertFrom-Json` accepts comments, trailing commas, single quotes or unquoted names, and which .NET number types it produces. A4(a) and A4(b) should catch any harm, so this matters only for F6.
- That `[IO.File]::Replace` keeps the replaced file's DACL under .NET Framework 4.8, and the exact states its failures leave the files in. The plan cites ReplaceFileW; I did not fetch it.
- Whether the app's JSON configuration reader skips comments and allows trailing commas, as I recall.
- The installed files' encoding and layout (AS1), the pool identities, and prod's build. Not readable by instruction.
- Whether any pool or machine environment variable sets a `Delinea__` key on this server (F7).
