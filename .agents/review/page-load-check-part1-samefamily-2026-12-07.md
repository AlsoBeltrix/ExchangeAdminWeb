# The page-load check, part one (the safety layers; nothing starts the app), 490d97c6..b4445923 - same-family review, 2026-12-07

One Fable agent (the author Opus), read-only, blind, one general pass, before anything starts the app. The Codex
harness could not run. The prompt is the scratchpad's `codex\plcb1-prompt.txt`. Triage: `reviewer-comparison.md`.
The report follows verbatim.

---

# Blind review: the page-load check, part one (490d97c6 .. b4445923)

## Capability proof

1. `AGENTS.md` at the head: its first heading is `# Agent Guidance`.
2. `git rev-parse b4445923` prints `b4445923f9b67b25947fe1688bbe48e13679470a` (it is also the worktree's HEAD).

## Verdict

No CRITICAL and no HIGH finding. Six MEDIUM, eight LOW.

Used in the order their author describes, the layers leave the app no path I could find to the directory, Exchange, Graph,
the vault server or mail. Nothing in the range starts the app, opens a runspace, lists or imports a module, or binds beyond
loopback when its tests run as written.

Three things need a decision before part two is built on this:

- One table row is wrong, not merely unconfirmable: the check will read the real vault's bootstrap secret from the Windows
  credential locker (finding 1).
- Nothing makes Stage 0 a condition of the start: the hook's Stage A and B pass with the machine's real module path
  (finding 2).
- One test in the range runs the real DHCP server-list read against the directory if the refusal it tests is ever absent
  (finding 3).

How I worked: I read every file of the range, and the app code each table row cites. I ran only read-only `git` commands.
I did NOT build, run the tests or run the scan, so I could not confirm that `CallSiteTable` matches the compiled app or
that any test passes. Framework behaviour was checked against the public dotnet/runtime, dotnet/aspnetcore and
PowerShell v7.6.1 source; each such claim says so.

---

## Findings

### 1. MEDIUM - The credential-locker rows are wrong: the real vault secret is read when the vault client is constructed

Severity reason: nothing is sent, so MEDIUM. It is the one finding that happens with a perfectly wired part two, on
every run, and the reviewed table says it cannot. It is HIGH on any account whose locker holds the production entry.

Evidence, the table (`ExchangeAdminWeb.Tests/PageLoadCheck/CallSiteTable.cs:108`, used by rows :153-157):

    "the Windows credential locker of the account the process runs as, on this machine (...); its only caller is the
    vault client's sign-in (DelineaService), reached only for a module with a secret ID - none in a new store - and
    whose next step is a request through the HTTP client factory, which the stand-in refuses"

Evidence, the app:

- `Services/DelineaService.cs:94-95`, inside the constructor: `_credentialTarget = vault.CredentialTarget;` then
  `LoadCredentials();`
- `Services/DelineaService.cs:175-177`: `var (username, password) = _readBootstrapCredentials(_credentialTarget);`
  which is `CredentialManagerService.ReadCredential` (:59).
- `Services/VaultSettings.cs:41`: `var credentialTarget = config["Delinea:CredentialTarget"] ?? "Delinea_Client";`
- `Services/DelineaService.cs:85`: `_secretServerUrl = vault.SecretServerUrl ?? throw ...` - the check passes `""`,
  which is not null, so the constructor goes on to line 95.
- `RunArguments.cs:28-29` passes `Delinea:SecretServerUrl` and `Delinea:PlatformTokenUrl` only; no credential target.

So the read is unconditional, at construction, under the production target name. No secret ID is involved.

Trigger: anything that resolves `DelineaService`. The check does it itself: `StandIns.cs:142-145` builds the DHCP
service with `provider.GetRequiredService<ModuleCredentialService>()`, and `Services/ModuleCredentialService.cs:35`
takes a `DelineaService`. So `StageB.ProveDhcp` and the `/dhcp-authorization` page both do it. So does every page that
injects `ProtectedPrincipalService` (`Services/ProtectedPrincipalService.cs:370`), which is most of them.

Predicted failure: where the run account's locker holds `Delinea_Client`, the test process holds the real vault client
id and secret for the whole run. Whether it does is a fact about the environment that nothing verifies. The secret goes
nowhere today: the HTTP stand-in refuses, and it records only method and URI while the secret travels in the body
(`DelineaService.cs:121-143`).

Better approach: pass `Delinea:CredentialTarget` as a name of the run's own (for example the prefix plus a GUID). A1 then
proves it, because every passed key is in `RunArguments.Expected`. Correct the row's evidence to say the read happens at
construction against a name no locker holds.

### 2. MEDIUM - Nothing makes Stage 0 a condition of the start; Stage A and B pass without it

Severity reason: latent until part two exists. If part two skips, misorders or ignores a Stage 0 proof, the app starts
with a green Stage A and B and its pages can read the real directory under the run account's rights. T2 and T5 would
report it after the fact, on the first run.

Evidence:

- `HostingHook.cs:29-30`, the constructor takes no evidence of Stage 0:
  `public HostingHook(RunSettings run, StandIns standIns, Func<IEnumerable<string>> environmentNames, Func<(string CurrentDirectory, string TempPath)> processPlaces)`
- `HostingHook.cs:100-103`: `ConfigureServices` runs `ProveConfiguration`, `ProvePlaces`, `ProveStandIns` and
  `ProveKnown`. None reads the module path, the scan or the watch.
- Every Stage 0 proof returns a list that nothing has to read: `EnvironmentScrub.Apply` (`EnvironmentScrub.cs:46`),
  `RunFolders.ProveFresh`, `ModulePath.Prove` (`ModulePath.cs:61`), `CallSitePin.Judge` (`CallSitePin.cs:35`),
  `NetworkWatch.SelfTest` (`NetworkWatch.cs:62`). A dropped return value compiles and proceeds.
- The call-site pin is described as a start condition. Its only caller is a unit test (`CallSitePinTests.cs:25-33`).
- `Stages.cs:64`, A1's excuse for environment names:
  `else if (!(environment.Contains(key) && !key.Contains(':', StringComparison.Ordinal)) && !FrameworkKeys.Contains(key))`
  `PSModulePath` is such a name, so the machine's real module path passes A1.
- A2's current directory and temp folder are whatever the caller's delegate returns (`HostingHook.cs:93`).

Stage 0c also undoes Stage 0a's proof, so 0a cannot be re-proven later:

- PowerShell rewrites `PSModulePath` on the first runspace it opens (v7.6.1 `ModuleIntrinsics.SetModulePath`).
  `EnvironmentScrub.Prove` then fails at `EnvironmentScrub.cs:77-78`, which demands the exact value.
- `ModulePath.cs:92-93` sets `state.ExecutionPolicy = ...Bypass`. v7.6.1 `InitialSessionState.Bind` then calls
  `SecuritySupport.SetExecutionPolicy(ExecutionPolicyScope.Process, ...)`, whose body is
  `Environment.SetEnvironmentVariable("PSExecutionPolicyPreference", executionPolicy);`. That name is on neither list.
- So the hook cannot be handed the allow-list: it would refuse its own Stage 0c. It must be handed the live names, and
  then A1 excuses whatever is set when it runs.

Trigger: a part two that builds the hook and invokes the entry point without 0c, or after a 0c that returned failures.

Predicted failure: `ADDirectorySearchService`, `ADOrganizationalUnitService` and `TrueLastLogonService` stay real by
design (`KnownRegistrations.cs`). With the module findable they query the directory as the run account. If 0a is the one
skipped, a name in `Security:AllowedGroups` is translated through LSA at `Program.cs:157-158`, before `Build()`.

Better approach:

- One `Stage0.Run(...)` that runs 0a to 0e in order, throws `PageLoadCheckRefusal` on any failure, and returns a token
  with an internal constructor that `HostingHook`'s constructor requires.
- In `ConfigureServices`, read the live facts instead of trusting delegates: `ProveNames` over the live names against
  `Survives`, `SetByTheCheck` and `PSExecutionPolicyPreference`; `ModulePath.JudgeEntries` on the live variable;
  `Environment.CurrentDirectory`; `TempFolder.Current()`.

### 3. MEDIUM - The DHCP must-fail test runs the real server-list read if the seal is ever absent

Severity reason: this is the one place where the range itself can touch the real directory. The repository's own rule
for new tests ("revert the fix, watch it fail") removes exactly the line that keeps the test safe.

Evidence, `StandInTests.cs:72-77`:

    var dhcp = new DhcpAuthorizationService(null!, null!, null!);
    _standIns.Seal(dhcp);
    ...
    await Assert.ThrowsAsync<InvalidOperationException>(dhcp.GetAuthorizedServersAsync);

Evidence, the method it calls (`Services/DhcpAuthorizationService.cs:28-41`): `using var runspace = NewRunspace();`
`runspace.Open();` then `Import-Module DhcpServer` and `Get-DhcpServerInDC`. The seam's default
(`DhcpAuthorizationService.cs:62`) is `DirectorySessionPool.DefaultRunspace`.

Trigger: `Seal` or `DhcpRunspace` broken by an edit, or deliberately reverted to prove the test bites. The test process
is not scrubbed, so the machine's own module path applies. The table itself marks this import as working with no
credential (`CallSiteTable.cs:250`).

Predicted failure: the test does fail, but only after it has opened a real runspace and run `Get-DhcpServerInDC` against
the real directory as the account running the gate.

Better approach: never call the service method in a test. Assert that `StandIns.DhcpSeamProperty(...).GetValue(dhcp)` is
`_standIns.DhcpRunspace`, and invoke `_standIns.DhcpRunspace` directly to see it record and throw.

The same shape, much milder: `StandInTests.cs:63` requests `https://graph.example.test/...`. With the refusal removed it
makes a real DNS query for that name. A loopback address would not.

### 4. MEDIUM - The module-path proof is a deny-list of two names, drawn from explicit imports only

Severity reason: Stage 0c is the only layer that prevents ambient-identity directory access; the others report it
afterwards. It holds for today's app, where every module command belongs to a hidden or credentialed module. It fails
open for anything else.

Evidence:

- `CallSitePin.cs:26-28` builds the hidden set from import rows flagged `WorksWithNoCredential`.
  `CallSitePinTests.cs:38` pins it to `["ActiveDirectory", "DhcpServer"]`.
- Import evidence is a literal holding `Import-Module` or a call to `ImportPSModule*` (`CallSiteScanner.cs:89-91`,
  `:99-100`). Auto-loading leaves none. `Services/TrueLastLogonService.cs:62` (`Get-ADDomainController -Filter *`) and
  `:89` (`Get-ADUser`) run with no import and no credential, and the service has no import row. The table's claim
  "Every method that imports a PowerShell module" (`CallSiteTable.cs:240`) is narrower than "every method that loads one".
- `ModulePath.cs:27-28` allows the user's `Documents\PowerShell\Modules` and `Program Files\PowerShell\Modules`. They
  are searched for the two names only, never shown to hold nothing else.
- `ModulePath.cs:115-119`: `.Select(o => o.BaseObject).OfType<PSModuleInfo>()` silently drops any output of another shape.
- `CallSitePin.cs:77-80`: an import row's count is one per literal. A second `Import-Module X` added inside an existing
  script literal, or a second name in an existing `ImportPSModule([...])`, changes nothing the pin reads.

Trigger: an app change that calls a command of a module installed in either PowerShell 7 folder, or adds an import to an
existing literal.

Predicted failure: the module loads in the check's process and runs as the run account. Stage 0c still passes.

What the proof does not cover, and whether the app reaches it today (I searched):

- Import by explicit path: none in the app.
- Windows PowerShell compatibility (`-UseWindowsPowerShell`, `powershell.exe`): none. If used, the 5.1 child process
  auto-loads from `System32\WindowsPowerShell\v1.0\Modules` even when that folder is off the path (v7.6.1 source, the
  comment on `GetModulePath(bool includeSystemModulePath, ...)`).
- A redirected Documents folder: each runspace open then walks a file share. Nothing checks that the folder is local.

Better approach: make it an allow-list. List every available module with no `-Name`, in each shape, and refuse any whose
`ModuleBase` is not under the hosted engine's own `Modules` folder. Refuse any output that is not a `PSModuleInfo`.

What I confirmed here against the v7.6.1 source: the class remark is right. `SetModulePath` appends the machine value only
when the process value equals the user-scope one, both unset included, so "set, never unset" is the right rule.
`EngineFolders()` matches `GetPersonalModulePath`, `GetSharedModulePath` and `GetPSHomeModulePath`. The listing imports
nothing and runs no command of either module.

### 5. MEDIUM - The pin fixes call sites, not the reachability the rows assert, and its classifications are free text

Severity reason: every non-PowerShell row is "closed" by a sentence about who reaches it. No count changes when that
sentence stops being true, so the pin keeps reporting safe.

Evidence:

- `Outbound.cs:36-40` treats three app members as wrappers "so that a new caller of one is a new site". That holds for
  a direct call only. `CallSiteTable.cs:214-215` says of `TranslateSidToNTAccount`: "its one caller is
  Services/SectionAccessGroupDirectory.cs:256, through ISectionAccessDirectoryCommands". That caller is an interface
  call, which the wrapper rule does not see. A second caller through the interface is not a site.
- The same holds for a new caller of `CredentialManagerService.ReadCredential`, of `ExoConnectionPool.FindCertificate`,
  or a new path into `ModuleConfig.NetBiosDomainOf`.
- `CallSitePin.cs:91`, the vocabulary:
  `^(PowerShell|PlainPrincipal|ThisMachine|StandIn\(.+\)|Closed\(.+\)|Action\(.+\)|StartUp\(.+\))$`
  with `CallSitePin.cs:53` asking only for non-blank evidence unless the word is `PowerShell`. So:
  - `PowerShell` is accepted on any target, an HTTP constructor included, with no evidence.
  - `Closed(C3)` (`CallSiteTable.cs:118`, `:120`) names a proof that does not exist in this range.
  - `StandIn(X)` is not checked against `StandIns.InterfaceSeams`.

Trigger: an app change that adds a caller to an existing site, or a table edit that copies the wrong classification.

Predicted failure: the pin test passes; the row's closure is no longer true. The two LSA translation rows have no
tripwire behind them either (finding 8), so nothing reports it.

Better approach:

- In the scan, count references (call, callvirt, ldftn) to each app member that holds a non-PowerShell site, and to the
  interface methods it implements. Pin those counts beside the site counts.
- Tie the vocabulary to facts: `PowerShell` only for targets in System.Management.Automation; `PlainPrincipal` only for
  `IsInRole`; `StandIn(X)` only where X is a seam A3 and B1 prove; `Closed(k)` only where k is a proof that exists in code.

### 6. MEDIUM - T2 counts new runspaces, not PowerShell use

Severity reason: `CallSiteTable.cs:111-112` rests every PowerShell row on two legs: "the modules that need no credential
cannot be found (Stage 0c) and any runspace is seen (T2)". The first is finding 4. This is the second.

Evidence:

- `RunspaceSentinel.cs:6`: "Tripwire T2: no PowerShell ran." What it measures is the id counter (`:28-36`). I confirmed
  in the v7.6.1 source that the id is a process-wide `Interlocked.Increment` in the `Runspace` constructor.
- The app reuses open runspaces. `Services/DirectorySessionPool.cs:162-163`: `PowerShell = PowerShell.Create();`
  `PowerShell.Runspace = runspace;` on a pooled runspace. A command in a warm session makes no runspace.
- `RunspaceSentinel.cs:21`: "Takes the baseline: after the app's warm-up, and again after each judged window."
  `LogWire.cs:55` ties the first baseline to the warm-up's log line. Everything the app does with PowerShell before that
  line is outside T2.
- `Check()` already takes a new baseline (`:34`). A `Baseline()` called after it, as the comment says to, discards any
  runspace made between the two.

Trigger: PowerShell run in a runspace opened before the first baseline, or in a session opened in an earlier window.

Predicted failure: T2 reports clean for a window in which the app ran PowerShell. Today nothing opens a kept runspace at
start-up (I read `Program.cs:443-551`), so the gap is latent.

Better approach: take the first reading before the entry point is invoked. Require the reading at the warm-up line to
show exactly the warm-up's own runspaces. Never call `Baseline()` after `Check()`. Treat one trip as failing every later
window, because reuse hides the rest. Reword the claim to "no runspace was made".

### 7. LOW - B3 proves the provider, not the key ring: the framework still loads and may create persisted keys

Evidence: `Stages.cs:211-215` ("B3: data protection keeps its keys in memory") and `StandIns.cs:130`
(`services.AddDataProtection().UseEphemeralDataProtectionProvider();`).

From the public aspnetcore source:

- `UseEphemeralDataProtectionProvider` replaces `IDataProtectionProvider` and nothing else.
- `AddDataProtectionServices` registers `ServiceDescriptor.Singleton<IHostedService, DataProtectionHostedService>()`.
- That service's `StartAsync` calls `_keyRingProvider.GetCurrentKeyRing()`.
- `XmlKeyManager.GetFallbackKeyRepositoryEncryptorPair` uses a `FileSystemXmlRepository` in the user profile when one is
  available, the HKLM registry otherwise.

The folder is `%LOCALAPPDATA%\ASP.NET\DataProtection-Keys` by Microsoft's documentation; I did not re-read that line of
source. `LOCALAPPDATA` and `USERPROFILE` survive the scrub.

Trigger: the app starting (`app.Run()`).

Predicted failure: the check reads the run account's real key ring, and writes a new `key-*.xml` there when none is
current. That is outside the run's root. It is not under ProgramData or a site folder.

Better approach: in `StandIns.Apply`, also point the key ring at the run's root (`PersistKeysToFileSystem` on a folder
of the run) or remove the hosted service's descriptor. Prove whichever in A3.

### 8. LOW - What T5 does not hear, and what its self-test does not prove

Evidence: `NetworkWatch.cs:15` says "It hears managed code only", which is honest. The gaps inside and around that:

- UDP. The dotnet/runtime `SocketsTelemetry` source has six events, for connect and accept only. `DatagramSent` is a
  counter. A `SendTo` with no connect is unheard.
- Native stacks reached from managed code: LSA name and SID translation, PowerShell remoting over WSMan, WMI,
  certificate chain retrieval, SMB and named pipes.
- Two of those matter here. WinRM remoting is the app's main outbound PowerShell transport (15 `Invoke-Command` sites
  and `New-PSSession`). The two LSA translation rows (`ModuleConfig.TranslateNetBiosDomain`,
  `OperatorMembershipDirectory.TranslateWithLsa`) are seen by no tripwire at all: not T1, T2 or T5.
- `NetworkWatch.cs:62-73`: the self-test proves the sockets source only. The `RequestStart` and `ResolutionStart` names
  (`:37`) are string matches with no live proof.
- The browser and its driver are outside every tripwire, as the comment says.

Better approach: state the two LSA rows as having no backstop, and make their closing proofs start conditions. Add one
refused request and one loopback-name resolution to the self-test.

### 9. LOW - The scan's API list has gaps the app does not use today

I searched the app's C# and Razor for each and found none in use, apart from one harmless property read
(`Services/ConferenceRoomService.cs:5432`).

- Reflection by name. `System.Runtime` is listed for `GetTypeFromProgID` and `GetTypeFromCLSID` only (`Outbound.cs:58`).
  `Type.GetType(string)`, `Activator.CreateInstance`, `Assembly.Load` and `MethodBase.Invoke` are not sites, and the
  directory libraries ship in the output folder with the PowerShell SDK.
- `CallSiteTable.cs:84` marks `System.Runtime.InteropServices` as `CannotReachOutside`. It holds `NativeLibrary`,
  `Marshal.GetDelegateForFunctionPointer` and `Marshal.BindToMoniker`. With `calli`, which is not in
  `CallSiteScanner.cs:44-47`, that is a platform call with no declaration.
- COM types declared in the app with `[ComImport]`: the call's target is the app's own assembly, so `Outbound.cs:29-30`
  returns `IsAppWrapper`, which is false.
- `System.Management.Automation.RunspaceInvoke` (makes its own runspace), `IdentityReferenceCollection.Translate`,
  `X509Chain.Build` and `X509Certificate2.Verify`.
- File shares through `System.IO`. The app refuses a UNC config database (`Services/Storage/ConfigStorePath.cs:50-55`)
  and a UNC BitLocker archive.

Better approach: list these members; mark `System.Runtime.InteropServices` as listed by member.

### 10. LOW - A4 cannot see factory registrations under framework types, and a `StandIn` disposition is never enforced

Evidence: `Stages.cs:153-155` selects a registration by `d.ServiceType.Assembly == app`,
`d.ImplementationType?.Assembly == app` or `d.ImplementationInstance?.GetType().Assembly == app`. `Stages.cs:157`
refuses only a key that is not on the list: `.Where(key => !known.ContainsKey(key))`. The `Disposition` value is never
read anywhere.

Trigger and failure:

- `services.AddSingleton<IHostedService>(sp => new AppWorker(...))`, or any factory lambda under a framework service
  type, has neither an app service type nor an implementation type. A4 does not see it.
- If a seam is dropped from `StandIns.InterfaceSeams`, the app's real registration stays, is on the list marked
  `Disposition.StandIn` (for example `KnownRegistrations.cs:102`), and passes A4 and A3.

Better approach: also select by `d.ImplementationFactory?.Method.Module.Assembly == app`. Refuse any registration that is
not the check's and whose listed disposition is `StandIn`.

Not confirmed: `ImplementationType` throws on a keyed descriptor in current .NET. If the framework registers one by
default, A4 throws inside `Build()`. That fails closed.

### 11. LOW - T3 is keyed on message text with no pin and no positive control

Evidence: `LogWire.cs:19-31` lists ten substrings; `:50-53` judges by `l.Message.Contains(...)`.

- All six app-side strings exist in the app at the head (I searched each). Nothing in the range fails if one is reworded.
- The four framework lines are logged at Debug. They arrive only if the passed override
  (`RunArguments.cs:37`) takes effect. The warm-up line that proves the sink is wired is Information level, so it does
  not prove that.

Predicted failure: a reworded message, or an override that does not take, leaves T3 silent on the very defect the check
exists for.

Better approach: assert each app-side string is a literal of the compiled app (the scanner already reads `ldstr`).
Require one Debug circuit line, such as "Update root components succeeded.", in each page's window.

### 12. LOW - The dead-man switch covers `HostBuilding` only

Evidence: `RunArguments.cs:13-15` and `Program.cs:431-435`: an app the hook never reached stops on a blank
`Audit:LogRoot`. I confirmed in the dotnet/runtime source that the hook's callbacks run inside `Build()` before the
provider exists. That part is sound. But `HostingHook.cs:84` supplies the audit root at `HostBuilding`, and Stage B runs
only if `HostBuilt` is heard (`HostingHook.cs:59-60`, `:109`).

Trigger: `HostBuilding` heard and `HostBuilt` not.

Predicted failure: the app starts fully with Stage B never run and `Host` null. The two events are raised by the same
framework method, so this is unlikely.

Better approach: supply `Audit:LogRoot` from a provider the hook fills only once Stage B has passed.

Related: a refusal thrown inside `Build()` lands in the app's own `catch (Exception ex)` (`Program.cs:589-592`) and
`Main` returns 0. The hook keeps no record of what it threw. Store it on the hook.

### 13. LOW - The run's root is trusted from `%TEMP%`

Evidence: `RunFolders.cs:29`: `new RunFolders(Directory.CreateTempSubdirectory(Prefix).FullName)`. Nothing checks where
that is.

Trigger: a run account whose temp folder lies under ProgramData.

Predicted failure: the run's folders, databases and logs are created there, against the standing rule.

Better approach: refuse a root under `Environment.SpecialFolder.CommonApplicationData`, or not on a local drive.

### 14. LOW - The tests: one tautology, several untested refusals

- `Stage0Tests.cs:91-99` (`TheEngineFolders_AreTheThreePowerShellPutsInFront`) asserts the code against a copy of
  itself. It does not show what PowerShell does. A change in PowerShell would still fail closed in `JudgeEntries`.
- No test covers:
  - `StandInSignInHandler.HandleAuthenticateAsync` (no cookie, a wrong cookie, the right one). This is the sign-in
    stand-in's whole rule.
  - `EnvironmentScrub.Apply` and `ModulePath.Prove`, the live halves.
  - `StageB.ProveDhcp`.
  - The hook's subscription and its dispatch of the two events.
  - A1's Serilog, `urls` and missing-key rules.
  - A3's sign-in, settings, data-protection and log-sink rules.
  - `RunFolders.DeleteOldRoots`.
- The must-fail tests I traced do fail when their refusal is removed, and for the reason they name. The exception is the
  cost in finding 3.
- The range's unit tests share a process with a future live run. They make runspaces, connect to loopback and swap the
  console. A live window must take its readings at its own start, or these trip it.

---

## The mandate's questions, answered

### What the scan sees and does not see

| Shape | Seen? | What closes the gap |
|---|---|---|
| Delegates and method groups | Yes (`ldftn`, `ldvirtftn`) | - |
| Interface or virtual dispatch | By the declared target only | An app implementation's body is scanned; a library one needs constructing, which is a site |
| Callers of an app wrapper through an interface | No | Nothing (finding 5) |
| Generics | Yes; an owner it cannot name counts as a site | - |
| `calli` | No | Needs `ldftn` (seen) or a native pointer (finding 9) |
| Reflection, `Activator` | No | Nothing (finding 9); unused |
| `dynamic`, expression trees | No | Their libraries are unmarked, so the pin refuses |
| P/Invoke, `DllImport`, `LibraryImport` | Yes, declaration and call | - |
| COM by ProgID or CLSID | Yes | - |
| COM types declared in the app | No | Nothing (finding 9); unused |
| Windows Runtime projections | Yes, taken whole | - |
| Static constructors, field initialisers | Yes | - |
| Closures, async, local functions | Yes, folded to the source member | Iterators are not in the sample test |
| Top-level statements | Yes (`<Main>$` folds to `Main`) | - |
| Razor and source-generated code | Yes, it is compiled IL | - |
| String-built PowerShell | No | Stage 0c and T2 only (findings 4, 6) |
| Code inside referenced libraries | No | The library table, a judgement |

I read the opcode decoder and operand skipper against the IL operand types and found them complete. An unknown opcode
throws.

### Is the outbound list complete for this app?

Yes for today's code. I searched the app for directory, DNS, socket, web-request, process, registry, WMI, event-log,
impersonation, certificate-chain, platform-call and reflection APIs. What exists is listed: `PowerShell.Create`,
`RunspaceFactory`, `ImportPSModule`, the HTTP factory, `SmtpClient`, `X509Store`, `PasswordVault`, `IsInRole`, and the
LSA translations. The one socket in the app is inside a PowerShell script (`Services/TrueLastLogonService.cs:70`), behind
`Get-ADDomainController`.

### The table, row by row (every row that is not PowerShell)

| Rows | Verdict |
|---|---|
| `IsInRole` x3 (`GroupAuthorizationHandler`, `JobAuthorizationSnapshot`, `ProtectedPrincipalServicerService`) | Confirmed. The stand-in principal is a plain `ClaimsPrincipal`; B2 proves every scheme. |
| `ModuleConfig.NetBiosDomainOf` and `TranslateNetBiosDomain`, `Closed(C3)` | Code paths confirmed (`ModuleConfig.razor:2461`, `:2490-2516`, `:2530-2538`). The closing proof is not in this range. |
| `CertificatePicker.LoadCertificates`, `ExoConnectionPool.FindCertificate` | Confirmed local: this machine's certificate stores, read only. |
| HTTP x7 (`CreateClient`) | Confirmed. Each client comes from the injected factory, which A3 and B1 prove is the stand-in. |
| `CredentialManagerService.ReadCredential` x5 | Local, but the evidence is wrong (finding 1). |
| `EmailService.SendEmailOrThrowAsync` | Confirmed. Host and port are read from configuration (`EmailService.cs:68`, `:71`), which A1 proves. |
| `OperatorMembershipDirectory` constructor rows, `TranslateWithLsa` | Confirmed. The only name callers are `Program.cs:158` and `AuthorizationGroupInventory.cs:168`; the second goes through the stand-in. The first runs before `Build()`, so it is closed by 0a and 0b alone; A1 confirms afterwards. |
| `PowerShellDirectoryCommands.TranslateSidToNTAccount`, `SectionAccessGroupDirectory` constructor | Confirmed: one caller, inside the replaced class. Not pinned (finding 5). |
| `Program.Main` x2 | Confirmed (`Program.cs:158`, `:287`). |

Could not confirm:

- Every PowerShell row's count, and that the table matches the compiled app at all. That needs the scan to run.
- The `CannotReachOutside` marking of the third-party libraries. From memory only, MsgReader checks the certificates of
  a signed message, which can fetch revocation data through Windows' own stack. It is reached only by uploading a signed
  `.msg` (`Services/HeaderAnalysisService.cs:123`), never by a page load.
- The import flag for `ExchangeOnlineManagement` rests on a new config database as well as A1
  (`ExoConnectionPool.cs:245-247` reads the module store first).

### The environment and settings

Sound, given Stage 0 runs (finding 2).

- The scrub is a real allow-list, with a structural rule that holds whatever the list says.
- The command line is the last source, and the content root comes from it before any settings file is read
  (dotnet/runtime `HostApplicationBuilder` source).
- The environment is Production, so no user secrets load; the app has no `UserSecretsId` anyway.
- No key-per-file source exists.
- A blank `ConfigStore:Path` resolves under the content root (`ConfigStorePath.cs:36-37`), so the config database is new.
- A1 fails closed on any key nobody passed.

Three notes:

- The surviving variables' values are not checked.
- A real `appsettings.json` at the repository root is, I believe, copied into the check's output folder by the build.
  Only the content root keeps it unread.
- What the app reads before `Build()` (`Program.cs:36-38`, `:59`, `:152-158`, `:240`) is covered by Stage 0 and the
  command line alone.

### The stand-ins

Sound.

- Each stand-in is pure code, records, then fails as its seam documents an outage.
- The DHCP seam: a rename throws inside `Build()`. The factory constructs and seals before anything else holds the
  instance. The app constructs the service nowhere else.
- The sign-in stand-in:
  - Not reachable from another machine: `urls` is proven to be `127.0.0.1:0` and the Kestrel section empty.
  - Another local user can connect but is anonymous without a 256-bit random cookie, compared in fixed time.
  - It lives in a test assembly the app project excludes, so it cannot ship.
  - The Negotiate package's directory look-up is opt-in and the app does not set it.
  - Nothing yet proves the addresses actually bound; part two should read them after the start.
- The HTTP stand-in records method and URI only. The app sends its secrets in bodies and headers. I read the Delinea,
  Graph and Defender token requests.

### What the range does when its tests run here

As written: no runspace is opened (two tests construct one unopened), no module is listed or imported, every listener
binds loopback, the only folder written is a temp subfolder that is deleted, the console is restored, no host is built
and the app is never started. The exception is the conditional one in finding 3.

### The gate

- Sound: the solution entry; the main test project's `PageLoadCheck\**` exclude; the app project's existing
  `ExchangeAdminWeb.Tests\**` exclude, which covers the nested folder; package pins and audit settings equal to the main
  test project's; no coverage collector, so the coverage floor still reads the main project's report; parallelisation
  off inside the assembly.
- Not verified: that CI's `--collect:"XPlat Code Coverage"` only warns for a project with no collector.
- For the owner: `WhereItRuns.RefusalForThisMachine()` returns null and nothing calls it. As written the check runs
  wherever the gate runs, the production host included.
