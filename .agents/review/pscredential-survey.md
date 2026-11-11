# PSCredential from a vault secret: the copies as they stand

Surveyed at `64c810a2` for plan row 3.8 (`docs/SharedPiecesAndSlop-Plan.md`), ledger row B8. One row per copy.
Line numbers are those of `64c810a2`.

Every copy takes the three strings a vault secret yields (user name, password, domain), decides the user name the
credential carries, copies the password into a `SecureString`, and returns `new PSCredential(name, password)`. None
reads the vault itself: the secret is fetched by the caller (through `ModuleCredentialService`, or a directory-read
secret through `DelineaService`), and a missing or unreadable secret is refused by the caller before the builder is
reached. None logs anything; none caches anything.

The user-name rule of the twelve: the name as given when it contains `\` or `@`, otherwise `domain\name`.

| Copy | Used for | Blank domain, bare name `svc` | Password made read-only | Mark |
|---|---|---|---|---|
| `ADAttributeEditorService.CreateCredential` :2401 | AD Attribute Editor reads and writes | `\svc` | no | identical to the twelve |
| `AccountLockoutRemediationService.CreateCredential` :1128 (takes the tuple) | Account Lockout directory and session commands | `\svc` | yes | identical to the twelve, read-only |
| `Comms10kService.CreateCredential` :811 | Comms-10k target group reads and writes | `\svc` | no | identical to the twelve |
| `ConferenceRoomService.CreateAdCredential` :3009 | Conference Rooms AD writes | `\svc` | yes | identical to the twelve, read-only |
| `DhcpAuthorizationService.CreateCredential` :259 | DHCP authorisation | `\svc` | no | identical to the twelve |
| `EmergencyDisableService.CreatePSCredential` :1325 | Emergency Disable AD steps | `\svc` | no | identical to the twelve |
| `ExchangeServiceBase.ConnectOnPrem` :692 (inline) | every on-premises Exchange session | `\svc` | yes | identical to the twelve, read-only |
| `GroupManagementService.CreateCredential` :1566 | Group Management | `\svc` | no | identical to the twelve |
| `LicensingUpdatesService.CreateCredential` :521 | Licensing Updates | `\svc` | no | identical to the twelve |
| `PermissionValidator.CreateCredential` :1268 | the validator's directory-read credential | `\svc` | no | identical to the twelve |
| `ProtectedPrincipalService.CreateCredential` :2548 | protected-principal directory reads | `\svc` | no | identical to the twelve |
| `SelfServiceGroupService.CreateCredential` :1609 | Self-Service Groups | `\svc` | no | identical to the twelve |
| `BitLockerLiveDirectorySearch.GetCredentialAsync` + `BuildCredentialUserName` :225, :409 | BitLocker Recovery live AD search | `svc` | yes | **the rule to keep**: a blank (null, empty or white-space) domain leaves the name as given |
| `DelineaService.Keep` :299 | holding a fetched secret in memory for five minutes | not applicable | yes | **not a copy of this behaviour**: it stores the raw user name with no domain rule, as a container for the password; the domain is kept beside it and the three strings are handed back to the callers above |

## The differences, exactly

1. **Blank domain.** The twelve build `\svc` when the domain is empty and `   \svc` when it is white space.
   BitLocker returns `svc`. For every other input the thirteen produce the same user name: BitLocker tests `\` and `@`
   with ordinal string comparison, the twelve with a character comparison, which is the same test.
2. **Read-only password.** Four copies call `MakeReadOnly()`; nine do not. The password's characters are the same
   either way, and no caller appends to the `SecureString` afterwards (each passes the credential straight to a
   `-Credential` parameter or a session), so a read-only password is not observable to any of them.
3. **Checks before the builder.** BitLocker returns no credential when the user name or the password is blank; that
   stays in `GetCredentialAsync`, with its caller's own refusal. `PermissionValidator` has a like check before its
   builder. The other copies build from whatever the vault returned.

No test names any of these methods or pins their text.

## Which blank domains a copy can receive

`DelineaService.GetCredentialsBySecretIdAsync` returns no credential when the secret's user name, password or domain
is null or empty, so every copy fed from the vault never sees an empty domain or an empty name. A domain of white
space only does pass that check: it is the one blank domain a copy can receive in production, and for a bare name the
twelve built `   \svc` from it where BitLocker built `svc`.

## What was moved (branch `refactor/p3-7-graph-pscred`)

`VaultCredential.ToPSCredential(username, password, domain)` in `Services/ModuleCredentialService.cs` is the one
builder: BitLocker's user-name rule, password read-only. All thirteen copies call it and their own methods are gone.
`DelineaService.Keep` is unchanged.
