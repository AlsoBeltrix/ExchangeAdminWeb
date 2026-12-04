# The second mutation-testing trial (Stryker.NET 5.2.0, Microsoft.Testing.Platform runner) - the agent's report, verbatim

One Opus agent, 2026-12-04, in the scratch worktree `stryker`; nothing committed. Brief: the session scratchpad's `brief-stryker2.md` (the owner's decision of 2026-12-04, `.agents/decisions.md`). Paths under the session scratchpad are not durable.

---

No test reached a real directory, Exchange, Graph, the vault or mail. The LiveDirectory classes were not compiled into the test assembly for any run, and the only mutants ever made active were in the two pure-logic files.

**Summary:** with the newer runner, Stryker.NET 5.2.0 works on this project. The initial run of the whole suite finished in about 8 minutes, and per-test coverage works once one change is made: the test suite's TEMP redirect has to be turned off under Stryker. A run on the two files with a test filter finished cleanly in 5m47s and produced a report.

## Safety proof (step 2)
- **What I removed (scratch only).** I found the classes from the collection attribute (`[Collection(LiveDirectoryCollection.Name)]`): `ADDirectoryLiveTests`, `AdDirectoryForestSearchLiveTests`. A search for every `[Collection`, `CollectionDefinition` and `"LiveDirectory"` found no other member. Both classes and `LiveDirectoryOptInTests` are taken out with `Compile Remove`.
- **How I checked.** `C:\Users\mcoelho\AppData\Local\Temp\2\claude\a3b5ad4477e11f11\252ce28d-28f0-4f77-ac77-e12b28630742\scratchpad\prove-no-live.ps1` reads the assembly's metadata only (System.Reflection.Metadata, so nothing is loaded or executed). It checked every type definition and every custom attribute on any type or method for the bytes "LiveDirectory".
- **Results** on `ExchangeAdminWeb.Tests\bin\Debug\net10.0-windows10.0.17763.0\ExchangeAdminWeb.Tests.dll`:
  - **Before the first run** (my build, 08:58:42): 7696 types and 87434 attributes scanned; Collection attributes 4 (the four OnPremThrottle uses), Trait attributes 0. The only attribute carrying "LiveDirectory" is `Xunit.CollectionDefinitionAttribute on type ExchangeAdminWeb.Tests.LiveDirectoryCollection`, which is the definition and holds no tests. No type named `ADDirectoryLiveTests` or `AdDirectoryForestSearchLiveTests` exists.
  - **Stryker's own builds** (09:05:35 for run 1, 09:36:39 for run 2): rescanned, same result.
- No run-settings file was passed, and nothing that opts those tests in was set. The newer runner rejects trait filters for xUnit v3 anyway.
- **Mutants (step 4).**
  - **How the filter works.** Stryker's source (`BroadcastMutantFilter`, `FilePatternMutantFilter`, `MutationTestProcess`) marks a mutant outside `mutate` as Ignored. Only Pending mutants are grouped for testing, and `MutantsToTest` throws if any non-pending mutant is passed.
  - **How a mutant is switched on.** The injected `MutantControl` activates only the id written in the `STRYKER_MUTANT_FILE` control file. During coverage capture, `IsActive` always returns false.
  - **Run 2, before the mutation phase.** The log said "41746 mutants got status Ignored. Reason: Removed by mutate filter … 168 total mutants will be tested". My watchdog checked that line against a ceiling of 400 and would have stopped the run above it; the whole project has 45997 mutants.
  - **Run 2, afterwards.** The JSON shows 168 = 141 tested in BulkOperationResult + 27 in TicketGate, and 0 tested mutants in any other file.
  - **Run 1** was stopped during coverage capture, so no mutant was ever active.

## 1. The newer runner (from Stryker's docs, release notes, blog and source)
- **What it is:** the Microsoft.Testing.Platform runner, still marked "(preview)". It arrived in 4.13; 5.0.0 (2026-09-11) added `perTest` and `perTestInIsolation` coverage; 5.1.0 and 5.2.0 (2026-11-29) fixed filters, concurrency and coverage.
- **How it is selected:** `"test-runner": "mtp"` or `--test-runner mtp`.
- **What it needs of the test project:** an MTP-capable executable test app. The docs list no package requirements. Stryker's own xUnit integration project is xunit.v3 3.2.2, `OutputType Exe`, with Microsoft.NET.Test.Sdk.
- **Filters:** for xUnit v3, Stryker applies `test-case-filter` itself. It supports only `FullyQualifiedName`, `Name`, `DisplayName` and `ClassName` (`=`, `!=`, `~`, `!~`); "traits or categories are rejected with an error".
- **Concurrency:** supported. I used 1.
- **Not supported:** .NET Framework test projects.
- **The upstream xUnit v3 coverage fault** (issue #3117, still open) belongs to the VSTest runner. With this runner, per-test coverage worked in run 2 once the local TEMP cause was removed.
- **Nothing leaves the machine by default** as far as the docs say: there is no telemetry, and the dashboard reporter and baselines are opt-in. The only outbound call is the update check, which I turned off with `--skip-version-check`.

## 2. What this test project must change
- **No package change was needed.** It ran with `xunit.runner.visualstudio`, `coverlet.collector`, `Microsoft.NET.Test.Sdk` and the run settings all still in place, and found 13103 tests.
- **The change that is needed:** `ExchangeAdminWeb.Tests/TestTempRun.cs`, scratch edit at lines 51-57. Its module initializer points the test process's TMP/TEMP at `%TEMP%\ExchangeAdminWebTests\r<id>`. Stryker's coverage and epoch-relay files are written under `Path.GetTempPath()`, but the runner reads them from the host's temp. So in run 1 every test logged "No coverage file found" (879 of 879). My edit skips the redirect when `STRYKER_COVERAGE_FILE`, `STRYKER_COVERAGE_EPOCH_FILE` or `STRYKER_MUTANT_FILE` is set.
- **Cost of that change:** the redirect is the guard that keeps C: from filling, and with it bypassed, test temp folders go straight into host temp. A set-up slice must handle that. This does not change how the ordinary gate or CI run.
- **The safety exclusion:** `ExchangeAdminWeb.Tests/ExchangeAdminWeb.Tests.csproj`, scratch edit at lines 56-63 (the `Compile Remove` lines).

## 3. Runs and numbers
Two starts were refused before any build or test: one was my argument quoting, the other "Test projects cannot be specified when running Stryker in solution context". Then two real runs.

**Run 1** (whole suite, mutate TicketGate, perTest):
- Build 22s.
- Initial run 09:05:45–09:13:54, 8m09s at one worker, no failures reported.
- Mutant generation and compile ~5 min. It mutates the whole project regardless of `--mutate`: 45997 mutants.
- Per-test coverage capture runs one test session per test at about 0.67s each. After 881 of 13103 tests (~2.4h projected), none had produced a coverage file. I stopped it by its PID tree at about 23.5 minutes.

**Run 2** (mutate TicketGate + BulkOperationResult; filter to `TicketGateTests`, `TicketPresenceTests`, `BulkOperationResultTests`, `MailboxPartialNotificationTests` = 86 tests; TEMP fix in):
- Total 5m47s: build 50s, initial run 6.4s, mutant generation and compile ~2m07s, coverage capture 54s (~0.63s per test), mutation phase 89s (0.53s per mutant).

| File | Generated | Killed | Survived | Timed out | No coverage | Compile error | Ignored | Covering tests per mutant | Killing tests per killed mutant |
|---|---|---|---|---|---|---|---|---|---|
| `Services/TicketGate.cs` | 41 | 27 | 0 | 0 | 0 | 10 | 4 | avg 38.9 (9 to 62) | avg 22.2 |
| `Models/BulkOperationResult.cs` | 183 | 118 | 23 | 0 | 31 | 2 | 9 | avg 2.9 (1 to 5) | avg 2.2 |

- Coverage attribution works: mutants were tested against 1 to 86 tests rather than all of them. 9 static or initializer mutants ran against all 86.
- The score is 72.86%.
- Both files are pure. TicketGate does only string and Rune work and calls an injected `ITicketLookup`. BulkOperationResult does LINQ, StringBuilder and Encoding only.

## 4. Report
- **Where it is:** `D:\source\ExchangeAdminWeb-wt\stryker\StrykerOutput\2026-12-04.09-35-41\reports\`: `mutation-report.html` (13,713,106 bytes) and `mutation-report.json` (13,474,033 bytes). The debug log and test-server logs are under `logs\`.
- **Three survivors**, all in `Models/BulkOperationResult.cs`:
  - **id 1648, L65:** `row.Entry.Status == "SUCCESS"` became `row.Entry.Status != "SUCCESS"` in `var noGrantee = rows.Where(row => row.Entry.Status == "SUCCESS" && row.Entry.NoGranteeNotified is not null).ToList();`. Five tests cover it. A real gap within the filtered set, since no test asserts a NO GRANTEE NOTIFIED line. Calendar tests outside my filter may kill it in a full run.
  - **id 1691, L85:** `reason.Length > AdminMailReasonLimit` became `reason.Length >= AdminMailReasonLimit`. A real gap at the boundary: no test uses a reason of exactly 600 characters.
  - **id 1748, L121:** `noGrantee.Take(AdminMailRowLimit)` became `noGrantee.Skip(...)`. A real gap: the NO GRANTEE lines can disappear without any covering test failing.
- The other survivors are the same pattern: the L66/L67 status checks and `""` string mutants, and the `>` → `>=` row-limit boundaries at L91, L101, L112 and L116.

## 5. Large file estimate and what a set-up slice would need
- **Mutant count.** `Services/MailboxPermissionService.cs` produced 2028 mutants (3105 lines). The largest file is ConferenceRoomService at 3692.
- **Fixed cost per run:** build about 1 minute plus whole-project mutant compile about 2 minutes.
- **Coverage capture:** the full suite would take 13103 × 0.63s ≈ 2.3 hours at one worker. A filter to the service's own test classes cuts that to minutes.
- **Mutation phase:** 2028 × 0.53s ≈ 18 minutes is the floor. Backend services have heavier and more covering tests, so 1 to 3 seconds per mutant is likely, giving roughly 35 minutes to 1.7 hours.
- So "minutes to tens of minutes" holds only with a test filter, or with more workers.
- **What the set-up slice needs:**
  - The tool manifest. Today `dotnet-tools.json` sits at the root; it belongs in `.config/`.
  - A config with `test-runner: mtp`, `concurrency`, `coverage-analysis: perTest`, `mutate`, a `test-case-filter` by class, json and html reporters, and `--skip-version-check`.
  - The TestTempRun change, made Stryker-aware, plus some other way to clean up temp folders while that guard is off.
  - `StrykerOutput/` ignored by git and kept out of format and lint.
  - A note that Stryker injects the mutated `ExchangeAdminWeb.dll` into `ExchangeAdminWeb.Tests\bin\Debug\`, so rebuild before any other use of that folder.
- **Keeping a mutation run off real systems:**
  - The category filter cannot carry this, so the exclusion has to happen at compile time. The best option is to move the LiveDirectory classes into a separate opt-in test project that Stryker never builds as a test project. The alternative is an MSBuild switch that `Compile Remove`s them.
  - `tools/Invoke-MutationTest.ps1` should refuse to start unless a metadata scan like `prove-no-live.ps1` finds no LiveDirectory collection member or trait in the built assembly.
  - A guard test (adapted `LiveDirectoryOptInTests`) should keep the members of that collection and the trait matched one to one.
  - A name-based `FullyQualifiedName!~` filter can be added as a second layer.
  - Mutating backend-facing services still needs its own safety answer, as before.

## 6. Verdict
Yes, it works well enough to set up. Per-test coverage works and a filtered run on one file takes minutes, but only once the TEMP redirect is made Stryker-aware, with test filters per file, and with the live-directory classes excluded at compile time rather than by run settings.

## Scratch edits, files, network, problems
- **Edits to tracked files (scratch only, not committed):** `ExchangeAdminWeb.Tests/ExchangeAdminWeb.Tests.csproj` lines 56-63 (Compile Remove of the 3 classes) and `ExchangeAdminWeb.Tests/TestTempRun.cs` lines 51-57 (early return under Stryker).
- **Untracked files I created:** `stryker-config-mtp.json` and `stryker-config-mtp2.json`. `dotnet-tools.json` and `stryker-config.json` are from the first trial. Ignored output: `StrykerOutput\2026-12-04.09-03-02`, `\2026-12-04.09-04-54` (run 1 logs), `\2026-12-04.09-35-41` (run 2 reports), plus rebuilt Debug `bin`/`obj`.
- **`git status --short` of the worktree:**
```
 M ExchangeAdminWeb.Tests/ExchangeAdminWeb.Tests.csproj
 M ExchangeAdminWeb.Tests/TestTempRun.cs
?? dotnet-tools.json
?? stryker-config-mtp.json
?? stryker-config-mtp2.json
?? stryker-config.json
```
- **Network destinations:** api.nuget.org (version list), stryker-mutator.io (config docs, blog), github.com (releases, issue #3117), raw.githubusercontent.com and api.github.com (Stryker source), and one web search with generic terms. Nothing about the project was sent. Stryker ran with `--skip-version-check` and no dashboard reporter; whether the `dotnet build` restore touched nuget.org was not checked.
- **What went wrong:**
  - Two refused starts, both config or quoting errors, no tests run.
  - When I stopped run 1 by its PID tree, the slot script lost its `finally`, so `D:\source\ExchangeAdminWeb-wt\.slots\slot1` was left behind. It was gone by the end; the slot script's 40-minute takeover rule clears such a slot. Later runs stop only the slot script's children.
  - A production error-message string that contains a `D:\inetpub\...` path showed up in Stryker's mutation log. That is source text, not a file access; nothing read D:\inetpub.
- **Left outside the worktree, named from Stryker's own log (nothing deleted):**
  - `C:\Users\mcoelho\AppData\Local\Temp\2\stryker-mutant-57972-0-417a2088.txt` exists; it was left by the stopped run 1.
  - `stryker-mutant-31416-0-62db67dc.txt` and `stryker-coverage-pt-57972-0-417a2088-ExchangeAdminWeb.Tests-3409086169.txt` in the same folder do not exist.
  - Run 1's test processes were killed mid-run and may have left a run folder `%TEMP%\ExchangeAdminWebTests\r<id>`. I cannot name it exactly without listing that folder.
- **My scratchpad helpers**, all in `C:\Users\mcoelho\AppData\Local\Temp\2\claude\a3b5ad4477e11f11\252ce28d-28f0-4f77-ac77-e12b28630742\scratchpad\`: `prove-no-live.ps1`, `run-stryker.ps1`, `analyse.ps1`, and the `stryker-run1.*` and `stryker-run2.*` logs.

The worktree is as I left it.

**Pending:** the owner's decision on whether to open the set-up slice. My proposed first step for it is moving the LiveDirectory classes into their own opt-in test project.
