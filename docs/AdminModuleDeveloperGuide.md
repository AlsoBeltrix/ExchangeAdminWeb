# ExchangeAdminWeb Module Developer Guide

Version: 2.0
Host baseline: ExchangeAdminWeb 2.37.4
Last verified against code: commit 71f5ede5 (2026-11-13)

## Purpose

This guide explains how to design, build, review, and integrate a new
administration module for ExchangeAdminWeb.

It is written for a developer who is new to this codebase but is expected to
produce production-quality code that fits the existing security, configuration,
authorization, auditing, and deployment model.

ExchangeAdminWeb is currently a **compiled modular application**. Modules are
not loaded dynamically from uploaded ZIP files or dropped assemblies. A new
module is added by contributing source files, a module descriptor, service
registration, tests, and documentation to the main application. Runtime
enablement, permissions, and module configuration are then managed through the
admin UI.

## Core Concepts

An ExchangeAdminWeb module is a self-contained administration feature with:

- A stable module ID.
- A route and Razor page.
- A module descriptor in the catalog.
- One main access policy and optional granular policies.
- Optional module-specific configuration fields.
- Optional module-specific privileged credentials from Delinea Secret Server.
- A dedicated service class for business logic.
- Business audit records for user-visible actions.
- Operation trace records for multi-step backend diagnostics.
- Tests covering catalog integration, security behavior, parsing, and failure
  modes.

The module catalog is the source of truth for module metadata. It drives:

- Authorization policy registration.
- Sidebar navigation.
- Home page cards.
- Module enable/disable controls.
- Per-module section access UI.
- Per-module configuration UI.

The catalog does not replace the need for a Razor page, a service registration,
and tests. Those are still source-level integration points.

## Host API Boundary

Host services are dependencies. A module consumes them through constructor or
Razor injection; it does not reimplement them.

If a service signature is not documented here, inspect the host API before
coding inside the main repository. For isolated authoring without repository
access, stop and report the missing API contract instead of inventing a
production stub.

Production module code must use the host types exactly as provided. Do not
change constructor shapes, add methods to host types, or compile against local
stand-ins. In particular:

- `GraphTokenClient` is constructed from tenant ID, client ID, client secret,
  and an `HttpClient`.
- `OperationTraceService.Step(...)` is called on the service, not on the
  `OperationScope`.
- `ClientInfoService` is the source for the UI/audit IP address.
- Authorization policies are generated from the real `ModuleCatalog`; do not
  add always-allow policies for a module.

## Shared Pieces

A new module uses the shared pieces; a copy is a defect. Each behaviour below is
held in one place. A page or service that writes its own version of one fails
`SharedPieceTripwireTests`, and the failure names the piece to use.

| Behaviour | Shared piece | Where it lives |
| --- | --- | --- |
| The ticket input | `<TicketBox @bind-Value="..." />` | `Components/Shared/TicketBox.razor` |
| The ticket check before a write, the missing-ticket wording, the presence rule | `TicketGate.CheckAsync`, `TicketGate.RequiredMessage`, `TicketGate.IsPresent`, `TicketGate.Problem` | `Services/TicketGate.cs` |
| The two audit fields of a refusal (`refusedAt`, `mutationAttempted`) | `SelfGrantRefusalRecord.RefusalExtra(step)` | `Services/SelfGrantRefusalRecord.cs` |
| A Graph client from the module's own secret | `GraphClientFactory.GetClientAsync(moduleId)`, `IsConfigured(moduleId)` | `Services/GraphClientFactory.cs` |
| Reading a stored secret ID | `ModuleConfigService.GetSecretId(moduleId, key)` | `Services/ModuleConfigService.cs` |
| A `PSCredential` from a vault secret | `VaultCredential.ToPSCredential(username, password, domain)` | `Services/ModuleCredentialService.cs` |
| Importing the ActiveDirectory module into a session | `ActiveDirectoryModuleImport.Import(ps)` | `Services/ActiveDirectoryModuleImport.cs` |
| A PowerShell runspace with the default session state | `DirectorySessionPool.DefaultRunspace()` | `Services/DirectorySessionPool.cs` |
| Reading a bulk CSV upload under the row cap | `BulkCsvRowLimit.ReadRowsAsync<T>(stream)` | `Services/BulkCsvRowLimit.cs` |
| Escaping a value for an LDAP filter | `ProtectedPrincipalService.EscapeLdapFilter(value)` | `Services/ProtectedPrincipalService.cs` |
| Quoting a value for an OData filter | `ODataLiteral.String(value)` | `Services/ODataLiteral.cs` |
| A stored time shown on the server's clock, to the minute | `ServerLocalTime.ToMinute(utc)` | `Services/ServerLocalTime.cs` |
| The default of a setting the catalog declares | `ModuleCatalog.DefaultValue(moduleId, key)`, `DefaultInt`, `DefaultBool` | `Modules/ModuleCatalog.cs` |
| The dismissible success-or-failure banner of the last write | `<ResultBanner Success="..." Message="..." OnDismiss="..." />` | `Components/Shared/ResultBanner.razor` |
| The time of a Verify report, and the "Last verified ..." line of a stored one | `VerifyReport.LocalTime()`, `VerifyLastEntry.Summary()` | `Services/DirectoryObjectVerifier.cs`, `Services/ProtectedPrincipalVerifyActions.cs` |
| The protected-principal check for a write to an Entra user | `ProtectedPrincipalServicing.ForCloudUserAsync(...)` | `Services/ProtectedPrincipalServicing.cs` |
| Whether a queued job may still run | `JobAuthorization.Check(job)`; the job runner asks it before every row | `Services/Jobs/JobAuthorization.cs` |
| The double-click guard of a control that starts a write | an entry in `ClickGateRegistry`, keyed by page and by the control's identity | `ExchangeAdminWeb.Tests/ClickGateRegistry.cs` |

Some existing pages and services still hold a copy that differs from the shared
piece in what an administrator sees or what is sent. Each is listed, with its
reason, in the tripwire test. They are not a pattern for a new module.

## Required Files

A typical module adds or changes these files:

```text
Modules/ModuleCatalog.cs
Components/Pages/<ModuleName>.razor
Services/<ModuleName>Service.cs
Models/<ModuleName>/*.cs               optional
Program.cs                             DI registration
ExchangeAdminWeb.Tests/*               unit/catalog tests
docs/*                                 module notes when needed
tools/deploy-pipeline.ps1              only if new preserved config files exist
tools/promote-dev-to-prod.ps1          only if new preserved config files exist
```

For small modules, models may live in the service file if they are private to
that implementation. For larger modules, create a dedicated model folder.

## Deliverable Boundary

This guide describes a source contribution to the existing ExchangeAdminWeb
host, not a standalone application.

Do not create, copy, or submit:

- A new `ExchangeAdminWeb.csproj`.
- A new production `Program.cs`.
- A replacement `Modules/ModuleCatalog.cs`.
- `bin/`, `obj/`, or other build output.
- A fake host application.
- Mock authentication or always-allow authorization policies.
- Production implementations of host services such as `GraphTokenClient`,
  `AuditService`, `OperationTraceService`, `ModuleConfigService`,
  `ModuleCredentialService`, `ProtectedPrincipalService`, or
  `ClientInfoService`.
- A `HostStubs.cs` or equivalent file under production source folders.

When building outside the main repository, produce integration-ready source
files and explicit patch instructions. If test doubles are needed for isolated
unit tests, keep them under the test project namespace/folder and name them as
test fakes. Test fakes must never be referenced by production module code.

The correct output shape is:

```text
src/
  Components/Pages/<ModuleName>.razor
  Services/<ModuleName>Service.cs
  Models/<ModuleName>/*.cs
integration/
  ModuleCatalog.snippet.cs
  Program.snippet.cs
tests/
  <ModuleName>Tests.cs
docs/
  <ModuleName>.md
```

For work directly inside ExchangeAdminWeb, apply those snippets to the real
files instead of creating a parallel host.

## Package Validator

Isolated module authors must run the package validator before handing the
module back for integration review:

```powershell
.\tools\validate-module-package.ps1 `
    -PackagePath D:\source\isolated_module_test\MyModule `
    -HostPath D:\source\ExchangeAdminWeb
```

The validator is read-only. It does not install the module and does not modify
the host repository. It checks the package shape and the most common host
compatibility failures:

- Missing `src/`, `integration/`, `tests/`, or `docs/`.
- Missing `integration/ModuleCatalog.snippet.cs` or
  `integration/Program.snippet.cs`.
- Standalone host files such as root `Program.cs`, `*.csproj`, `bin/`, or
  `obj/`.
- Production host stubs or fake host services.
- Dependencies on fake-only APIs that do not exist in the real host.
- Always-allow authorization policies.
- Hardcoded audit IP addresses.
- Mismatched descriptor route and Razor `@page`.
- Mismatched descriptor main policy and Razor `[Authorize]`.
- Missing `@rendermode`, auth, or `ClientInfoService` page wiring.
- Graph endpoints that are literal strings and do not start with `/`.
- Sidebar icon classes that do not exist in the host CSS.
- Raw stack traces or empty catch blocks in production source.
- Module page missing the required `<ModuleVersion />` display (Error `PAGE009`;
  see Page Heading And Version Display).

Warnings are advisory by default. To make warnings fail the validation:

```powershell
.\tools\validate-module-package.ps1 `
    -PackagePath D:\source\isolated_module_test\MyModule `
    -HostPath D:\source\ExchangeAdminWeb `
    -TreatWarningsAsErrors
```

Passing the validator does not prove business correctness. It only proves that
the package is shaped like an ExchangeAdminWeb module and avoids known
integration traps. A module still needs human code review and, after the
snippets are applied to a branch, a real host build/test run.

## Naming Standards

| Item | Rule | Example |
| --- | --- | --- |
| Module ID | PascalCase, stable, no spaces | `NamedLocations` |
| Route | kebab-case, no leading slash | `named-locations` |
| Page file | PascalCase module name | `NamedLocations.razor` |
| Service class | `<ModuleId>Service` | `NamedLocationsService` |
| Main policy alias | Usually same as module ID | `NamedLocations` |
| Granular policy alias | Module ID plus capability | `ADAttributeEditorLevel2` |
| Audit category | Module ID | `NamedLocations` |
| Config namespace | Module ID | `NamedLocations:GraphDelineaSecretId` |

Do not rename an existing module ID or policy alias without a migration plan.
These values are persisted in config files and operator procedures.

## Module Descriptor

Every module is registered in `Modules/ModuleCatalog.cs` by adding an
`AdminModuleDescriptor` to `RegisterAll()`.

Current descriptor shape:

```csharp
public sealed record AdminModuleDescriptor
{
    public required string Id { get; init; }
    public required string DisplayName { get; init; }
    public required string Description { get; init; }
    public required string Route { get; init; }
    public required string IconCss { get; init; }
    public string Category { get; init; } = "Other";
    public required bool EnabledByDefault { get; init; }
    public required bool IsSystemModule { get; init; }
    public string Version { get; init; } = "1.0.0";
    public required ModulePermission MainPermission { get; init; }
    public string? DependsOn { get; init; }
    public bool IsConfigOnly { get; init; }
    public IReadOnlyList<ModulePermission> GranularPermissions { get; init; } = [];
    public IReadOnlyList<ModuleConfigField> ConfigFields { get; init; } = [];
}
```

Current permission shape:

```csharp
public sealed record ModulePermission(
    string Name,
    string PolicyAlias,
    string Description,
    bool FailClosed = false,
    string? DisplayName = null,
    bool RequiredByJobs = false);
```

`DisplayName` is the optional heading the permission has on the Module Config Access
tab; without one the heading is the alias.

`RequiredByJobs` marks a granular permission whose work the module's background jobs
do: the job runner then re-checks a queued job against it as well as the main
permission, and the page that queues the job saves the submitter's decision for it
with `JobAuthorizationSnapshot.WithGranular`. See `docs/AdminModuleSpec.md`
(Permission Model).

`Description` is required and has no default. It is the sentence rendered under the
permission's heading on the Module Config Access tab, so it must say what a member of
the groups listed there can DO - verbs and objects, plus the blast radius where the
action is destructive - and must never restate the alias. See
`docs/AdminModuleSpec.md` (Permission Model) for the full rule.

Current config field shape:

```csharp
public sealed record ModuleConfigField(
    string Key,
    string Label,
    string Description,
    bool Required = true,
    bool IsSecret = false,
    string DefaultValue = "",
    ConfigFieldType FieldType = ConfigFieldType.Text,
    char? ListSeparator = null);
```

`ConfigFieldType` selects the Module Config control: `Text` (default),
`AdGroup` (the group search; a text box when the field is a list), `OU` and
`SearchBase` (a text box with the OU browser), `RecipientGroup` (a text box) and
`Boolean` (checkbox). `ListSeparator` marks a list field: the character the module
splits the value at. `docs/AdminModuleSpec.md` (Config Field Types) has the table. A
true/false setting MUST declare `Boolean` - never `Text`. Boolean settings
rendered as free text can be mistyped, and a mistyped security switch silently
does the wrong thing (owner ruling 2026-09-01, "no compromise"; a catalog test
fails any boolean-defaulted field left as text).

Example descriptor:

```csharp
new()
{
    Id = "NamedLocations",
    DisplayName = "Named Locations",
    Description = "Manage Entra ID Conditional Access named locations.",
    Route = "named-locations",
    IconCss = "bi bi-geo-alt-fill-nav-menu",
    Category = ModuleCategories.IdentityAndAccess,
    EnabledByDefault = false,
    IsSystemModule = false,
    Version = "1.0.0",
    MainPermission = new(
        "Access",
        "NamedLocations",
        "Open the module and create, edit or delete the Conditional Access named locations - the IP ranges and countries tenant sign-in policies are evaluated against.",
        FailClosed: true),
    ConfigFields = [
        new(
            "GraphDelineaSecretId",
            "Graph App Delinea Secret ID",
            "Secret Server secret containing Tenant ID, Application ID, and Client Secret fields")
    ]
}
```

### Descriptor Rules

- New optional modules should normally use `EnabledByDefault = false`.
- Modules that mutate data or use privileged backends must use
  `FailClosed: true` on the main permission.
- Granular permissions should also be fail-closed when they grant privileged
  sub-capabilities.
- `IsSystemModule = true` is reserved for core host functions.
- `Category` must name one of the `ModuleCategories` constants
  (`Modules/ModuleCategories.cs`). Write the constant, not the string. The
  property's `"Other"` default is not one of them, so a descriptor that leaves
  `Category` unset fails the catalog test - always set it. See Categories And
  Navigation.
- There is no ordering field. The descriptor cannot choose a position in the
  sidebar or on the home page; every catalog-driven list is alphabetical by
  `DisplayName`. An older `SortOrder` integer was removed in app 2.21.0; a
  descriptor that still sets it does not compile.
- `Version` is the module's version, not the application version. Increment it
  whenever the module behavior or config contract changes.
- `ConfigFields` are string-valued. Do not stuff complex structured config into
  a single field unless the module explicitly parses and validates it
  fail-closed. Prefer a dedicated config fragment for complex data.
- `DependsOn` optionally names another module ID this module requires. The
  catalog rejects self-dependencies, unknown IDs, and dependency cycles at
  startup. Enablement cascades at runtime:
  `ModuleEnablementService.IsModuleEnabled` reports a module disabled when any
  module in its `DependsOn` chain is disabled, and Admin Settings shows such
  modules as parent-disabled. Exchange-backed modules declare
  `DependsOn = "ExchangeOnline"`.
- `IsConfigOnly` marks a module that exists to hold shared configuration
  consumed by dependent modules (current example: `ExchangeOnline`).
  Config-only modules are excluded from home page cards, the operational
  sidebar, the enablement toggle list, and configurable policy aliases. Their
  page is reached through config navigation, and its Razor `[Authorize]`
  policy is `AdminSettings`, not the module's main permission alias.

## Categories And Navigation

`Category` is declared with one of the constants in `Modules/ModuleCategories.cs`:

| Constant | Rendered heading |
| --- | --- |
| `ModuleCategories.Exchange` | Exchange |
| `ModuleCategories.DirectoryAndGroups` | Directory & Groups |
| `ModuleCategories.IdentityAndAccess` | Identity & Access |
| `ModuleCategories.Infrastructure` | Infrastructure |
| `ModuleCategories.Administration` | Administration |

There is no sixth category. `Catalog_EveryCategoryIsAModuleCategoriesConstant`
fails any descriptor whose category is not one of these, including the `"Other"`
default the property carries when `Category` is left unset. Adding a category is a
nav change: add the constant, add it to `PrimaryCategoryOrder` in
`Components/Layout/NavMenu.razor` if it belongs in the primary nav, and update that
test.

The category is what decides where in the sidebar the module lands:

- The four operational categories render in the primary nav under their own
  headings, in the fixed order Exchange, Directory & Groups, Identity & Access,
  Infrastructure (`PrimaryCategoryOrder`).
- `ModuleCategories.Administration` puts the module in the Administration block at
  the bottom of the sidebar instead (`NavMenu.IsAdministrationModule`). A system
  module (`IsSystemModule`) is listed in that block as well, whatever its category.
  There is no number.

Within a section, and in every other catalog-driven list - home page cards, Admin
Settings, the Module Config tree - modules are listed alphabetically by
`DisplayName`, compared with `StringComparer.OrdinalIgnoreCase`
(`ModuleCatalog.GetOrdered()`). The comparison is ordinal on purpose: the same order
on every host and locale. Choosing a category and a display name is the whole of the
placement decision.

The sidebar and home page are catalog-driven. A module appears when:

1. The module is enabled.
2. The user is authorized for the module's main policy.
3. The route points to a real Razor page.

If the module needs a new icon, add the CSS class and visual asset following the
existing sidebar icon pattern. Reuse an existing icon class when possible.

## Authorization Model

The catalog generates policies at startup.

Main module policy:

1. User must be authenticated.
2. Module must be enabled.
3. User must belong to the configured section access groups for the main policy
   alias.

Granular policy:

1. User must be authenticated.
2. Module must be enabled.
3. User must satisfy the module's main policy.
4. User must belong to the configured section access groups for the granular
   policy alias.

A system module's policy is different: the user must be authenticated and in
`Security:AdminGroups`. It has no enablement check and no section access.

`Security:AllowedGroups` is only a backward-compatibility fallback when no
section access configuration exists - none in the database and no legacy
`Security:SectionAccess` block in appsettings, which is read first - and the
permission is not fail-closed. Once section access exists, the section's groups
are authoritative. There is no separate base gate.

### Page-Level Authorization

Every module page must include:

```razor
@page "/my-module"
@attribute [Authorize(Policy = "MyModule")]
@rendermode InteractiveServer

@inject AuthenticationStateProvider AuthStateProvider
@inject IAuthorizationService AuthorizationService
@inject ClientInfoService ClientInfo
@inject NavigationManager Navigation
```

The page must also explicitly check authorization during initialization:

```csharp
var authState = await AuthStateProvider.GetAuthenticationStateAsync();
var user = authState.User;
currentUser = user.Identity?.Name ?? "Unknown";
clientIpAddress = ClientInfo.IpAddress != "Unknown"
    ? ClientInfo.IpAddress
    : ClientInfo.GetIpForUser(currentUser);

var authResult = await AuthorizationService.AuthorizeAsync(user, "MyModule");
if (!authResult.Succeeded)
{
    Navigation.NavigateTo("access-denied", forceLoad: true);
    return;
}
```

Every mutating action must re-check authorization immediately before the write.
If the service owns the backend write, the service must perform this re-check
with the policy for that write. Page-side checks are useful for UX and early
denial, but they do not replace the service-side check.

Do not rely on:

- Route authorization alone.
- The initial `OnInitializedAsync` check.
- Hidden UI.
- Disabled buttons.

Example:

```csharp
var authState = await AuthStateProvider.GetAuthenticationStateAsync();
var auth = await AuthorizationService.AuthorizeAsync(authState.User, "MyModuleManage");
if (!auth.Succeeded)
{
    AuditDeniedAttempt(...);
    return;
}
```

Use granular policies for sub-actions when needed. Examples:

- `MigrationCreate`
- `MigrationManage`
- `GroupManagementOnPrem`
- `ADAttributeEditorLevel1`
- `ADAttributeEditorLevel2`
- `ADAttributeEditorLevel3`

### Page Heading And Version Display (REQUIRED)

Every module page must display its descriptor `Version` next to the page heading,
so a bug-report screenshot can identify which module build is running. Add the shared
`<ModuleVersion />` component inside the heading element:

```razor
<h1 class="mb-4">My Module<ModuleVersion /></h1>
```

`<ModuleVersion />` (`Components/Shared/ModuleVersion.razor`) resolves the current module
from the route via `ModuleCatalog.GetByRoute` and renders ` v{Version}` in a smaller,
muted-but-visible font. It needs no parameters and no `@using` (it lives in the
globally-imported `Components.Shared` namespace). Do not hand-roll the version lookup
inline — use the component so every module's version reads identically.

This is a **canonical rule, enforced by `tools/validate-module-package.ps1`**: a module
page that omits the version display is non-conformant and is rejected at validation.

## Module Enablement

Module enablement is stored in the `module_enablement` table (columns: `module_id`,
`enabled`, `updated_at`) in the config database, accessed via
`ModuleEnablementRepository`. The config database is the file `ConfigStore:Path`
names in the instance's `appsettings.json` (one file shared by both instances), or
the instance's own `config/exchangeadmin.db` when that key is not set.

Row semantics:

- No row for a module: the descriptor `EnabledByDefault` value is used.
- Store unreadable: all non-system modules are disabled fail-closed.
- System modules are always enabled regardless of the store.

At startup, `SeedMissingModules()` performs a non-destructive pass that inserts a row
for every catalog module that is not a system module and has no row yet, using its `EnabledByDefault` value. It
uses `INSERT ... ON CONFLICT DO NOTHING`, so existing rows are never overwritten. Reads
at startup do not write; seeding is an explicit call, not a side-effect of reading.

Enablement is runtime-configurable from the admin UI. It does not require an app
pool restart.

## Section Access

Section access is stored in the `section_access` table (columns: `policy_alias`,
`group_value`, `group_display_name`) in the config database, accessed via `SectionAccessRepository`.
A `section_access_present` marker row distinguishes "configured-but-empty" from
"never configured".

Semantics:

- No rows and no marker: a legacy `Security:SectionAccess` block in appsettings is used
  when there is one. Otherwise fail-closed permissions deny access; non-fail-closed
  permissions fall back to `Security:AllowedGroups`.
- Configured-but-empty (marker present, no rows): all access is denied. This is
  intentionally different from unconfigured — an operator who saves an empty group list
  is making an explicit deny-all decision.
- Store unreadable: fail-closed for all sections.

Operators manage these groups on the module config page. Every policy alias in
the module descriptor appears in that UI.

## Module Configuration

Module configuration is stored in the `module_config` table in
the config database, accessed via `ModuleConfigRepository`. There are no
per-module JSON files. Access it through `ModuleConfigService`:

```csharp
public string? GetValue(string moduleId, string key);
public int? GetSecretId(string moduleId, string key);
public string SecretIdFieldName(string name);
public Dictionary<string, string> GetModuleConfig(string moduleId);
public bool TryGetModuleConfig(string moduleId, out Dictionary<string, string> config);
public bool IsModuleConfigured(string moduleId);
public ModuleConfigUpdate UpdateModuleValues(string moduleId, IReadOnlyDictionary<string, string> values);
public ModuleConfigSaveOutcome SaveChangedValues(string moduleId, IReadOnlyDictionary<string, string> loaded, IReadOnlyDictionary<string, string> wanted, CancellationToken cancellationToken = default);
public ModuleConfigSaveOutcome CompareChangedValues(string moduleId, IReadOnlyDictionary<string, string> loaded, IReadOnlyDictionary<string, string> wanted);
public bool HasConfigFile { get; }
public bool IsCorrupt { get; }
public bool HasModuleConfigFile(string? moduleId);
public bool IsModuleCorrupt(string? moduleId);
public event Action<string>? ConfigSaved;
```

Rules:

- `HasConfigFile` and `IsCorrupt` are aggregate views across all modules (they call
  the per-module methods with a null module id). For a specific module's state, use
  `IsModuleCorrupt(moduleId)` and `HasModuleConfigFile(moduleId)`. Treat
  corrupt state as fail-closed for privileged operations.
- `GetValue` and `GetModuleConfig` answer an unreadable store as they answer an unset
  key (null, an empty dictionary). Where the two must be told apart, use
  `TryGetModuleConfig` or `IsModuleCorrupt`.
- A secret ID is read with `GetSecretId(moduleId, key)` and nowhere else: it answers the
  whole number above zero the setting holds, or null. A message that names the field
  takes the name from `SecretIdFieldName(name)`.
- Temporary: beside each `DelineaSecretId` and `GraphDelineaSecretId` field the catalog
  adds an optional Delinea Platform counterpart (`PlatformDelineaSecretId`,
  `PlatformGraphDelineaSecretId`, label ending "(Delinea Platform)"). An instance that
  is on the Delinea Platform reads its secret IDs from those fields only. A module does
  not declare or read them itself; `GetSecretId` and `SecretIdFieldName` choose the
  field. The Platform fields are removed after the cutover.
- Required config missing means the operation must not proceed.
- Writes name their keys. `UpdateModuleValues` upserts only the keys given;
  `SaveChangedValues` (the settings pages' saves: Module Configuration, the Exchange Online
  connection and the directory-read secret) writes only the keys an admin
  changed, each compared under the write lock with the value the page loaded.
  `CompareChangedValues` makes the same compare under the same lock and writes nothing: a save
  that writes two stores in turn runs it before the first write, so a conflict in the second
  refuses the whole save rather than leaving half of it (the directory-read secret beside the
  protection rules, aud-a28r). There is no
  public whole-module replace: the shared config database is written by both instances, and
  replacing a module's whole config from a caller's copy reverts what the other wrote
  (aud-a28n, aud-a26k).
- Do not store secrets in module config.
- For values that need immediate runtime effect, read from `ModuleConfigService`
  at operation time or subscribe to `ConfigSaved` and invalidate caches.

## Credential Isolation

Every module that needs privileged credentials must use a module-specific
Delinea Secret Server record.

Use `ModuleCredentialService` for username/password/domain credentials:

```csharp
public Task<(string username, string password, string domain)?>
    GetCredentialsAsync(string moduleId, string purpose, CancellationToken cancellationToken = default);
```

`LookupCredentialsAsync` answers the same credentials with the reason when there
are none (`ModuleCredentialFailure`: the config is unreadable, the Secret ID is not
set, the secret was not returned).

Example:

```csharp
var creds = await _moduleCredentials.GetCredentialsAsync("DhcpAuthorization", "DHCP authorization");
if (creds is null)
{
    return new DhcpOperationResult { Success = false, Message = "Enterprise Admin credentials unavailable from Delinea." };
}
```

Credential rules:

- Declare the credential config field in the module descriptor. Use
  `GraphDelineaSecretId` for modules that consume Graph API credentials and
  `DelineaSecretId` for modules that consume AD or Exchange credentials.
- Never use a global Delinea secret for module work.
- Never borrow another module's secret.
- Never fall back to app pool identity for privileged operations.
- Never store credentials in `appsettings.json`, module config, source, tests,
  logs, or deployment scripts.
- Missing credentials must fail closed.
- Secret Server records must be directly readable by the Delinea API bootstrap
  credential. They must not require checkout, approval, or user interaction.

### Graph Credentials

Graph modules must use a module-specific Delinea secret containing:

- `Tenant ID`
- `Application ID`
- `Client Secret`

Graph helper:

```csharp
public sealed class GraphTokenClient
{
    public bool IsConfigured { get; }
    public GraphTokenClient(string tenantId, string clientId, string clientSecret, HttpClient httpClient);
    public Task<JsonDocument?> GetAsync(string endpoint, CancellationToken cancellationToken = default);
    public Task<JsonDocument?> PostAsync(string endpoint, object? body = null, CancellationToken cancellationToken = default);
    public Task<bool> PostNoContentAsync(string endpoint, object? body = null, CancellationToken cancellationToken = default);
    public Task<bool> PatchAsync(string endpoint, object body, CancellationToken cancellationToken = default);
    public Task<bool> DeleteAsync(string endpoint, CancellationToken cancellationToken = default);
}
```

Each has a `...WithStatusAsync` form (`GetWithStatusAsync`, `PostNoContentWithStatusAsync`,
`PatchWithStatusAsync`, `DeleteWithStatusAsync`) that also returns the HTTP status. Use
it wherever the result is reported to a user: the plain forms answer a failure and
"no content" alike.

Required construction pattern - the shared `GraphClientFactory`, never a copy of the secret read in the module:

```csharp
public MyModuleService(GraphClientFactory graphClients) => _graphClients = graphClients;

public bool IsAvailable => _graphClients.IsConfigured("MyModule");

private async Task<GraphTokenClient> GetGraphClientAsync() =>
    (await _graphClients.GetClientAsync("MyModule")).ClientOrThrow("My Module");
```

`GetClientAsync` takes the module's own id and reads that module's `GraphDelineaSecretId` through
`ModuleConfigService.GetSecretId`. It returns the client, or
no client and the reason (Secret ID not set, secret not returned, secret short of a field). `ClientOrThrow` turns the
reason into the message the page shows; a service that reports a refusal another way reads `Client` (the reason is in
`Failure`; the services that do this today read `Client` only and refuse in one sentence for every reason).

Four existing services do not use the factory, each for a difference of its own: Cloud Password Reset keeps its client
five minutes; the protected-principal Graph SID source reads another setting and keeps its client; the True Last Logon
cloud half and Defender for Endpoint Devices build another client type. They are not a pattern for a new module.

Rules:

- Each module should have its own Entra app registration with least-privilege
  permissions.
- Reusing an app registration is allowed only when the operator explicitly
  configures the same secret ID on each module.
- Do not fall back to another module's Graph config.
- Do not cache unconfigured clients.
- Do not log raw token endpoint bodies or client secrets.
- Graph endpoints passed to `GraphTokenClient` must start with `/`, for example
  `/identity/conditionalAccess/namedLocations` -- **with one exception: an
  `@odata.nextLink` returned by Graph may be passed through absolute and
  unmodified.** Nothing else absolute is accepted; the client checks scheme,
  host and the `/v1.0` base path and refuses anything else before it acquires a
  token. Do not re-encode a continuation token before passing it: a re-escaped
  skiptoken is not the token the service issued.
- OData filter values must be escaped and the final query string must be
  URI-encoded. `ODataLiteral.String(value)` gives a value quoted and encoded.
- Follow `@odata.nextLink` for list operations that can return more than one
  page. **These two rules used to contradict each other** -- a nextLink is
  absolute, so no module could obey both -- which is why
  `M365GroupManagementService` and `NamedLocationsService` each hand-strip the
  base URL to satisfy them. New code should pass the nextLink straight through.

## Protected Principals

Any module that modifies a user, mailbox, group membership, identity state,
access state, password, token/session state, or directory attribute must check
protected principals before writing.

**Three modules are named scoped exceptions. Do not
conflate them, and do not read a new module into any** -- all come from owner
rulings recorded in `.agents/decisions.md` and carried by
`docs/ProjectConstitution.md`, which is the authority:

- **Self-Service Groups** does not consult Protected Group TARGETS (2026-08-31).
  It still checks the MEMBER being added or removed.
- **Comms-10k** consults NEITHER -- no member check and no write-target check
  (2026-09-30). It is the app's broadest exemption: the module exists only to
  replace the membership of one broadcast list that carries recipient counts past
  Microsoft's per-message limits, membership of it grants access to nothing, and
  the member check cost a runspace and an AD-module import per member. It is
  correspondingly absent from `ModuleConfig.razor`'s servicer opt-in set, because
  there is no gate for a servicer grant to override.
- **Conference Rooms** runs no protected-principal check of any kind -- not on the
  room mailbox it writes, not on the room-list group it adds a room to, not on any
  member (2026-10-26 and 2026-11-03). Its writes stay bound to the room mailbox and
  the room's AD account; that binding is not a protection check. It is absent from
  the servicer opt-in set as well.

A new module gets no exemption by resemblance. If you believe yours should
be exempt, that is an owner decision and a new `.agents/decisions.md` entry.

Relevant types:

```csharp
public sealed record ResolvedDirectoryPrincipal(
    string Source,
    string DisplayName,
    string UserPrincipalName,
    string? SamAccountName,
    string? PrimarySmtpAddress,
    string? DistinguishedName,
    string? ObjectGuid,
    string? EntraObjectId,
    Guid? ExchangeGuid = null,
    string? ObjectSid = null,
    bool? ExistsOnPrem = null);

public sealed record ProtectedPrincipalResult(
    bool IsProtected,
    bool CheckFailed,
    string Reason,
    string[] MatchedRules);

public Task<ProtectedPrincipalResult> CheckAsync(ResolvedDirectoryPrincipal target);
```

A write to an Entra user goes through the one gate for it,
`ProtectedPrincipalServicing.ForCloudUserAsync(protection, servicers, entraObjectId,
userPrincipalName, actingUser, moduleId)`: it resolves the user, runs the check and
answers a `CloudUserDecision` whose `Refusal` is `None` only when the write may
proceed. Do not resolve the user and call `CheckAsync` by hand. A write to a mailbox
takes the `ValidatedMailbox` the check returns and binds to it
(`ExchangeServiceBase.BindValidatedMailbox` / `ReadValidatedMailbox`).

Required pattern for identity writes:

1. Resolve the user or object.
2. Bind the operation to immutable identity data, such as DN plus ObjectGUID or
   Graph object ID.
3. Check `ProtectedPrincipalService.CheckAsync`.
4. If `CheckFailed`, stop and report a fail-closed error.
5. If `IsProtected`, stop and audit the blocked attempt. The one exception: in a
   module on the servicer list (`ModuleConfig.razor`), an operator who holds that
   module's servicer grant proceeds, and the audit row carries the servicer note.
6. Re-read the object by the bound immutable identity.
7. Verify the immutable ID still matches.
8. Re-check authorization: the last thing awaited before the write is sent, after
   every read that prepares it.
9. Apply the write.

Step 8 is the Constitution's rule: nothing that takes time or can change the
outcome stands between the re-check and the write. That includes what the write
itself waits for: a pooled Exchange Online connection, a Graph client and its
access token, a directory session, a throttle slot. A page cannot ask after those,
so wherever the write is inside a service the page hands the service its check and
the service asks it there, through `AuthorizationRecheck`: a check that is missing,
throws or does not answer within its bound refuses, and nothing is written.

### Bringing a write to the rule

The re-check asks everything the write was allowed on, afresh, as one call: the
policies, whatever else the module allowed it on (a level, another module's kill
switch), and - for a protected target - whether the operator may still service it.
The pieces are all in `Services/AuthorizationRecheck.cs`; there is no other way to
make the re-check, and a second copy of any of them is a defect.

The pieces:

- `WritePermission` - what the write needs of its operator. Built once, by the
  page, from what its first check uses:
  `new WritePermission(AuthStateProvider, AuthorizationService, Revocation, Logger, "an unblock")`,
  then `.Requiring(policy, denied, auditDetail)` for each policy (`denied` is what
  the operator is shown, `auditDetail` what the row records; a permission that names
  no policy throws when asked, which refuses), and `.Also(ask => ...)` for anything
  else the write is allowed on. An `Also` requirement is handed a `WriteAsk` (the
  operator as read for this ask, and `Holds(policy)`), answers null or a
  `WriteRefusal`, runs on the thread pool and must only read. The module's own
  enablement needs no entry: a policy fails while its module is disabled
  (`GroupAuthorizationHandler`). Another module's kill switch does need one (the
  Event Log's undo adds the AD Attribute Editor's).
- `WritePermission.AskOperatorAsync()` -> `OperatorRecheck(Operator, Refusal)`,
  `Granted`: the page's own early ask, before the target is known. It authorizes no
  write, and no service may call it (tripwire
  `PageAuthorizationRecheckTests.NoServiceAsksAPermissionOnItsOwn_OnlyAnAuthorityThatAccountsForTheTarget`).
- `TargetProtection` - what the protected-principal check found of the target:
  `NotProtected`; `NotAPrincipal(why)` for a write whose target the check does not
  cover (the reason is required, so leaving the target out cannot happen by
  omission); `Protected(servicers, moduleId, matchedRules, qualifier, notServiced)`.
  The target's protection is decided once, by the check; WHO MAY SERVICE it is
  decided again at every ask, from the servicer entry as it stands then. Built for an
  Entra user by `ProtectedPrincipalServicing.CloudUserDecision.ForRecheck(servicers, moduleId, protectedRefusal)`
  (with `.ProtectedRefusal(shown)` for the gate's own refusal, so both are recorded
  alike), for Blocked Senders by `BlockedSenderGateDecision.Protection`, and by the
  AD Attribute Editor's save from its own check's matched rules.
- `WritePermission.ForTarget(TargetProtection)` -> `WriteAuthority`: the only way
  to get one, so no authority exists that has not stated its target.
- `WriteAuthority.AskAsync()` -> `WriteRefusal?` (null: the write may go), and
  `WriteAuthority.ServicedNote`: the note of the last ask that allowed, naming the
  grant that held then; null for a target that is not protected.
- `AuthorizationRecheck.RefusalAsync(WriteAuthority?, ILogger, write)` - the
  service's last step: an authority not handed over (null) refuses, and the refusal
  is marked `AtRecheck`. The older overload taking `Func<Task<string?>>` is kept for
  `MailboxPermissionService` only; new code does not use it.

One ask, in order: the circuit's revocation mark (`CircuitRevocation.IsRevoked`) ->
the operator read afresh (`GetAuthenticationStateAsync`) -> each policy -> each
`Also` -> the target's servicer decision -> the revocation mark again. A circuit
marked revoked is refused in the first policy's `denied` words. The ask is started
with `Task.Run` and awaited for at most `AuthorizationRecheck.Bound` (30 seconds),
so a store read that blocks is bounded too. An ask that throws, does not answer in
time, or meets a policy that failed because the authorization store could not be
read (`AuthorizationStoreUnreadable`) could not be made: it refuses with
`AuthorizationRecheck.UnreadableNothingWritten` ("Authorization could not be
re-checked. Nothing was written."), `CouldNotBeMade` true. An ask abandoned at the
bound only read; it ends late and changes nothing, because `ServicedNote` is set by
the caller that waited.

A permission is bound to the signed-in account of its first ask (its `PrimarySid`
account SID, as the session revalidation reads it): every later ask through it or
anything built from it (`Requiring`, `Also`, `ForTarget`, the service's and the
pool's asks) that reads a different account refuses with
`AuthorizationRecheck.AccountChanged`, `RefusedAt` `AccountChanged`, and a signed-in
principal with no usable account SID is an ask that could not be made. So build a
new `WritePermission` for every click, never one kept across clicks.

The page, for every write:

1. Build the `WritePermission`.
2. `AskOperatorAsync()`; refused -> record the refusal (below) and stop.
3. The ticket (`TicketGate.CheckAsync`).
4. The protected-principal check of the target; a protected target the operator
   may not service, an ambiguous or failed check -> stop.
5. `authority = permission.ForTarget(...)` from what the check found.
6. `await authority.AskAsync()` again: the check took time.
7. Call the service with `authority`. A refusal the service returns (its
   `RecheckRefusal`) is recorded exactly as the page's own.
8. The success row's serviced note is `authority.ServicedNote`, read after the
   service returns, in `extra` (`ProtectedPrincipalServicing.Extra(note)`), never in
   `errorDetail`.

A page test must set the page's `Revocation`: without it the ask throws inside and
comes back as "could not be re-checked", which looks like a logic failure.

**A Graph write** (`IntuneDeviceService.WriteAsync` is the model): get the client,
`var token = await client.TakeTokenAsync()` (a `GraphTokenClient.TokenInHand`,
renewed if it is near expiry), then `AuthorizationRecheck.RefusalAsync(authority, ...)`,
then send with that token: `client.DeleteWithStatusAsync(endpoint, token)` or
`client.PostNoContentWithStatusAsync(endpoint, body, token)`. Nothing is fetched
between the ask and the request, so what throws from the send is the request
itself. A `TakeTokenAsync` that fails is before any send: "not sent", never
"outcome unknown". DELETE, POST and PATCH have a token-in-hand form
(`PrepareDelete`, `PreparePostNoContent`, `PreparePatch`; `PreparedWrite.SendForDocumentAsync`
for a POST whose answer is read, as Named Locations' create reads it); a write sent another
way gets one added to `GraphTokenClient` beside them first.

**An Exchange write** (`BlockedSenderService.UnblockAsync`): hand the ask to
`ExchangeServiceBase.RunAsync` as `beforeFirstCommand`, which awaits it with the
pooled connection held, before the operation runs, on every attempt, so a retry on
a fresh connection asks again. Keep the `WriteRefusal` in a local for the page:
`beforeFirstCommand: async () => (refused = await AuthorizationRecheck.RefusalAsync(authority, _logger, "an unblock"))?.Message`.
A refusal ends the call as a failed result carrying the message; nothing ran on the
connection. `beforeFirstCommand` asks once per attempt, not once per command: an
operation that sends several write commands in one run is asked once for all of
them, which is not the rule (see multi-write below).

**An AD write** (`ADAttributeEditorService.SaveAndAuditAsync`): the service takes
the `WritePermission`, not an authority, because what it adds depends on what its
preparation found. After the credentials, the throttle slot and the
`Task.Run` of the preparation (session opened, object re-read by its bound identity
and verified, changes worked out), it adds its own requirement with `.Also(...)`
(the level of the attributes actually changing, by the levels read afresh), calls
`ForTarget(...)` itself (`TargetProtection.Protected(...)` for a protected account,
otherwise `NotProtected`), asks with `AuthorizationRecheck.RefusalAsync`, and only
then starts the `Task.Run` of the prepared write. Nothing is awaited between the ask
and that `Task.Run`. A caller that writes through the save on another module's
authority hands the save its own permission with its extras added
(`ADAttributeEditorUndoService`: the Event Log's policies plus the AD Attribute
Editor's kill switch).

**A multi-write operation** (`MfaResetService`): before EACH write, take the token
and ask again (`TakeTokenAsync`, then `RefusalAsync`), so nothing written earlier
carries authority to the next. A refusal before the first write is the refusal
itself: nothing was written, the result carries it as `RecheckRefusal`, and the page
records it as a refusal. A refusal after at least one write is never a success and
never "nothing was written": the result is a part-way result that opens "MFA reset
stopped part-way: the operator's permission to reset could no longer be confirmed
(...)" - giving "Authorization could not be re-checked" for an ask that could not be
made - and then says what became of every item. For Exchange, one `RunAsync` per
write, each with its own `beforeFirstCommand`; `allowRetry` stays false for an
operation that writes more than once (`RunAsync`'s own rule).

**A queued job** has no circuit and no `WriteAuthority`. What exists: at submit, the
page saves a `JobAuthorizationSnapshot` (the submitter's satisfied groups for the
module's main permission, and with `WithGranular` for each permission marked
`RequiredByJobs`). Before every row the runner (`BulkJobService`) asks
`IJobAuthorization.Check(job)` (`JobAuthorization`): the module is in the catalog
and enabled, the snapshot is present and for this module's section, and a group
captured at submit is still allowed for the main permission and for each
`RequiredByJobs` permission. Anything it cannot establish refuses (`JobRefusal`),
and the row goes to `processor.RefuseRow`, which records the refusal and does none
of the row's work. It re-checks the captured decision against the section's groups
as they stand now; it does not see a change to the submitter's own membership. What
a job must do: mark the permissions its rows need `RequiredByJobs`, save the
snapshot with `WithGranular` at submit, run its own protected-principal check for
each row, and where a row's write follows awaited preparation, hand the runner's
check to the service as its last step (`Comms10kReplaceProcessor`:
`() => _authorization.Check(job) is { } refusal ? Denial(refusal) : null`).
`JobAuthorization` decides no servicer grant, and no job today writes a protected
target under one; a module whose job would has no piece for it yet and must plan
one.

**What a refusal records.** A `WriteRefusal(Message, RefusedAt, AuditDetail,
AtRecheck)` is recorded and announced by WHAT refused, the same way wherever in the
flow it was found. Its row: `errorDetail: refusal.Recorded`, `extra: refusal.Extra()`,
which gives `refusedAt` (the step: `WriteRefusal.AuthorizationStep` "Authorization"
for a policy, a revoked circuit or a check that could not be made;
`WriteRefusal.ProtectedPrincipalStep` "ProtectedPrincipalCheck" for a protected
target the operator may not service; a module's own step for its own requirement,
such as the AD Attribute Editor's "LevelCheck"), `mutationAttempted: false`, and
`foundAtRecheck: true` when it was found after the write's first check. It carries
no serviced note. It is announced to the administrators when `refusal.OfTheTarget`
(an attempt against a protected target) and not for a refused or uncheckable
permission. The fields come from `SelfGrantRefusalRecord.RefusalExtra` inside
`Extra()`; a `"refusedAt"` key written by hand fails the tripwire
`SharedPieceTripwireTests.NoRefusalRow_IsBuiltByHand`.

**The ticket is not re-asked.** The ticket recorded is the sanitized string the
operator typed (`TicketGate.Sanitize`), fixed at the click, so it cannot change
between the click and the write. Where a ticket lookup is registered
(`ITicketLookup`, the ServiceNow check) the ticket's state there can change in
that time, and the re-check does not ask it again.

A page's early asks are in addition to the re-check before the write (step 8 of
the order for identity writes above), never instead of it.

The modules brought to this so far are Blocked Senders, MFA Reset, Risky Users,
Intune Devices, AD Attribute Editor with its undo from the Event Log, Named Locations, DHCP
Authorization, Cloud Password Reset, Out of Office, M365 Group Management, Message Analysis's
detail-export job submission (its snapshot taken in the ask, of the operator as read there) and AD Group
Management (a member's add and removal, one at a time or in a batch; a protected member's servicer grant is a
requirement added with `.Also`, the protected group's is the target) and Self-Service Groups (the same writes; it
consults no Protected Group Targets, so a protected member is the write's target) and Licensing Updates (each
account's write in a run, the run stopped at a refusal of the operator's permission; a protected account is the
write's target) and Account Lockout Remediation (the one remote logoff command of an execute request; each
protected user a servicer logs off is a requirement added with `.Also`) and Migration's mailbox and batch actions
(Complete, Pause, Resume and Clear of one mailbox or of a selection, and the batch toolbar's Complete, Schedule, Stop,
Resume, Delete and Remove completed, each write asked through `CommandRecheck` and a run stopped at a refusal of the
operator's permission; its approval, whose up to seven writes in one pooled run each ask on the issuing thread
through `RefusalAtTheCommand`; its report export job submission, as Message Analysis's; and its creates, single and
from a file, whose `New-MigrationBatch`, `Start-MigrationBatch` and auto-complete `Set-MigrationBatch` each ask through
`RefusalAtTheCommand` after the protection and name checks, a refusal after the batch was made reported as the partial
create it is, and each serviced protected mailbox's grant a requirement added with `.Also`)
and Calendar Permissions (each cloud and on-premises Set, Add and removal, single change and CSV row, asked at the
command through `CommandRecheck`; its target from `PermissionValidator.ProtectionForRecheck`) and Mailbox Permissions
(Full Access, Send As and each side of a Send As on a synced mailbox, cloud and on-premises, single change and CSV
row, each asked at its own command through `CommandRecheck`; a refusal after a write of the same change leaves that
write standing and said, never "nothing was written"; its target as Calendar Permissions') and Emergency Disable
(each of a disable's up to six writes - the on-premises disable, the password reset, the lockdown move, the stamp,
the cloud disable and the revoke - asked as its last step, with one more ask before the run goes on record; a refusal
at the first write closes the run's begun row with its own closing row, nothing attempted and no notice, and one after
a write ends the run as every run that wrote ends, the writes not sent shown not made with the cause; Sign out
again's revoke asked the same way) and Conference
Rooms (the page's first ask of every click, which is the only ask of a job's cancel and removal, nothing awaited between it and the write; the single-room Room Finder apply's Set-Place, City/State/Country,
time zone, working hours and its room list's create and add (cloud or on-premises), and the single-room Room Type apply's every write - each Exchange Online write of its
pooled run, a synced room's mail tip on-premises and its tag - each asked at its own command through `CommandRecheck`,
its target `TargetProtection.NotAPrincipal`; and both CSV applies' job submission, asked through
`AuthorizationRecheck.SendAsync` as the last step before the enqueue, the job's owner and snapshot from the account that
ask read) and Comms-10k (its replace's job submission, asked through `AuthorizationRecheck.SendAsync` as the last
step before the enqueue, the job's owner and snapshot from the account that ask read; and a job's cancel and removal,
each asked again at the job store's write through `SendAsync`; no protected-principal check of either kind,
`TargetProtection.NotAPrincipal`) and the three administration pages, whose writes go to the app's own configuration store, each through
`AuthorizationRecheck.SendOnPoolAsync` with `TargetProtection.NotAPrincipal` after everything it needs was read,
confirmed and built, the page's first ask kept so a refused operator causes no read, directory lookup or vault read:
Exchange Online Config (the status save, the connection save, and the connection pool's drain after it as a write of
its own), Admin Settings (module enablement, the log level, the protection rules and each Secret ID after them, the
Secret ID's vault comparisons made before its ask) and Module Configuration (the configuration values and the
attribute allowlist on the `AdminSettings` policy or the module's admin grant - `WritePermission.RequiringEither`
over `ModuleAdminAccess`, a grant the directory cannot confirm being a check that could not be made - and module
status, section access with its group display names asked again as a second write, and module admins after the
directory confirmation, on the policy), and the Verify actions of Admin Settings and Module Configuration (the page
asks the click's permission, Replace before its directory lookup, and hands the service a `WriteAuthority`; each
attempt of an action - the retry after the ignore list changed included, whose first attempt the store rolled back
whole - and each press's record is asked through `SendOnPoolAsync`). Every other
mutating module is to be taken as not yet brought to it until it is added to that
list: in the ones read when the list was written, awaited work still stood between
the last check and the write, or one check covered several writes, and no complete
audit of every write has been made. A new module follows the order above, not an
existing page.

Ambiguous lookup results must fail closed.

## Exchange PowerShell Modules

Exchange-backed modules should use a dedicated service class. For Exchange
Online or on-prem Exchange operations, inherit from `ExchangeServiceBase` when
appropriate.

Important helpers:

```csharp
protected Task<PermissionResult> RunAsync(
    Action<PowerShell, ConnectionErrorTracker> operation,
    Func<(string message, string? detail)>? successFormatter = null,
    bool allowRetry = false,
    CancellationToken cancellationToken = default);

protected Task<T> RunPooledQueryAsync<T>(
    Func<PowerShell, ConnectionErrorTracker, T> query,
    bool allowRetry = false,
    CancellationToken cancellationToken = default);

protected Task<T> RunPooledReadAsync<T>(
    Func<PowerShell, ConnectionErrorTracker, T> read,
    CancellationToken cancellationToken,
    bool allowRetry = false);

protected static Collection<PSObject> Invoke(
    PowerShell ps,
    ConnectionErrorTracker tracker);

protected static Collection<PSObject> InvokeOptional(
    PowerShell ps,
    ConnectionErrorTracker tracker);
```

Rules:

- Use `RunPooledReadAsync` for an Exchange Online read that writes nothing; it may
  be cancelled between its commands.
- Use `RunAsync` for Exchange Online writes, or `RunPooledQueryAsync` for a call
  that returns a value and may write.
- Pass the `ConnectionErrorTracker` to `Invoke`/`InvokeOptional`.
- Do not reintroduce thread-static connection-error tracking.
- For on-prem operations, use the module's Delinea credential path.
- Add timeouts/retry behavior when opening on-prem sessions.
- Audit partial success accurately when multiple backend steps are required.

## Active Directory Modules

AD modules should follow the explicit credential pattern already used by
module-scoped AD services:

- Take the runspace from `DirectorySessionPool.DefaultRunspace()`; do not build a
  session state by hand.
- Import the `ActiveDirectory` module into it with
  `ActiveDirectoryModuleImport.Import(ps)`; do not add `Import-Module` by hand.
- Build the `PSCredential` from the module's Delinea secret with
  `VaultCredential.ToPSCredential(username, password, domain)`.
- Pass `-Credential` to AD cmdlets.
- Prefer `-Identity` for bound-object operations.
- Escape LDAP filter values with `ProtectedPrincipalService.EscapeLdapFilter(value)`
  when a filter is required.
- Treat multiple matches as ambiguous and fail closed.

AD write rules:

- Re-read by DN or object GUID immediately before write.
- Verify ObjectGUID if available.
- Use one atomic cmdlet call where possible.
- If multiple calls are unavoidable, audit/report partial completion.
- Never write security-sensitive attributes through a generic editor unless a
  dedicated reviewed module owns that behavior.

## Ticket Handling

Mutating modules should require a ticket number unless explicitly approved as an
audit-only exception.

UI rules:

- The ticket input is the shared box, `<TicketBox @bind-Value="ticketNumber" ... />`
  (`Required="false"` where the ticket is optional). It binds on input and hands
  the page the ticket already sanitized. Do not write an `<input>` for a ticket.
- A button the ticket enables uses `TicketGate.IsPresent(ticketNumber)`.
- Capture the ticket into a local variable before confirmation/write.
- Before the write, pass it through the shared gate and stop on a refusal:
  `if ((await Tickets.CheckAsync(ticket)).Refusal is { } refusal) { ... }`
  (`required: false` where the ticket is optional). Show and audit `refusal` as given.
- Use the captured ticket for execution and audit.
- Do not execute against mutable form fields after a confirmation dialog.

ServiceNow validation is not part of the default module contract, and a page
never calls ServiceNow itself. The gate asks the one registered `ITicketLookup`
(today ServiceNow, which passes every ticket unless `ServiceNow:Enabled` is on).

Existing modules that differ, none a pattern for a new module:

- Comms-10k writes its own optional ticket `<input>`, bound to a property that locks
  while a confirmation stands; its check is the gate's.
- BitLocker Recovery and Cloud Password Reset check the ticket in their services
  through `ITicketValidator`, which applies the gate's presence rule and then the
  module's own `ValidateTickets` setting.
- Account Lockout Remediation, Emergency Disable, the Message Trace report
  download, Migration create and the Conference Rooms bulk job row check presence
  only (`TicketGate.Problem` / `IsPresent`) in their services; the lookup is not
  asked on those paths.

UI labels should say `Ticket Number` unless ServiceNow validation is explicitly
part of the request. Do not label the field `ServiceNow` just because tickets
are collected for audit.

## Auditing

Use `AuditService` for business audit records. The audit log is intended to
answer: who did what, to which target, when, from where, with what result, and
under which ticket.

Generic module audit API:

```csharp
public void LogModuleAction(
    string performedBy,
    string ipAddress,
    string action,
    string category,
    string target,
    bool success,
    string ticketNumber = "",
    string? errorDetail = null,
    Dictionary<string, object?>? extra = null);
```

Lookup audit API:

```csharp
public void LogLookupAction(
    string performedBy,
    string ipAddress,
    string action,
    string target,
    bool success,
    string? errorDetail = null,
    string ticketNumber = "",
    Dictionary<string, object?>? extra = null);
```

A refusal's row carries the step that refused and that nothing was attempted. Those
two fields come from `SelfGrantRefusalRecord.RefusalExtra(step)`, passed as `extra`;
do not write the `refusedAt` and `mutationAttempted` keys by hand.

Audit rules:

- Audit all mutating successes.
- Audit mutating failures.
- Audit authorization denials for mutating actions.
- Audit protected-principal blocks.
- Include previous and new values for data changes when safe.
- Do not include secrets, tokens, raw auth responses, or raw PowerShell output.
- Catch and log audit failures separately; an audit write failure must not
  change the result of an already committed backend write.

## Operation Tracing

Use `OperationTraceService` for backend diagnostic transcripts. Trace records
are separate from the business audit log.

API:

```csharp
public OperationScope BeginOperation(
    string module,
    string action,
    string actor,
    string ipAddress,
    string? target = null,
    string? ticket = null,
    IReadOnlyDictionary<string, object?>? details = null);

public void Step(
    string stage,
    string result = "Success",
    string? backend = null,
    string? command = null,
    string? target = null,
    IReadOnlyDictionary<string, object?>? details = null,
    Exception? exception = null);

public sealed class OperationScope : IDisposable
{
    public string OperationId { get; }
    public void Complete(bool success, string? message = null, Exception? exception = null);
}
```

`OperationScope` only owns operation lifetime and completion. It does not have a
`Step` method. Always call `_operationTrace.Step(...)` on the injected
`OperationTraceService`. A scope disposed without `Complete` is recorded as failed.

Opening a scope is for a module that wants a multi-step transcript. Few do today
(Blocked Senders, Conference Rooms, the AD Attribute Editor undo, Account Lockout
Remediation, Emergency Disable, Licensing Updates). Every other module's trace is
the operation `AuditService` opens for each audit row it writes when none is open.

Pattern:

```csharp
using var scope = _operationTrace.BeginOperation(
    "MyModule",
    "UpdateThing",
    currentUser,
    clientIpAddress,
    target: targetId,
    ticket: ticket);

try
{
    _operationTrace.Step("ValidateInput");
    _operationTrace.Step("CredentialLookup", backend: "Delinea");
    _operationTrace.Step("BackendWrite", backend: "ActiveDirectory", command: "Set-ADUser", target: targetId);
    scope.Complete(true);
}
catch (Exception ex)
{
    _operationTrace.Step("BackendWrite", "Failed", backend: "ActiveDirectory", exception: ex);
    scope.Complete(false, "Update failed", ex);
    throw;
}
```

Trace rules:

- Trace backend milestones, not routine UI state.
- Keep trace details sanitized.
- Never log passwords, tokens, client secrets, raw API payloads, raw auth
  responses, or raw PowerShell streams.
- Prefer command name, backend, target, counts, duration, and sanitized result.

## Notifications

Notification is mandatory. The policy (when a module must notify, and whom) lives
in one place: `docs/ProjectConstitution.md` §Notifications.
Read it before adding or changing notification behavior.

Use the existing shared `Services/EmailService.cs` — inject it and call its
methods. Do not build a module-specific mailer, SMTP client, or message template;
all notification goes through this one service so configuration, throttling, and
sanitization stay in a single place.

- Admin notification / security-read alert: `EmailService.SendAdminNotificationAsync(...)`.
  Use the `IReadOnlyDictionary<string,string> details` overload for arbitrary
  module data. The other overload takes a mailbox, an affected user and a
  permission type; only Mailbox Permissions, Calendar Permissions and
  `PermissionChangeNotifier` call it.
- Affected-user notification on a mailbox permission change:
  `EmailService.SendUserNotificationAsync(...)`. Other changes have their own
  methods (`SendGroupMembershipUserNotificationAsync`,
  `SendDeviceActionUserNotificationAsync`, `SendOofNotificationAsync`).

If `EmailService` lacks a shape a new module needs, the module cannot ship that feature
as written: an isolated module may use only what the host exposes today, and adding an
overload is a host change only the repo owner makes, as a separate change with its own
test, before a module may depend on it (`.agents/decisions.md` 2026-10-22). Never notify
from the module to work around a missing shape. Notification failure must not
change or mask the backend result — `EmailService` already catches and logs; keep
the call off the operation's success path.

## File Uploads

If the module accepts uploaded files:

- Set an explicit max upload size.
- Prefer streaming and in-memory parsing.
- Use CsvHelper for CSV files with quotes, commas, or newlines.
- If a library requires a temp file, use a unique file in the OS temp directory.
- Delete temp files in `finally`.
- Log delete failures.
- Do not store uploads in the publish folder, config folder, audit folder, or
  source tree.
- Validate headers exactly and report missing/ambiguous headers clearly.
- Enforce row limits for bulk operations. A bulk CSV is read with
  `BulkCsvRowLimit.ReadRowsAsync<T>(stream)`, which stops one row past the cap of
  200 (`BulkCsvRowLimit.MaxRows`).

## UI Standards

ExchangeAdminWeb is an internal operations tool. UI should be compact, direct,
and task-focused.

Rules:

- Build the real workflow as the first screen.
- Do not create landing/marketing pages.
- Use existing Bootstrap styling and page patterns.
- Keep panels compact.
- Keep long result tables scrollable.
- Use sticky action panels for long workflows.
- Avoid explanatory architecture text in the UI.
- Use clear success/failure banners. The dismissible banner of the last write is
  `<ResultBanner Success="..." Message="..." OnDismiss="..." />`.
- Every control that starts a write is disabled while the page is busy and has an
  entry in `ClickGateRegistry` (`ExchangeAdminWeb.Tests/`). An entry is keyed by the
  page and the control's identity - the text of the control's own tag, or a
  `data-gate` attribute where two controls share that text - so editing the page
  around a control moves no entry. `ClickGateTests` fails a write control with no
  entry and an entry with no control.
- Show partial success explicitly.
- Keep buttons disabled until required fields are present, but still validate
  server-side.
- Avoid putting destructive actions directly in dense tables when a confirmation
  edit/detail view is more appropriate.
- Destructive operations must require an explicit confirmation state. For
  high-impact actions, use typed confirmation.
- Never show raw stack traces, raw backend payloads, auth response bodies, or
  unsanitized exception details in the UI.

## Backend Result Design

Services should return typed result objects rather than raw strings when the
operation has more than success/failure.

Good result objects usually include:

- `Success`
- `Message`
- `Error`
- `Target`
- `ChangedCount`
- `SkippedCount`
- `PerRowResults`
- `OldValues`
- `NewValues`

Result objects returned to the UI should contain operator-safe messages.
Detailed exceptions belong in server logs or operation trace records after
sanitization. Do not put `Exception.StackTrace` into a UI-bound result.

Bulk modules should track per-row statuses:

- Pending
- Resolved
- Skipped
- Protected
- CheckFailed
- Updated
- Failed

Do not collapse partial success into a generic failure message.

## Dependency Injection

Register module services in `Program.cs`.

Default choices:

- `AddScoped<TService>()` for services that use PowerShell runspaces, UI-circuit
  state, or per-request behavior.
- `AddSingleton<TService>()` only for stateless, thread-safe services.

Add only the services the module actually uses. Do not keep scaffolding services
unreferenced after integration.

## Tests

Every module should include tests appropriate to its risk.

Minimum catalog tests:

- Module count increases as expected.
- Route is unique.
- Page route exists.
- Page policy matches descriptor main policy.
- Configurable policy aliases include main and granular aliases.
- The module does not add a standalone host, fake auth policy, or production
  host-service stub.

Security tests for mutating modules:

- Module disabled -> denied.
- No section access for fail-closed module -> denied.
- Missing required config -> no backend write.
- Corrupt config -> no backend write.
- Missing credentials -> no backend write.
- Authorization rechecked immediately before mutation.
- Protected principal -> no backend write.
- Ambiguous identity -> no backend write.
- Bound-object mismatch -> no backend write.

Parser/upload tests:

- Missing required headers.
- Header casing.
- Quoted commas/newlines.
- Empty file.
- Too many rows.
- Duplicate rows.
- Invalid values.

Audit/trace tests:

- Success audit contains action, category, target, ticket, result.
- Failure audit contains error.
- Denied action is audited.
- Audit failure does not change operation result.
- Trace details do not include sensitive keys.

Run before submitting:

```powershell
.\tools\validate-module-package.ps1 -PackagePath D:\source\isolated_module_test\MyModule -HostPath D:\source\ExchangeAdminWeb
dotnet build ExchangeAdminWeb.slnx -c Release
dotnet test ExchangeAdminWeb.slnx
dotnet format ExchangeAdminWeb.slnx --verify-no-changes --no-restore
git diff --check HEAD
```

## Deployment Considerations

New source modules require publishing the application and restarting the app
pool.

Runtime changes that do not require restart:

- Module enable/disable toggles.
- Section access group changes.
- Simple module config changes, if the service reads config at operation time or
  invalidates caches on save.

Runtime operational config lives in the config database: the file `ConfigStore:Path`
names in the instance's `appsettings.json`, or the instance's own
`config/exchangeadmin.db` when that key is not set. The entire `config/` directory
is excluded from robocopy mirroring, so deploys never overwrite it. The ops scripts
perform a verified online backup of the database before each deploy.

Do not store durable operational state only inside the publish folder unless the
deploy scripts explicitly preserve it.

## Documentation Required For Each Module

Each module should document:

- Purpose and intended operators.
- Required permissions/groups.
- Required module config fields.
- Required Delinea secret template and fields.
- Required Graph app permissions, if any.
- Required AD/Exchange permissions, if any.
- Whether the module mutates data.
- Protected-principal behavior.
- Audit actions emitted.
- Operation trace behavior.
- Manual dev validation steps.
- Rollback or remediation steps for failed operations.

## Review Checklist

Before a module is accepted, review these points:

- Descriptor route matches Razor `@page`.
- Descriptor policy matches Razor `[Authorize]`.
- Module is disabled by default if privileged or new.
- Main permission is fail-closed if privileged.
- Granular permissions are fail-closed where needed.
- Mutating operations re-check auth immediately before write.
- Tickets are required for mutating actions unless explicitly exempted.
- The ticket comes from `TicketBox` and passes `TicketGate.CheckAsync` before the write.
- Module credentials are isolated through module config.
- Missing/corrupt config fails closed.
- Protected principals are enforced for identity-impacting writes.
- AD/Graph/Exchange writes are bound to immutable object identity where possible.
- Partial success is represented accurately.
- Audit records exist for success, failure, denied, and protected paths.
- Audit/email failures do not mask backend results.
- Operation traces are sanitized.
- Uploaded files are size-limited and cleaned up.
- Tests cover the high-risk branches.
- Isolated packages pass `tools\validate-module-package.ps1`.
- Deploy scripts preserve any new durable config/state.

## Common Mistakes To Avoid

- Building a page that is visible only because the nav hides unauthorized links.
  Direct routes must be denied too.
- Using another module's Delinea secret.
- Adding a global credential config.
- Falling back to app pool identity for privileged operations.
- Adding ServiceNow validation when it is not required. The ServiceNow lookup is
  built and registered behind the ticket gate, and passes every ticket while
  `ServiceNow:Enabled` is false.
- Logging raw token failures, raw API payloads, passwords, or secrets.
- Re-resolving a free-form identity string at write time instead of writing to a
  bound object.
- Treating a multi-step mutation as all-or-nothing when earlier steps already
  committed.
- Marking a module complete with no tests for failure paths.
- Forgetting to increment module version after behavior changes.
- Adding new config/state files without updating deployment preservation.

## Definition Of Done

A module is done when:

- It has a descriptor, page, service, and DI registration.
- It follows the module credential and authorization model.
- It fails closed for missing config, missing credentials, corrupt config, and
  denied authorization.
- It audits and traces appropriately.
- It has focused tests for success and failure behavior.
- It is documented for operators and maintainers.
- Build, tests, format, and diff checks pass.
- Isolated package validation passes before integration review.
- It has been deployed to dev and validated with realistic operator workflows.
