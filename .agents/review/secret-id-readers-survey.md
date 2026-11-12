# Secret-ID readers survey (Delinea Platform plan, slice 1)

Taken at `3977b896` (master, 2026-11-12), before any change. Scope: every place the app reads a vault secret ID
out of configuration. Plan: `docs/DelineaPlatform-Plan.md` (A9). Method: grep of `Services/`, `Components/`,
`Modules/`, `Program.cs` for `DelineaSecretId`, `SecretId"`, `SecretIdConfigKey`, and for every caller of
`DelineaService.GetSecretFieldsAsync` / `GetCredentialsBySecretIdAsync` traced back to where its ID came from.

## A. Module secret IDs (`DelineaSecretId`, `GraphDelineaSecretId`) - moved onto the resolver

Every one of these parses the stored text the same way: `int.TryParse(value, out id) && id > 0`. So blank, missing,
non-numeric, zero and negative are all "no ID" at every reader; `" 42 "`, `"+42"` and `"0042"` are all 42 at every
reader (that is `int.TryParse`'s rule). There is no difference between readers in what counts as a usable ID. The
differences are only in what each caller does when there is none, and those are kept as they are.

| # | File:line | Key | No usable ID -> what the reader does | What its caller then shows |
|---|-----------|-----|--------------------------------------|----------------------------|
| 1 | `Services/ModuleCredentialService.cs:72-73` (`LookupCredentialsAsync`) | `DelineaSecretId`, any module | Logs error "Cannot retrieve credentials for {Module}: DelineaSecretId is not configured. Purpose: ..."; returns `SecretIdNotSet`, no vault request. A corrupt module config is checked first and answers `ConfigUnreadable`. | Each module's own refusal (for example "AD credentials unavailable. Check the DelineaSecretId configuration for X."). |
| 2 | `Services/GraphClientFactory.cs:79-80` (`TryGetSecretId`; used by `IsConfigured` :57 and `GetClientAsync` :61) | `GraphDelineaSecretId`, any module | `IsConfigured` false; `GetClientAsync` returns `SecretIdNotSet` with Secret ID 0, no vault request. | "`<module>` module is not configured. Set Graph App Delinea Secret ID in Module Config." (`ClientOrThrow`). |
| 3 | `Services/CloudPasswordResetService.cs:260-261` (`IsAvailable`) | `GraphDelineaSecretId`, CloudPasswordReset | `IsAvailable` false. | The page's "not configured" state. |
| 4 | `Services/CloudPasswordResetService.cs:301-306` (`GetGraphClientAsync`) | same | Logs warning "CloudPasswordReset has no GraphDelineaSecretId configured"; returns no client, no vault request. | The operation's refusal for no Graph client. |
| 5 | `Services/CloudSignInService.cs:165-166` (`IsAvailable`) | `GraphDelineaSecretId`, TrueLastLogon | False (also false when the service was built without a config service). | Cloud sign-in column not offered. |
| 6 | `Services/CloudSignInService.cs:265-267` (`BuildClientAsync`) | same | Returns no client, silently, no vault request. | Cloud sign-in reported unavailable. |
| 7 | `Services/DefenderEndpointDeviceService.cs:365-368` (`BuildClientAsync`) | `GraphDelineaSecretId`, DefenderEndpointDevices | Throws `InvalidOperationException` "Defender for Endpoint Devices is not configured. Set Graph App Delinea Secret ID in Module Config." | That message. |
| 8 | `Services/DefenderEndpointDeviceService.cs:421-422` (`IsAvailable`) | same | False (also false with no config service). | The page's "not configured" state. |
| 9 | `Services/Comms10kService.cs:26` (`HasCredentialSecret`, behind `IsConfigured`) | `DelineaSecretId`, Comms10k | `IsConfigured` false. | "Comms-10k AD credentials are not configured in Admin Settings." and the page's not-configured state. |
| 10 | `Services/DhcpAuthorizationService.cs:18-22` (`GetSecretId`; used at :60 and :125) | `DelineaSecretId`, DhcpAuthorization | Null. | "DHCP module not configured. Set DelineaSecretId in Module Config." The credential itself is then fetched through reader 1, which reads the setting again. |

The plan's list (A9) named these; the re-grep found no further reader of either key. Every other module reaches its
secret through reader 1 or reader 2.

## B. Not readers of an ID (left alone)

- `Services/ModuleConfigService.cs:290-325` (`MigrateGraphSecretKeys`): moves a stored value from `DelineaSecretId`
  to `GraphDelineaSecretId` for Graph-only modules at start-up. It never interprets the value as an ID.
- `Components/Pages/ModuleConfig.razor:419`: shows the Delinea note when a module has a field whose key contains
  `DelineaSecretId`. It edits the stored text; it does not read it as an ID.
- `Services/ModuleConfigService.cs:78-87` (`IsModuleConfigured`): "every required field is non-blank"; used only for
  the Module Config page's "required fields not yet configured" notice.

## C. Secret IDs stored under other keys

The plan and its acceptance criteria speak of `DelineaSecretId` and `GraphDelineaSecretId`. Two more secret IDs live
in the same shared config database, under the `ProtectedPrincipals` key, edited on Admin Settings, not Module Config.
The supervisor extended the brief to them on 2026-11-12 (every key that holds a vault secret ID goes through the
resolver), so both were moved in slice 1, each keeping what it did:

| File:line | Key | No usable ID -> | Notes |
|-----------|-----|-----------------|-------|
| `Services/ProtectedPrincipalService.cs:1987-1989` (`GetDirectoryReadSecretId`), `:2018-2019`, `:2031-2032` (`PositiveId`) | `DirectoryReadSecretId` | Falls back to appsettings `Security:ProtectedPrincipalDirectoryReadSecretId`; if that is unusable too, null and every protected-principal lookup fails closed. | Same parse rule (`int.TryParse && > 0`). The Admin Settings page accepts a stricter form on save (`IsSecretId`). Also read through this method by `Services/PermissionValidator.cs:1303`. |
| `Services/GraphOnPremisesSidSource.cs:278-285` (`ClientAsync`) | `GraphDirectoryReadSecretId` | Logs a warning; returns no client with the reason "the Graph Directory Read Credential (Delinea Secret ID) is not set"; every synced write target is refused. An unreadable store is told apart first (`TryGetModuleConfig`). | Same parse rule. |

Differences kept: `DirectoryReadSecretId` still falls back to the appsettings value when the stored one is unusable
(the resolver answers the stored value only; the fallback stays in `GetDirectoryReadSecretId`). The Graph one still
tells an unreadable store from an unset setting first, so it uses the resolver's form over values already read.

Other keys checked:

- `ConferenceRooms.OnPremDelineaSecretId`: a row may exist in a live database, but the field was retired and no code
  reads it (`Services/ConferenceRoomService.cs:1706` comment; `ModuleCatalogTests` pins its absence). Conference
  Rooms reads `DelineaSecretId` through reader 1. Nothing to move.
- `Security:ProtectedPrincipalDirectoryReadSecretId` (appsettings, per instance): the fallback named above; the only
  app-level setting that holds a secret ID. `Delinea:ExchangeSecretId` is obsolete and only warned about by
  `deploy.ps1:1082`; no code reads it. SMTP and ServiceNow settings hold no secret ID.
