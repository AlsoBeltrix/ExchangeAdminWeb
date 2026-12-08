# Vault login through the Delinea Platform, selectable per instance

Status: Superseded in part by `docs/PlatformOnlyVault-Plan.md` (merged `28b734f2` 2026-12-08, 2.37.95): the application is Platform-only and the per-instance choice of login is gone. Slices 1 and 2 merged 1969ade0 2026-11-12. What is left of slice 3 - the set-up scripts' vault parameters and the test tool's old login - is open.
Owner: Michael
Last verified against code: `b579b5a5` / 2026-11-12
Evidence: the vault team's reply and quick guide (relayed by the owner 2026-11-12; summarised in `.agents/state.md`),
`Services/DelineaService.cs`, `Services/CredentialManagerService.cs`.
Authority: subordinate to `docs/ProjectConstitution.md` and `AGENTS.md`.

## Exec summary

**What is changing around us.** The vault is moving from the on-premises Secret Server to the Delinea Platform over
some weeks. On the Platform the app must log in a different way, at a different address from the one it reads
secrets from, and read secrets with a newer call. The app cannot do that today: it has one address for both and
only knows the old login.

**What this plan does.** It teaches the one class that talks to the vault a second way to log in, chosen by a
setting in each instance's own settings file. With the new setting absent, the app behaves exactly as today. With it
present, the app logs in through the Platform and reads secrets from the new vault. Dev and prod have separate
settings files, so dev can move first while prod stays on the old vault.

**What you do to switch an instance** (after the code is deployed there):

1. Store the Platform service user's client ID and secret in Windows Credential Manager on that server, under the
   app's own identity (the vault team's guide has the script).
2. Add three lines to that instance's settings file: the Platform login address, the new vault address, and the
   name of the stored credential.
3. Look up each module's secret in the new vault and re-enter its new ID in Module Config.
4. Run the vault test tool, which lists the field names of one secret without showing values.

**The catch you need to know.** Module secret IDs live in the one config database that dev and prod share. The old
and new vaults number secrets differently, so dev and prod cannot point at different vaults for the same module at
the same time. The plan handles this with an optional second ID per secret setting, used only when the instance is on
the Platform (see decision 1).

**What it costs.** Two slices. First, one shared place that answers "which secret ID does this module use on this
instance" - today five places read a module secret ID on their own. Second, the new login in the one class that
talks to the vault, plus the settings, both set-up scripts, the test tool and the README. No module changes what it
does.

**Biggest risk.** A wrong setting leaves an instance unable to read any secret, so every module that needs one
refuses. Nothing is written anywhere when that happens, and removing the three lines puts it back.

**Decisions I need from you** (recommendation first):

1. *Secret IDs during the overlap.* Recommended: each module secret setting gets an optional "Platform secret ID"
   beside it; an instance on the Platform uses that one, an instance on the old vault uses the existing one. Dev can
   then be tested on the new vault for days with prod untouched. Alternative: no second ID - switch dev and prod on
   the same day and re-enter every ID once (simpler, but dev cannot be tested on the new vault beforehand without
   breaking prod).

**Approving this authorises:** the slice in section 7 on its own branch with the usual gates, merged to master, not
pushed, not deployed.

## 1. Goal

An instance can be pointed at the Delinea Platform by settings alone, with the old login untouched for instances
that have not moved, and no address or tenant name in source.

## 2. Non-goals

- No automatic mapping of old secret IDs to new ones.
- Nothing temporary outlives the cutover: slice 3 removes the old login, the switch and the second ID field.
- No checkout, comment or approval handling (the vault team confirmed none is required).
- No change to which module may read which secret, or to the five-minute credential window.

## 3. Acceptance criteria

- A1. With `Delinea:PlatformTokenUrl` unset, every request the app makes is byte-identical to today (address,
  `sdk-client-` prefix, form fields, `/api/v1/secrets/{id}`).
- A2. With it set, the token request is a POST to that address with `grant_type=client_credentials`,
  `scope=xpmheadless`, `client_id` exactly as stored (no prefix), `client_secret`; the secret read is
  `GET {Delinea:SecretServerUrl}/api/v2/secrets/{id}` with the bearer token.
- A3. The token is cached and renewed five minutes before expiry as today; a failed login reloads the stored
  credential and retries once as today.
- A4. A secret field is found by its display name as today; when a Platform response carries no display name for an
  item, by its `slug` compared ignoring case, spaces and hyphens ("Tenant ID" matches `tenant-id`). A field that
  cannot be found fails the read with a plain message, never a partial credential.
- A5. `Delinea:PlatformTokenUrl` set without `Delinea:SecretServerUrl`, or not an absolute https address, stops
  start-up with a message naming the setting.
- A6. No secret, token or response body appears in any log, trace or exception message (Constitution).
- A7. If decision 1 is taken as recommended: on a Platform instance a module with no Platform secret ID is treated
  as not configured (its usual refusal), never read with the old ID.
- A8. `tools/Install-ExchangeAdminWeb.ps1`, `deploy.ps1`, `appsettings.json.sample` and `tools/test-delinea.ps1` know the new settings; `-PlanOnly` where they act; PSScriptAnalyzer and Pester pass.
- A9. Every reader of a module secret ID goes through the one resolver (today: `ModuleCredentialService`, `GraphClientFactory`, `CloudPasswordResetService` twice, `CloudSignInService`, `DefenderEndpointDeviceService`, `Comms10kService`, `DhcpAuthorizationService`; the slice re-greps for more). Behaviour on the old vault is unchanged.

## 4. Failure behaviour

Login refused, vault unreachable, secret not found or not permitted: the same refusals modules show today for a
vault failure, nothing written. No fallback from the Platform login to the old login or the reverse.

## 5. Rollback and blast radius

Remove the settings lines and recycle the app pool. The old stored credential and the old IDs are left in place
until the old vault is switched off.

## 6. Design sketch

- `DelineaService`: token address and secrets path chosen once at construction from configuration; two small
  private request builders; everything else (cache, retry, parsing, trace steps) shared. No interface, no new class.
- Settings: `Delinea:PlatformTokenUrl` (new), `Delinea:SecretServerUrl` and `Delinea:CredentialTarget` (existing;
  the vault team's guide names the stored credential; the name is now `CredentialTarget` in `vault-connection.json`).
- Decision 1: a second optional integer beside each `DelineaSecretId` and `GraphDelineaSecretId` field in the module
  configuration. One shared resolver returns the ID that applies to this instance (the Platform one when
  `Delinea:PlatformTokenUrl` is set, else the existing one); every direct reader is moved onto it first, as its own
  slice with no behaviour change.

## 7. Slice

Slice 1: the shared secret-ID resolver and every reader moved onto it; no behaviour change. Slice 2: the Platform
login, v2 read and parser in `DelineaService`, the second ID field, both set-up scripts, the sample settings, the
test tool, README, tests. Base app version bump from current master in each. One agent at a time. Dev check by the
owner afterwards (below).

Slice 3 (after both instances are on the Platform and the old vault is off; needs the owner to say so): remove the
old login, the `sdk-client-` handling, the v1 call and the mode switch from `DelineaService`; move each Platform
secret ID into the existing secret-ID field by a one-time step at start-up that then deletes the extra values;
remove the second field from the catalog, the pages, the scripts and the README. After it the app has one login,
one ID per secret, and the resolver from slice 1 stays as the single reader. Everything slice 2 adds that slice 3
removes is marked in the code with one searchable word (`PlatformCutover`) so the removal is a search, not an audit.

## 8. Test plan and what tests cannot prove

Executed tests with a fake HTTP handler for A1 to A7 and A9; each proven to bite. No test contacts a real vault.
Script changes: `Invoke-ScriptAnalyzer` and `Invoke-Pester tests/ps`.

Owner dev check: on dev, store the credential, add the settings, run the test tool against one secret and confirm
it lists the expected field names; open one module that uses a Graph secret and one that uses an on-premises secret
and confirm each works. This also proves the v2 response carries the field names the app reads, which the guide's
example (it selects by `slug`) does not show.

## 9. Traceability

Filled when the work ends.

## 10. Review log

- 2026-11-12: drafted. Not reviewed.
- 2026-11-12: openreview codex (Portkey `@azure-openai-eus2-global/gpt-5.5-dzs` as configured @ xhigh; codex-cli
  0.167.0; resolved model not shown by the wrapper) over b579b5a5..0a9e47c0: **Acceptable with changes**. Capability
  proof passed. Material changes, all checked against the code and adopted in this revision: a shared secret-ID
  resolver (there is no single place today); slug support in the parser; both config writers and the sample
  settings; PowerShell verification; version bump wording. Result: `.agents/review/delinea-plan-openreview.result.txt`
  (untracked).
