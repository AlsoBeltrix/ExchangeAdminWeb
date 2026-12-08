# The app uses the Delinea Platform only; the vault connection ships with the build

Status: In progress - built and merged `28b734f2` 2026-12-08 (2.37.95) on the owner's order of 2026-12-08 (`.agents/decisions.md`); not deployed; the owner's dev deploy and check (section 16) are its proof. As built it differs from this text in places - the last entry of section 17.
Date: 2026-12-08. Branch `feat/platform-only` (cut from master `60950a6f`). One slice.
Revised 2026-12-08 after the blind review of `36a05455` (section 17).
Amendment 1, 2026-12-08 (owner): the vault connection is not entered anywhere; it ships with the build in one data
file, `vault-connection.json`. Every section below says what is now built; the earlier design (the values entered and
saved on Admin Settings, as the first two commits of this plan and its first title had it) is superseded - section 17.
Supersedes: `docs/DelineaPlatform-Plan.md` slice 3, in part (section 1). Shelves the unmerged draft
`docs/DeployAppliesVaultSettings-Plan.md` on `plan/deploy-vault-settings`.

## Exec summary

- The app logs in to the Delinea Platform only, and every secret has one box.
- Nothing to enter or remember: the connection details the vault team gave on 2026-11-12 ship inside the app.
- No page can change them. Changing one is a change to that one file and a deploy.
- By your order this puts the Platform's address in one file of the repository: the one exception to "no environment address in a source file".
- Prod is untouched until it is promoted; then it gets the same file and the same IDs.
- Tomorrow: deploy dev; fill the two Directory Read IDs (until then every protection-checked write on dev is refused); check each module's box (one left empty on 2026-11-12 reads "not configured"); test one module.
- Recorded 2026-11-12, unverified on the host: the Platform login is already stored on the server. If it is not, reads refuse and Admin Settings says why.
- Biggest risk: the real Platform answers differently than the code expects; only the dev check shows it. Dev refuses; prod is unaffected.
- Cost: about 8 to 9 hours of building in all, 3 to 4 of them after the core, plus review.
- Approval also covers one merge into the check's branch and one sample-file note, not the deploy.

---

Everything below is for the building and reviewing agents. Line numbers are of `feat/platform-only` at `60950a6f`.
The builder re-reads each file before editing it (Known Failure Class 4).

## 1. Scope, and what this replaces

In scope (C#, pages, docs, tests, and one data file): constraints 1-7, 9-11 of the owner's order of 2026-12-08 as
designed below, with constraint 3 ("the vault connection is entered in the app") replaced by Amendment 1: the
connection ships with the build in `vault-connection.json`, and nobody enters or changes it from a page.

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
field comparer are removed. Log lines that say "Delinea Secret Server" (`:383`, `:510`, `:545`, `:554`, `:555`) are
internal text and are left as they are ("Later", section 15). Comments in the touched methods lose their finding IDs
and history (sprawl rule 1).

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
  stays as a one-line function that returns the name it is given, so its twenty-odd callers and their pins are not
  touched (section 6.3); what it returns is the box's own label or the setting's declared name, which is true on this build.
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

### 3.3 The vault connection ships with the build (Amendment 1)

The owner's order of 2026-12-08: nobody enters the connection and no page can change it ("you can edit the code. the
code then gets deployed. the deployed code then gets checked."). The three values are data shipped with the
application, in ONE tracked file in the web project's root:

`vault-connection.json` - `{ "TokenUrl": "...", "VaultUrl": "...", "CredentialTarget": "..." }`

Its values are this deployment's, as the vault team gave them on 2026-11-12; the repository's record of them is
`docs/history/state-archive.md` (the 2026-11-12 entries). They are not repeated in this plan or in any other file: see
the file.

**The exception to environment neutrality, stated exactly.** Architectural Invariant 7 says no source file names an
environment's address as behaviour. By the owner's order this one data file is the exception, and only this:

- it is the only tracked file that holds the two addresses or the stored login's name, outside `docs/history/` and
  `.agents/` (T27; one existing Pester fixture already uses the same login name as a made-up value - section 13, item 10);
- no `.cs`, `.razor`, script or test holds them: the code names no address, no host and no default, and uses whatever
  the file holds; tests use `example.test` through an injected path or reader;
- no safety argument rests on what the values are: the rules below are checked on whatever the file holds, and a file
  the build cannot use refuses every secret read;
- another installation ships its own file ("Later"); the installer is not changed here and stays environment-neutral
  (Invariant 1).

How it is read:

- New `Services/VaultConnectionSettings.cs`, a singleton registered by type where `VaultSettings` was. Public
  constructor `(IWebHostEnvironment, ILogger<VaultConnectionSettings>)`; one internal constructor for tests that takes
  the file's path or a reader. No constructor takes `IConfiguration`, and constructing it reads nothing.
- `Read()` reads `<content root>/vault-connection.json` - the content root and nowhere else, not the assembly's folder -
  **lazily, at the first secret read, once per process**, never in a constructor or at start-up. Its outcome, a
  `VaultConnection(TokenUrl, VaultUrl, CredentialTarget)` or one refusal sentence (3.5), is kept for the life of the
  process: the file changes only by a deploy, and a deploy restarts the application. `Peek()` gives that outcome when
  the read has been made and "not read yet" otherwise; it never causes the read.
- Rules, on the trimmed values: each address - absolute, `https`, no user name or password in it, no query string, no
  fragment; `CredentialTarget` - not empty. There is no default for any of the three.
- Publishing. The Web SDK is expected to publish a root `.json` as content (ASSUMPTION, section 14). To make it certain,
  `ExchangeAdminWeb.csproj` gets an explicit item, `<Content Update="vault-connection.json"
  CopyToOutputDirectory="PreserveNewest" CopyToPublishDirectory="PreserveNewest" />`, and a test proves the item and the
  file in the built output (T25). The deploy mirrors everything but `appsettings*.json`, `logs` and `config`
  (`deploy.ps1:1145`, `:1499`), so every deploy copies the file, and a deploy restarts the application.
- No database row, no `VaultConnection` module key, no save, no audit row and no administrator mail exist for the
  connection: it cannot change while the application runs.

- This build reads no `Delinea:*` key from configuration anywhere. `appsettings.json` on dev keeps its old `Delinea`
  block; it is ignored.

**Admin Settings shows a read-only vault status**: text on the Protected principals pane, under the two Directory
Read boxes. It has no input and no button, so there is no write control and no click-gate entry. It is drawn only from
what the process already holds in memory (`VaultConnectionSettings.Peek()` and the client's record of its last read,
3.4): opening the page reads no file and no stored credential and sends no request. It claims only what has happened,
and never that the connection works before a read has worked:

- the file not read yet in this process: "Vault: vault-connection.json has not been read yet. It is read at the first
  secret read after the application starts.";
- the file unusable: "Vault: " and the refusal sentence of 3.5;
- the file good: "Vault: <vault address>, stored login '<name>'." and one of: "No secret read has asked the vault yet." /
  "The last secret read worked (<time>)." / "The last secret read failed (<time>): " with "no stored login was found
  under that name for this instance's account." / "the Platform did not accept the stored login, or its answer was not
  a token." / "the vault did not return the secret (the application log has the reason)."

**Who can change the connection.** The token request posts the stored client ID and secret to the token address
(`DelineaService.cs:121-131`, `:515`), and the secret request sends the bearer token to the vault address (`:111-117`).
With the values in a shipped file, redirecting them takes a change to the repository and a deploy - no less than today,
when it takes write access to the instance's `appsettings.json`. No page, and no holder of `AdminSettings`, can do it.
The review's finding H1 (a page that could redirect the vault login) no longer applies; nothing is audited or mailed
for the connection because nothing can change it at run time.

*Audit.* This change adds no audit event. What an existing secret-ID save records (action, category and section names
as they are; one value changes on dev, and why):

| Save | Row today on dev (an old-vault instance) | Row with this build |
|---|---|---|
| Module Config, a secret ID (`ModuleConfig.razor:1584`, `:1677-1691`) | section `ModuleConfig:<module>`; `added`/`removed` hold `DelineaSecretId=<id>` for the first box, `PlatformDelineaSecretId=<id>` for the second | section unchanged; `PlatformDelineaSecretId=<id>` - what the second box's save records today |
| Admin Settings, Directory Read ID (`AdminSettings.razor:2035-2036`, `:2087`) | section `ProtectedPrincipals:DirectoryReadSecretId` | section `ProtectedPrincipals:PlatformDirectoryReadSecretId` - what a Platform instance records today |
| Admin Settings, Graph Directory Read ID (`:2123-2124`, `:2160`) | section `ProtectedPrincipals:GraphDirectoryReadSecretId` | section `ProtectedPrincipals:PlatformGraphDirectoryReadSecretId` - the same |

The two Admin Settings sections are kept as "the key that was written", which is the existing, tested rule
(`ExchangeAdminWeb.Tests/AdminSettingsSecretAuditKeyTests.cs:8-11`, `:32-34`: the rows "used to name the old vault's key
whichever was written"). Keeping the plain section name on this build would record a change to a row this build never
writes and prod's build reads - a wrong record. No new value is invented: both are sections a Platform instance already
writes. A reader that filters on the plain section names sees prod's rows only; README says so.

No new control of any kind is added to the page, so `ClickGateRegistry` needs no entry (`AdminSettings.razor` is also on
its not-started list, `ExchangeAdminWeb.Tests/ClickGateRegistry.cs:79`); the builder confirms by the registry's tests
staying green.

### 3.4 The vault client: nothing at construction, the file at first use

- `DelineaService`'s constructor keeps only its dependencies and `httpClientFactory.CreateClient()`. It reads no
  setting and no stored credential, and cannot throw for a missing or invalid setting.
- Public constructor: `(IHttpClientFactory, VaultConnectionSettings, ILogger<DelineaService>, ExtendedLogService, OperationTraceService)`.
  One internal constructor for tests: the same with `Func<VaultConnectionRead>` in place of the settings and a
  `Func<string, (string?, string?)>` credential reader. The two `IConfiguration` constructors (`:64-74`) are deleted.
- The stored client ID and secret, the token and its expiry, the token lock and the kept credentials (`:17-21`, `:44`)
  stay the client's own, as today. There is one connection for the life of the process, so nothing is swapped and no
  session object is needed.
- Each `GetSecretFieldsAsync` / `GetCredentialsBySecretIdAsync` starts by calling `Read()` - the first call in the process
  reads the file, every later one gets the kept outcome - **before** the kept-credential lookup (`:274`) and before any
  credential-store read. On a refusal the sentence is logged (error log, extended log, the existing trace step with
  `reason`) and the read returns null, as every failed read does today (`:199-200`, `:282-286`); the credential store
  is not touched and no request is sent.
- The stored login is read from the credential store under the file's name at the first read that needs it, and not
  before (today it is read in the constructor, `:95`).
- `Invalidate(secretId)` (`:430-437`) is unchanged. `Endpoints` (`:101-102`) is deleted.
- The client records the outcome of its last read that asked the vault: when, and worked or failed with one of three
  reasons - no stored login under the name (the two returns at `:197-200`, `:279-286`); the login was not accepted or
  the answer was not a token (the throws at `:482`, `:545`); the secret was not returned (every other null). A
  kept-credential answer does not change it. `DelineaService.LastRead()` gives the vault status that record, or "none
  yet". It is in memory only and holds a time and a reason; never a secret or a token.

### 3.5 Fail closed

The refusal sentences, constants on `VaultConnectionSettings` (tests pin them):

- "vault-connection.json was not found in the application's folder, so no secret is read. It ships with the build: deploy again."
- "vault-connection.json could not be read (<error type>), so no secret is read."
- "vault-connection.json is not valid JSON, so no secret is read."
- "vault-connection.json: TokenUrl is missing, so no secret is read."
- "vault-connection.json: TokenUrl must be an absolute https address with no user name, password, query or fragment in it, so no secret is read."
- "vault-connection.json: VaultUrl is missing, so no secret is read."
- "vault-connection.json: VaultUrl must be an absolute https address with no user name, password, query or fragment in it, so no secret is read."
- "vault-connection.json: CredentialTarget is missing, so no secret is read."

Each names the file and what is wrong with it, and quotes no value from it.

Nothing falls back: not to `appsettings.json` (no `Delinea:*` read exists), not to an old key (the resolver reads the
Platform key only), not to the old vault (its code is gone), not to a default credential name, not to a kept secret
(the file is read before anything is kept). A refusal is a returned null and never an exception: the application
still starts and every page still opens (the page-load check depends on it, section 9).

Where the sentence is seen: the application log, the extended log, the operation trace, and Admin Settings' vault status.
A module's own page keeps its present wording ("... Delinea returned no credential for it (the application log has its
reason)"). See section 13, item 2.

## 4. No lock-out

Proof from the code that an administrator can open Admin Settings, and save what it holds, with the connection file
missing or unusable, or the vault down:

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
   criterion 5 holds it. The page's other injected services follow from the same change or need nothing:
   `DirectoryObjectVerifier` (`AdminSettings.razor:20`) is built by a factory from `ProtectedPrincipalService`
   (`Program.cs:374-383`), and `ADDirectorySearchService(ILogger)` (`Services/ADDirectorySearchService.cs:50`) takes only a logger.
5. **Load.** `OnInitializedAsync` (`AdminSettings.razor:793-812`) calls `AuthorizeAsync`, `Enablement.IsStoreCorrupt()`,
   `Enablement.GetAllEnablement()`, `ExtendedLog.CurrentLevel` and `LoadProtectedPrincipals()` (`:1025-1062`:
   `TryGetDirectoryReadSecret`, `LoadEffectiveConfig`, `LoadRulesForEditing`, `ReadVerifyLast`) - all configuration-database
   reads. `ProtectedPrincipalService` touches the vault client only in `WithDirectoryReadCredentialAsync` (`:343`, `:355`),
   which the directory lookups call, not the load. The vault status is drawn from what the process holds in memory
   (3.3): the page's load reads no file and no stored credential and sends no request.
6. **Save.** This change adds no save. The page's own saves - for example the log level - ask
   `WritePermission ... .Requiring("AdminSettings", ...)`, `AskOperatorAsync()` and
   `AuthorizationRecheck.SendOnPoolAsync(authority, ...)` with `TargetProtection.NotAPrincipal(...)`
   (`AdminSettings.razor:974-994`); `WritePermission` and `AuthorizationRecheck` are in `Services/AuthorizationRecheck.cs`,
   which names neither `Delinea` nor `ModuleCredentialService`. Saving the two Directory Read IDs is a
   `module_config` write (`ProtectedPrincipalService.cs:2264-2268`, `:2304-2308`) and asks the vault nothing.

What does need a secret on that page and so refuses while the vault cannot be read: adding or verifying a protected
entry against the directory (the Protected principals tab's Add and Verify). They fail closed with their own message
and are not on the path to opening the page or to filling the two Directory Read boxes.

## 5. The shared database

Every key this build writes (all in `module_config`; no other table gains a kind of row):

| Row | Written by | New with this build? |
|---|---|---|
| `<module>` / `PlatformDelineaSecretId`, `PlatformGraphDelineaSecretId` | Module Config, the one box | No - the second box wrote the same rows since 2026-11-12 |
| `ProtectedPrincipals` / `PlatformDirectoryReadSecretId`, `PlatformGraphDirectoryReadSecretId` | Admin Settings, Protected principals | No - a Platform instance wrote the same rows |
| every non-secret module setting, enablement, access, protection rules, log level | as today | No |

This build writes **no row at all for the vault connection** (Amendment 1): there is no `VaultConnection` module key,
and the connection is not in the database. So this build adds no kind of row the shared database did not already hold.

This build no longer writes `<module>` / `DelineaSecretId`, `<module>` / `GraphDelineaSecretId`,
`ProtectedPrincipals` / `DirectoryReadSecretId` or `GraphDirectoryReadSecretId`, and no longer deletes any key (3.2).

Why a build that reads only the old keys and its own `appsettings.json` is unaffected (it cannot be verified which
build prod runs; the argument is from the names and the one query):

- A module's values are read with `SELECT config_key, config_value FROM module_config WHERE module_id = $id`
  (`ModuleConfigRepository.cs:411`) and looked up by exact key. A build that asks for `DelineaSecretId` never sees
  `PlatformDelineaSecretId`.
- The old rows are never written by this build, so their values and `updated_at` do not move (test T11).
- A write here advances the store's change token, as every save does today; the other instance's caching readers
  re-read their own rows and find them unchanged.
- That build takes its vault address, login and credential name from its own file, which this change does not touch.

ASSUMPTION: prod's build reads module settings by module and exact key as `ModuleConfigRepository.cs:411` does now.

The day prod is promoted to this build (not part of this change): the promotion copies the dev build, so prod gets
the same `vault-connection.json` with it, and it reads the same Platform IDs from the shared database. There is
nothing to enter and nothing to edit on the server. Prod and dev then use the same vault connection and the same
stored-login name, so the Platform login must be stored under that name for prod's account too. From that day the old
keys and prod's `Delinea` block are unused; removing them is a later, separate decision.

The owner's "clear separation" holds until the promotion and ends with it: an ID changed on dev's Module Config is
then prod's ID, and both instances run on one connection file. The file is part of the build, so dev and prod cannot
differ in it while they run the same build; if they ever must, that is a design change ("Later", section 15).

## 6. Help, messages, README, docs

Notes are at most three short sentences and under 350 characters; field help is one sentence.

### 6.1 Module Config

| Place | Now | New |
|---|---|---|
| `ModuleConfig.razor:422-426` notice | "**Delinea Secret Server:** Enter the Secret ID for this module's credentials. For Graph modules, use the "ADI - Azure App Registration" template (fields: Tenant ID, Application ID, Client Secret). For AD modules, use a template with Username, Password, and Domain fields." | "**Delinea Platform:** enter the ID of the secret that holds this module's credentials. A Graph secret needs Tenant ID, Application ID and Client Secret; an AD secret needs Username, Password and Domain. The vault connection ships with the application (README, Delinea Platform)." |
| Second box, every module (`ModuleCatalog.cs:53-57`) | label "<label> (Delinea Platform)", help "Used in place of the ID above only while this instance is on the Delinea Platform; this field will be removed after the cutover." | gone |
| Field help, 27 fields (`ModuleCatalog.cs:221, 243, 276, 299, 328, 348, 369, 417, 437, 457, 477, 497, 522, 553, 576, 609, 630, 631, 667, 693, 714, 743-745, 795, 837, 872, 894, 926`) | "Secret Server ID ..." / "Secret Server secret ..." | "Delinea secret ID ..." / "Delinea secret ..." - those two words only; the rest of each sentence stays |
| DHCP module description (`ModuleCatalog.cs:701`) | "... with Enterprise Admin credentials from Secret Server." | "... from Delinea." |

Labels are unchanged ("On-Prem Exchange Delinea Secret ID", "Graph App Delinea Secret ID", ...). The new notice also drops
an environment's template name from shipped text (Invariant 7).

### 6.2 Admin Settings

| Place | Now | New |
|---|---|---|
| Vault status, under the two Directory Read boxes | (new, read-only) | the texts of 3.3; never says the connection works before a read has worked; no box, no button |
| Vault status, hover tip | (new) | "The vault connection ships with the application in vault-connection.json and cannot be changed here." |
| Note beside the two boxes (`:392-398`, `:773-774`) | "This instance is on the Delinea Platform, so these two IDs are its Platform ones, kept apart from the Secret Server IDs an instance on the old vault uses." | gone |
| Fallback caption (`:369-372`, `:784-786`) | "...; the configured fallback applies: Secret ID {id} (Security:ProtectedPrincipalDirectoryReadSecretId in appsettings.json)." | gone |
| `GraphSecretHelpText` (`:768-770`) | "Secret Server secret (Tenant ID, ...) of an Entra app ..." | "Delinea secret (Tenant ID, ...) of an Entra app ..." - rest unchanged, so `AdminSettingsGraphSecretTests.cs:127-135` still holds |
| Refusals `:1805`, `:1834` | "... must be the ID of a secret in Secret Server - a whole number ..." | "... must be the ID of a secret in Delinea - a whole number ..." |

The two labels, the Directory Read placeholder and its help sentence (`:353`, `:361`, `:368`, `:376`) are unchanged; they
are pinned (`SelfGrantDocumentationTests.cs:53-66`, `AdminSettingsGraphSecretTests.cs:121-122`).

### 6.3 Messages that name a secret-ID field

`SecretIdFieldName` returns the name it is given (3.2), so each message names the plain field and no call site is
edited. On a Platform instance today each of these says the counterpart (`PlatformDelineaSecretId`, or the label with
" (Delinea Platform)"); new is the plain name, which is what dev shows today. The sites, for the reviewer:

- `Services/ModuleCredentialService.cs:47`, `:82`; `Services/GraphClientFactory.cs:52`, `:71`, `:77`; `Services/CloudSignInService.cs:164`;
  `IntuneDeviceService.cs:48`, `M365GroupManagementService.cs:45`, `NamedLocationsService.cs:25`, `RiskyUsersService.cs:47`,
  `ServiceHealthService.cs:47`; `DhcpAuthorizationService.cs:22`; `EmergencyDisableService.cs:3721`, `:3725`;
  `ADAttributeEditorService.cs:1061`; `LicensingUpdatesService.cs:144`; `MessageTraceService.cs:549`;
  `DefenderEndpointDeviceService.cs:360`; `CloudPasswordResetService.cs:310`; `GroupManagementService.cs:125`;
  `SelfServiceGroups/SelfServiceGroupService.cs:919`; `ConferenceRoomService.cs:3962`; `OutOfOfficeService.cs:225`.
  Example: "DHCP module not configured. Set PlatformDelineaSecretId in Module Config." becomes "... Set DelineaSecretId in Module Config."

Messages an operator is shown that name the old vault are false on this build and say "Delinea":
`GraphClientFactory.cs:54` ("... from Secret Server." -> "... from Delinea."), `:57` ("... incomplete in Secret Server." ->
"... incomplete in Delinea."); `DefenderEndpointDeviceService.cs:365`, `:373`, `:1937`; `GraphOnPremisesSidSource.cs:434`
(the reason it returns). `DelineaService.TokenResponseNotReadable` (`:458-459`) ends "Check TokenUrl in
vault-connection.json." Their pins change with them (section 7). Log-only lines and comments that say "Secret Server" are not
swept in this slice; they are listed in "Later".

### 6.4 README

- `README.md:3486-3544` (`### Delinea Secret Server` and `#### Delinea Platform login (temporary, during the vault cutover)`)
  become one section, `### Delinea Platform`: the app logs in to the Platform only; the connection is the
  `vault-connection.json` shipped with the application, its three members and their rules, that it is read once at the
  first secret read and that changing a value is a change to the file and a deploy; the stored credential (the entry
  the name points at, created as now - `:3537` step 1); one box per secret and the stored key names with the reason (the
  shared database and an older build); what a read does while the file is missing or a value is wrong; the secret field
  requirements (kept from the present section); slug matching (kept from `:3533`); a fresh install (section 7); and that
  the set-up scripts still take `-DelineaUrl`, `-DelineaPlatformTokenUrl` and a credential-name parameter and write a
  `Delinea` block this build does not read. README names the file and its members and never the three values.
- This text is already written on `feat/platform-only-docs` (commits `2a7de3c0`, `e79bc14d`, `4967d8bd` and the three
  before them); step 6 brings it into the slice and checks it against the build. One state is missing there and is
  added: before the first secret read the vault status says the file has not been read yet (3.3).
- Removed because false: `:3508`, `:3510-3522` (the json block and its table), `:3524-3531`, `:3533` first sentence,
  `:3535-3542` ("To switch an instance", "To go back" - also against the 2026-12-08 ruling), `:3544`.
- The new section also says: that nobody can change the connection from a page; that the Platform client ID and
  secret must already be stored in Windows Credential Manager for the instance's account under the name the file
  gives; what Admin Settings' read-only vault status says and when; and which section a secret-ID save's audit row
  carries (the table of 3.3).
- Scattered: `:377-379` (the fallback, and "read from its Platform counterpart") rewritten; `:464`, `:1049`, `:2489`,
  `:2899` "Secret Server" -> "Delinea" / "Delinea Platform". `:2489` is inside the slice `SelfGrantDocumentationTests.cs:15-49`
  reads; only that phrase changes and the pinned sentences around it stay verbatim.

### 6.5 Other docs

- `docs/AdminModuleSpec.md:190` (the counterpart paragraph) and `:205` (`Delinea:CredentialTarget`, `Delinea_Client`)
  rewritten, because both become false; its version header set to the new version.
- `docs/AdminModuleDeveloperGuide.md:603-611` rewritten (no counterpart; `SecretIdFieldName` returns the name it is given).
- Not changed in this slice, and listed in "Later": the words "Secret Server" elsewhere in those two documents, and
  `docs/ProjectConstitution.md:43-46` ("Delinea Secret Server is the only backend implemented today"), which this build
  makes out of date. The Constitution is the owner's to change; the drift is recorded for him, not edited.
- `appsettings.json.sample:76` `_DelineaPlatformNote` becomes: "This build does not read the Delinea block: the vault
  connection is the vault-connection.json shipped with the application. The set-up scripts still write the block, with
  PlatformTokenUrl when asked, until they are updated." That one note is the file's only change. The `Delinea` block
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
  (`:623-626`, `:647-651`); the prompt `:882`; the closing steps (`:1412`) do not mention the connection file; it neither writes nor asks for a
  `vault-connection.json`, so an installation elsewhere would run on the file in the build it was given; the seed
  `config\module-config-ProtectedPrincipals.json` (`:1175-1178`) carries the old key `DirectoryReadSecretId` with an empty value.
- `tools/test-delinea.ps1`: "Two logins, chosen the way the app chooses" (`:6`), the Secret Server description and example
  (`:8-9`, `:21`), `:30`, the defaults `-GrantType "password"` (`:34`) and `-SecretId 31` (`:35`), the Secret Server branch
  (`:85-88`, `:115-127`). Its Platform branch stays correct and is what README points to.
- `tools/deploy-pipeline.ps1`: nothing.

A fresh install with this build: the connection comes with the build, so there is nothing to enter for it. An
installation with a different vault puts its own three values in `vault-connection.json` before it builds ("Later":
the scripts do not help with that yet). Run the installer or `deploy.ps1` as now (`deploy.ps1` still wants
`-DelineaUrl`; any https address satisfies it and the app ignores it), store the Platform login in Windows Credential
Manager under the name the file gives, and enter each secret ID in its one box. Neither script writes a vault value or
a secret ID.

Pinned text this slice could break, and what keeps the gates green:

- **Pester:** every Delinea test is in `tests/ps/DeployInvariants.Tests.ps1` (`:3354-3600`) and reads the scripts or the
  sample only. None reads README, `VaultSettings.cs`, `DelineaService.cs` or `Program.cs`. With the scripts untouched and
  the sample edited as in 6.5, all stay green. The databases tripwire (`:2238-2250`) matches `Path.Combine(... "config", "<x>.db")`
  in C#; this slice adds no database file.
- **xUnit that reads README:** `SelfGrantDocumentationTests.cs:15-66` (6.2, 6.4 keep its strings); `CircuitRevalidationTests.cs:3206`,
  `PermissionCsvRowsByLocationTests.cs:1354-1356` (slices `README.md:471-654` by two headings, which do not move),
  `SettingsStoreTextTests.cs:263-269` - none touches Delinea wording.
- **xUnit that pins source or message text this slice changes** (each is rewritten or deleted in section 8):
  `DelineaPlatformTests.cs` (`:348`, `:365`, `:380`, `:404-437`, `:625-641`, `:742-745`), `SecretIdFieldNameTests.cs` (its Platform rows and cases),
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
- Deleted with their subject: the Platform rows and cases of `SecretIdFieldNameTests.cs` (the file stays, on the plain
  names), `GraphSecretKeyMigrationTests.cs`, the old-vault and start-up
  cases of `DelineaPlatformTests.cs` (the file is renamed `DelineaVaultClientTests.cs` and keeps the Platform cases), the
  remap case at `ModuleConfigServiceTests.cs:214`, the fallback cases (`ProtectedPrincipalServiceTests.cs:745-799`,
  `SettingsConnectionAndSecretSaveTests.cs:35` and its uses), `SettingsPageHarness`'s `platform` parameter.

New tests, each with the mutation that must make it fail (prove each: apply the mutation, see it fail, restore):

| # | Test | Mutation |
|---|---|---|
| T1 | Every constructor the client has reads nothing and cannot throw: (a) the internal one, given a settings reader that throws and a credential reader that throws, constructs without a throw and calls neither; (b) the public one, over a `VaultConnectionSettings` whose `Read()` throws, constructs without a throw; (c) source: `DelineaService.cs` names `ReadCredential` exactly once, as a method group the public constructor hands on, and never calls it | read the connection, or load the credential, in either constructor |
| T2 | Theory - the connection refused for each reason of 3.5: the client's read returns null, logs the exact sentence, calls the credential reader zero times and sends zero requests | default the name to `Delinea_Client`; validate after loading the credential |
| T3-T6 | Removed by Amendment 1: they tested a connection that changes while the application runs (a save, the session swap). It cannot change now. The numbers are not reused | - |
| T7 | The requests are the Platform's: the four token fields, the client ID exactly as stored, `Accept: application/json`, `/api/v2/secrets/` | restore the `sdk-client-` prefix or the v1 path |
| T8 | No tracked non-test `.cs` or `.razor` reads a `Delinea` configuration key in any form: no `"Delinea:`, no `GetSection("Delinea`, `GetRequiredSection("Delinea`, `GetValue<...>("Delinea` or `Bind("Delinea`, and no indexer `["Delinea"]` (the bare string `"Delinea"` as a trace or log category is not a configuration read and is allowed). Nor does any contain `PlatformCutover`, `UsesPlatformVault`, `(Delinea Platform)`, `sdk-client-`, `api/v1/secrets` or the word `VaultSettings`; `Services/VaultSettings.cs` does not exist | restore any one; read the section with `GetSection("Delinea")` |
| T9 | Every catalog module: no field keyed `DelineaSecretId` / `GraphDelineaSecretId`, none labelled "(Delinea Platform)", and one field keyed with the Platform key, carrying the declared label, for each secret ID the descriptor declares | add the field as well as re-keying it; or stop re-keying |
| T10 | The resolver reads the Platform key only: old key set and Platform key empty gives no ID | fall back to the plain key |
| T11 | Saving a module's one box and the two Admin Settings IDs leaves the old-key rows' values and `updated_at` as they were (the read at `SettingsConnectionAndSecretSaveTests.cs:276` is the model) | write the plain key |
| T12 | No non-test source calls `RemapKey(` or `MigrateGraphSecretKeys`; `ModuleConfigRepository.cs` has exactly one `DELETE FROM module_config` | restore the remap |
| T13 | `VaultConnectionSettings.Read()` rules theory, over an injected reader with `example.test` values: valid; each member missing; `http`; relative; user name or password, query or fragment in either address; surrounding spaces trimmed - the exact sentences | drop one rule |
| T14 | Removed by Amendment 1 (there is no save) | - |
| T15 | Through `SettingsPageHarness`, which builds the client with the internal constructor, a settings reader that counts its calls and a credential reader that throws (the public constructor is T1 and T21). The Admin Settings page loads with no connection file and an HTTP stand-in that throws: the vault status says the file has not been read yet; the file reader and the credential reader were called zero times and no request was sent; the status holds no input and no button | have the page's load read the file or a secret; make the client's constructor throw when the file is missing |
| T16-T18 | Removed by Amendment 1 (there is no save to validate, refuse or re-authorise) | - |
| T19 | Help: the Module Config notice is at most three sentences and under 350 characters; `Components/Pages/ModuleConfig.razor`, `Components/Pages/AdminSettings.razor` and `Modules/ModuleCatalog.cs` - the two pages the owner opens and the help they show - do not contain "Secret Server" | restore one "Secret Server" there |
| T20 | Reflection: no constructor of `DelineaService` or of `VaultConnectionSettings`, public or not, has an `IConfiguration` parameter | add one |
| T21 | The container: `Program.cs` registers both by type (`AddSingleton<VaultConnectionSettings>()`, `AddSingleton<DelineaService>()`), not through a factory; a provider with the app's registrations for them, over a content root that holds no connection file, resolves `VaultConnectionSettings`, `DelineaService` and `ProtectedPrincipalService` without a throw (the model is `DelineaPlatformTests.cs:625-641`) | register the client through a factory that reads the file; throw in a constructor when the file is missing |
| T22 | Removed by Amendment 1 (there is no save and so no mail) | - |
| T23 | Status: before any secret read it says the file has not been read yet; after a read with the file missing it gives the file's sentence; with a good file and no stored login it names the name and says none was found; after a read that worked it says so, with the vault address and the name | read the file in order to draw the status; say the connection works from the file alone |
| T24 | The tracked file: `vault-connection.json` in the repository's root parses as JSON, holds the three members and passes the rules of 3.3 - asserted by rule, never by value; the test holds no address and no name | put `http://` or a user name in one of the file's addresses; remove a member |
| T25 | Published: `ExchangeAdminWeb.csproj` carries the explicit content item for the file with both copy settings, and the file is in the built output beside the application (the test run's own folder) | remove the item; set a copy setting to `Never` |
| T26 | File missing, unreadable (a reader that throws), not JSON, a member missing, each invalid: constructing `VaultConnectionSettings` and the client does not throw and reads nothing; the first secret read returns null, logs the sentence naming the file and the fault, calls the credential reader zero times and sends zero requests; the reader is called once however many reads follow, whether it gave a connection or a refusal | read the file in a constructor; fall back to a default name or to `appsettings.json`; read the file on every call |
| T27 | The values are nowhere else: the test takes the three values from the file and searches every tracked file outside `docs/history/` and `.agents/`. Neither address is in any other file. The login name is in no other file but the two fixture lines of `tests/ps/DeployInvariants.Tests.ps1` (`:3508`, `:3512`), counted. The test itself holds none of the three | write an address into a `.cs` default, a test or a doc; add a third use of the name |

What tests cannot prove: that the file's values are the right ones (no test asserts them), that the real Platform
accepts the login and answers in the shape the parser expects, and that the Platform login is stored on the server
under the name the file gives. The owner's dev check is the proof (section 16).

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
3. Close the credential store another way, since the name now comes from a file in the content root. The check starts
   the application with a content root of its own that is new and empty (proof 0b), so `vault-connection.json` is
   absent there, the settings refuse, and the client returns before `ReadCredential`. Make that explicit: the proof
   that the run's folders are its own refuses to start if `<content root>/vault-connection.json` exists. Reclassify the
   store rows as closed by 0b with that clause, with the evidence: the name is read from that file at the first secret
   read; the run's content root holds no such file; the client refuses before `ReadCredential`. Replace
   `StagesTests.cs:130-148` with a must-fail test of the new clause. The application reads the file from the content
   root only - never from the folder the assembly is in, where the build also places a copy (3.3) - and the builder
   states in the hand-back that nothing built reads the file or the credential store at start-up or on a page's opening path.
4. `CallSiteTable.cs:132` count 1; `KnownRegistrations.cs` as above; `docs/PageLoadCheck-Plan.md:192` and `:345` on that branch corrected.
5. Run the check's unit tests and then the check on `plc-platform-only`.

This closure rests on acceptance criteria 4 and 5 (settings before the credential store; no default name; a refusal is a
null, not an exception): the store has no tripwire behind it, and Named Locations and Service Health ask for a Graph
client while loading. T1, T20 and T21 are what hold those two criteria on the application's side before the check runs.

The vault status adds nothing to the check's lists: it reads memory only. NOT VERIFIED: whether the check counts a
file read (`System.IO.File`) as an outside call site; if it does, the one read in `VaultConnectionSettings` needs a row,
closed by the same clause. The builder reads `Outbound.cs` on the check's branch before step 9.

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
4. No `Delinea:*` key is read from configuration. The connection is read from `vault-connection.json` in the content
   root - lazily, at the first secret read, once per process, before the kept-credential lookup and before the
   credential store; no value has a default (T2, T8, T26).
5. Every constructor of the vault client and of the connection-settings type reads nothing - no file, no stored login -
   and cannot throw; neither takes `IConfiguration`; both are registered by type (T1, T15, T20, T21, T26).
6. Nothing reads the file or the credential store at start-up or on a page's opening path: the application starts and
   every page opens with the file missing (T15, T21, T26; criterion 14).
7. File missing, unreadable or not JSON, a value missing or invalid: every secret read returns no secret and logs one
   sentence that names the file and what is wrong with it; nothing falls back - not to `appsettings.json`, an old key,
   a default name or a kept secret (T2, T13, T26).
8. Admin Settings opens with the file missing and the vault unreachable, and shows a read-only vault status that holds
   no control (T15).
9. No database row, save, audit event or mail exists for the connection: this build writes no `VaultConnection` module
   key. No existing action, category or section name changes; a secret-ID save's row names the key that was written,
   as the table of 3.3 states (T11; `AdminSettingsSecretAuditKeyTests` on the Platform keys).
10. Every text an operator is shown that would be false on this build is corrected: the boxes, the Module Config notice
    and help, Admin Settings, the messages that name a field or the old vault, README's Delinea section, the two
    developer-doc paragraphs; notes within the limit (T19; section 6 checked line by line by the reviewer).
11. No script and no Pester test is changed; `appsettings.json.sample` changes only as in 6.5.
12. Base version `2.37.95`; no module version moved.
13. Gates: `dotnet build ExchangeAdminWeb.slnx -c Release`, `dotnet test ExchangeAdminWeb.slnx`,
    `dotnet format ExchangeAdminWeb.slnx --verify-no-changes --no-restore`, `git diff --check HEAD`,
    `Invoke-Pester tests/ps` (unchanged tests, run to show the sample edit holds) all pass.
14. On `plc-platform-only` the page-load check's unit tests and the check pass with the updates of section 9.
15. The tracked `vault-connection.json` parses and passes the rules - asserted by rule, never by value - and is in the
    publish output (T24, T25).
16. The vault status never says the connection works before a read has worked: it shows the file's state as the
    process knows it and the last read, and names a stored login that was not found (T23).
17. The two addresses and the login name are in no tracked file but `vault-connection.json`, outside `docs/history/`
    and `.agents/` (the one counted Pester fixture excepted, section 13, item 10); no `.cs`, `.razor` or script names
    an address, a host or a default (T27, T8).

## 12. Build order and estimate

Commits in this order, one concern each. Hours are estimates from reading, not measurements.

1. `vault-connection.json` in the web project's root, with this deployment's three values taken from the record named
   in 3.3; the explicit content item in `ExchangeAdminWeb.csproj`; `Services/VaultConnectionSettings.cs` (the lazy
   once-per-process read, `Peek`, the rules, the eight sentences); T13, T24-T27 and its half of T20. (0.75 h)
2. `Services/DelineaService.cs`: the two constructors of 3.4, the read of the connection before anything else, the
   last-read record, Platform requests only. Delete `Services/VaultSettings.cs` and `Program.cs:233-248`; register
   `VaultConnectionSettings` by type. Add `TestVault` to the tests project; change the 76 `new DelineaService(` call
   sites and the 11 files that expect old-vault addresses; rewrite `DelineaPlatformTests.cs` as `DelineaVaultClientTests.cs`.
   T1, T2, T7, T20, T21; the sentinel at `GlobalProgressWiringTests.cs:59`. The suite builds and passes again here. (2 to 2.5 h)
3. One box: the catalog's re-keying rule; `ModuleConfigService` (`SecretIdKey` always the Platform key, `SecretIdFieldName`
   returning its argument, `UsesPlatformVault` gone); `ProtectedPrincipalService` (the fallback and
   `FallbackInEffect` removed); the start-up remap, `MigrateGraphSecretKeys` and `RemapKey` removed; the tripwire's
   allowance removed; stored keys renamed in the tests that seed them; the Platform rows of `SecretIdFieldNameTests.cs`
   and the `platform` parameter of `SettingsPageHarness` removed; T9-T12. (1.5 to 2 h)
4. `Components/Pages/AdminSettings.razor`: the read-only vault status (no tab, no box, no button, no save); the
   Platform note and the fallback caption removed; T15, T23. (0.5 h)
5. Wording an operator sees: the Module Config notice; the help lines and the DHCP description in the catalog (6.1); the
   Admin Settings texts (6.2); the messages of 6.3 that name the old vault, with their pins; T19, T8. (0.75 h)
6. README (6.4); the two developer-doc paragraphs and the sample's note (6.5): already written on
   `feat/platform-only-docs`; brought into the slice, the "not read yet" state added, checked against the build. (0.25 h)
7. Version `2.37.95`; the record (`.agents/state.md`, the token log, `docs/DelineaPlatform-Plan.md`'s status line, this
   plan's status); `docs/DelineaPlatform-Plan.md:102` reworded so it no longer holds the login name (T27). (0.25 h)
8. Every gate of criterion 13; each new test proved by its mutation; then the blind review (the cross-family harness,
   `codereview`), with the narrow second pass the guidance asks for on a range that touches the vault. (1 h before the review)
9. Section 9 on `plc-platform-only`. (1 h)

**Estimate after Amendment 1: steps 1-3 (the core) 4.25 to 5.25 hours; what remains after them - steps 4 to 8 - about
2.75 hours, and step 9 one more: 3 to 4 hours. In all about 8 to 9 hours of agent work** (it was 9 to 11 with the
save, its audit and its mail). The brief's "one agent in about four hours" still does not hold; the test suite's 76
construction sites and 58 seeded-key files are most of the difference, and the amendment does not shrink them.

What else could be cut without losing correctness, if the day runs out (each named with what it costs):

- the last-read record (`LastRead`, half of T23, about a quarter of an hour): the status would show only the file's
  state, why a read failed would stay in the log, and the Exec summary's "Admin Settings says why" would be untrue and must be reworded;
- the catalog's help lines and the DHCP description (a quarter of an hour): Module Config would still say "Secret Server ID" tomorrow.

Not separable: 3.1 to 3.5 otherwise, the removal of the fallback and of the remap, T1, T2, T7-T13, T15, T19-T21 and
T24-T27, the Module Config notice, the Admin Settings texts, README's section.

## 13. Where the code disagrees with the brief

1. **"The old keys are never ... renamed or deleted by this build."** Today's code does both at every start:
   `Program.cs:487-492` -> `ModuleConfigService.MigrateGraphSecretKeys` (`:335-374`) -> `RemapKey`
   (`ModuleConfigRepository.cs:212`, `:247`), moving a `DelineaSecretId` stranded on a Graph-only module to
   `GraphDelineaSecretId` and deleting the old row. It has been a no-op on a database it already repaired, but the
   statement is only true if it goes. The plan removes it (3.2).
2. **"Every secret read refuses with a message that names the Admin Settings field."** The client returns null for every
   failure and thirty-odd callers word their own refusal; the finer reason has always stayed in the log
   (`ModuleCredentialService.cs:58-59`: "carrying them out would change a service every module uses"). The plan puts the
   sentence (which now names the file, 3.5) in the log, the extended log, the trace and Admin Settings' vault status, and leaves each module's wording.
   An exception instead of a null would break pages that ask for a client while loading (section 9). Carrying the reason
   to each module's page is in "Later".
3. **"The two Directory Read Credential IDs ... carry over untouched."** They carry over if they were entered, but those
   two could only be entered from an instance already on the Platform (`README.md:3530`, `:3538`: "after step 3"), and dev
   was not switched. INFERENCE, not verified: they are probably empty, and the owner enters them tomorrow.
4. **Lock-out.** As the code stands an instance with no vault address cannot build Admin Settings (section 4, item 4).
   The design removes that; no other step of the path needs a secret.
5. **A new write control needs a `ClickGateRegistry` entry.** No new write control is added, and the page is on the
   registry's not-started list (3.3).
6. **`appsettings.json.sample`** is edited (one note) although the scripts are not: its note is false on this
   build and the one Pester test on it still holds (6.5).
7. **"One slice, buildable by one agent in about four hours."** It is about 8 to 9 hours of agent work (section 12).
8. **"The vault connection is entered in the app" (the brief's constraint 3) is withdrawn by the owner** (Amendment 1):
   the values ship in `vault-connection.json`. The question of who may redirect the vault login from a page (H1) went with it.
9. **Environment neutrality.** Invariant 7 forbids an environment's address in a source file. The owner ordered one
   exception, stated in 3.3: one data file, no code, checked by T27. Guidance text is not edited by this plan; the
   supervisor records the exception where the invariant lives.
10. **"No file may contain these values" meets "no Pester change".** The login name the file holds is already in two
   tracked places: a Pester fixture, as a made-up value (`tests/ps/DeployInvariants.Tests.ps1:3508`, `:3512`), and
   `docs/DelineaPlatform-Plan.md:102`. The plan's reading: the doc line is reworded in step 7; the Pester fixture is
   left (no Pester change in this slice) and T27 allows exactly those two lines, counted. Neither address is anywhere
   but the history record. The supervisor may rule otherwise (change the fixture's made-up name in the scripts' follow-up).

## 14. Assumptions, and what was not verified

- Nothing was built, run or tested in writing this plan; every claim is from reading.
- ASSUMPTION: prod's build reads module settings by module and exact key (section 5). Which build prod runs was not checked.
- NOT VERIFIED: what the shared database holds - whether the Platform IDs of 2026-11-12 are all present, and whether the
  two Directory Read IDs are (section 13, item 3).
- NOT VERIFIED: that the Platform client ID and secret are stored in Windows Credential Manager for dev's account
  under the name the file gives. If they are not, reads refuse with "Delinea credentials not found in Credential
  Manager (target: ...)" in the log and the vault status says no stored login was found; storing them is a one-time
  action on the server that this change cannot make.
- The Exec summary's "recorded 2026-11-12, unverified on the host" and the three values themselves are the
  repository's record (`docs/history/state-archive.md`, the 2026-11-12 entries, as Amendment 1 cites it). This plan's
  author did not open that record and has not seen the values checked against the vault team's own document; the
  builder copies them from the record, and T24 checks their form only.
- ASSUMPTION: the Web SDK publishes a `.json` in the project's root as content by default. The explicit item of 3.3
  and T25 make the outcome certain either way; the builder confirms which it is and says so.
- NOT VERIFIED: whether any existing tripwire lists the files allowed in the project's root or scans tracked files for
  an environment's names, which the new file would trip. A search of the tests for the three values found only the
  Pester fixture of section 13, item 10.
- NOT VERIFIED: the Platform login and the v2 answer against the real Platform (slice 2 was never run on dev).
- NOT VERIFIED line by line: the page-text tests `ModuleCatalogTests.cs:760-866`, `SettingsModuleMoveTests.cs:848-1260`,
  `SettingsSaveAuditTests.cs:714, 892`; the one subscriber of `ModuleConfigService.ConfigSaved` (`PermissionValidator.cs:104`)
  for how it takes an unknown module key; `KnownRegistrations.cs` beyond the rows quoted; whether the Live check runs on CI.
  The builder reads each before step 2, 3 or 9 as it applies.
- The 76 / 58 / 11 file counts of section 8 are search counts, not a reading of each file.

## 15. Later (named, not in this slice)

- **Set-up scripts after Platform-only** (section 7), with Pester: the stale `-Delinea*` parameters, block and warnings.
- **Another installation supplies its own file.** The installer and `deploy.ps1` neither write nor ask for
  `vault-connection.json`, so an installation elsewhere runs on the file in the build it is given. Until the scripts
  can take the three values and write the file, such an installation edits the file before it builds (README says so).
- **Per-instance values, if dev and prod must ever differ.** The file is part of the build and both instances run the
  same build after a promotion, so they cannot differ today. Making them differ - a file per instance that a deploy
  keeps, or values in each instance's own settings - is a design change and the owner's decision.
- **The reason on the module's page**: carry "vault connection not configured" out to each module's refusal.
- **A "test the connection" button** beside the vault status (a new control, a new pinned call site in the check).
- **Old keys and prod's `Delinea` block removed**, after prod runs this build and the owner says so.
- **`docs/GraphSecretKeyMigration-Plan.md`** moved to history once the remap is gone.
- **The Constitution's line** `docs/ProjectConstitution.md:43-46` ("Delinea Secret Server is the only backend implemented
  today") and `:54` ("PAM/Secret Server"): out of date once this build ships; recorded drift, to be put to the owner.
- **"Secret Server" in text no operator is shown**, left as it is by this slice:
  - log lines: `DelineaService.cs:383`, `:510`, `:545`, `:554`, `:555`; `GraphOnPremisesSidSource.cs:433`;
    `CloudPasswordResetService.cs:332`;
  - comments in `CloudPasswordResetService.cs`, `CloudSignInService.cs`, `DefenderEndpointDeviceService.cs`,
    `GraphClientFactory.cs`, `GraphOnPremisesSidSource.cs`, `IntuneDeviceService.cs`, `RiskyUsersService.cs`, `ServiceHealthService.cs`;
  - `appsettings.json.sample:24`, `:69` ("(Delinea Secret Server today)");
  - `docs/AdminModuleSpec.md:33-34`, `:198`, `:206`, `:210`, `:220`; `docs/AdminModuleDeveloperGuide.md:32`, `:330`, `:631`, `:665`.
- **A short time limit on vault requests.** The client is `httpClientFactory.CreateClient()` (`DelineaService.cs:80`) with
  the framework's default of 100 seconds per request. An address that accepts the connection and never answers holds a
  read for up to 100 seconds, and reads queue behind the one token request (`:493`), each waiting its turn. Today's
  behaviour is the same for a wrong address in the instance's settings. A named client with a limit of a few seconds
  is a small, separate change.

## 16. Risks, rollback, the owner's check

- The Platform answers differently from the parser, or the credential is not stored: dev's modules refuse; nothing
  falls back; prod is unaffected. Repair is a code change and a deploy.
- The build overruns the day: section 12 names the four things that can be cut and what each costs; nothing else is separable.
- A wrong value in `vault-connection.json` (it is copied from the record, and no test asserts it): reads refuse, or
  fail at the vault, and the vault status says which. The repair is a change to the file and a deploy. An address that
  never answers can hold each read for up to 100 seconds, as a wrong address in the instance's settings does today ("Later").
- The file does not reach the published folder: every read refuses with "vault-connection.json was not found"; T25
  guards the build, and the owner's check below shows it on dev.
- A repository that holds this deployment's vault address: by the owner's order (3.3). The address and the login's
  name are not secrets; the client ID and secret stay in the server's credential store and are in no file.
- Rollback: redeploy the previous dev build. It reads its own `appsettings.json` and the old keys, which this build
  never touched; this build leaves nothing new in the database.

The owner's check after his deploy of dev - nothing to enter for the vault: Admin Settings opens; Protected
principals - the two Directory Read boxes hold IDs (enter them if empty: until they do, every protection-checked write
on dev is refused); Module Config - one box per secret with the Platform ID in it, and no module marked as missing a
required field; one module that reads a secret (for example Group Management's member list) works; back on Admin
Settings the vault status shows the vault address, the stored login's name and that the last read worked. If the
status says the file was not found, the deploy did not copy it; if it says no stored login was found under the name,
the login is not stored for dev's account under that name - a one-time action on the server, outside this change.

## 17. Review log

Blind review of `36a05455` on 2026-12-08, same-family fallback (2 HIGH, 4 MEDIUM, 5 LOW; no CRITICAL; prod found safe
through the shared database). Triage by the supervisor; repairs in this revision:

- H1 admitted: 3.3 names the changed trust boundary; every Vault save that writes is audited and mailed; both addresses
  refuse user name, password, query and fragment; the Exec summary says it. No lock is designed.
- H2 admitted: the Exec summary states the stored login as recorded and unverified, and what is seen without it; the
  status line claims only what a read has shown (3.3, 3.4, T23).
- M1 admitted: Exec summary and the owner's check say what an empty box and empty Directory Read boxes do.
- M2 admitted: T1 on every constructor, T20, T21, T8 widened.
- M3 admitted in part: the whole-tree "Secret Server" ban and the sweep of logs and comments are dropped and listed in
  "Later"; operator-visible text is kept; the Constitution is not edited; `SecretIdFieldName` stays as a one-line
  function; the estimate is restated (section 12).
- M4 admitted: Exec summary and section 5.
- L1: the table of 3.3 (kept as "the key that was written", justified). L2: taken (3.4, T6). L3: Exec summary's last
  line. L4: "Later", with the numbers; today's behaviour is the same. L5: section 4, item 4.

Amendment 1, 2026-12-08 (owner; binding; the supervisor's text is the scratchpad file `amend-plat-1.md`, and the
decision is recorded in `.agents/decisions.md` on master). The owner refused to enter the connection anywhere: "I will
not. that's already been done. ... why are you burdening me with more bullshit I need to remember and enter
somewhere". The three values ship with the build in `vault-connection.json`. What it does to the review's findings:

- H1 is moot: no page can change the connection, so there is no trust boundary moved, and the save, its audit rows and
  its mail are removed (3.3). A query string and a fragment are still refused on both addresses.
- H2 stands, changed: the stored login is still a recorded, unverified prerequisite; the status is read-only and still
  claims only what a read has shown.
- M1, M3 and L1, L3, L4, L5 stand as repaired. M2 stands and is extended to the file (T1, T20, T21, T26).
- M4 stands, changed: after a promotion both instances run on one connection file and one set of IDs (section 5).
- L2 is moot: nothing is swapped, because the connection cannot change while the application runs.
- T3-T6, T14, T16-T18 and T22 are removed; T24-T27 are added; criteria 4-9 and 15-16 are rewritten and 17 is added.
- Not reviewed: this amendment has had no blind review. The range that builds it is reviewed as section 12, step 8, says.

As built, 2026-12-08 (merged `28b734f2`; the blind review and its triage are in `.agents/review/reviewer-comparison.md`).
Where the code and this plan differ, the code is what README describes:

- The file's read (3.3, T26): a connection, or a refusal about the file's content, is kept for the life of the
  process; a file that is missing or could not be read is looked for again at the next secret read. Not "once per
  process" for those two cases - a passing lock at the first read must not need a restart.
- The refusal sentences (3.5) are the constants of `Services/VaultConnectionSettings.cs`, not this plan's wording.
- The publish item is `CopyToPublishDirectory="Always"`, not `PreserveNewest`.
- The client keeps one session object for the process (3.4 says none); a connection that differs from the one it was
  opened with is refused, never switched to. It cannot differ in production.
- The vault status is at the top of Admin Settings, above the panes, not on the Protected principals pane (6.2).
  Its sentences changed after review: a failed login is "the login to the Platform did not succeed", a returned
  secret short of a field has its own sentence, and "No secret read has finished yet." (`Services/VaultStatus.cs`).
- The module spec's version header was not moved (6.5): the document was not re-verified.
- Left open: the client follows redirects; the set-up scripts' vault parameters; the Constitution's "Secret Server
  is the only backend implemented today".
