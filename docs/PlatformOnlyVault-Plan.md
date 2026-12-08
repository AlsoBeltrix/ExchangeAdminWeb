# The app uses the Delinea Platform only; the vault connection is entered on Admin Settings

Status: Draft
Date: 2026-12-08. Branch `feat/platform-only` (cut from master `60950a6f`). One slice.
Supersedes: `docs/DelineaPlatform-Plan.md` slice 3, in part (section 1). Shelves the unmerged draft
`docs/DeployAppliesVaultSettings-Plan.md` on `plan/deploy-vault-settings`.

## Exec summary

- The app logs in to the Delinea Platform only; the old Secret Server login is taken out of the code.
- Every secret has one box, under its plain name. The Platform IDs you entered on 2026-11-12 carry over untouched.
- The three vault values (token address, vault address, name of the stored login) are typed once on Admin Settings.
- No file on the server is edited and nothing is restarted: a saved value is used at the next secret read.
- Prod is untouched: its older build reads its own file and the old ID values, which this build never reads or changes.
- Until the values are entered, modules that need a secret refuse; Admin Settings still opens and saves - no lock-out.
- Tomorrow: deploy dev, enter the three values, save, check one module. The two Directory Read boxes may be empty: fill them.
- Biggest risk: the real Platform answers differently than expected; only the dev check shows it. Dev refuses; prod is unaffected.
- Not included: the set-up scripts still ask for the old values, which this build ignores (a named follow-up).
- Cost: a four-to-five-hour build plus review. Approving authorises those, the page-load check's update on its own
  branch and one corrected line in the Constitution ("Secret Server" becomes "Platform") - not the deploy.

---

Everything below is for the building and reviewing agents. Line numbers are of `feat/platform-only` at `60950a6f`.
The builder re-reads each file before editing it (Known Failure Class 4).

## 1. Scope, and what this replaces

In scope (C#, pages, docs, tests): constraints 1-7, 9-11 of the owner's order of 2026-12-08 as designed below.

Out of scope: every PowerShell script and every Pester test (section 7); promoting prod; any change to a secret,
to the stored credential or to the vault itself.

`docs/DelineaPlatform-Plan.md:115-120` (slice 3) said: remove the old login and the switch; "move each Platform
secret ID into the existing secret-ID field by a one-time step at start-up that then deletes the extra values";
remove the second field from the catalog, pages, scripts and README. This plan does the first and third for the
application and docs, and **replaces the second**: nothing is moved or deleted. The Platform keys become the only keys
this build reads and writes, because prod's older build still reads the old ones from the same database. The scripts'
part of slice 3 stays open as the follow-up of section 7. On merge, `docs/DelineaPlatform-Plan.md`'s status line is
edited to say slice 3 is superseded by this plan.

## 2. What the code does today

- The vault is chosen once at start-up from the instance's own file: `Services/VaultSettings.cs:40-42` reads
  `Delinea:SecretServerUrl`, `Delinea:CredentialTarget` (default `"Delinea_Client"`) and `Delinea:PlatformTokenUrl`;
  `Program.cs:237-248` reads it once, logs fatal and rethrows on a bad value, and registers the one object.
- `Services/DelineaService.cs:85` throws from its constructor when no vault address is set
  (`?? throw new InvalidOperationException("Delinea:SecretServerUrl not configured")`), and `:94-95` reads the Windows
  credential store in the constructor (`LoadCredentials()`). It is a singleton (`Program.cs:399`), and so is
  `ProtectedPrincipalService` (`Program.cs:368`), whose constructor takes it (`Services/ProtectedPrincipalService.cs:370`).
- Two logins live side by side behind `_platform` (`DelineaService.cs:88-92`, `:115`, `:123-143`, `:149-150`).
- Every stored secret ID is read in one place: `Services/ModuleConfigService.cs:107-108`
  (`values.TryGetValue(SecretIdKey(key), ...)`), where `SecretIdKey` (`:89`) is the plain key on the old vault and
  `"Platform" + key` on the Platform (`Modules/ModuleCatalog.cs:35`).
- The second box is added in one place, for every module: `Modules/ModuleCatalog.cs:15` and `:42-62`
  (`WithPlatformSecretIds`), for the two keys `DelineaSecretId` and `GraphDelineaSecretId` (`:64-65`). The on-premises
  Exchange IDs are `DelineaSecretId` under the label "On-Prem Exchange Delinea Secret ID" (`:221` and six more).
- Admin Settings has no second pair of boxes: its two Directory Read boxes show and save the key
  `ProtectedPrincipalService.DirectoryReadSecretKey` / `GraphDirectoryReadSecretKey` (`ProtectedPrincipalService.cs:404`, `:407`),
  which is the Platform key only on a Platform instance, plus a note (`Components/Pages/AdminSettings.razor:392-398`, `:773-774`).
- There is no other secret-ID setting. A secret is asked for in eight places (`CloudPasswordResetService.cs:328`,
  `CloudSignInService.cs:264`, `DefenderEndpointDeviceService.cs:362`, `GraphClientFactory.cs:112`,
  `GraphOnPremisesSidSource.cs:423`, `ModuleCredentialService.cs:86`, `PermissionValidator.cs:1793`,
  `ProtectedPrincipalService.cs:355`), each with an ID from that one resolver; a tripwire refuses a reader that goes
  round it (`ExchangeAdminWeb.Tests/SharedPieceTripwireTests.cs:491-511`).
- A start-up step renames and deletes an old key: `Program.cs:487-492` calls `MigrateGraphSecretKeys`
  (`ModuleConfigService.cs:335-374`), which calls `ModuleConfigRepository.RemapKey` (`Services/Storage/ModuleConfigRepository.cs:212`,
  the `DELETE ... config_key` at `:247`). See section 13.

## 3. Design

### 3.1 Platform only

`Services/VaultSettings.cs` is deleted. `Program.cs:233-248` (the read, the fatal log, the registration) is deleted.
In `Services/DelineaService.cs`: `_platform` and every branch on it go; the token request is the Platform's
(`grant_type=client_credentials`, `scope=xpmheadless`, the client ID exactly as stored - the body at `:125-131`); a
secret is read from `<vault address without trailing slash>/api/v2/secrets/<id>` with `Accept: application/json`
(`:90`, `:115-116`); a field is found by display name, else by slug, compared with `SecretFieldNameComparer` (`:152-155`,
`:162-173`). The `sdk-client-` prefix, `/oauth2/token` under the vault address, `/api/v1/secrets/` and the ordinal
field comparer are removed. Log lines that say "Delinea Secret Server" (`:383`, `:510`, `:545`, `:554`, `:555`) say
"Delinea". Comments in the touched methods lose their finding IDs and history (sprawl rule 1).

### 3.2 One box per secret

- `ModuleCatalog`: `WithPlatformSecretIds` is replaced by a rule that **re-keys** each secret-ID field instead of adding
  one: the field keeps its label, help and `Required`, and its key becomes `PlatformSecretIdKey(field.Key)`. So
  `ConfigFields` holds one field per secret, keyed `PlatformDelineaSecretId` / `PlatformGraphDelineaSecretId`, and
  Module Config - which shows `field.Label` and binds each box by `field.Key` with no vault-specific code
  (`Components/Pages/ModuleConfig.razor:456`, `:470`, `:569`; its notice at `:422` tests `Key.Contains("DelineaSecretId")`,
  which the Platform key still satisfies) - needs no logic change. `PlatformLabelSuffix` (`ModuleCatalog.cs:38`) is deleted. Descriptors keep declaring
  `DelineaSecretId` / `GraphDelineaSecretId`: the module contract is unchanged.
- `ModuleConfigService`: the `VaultSettings` constructor parameter, `_platformVault` and `UsesPlatformVault` go.
  `SecretIdKey(key)` returns `ModuleCatalog.PlatformSecretIdKey(key)` always. `GetSecretId` is unchanged, so every caller
  keeps passing the plain name. `IsModuleConfigured` (`:128-131`) tests `f.Key` as it is. `SecretIdFieldName` (`:98-101`)
  is deleted and its callers name the plain field (section 6.3).
- `ProtectedPrincipalService`: `DirectoryReadSecretKey` and `GraphDirectoryReadSecretKey` stay as they are written and now
  always give `PlatformDirectoryReadSecretId` / `PlatformGraphDirectoryReadSecretId`. `FallbackDirectoryReadSecretId`
  (`:410-411`) is deleted with its two uses (`:2203`, `:2233`), `DirectoryReadSecretSetting.FallbackInEffect` (`:176`), the
  page's caption (`AdminSettings.razor:369-372`, `:780-786`, `:1079`, `:2100`) and the tripwire's one allowance
  (`ExchangeAdminWeb.Tests/SharedPieceTripwireTests.cs:508-509`): the fallback is an old-vault ID read from
  `appsettings.json`, never used on the Platform today (`:411`), and nothing may fall back to it.
- The start-up remap is removed: the call (`Program.cs:487-492`), `MigrateGraphSecretKeys`, `ModuleConfigRepository.RemapKey`
  and their tests. After it, the repository's only `DELETE` is the whole-module test fixture (`ModuleConfigRepository.cs:90`).
- No migration step is added and no row is moved, renamed or deleted. The additive-only tripwire
  (`ExchangeAdminWeb.Tests/ConfigStoreMigratorTests.cs:190-225`) is untouched because `ConfigStoreMigrator.MigrationSteps`
  is untouched.

### 3.3 The vault connection is a setting

New `Services/VaultConnectionSettings.cs`, a singleton over `ModuleConfigService`, registered where `VaultSettings` was.
The three values live in the existing `module_config` table under a new module key, so they get the page's existing
compare-under-the-lock save and the existing "unreadable is not unset" read with no schema change:

| Admin Settings field | `module_config` row (`module_id` / `config_key`) |
|---|---|
| Token address | `VaultConnection` / `TokenUrl` |
| Vault address | `VaultConnection` / `VaultUrl` |
| Stored credential name | `VaultConnection` / `CredentialTarget` |

- `Read()` returns either a `VaultConnection(TokenUrl, VaultUrl, CredentialTarget)` or one refusal sentence. It reads
  with `ModuleConfigService.TryGetModuleConfig` (`ModuleConfigService.cs:119-120`), so an unreadable store is a refusal and
  never an empty connection. Values are trimmed. There is no default for any of the three.
- Rules (the same three functions serve `Read()` and the page's save): token address - absolute, `https`, no user
  name or password in it, no fragment; vault address - the same and no query; stored credential name - not empty.
- `Save(loaded, wanted)` is `ModuleConfigService.SaveChangedValues("VaultConnection", loaded, wanted)`
  (`ModuleConfigService.cs:196-199`): a key is written only while its row still holds what the page loaded; otherwise
  `ConcurrentChange` names it and nothing is written - the rule the Directory Read save uses
  (`ProtectedPrincipalService.cs:2264-2268`).
- This build reads no `Delinea:*` key from configuration anywhere. `appsettings.json` on dev keeps its old `Delinea`
  block; it is ignored.

Admin Settings gets a fourth tab, "Vault", after "Protected principals": three text boxes, a status line (the refusal
sentence, or "In use."), and the page's one Save bar. `SaveCurrentTabAsync` (`AdminSettings.razor:511-516`) gets a case;
`CanSaveCurrentTab` (`:524-529`) offers Save only when the three values were read at load. The save follows
`SaveLogLevel` (`:956-1023`) step for step: values taken above the yield; `WritePermission(...).Requiring("AdminSettings", ...)`
and its first ask; refuse `StoreUnreadable` / `Validation` with the field named; the write through
`AuthorizationRecheck.SendOnPoolAsync` with `TargetProtection.NotAPrincipal(...)` (`:992-994`); `ConcurrentChange` and
`StoreCorrupt` refused as at `:2074-2083`; the catch through `Audit.LogSettingsSaveException`. Empty is allowed (it clears
the value; reads then refuse naming it). A changed field counts as one unsaved change in the page's dirty state.

Audit (additive): the existing settings-change event (`AuditService.LogSettingsChange`, `Services/AuditService.cs:432-458`,
and its refused/failed forms) with the **new section value `VaultConnection`**, `removed`/`added` carrying
`TokenUrl=<value>`, `VaultUrl=<value>`, `CredentialTarget=<value>` for the keys written. No existing event, field or
section changes. None of the three is a secret: an address with a user name or password in it is refused before the write.

No new write control: the tab button only switches panes and the Save button is the existing one. `AdminSettings.razor` is
on `ClickGateRegistry`'s not-started list (`ExchangeAdminWeb.Tests/ClickGateRegistry.cs:79`), so no entry is due; the
builder confirms by the registry's tests staying green.

### 3.4 Read at use, with no restart

Restart-free is safely possible, and this is the design:

- `DelineaService`'s constructor keeps only its dependencies and `httpClientFactory.CreateClient()`. It reads no
  setting and no stored credential, and cannot throw for a missing or invalid setting.
- Public constructor: `(IHttpClientFactory, VaultConnectionSettings, ILogger<DelineaService>, ExtendedLogService, OperationTraceService)`.
  One internal constructor for tests: the same with `Func<VaultConnectionRead>` in place of the settings and a
  `Func<string, (string?, string?)>` credential reader. The two `IConfiguration` constructors (`:64-74`) are deleted.
- Everything that belongs to one connection - the stored client ID and secret, the token and its expiry, the token lock,
  the kept credentials (`:17-21`, `:44`) - moves into one private `Session` object that carries its `VaultConnection`.
- Each `GetSecretFieldsAsync` / `GetCredentialsBySecretIdAsync` starts by calling `Read()`. **Before** the kept-credential
  lookup (`:274`) and before any credential-store read:
  - a refusal: the current session is dropped, the sentence is logged (error log, extended log, the existing trace step
    with `reason`), and the read returns null, as every failed read does today (`:199-200`, `:282-286`);
  - a connection equal to the session's: that session is used;
  - a different connection: a new, empty session replaces it. The old token and every kept credential become
    unreachable in that one assignment; the stored credential is read again under the new name at first need.
- A read already in flight finishes on the session it started with and can keep its answer only there, so nothing fetched
  from the old vault is ever served under the new one.
- The settings read is one indexed SQLite read per secret read. It is the same read every module already makes for its
  secret ID on each operation (`ModuleCredentialService.cs:97-104`), so it adds no new kind of cost.
- Because it is read from the database at use, a change saved by another administrator, or on the other instance once
  it runs this build, takes effect the same way.
- `Invalidate(secretId)` (`:430-437`) acts on the current session. `Endpoints` (`:101-102`) is deleted.

### 3.5 Fail closed

The refusal sentences, constants on `VaultConnectionSettings` (tests pin them):

- unreadable: "The vault connection could not be read from the configuration database, so no secret is read. Check the database, then Admin Settings, Vault."
- "Admin Settings, Vault: Token address is not set. No secret is read until it is."
- "Admin Settings, Vault: Token address must be an absolute https address with no user name or password in it. No secret is read until it is corrected."
- "Admin Settings, Vault: Vault address is not set. No secret is read until it is."
- "Admin Settings, Vault: Vault address must be an absolute https address with no user name, password, query or fragment in it. No secret is read until it is corrected."
- "Admin Settings, Vault: Stored credential name is not set. No secret is read until it is."

Nothing falls back: not to `appsettings.json` (no `Delinea:*` read exists), not to an old key (the resolver reads the
Platform key only), not to the old vault (its code is gone), not to a default credential name. A refusal is a returned
null and never an exception on a page's load path (the page-load check depends on it, section 9).

Where the sentence is seen: the application log, the extended log, the operation trace, and the Vault tab's status line.
A module's own page keeps its present wording ("... Delinea returned no credential for it (the application log has its
reason)"). See section 13, item 2.

## 4. No lock-out

Proof from the code that an administrator can open and save Admin Settings with no vault configured or the vault down:

1. **Sign-in** is Windows integrated: `Program.cs:44-45` `AddAuthentication(NegotiateDefaults.AuthenticationScheme).AddNegotiate();`. No secret.
2. **Access check.** The page asks policy `AdminSettings` (`AdminSettings.razor:4`, `:799`). The handler's constructor is
   `GroupAuthorizationHandler(ILogger, SectionAccessService, ModuleCatalog, ModuleEnablementService, OperatorAccessCheck, CircuitRevalidationOptions)`
   (`Authorization/GroupAuthorizationHandler.cs:78-84`). A search of `Authorization/` for `Delinea`, `ModuleCredentialService`
   and `GraphClientFactory` finds nothing.
3. **Revalidation.** `OperatorAccessCheck(IOperatorMembershipDirectory, AuthorizationGroupInventory, CircuitRevalidationOptions, ILogger)`
   (`Authorization/OperatorAccessCheck.cs:179-183`); `CircuitMembershipRevalidator` takes the same plus the check
   (`Authorization/CircuitMembershipRevalidator.cs:143-148`); `AuthorizationGroupInventory(SectionAccessService, ModuleAdminService, IOperatorMembershipDirectory)`
   (`Authorization/AuthorizationGroupInventory.cs:68-71`). The directory is asked as the process's own account:
   `OperatorMembershipDirectory() : this(() => new PowerShellDirectoryCommands(), TranslateWithLsa)`
   (`Services/OperatorMembershipDirectory.cs:126-127`); neither that file nor `Services/PowerShellDirectoryCommands.cs`
   names `Delinea`, `ModuleCredentialService` or a `PSCredential`.
4. **Building the page - the one place a secret's client is in the way today.** The page injects
   `ProtectedPrincipalService` (`AdminSettings.razor:16`), whose constructor takes `DelineaService`
   (`ProtectedPrincipalService.cs:370`), whose constructor today throws without a vault address (`DelineaService.cs:85`)
   and reads the credential store (`:95`). Both are singletons, so today an instance with no vault address cannot build
   this page at all. **The design changes exactly here** (3.4): the constructor reads nothing and cannot throw. Acceptance
   criterion 5 holds it.
5. **Load.** `OnInitializedAsync` (`AdminSettings.razor:793-812`) calls `AuthorizeAsync`, `Enablement.IsStoreCorrupt()`,
   `Enablement.GetAllEnablement()`, `ExtendedLog.CurrentLevel` and `LoadProtectedPrincipals()` (`:1025-1062`:
   `TryGetDirectoryReadSecret`, `LoadEffectiveConfig`, `LoadRulesForEditing`, `ReadVerifyLast`) - all configuration-database
   reads. `ProtectedPrincipalService` touches the vault client only in `WithDirectoryReadCredentialAsync` (`:343`, `:355`),
   which the directory lookups call, not the load. The new tab's load is `VaultConnectionSettings` over the same database.
6. **Save.** The log-level save the new save copies asks `WritePermission ... .Requiring("AdminSettings", ...)`,
   `AskOperatorAsync()` and `AuthorizationRecheck.SendOnPoolAsync(authority, ...)` with `TargetProtection.NotAPrincipal(...)`
   (`AdminSettings.razor:974-994`); `WritePermission` and `AuthorizationRecheck` are in `Services/AuthorizationRecheck.cs`,
   which names neither `Delinea` nor `ModuleCredentialService`. The write is one `module_config` transaction.

What does need a secret on that page and so refuses while the vault is unset: adding or verifying a protected entry
against the directory (the Protected principals tab's Add and Verify). They fail closed with their own message and are
not on the path to the Vault tab or its Save.

## 5. The shared database

Every key this build writes (all in `module_config`; no other table gains a kind of row):

| Row | Written by | New with this build? |
|---|---|---|
| `<module>` / `PlatformDelineaSecretId`, `PlatformGraphDelineaSecretId` | Module Config, the one box | No - the second box wrote the same rows since 2026-11-12 |
| `ProtectedPrincipals` / `PlatformDirectoryReadSecretId`, `PlatformGraphDirectoryReadSecretId` | Admin Settings, Protected principals | No - a Platform instance wrote the same rows |
| `VaultConnection` / `TokenUrl`, `VaultUrl`, `CredentialTarget` | Admin Settings, Vault | **Yes** |
| every non-secret module setting, enablement, access, protection rules, log level | as today | No |

This build no longer writes `<module>` / `DelineaSecretId`, `<module>` / `GraphDelineaSecretId`,
`ProtectedPrincipals` / `DirectoryReadSecretId` or `GraphDirectoryReadSecretId`, and no longer deletes any key (3.2).

Why a build that reads only the old keys and its own `appsettings.json` is unaffected (it cannot be verified which
build prod runs; the argument is from the names and the one query):

- A module's values are read with `SELECT config_key, config_value FROM module_config WHERE module_id = $id`
  (`ModuleConfigRepository.cs:411`) and looked up by exact key. A build that asks for `DelineaSecretId` never sees
  `PlatformDelineaSecretId`, and no build but this one asks for module `VaultConnection`.
- The old rows are never written by this build, so their values and `updated_at` do not move (test T11).
- A write here advances the store's change token, as every save does today; the other instance's caching readers
  re-read their own rows and find them unchanged.
- That build takes its vault address, login and credential name from its own file, which this change does not touch.

ASSUMPTION: prod's build reads module settings by module and exact key as `ModuleConfigRepository.cs:411` does now.

The day prod is promoted to this build (not part of this change): it reads the same Platform IDs and the same three
connection values from the shared database, so there is nothing to enter and nothing to edit on the server. Prod and dev
then use the same vault connection and the same stored-credential name, so the Platform credential must be stored under
that name for prod's account too. From that day the old keys and prod's `Delinea` block are unused; removing them is a
later, separate decision.

## 6. Help, messages, README, docs

Notes are at most three short sentences and under 350 characters; field help is one sentence.

### 6.1 Module Config

| Place | Now | New |
|---|---|---|
| `ModuleConfig.razor:422-426` notice | "**Delinea Secret Server:** Enter the Secret ID for this module's credentials. For Graph modules, use the "ADI - Azure App Registration" template (fields: Tenant ID, Application ID, Client Secret). For AD modules, use a template with Username, Password, and Domain fields." | "**Delinea Platform:** enter the ID of the secret that holds this module's credentials. A Graph secret needs Tenant ID, Application ID and Client Secret; an AD secret needs Username, Password and Domain. The vault connection is set on Admin Settings, Vault." |
| Second box, every module (`ModuleCatalog.cs:53-57`) | label "<label> (Delinea Platform)", help "Used in place of the ID above only while this instance is on the Delinea Platform; this field will be removed after the cutover." | gone |
| Field help, 27 fields (`ModuleCatalog.cs:221, 243, 276, 299, 328, 348, 369, 417, 437, 457, 477, 497, 522, 553, 576, 609, 630, 631, 667, 693, 714, 743-745, 795, 837, 872, 894, 926`) | "Secret Server ID ..." / "Secret Server secret ..." | "Delinea secret ID ..." / "Delinea secret ..." - those two words only; the rest of each sentence stays |
| DHCP module description (`ModuleCatalog.cs:701`) | "... with Enterprise Admin credentials from Secret Server." | "... from Delinea." |

Labels are unchanged ("On-Prem Exchange Delinea Secret ID", "Graph App Delinea Secret ID", ...). The new notice also drops
an environment's template name from shipped text (Invariant 7).

### 6.2 Admin Settings

| Place | Now | New |
|---|---|---|
| Vault tab, pane note | (new) | "How this instance reaches the Delinea Platform. All three are needed before any module can read a secret; a saved change is used from the next read, with no restart. See README, Delinea Platform." |
| Token address, help | (new) | "The full https address the Platform issues a token at." |
| Vault address, help | (new) | "The https address secrets are read from." |
| Stored credential name, help | (new) | "The Windows Credential Manager entry, in this instance's account, that holds the Platform client ID and secret." |
| Note beside the two boxes (`:392-398`, `:773-774`) | "This instance is on the Delinea Platform, so these two IDs are its Platform ones, kept apart from the Secret Server IDs an instance on the old vault uses." | gone |
| Fallback caption (`:369-372`, `:784-786`) | "...; the configured fallback applies: Secret ID {id} (Security:ProtectedPrincipalDirectoryReadSecretId in appsettings.json)." | gone |
| `GraphSecretHelpText` (`:768-770`) | "Secret Server secret (Tenant ID, ...) of an Entra app ..." | "Delinea secret (Tenant ID, ...) of an Entra app ..." - rest unchanged, so `AdminSettingsGraphSecretTests.cs:127-135` still holds |
| Refusals `:1805`, `:1834` | "... must be the ID of a secret in Secret Server - a whole number ..." | "... must be the ID of a secret in Delinea - a whole number ..." |

The two labels, the Directory Read placeholder and its help sentence (`:353`, `:361`, `:368`, `:376`) are unchanged; they
are pinned (`SelfGrantDocumentationTests.cs:53-66`, `AdminSettingsGraphSecretTests.cs:121-122`).

### 6.3 Messages that name a secret-ID field

`SecretIdFieldName` is deleted, so each message names the plain field. On a Platform instance today each of these
says the counterpart (`PlatformDelineaSecretId`, or the label with " (Delinea Platform)"); new is the plain name, which is
what an old-vault instance shows today:

- `Services/ModuleCredentialService.cs:47`, `:82`; `Services/GraphClientFactory.cs:52`, `:71` (constant renamed
  `SecretIdFieldLabel`, value "Graph App Delinea Secret ID"), `:77`; `Services/CloudSignInService.cs:164`;
  `IntuneDeviceService.cs:48`, `M365GroupManagementService.cs:45`, `NamedLocationsService.cs:25`, `RiskyUsersService.cs:47`,
  `ServiceHealthService.cs:47`; `DhcpAuthorizationService.cs:22`; `EmergencyDisableService.cs:3721`, `:3725`;
  `ADAttributeEditorService.cs:1061`; `LicensingUpdatesService.cs:144`; `MessageTraceService.cs:549`;
  `DefenderEndpointDeviceService.cs:360`; `CloudPasswordResetService.cs:310`; `GroupManagementService.cs:125`;
  `SelfServiceGroups/SelfServiceGroupService.cs:919`; `ConferenceRoomService.cs:3962`; `OutOfOfficeService.cs:225`.
  Example: "DHCP module not configured. Set PlatformDelineaSecretId in Module Config." becomes "... Set DelineaSecretId in Module Config."

Messages that say "Secret Server" say "Delinea": `GraphClientFactory.cs:54` ("... from Secret Server." -> "... from Delinea."),
`:57` ("... incomplete in Secret Server." -> "... incomplete in Delinea."); `DefenderEndpointDeviceService.cs:365`, `:373`,
`:1937`; `GraphOnPremisesSidSource.cs:433`, `:434`; `CloudPasswordResetService.cs:332`; the `DelineaService` lines of 3.1.
`DelineaService.TokenResponseNotReadable` (`:458-459`) ends "Check the Token address on Admin Settings, Vault."
After the build no file under `Components/`, `Modules/` or `Services/` contains "Secret Server" (test T19).

### 6.4 README

- `README.md:3486-3544` (`### Delinea Secret Server` and `#### Delinea Platform login (temporary, during the vault cutover)`)
  become one section, `### Delinea Platform`: the app logs in to the Platform only; the three values, where they are
  entered, their rules, that a saved value is used at the next read; the stored credential (the entry the name points
  at, created as now - `:3537` step 1); one box per secret and the stored key names with the reason (the shared database
  and an older build); what a read does while a value is missing; the secret field requirements (kept from the present
  section); slug matching (kept from `:3533`); a fresh install (section 7); and one sentence that the set-up scripts still take
  `-DelineaUrl`, `-DelineaPlatformTokenUrl` and a credential-name parameter and write a `Delinea` block this build does not read.
- Removed because false: `:3508`, `:3510-3522` (the json block and its table), `:3524-3531`, `:3533` first sentence,
  `:3535-3542` ("To switch an instance", "To go back" - also against the 2026-12-08 ruling), `:3544`.
- Scattered: `:377-379` (the fallback, and "read from its Platform counterpart") rewritten; `:464`, `:1049`, `:2489`,
  `:2899` "Secret Server" -> "Delinea" / "Delinea Platform". `:2489` is inside the slice `SelfGrantDocumentationTests.cs:15-49`
  reads; only that phrase changes and the pinned sentences around it stay verbatim.

### 6.5 Other docs

- `docs/AdminModuleSpec.md:190` (the counterpart paragraph) and `:205` (`Delinea:CredentialTarget`, `Delinea_Client`)
  rewritten; "Secret Server" at `:33-34`, `:198`, `:206`, `:210`, `:220` -> "Delinea"; its version header set to the new version.
- `docs/AdminModuleDeveloperGuide.md:603-611` rewritten (no `SecretIdFieldName`, no counterpart); "Secret Server" at `:32`,
  `:330`, `:631`, `:665` -> "Delinea".
- `docs/ProjectConstitution.md:43-46`: "Delinea Secret Server is the only backend implemented today" becomes "The Delinea
  Platform is the only backend implemented today"; `:54` "PAM/Secret Server" -> "PAM". The Constitution is the highest
  engineering authority: this is a correction of fact, no rule changes, and approving this plan is the owner's approval of it.
- `appsettings.json.sample:76` `_DelineaPlatformNote` becomes: "This build does not read the Delinea block: the vault
  connection is entered on Admin Settings, Vault. The set-up scripts still write the block, with PlatformTokenUrl when
  asked, until they are updated." `:24`, `:69` "(Delinea Secret Server today)" -> "(Delinea today)". The `Delinea` block
  (`:77-80`) stays. The one Pester test on the sample (`tests/ps/DeployInvariants.Tests.ps1:3595-3600`) needs the note to
  match `PlatformTokenUrl` and the block not to contain it; both still hold.

## 7. The scripts are not changed in this slice

Named follow-up, **"Set-up scripts after Platform-only"** (its own plan; needs Pester). What is stale in each:

- `deploy.ps1`: parameters `-DelineaUrl` (`:22`), `-DelineaPlatformTokenUrl` (`:27`), `-DelineaTargetName` (`:28`) and the
  comment `:23-26`; the warning `Get-PlatformTokenUrlNotAppliedWarning` (`:79-93`, used `:516-519`, `:1169-1171`), which tells
  the operator to edit the file by hand and recycle the pool; `:525` (lists `DelineaUrl`); the prompt `:731` ("Delinea
  Secret Server URL"); **`:751` refuses a fresh install without a valid https `-DelineaUrl`**; `:752-754`; the generated
  `Delinea` block `:1531-1534` and `:1569-1570`.
- `tools/Install-ExchangeAdminWeb.ps1`: `-DelineaUrl`, `-DelineaCredentialTarget`, `-DelineaPlatformTokenUrl` (`:101-105`);
  `Assert-DelineaPlatformSetting` (`:146-159`, called `:883`); the same warning (`:378-392`, `:397-401`); the generated block
  (`:623-626`, `:647-651`); the prompt `:882`; the closing steps (`:1412`) do not mention Admin Settings, Vault; the seed
  `config\module-config-ProtectedPrincipals.json` (`:1175-1178`) carries the old key `DirectoryReadSecretId` with an empty value.
- `tools/test-delinea.ps1`: "Two logins, chosen the way the app chooses" (`:6`), the Secret Server description and example
  (`:8-9`, `:21`), `:30`, the defaults `-GrantType "password"` (`:34`) and `-SecretId 31` (`:35`), the Secret Server branch
  (`:85-88`, `:115-127`). Its Platform branch stays correct and is what README points to.
- `tools/deploy-pipeline.ps1`: nothing.

A fresh install with this build: run the installer or `deploy.ps1` as now (`deploy.ps1` still wants `-DelineaUrl`; any
https address satisfies it and the app ignores it); then on Admin Settings, Vault, enter the three values, and enter each
secret ID in its one box. Neither script writes a vault value or a secret ID to the database.

Pinned text this slice could break, and what keeps the gates green:

- **Pester:** every Delinea test is in `tests/ps/DeployInvariants.Tests.ps1` (`:3354-3600`) and reads the scripts or the
  sample only. None reads README, `VaultSettings.cs`, `DelineaService.cs` or `Program.cs`. With the scripts untouched and
  the sample edited as in 6.5, all stay green. The databases tripwire (`:2238-2250`) matches `Path.Combine(... "config", "<x>.db")`
  in C#; this slice adds no database file.
- **xUnit that reads README:** `SelfGrantDocumentationTests.cs:15-66` (6.2, 6.4 keep its strings); `CircuitRevalidationTests.cs:3206`,
  `PermissionCsvRowsByLocationTests.cs:1354-1356` (slices `README.md:471-654` by two headings, which do not move),
  `SettingsStoreTextTests.cs:263-269` - none touches Delinea wording.
- **xUnit that pins source or message text this slice changes** (each is rewritten or deleted in section 8):
  `DelineaPlatformTests.cs` (`:348`, `:365`, `:380`, `:404-437`, `:625-641`, `:742-745`), `SecretIdFieldNameTests.cs` (whole file),
  `GraphClientCallerRefusalTests.cs:28, 41, 55, 137, 139`, `GraphClientFactoryTests.cs:157-163`,
  `DefenderEndpointDeviceServiceTests.cs:1920`, `ModuleCatalogTests.cs:149, 195, 254`, `Comms10kTargetPinTests.cs:20`,
  `AdminSettingsSecretAuditKeyTests.cs`, `ModuleSecretIdResolverTests.cs`, `SharedPieceTripwireTests.cs:506-510`,
  `GlobalProgressWiringTests.cs:59` (sentinel `"VaultSettings"` -> `"VaultConnectionSettings"`).

## 8. Tests

xUnit in `ExchangeAdminWeb.Tests/`. Made-up addresses only (`https://platform.example.test/...`, `https://vault.example.test`).
No test contacts a vault. No test reads the real credential store: the internal constructor takes the reader, and with
none given it answers "nothing stored". (Today the five-argument test constructor reads the real store, `DelineaService.cs:64-65`.)

Mechanical migration of the existing suite (the swing item of the estimate):

- A tests-project helper `TestVault.From(IConfiguration)` builds a fixed connection from the made-up values tests already
  hold (`Delinea:SecretServerUrl`, `Delinea:CredentialTarget`, a token address when given, else one made up), so each
  `new DelineaService(x, config, ...)` (76 files) becomes `new DelineaService(x, TestVault.From(config), ...)` and the
  tests' own dictionaries stay as test data. `TestVault.NotConfigured` gives a refusal.
- Where a test **stores** a secret ID (58 files name the keys), the stored key takes `Platform` in front; where it passes
  the plain name to the resolver or expects it in a message, it stays.
- Expectations of `/oauth2/token` under the vault address, `/api/v1/secrets/` and `sdk-client-` (11 files) become the Platform's.
- Deleted with their subject: `SecretIdFieldNameTests.cs`, `GraphSecretKeyMigrationTests.cs`, the old-vault and start-up
  cases of `DelineaPlatformTests.cs` (the file is renamed `DelineaVaultClientTests.cs` and keeps the Platform cases), the
  remap case at `ModuleConfigServiceTests.cs:214`, the fallback cases (`ProtectedPrincipalServiceTests.cs:745-799`,
  `SettingsConnectionAndSecretSaveTests.cs:35` and its uses), `SettingsPageHarness`'s `platform` parameter.

New tests, each with the mutation that must make it fail (prove each: apply the mutation, see it fail, restore):

| # | Test | Mutation |
|---|---|---|
| T1 | Constructing the client with nothing stored reads no setting, no stored credential, and does not throw | read the connection, or load the credential, in the constructor |
| T2 | Theory - each value missing, each invalid, store unreadable: the read returns null, logs the exact sentence of 3.5, calls the credential reader zero times and sends zero requests | default the name to `Delinea_Client`; validate after loading the credential |
| T3 | After a refusal, saving three values through `VaultConnectionSettings.Save` makes the next read ask the saved token address and read `<vault>/api/v2/secrets/<id>`, on the same client object | keep the first `Read()` result in the client |
| T4 | Changing the vault address or the name drops the token and every kept credential: the next read inside the five-minute window asks for a new token, reads the credential under the new name, and fetches again | carry the token or the kept dictionary across sessions |
| T5 | Clearing a value refuses even a credential kept a moment before | look up the kept credential before reading the settings |
| T6 | A read held in flight while the connection changes keeps nothing under the new one: the next read fetches | one kept dictionary shared by all sessions |
| T7 | The requests are the Platform's: the four token fields, the client ID exactly as stored, `Accept: application/json`, `/api/v2/secrets/` | restore the `sdk-client-` prefix or the v1 path |
| T8 | No tracked non-test `.cs` or `.razor` contains `"Delinea:`, `PlatformCutover`, `UsesPlatformVault`, `SecretIdFieldName(`, `(Delinea Platform)`, `sdk-client-`, `api/v1/secrets` or the word `VaultSettings`; `Services/VaultSettings.cs` does not exist | restore any one |
| T9 | Every catalog module: no field keyed `DelineaSecretId` / `GraphDelineaSecretId`, none labelled "(Delinea Platform)", and one field keyed with the Platform key, carrying the declared label, for each secret ID the descriptor declares | add the field as well as re-keying it; or stop re-keying |
| T10 | The resolver reads the Platform key only: old key set and Platform key empty gives no ID | fall back to the plain key |
| T11 | Saving a module's one box and the two Admin Settings IDs leaves the old-key rows' values and `updated_at` as they were (the read at `SettingsConnectionAndSecretSaveTests.cs:276` is the model) | write the plain key |
| T12 | No non-test source calls `RemapKey(` or `MigrateGraphSecretKeys`; `ModuleConfigRepository.cs` has exactly one `DELETE FROM module_config` | restore the remap |
| T13 | `VaultConnectionSettings.Read()` theory: valid; each missing; `http`; relative; user name or password in either address; query or fragment on the vault address; surrounding spaces trimmed; unreadable store - the exact sentences | drop one rule |
| T14 | `Save` refuses a key changed since `loaded`, naming it, writes nothing; reports one already holding the wanted value as already applied | write with `UpdateModuleValues` |
| T15 | The Admin Settings page loads and the Vault tab saves with nothing configured and an HTTP stand-in that throws: values stored, status says saved, one audit row `section=VaultConnection`, `result=Success`, the three values in `added`; zero requests, zero credential reads | have the page's load or save read a secret; make the client's constructor throw when unset |
| T16 | Saving `http://...` or an address with a user name writes nothing, names the field, records a refused row | skip the validation |
| T17 | A value changed after the page loaded refuses the save ("changed after this page loaded it"), recorded `ConcurrentChange`; the other writer's value stands | compare nothing |
| T18 | Permission withdrawn between the first ask and the write: nothing written (the shape of `AdminSettingsRecheckBeforeWriteTests`) | write without `SendOnPoolAsync`'s ask |
| T19 | Help: the Vault note and the Module Config notice are at most three sentences and under 350 characters; no file under `Components/`, `Modules/`, `Services/` contains "Secret Server" | restore one "Secret Server" |

What tests cannot prove: that the real Platform accepts the login and answers in the shape the parser expects, and that
the Platform credential is stored under the name entered. The owner's dev check is the proof (section 16).

## 9. The page-load check

It is on `feat/page-load-check` (tip `a9a0ceb2`), contained in `plc-acceptance-b` (tip `67046853`), under
`ExchangeAdminWeb.Tests/PageLoadCheck/`. What this change moves:

- **Its settings.** `RunArguments.cs:47-49` passes `Delinea:SecretServerUrl`, `Delinea:PlatformTokenUrl` (both blank) and
  `Delinea:CredentialTarget` = a name of the run's own (`:11-22`). `Stages.cs:43-47` lists the three as outside keys and
  `:97-98` refuses to start unless `configuration["Delinea:CredentialTarget"]` is the run's own. The app no longer reads
  any of them, so that proof would prove nothing.
- **Its pinned call sites** (`CallSiteTable.cs`): `:132` `DelineaService` / `.ctor` -> `CredentialManagerService::ReadCredential`,
  count 2 (the method-group uses at `DelineaService.cs:59` and `:65`). After this change the one use is in the public
  constructor: **count 1**. `:184` (`.ctor` -> `HttpClientFactoryExtensions::CreateClient`, 1) is unchanged. The five
  `CredentialManagerService` rows (`:177-181`) keep their sites; their classification text (`:115`, `:117`) says the store is
  "read unconditionally when the vault client is constructed ... under Delinea:CredentialTarget", which becomes false.
- **Its known registrations** (`KnownRegistrations.cs`): `:89` `Instance(S + "VaultSettings")` goes (a listed type that no
  longer exists fails `StagesTests.cs:227`); a `Type(S + "VaultConnectionSettings")` row is added (an unlisted
  registration refuses the start, `Stages.cs:183-184`). `:161` `DelineaService` and `:90` `ModuleConfigService` stay.

The step (part of this plan; run after the application change is built and reviewed):

1. Cut `plc-platform-only` from `plc-acceptance-b` and merge `feat/platform-only` into it. Approving this plan is the
   authority for that one merge, on the check's branch; nothing is merged to master by it.
2. `RunArguments.cs`: drop `:47-49`, the `CredentialTarget` member, `NewCredentialTarget` and `IsTheRunsOwn`, and their uses
   (`Stage0.cs:105`, `HookAndSignInTests.cs:15`, `StagesTests.cs:16`). `Stages.cs`: drop the three keys from `OutsideKeys` and `:97-98`.
3. Close the credential store another way, since the name now lives in the database. Extend the seeded-state proof C3
   (`StageC.cs:28-56`, called `Live/AppUnderTest.cs:223-228`) with "the `VaultConnection` module holds no value", refusing
   otherwise, on the model of its Exchange Online clause (`StageC.cs:49-53`). Reclassify the store rows as closed by
   0b (a new, empty content root), A1 (`ConfigStore:Path` blank, `Stages.cs:129-130`) and C3, with the evidence: the name is
   read from the configuration database at the first secret read; the run's database is new and holds none; the client
   refuses before `ReadCredential`. Replace `StagesTests.cs:130-148` with a must-fail test of the new C3 clause.
4. `CallSiteTable.cs:132` count 1; `KnownRegistrations.cs` as above; `docs/PageLoadCheck-Plan.md:192` and `:345` on that branch corrected.
5. Run the check's unit tests and then the check on `plc-platform-only`.

This closure rests on acceptance criteria 4 and 5 (settings before the credential store; no default name; a refusal is a
null, not an exception): the store has no tripwire behind it, and Named Locations and Service Health ask for a Graph
client while loading.

## 10. Versions

- Base app: `2.37.94` -> `2.37.95` (`<VersionPrefix>`, `AssemblyVersion`, `FileVersion` in `ExchangeAdminWeb.csproj:11-15`).
  The vault client, the secret-ID resolver, the catalog's rule and Admin Settings are shared infrastructure.
- Module versions: none. No module's own behaviour changes - each reads the same secret for the same purpose through
  the shared resolver and client; the second box came from the shared catalog rule and leaves by it. Slice 2 of
  `docs/DelineaPlatform-Plan.md` added that box to every module on a base bump alone (`:112`). This is the plan's reading of
  the Constitution's two rules (`docs/ProjectConstitution.md:114-115`); the owner or the reviewer may rule otherwise.

## 11. Acceptance criteria

1. The application has one vault login, the Platform's: no `sdk-client-`, no `/api/v1/secrets/`, no login choice, no
   `PlatformCutover` tag in any `.cs` or `.razor` (T7, T8).
2. Each secret ID is shown once under its plain label and is read and saved under its Platform key; the Platform values
   already stored are read with no migration (T9, T10).
3. This build never reads, writes, renames or deletes `DelineaSecretId`, `GraphDelineaSecretId`,
   `ProtectedPrincipals/DirectoryReadSecretId` or `ProtectedPrincipals/GraphDirectoryReadSecretId`; it adds no migration
   step and no start-up key repair (T10, T11, T12; `ConfigStoreMigratorTests` unchanged and green).
4. No `Delinea:*` key is read from configuration. The connection is read from the database at each secret read, before
   the kept-credential lookup and before the credential store; there is no default for any value (T2, T5, T8).
5. The vault client's constructor reads nothing and cannot throw for a missing or invalid setting (T1, T15).
6. A saved value is used at the next read with no restart; a changed value drops the token and every kept credential;
   a read in flight keeps nothing under the new connection (T3, T4, T6).
7. Missing, unreadable or invalid values: every secret read returns no secret and logs the sentence naming the Admin
   Settings field; nothing falls back (T2, T13).
8. Admin Settings opens, and its Vault tab saves, with no vault configured and the vault unreachable (T15).
9. The Vault save validates, is refused when a value changed underneath it, asks the permission again before the
   write, and records every outcome under section `VaultConnection`; no existing audit event changes (T14, T16, T17, T18).
10. Help, messages, README and the three docs say what the build does; no "Secret Server" in `Components/`, `Modules/`,
    `Services/`; notes within the limit (T19; section 6 checked line by line by the reviewer).
11. No script and no Pester test is changed; `appsettings.json.sample` changes only as in 6.5.
12. Base version `2.37.95`; no module version moved.
13. Gates: `dotnet build ExchangeAdminWeb.slnx -c Release`, `dotnet test ExchangeAdminWeb.slnx`,
    `dotnet format ExchangeAdminWeb.slnx --verify-no-changes --no-restore`, `git diff --check HEAD`,
    `Invoke-Pester tests/ps` (unchanged tests, run to show the sample edit holds) all pass.
14. On `plc-platform-only` the page-load check's unit tests and the check pass with the updates of section 9.

## 12. Build order

One agent, one session, commits in this order (one concern each):

1. `VaultConnectionSettings` with T13, T14.
2. `DelineaService`: the session, the at-use read, Platform only; `VaultSettings` and the `Program.cs` block deleted;
   registration; `TestVault`; the 76 constructor call sites; T1-T7. The suite compiles again here.
3. One box: the catalog's re-keying, `ModuleConfigService`, `ProtectedPrincipalService` (keys, fallback removed), the
   remap removed; stored-key renames in tests; T9-T12.
4. `SecretIdFieldName` removed and the messages of 6.3; their pins.
5. Admin Settings: the Vault tab and its save; the note and caption removed; T15-T18.
6. Help and wording (6.1, 6.2), README (6.4), docs and the sample (6.5); T19, T8.
7. Version bump; the record (`.agents/state.md`, token log, `docs/DelineaPlatform-Plan.md` status line, this plan's status).
8. All gates of criterion 13. Then the blind review (cross-family harness, `codereview`), with the narrow second pass
   the guidance asks for on a range that touches the vault.
9. Section 9 on `plc-platform-only`.

If the session runs long, steps 1-5 and 7 must land together; step 6's "Secret Server" sweep of log lines and comments
(not the page help, README or the notice) is the only part that may move to "Later", and T19 then pins the pages and the
catalog only. Nothing else is separable.

## 13. Where the code disagrees with the brief

1. **"The old keys are never ... renamed or deleted by this build."** Today's code does both at every start:
   `Program.cs:487-492` -> `ModuleConfigService.MigrateGraphSecretKeys` (`:335-374`) -> `RemapKey`
   (`ModuleConfigRepository.cs:212`, `:247`), moving a `DelineaSecretId` stranded on a Graph-only module to
   `GraphDelineaSecretId` and deleting the old row. It has been a no-op on a database it already repaired, but the
   statement is only true if it goes. The plan removes it (3.2).
2. **"Every secret read refuses with a message that names the Admin Settings field."** The client returns null for every
   failure and thirty-odd callers word their own refusal; the finer reason has always stayed in the log
   (`ModuleCredentialService.cs:58-59`: "carrying them out would change a service every module uses"). The plan puts the
   sentence in the log, the extended log, the trace and the Vault tab's status line, and leaves each module's wording.
   An exception instead of a null would break pages that ask for a client while loading (section 9). Carrying the reason
   to each module's page is in "Later".
3. **"The two Directory Read Credential IDs ... carry over untouched."** They carry over if they were entered, but those
   two could only be entered from an instance already on the Platform (`README.md:3530`, `:3538`: "after step 3"), and dev
   was not switched. INFERENCE, not verified: they are probably empty, and the owner enters them tomorrow.
4. **Lock-out.** As the code stands an instance with no vault address cannot build Admin Settings (section 4, item 4).
   The design removes that; no other step of the path needs a secret.
5. **A new write control needs a `ClickGateRegistry` entry.** No new write control is added, and the page is on the
   registry's not-started list (3.3).
6. **`appsettings.json.sample`** is edited (one note, two words) although the scripts are not: its note is false on this
   build and the one Pester test on it still holds (6.5).

## 14. Assumptions, and what was not verified

- Nothing was built, run or tested in writing this plan; every claim is from reading.
- ASSUMPTION: prod's build reads module settings by module and exact key (section 5). Which build prod runs was not checked.
- NOT VERIFIED: what the shared database holds - whether the Platform IDs of 2026-11-12 are all present, and whether the
  two Directory Read IDs are (section 13, item 3).
- NOT VERIFIED: that the Platform client ID and secret are stored in Windows Credential Manager for dev's account, and
  under which name (`README.md:3537`; `docs/DelineaPlatform-Plan.md:102` gives the vault team's name `Delinea_Platform_Client`).
  If they are not, reads refuse with "Delinea credentials not found in Credential Manager (target: ...)" in the log, and
  storing them is a one-time action on the server that this change cannot make.
- NOT VERIFIED: the Platform login and the v2 answer against the real Platform (slice 2 was never run on dev).
- NOT VERIFIED line by line: the page-text tests `ModuleCatalogTests.cs:760-866`, `SettingsModuleMoveTests.cs:848-1260`,
  `SettingsSaveAuditTests.cs:714, 892`; the one subscriber of `ModuleConfigService.ConfigSaved` (`PermissionValidator.cs:104`)
  for how it takes an unknown module key; `KnownRegistrations.cs` beyond the rows quoted; whether the Live check runs on CI.
  The builder reads each before step 2, 3 or 9 as it applies.
- The 76 / 58 / 11 file counts of section 8 are search counts, not a reading of each file.

## 15. Later (named, not in this slice)

- **Set-up scripts after Platform-only** (section 7), with Pester.
- **The reason on the module's page**: carry "vault connection not configured" out to each module's refusal.
- **A "test the connection" button** on the Vault tab (a new write-free control, a new pinned call site in the check).
- **Old keys and prod's `Delinea` block removed**, after prod runs this build and the owner says so.
- **`docs/GraphSecretKeyMigration-Plan.md`** moved to history once the remap is gone.

## 16. Risks, rollback, the owner's check

- The Platform answers differently from the parser, or the credential is not stored: dev's modules refuse; nothing
  falls back; prod is unaffected. Repair is a code change and a deploy.
- The test migration overruns: the order of section 12 keeps the application change whole; only the log-line sweep may slip.
- A wrong value typed on the Vault tab: reads refuse or fail at the vault; correcting the box takes effect at the next read.
- Rollback: redeploy the previous dev build. It reads its own file and the old keys, which this build never touched;
  the `VaultConnection` rows stay in the database unread.

The owner's check after his deploy of dev: Admin Settings opens; Vault tab - enter the three values, Save, status reads
"In use."; Protected principals - the two Directory Read boxes hold IDs (enter them if empty); Module Config - one box per
secret, the Platform ID in it; one module that reads a secret (for example Group Management's member list) works; the
event log shows the `VaultConnection` save.
