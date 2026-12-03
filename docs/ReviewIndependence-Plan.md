# Review without a second model family: blind Claude review, mutation testing, and a record of what each catches

Status: In progress - slice 1 (the review rule and the comparison record) done 2026-11-12 on the owner's rulings ("yes", then "we'll keep the new claude review process"); slices 2 and 3 (Stryker) were taken as a go by the owner's triage of 2026-11-13 (`.agents/decisions.md`, item 3: "the Stryker trial and, if it runs, the set-up"); slice 2, the trial, ran 2026-12-03 in a scratch worktree with nothing committed and FAILED its question (the tool does not work with this test project as configured - `.agents/state.md`, the entry on the mutation-testing trial); slice 3 is not started and the choice is with the owner (section 4, failure behaviour). The review switch itself was
authorised by the owner ruling of 2026-11-12 in `.agents/decisions.md`; this plan adds the tooling and writes it down.
Owner: Michael
Last verified against code: `4c421115` / 2026-11-12
Authority: subordinate to `docs/ProjectConstitution.md` and `AGENTS.md`.

## Exec summary

**What changed around us.** Reviews were done by a model from another vendor, on purpose, so the reviewer would not
share the author's blind spots. That access is gone (codex) or going (Gemini on your personal account). From now on
the only models available are Claude models.

**What this plan does.**

1. **Blind review becomes the rule.** After each merge a fresh Claude agent, on a different Claude model from the one
   that wrote the change, is given only the commit range and the repository. It is told nothing about what the
   change is for and is kept away from the plan, the brief and anyone else's review. Changes that write to AD,
   Exchange or credentials get a second, narrow pass that looks only for "said it worked when it did not".
2. **A tool that is not a model checks the tests.** Stryker breaks the code in small ways, one at a time, and
   reports every break that no test noticed. It cannot share a blind spot with me. It runs on the services that
   write, on demand, not on every commit (it is slow).
3. **A read-only check against the real system comes with each risky change**, for you to run on dev - like today's
   vault login test, which found a problem no reviewer could have.
4. **While Gemini still works, both reviewers get the same change and the same instructions**, and I keep a table of
   what each found and what turned out to be real. That table is your evidence for the AI team, either way.

**What you get.** Reviews continue, with an honest label ("same family") and a measured answer to "how much are we
losing".

**What it costs.** One small code slice to add Stryker (a tool manifest, a config file, a short script, a README
section). Blind reviews cost about what the codex reviews did. A Stryker run on one service takes minutes to tens of
minutes; a run on everything would take hours and is not planned.

**Biggest risk.** Stryker may not work with this project's test setup (.NET 10, xUnit v3). The first step is a
one-hour trial on one service; if it does not work, I come back to you with what does, rather than forcing it.

**Approving this authorises:** the Stryker trial and, if it works, the set-up slice; the guidance edits in section 7;
and the comparison record. No change to what the app does.

## 1. Goal

Independent checking of every merged change without a second model family: structural independence (blind, other
model, narrow mandates), mechanical independence (mutation testing, static checks, checks against the real
systems), and a running measurement of what is lost.

## 2. Non-goals

- No mutation testing in CI or on every commit; no repository-wide mutation score target.
- No edit to toolkit-owned playbooks (`.agents/playbooks/*`); the rules go in `.agents/repo-guidance.md`.
- No change to the CRITICAL-only rule for verification rounds.
- No claim that same-family review equals cross-family review; every record says which it was.

## 3. Acceptance criteria

- A1. `.agents/repo-guidance.md` states the review rule: who reviews (fresh Claude agent, different model from the
  author's), what it is given (range and repository only), what it must not read, the narrow second pass and when
  it applies, the record line format with `same-family`, and that agy is dispatched in parallel while available.
- A2. `.agents/review/reviewer-comparison.md` exists with one row per finding per review: range, reviewer, finding,
  severity claimed, triage result (real / not real / duplicate), and whether the other reviewer also found it.
- A3. Stryker runs from one documented command against one named service and produces a report; the command, the
  expected duration and how to read the report are in README.
- A4. The Stryker script never contacts a real directory, vault, Graph or mail: it runs only the existing unit
  tests. It supports `-PlanOnly`. It is ASCII, passes ScriptAnalyzer, and has Pester coverage.
- A5. Stryker output folders are ignored by git and excluded from format and lint.
- A6. A first run on `Services/MailboxPermissionService.cs` is done and its surviving mutants are listed in
  `.agents/review/` as findings for triage (not fixed in this plan).

## 4. Failure behaviour

Stryker not compatible: stop after the trial, record what failed and the alternatives (a different mutation tool,
or the hand-run guard proofs made systematic), ask the owner. A blind reviewer that cannot run or returns nothing
usable: the change is recorded as unreviewed, never as clean.

## 5. Rollback and blast radius

Tooling and guidance only. Removing the tool manifest entry, the config and the script removes it. Nothing ships
in the app.

## 6. Design sketch

- Blind reviewer: a general agent with a fixed prompt (the one used for the 2026-11-12 reviews), model different
  from the author's, read-only, forbidden from `.agents/review/*` results, `.agents/state.md`, the token log and
  plan files. The supervisor triages every finding against the code before anything is fixed.
- Narrow pass trigger: the diff touches a path that writes to AD, Exchange, Graph or the vault, or matches the
  codereview playbook's sensitive-path list.
- Stryker: `dotnet-stryker` as a local tool in `.config/dotnet-tools.json`; `stryker-config.json` scoped by a
  `--mutate` glob passed by `tools/Invoke-MutationTest.ps1 -Path <service file>`; test project
  `ExchangeAdminWeb.Tests`; reporters html and json into an ignored folder.

## 7. Slices

1. Guidance and records (no code): A1, A2; first comparison rows from the Delinea Platform review (agy and Claude,
   same prompt). Authorised already by the owner ruling.
2. Stryker trial (no commit of tooling): run it on one service in a scratch worktree; report whether it works with
   .NET 10 and xUnit v3, how long it takes, and what the report looks like.
3. Stryker set-up (if 2 works): A3 to A6. Base app version is not bumped (nothing ships); the Constitution's rule
   for tooling-only changes applies.

## 8. Test plan

Pester for the script (plan-only, parameter validation, refusal when the path is not a file under `Services/`).
The trial run is the proof the tool works. Not run: any mutation run across the whole solution.

## 9. Traceability

Filled when the work ends.

## 10. Review log

- 2026-11-12: drafted. Not reviewed.
