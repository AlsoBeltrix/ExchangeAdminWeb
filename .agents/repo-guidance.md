# Repo-Specific Guidance
<!-- Extends AGENTS.md; never overrides it. Rules and pointers only — state
     lives in .agents/state.md. -->

## Mission Detail

ExchangeAdminWeb is an ASP.NET Core 10 Blazor Server app (`net10.0-windows`) for
Exchange Online / Microsoft Graph / on-prem Active Directory administration. It
uses a descriptor-based module architecture: each admin capability is a module
registered in `Modules/ModuleCatalog.cs`, which is also where the live module count is
counted from - never copied into a state or guidance file, per the `.agents/playbooks/drift.md`
checklist rule that a count another file owns is pointed to, not duplicated. The current app
version lives in `<VersionPrefix>` in `ExchangeAdminWeb.csproj`. Current work is tracked in
`.agents/state.md`, not here.

## Authority Order

Repo-specific reading order, layered under the AGENTS.md Source of Truth section:

1. Human request.
2. `docs/ProjectConstitution.md` — **highest engineering authority.**
   Non-negotiable rules for the whole app (authorization, credential isolation,
   audit, notifications, versioning, the never-do list). It outranks module plans,
   this file's specifics, and chat summaries. When anything here conflicts with the
   Constitution, the Constitution wins — read it first.
3. `AGENTS.md` — process and behavioral contract for agents.
4. This file (`.agents/repo-guidance.md`) — repo-specific rules; extends AGENTS.md,
   never overrides it.
5. `.agents/state.md` — current active work and blockers.
6. `.agents/decisions.md` — durable decisions and supersessions.
7. `docs/AdminModuleSpec.md` — module contract, binding for `Modules/` and
   `Components/Pages/`. Check its version header against the csproj version; flag
   drift, do not silently trust it.
8. `docs/AdminModuleDeveloperGuide.md` — how to build a module.
9. `docs/*-Plan.md` — work-stream plans. Check the `Status:` header; only `Approved`
   or `In progress` plans represent current intent. `Implemented`/`Superseded` are
   history.
10. Current code, tests, and CI as evidence for behavior. `README.md` is the full
    behavior reference — large; read only the relevant section.

When sources disagree, report the drift and fix the lower-authority source or ask
which should win. Do not silently choose whichever source is convenient.

## Commands

- Build: `dotnet build ExchangeAdminWeb.slnx -c Release`
- Test: `dotnet test ExchangeAdminWeb.slnx` (xUnit v3 + NSubstitute, in
  `ExchangeAdminWeb.Tests/`). Always target the solution: bare `dotnet test` from the
  repo root resolves only the web csproj and silently runs zero tests.
- Non-Windows dev machines: append `-p:EnableWindowsTargeting=true` to build/test
  (the app targets `net10.0-windows`).
- Format check: `dotnet format ExchangeAdminWeb.slnx --verify-no-changes --no-restore`
  (this is what CI enforces; targeting the `.slnx` matches the gate)
- PowerShell lint: `Invoke-ScriptAnalyzer -Path . -Recurse`
- PowerShell tests: `Invoke-Pester tests/ps`
- Dev deploy: `./tools/deploy-pipeline.ps1 -Dev` from an ELEVATED shell (it stops/creates IIS
  app pools). The pipeline is the entry point, not `deploy.ps1` directly: with `-Dev` it runs
  `deploy.ps1` (which takes the verified SQLite backup itself) and passes `-PlanOnly` through; it
  does NOT itself check the source tree on `-Dev`. Prod is the same script with `-Prod`: it
  promotes the dev build without rebuilding, and refuses one that was built from a dirty tree
  unless `-AllowDirty` (verified against `tools/deploy-pipeline.ps1` 2026-12-02; an earlier wording
  here said the pipeline enforces a clean tree on a dev deploy - it does not). Generic install:
  `tools/Install-ExchangeAdminWeb.ps1`.
- Deploy-host dependency: none beyond the ASP.NET Core Hosting Bundle. The deploy, promote,
  cutover and installer scripts take the verified online backup of the config database by
  running the app's own `db` command-line mode (`backup`, `check`, `active-jobs`, `init`)
  through `<ProgramFiles>\dotnet\dotnet.exe`, against the build they are about to deploy
  (`tools/SqliteConfigBackup.psm1`, `docs/history/ConfigDbToolInApp-Plan.md`, decision 2026-10-22).
  `sqlite3.exe` is never resolved or run by any script; a Pester guard enforces that. The
  sqlite3 shell is needed only for the manual ad-hoc SQL and `.recover` recipes in
  `docs/ConfigDbOperations.md`.

## Reading Order

`AGENTS.md` → this file → `docs/ProjectConstitution.md` (highest engineering
authority) → `.agents/state.md` (current work) → `.agents/decisions.md`. Then the
module contract docs (`docs/AdminModuleSpec.md`,
`docs/AdminModuleDeveloperGuide.md`) and any `Approved`/`In progress`
`docs/*-Plan.md` relevant to the task.

## Verification

- Code changes: `dotnet build ExchangeAdminWeb.slnx -c Release` then
  `dotnet test ExchangeAdminWeb.slnx`. Add `dotnet format ExchangeAdminWeb.slnx
  --verify-no-changes --no-restore` and `git diff --check HEAD` where practical.
  Always target the `.slnx`; bare `dotnet test` runs zero tests.
- PowerShell changes: `Invoke-ScriptAnalyzer -Path . -Recurse` and
  `Invoke-Pester tests/ps`.
- New or rewritten Services require corresponding tests in `ExchangeAdminWeb.Tests/`
  before the work stream is "done". New `.ps1` logic requires Pester coverage in
  `tests/ps/`.
- When a change ships a new test, prove it non-vacuous: revert the fix, confirm the
  test fails, restore it, confirm everything passes.
- `ClickGateRegistry` entries are keyed by page and control identity (text of the control's own
  tag, or a `data-gate` attribute where two controls share it), so a page edit moves none of them;
  a new write control needs an entry.
- CI (`.github/workflows/ci.yml`) triggers on push to `master` and on every PR, with
  a `build-test` job (build, format check, `dotnet test` on the solution, test-result
  upload) and a `powershell` job (PSScriptAnalyzer + Pester) — both on
  `windows-latest`. CI has been observed failing on real test failures, so it is a
  trustworthy gate. Still run local verification before claiming completion; treat CI
  as an additional gate, not a replacement.
- For behavior automation does not cover (operator workflows, dev deployment, Delinea
  secret creation, section access groups), run the relevant manual check or state
  clearly that it was not run.

## Remotes & Sync

- `github` — https://github.com/AlsoBeltrix/ExchangeAdminWeb.git
- `origin` — https://ashbexutil1/gitea/mcoelho/ExchangeAdminWeb.git (LAN gitea)

Main branch: `master`. Push policy is in `.agents/push-policy.md`.

## Versioning

Two independent rules (see `docs/ProjectConstitution.md` §Deployment And
Versioning). Shared/app-wide changes bump the base app version (`<VersionPrefix>` +
`AssemblyVersion` + `FileVersion` in `ExchangeAdminWeb.csproj`; the sidebar reads it
via `BuildInfo`). Module-scoped behavior changes bump that module's `Version` in
`Modules/ModuleCatalog.cs`. A change touching both layers gets both bumps; each rule
fires on its own. **Exception:** adding a new module does not bump the base app version --
only the new module's own version is set (Constitution "Deployment And Versioning";
`.agents/decisions.md` 2026-07-21).

## Architectural Invariants

1. `tools/Install-ExchangeAdminWeb.ps1` is environment-neutral and standalone. Never
   couple it to `deploy.ps1` or ADI-specific configuration.
2. One shared config database; promotion never copies it (`.agents/decisions.md`
   2026-09-04). Dev and prod open the same `exchangeadmin.db`; a setting saved on dev is
   live on prod at once. Schema migration steps are additive-only from now on (a tripwire
   test enforces it).
3. Deploys never overwrite runtime config: `appsettings*.json`, `config/`, `logs/`
   are excluded from robocopy mirroring. Preserve these exclusions in any deploy
   change. Runtime operational config lives in the SQLite database named by
   `ConfigStore:Path` in each instance's `appsettings.json` (the shared file, outside both <!-- lint: allow (owner ruled leave-it, 2026-07-27: runtime config DB is intentionally created outside source control) -->
   publish folders; without the key, the instance's own `config/exchangeadmin.db`); it is <!-- lint: allow (owner ruled leave-it, 2026-09-08: runtime config DB is intentionally created outside source control) -->
   backed up via verified online backup from that path before each deploy, not by raw file
   copy. A configured path must already exist - the app and the scripts refuse a missing
   one. The jobs database (`config/exchangeadmin-jobs.db`) and the anonymous <!-- lint: allow (owner ruled leave-it, 2026-09-08: runtime jobs DB is intentionally created outside source control) -->
   usage-telemetry database (`config/exchangeadmin-usage.db`) are per-instance runtime <!-- lint: allow (owner ruled leave-it, 2026-09-08: runtime usage DB is intentionally created outside source control) -->
   files that are deliberately neither backed up nor promoted: do not "fix" their absence
   from the backup or the promotion copy.
4. Every ops-script step must support `-PlanOnly` (via `Invoke-PlanOrAction` /
   `Write-Plan`).
5. PowerShell error model: `$ErrorActionPreference = "Stop"`; failures go through
   `Write-Fail` (throw). Native exe results must be converted to throws by checking
   `$LASTEXITCODE` (robocopy: ≥8 or a negative code is failure; 0–7 are success variants).
6. PowerShell scripts read by Windows PowerShell 5.1 (e.g. `deploy.ps1`, and any
   module it imports) must be pure ASCII unless saved with a BOM: 5.1 reads BOM-less
   files as ANSI and mangles non-ASCII characters into parse errors. PS7 is unaffected,
   so such bugs stay latent until a 5.1 run.
7. **Environment neutrality, including in reasoning.** No source file names an ADI domain,
   host, OU, group or address as behaviour (test fixtures and explanatory comments are exempt).
   Directory scope is discovered at runtime from the host's own forest membership, never named,
   defaulted or configured. And a safety argument may not rest on this environment's shape: if
   the answer to "why is this safe?" contains a fact about ADI's forest, host membership or
   naming, the fix is not done. Where an environment fact is unavoidable, verify it and fail
   closed rather than assume it. Owner ruling 2026-09-11, `.agents/decisions.md`. ONE EXCEPTION, by the owner's
   order of 2026-12-08 (`.agents/decisions.md`): `vault-connection.json` in the web project's root holds this
   deployment's vault token address, vault address and stored-login name, shipped as data and read at the first
   secret read. No code, script, test or other file may hold those values (a test enforces it), and another
   installation supplies its own file.

## Known Failure Classes — check every diff against these

1. **Side-effect ordering vs try/catch/finally** — state writes (manifests, markers)
   must be unreachable on failure paths. Trace the actual exception flow; do not
   pattern-match.
2. **Success aggregation** — loops over N items must aggregate per-item failures,
   never report blanket success.
3. **Fail-closed authorization** — authorization/enablement stores must deny when a
   read or write fails (never fall through to a permissive default), and every
   mutating module must route its write target through the protected-principal check
   before writing. Three scoped exceptions - do not conflate them, and no other
   module may read itself into any:
   - Self-Service Groups does not consult Protected Group Targets (owner ruling
     2026-08-31, `.agents/decisions.md`, Constitution carries it); its
     member-protection check stays.
   - Comms-10k consults neither - no member check and no write-target check (owner
     ruling 2026-09-30, `.agents/decisions.md`, Constitution carries it). It is the
     app's broadest exemption, scoped to that one module, which exists only to
     replace the membership of one broadcast list whose membership grants access to
     nothing.
   - Conference Rooms runs no protected-principal check of any kind - not on the room
     mailbox it writes, not on the room-list group it adds a room to (it creates a
     building's list when none exists), not on any member (owner rulings 2026-10-26 and
     2026-11-03, .agents/decisions.md, Constitution carries it: "protected principals
     does not apply to conference rooms"). Its writes stay bound to the room mailbox and
     the room's AD account (aud-a2d); that binding is not a protection check.
4. **Stale references** — never trust remembered file contents or doc claims. Re-read
   files before editing; verify doc statements against current code.
5. **Help left behind** — a change to what a page or setting does must change its in-app
   help (hover tips, page notes, examples) and the README pointer in the same slice
   (Constitution, Code Change Discipline; owner ruling 2026-10-28). Not a tripwire: the
   reviewer checks every diff that touches a page or a setting for the help that goes with it.
   The help is rewritten, never appended to: a page or pane note is at most three short sentences
   and under 350 characters, a hover tip or field help one sentence; mechanisms and reasons go to
   README, which the note may point to (owner ruling 2026-11-09, `.agents/decisions.md`). The
   reviewer also fails a diff that pushes a note over the limit.

## Earned Practices

- Plan first for code: write or update a `docs/<Feature>-Plan.md`, get approval, then
  implement. Implementation must not exceed plan scope; scope changes go back through
  the plan. The Constitution lists which change types require a written plan and which
  do not. The `plan` and `new-module` operators automate the drafting.
- **Every plan opens with an `## Exec summary`, and it is the only part the owner reads or is
  bound by** (`.agents/decisions.md` 2026-10-01). Plain English, before any other section:
  what the work does, what it gets him, what it costs, the biggest risk, and what approving it
  authorises. No mechanisms, file names or test strategy - that is the agent-facing body. The
  `plan` playbook is toolkit-owned and does not yet produce one, so write it by hand.
- Disputes about repo behavior are settled by reading the file, not by argument. Any
  control-flow claim must quote exact lines and name the error mechanism (throw vs
  Write-Error vs native exit code vs swallowed catch).
- Never conclude a branch is merged from ancestry alone: `git branch --merged` can lie
  after an `-s ours` or octopus merge. Verify content actually arrived
  (`git diff <branch> <main>`) before deleting anything or treating work as landed.
- Address exactly one finding or fix per commit and commit each before starting the
  next; batch sweeps spanning many findings happen only on the owner's explicit
  request.
- **Three rules against sprawl** (`.agents/decisions.md` 2026-12-02; owner go 2026-11-13). A comment
  explains the code to a reader who has never seen `.agents/`: no finding IDs, no history, no "used to",
  in any line a change adds or edits - and a change strips such comments from the methods it touches and
  nowhere else. `Modules/ModuleCatalog.cs` keeps each module's current version and no per-version history
  comments. A closed finding's record is its commit message plus one row in the review index, not a file,
  unless it is HIGH or CRITICAL.
- Reviewer verification rounds are CRITICAL-only and each needs an explicit owner go
  (`.agents/decisions.md` 2026-08-31); all other findings close on the coder-side
  guard proof. Generation passes are unchanged.
- **Review is blind, and says what it is** (owner rulings 2026-11-12 and 2026-12-01, `.agents/decisions.md`).
  OWNER RULING 2026-12-01: plans and code are reviewed with the cross-family harness `codex-commercial.cmd`,
  model `gpt-6.2-astra` (the owner's "GPT-6.2-Astra"; the harness accepts only the lower-case id), effort
  xhigh, read-only, through the `codereview` playbook's dispatch; record each as `cross-family`. The Claude
  arrangement that follows is the fallback when that harness cannot run, and is then recorded `same-family`:
  each merged range is reviewed by a fresh Claude agent on a different Claude model from
  the author's, read-only, given only the commit range, the repository and the defect-hunt mandate. It must not
  read `.agents/state.md`, the token log, any `docs/*-Plan.md`, or another reviewer's result. A range that writes
  to AD, Exchange, Graph or the vault gets a second narrow pass that looks only for misreported success or
  half-written state. The supervisor checks every finding against the code before anything is repaired. Record
  each review as `same-family`; never present it as cross-family. While a cross-family harness still works (agy),
  send it the same range and prompt and add both results to `.agents/review/reviewer-comparison.md`. A review that
  could not run leaves the range recorded as unreviewed, never as clean.

## Token Budget

Working protocol for implementing plans at materially lower token cost. Evidence and
derivation live in `docs/history/TokenBudget-Plan.md`; measure with `tools/Get-TokenUsage.ps1`
against the committed baseline `.agents/token-baseline.json`. Every cost the tool
prints is an estimate at first-party list rates, scoped to this machine's transcripts.

- **Model per phase (D1 2026-08-14, amended 2026-08-27, 2026-10-21 and 2026-12-01 - `.agents/decisions.md`):**
  OWNER RULING 2026-12-01, which replaces the default that follows: CODING agents run on Opus 5.5
  (`model: "opus"`); only PLANNING runs on Fable 5.2 at xhigh effort (`model: "fable"`, `effort: "xhigh"`);
  reviews run on the Codex harness named under "Review is blind" (GPT-6.2-Astra, xhigh), not on a Claude
  model. The supervising
  session is the owner's own choice of model. Superseded default, kept for history:
  when the owner names no arrangement, Fable implements end to end, one fresh
  session per slice. The owner may instead name implementation agents dispatched from a
  supervising session (as for Comms-10k Revision 6 on 2026-10-15 and ConfigDbToolInApp on
  2026-10-21); the supervisor stays thin - brief, wait, dispatch review, triage, record -
  and never reviews its agents' code itself. Either way every merged change is reviewed blind (see Earned Practices, "Review is blind"); a cross-family
  harness, when one exists, runs beside it on the same prompt. Do not economise on
  reasoning effort - output is a rounding error of cost; context size and request count
  are the cost. Log each slice's arrangement and cost in `.agents/token-log.md`. If cost
  pressure returns, the recorded fallback is D1's original Sonnet-implements assignment
  with its revert trigger (decisions entry, 2026-08-27).
- **Keep the always-loaded prefix small:** run `playbook drift` when `state.md`
  grows; target under 10K tokens.
- **Do not let the cache expire (5-minute TTL):** work in sustained bursts; do other
  work in-session while long background tasks run; never switch models mid-session
  (the cache is model-scoped) - switch at session boundaries only.
- **Fewer requests:** batch independent tool calls into one turn; never re-read what
  is already in context; do not read a file back to verify an edit; read ranges, not
  whole files; delegate broad searches to a throwaway subagent, never a single-file
  read.
- **One slice, one session:** start a session, land one slice, close it. Late turns
  of a long session are its most expensive, and compaction is a paid summarization
  pass over everything accumulated.
- **Log each slice:** append one line to `.agents/token-log.md` in the same commit
  that lands the slice - part of the existing paperwork motion, not a separate
  ritual.
