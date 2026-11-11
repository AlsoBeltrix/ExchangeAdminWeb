# Graph client and secret setup: the copies as they stand

Surveyed at `64c810a2` for plan row 3.7 (`docs/SharedPiecesAndSlop-Plan.md`), ledger row B7. One row per copy.
Line numbers are those of `64c810a2`.

Every copy does the same four steps: read a Secret ID from configuration (`int.TryParse`, greater than zero), read the
secret's fields from Secret Server (`DelineaService.GetSecretFieldsAsync`), take "Tenant ID", "Application ID" and
"Client Secret" (a blank or absent one is a failure), build a client. None falls back to another credential, and none
proceeds without a client: the copies that return null are all followed by a throw or a refusal at the use site. The
audit's "two failure behaviours" are therefore two ways of wording the same refusal, not a refusal and a non-refusal.

`DelineaService.GetSecretFieldsAsync` returns null for every vault failure (no bootstrap credential, a non-success
status, an exception) and writes its own log and trace lines, by Secret ID only. A cancelled token is the one thing it
throws.

## Group A - returns null; the use site refuses with one message for every cause

| Copy | Secret (config key) | Secret ID not configured | Vault read fails | Field blank | Own log lines | What the administrator sees | Caching |
|---|---|---|---|---|---|---|---|
| `MfaResetService.GetGraphClientAsync` :20 | `MfaReset` / `GraphDelineaSecretId` | null | null | null | none | The page shows its own "Microsoft Graph API is not configured" banner while `IsAvailable` is false. Past that, each operation throws `MFA Reset Graph credentials not available.` and the page shows the message. | none: one vault read and one client per operation |
| `RiskyUsersService.GetGraphClientAsync` :39 | `RiskyUsers` / same key | null | null | null | none | Banner while not configured; otherwise `Risky Users Graph credentials not available.` | none |
| `IntuneDeviceService.GetGraphClientAsync` :44 | `IntuneDevices` / same key | null | null | null (through `ExtractGraphCredentials`, the same three-field rule as a static method with its own tests) | none | Banner while not configured; otherwise `Intune Devices Graph credentials not available.` | none |
| `EmergencyDisableService.GetGraphClientAsync` :446 | `EmergencyDisable` / same key | null | null | null | none | The disable is refused before any write: step `GetGraphCredentials` FAILED with `Graph API credentials unavailable from Delinea. Configure EmergencyDisable module's GraphDelineaSecretId.`, a trace step, a refusal audit row, and that message as the result. | none |

`RiskyUsersService` and `IntuneDeviceService` also return null when the service was built through its test constructor
(no configuration, no vault). `MfaReset`, `RiskyUsers` and `Intune` are **identical to group A**; `EmergencyDisable` is
identical in the build and differs only in what its caller does with null (a refusal result, not an exception).

## Group B - throws; three messages, one per cause

| Copy | Secret (config key) | Secret ID not configured | Vault read fails | Field blank | Own log lines | What the administrator sees | Caching |
|---|---|---|---|---|---|---|---|
| `NamedLocationsService.GetGraphClientAsync` :20 | `NamedLocations` / `GraphDelineaSecretId` | throws `Named Locations module is not configured. Set Graph App Delinea Secret ID in Module Config.` | throws `Cannot retrieve Named Locations Graph app secret {id} from Secret Server. Verify this is the correct Secret ID and that the Delinea SDK client can view it.` | throws `Graph API credentials incomplete in Secret Server.` | none | Banner while not configured; otherwise the thrown message. | none |
| `M365GroupManagementService.GetGraphClientAsync` :37 | `M365GroupManagement` / same key | as Named Locations, with `M365 Group Management` | as Named Locations, with `M365 Group Management` | the same sentence | none | Banner while not configured; otherwise the thrown message (a write's audit row carries it as the error). | none. Test seam `GraphClientForTests` answers before the secret is read. |
| `ServiceHealthService.GetGraphClientAsync` :48 | `ServiceHealth` / same key | throws `Service Health is not configured. Set Graph App Delinea Secret ID in Module Config.` - **the word "module" is absent**, where the page's own banner says `Service Health module is not configured. ...` | as Named Locations, with `Service Health` | the same sentence | none | Banner while not configured; otherwise the thrown message. | none for the client (the status it reads is cached for ten minutes). Returns null when built through its test constructor, and the use site then throws `Service Health Graph credentials not available.` - not reachable in production. |

`NamedLocations` and `M365GroupManagement` are **identical to group B**. `ServiceHealth` differs by one word in the
first message.

## Copies that differ in more than the wording

| Copy | Secret (config key) | Difference |
|---|---|---|
| `CloudPasswordResetService.GetGraphClientAsync` :296 | `CloudPasswordReset` / `GraphDelineaSecretId` | Returns null like group A, and the use sites refuse. Differs: it **keeps the built client for five minutes**, keyed by the Secret ID, and the kept client is looked up between parsing the ID and reading the vault; it has a test seam on the vault read alone (`SecretFieldsForTests`) so tests count vault reads; and it writes its own log line for each cause (warning: not configured; error: not read; error: field missing). |
| `CloudSignInService.BuildClientAsync` :258 | `TrueLastLogon` / `GraphDelineaSecretId` | Returns null like group A. Differs: builds a `DefenderApiClient`, not a `GraphTokenClient`, with a base URL chosen per call (v1.0 or beta) and its own named HTTP client (`TrueLastLogonGraph`, longer timeout). A missing client is one source that did not answer, shown on the result, not a thrown error. |
| `DefenderEndpointDeviceService.BuildClientAsync` :357 | `DefenderEndpointDevices` / `GraphDelineaSecretId` | Throws like group B with its own three sentences (`Defender for Endpoint Devices is not configured. ...`, `Cannot retrieve the Defender for Endpoint Devices app secret {id} ...`, `Defender for Endpoint app credentials incomplete in Secret Server.`; one is pinned by a test). Differs: builds a `DefenderApiClient` for two audiences (Defender host and Graph host) over two named HTTP clients, and passes the caller's cancellation token to the vault read. |
| `GraphOnPremisesSidSource.ClientAsync` :248 | `ProtectedPrincipals` / the Graph Directory Read Credential key (shared infrastructure, not a module's Graph secret) | Differs: reads the setting with `TryGetModuleConfig` and refuses when the store cannot be read; keeps the client for the life of the process, keyed by the Secret ID, and drops it on an authorisation failure; catches an exception from the vault read; writes a log line per cause; returns a reason string its caller puts in the refusal. |

## The "is configured" read

Each of the seven group A and B services, and `CloudPasswordResetService`, has an `IsAvailable` property that reads the
same key a second time with the same `int.TryParse` rule. `CloudSignInService` and `DefenderEndpointDeviceService`
have their own.

## What the Secret ID rule accepts

All copies use `int.TryParse` and "greater than zero", as `ModuleCredentialService` does for the AD secret. That
accepts forms the settings page's digits-only rule refuses (surrounding spaces, a leading plus sign). The shared piece
keeps `int.TryParse`: tightening it would change which stored values work.

## What was moved (branch `refactor/p3-7-graph-pscred`)

`Services/GraphClientFactory.cs` holds the four steps once. `GetClientAsync(moduleId)` returns the client, or no
client with the reason (`SecretIdNotSet`, `SecretNotReturned`, `SecretIncomplete`) and the Secret ID; `IsConfigured`
is the one "is configured" read. It keeps nothing between calls and logs nothing of its own.

- Group A (MFA Reset, Risky Users, Intune Devices, Emergency Disable) reads `.Client` and refuses in the words it
  used before. Intune's `ExtractGraphCredentials` and its tests are gone; the factory's tests run the same cases.
- Group B (Named Locations, M365 Group Management, Service Health) calls `.ClientOrThrow(name)`, which produces
  group B's three sentences. Service Health's first sentence gains the word "module", matching its page banner.
- The four copies under "differ in more than the wording" are not moved.

The wording is still two families (one sentence for every cause in group A, three in group B). Which family every
module should use is the owner's to rule; moving group A to `ClientOrThrow` is a one-line change per use site.
