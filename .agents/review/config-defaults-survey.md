# Module config defaults: the reads that carry a fallback (PARTIAL)

**Partial - work paused before any code.** Surveyed at `1946b761` for plan row 3.11 (`docs/SharedPiecesAndSlop-Plan.md`),
ledger row B11. Read from the source, nothing executed. Line numbers are those of `1946b761`. The "proposed" column is
the agent's intent, not yet done and not approved.

The catalog's `DefaultValue` is read by one place today: the Module Configuration editor
(`Components/Pages/ModuleConfig.razor:467`, `:535`, `:549`, `:566`, through `GetConfigValue` at `:1453`), which
shows it for a key with no stored row. No service reads it.

| # | Read | Module | Key | Fallback at the read | Catalog default | Same? | Proposed |
|---|---|---|---|---|---|---|---|
| 1 | `Services/AccountLockoutRemediationService.cs:323` (via `ReadIntConfig` `:1156`) | AccountLockoutRemediation | DefaultThrottleLimit | `32` (unset or not a whole number) | `"32"` | same | move |
| 2 | `Services/AccountLockoutRemediationService.cs:1154` | AccountLockoutRemediation | MaxSweepTargets | `10000` | `"10000"` | same | move |
| 3 | `Services/BitLockerRecoveryService.cs:22`, used `:349` | BitLockerRecovery | SearchResultLimit | `50` (unset, not a number, or <= 0) | `"50"` | same | move |
| 4 | `Services/IntuneDeviceService.cs:562` (`ClampSearchResultLimit`, static) | IntuneDevices | SearchResultLimit | `50` | `"50"` | same | move |
| 5 | `Services/RiskyUsersService.cs:374`, used `:369` (`ClampCeiling`, static) | RiskyUsers | MaxTotalRows | `10000` | `"10000"` | same | move |
| 6 | `Services/DefenderEndpointDeviceService.cs:257`, used `:1759` (`ClampMaxDevices`, static) | DefenderEndpointDevices | MaxDevices | `100000` | `"100000"` | same | move |
| 7 | `Services/DefenderEndpointDeviceService.cs:411` | DefenderEndpointDevices | IncludeDiscoverySources | `true` (absent or blank; a non-boolean reads false, which is not a default) | `"true"` | same | move |
| 8 | `Services/LicensingUpdatesService.cs:82` | LicensingUpdates | AllowedLicenseTypes | `"E5,EOP2+SOP2,F3,F3+EOP1"` (absent or blank) | the same text | same | move |
| 9 | `Services/MigrationService.cs:34` | Migration | HybridEndpoint | `"hybrid1"` (no stored row; appsettings `Migration:HybridEndpoint` first when the module has no config at all; a stored blank stays blank; unreadable config reads blank) | `"hybrid1"` | same | move |
| 10 | `Services/MigrationService.cs:37` | Migration | CloudQuotaGB | `"99"` and `99` (two literals: no stored row, and a value that is not a whole number) | `"99"` | same | move |
| 11 | `Services/MigrationService.cs:35`, `:36` | Migration | CloudTargetDeliveryDomain, OnPremTargetDeliveryDomain | `""` (the parameter's default) | `""` | same | move with 9 |
| 12 | `Services/UsageTelemetryService.cs:149` | AdminEventLog | UsageTelemetryEnabled | `true` (absent or blank) | `"true"` | same | move |
| 13 | `Services/PermissionValidator.cs:162` | MailboxPermissions | PreventSelfGrant | `true` (no stored value and no appsettings `Security:PreventSelfGrant`) | `"true"` | same | move |
| 14 | `Services/ExoConfigFallback.cs:23`, used `:42` | ExchangeOnline | CertificateSubject | `"CN=EXO-Automation"` (no stored row and no appsettings entry) | `"CN=EXO-Automation"` | same | move |
| 15 | `Services/CloudPasswordResetService.cs:717` | CloudPasswordReset | FillMissingEmployeeId | off (`FillSwitch.Off`, absent or blank) | `"false"` | same | move |
| 16 | `Services/TicketValidationService.cs:89` | BitLockerRecovery, CloudPasswordReset | ValidateTickets | presence only, i.e. off (absent or blank) | `"false"` | same | NOT move: the read serves any module id handed to it, and a module that declares no such field has no catalog default to take |
| 17 | `Services/ConferenceRoomService.cs:51` | ConferenceRooms | RestrictedMailTip | `"This is a restricted room. Email {RestrictedContactEmail} for assistance with booking this room."` | `""` | **DIFFERS** | stays, listed |
| 18 | `Services/ConferenceRoomService.cs:53` | ConferenceRooms | ExecMailTip | `"Only exec admins may book this room."` | `""` | **DIFFERS** | stays, listed |
| 19 | `Services/ConferenceRoomService.cs:36` (`Cfg`, the other keys) | ConferenceRooms | the eight groups and three contact addresses | `""` | `""` | same | not looked at further |

## The two that differ (rows 17, 18)

The editor shows an empty box for both (catalog default `""`). The service applies its sentence only when the key has
**no stored row** (`GetValue(...) ?? fallback`): an administrator who never saved the field gets the sentence; a stored
blank row reads as blank and the room gets an empty mail tip, although the field's description says "blank uses the
built-in default". Not verified whether the editor's save can store a blank row for these keys. Finding for the
supervisor, not fixed.

## Not yet surveyed

Reads of keys the catalog does not declare (`ExcludedUsers`, the protected-principal secret keys); the default restated
in three field descriptions ("default 10000", "default 100000", "Defaults to 50"); `deploy.ps1:15`
(`$CertSubject = "CN=EXO-Automation"`); README. Tests that pin a default through a service constant
(`DefenderEndpointDeviceService.DefaultMaxDevices`, `RiskyUsersService.DefaultCeiling`) not yet listed.
