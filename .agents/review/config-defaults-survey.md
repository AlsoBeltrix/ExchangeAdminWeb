# Module config defaults: the reads that carry a fallback

Surveyed at `29a935f7` (master `01432904` merged in) for plan row 3.11 (`docs/SharedPiecesAndSlop-Plan.md`), ledger row
B11, before any code changed. Line numbers are those of `29a935f7`. The last column is what the slice then did.
Secret-ID settings are not in this survey: one reader, `ModuleConfigService.GetSecretId`, already owns them.

The catalog's `DefaultValue` is read by one place today: the Module Configuration editor
(`Components/Pages/ModuleConfig.razor:467`, `:535`, `:549`, `:566`, through `GetConfigValue` at `:1453`), which
shows it for a key with no stored row. No service reads it.

| # | Read | Module | Key | Fallback at the read | Catalog default | Same? | Outcome |
|---|---|---|---|---|---|---|---|
| 1 | `Services/AccountLockoutRemediationService.cs:323` (via `ReadIntConfig` `:1156`) | AccountLockoutRemediation | DefaultThrottleLimit | `32` (unset or not a whole number) | `"32"` | same | moved |
| 2 | `Services/AccountLockoutRemediationService.cs:1154` | AccountLockoutRemediation | MaxSweepTargets | `10000` | `"10000"` | same | moved |
| 3 | `Services/BitLockerRecoveryService.cs:22`, used `:349` | BitLockerRecovery | SearchResultLimit | `50` (unset, not a number, or <= 0) | `"50"` | same | moved |
| 4 | `Services/IntuneDeviceService.cs:562` (`ClampSearchResultLimit`, static) | IntuneDevices | SearchResultLimit | `50` | `"50"` | same | moved |
| 5 | `Services/RiskyUsersService.cs:374`, used `:369` (`ClampCeiling`, static) | RiskyUsers | MaxTotalRows | `10000` | `"10000"` | same | moved |
| 6 | `Services/DefenderEndpointDeviceService.cs:257`, used `:1751` (`ClampMaxDevices`, static) | DefenderEndpointDevices | MaxDevices | `100000` | `"100000"` | same | moved |
| 7 | `Services/DefenderEndpointDeviceService.cs:410` | DefenderEndpointDevices | IncludeDiscoverySources | `true` (absent or blank; a non-boolean reads false, which is not a default) | `"true"` | same | moved |
| 8 | `Services/LicensingUpdatesService.cs:82` | LicensingUpdates | AllowedLicenseTypes | `"E5,EOP2+SOP2,F3,F3+EOP1"` (absent or blank) | the same text | same | moved |
| 9 | `Services/MigrationService.cs:34` | Migration | HybridEndpoint | `"hybrid1"` (no stored row; appsettings `Migration:HybridEndpoint` first when the module has no config at all; a stored blank stays blank; unreadable config reads blank) | `"hybrid1"` | same | moved |
| 10 | `Services/MigrationService.cs:37` | Migration | CloudQuotaGB | `"99"` and `99` (two literals: no stored row, and a value that is not a whole number) | `"99"` | same | moved |
| 11 | `Services/MigrationService.cs:35`, `:36` | Migration | CloudTargetDeliveryDomain, OnPremTargetDeliveryDomain | `""` (the parameter's default) | `""` | same | moved with 9 |
| 12 | `Services/UsageTelemetryService.cs:150` | AdminEventLog | UsageTelemetryEnabled | `true` (absent or blank) | `"true"` | same | moved |
| 13 | `Services/PermissionValidator.cs:164` | MailboxPermissions | PreventSelfGrant | `true` (no stored value and no appsettings `Security:PreventSelfGrant`) | `"true"` | same | moved |
| 14 | `Services/ExoConfigFallback.cs:23`, used `:42` | ExchangeOnline | CertificateSubject | `"CN=EXO-Automation"` (no stored row and no appsettings entry) | `"CN=EXO-Automation"` | same | moved |
| 15 | `Services/CloudPasswordResetService.cs:710` | CloudPasswordReset | FillMissingEmployeeId | off (`FillSwitch.Off`, absent or blank) | `"false"` | same | moved |
| 16 | `Services/TicketValidationService.cs:89` | BitLockerRecovery, CloudPasswordReset | ValidateTickets | presence only, i.e. off (absent or blank) | `"false"` | same | not moved: the read serves any module id handed to it, and a module that declares no such field has no catalog default to take |
| 17 | `Services/ConferenceRoomService.cs:51` | ConferenceRooms | RestrictedMailTip | `"This is a restricted room. Email {RestrictedContactEmail} for assistance with booking this room."` | `""` | **DIFFERS** | not moved, differs |
| 18 | `Services/ConferenceRoomService.cs:53` | ConferenceRooms | ExecMailTip | `"Only exec admins may book this room."` | `""` | **DIFFERS** | not moved, differs |
| 19 | `Services/ConferenceRoomService.cs:36` (`Cfg`, the other keys) | ConferenceRooms | the eight groups and three contact addresses | `""` | `""` | same | not moved: the fallback is the parameter default of a helper that rows 17 and 18 also use |

## The two that differ (rows 17, 18)

The editor shows an empty box for both (catalog default `""`). The service applies its sentence only when the key has
**no stored row** (`GetValue(...) ?? fallback`): an administrator who never saved the field gets the sentence; a stored
blank row reads as blank and the room gets an empty mail tip, although the field's description says "blank uses the
built-in default". Not verified whether the editor's save can store a blank row for these keys. **Finding for the
supervisor, not fixed.**

## The one source

`ModuleCatalog.DefaultValue(moduleId, key)`, with `DefaultInt` and `DefaultBool` for a setting that holds a number or a
switch. Static, because three of the reads (rows 4, 5, 6) clamp in static methods and their services can be built with
no config service. It reads the descriptors as declared, so the editor and the code take the same value.

## Other places the same values are written (not reads; not changed)

- Three field descriptions restate their default in words: `Modules/ModuleCatalog.cs:1464` ("default 10000"), `:1640`
  ("default 100000"), `:1700` ("Defaults to 50"). In-app help text.
- `deploy.ps1:15` `$CertSubject = "CN=EXO-Automation"`: the deploy script's own parameter default, written into
  appsettings and used to find the certificate. A script cannot read the catalog.
- Settings read from appsettings (`ConfigValue.Read*`, `ConfigBoolean.Read`) are not module config values and have no
  catalog field.
- Keys the catalog does not declare (`MailboxPermissions/ExcludedUsers`, the protected-principal keys) carry no default.

## Tests that pinned a deleted copy

- `ModuleCatalogTests.Catalog_DefenderEndpointDevices_DeclaresItsThreeConfigFields`: the line comparing the catalog
  default with `DefenderEndpointDeviceService.DefaultMaxDevices` is deleted with the constant; the line above it still
  pins `"100000"`.
- `DefenderEndpointDeviceServiceTests` and `RiskyUsersServiceTests`: the rows that named `DefaultMaxDevices` and
  `DefaultCeiling` now name the numbers, or read the catalog where the test derives a bound from the default.
