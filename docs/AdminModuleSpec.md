# Admin Module Specification

Version: 2.37.95 (the app version this was verified against)
Last verified against code: commit 71f5ede5 (2026-11-13)

## Overview

An admin module is a self-contained feature section registered in the `ModuleCatalog`. Each module declares its metadata, permissions, and route. The catalog drives navigation, home page cards, admin settings, authorization policies, and enablement controls.

## Module Descriptor

Every module is defined by an `AdminModuleDescriptor` record:

```csharp
new AdminModuleDescriptor
{
    Id = "MyModule",                    // Stable identifier, PascalCase
    DisplayName = "My Module",          // Human-readable name for nav/home
    Description = "What this module does.", // Home page card text
    Route = "my-module",                // URL path (no leading slash)
    IconCss = "bi bi-icon-nav-menu",    // CSS class for nav icon
    Category = ModuleCategories.Infrastructure, // Sidebar grouping; a ModuleCategories constant
    EnabledByDefault = false,           // Enabled on fresh installs
    IsSystemModule = false,             // true = cannot disabled
    Version = "1.0.0",                  // Module version (not app version)
    MainPermission = new ModulePermission("Access", "MyModule",
        "Open the module and do the thing it does, to these objects.", FailClosed: true),
    DependsOn = null,                   // Module ID depends on, or null
    IsConfigOnly = false,               // true = config-only, no page
    GranularPermissions = [],
    ConfigFields =
    [
        new("DelineaSecretId", "Delinea Secret ID",
            "Secret Server record ID module credentials")
    ]
}
```

### Config Field Types

`ModuleConfigField(Key, Label, Description, Required, IsSecret, DefaultValue, FieldType, ListSeparator)`
(`Modules/ModuleConfigField.cs`). `FieldType` decides only how the Module Configuration page edits the value; the stored
value is always text, read and parsed by the module itself. `ListSeparator` marks a list field: the character the module
splits the value at, so the editor and Verify treat each entry on its own.

| `ConfigFieldType` | Editor | Holds |
|---|---|---|
| `Text` (default) | text box | anything |
| `Boolean` | checkbox, writes exactly `true` / `false` | a switch (owner ruling 2026-09-01) |
| `AdGroup` | single value: the group search; a list (`ListSeparator`): a text box, since a pick would replace the list | AD group identities |
| `OU` | text box with the OU browser | the DN of an organizational unit, never another container |
| `SearchBase` | text box with the OU browser; any container may be typed | the DN a directory search starts at - an OU, a container or a domain root |
| `RecipientGroup` | text box | the address of an Exchange group |

The settings that hold a directory object as text - Migration `ExcludedADGroups` (`AdGroup`, `,`), Emergency Disable
`LockdownOuDn` (`OU`), AD Attribute Editor `DefaultSearchBase` (`SearchBase`, `;`), BitLocker Recovery
`ActiveDirectorySearchBase` (`SearchBase`) and the eight Conference Rooms group settings (`RecipientGroup`) - are checked by
the config pane's **Verify**, each by the rule its module applies (`Services/ModuleConfigVerifyAdapter.cs`,
`docs/history/DirectoryObjectVerify-Plan.md` A5-A8, C.3). A new setting of that kind is added to the adapter's `Settings` with its
module's own lookup rule.

### Category And Ordering

`Category` must be one of the constants in `Modules/ModuleCategories.cs` -
`Exchange`, `DirectoryAndGroups`, `IdentityAndAccess`, `Infrastructure`,
`Administration` - written as the constant, not as a repeated string literal. A
catalog test fails any other value, including the `"Other"` default the property
carries when `Category` is left unset. Category is display grouping only; it reaches
no authorization path.

`ModuleCategories.Administration` is the one category with behavior attached: a
module in it renders in the Administration block at the bottom of the sidebar
instead of the primary nav (`NavMenu.IsAdministrationModule`).

The descriptor has no ordering field. Every catalog-driven list is alphabetical by
`DisplayName`, compared with `StringComparer.OrdinalIgnoreCase`
(`ModuleCatalog.GetOrdered()`). A module author picks a category and a display name;
position follows from them.

## Permission Model

### ModulePermission

```csharp
public sealed record ModulePermission(string Name, string PolicyAlias, string Description, bool FailClosed = false, string? DisplayName = null, bool RequiredByJobs = false);
```

- **Name**: Logical permission name (e.g., "Access", "OnPrem", "Create", "Manage")
- **PolicyAlias**: The string used in `[Authorize(Policy = "...")]` and the `section_access` table in the config database
- **Description**: REQUIRED, no default. The operator-facing sentence rendered under this
  permission's heading on the Module Config Access tab. One sentence saying what a member of
  the groups listed there can DO - verbs and objects, and the blast radius where the action is
  destructive. Add a second short sentence only where that blast radius needs spelling out.
  Never restate the alias or the permission name: "IntuneDevicesPrivileged grants privileged
  access" tells an approver nothing, which is why the field exists (owner ruling 2026-09-02).
  Where a permission grants nothing - an inert alias, or a system module gated by
  `Security:AdminGroups` - say so plainly instead of inventing a capability.
- **FailClosed**: If true, this permission denies all users when no section access is configured (instead of falling back to AllowedGroups)
- **DisplayName**: Optional. The heading the permission has on the Module Config Access tab; the alias when it is not given.
- **RequiredByJobs**: Set on a granular permission whose work the module's background jobs do. A queued job of the module is then re-checked against this permission as well as the main one, before every row and as it ends, and its enqueuer saves the submitter's decision for it on the job (`JobAuthorizationSnapshot.WithGranular`). A job that carries no decision for it is refused. Message Analysis sets it on `MessageTraceSearch`.

### Authorization Layering

**Main permission policy** (generated automatically):
1. RequireAuthenticatedUser
2. Module must be enabled
3. User must be in the dynamic section groups for `PolicyAlias`

**Granular permission policy** (generated automatically):
1. RequireAuthenticatedUser
2. Module must be enabled
3. User must be in the parent module's main permission groups
4. User must be in the dynamic section groups for the granular `PolicyAlias`

The policy itself holds the authenticated-user requirement and one group requirement per alias; the enablement check runs inside each group requirement (`Authorization/GroupAuthorizationHandler.cs`). A module whose `DependsOn` parent is disabled counts as disabled.

`Security:AllowedGroups` is only a backward-compatibility fallback when no section access configuration exists - none in the database and no legacy `Security:SectionAccess` block in appsettings, which is read first - and the permission is not marked `FailClosed`. Only an entry that is a SID grants anything through it. Once section access is configured, the section's groups are authoritative; there is no separate base gate.

**System module policy** (AdminSettings):
1. RequireAuthenticatedUser
2. User must be in `Security:AdminGroups`
3. Always enabled (cannot be disabled)

Admin Event Log is not an AdminGroups system module. It uses the `EventLog` section policy and is fail-closed until explicitly granted.

## Naming Conventions

| Element | Convention | Example |
|---------|-----------|---------|
| Module Id | PascalCase, no spaces | `MailboxPermissions` |
| Route | kebab-case | `mailbox-permissions` |
| Main PolicyAlias | Same as Id or legacy name | `MailboxPermissions`, `MigrationCheck` |
| Granular PolicyAlias | ParentId + PermissionName | `GroupManagementOnPrem`, `MigrationCreate` |
| Icon CSS | `bi bi-{name}-nav-menu` | `bi bi-person-fill-nav-menu` |

## Configuration

### Section Access (permissions)

The config database is the file `ConfigStore:Path` names in the instance's `appsettings.json` (one file, shared by both instances), or the instance's own `config/exchangeadmin.db` when that key is not set.

Table: `section_access` in the config database

| policy_alias | group_value | group_display_name |
|---|---|---|
| `MyModule` | `S-1-5-21-...-1105` | `DOMAIN\MyModuleUsers` |
| `MyModuleAdmin` | `S-1-5-21-...-1106` | `DOMAIN\MyModuleAdmins` |

A group is stored as its SID; a value that is not a SID is ignored by authorization.

Managed on each module's config page (`/module-config/{ModuleId}`). Each PolicyAlias appears
there, with its `Description` rendered underneath so an admin granting the group can see what
the grant does.

- Section access configured, no rows for alias: fail-closed (deny)
- Store unreadable: every section policy denies (the Admin Settings policy reads `Security:AdminGroups` and does not depend on the store)

### Module Enablement

Table: `module_enablement` in the config database

| module_id | enabled |
|---|---|
| `MyModule` | 1 |

- No row: module uses `EnabledByDefault` from descriptor
- Store unreadable: all non-system modules disabled (fail-closed)
- New module rows are seeded non-destructively on startup (`INSERT … ON CONFLICT DO NOTHING`)
- System modules always enabled regardless of stored state
- Managed via Admin Settings toggle switches or the module's own config page

## Registration

Add the descriptor to `Modules/ModuleCatalog.cs` in `RegisterAll()`:

```csharp
new()
{
    Id = "MyModule",
    // ... all fields
}
```

The catalog validates at startup:
- No duplicate module IDs
- No duplicate routes
- No duplicate policy aliases (except system modules sharing a main policy)
- No `DependsOn` that names the module itself, an unknown module, or a module in a cycle

A descriptor declares its secret IDs as `DelineaSecretId` and `GraphDelineaSecretId`. The catalog stores each under the same name with `Platform` in front (`PlatformDelineaSecretId`, `PlatformGraphDelineaSecretId`), keeping the declared label, help and `Required`, so each secret has one field; a descriptor does not declare the stored key.

## Shared Pieces

A new module uses the shared pieces; a copy is a defect. A behaviour several modules need - the ticket box and its gate, the refusal audit fields, the Graph client, the secret-ID read, the PowerShell credential, the ActiveDirectory import and the default runspace, the bulk CSV read, LDAP and OData escaping, the server-clock time, a setting's default, the result banner, the cloud-user protection check, the click-gate registry - is held in one place, and a module calls it. The list, with where each piece lives, is in the Developer Guide (Shared Pieces). `SharedPieceTripwireTests` fails a page or service that writes its own.

## Credential Isolation

**Each module that requires privileged credentials MUST have its own Delinea Secret Server secret.** Modules must never share credentials with other modules or with the application core.

### Rules

1. Declare a `DelineaSecretId` config field in the module descriptor. The operator sets the secret ID via the module's config page.
2. Retrieve credentials through `ModuleCredentialService.GetCredentialsAsync(moduleId, purpose)` or call `DelineaService.GetCredentialsBySecretIdAsync(secretId)` only after reading the secret ID from the same module's config with `ModuleConfigService.GetSecretId(moduleId, key)`, the one place a stored secret ID is read. Never use a global or another module's credential.
3. If the secret ID is not configured or credentials are unavailable, **fail closed** — return an error, do not fall back to the app pool identity or another module's secret.
4. The Delinea Platform client login (the Windows Credential Manager entry named by `CredentialTarget` in the `vault-connection.json` shipped with the application; there is no default name) is shared infrastructure. Individual module secrets retrieved through it are isolated.
5. Module secrets must be directly readable by the Delinea API bootstrap credential and must not require checkout, approval, or other interactive workflows. Noninteractive module calls cannot complete a Secret Server checkout flow.

### For Graph API modules

1. Declare a module-specific `GraphDelineaSecretId` config field that points to a Secret Server record containing the Graph app fields. (On-prem AD/Exchange modules use `DelineaSecretId`; Graph app credentials use `GraphDelineaSecretId` — see `docs/ProjectConstitution.md` §Credential Isolation.)
2. The Graph app secret must contain `Tenant ID`, `Application ID`, and `Client Secret` fields.
3. Each module uses its own Entra app registration with minimal permissions.
4. Get the `GraphTokenClient` from the shared `GraphClientFactory.GetClientAsync(moduleId)` (`Services/GraphClientFactory.cs`), which reads the module's own secret and builds a client on each call. Do not read the secret or build the client in the module, and do not fall back to another module's config or credential. Four existing services build their own client, each for a difference of its own, and are not a pattern: Cloud Password Reset (keeps its client five minutes), the protected-principal Graph SID source (another setting; keeps its client), and the True Last Logon cloud half and Defender for Endpoint Devices (another client type).
5. Reusing an app registration across modules is allowed ONLY if the operator explicitly enters the same Secret ID in each module's config.

### Example (DHCP Authorization)

```csharp
ConfigFields = [
    new("DelineaSecretId", "Enterprise Admin Delinea Secret ID", "Secret Server ID for the Enterprise Admin credential used for DHCP operations")
]
```

```csharp
var creds = await _moduleCredentials.GetCredentialsAsync("DhcpAuthorization", "DHCP authorization");
if (creds is null) return new DhcpOperationResult { Success = false, Message = "Enterprise Admin credentials unavailable from Delinea." };
```

## Page Authorization

Each module page must:

1. Use the policy attribute: `@attribute [Authorize(Policy = "MyModule")]`
2. Re-check authorization in `OnInitializedAsync` (Blazor Server defensive pattern):

```razor
var authResult = await AuthorizationService.AuthorizeAsync(user, "MyModule");
if (!authResult.Succeeded)
{
    Navigation.NavigateTo("access-denied", forceLoad: true);
    return;
}
```

3. For mutating actions requiring granular permissions, re-check immediately before execution:

```csharp
var auth = await AuthorizationService.AuthorizeAsync(user, "MyModuleAdmin");
if (!auth.Succeeded) { /* deny */ }
```

The rule is the Constitution's: every mutating operation re-checks authorization immediately before the write. Read strictly, that is four things. The re-check is the last thing awaited before the write is sent: after the protected-principal check, after every read that prepares the write (a re-read of the object, its verification) and after whatever the write itself waits for first (a pooled Exchange Online connection, a Graph client and its access token, a directory session, a throttle slot). It is asked of the operator as read at that moment (`AuthStateProvider.GetAuthenticationStateAsync()`), never of a principal read earlier, and a circuit marked revoked is refused whatever principal it still holds. It asks again everything the write was allowed on, not the module permission alone: an attribute level, a servicer grant, the module's kill switch. And it is asked before each write, and again before a retry. A handler can do this only for a write it sends itself; where the write is inside a service, the page hands the service its `WriteAuthority` and the service asks it at that point through `AuthorizationRecheck`, where a check that is missing, throws or does not answer within its bound refuses. How to bring a write to the rule, piece by piece: `docs/AdminModuleDeveloperGuide.md`, "Bringing a write to the rule".

The modules whose writes have been brought to this rule so far are Blocked Senders (the unblock, asked with the pooled connection held and again when the pool retries on a fresh one), MFA Reset (before each method's delete, on one Graph client, with the token that delete is sent with taken before its ask), Risky Users, Intune Devices (the device action, and separately the Entra ID removal) and AD Attribute Editor (a page save, and its undo from the Event Log). Their pages also check before the target is looked up for the operator, and again before calling the service; those checks are in addition to the one before the write, never instead of it.

Every other mutating module is to be taken as not yet brought to the rule until it is added to that list. In the ones read when the list was written, awaited work still stood between the last check and the write, or one check covered several writes; no complete audit of every write has been made, so the absence of a module from the list is not a finding about it either way. A new module follows the rule, not an existing page.

Admin Bulk Jobs does not redirect on a failed re-check in `OnInitializedAsync`; it renders nothing in place.

## Audit And Operation Trace Requirements

All mutating actions must call `AuditService` with:
- User identity
- Client IP address
- Action name (verb + target)
- Category (module name)
- Result (Success/Failed)
- Ticket number, when the workflow asks for one
- Relevant context (target, error detail)

Mutating actions, security-sensitive reads, and permission/access changes must also send notifications via the shared `EmailService` (never a module-specific mailer). The notification policy is canonical in `docs/ProjectConstitution.md` §Notifications; see the Developer Guide §Notifications for the methods to call.

`AuditService` writes the business audit record to the audit JSONL file. Correlated operation trace records (`operation.start`, `operation.step`, `operation.complete`) use the same `operationId` but are written to the separate trace JSONL file. Module code that needs a multi-step transaction transcript should begin an `OperationTraceService` scope before the first backend call, then write sanitized `Step(...)` records for important milestones such as authorization checks, vault credential retrieval, Graph/Exchange/AD writes, notifications, or cleanup. Shared backend services emit standalone trace records when no operation scope is active. Few modules open a scope by hand today (Blocked Senders, Conference Rooms, the AD Attribute Editor undo, Account Lockout Remediation, Emergency Disable, Licensing Updates); every other module's trace is the operation `AuditService` opens for each audit row it writes when none is open. Never place secrets, tokens, raw exception messages, raw PowerShell output, or raw API payloads in trace details.

## Service Pattern

Module-specific business logic goes in a dedicated service class:

```csharp
public class MyModuleService : ExchangeServiceBase
{
    public MyModuleService(ExoConnectionPool exoPool, DelineaService delineaService, ILogger<MyModuleService> logger,
        IConfiguration config, ModuleCredentialService moduleCredentials, OperationTraceService operationTrace)
        : base(exoPool, delineaService, logger, config["OnPremExchange:ServerUri"] ?? "", moduleCredentials, "MyModule", operationTrace) { }

    public async Task<SomeResult> DoSomethingAsync(string target)
    {
        return await RunPooledQueryAsync((ps, tracker) =>
        {
            // PowerShell commands here
        });
    }
}
```

Shared infrastructure in `ExchangeServiceBase`:
- `RunAsync` — write operations (borrow pool, execute, return)
- `RunPooledQueryAsync` — a pooled query that returns a value; it may write
- `RunPooledReadAsync` — a read that writes nothing and may be cancelled between its commands
- `ThrottledAsync` — on-prem throttle (2 concurrent) when the caller passes the throttle; unthrottled otherwise
- `Invoke` / `InvokeOptional` — PowerShell invocation wrappers
- `ConnectOnPrem` — Kerberos PSSession via Delinea credentials
- `BindValidatedMailbox` / `ReadValidatedMailbox` — read back the mailbox a protected-principal
  check validated, by its GUID, refusing unless Exchange returns exactly that mailbox. A write to
  a protected-principal target takes the check's `ValidatedMailbox` and passes its `Identity` as
  `-Identity`, never the operator's typed string; a write handed none refuses (aud-a2d)
- `ValidateRecipient` — EXO recipient validation (the principal being granted access, not the target)

## UI Rendering

Modules are rendered automatically by the catalog in:
- **NavMenu**: primary nav grouped by `Category` in the fixed section order Exchange,
  Directory & Groups, Identity & Access, Infrastructure, with the modules inside each
  section listed alphabetically by `DisplayName`; filtered by enablement +
  authorization. A module whose `Category` is `ModuleCategories.Administration`
  renders in the Administration block at the bottom instead of the primary nav.
- **Home page**: cards with `DisplayName`, `Description`, link to `Route`, in the same
  alphabetical order
- **Module Config pages**: section access + config fields per module

System modules are grouped separately with warning styling.

### Module version display (REQUIRED)

Every module page **must** display its descriptor `Version` next to the page heading,
so a bug-report screenshot can identify exactly which module build is running. This is a
**canonical, enforced rule**: a module page that does not show its version is
non-conformant and is rejected by package validation (`tools/validate-module-package.ps1`).

Use the shared `<ModuleVersion />` component (`Components/Shared/ModuleVersion.razor`),
placed inside the page's heading element:

```razor
<h1 class="mb-4">My Module<ModuleVersion /></h1>
```

The component resolves the current module from the route via `ModuleCatalog.GetByRoute`
and renders `v{Version}` in a smaller, muted-but-visible font. The route must be the
descriptor's own: on a sub-route or an alias route the component renders nothing
(Message Trace Reports, and Message Analysis reached as `/message-trace`). Do **not** hand-roll the
version lookup inline — use the component so the format stays uniform across all modules.

## Deployment

New modules require an application publish and app pool restart. Module enablement (on/off) is controlled at runtime via the admin UI without restart.

The deploy script (`deploy.ps1`):
- Preserves `config/`, `logs/` and `appsettings*.json` across upgrades via robocopy exclusion; a config database named by `ConfigStore:Path` lives outside the publish folder and is not copied at all
- Takes a verified online backup of the config database before it deploys
- Creates the `config/` directory with write ACL for the app pool identity
- Sets IIS auth (Windows Auth, NTLM only, kernel mode off, app pool credentials, anonymous off)

## Adding a New Module — Checklist

1. Add descriptor to `ModuleCatalog.RegisterAll()`
2. Create the page `.razor` file with `[Authorize(Policy = "...")]`
3. Add `<ModuleVersion />` inside the page heading (REQUIRED — see UI Rendering;
   enforced by `tools/validate-module-package.ps1`)
4. Create the service class (if needed) inheriting `ExchangeServiceBase`
5. Add audit logging for all mutating actions
6. Add notifications via the shared `EmailService` per the Constitution
   §Notifications: admin notification on every mutating action, admin alert on
   every security-sensitive read, and affected-user notification on any
   permission/access change
7. Test: build passes, existing tests pass
8. Deploy to dev, verify:
   - Module appears in nav/home when authorized
   - Module hidden when disabled
   - Direct URL denied when disabled
   - Section access configurable on module config page
   - Module version shows next to the page heading
   - Audit entries created for actions
   - Notifications sent (admin for changes/security reads; affected user for
     permission/access changes)
9. Deploy to prod
