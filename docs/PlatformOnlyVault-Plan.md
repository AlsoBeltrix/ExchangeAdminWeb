# The app uses the Delinea Platform only; the vault connection is entered on Admin Settings

Status: Draft
Date: 2026-12-08. Branch `feat/platform-only` (cut from master `60950a6f`). One slice.
Revised 2026-12-08 after the blind review of `36a05455` (section 17).
Supersedes: `docs/DelineaPlatform-Plan.md` slice 3, in part (section 1). Shelves the unmerged draft
`docs/DeployAppliesVaultSettings-Plan.md` on `plan/deploy-vault-settings`.

## Exec summary

- Delinea Platform only, one box per secret. The token address, the vault address and the stored login's name are
  typed once on Admin Settings: no file edit, no restart.
- Anyone with Admin Settings can now change where the app sends its vault login; today that takes access to the
  server's files. Every change is logged and mailed to the administrators.
- Recorded 2026-11-12, unverified on the host: that login is already stored on the server for the app's account; its
  name is the third value. If it is not, or the Platform answers unexpectedly, dev's reads refuse and the Vault tab says so.
- IDs entered on 2026-11-12 are used as stored; a module whose Platform box was left empty then says "not configured".
- Prod is untouched: it reads its own file and the old IDs. Once it is promoted to this build, dev and prod read the
  same vault values and IDs: the separation ends then, and keeping them apart is a later decision of yours.
- Tomorrow: deploy dev; enter the three values and the two Directory Read IDs (until those are in, every
  protection-checked write on dev is refused); check each module's box; test one module.
- Cost: 9-11 hours' build plus review. Approval adds one merge into the check's branch and one sample-file note, not the deploy.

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
- Rules (the same functions serve `Read()` and the page's save): each address - absolute, `https`, no user name or
  password in it, no query string, no fragment; stored credential name - not empty.
- `Save(loaded, wanted)` is `ModuleConfigService.SaveChangedValues("VaultConnection", loaded, wanted)`
  (`ModuleConfigService.cs:196-199`): a key is written only while its row still holds what the page loaded; otherwise
  `ConcurrentChange` names it and nothing is written - the rule the Directory Read save uses
  (`ProtectedPrincipalService.cs:2264-2268`).
- This build reads no `Delinea:*` key from configuration anywhere. `appsettings.json` on dev keeps its old `Delinea`
  block; it is ignored.

Admin Settings gets a fourth tab, "Vault", after "Protected principals": three text boxes, a status line, and the
page's one Save bar. The status line claims only what has happened, and never that the connection works before a read
has worked. It is read when the page loads, when the tab is chosen and after a save, from the values and from the
client's record of its last read (3.4):

- values missing, invalid or unreadable: the refusal sentence of 3.5;
- valid, no read made with them yet: "No secret has been read with these values yet. Open a module that uses a secret to test them.";
- "The last secret read with these values worked (<time>).";
- "The last secret read with these values failed (<time>): " and one of: "no stored login was found under the name
  '<name>' for this instance's account." / "the Platform did not accept the stored login, or its answer was not a
  token." / "the vault did not return the secret (the application log has the reason)." `SaveCurrentTabAsync` (`AdminSettings.razor:511-516`) gets a case;
`CanSaveCurrentTab` (`:524-529`) offers Save only when the three values were read at load. The save follows
`SaveLogLevel` (`:956-1023`) step for step: values taken above the yield; `WritePermission(...).Requiring("AdminSettings", ...)`
and its first ask; refuse `StoreUnreadable` / `Validation` with the field named; the write through
`AuthorizationRecheck.SendOnPoolAsync` with `TargetProtection.NotAPrincipal(...)` (`:992-994`); `ConcurrentChange` and
`StoreCorrupt` refused as at `:2074-2083`; the catch through `Audit.LogSettingsSaveException`. Empty is allowed (it clears
the value; reads then refuse naming it). A changed field counts as one unsaved change in the page's dirty state.

**Who may change it - a changed trust boundary.** The token request posts the stored client ID and secret to the token
address (`DelineaService.cs:121-131`, `:515`), and the secret request sends the bearer token to the vault address
(`:111-117`). Today both addresses and the name come from the instance's file; with this change whoever holds the
`AdminSettings` policy can point them elsewhere, and the name box chooses which entry of the account's credential store
is sent. That login reads every secret the vault client may see. No lock is designed here: the trade-off is the owner's
(Exec summary). What this slice does is make every change visible, twice:

*Audit (the new save's rows are new; nothing existing is renamed).* The page's settings-change rows
(`AuditService.LogSettingsChange` and its refused and failed forms, `Services/AuditService.cs:432-492`; action
`UpdateSectionAccess`, `:533`) with a section value no row has carried before, **`VaultConnection`**, and `removed` /
`added` carrying `TokenUrl=<value>`, `VaultUrl=<value>`, `CredentialTarget=<value>` for the keys written. None of the
three is a secret; user names, passwords and query strings are refused before the write, so none can be recorded.

*Mail.* After a save that wrote at least one value, and after its audit row, the page mails the administrators through
the existing path: `EmailService.SendModuleNotificationAsync(string.Join(", ", Email.AdminRecipients), performedBy, ip,
"VaultConnection_Change", true, "", details)` (`Services/EmailService.cs:139-150`; the form Conference Rooms uses,
`Components/Pages/ConferenceRooms.razor:1984`, because it reports what was delivered, `:22-24`). `details` holds one
entry per value written: the field's label and "<old> -> <new>" ("(empty)" for none). The page gains `@inject EmailService`.
The mail path needs no vault secret: `EmailService(IConfiguration, ILogger<EmailService>)` (`:64`) takes its SMTP
settings and the administrators' address from the instance's own `Email:*` settings (`:68-80`). It does need
`Email:AdminNotificationEmail` to be set: with none (`:102`, `:114-118`) nothing can be sent. The mail is awaited in its
own try/catch; a failure is logged and never changes the save's result (Constitution, Notifications). The save's
status says which happened: "Vault connection saved. The administrators were mailed." / "... saved. The mail to the
administrators could not be sent (the application log has the reason)." / "... saved. No administrator address is
configured, so no mail was sent." A save that writes nothing - no change, a refusal, a value already applied
elsewhere - mails nothing.

*Existing secret-ID saves' audit rows* (action, category and section names as they are; one value changes on dev, and why):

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
  - a different connection: a new, empty session replaces it by compare-and-swap (`Interlocked.CompareExchange`
    against the session this read observed). A read that loses the swap reads the settings once more and uses the
    session that then matches them, so two reads on either side of a save cannot flip the session back and forth.
    The old token and every kept credential become unreachable in that one assignment; the stored credential is
    read again under the new name at first need.
- A read already in flight finishes on the session it started with and can keep its answer only there, so nothing fetched
  from the old vault is ever served under the new one.
- The settings read is one indexed SQLite read per secret read. It is the same read every module already makes for its
  secret ID on each operation (`ModuleCredentialService.cs:97-104`), so it adds no new kind of cost.
- Because it is read from the database at use, a change saved by another administrator, or on the other instance once
  it runs this build, takes effect the same way.
- `Invalidate(secretId)` (`:430-437`) acts on the current session. `Endpoints` (`:101-102`) is deleted.
- Each session records the outcome of its last read that asked the vault: when, and worked or failed with one of three
  reasons - no stored login under the name (the two returns at `:197-200`, `:279-286`); the login was not accepted or
  the answer was not a token (the throws at `:482`, `:545`); the secret was not returned (every other null). A
  kept-credential answer does not change it. `DelineaService.LastRead()` gives the Vault tab that record for the
  connection now stored, or "none yet". It holds a time, a reason and the credential name; never a secret or a token.

### 3.5 Fail closed

The refusal sentences, constants on `VaultConnectionSettings` (tests pin them):

- unreadable: "The vault connection could not be read from the configuration database, so no secret is read. Check the database, then Admin Settings, Vault."
- "Admin Settings, Vault: Token address is not set. No secret is read until it is."
- "Admin Settings, Vault: Token address must be an absolute https address with no user name, password, query or fragment in it. No secret is read until it is corrected."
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
   criterion 5 holds it. The page's other injected services follow from the same change or need nothing:
   `DirectoryObjectVerifier` (`AdminSettings.razor:20`) is built by a factory from `ProtectedPrincipalService`
   (`Program.cs:374-383`), and `ADDirectorySearchService(ILogger)` (`Services/ADDirectorySearchService.cs:50`) takes only a logger.
5. **Load.** `OnInitializedAsync` (`AdminSettings.razor:793-812`) calls `AuthorizeAsync`, `Enablement.IsStoreCorrupt()`,
   `Enablement.GetAllEnablement()`, `ExtendedLog.CurrentLevel` and `LoadProtectedPrincipals()` (`:1025-1062`:
   `TryGetDirectoryReadSecret`, `LoadEffectiveConfig`, `LoadRulesForEditing`, `ReadVerifyLast`) - all configuration-database
   reads. `ProtectedPrincipalService` touches the vault client only in `WithDirectoryReadCredentialAsync` (`:343`, `:355`),
   which the directory lookups call, not the load. The new tab's load is `VaultConnectionSettings` over the same database.
6. **Save.** The log-level save the new save copies asks `WritePermission ... .Requiring("AdminSettings", ...)`,
   `AskOperatorAsync()` and `AuthorizationRecheck.SendOnPoolAsync(authority, ...)` with `TargetProtection.NotAPrincipal(...)`
   (`AdminSettings.razor:974-994`); `WritePermission` and `AuthorizationRecheck` are in `Services/AuthorizationRecheck.cs`,
   which names neither `Delinea` nor `ModuleCredentialService`. The write is one `module_config` transaction. The mail
   that follows it needs no vault secret (3.3) and cannot undo or fail the save.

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

From that day there is no dev-only vault connection: a save on dev's Vault tab is prod's connection at prod's next
read, and an ID changed on dev's Module Config is prod's ID. The owner's "clear separation" holds until the promotion
and ends with it. Whether the connection and the IDs should then be kept per instance is his decision to take before
prod is promoted ("Later", section 15); nothing in this slice prepares or prevents it.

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
| Vault tab, pane note | (new) | "How this instance reaches the Delinea Platform. All three are needed before any module can read a secret; a saved change is used from the next read and is mailed to the administrators. See README, Delinea Platform." |
| Vault tab, status line | (new) | the four texts of 3.3; never "in use" before a read has worked |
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
(the reason it returns). `DelineaService.TokenResponseNotReadable` (`:458-459`) ends "Check the Token address on Admin
Settings, Vault." Their pins change with them (section 7). Log-only lines and comments that say "Secret Server" are not
swept in this slice; they are listed in "Later".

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
- The new section also says: that anyone with Admin Settings can change the three values, and that each change is
  recorded and mailed to the administrators; that the Platform client ID and secret must already be stored in Windows
  Credential Manager for the instance's account under the name typed; what the Vault tab's status line says and when;
  and which section a secret-ID save's audit row carries (the table of 3.3).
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
  connection is entered on Admin Settings, Vault. The set-up scripts still write the block, with PlatformTokenUrl when
  asked, until they are updated." That one note is the file's only change. The `Delinea` block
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
| T2 | Theory - each value missing, each invalid, store unreadable: the read returns null, logs the exact sentence of 3.5, calls the credential reader zero times and sends zero requests | default the name to `Delinea_Client`; validate after loading the credential |
| T3 | After a refusal, saving three values through `VaultConnectionSettings.Save` makes the next read ask the saved token address and read `<vault>/api/v2/secrets/<id>`, on the same client object | keep the first `Read()` result in the client |
| T4 | Changing the vault address or the name drops the token and every kept credential: the next read inside the five-minute window asks for a new token, reads the credential under the new name, and fetches again | carry the token or the kept dictionary across sessions |
| T5 | Clearing a value refuses even a credential kept a moment before | look up the kept credential before reading the settings |
| T6 | A read held in flight while the connection changes keeps nothing under the new one: the next read fetches. A read that observed the old values and resumes after the save does not put the old session back: the reads after it use one session and ask for one token | one kept dictionary shared by all sessions; assign the session without the compare |
| T7 | The requests are the Platform's: the four token fields, the client ID exactly as stored, `Accept: application/json`, `/api/v2/secrets/` | restore the `sdk-client-` prefix or the v1 path |
| T8 | No tracked non-test `.cs` or `.razor` reads a `Delinea` configuration key in any form: no `"Delinea:`, no `GetSection("Delinea`, `GetRequiredSection("Delinea`, `GetValue<...>("Delinea` or `Bind("Delinea`, and no indexer `["Delinea"]` (the bare string `"Delinea"` as a trace or log category is not a configuration read and is allowed). Nor does any contain `PlatformCutover`, `UsesPlatformVault`, `(Delinea Platform)`, `sdk-client-`, `api/v1/secrets` or the word `VaultSettings`; `Services/VaultSettings.cs` does not exist | restore any one; read the section with `GetSection("Delinea")` |
| T9 | Every catalog module: no field keyed `DelineaSecretId` / `GraphDelineaSecretId`, none labelled "(Delinea Platform)", and one field keyed with the Platform key, carrying the declared label, for each secret ID the descriptor declares | add the field as well as re-keying it; or stop re-keying |
| T10 | The resolver reads the Platform key only: old key set and Platform key empty gives no ID | fall back to the plain key |
| T11 | Saving a module's one box and the two Admin Settings IDs leaves the old-key rows' values and `updated_at` as they were (the read at `SettingsConnectionAndSecretSaveTests.cs:276` is the model) | write the plain key |
| T12 | No non-test source calls `RemapKey(` or `MigrateGraphSecretKeys`; `ModuleConfigRepository.cs` has exactly one `DELETE FROM module_config` | restore the remap |
| T13 | `VaultConnectionSettings.Read()` theory: valid; each missing; `http`; relative; user name or password in either address; query or fragment on the vault address; surrounding spaces trimmed; unreadable store - the exact sentences | drop one rule |
| T14 | `Save` refuses a key changed since `loaded`, naming it, writes nothing; reports one already holding the wanted value as already applied | write with `UpdateModuleValues` |
| T15 | Through `SettingsPageHarness`, which builds the client with the internal constructor, the real `VaultConnectionSettings` over the harness's database and a credential reader that throws (the public constructor is T1 and T21). The Admin Settings page loads and the Vault tab saves with nothing configured and an HTTP stand-in that throws: values stored, status says saved, one audit row `section=VaultConnection`, `result=Success`, the three values in `added`; zero requests, zero credential reads | have the page's load or save read a secret; make the client's constructor throw when unset |
| T16 | Saving `http://...` or an address with a user name writes nothing, names the field, records a refused row | skip the validation |
| T17 | A value changed after the page loaded refuses the save ("changed after this page loaded it"), recorded `ConcurrentChange`; the other writer's value stands | compare nothing |
| T18 | Permission withdrawn between the first ask and the write: nothing written (the shape of `AdminSettingsRecheckBeforeWriteTests`) | write without `SendOnPoolAsync`'s ask |
| T19 | Help: the Vault note and the Module Config notice are at most three sentences and under 350 characters; `Components/Pages/ModuleConfig.razor`, `Components/Pages/AdminSettings.razor` and `Modules/ModuleCatalog.cs` - the two pages the owner opens and the help they show - do not contain "Secret Server" | restore one "Secret Server" there |
| T20 | Reflection: no constructor of `DelineaService` or of `VaultConnectionSettings`, public or not, has an `IConfiguration` parameter | add one |
| T21 | The container: `Program.cs` registers both by type (`AddSingleton<VaultConnectionSettings>()`, `AddSingleton<DelineaService>()`), not through a factory; a provider with the app's registrations for them over an empty database resolves `DelineaService` and `ProtectedPrincipalService` without a throw (the model is `DelineaPlatformTests.cs:625-641`) | register the client through a factory that reads the settings; throw in the constructor when nothing is set |
| T22 | Mail: a save that writes a value sends one administrator mail naming the account, each changed field and its old and new value; a save that changes nothing, a refused save and one already applied elsewhere send none; a mail that fails leaves the values saved, the audit row written and the status saying the mail was not sent; with no administrator address the status says so | drop the mail; send it before the write's outcome is known; let the mail's exception reach the save's catch |
| T23 | Status: after a save and before any read the tab says no secret has been read with these values; after a read that found no stored login it says so and names the name; after a read that worked it says that; after the values change it is "none yet" again | derive the status from the saved values alone; keep the last read's record across a change of connection |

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
client while loading. T1, T20 and T21 are what hold those two criteria on the application's side before the check runs.

The Vault save's mail and status add nothing to the check's lists: it pins the mail client inside `EmailService`
(`CallSiteTable.cs:191-192`), not that service's callers; `EmailService` and `DelineaService` are already registered; and
the sweep opens Admin Settings without typing in a box, so no save and no mail happens in a run.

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
5. Every constructor of the vault client reads nothing and cannot throw for a missing or invalid setting; neither it nor
   the connection-settings type takes `IConfiguration`; both are registered by type (T1, T15, T20, T21).
6. A saved value is used at the next read with no restart; a changed value drops the token and every kept credential;
   a read in flight keeps nothing under the new connection, and cannot put an old session back (T3, T4, T6).
7. Missing, unreadable or invalid values: every secret read returns no secret and logs the sentence naming the Admin
   Settings field; nothing falls back (T2, T13).
8. Admin Settings opens, and its Vault tab saves, with no vault configured and the vault unreachable (T15).
9. The Vault save validates (both addresses: https, no user name, password, query or fragment), is refused when a value
   changed underneath it, asks the permission again before the write, and records every outcome under the new section
   `VaultConnection`. No existing action, category or section name changes; a secret-ID save's row names the key that
   was written, as the table of 3.3 states (T14, T16, T17, T18; `AdminSettingsSecretAuditKeyTests` on the Platform keys).
10. Every text an operator is shown that would be false on this build is corrected: the boxes, the Module Config notice
    and help, Admin Settings, the messages that name a field or the old vault, README's Delinea section, the two
    developer-doc paragraphs; notes within the limit (T19; section 6 checked line by line by the reviewer).
11. No script and no Pester test is changed; `appsettings.json.sample` changes only as in 6.5.
12. Base version `2.37.95`; no module version moved.
13. Gates: `dotnet build ExchangeAdminWeb.slnx -c Release`, `dotnet test ExchangeAdminWeb.slnx`,
    `dotnet format ExchangeAdminWeb.slnx --verify-no-changes --no-restore`, `git diff --check HEAD`,
    `Invoke-Pester tests/ps` (unchanged tests, run to show the sample edit holds) all pass.
14. On `plc-platform-only` the page-load check's unit tests and the check pass with the updates of section 9.
15. Every Vault save that writes a value mails the administrators who changed which value from what to what; a save
    that writes nothing mails nothing; a mail that fails never changes the save, and the status says it was not sent (T22).
16. The Vault tab's status never says the connection works before a read has worked; it reports the last read made
    with the stored values, and names a stored login that was not found (T23).

## 12. Build order and estimate

Commits in this order, one concern each. Hours are estimates from reading, not measurements.

1. `Services/VaultConnectionSettings.cs`: the read, the rules, the compare-under-lock save, the six sentences; T13, T14
   and its half of T20. (0.75 h)
2. `Services/DelineaService.cs`: the two constructors of 3.4, the session, the compare-and-swap, the at-use read, the
   last-read record, Platform requests only. Delete `Services/VaultSettings.cs` and `Program.cs:233-248`; register
   `VaultConnectionSettings` by type. Add `TestVault` to the tests project; change the 76 `new DelineaService(` call
   sites and the 11 files that expect old-vault addresses; rewrite `DelineaPlatformTests.cs` as `DelineaVaultClientTests.cs`.
   T1-T7, T20, T21; the sentinel at `GlobalProgressWiringTests.cs:59`. The suite builds and passes again here. (2 to 2.5 h)
3. One box: the catalog's re-keying rule; `ModuleConfigService` (`SecretIdKey` always the Platform key, `SecretIdFieldName`
   returning its argument, `UsesPlatformVault` gone); `ProtectedPrincipalService` (the fallback and
   `FallbackInEffect` removed); the start-up remap, `MigrateGraphSecretKeys` and `RemapKey` removed; the tripwire's
   allowance removed; stored keys renamed in the tests that seed them; the Platform rows of `SecretIdFieldNameTests.cs`
   and the `platform` parameter of `SettingsPageHarness` removed; T9-T12. (1.5 to 2 h)
4. `Components/Pages/AdminSettings.razor`: the Vault tab, its save, audit, mail and status; the Platform note and the
   fallback caption removed; T15-T18, T22, T23. (1.5 to 2 h)
5. Wording an operator sees: the Module Config notice; the help lines and the DHCP description in the catalog (6.1); the
   Admin Settings texts (6.2); the messages of 6.3 that name the old vault, with their pins; T19, T8. (0.75 h)
6. README (6.4); the two developer-doc paragraphs and the sample's note (6.5). (0.5 h)
7. Version `2.37.95`; the record (`.agents/state.md`, the token log, `docs/DelineaPlatform-Plan.md`'s status line, this
   plan's status). (0.25 h)
8. Every gate of criterion 13; each new test proved by its mutation; then the blind review (the cross-family harness,
   `codereview`), with the narrow second pass the guidance asks for on a range that touches the vault. (1 h before the review)
9. Section 9 on `plc-platform-only`. (1 h)

**Estimate: 8 to 10 hours for steps 1-8 and one more for step 9 - 9 to 11 hours of agent work, not one four-hour
session.** The brief's "one agent in about four hours" does not hold; the test suite's 76 construction sites and 58
seeded-key files are most of the difference. Two agents shorten the wall clock to about six or seven hours: one takes
steps 1-4, 7 and 8; a second takes steps 5 and 6 on a branch cut once step 3 has landed, and step 9 once step 4 has.

What else could be cut without losing correctness, if the day runs out (each named with what it costs):

- the last-read status (`LastRead`, T23, about half an hour): the tab would say only "Saved. No secret has been read with
  these values yet.", and why a read failed would stay in the log - the Exec summary's "the Vault tab says so" would then be untrue and must be reworded;
- the catalog's help lines and the DHCP description (a quarter of an hour): Module Config would still say "Secret Server ID" tomorrow;
- the two developer-doc paragraphs (ten minutes): the module contract would describe a second field that no longer exists;
- the compare-and-swap (a quarter of an hour): a save made while reads are in flight could cost a few extra token requests; no secret goes astray.

Not separable: 3.1 to 3.5 otherwise, the removal of the fallback and of the remap, T1-T18 and T20-T22, the audit and
the mail, the Module Config notice, the Admin Settings texts, README's section.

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
6. **`appsettings.json.sample`** is edited (one note) although the scripts are not: its note is false on this
   build and the one Pester test on it still holds (6.5).
7. **"One slice, buildable by one agent in about four hours."** It is 9 to 11 hours of agent work (section 12).
8. **Moving the vault connection onto a page moves who can redirect the vault login** from whoever can edit the
   server's file to whoever holds `AdminSettings` (3.3). The brief did not name that; the review did (H1).

## 14. Assumptions, and what was not verified

- Nothing was built, run or tested in writing this plan; every claim is from reading.
- ASSUMPTION: prod's build reads module settings by module and exact key (section 5). Which build prod runs was not checked.
- NOT VERIFIED: what the shared database holds - whether the Platform IDs of 2026-11-12 are all present, and whether the
  two Directory Read IDs are (section 13, item 3).
- NOT VERIFIED: that the Platform client ID and secret are stored in Windows Credential Manager for dev's account, and
  under which name (`README.md:3537`; `docs/DelineaPlatform-Plan.md:102` gives the vault team's name `Delinea_Platform_Client`).
  If they are not, reads refuse with "Delinea credentials not found in Credential Manager (target: ...)" in the log, and
  storing them is a one-time action on the server that this change cannot make.
- The Exec summary's "recorded 2026-11-12, unverified on the host" (the Platform login is already stored on the server
  for the pool account) is the supervisor's record. It was not found in the files this plan was allowed to read
  (`docs/DelineaPlatform-Plan.md:102` and `README.md:3514` give only the name `Delinea_Platform_Client`); the builder or
  the supervisor cites the record when the plan is approved.
- NOT VERIFIED: that dev has an administrators' address (`Email:AdminNotificationEmail`) and working mail settings. If
  not, a Vault save is still audited, and its status says no mail was sent.
- NOT VERIFIED: how the administrator mail shows an empty ticket number (the Vault save has none); the builder reads
  `EmailService.ModuleNotificationMail` before step 4.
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
- **Whether the vault connection and the secret IDs are kept per instance** once prod runs this build (section 5): the
  owner's decision, to be taken before prod is promoted.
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
  behaviour is the same for a wrong address in the file; a box on a page only makes a mistyped address easier. A named
  client with a limit of a few seconds is a small, separate change.

## 16. Risks, rollback, the owner's check

- The Platform answers differently from the parser, or the credential is not stored: dev's modules refuse; nothing
  falls back; prod is unaffected. Repair is a code change and a deploy.
- The build overruns the day: section 12 names the four things that can be cut and what each costs; nothing else is separable.
- A wrong value typed on the Vault tab: reads refuse or fail at the vault; correcting the box takes effect at the next
  read. An address that never answers can hold each read for up to 100 seconds, as a wrong address in the file does
  today ("Later").
- An Admin Settings holder, or a hijacked administrator session, points the token address at a server of their own: the
  next read posts the Platform client ID and secret there. This slice does not prevent it; it records and mails it
  (3.3). Whether that is acceptable is the owner's decision, named in the Exec summary.
- Rollback: redeploy the previous dev build. It reads its own file and the old keys, which this build never touched;
  the `VaultConnection` rows stay in the database unread.

The owner's check after his deploy of dev: Admin Settings opens; Vault tab - enter the three values, Save; the status
says saved, that the administrators were mailed, and that no secret has been read with these values yet; the mail
arrives; Protected principals - the two Directory Read boxes hold IDs (enter them if empty: until they do, every
protection-checked write on dev is refused); Module Config - one box per secret with the Platform ID in it, and no
module marked as missing a required field; one module that reads a secret (for example Group Management's member list)
works; back on the Vault tab the status says the last read worked; the event log shows the `VaultConnection` save. If
the status says no stored login was found under the name, the login is not stored for dev's account under that name:
that is a one-time action on the server, outside this change.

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
