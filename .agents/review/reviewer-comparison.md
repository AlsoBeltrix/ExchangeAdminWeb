# Reviewer comparison: cross-family (while it lasts) against blind same-family

Purpose (owner, 2026-11-12): measure what is lost when the only reviewers left are Claude models. Each range goes
to both reviewers with the same prompt and nothing else; the supervisor triages every finding against the code.
"Real" means confirmed by reading the code, not that it is fixed.

## Range 3977b896..3b67b92e - Delinea Platform slices 1 and 2 (author: Claude Fable 5.2)

Reviewers: agy / gemini-4-argon-high (cross-family), result `delinea-platform-codereview-gemini.result.txt`;
Claude Opus, blind, read-only (same-family), result in the session transcript. codex could not run (access ended).

| # | Finding | Severity claimed | Gemini | Claude blind | Triage |
|---|---|---|---|---|---|
| 1 | `ModuleConfigService` and `DelineaService` each decide "Platform or not" on their own, at different times, from reloadable settings; an edit to `appsettings.json` without a recycle can send old-vault IDs to the new vault (or the reverse) | MEDIUM, could be HIGH | no | yes | Real. `ModuleConfigService.cs:20` at start-up, `DelineaService.cs:74` on first use, lazy singleton |
| 2 | Admin Settings audit rows name the old-vault key when the Platform key was the one changed | MEDIUM/LOW | no | yes | Real. `AdminSettings.razor:1885`, `:1956` are constants |
| 3 | A token reply that is not JSON is logged as "secret N could not be read" | LOW | no | yes | Real (the new catch wraps the token call) |
| 4 | On a Platform instance `IsModuleConfigured` looks at the old key, so the "required fields not configured" notice is wrong both ways; refusal messages name `DelineaSecretId` | LOW | yes (the notice) | yes (the notice and the messages) | Real. `ModuleConfigService.cs:110-119` |
| 5 | Module version bumps inconsistent with the scope of the change | LOW | no | yes | Not a defect: the base bump covers the shared change; the six module bumps follow "a module whose own file changed" |
| - | `deploy.ps1` / installer ignore `-DelineaPlatformTokenUrl` on an upgrade without saying so | noted | no | yes | Real, minor; README documents it |

Tally for this range: real findings 4 (+1 minor). Gemini found 1 of them; Claude blind found all 4 and the minor
one, plus one non-defect. Nothing was found by Gemini alone. One range is not a trend.

## Earlier ranges (not a controlled comparison: one reviewer each)

- f362844b..390da741, Send As slice 1: codex found 2, both real (grantee could differ between the two sides;
  help text missing Group.Read.All). No second reviewer ran.
