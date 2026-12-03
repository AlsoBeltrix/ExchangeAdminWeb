# Package U, the ops scripts robocopy exit-code test (branch fix/queue-u-robocopy-exit) - Codex review, verbatim

Reviewer: codex-commercial / `gpt-6.2-astra` / xhigh; read-only, blind; base 55c568d3 .. head b1611ae3; 2026-12-03; one general pass, made BEFORE the merge. Triage: `.agents/review/reviewer-comparison.md`.

---

**Capability proof**

1. The first heading in `AGENTS.md` at the requested head is `# Agent Guidance`.
2. `git rev-parse b1611ae3` printed `b1611ae38b1cfd3f2047258bc550b95c9a2e5862`.

**All five exit-code checks are correct.** I found four defects in the promotion recovery path that a negative forward-mirror exit now reaches. The recovery code already handled exits of 8 or higher this way. The change is that a crash can now trigger the same writes to production.

### HIGH — Rollback can undo an administrator’s access revocation

The script backs up prod before stopping its pool. The forward mirror excludes `'/XF', 'appsettings*.json'`, but the rollback runs `& robocopy $backup $prod '/MIR' '/XD' 'logs' 'config'` without that file exclusion. [Backup at line 432](D:/source/ExchangeAdminWeb/tools/promote-dev-to-prod.ps1:432) · [Forward exclusion at line 484](D:/source/ExchangeAdminWeb/tools/promote-dev-to-prod.ps1:484) · [Rollback at line 519](D:/source/ExchangeAdminWeb/tools/promote-dev-to-prod.ps1:519)

If an administrator removes a group from prod’s `Security:AdminGroups` after the backup and the forward mirror then crashes, promotion has not reached its settings step. Rollback nevertheless overwrites the edited file with the earlier copy. On restart the application reads the removed group back into its admin configuration. Exclude `appsettings*.json` from binary rollback. Restore the specific settings file separately when promotion reached a step that could have changed it. [Settings step at line 489](D:/source/ExchangeAdminWeb/tools/promote-dev-to-prod.ps1:489) · [Admin groups read at startup](D:/source/ExchangeAdminWeb/Program.cs:38)

### HIGH — A failed rollback still starts IIS over a partial restore

A failed rollback prints `"prod may be in an inconsistent state"`. The `finally` then runs `if (-not $Apply -or $script:prodStopRequested) { Start-AppPoolChecked -Name $ProdAppPoolName }`. The new failure test explicitly expects `'stop,mirror,rollback,start'`. [Failure at line 522](D:/source/ExchangeAdminWeb/tools/promote-dev-to-prod.ps1:522) · [Restart at line 543](D:/source/ExchangeAdminWeb/tools/promote-dev-to-prod.ps1:543) · [Test at line 2177](D:/source/ExchangeAdminWeb/tests/ps/AppPoolControl.Tests.ps1:2177)

For a concrete worsening, the forward copy can finish replacing the binaries and then crash. If rollback restores one old assembly and fails on the next, IIS starts over a mixture created by rollback. The final error accurately requests manual recovery, but the pool has already been started. Preserve restart after a stop-only failure, a successful promotion, or a completed rollback. After an incomplete restore, leave the pool stopped and have the test assert that outcome.

### MEDIUM — Binary rollback copies the configuration database backup into the production publish root

Promotion passes `-DestDir $backup` to the database backup helper. The helper writes `Join-Path $DestDir "exchangeadmin.${Timestamp}.db"`. Rollback mirrors that entire directory into prod and excludes only the `logs` and `config` directories. [Backup destination at line 454](D:/source/ExchangeAdminWeb/tools/promote-dev-to-prod.ps1:454) · [Backup filename at line 380](D:/source/ExchangeAdminWeb/tools/SqliteConfigBackup.psm1:380) · [Rollback source at line 519](D:/source/ExchangeAdminWeb/tools/promote-dev-to-prod.ps1:519)

With an existing config database, a forward crash followed by a successful rollback leaves `exchangeadmin.<timestamp>.db` in the live publish root. That is an extra copy of production configuration under the publish folder’s access controls. The live database itself stays intact. Store the database backup beside the binary snapshot and pass only the binary snapshot directory to rollback.

### LOW — Recovery can point the administrator to a nonexistent verified backup

For a supported installation with no `ConfigStore:Path` and no per-instance database yet, the backup helper executes `return $null`. After a forward crash and successful binary rollback, the warning constructs `$verifiedDb` from the timestamp anyway and says `"A verified pre-promotion backup is at $verifiedDb"`. An administrator following that instruction will find no file. Build the warning from the actual `$prodDbBackup` result and report when there was no database to back up. [Missing-database return at line 371](D:/source/ExchangeAdminWeb/tools/SqliteConfigBackup.psm1:371) · [Recovery warning at line 525](D:/source/ExchangeAdminWeb/tools/promote-dev-to-prod.ps1:525)

### Checked and sound

- I found five direct robocopy invocations across the repository scripts. Each reads or captures `$LASTEXITCODE` immediately, in the invoking scope, with no intervening pipeline or native command. All integer exits from 0 through 7 still succeed. A completed native invocation supplies a scalar integer. `$null -lt 0` would reject null, and I found no production path feeding a string or array to these checks.
- Both `deploy.ps1` branches and the installer throw before marking the mirror successful. A crash leaves the pool stopped and skips the manifest write. A crash during promotion’s *initial backup* aborts before the prod stop.
- The behavioral Pester cases use the actual function bodies or AST-selected statements. Reinstating the old predicate would break the negative-code assertions. The rollback fixture records calls and substitutes an exit code, so it checks the verdict and restart sequence but cannot detect which files rollback copied.
- All six changed files are ASCII. `-PlanOnly` execution is untouched. Its existing preview still says `"exit 8 or more fails the deploy"`, which omits the new negative-exit case. No README or in-app help changed. The README accurately describes promotion’s unconditional restart after a stop request. [Plan text](D:/source/ExchangeAdminWeb/deploy.ps1:631) · [README](D:/source/ExchangeAdminWeb/README.md:2599)

This was a static review of the pinned Git objects. I ran no builds, tests, or repository scripts.
