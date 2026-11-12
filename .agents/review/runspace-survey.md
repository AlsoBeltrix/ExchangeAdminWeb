# ActiveDirectory module import and runspace creation: the copies as they stand

Surveyed at `e359aa12` for plan row 3.9 (`docs/SharedPiecesAndSlop-Plan.md`), ledger row B9. One row per copy.
Line numbers are those of `e359aa12`.

Two shared pieces already exist:

- **The import**, `ActiveDirectoryModuleImport.Import(ps)` (`Services/ActiveDirectoryModuleImport.cs`): adds
  `Import-Module -Name ActiveDirectory -ErrorAction Stop`, invokes it, and in a `finally` clears the commands and the
  error stream. A module that cannot load is the thrown `RuntimeException`; nothing is logged; nothing is disposed (the
  caller owns the PowerShell). After it returns or throws, the PowerShell has no queued command and no error record.
- **The runspace**, `DirectorySessionPool.DefaultRunspace()` (`Services/DirectorySessionPool.cs:56`):
  `InitialSessionState.CreateDefault()`, execution policy `Bypass`, `RunspaceFactory.CreateRunspace(iss)`, returned
  **not opened**. No module in the session state. Nothing caught, nothing logged, nothing disposed (the caller opens and
  disposes). Already used by `DirectorySessionPool`, `ADDirectorySearchService.CreateCheckRunspace`,
  `InvokingUserIdentifierDirectory.Open` and `ProtectedPrincipalService.DefaultDirectoryRunspace`.

## 1. Imports of the ActiveDirectory module

### Already through the shared import (not copies)

`AccountLockoutRemediationService.CreateAdPowerShell` :1106, `ADAttributeEditorService` :1190 and :1377,
`ADDirectorySearchService.ProbeAvailability` :988, `ADOrganizationalUnitService` :111, `ConferenceRoomService` :1879,
:1984, :2185, :2300 (through `directory.EnsureImported`), `DirectorySessionPool.Open` :106, `EmergencyDisableService`
:476, :648, :716, :879, `GroupManagementService` :120, :294, :403, :685, :859, :962, :1178, :1392,
`InvokingUserIdentifierDirectory` :41, `SelfServiceGroupService.GroupWithIdentityExists` :1254 and
`SelfServiceGroupService.PrepareAdRunspace` :1284 (six callers).

### Hand-written imports

Every copy adds the same command with the same parameters as the shared import (`Import-Module -Name ActiveDirectory
-ErrorAction Stop`), so a module that cannot load throws the same exception from the same `Invoke`. None logs. None
disposes anything itself: each PowerShell and runspace is held by a `using` in the method that owns it (or by the test
that supplied it). The copies differ from the shared import in two cleanup steps only, traced per copy below:

- **(a) after a clean import** the shared import clears the error stream; a copy that clears only the commands leaves a
  record the import wrote past `Stop` in the stream.
- **(b) after a throwing import** the shared import clears the commands and the stream in its `finally`; a copy with no
  `finally` leaves the `Import-Module` command queued.

| Copy | Cleanup after a clean import | Cleanup after a throw | What reads the PowerShell next | Mark |
|---|---|---|---|---|
| `Comms10kService.QueryMemberDns` :98 | `InvokeAndClear`: commands only | `InvokeAndClear`: stream cleared in `catch`, commands in `finally`, rethrown | `ReadMemberDns` :112, whose first statement is `ps.Streams.Error.Clear()`. On a throw the `using` disposes the PowerShell and runspace | **identical to the shared import in effect**: (a) the stream is cleared before anything reads it; (b) same |
| `Comms10kService.QueryMemberDetails` :190 | as above | as above | the batch loop, each pass starting with `ps.Streams.Error.Clear()` :197; the list is non-empty (:179) so there is a pass | identical in effect, as above |
| `Comms10kService.QueryBatchCandidates` :324 | as above | as above | `ReadAddressCandidates`, each pass starting with `ps.Streams.Error.Clear()` :340 | identical in effect, as above |
| `Comms10kService.PerformReplace` :467 | as above | as above; the throw reaches the method's `catch ... when (!clearDispatched)`, which logs "Comms10k write preparation failed ..." and returns the refusal "Directory write preparation failed before any change: {message}" | `ReadTargetByGuid` :721, whose second statement is `ps.Streams.Error.Clear()` (the first only compares a GUID) | identical in effect, as above; the refusal and its log line come from the method's own `catch`, which stays |
| `Comms10kService.QueryTargetGroup` :803 | as above | as above | `ReadTargetByGuid`, as above | identical in effect, as above |
| `DhcpAuthorizationService.AuthorizeServer` :90 | commands only | none: the throw leaves the method with the command queued; the caller's `using` disposes the PowerShell | `DiscoverDomainController` :196: its first read's `finally` clears the stream (:226) on every path before the change's `HadErrors` check; nothing reads the stream or `HadErrors` before that clear | identical in effect: (a) cleared unread; (b) the PowerShell is not used again after the throw |
| `DhcpAuthorizationService.DeauthorizeServer` :159 | as above | as above | as above | identical in effect, as above |
| `LicensingUpdatesService.ResolveUsers` :229 | commands only | none: the throw leaves the method; the owning overload's `using` disposes | the per-identity loop: no statement reads the stream or `HadErrors`; each pass's `finally` clears the stream (:286) | identical in effect: (a) nothing ever reads the stream; (b) the PowerShell is not used again |
| `LicensingUpdatesService.ApplyChanges` :322 | commands, then the error stream (:323-:326) | none, as above | the per-row loop, whose writes check `HadErrors` | identical in effect: (a) the same two clears; (b) the PowerShell is not used again |
| `SelfServiceGroupService.ResolveListedMemberByGuid` :982 | commands only | none: the throw leaves the method; its `using` disposes | one `Get-ADObject -ErrorAction Stop` invoke; nothing reads the stream or `HadErrors`; then disposal | identical in effect: (a) nothing reads the stream; (b) the PowerShell is not used again |
| `SelfServiceGroupService.ResolveUserMember` :1141 | commands only | none, as above | one `Get-ADUser -ErrorAction Stop` invoke; nothing reads the stream or `HadErrors`; then disposal | identical in effect, as above |

### Imports that are not this import

| Copy | What it does | Mark |
|---|---|---|
| `DhcpAuthorizationService.GetAuthorizedServersAsync` :36 | `Import-Module -Name DhcpServer -ErrorAction Stop` on the local session, commands cleared, no `finally` | **differs: another module.** The shared import names ActiveDirectory and takes no module name |
| `DhcpAuthorizationService` :106 and :171 | `Import-Module DhcpServer -ErrorAction Stop 2>$null` inside the script block `Invoke-Command` runs on the domain controller | **differs: another module, imported in the remote session inside the change's own script**, error stream redirected |
| `ExoConnectionPool.CreateConnected` :936 | `Import-Module -Name ExchangeOnlineManagement -ErrorAction Stop`, commands and stream cleared in a `finally` | **differs: another module.** Same cleanup shape |
| `ADDirectorySearchService.SearchRunspace` :721, `BitLockerLiveDirectorySearch.CreateRunspace` :244, `PowerShellDirectoryCommands.CreateRunspace` :171 | `iss.ImportPSModule("ActiveDirectory")`: the module is loaded by the session state when the runspace opens | **differs: no `Import-Module` command.** The failure is the open's, not an invoke's; there is no PowerShell to clear |

## 2. Runspace creation

### Factories (a method or delegate that hands back a runspace)

| Factory | Session state | Modules | Opened | On failure | Mark |
|---|---|---|---|---|---|
| `DirectorySessionPool.DefaultRunspace` :56 | `CreateDefault`, `Bypass` | none | no | throws; nothing to dispose | **the shared piece** |
| `ADAttributeEditorService.CreateDirectoryRunspace` :990 (internal virtual test seam) | `CreateDefault`, `Bypass` | none | no | throws; nothing to dispose | identical to the shared piece |
| `ADDirectorySearchService.ProbeRunspace` :971 (default of the `CreateProbeRunspace` seam) | same | none | no | same | identical to the shared piece |
| `ADOrganizationalUnitService.DirectoryRunspace` :42 (default of the `CreateDirectoryRunspace` seam) | same | none | no | same | identical to the shared piece |
| `Comms10kService.CreateReplaceRunspace` :522 (internal virtual test seam) | same | none | no | same | identical to the shared piece |
| `EmergencyDisableService.CreateDirectoryRunspace` :455 (internal virtual test seam) | same | none | no | same | identical to the shared piece |
| `ExchangeServiceBase.CreateOnPremRunspace` :206 (internal virtual test seam) | same | none | no | same | identical to the shared piece |
| `ExoConnectionPool.DefaultConnectRunspace` :182 (default of the `ConnectRunspace` seam) | same | none | no | same | identical to the shared piece |
| `GroupManagementService.CreateDirectoryRunspace` :1357 (internal virtual test seam) | same | none | no | same | identical to the shared piece |
| `SelfServiceGroupService.CreateDirectoryRunspace` :1294 (internal virtual test seam) | same | none | no | same | identical to the shared piece |
| `ConferenceRoomService.OpenDirectoryRunspace` :1725 (protected virtual test seam) | same | none | **yes**; an `Open` that throws leaves the runspace undisposed | throws | **differs: it opens the runspace.** Its first three statements are the shared piece's |
| `ADDirectorySearchService.SearchRunspace` :717 (default of the `CreateSearchRunspace` seam) | `CreateDefault`, `Bypass` | **`ActiveDirectory` in the session state** | no | throws | **differs: the module is in the session state** |
| `BitLockerLiveDirectorySearch.CreateRunspace` :240 | `CreateDefault`, `Bypass` | **`ActiveDirectory` in the session state** | **yes**; disposed when `Open` throws | rethrows | **differs: module in the session state, opened, disposed on a failed open** |
| `PowerShellDirectoryCommands.CreateRunspace` :167 | `CreateDefault`, `Bypass` | **`ActiveDirectory` in the session state** | **yes**; disposed when `Open` throws | rethrows | **differs: as BitLocker's** |

`ExchangeServiceBase.OpenOnPremRunspace` :187 and `ADDirectorySearchService.GetOrCreateRunspace` :685 open what a
factory above made (cancellation looks, a kept session); they build no session state and are not copies.

### Runspaces built inline (no factory)

Each is the shared piece's three statements written out, bound with `using var runspace`, then `runspace.Open()`. No
module in the session state, nothing caught around creation, disposal by the `using`.

| Copy | Mark |
|---|---|
| `Comms10kService.QueryMemberDns` :91, `QueryMemberDetails` :183, `QueryBatchCandidates` :317, `QueryTargetGroup` :796 | identical to the shared piece |
| `DhcpAuthorizationService.GetAuthorizedServersAsync` :29, `AuthorizeServerAsync` :72, `DeauthorizeServerAsync` :143 | identical to the shared piece |
| `LicensingUpdatesService.ResolveUsers` :210, `ApplyChanges` :299 | identical to the shared piece |
| `SelfServiceGroupService.GetGroupMembersAsync` :233, `ChangeMemberAsync` :541, `QueryBatchCandidates` :852, `ProbeGroupIdentities` :912, `ResolveListedMemberByGuid` :974, `ResolveUserMember` :1133, `GroupWithIdentityExists` :1233 | identical to the shared piece |

### PowerShell instances with no runspace of the app's making

`AccountLockoutRemediationService` :628, :893 and `CreateAdPowerShell` :1100, `TrueLastLogonService` :132: a bare
`PowerShell.Create()` whose runspace PowerShell opens for itself (no `Bypass` policy set). **Differs: no session state is
built at all.** Not copies.

`PowerShellWarmUp.Open` :108 opens a runspace from a session state handed to it, to warm the process; it sets no policy
and is not a session any service uses. Not a copy.

## What was moved (branch `refactor/p3-9-runspace-csv`)

- **Imports.** All eleven hand-written imports of the ActiveDirectory module call `ActiveDirectoryModuleImport.Import`:
  Comms-10k five, DHCP Authorization two, Licensing Updates two, Self-Service Groups two. No service adds
  `Import-Module -Name ActiveDirectory` by hand any more. The imports of other modules (DhcpServer locally and in the
  remote script, ExchangeOnlineManagement) and the three session-state imports stay, for the differences in the table.
- **Factories.** The nine factories marked identical return `DirectorySessionPool.DefaultRunspace`; where the factory
  was only the default of a delegate seam (the availability probe, the OU enumeration, the Exchange Online connect
  step) the delegate now defaults to the shared piece and the private method is gone. The virtual test seams stay as
  seams. `ConferenceRoomService.OpenDirectoryRunspace` builds through the shared piece and still opens the runspace
  itself.
- **Inline runspaces.** All sixteen are `using var runspace = DirectorySessionPool.DefaultRunspace();`.
- **Not moved**, each for the difference in its row: `ADDirectorySearchService.SearchRunspace`,
  `BitLockerLiveDirectorySearch.CreateRunspace`, `PowerShellDirectoryCommands.CreateRunspace` (the module is in the
  session state; the last two also open the runspace and dispose it on a failed open), and the bare
  `PowerShell.Create()` sites, which build no session state.

Tests: `DefaultRunspaceTests` pins the shared session's shape (unopened, `Bypass`, no module) and runs five of the
services' own factories against it. The moved imports that an executed test reaches are DHCP Authorization's two
(`DhcpAuthorizationPowerShellLifecycleTests`), Licensing Updates' two (`LicensingUpdatesPowerShellLifecycleTests`) and
Comms-10k's replace (`Comms10kRefusalTests` and its siblings, through `CreateReplaceRunspace`). **No executed test
reaches the other six** - Comms-10k's four read methods and Self-Service Groups' `ResolveListedMemberByGuid` and
`ResolveUserMember` - because each builds its own real runspace with no seam; their equivalence rests on the trace in
the table above and on the shared import's own tests (`DirectoryModuleImportTests`).
