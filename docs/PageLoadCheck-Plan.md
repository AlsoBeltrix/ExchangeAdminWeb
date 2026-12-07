# Page-Load Check Plan

Status: Draft (the owner's answer "a" of 2026-12-07 is the authority; reviewed once, blind, 2026-12-07, and repaired in this revision - section 10; one choice is with the owner - "Owner choice")
Owner: Michael
Last verified against code: `53ea10e1`, 2026-12-07. Its shipped code is byte-identical to `2507a053`, what dev runs
(`git diff --stat 2507a053 HEAD -- . ":(exclude).agents" ":(exclude)docs"` prints nothing).

## Exec summary

**What it is.** A new step in the checks every change must pass before it is called ready. It starts the real app
with a stand-in sign-in and a stand-in directory, opens every page in a headless Edge, and fails unless each page
goes live and answers a click.

**What it gets you.** The kind of fault that made dev unusable at 2.37.93 - pages that load and never go live - is
caught by a machine before you deploy, not by you after. It is run against the fix before you deploy again: it must
fail on what dev runs today and pass on the fix. Anything else of that kind hiding behind this fault is found here.

**What it costs.** It ships nothing: the app you deploy is not changed and no version moves. It adds one test-only
package (Playwright), one line in the existing test project's file, and about five minutes to each full run of the
checks. It is its own piece of agent work with one review. Dev stays down some hours longer while it is built and run.

**Biggest risk: what the app can reach while the check runs it.** As planned the check runs on this server, which
hosts production and dev and is in the real domain. Exactly what stands between the app and the outside:

- *Replaced by stand-ins that refuse:* the Windows sign-in; the questions the app asks the directory about the
  operator and about groups; every web call (the vault, Graph, ServiceNow, Defender); the DHCP server list. Mail
  goes to a dummy listener on the same machine.
- *Hidden:* the Active Directory and DHCP PowerShell modules. The check takes them off its own process's module
  path and will not start the app until it has shown they cannot be found. Tried on this server: with that done,
  neither can be listed.
- *Left real, because the app offers no place to swap them:* the app's own PowerShell for module actions (about 75
  places), Exchange Online (shut by leaving its settings empty, which the app itself refuses on), the directory
  search behind the type-ahead boxes, and a few direct Windows calls that look up a group's name. Two independent
  readings of every page agree that, as the check sets the app up, none of these goes anywhere when a page is
  merely opened: the PowerShell, the search and the name look-ups do not run, and Exchange Online refuses at its
  empty settings. The check opens pages, changes the theme and follows menu links; it presses no module's button
  and types in no box.
- *What the check would notice, and fail on, if that stopped being true:* any call into a stand-in from a place
  nobody listed; any PowerShell the app starts; any network connection opened by .NET code in the app. It notices
  after that one call has been made.
- *What it would not notice:* a direct Windows call to the directory that is neither PowerShell nor a .NET network
  connection - in practice a name look-up - if a later change put one on a page's opening path. Against that the
  check has a guard before it runs and none while it runs: it reads the built app and refuses to start it if it
  contains any outside call that is not on a reviewed list. So the hole needs two mistakes: such a call added to an
  opening path, and that call entered on the list as harmless and passed by review. If both happened, the check
  would make that look-up in the real directory on every run, and nothing would report it.

That last case is an exception to your rule that nothing is probed against the real directory. Accepting it or not
is the one choice this plan puts to you ("Owner choice", below): run the check here and on the build machine and
accept that gap (recommended), or run it only on GitHub's build machine, which is in no domain - no gap, but a dead
page is then found a step later, after a push, and the check is slower to build.

**The other limit.** A pass means every page came alive - the framework's own word that every part of the page,
the module's own area included, was started on the server - and answered one click on the theme picker. It does not
mean any feature works, and it cannot see what only the real site has (Windows sign-in, IIS, the real directory).

**What approving it authorised.** Your answer "a" on 2026-12-07: build it now and run it against the fix before
you deploy again. Beyond that this plan takes nothing - no change to the shipped app, no second package, no
setting, nothing installed on the server - and asks one thing: where it runs.

## 1. Goal

The owner's decision, as put to him and answered "a" (`.agents/decisions.md`, entry 2026-12-07): add a page-load
check to the gate. It starts the app with stand-in sign-in and directory (no real AD, Exchange or vault), opens
every page in a headless Edge, and fails unless each page goes live and answers a click. It ships nothing. Build
it now and run it against the fix before he deploys again.

Why: no step of the gate starts the app and loads a page; every test stands in for the framework
(`.agents/state.md`, section 8, bullets of 2026-12-07).

## 2. Non-goals

- No module's real work is done: no lookup, no write, no button of any module is pressed, nothing is typed.
- No change to shipped code, to `ExchangeAdminWeb.csproj`, to `Program.cs`, or to any version.
- No second package, no browser download, nothing installed, no setting added to the app.
- Not a replacement for the owner's dev checks, for unit tests, or for review.
- The fix for the dev defect (`fix/gate-release-context`) is another agent's work.

## 3. Acceptance criteria

- AC1. The gate runs the check where section 6.7 (lines W1 to W4) says, with no manual step.
- AC2. Every routable page of the app is loaded: Home, every route of `Modules/ModuleCatalog.cs`, the pages
  outside the catalog, and `/module-config/{ModuleId}` once per catalog module. The list comes from the compiled
  app; a new page is covered with no edit, and a new route with a parameter and no covering rule fails the check.
- AC3. Each page passes only if: its request answers 200 at the address asked for; its tab goes live; the
  framework says the tab's root components were added (6.5, step 3); one browser-to-server-to-browser round trip
  completes; the framework's error bar, the access notice and the session-ended notice stay hidden; the page's own
  document logs no error.
- AC4. On each transport (WebSockets, long polling) these paths pass: first load; enhanced navigation to two pages
  on the same tab; on tabs that are no longer fresh, an action and an enhanced navigation; a reload.
- AC5. The safety rule (6.3): the app is not started unless every proof of Stage 0 holds; it cannot finish building
  unless Stages A and B hold; no page is opened unless Stage C holds; a tripwire of 6.3.3 fails the run.
- AC6. On the code as deployed (`2507a053`) the check fails on the first page, and the failure names the
  framework's own report of the failed root-component add. On the fix it passes. The coder shows both runs.
- AC7. Edge missing, the app not starting, a refusal of 6.3, or the run exceeding its ceiling fails the check with
  a plain message. Nothing is ever skipped.
- AC8. The existing gate still passes unchanged: build, format, both test projects, the coverage floor, Pester.
- AC9. The app's entry point is started exactly once in the check's process, and for the first time only after the
  proofs and tripwires exist and their own must-fail tests pass on made-up inputs (section 7, order of work).

## 4. Failure behaviour

| Step / dependency | If it fails | What the run shows | State afterward |
|---|---|---|---|
| Edge (channel `msedge`) absent | fixture throws | every test FAILS: "Microsoft Edge was not found ... the page-load check does not download a browser and does not skip" plus Playwright's own text | host stopped; `<root>` kept, as after any failing run (6.8, limit 7) |
| A Stage 0 proof fails (environment, a module still findable, an unlisted outside call or library, the network listener deaf) | the entry point is never invoked | every test fails: "refused to start the app", each failed proof named | nothing of the app ran |
| The check's hook did not run | Program.cs stops itself at :431-435 (no audit root) | "the check's hook did not run", with the app's own Fatal line from the captured console | a container was built; no warm-up, no migration, no listener |
| A Stage A or Stage B proof fails | thrown inside `builder.Build()`; Program.cs:589 catches it | every test fails, each failed proof named | no host; nothing started |
| The entry point returns before the host starts, for any other reason | fixture throws | every test fails with the captured console text (a failure before `Build` is written only there) and the path of the run's log | `<root>` kept for reading |
| Stage C fails | host stopped before any page is opened | every test fails, each failed proof named | nothing was served to a browser |
| A stand-in is called | the call is refused and recorded | not on the expected list: that test fails and the run stops (later tests fail at once, no page opened) | nothing left the process |
| The app opens a runspace, changes the module path, or .NET code opens a connection | seen at the end of the test it happened in | that test fails and the run stops, naming the tripwire | 6.8, limit 1 |
| A page does not go live | wait ends at 30 s | that page fails with the framework's Debug lines for its circuit; after three in a row the rest of the sweep fails at once, naming the first | host kept for the other tests |
| Run exceeds 10 minutes | watchdog | remaining tests fail: "exceeded its ceiling" | host stopped |

## 5. Rollback / blast radius

Take the check out of the gate (6.7, W2) and the gate is as it was. Nothing shipped is touched, so production and
dev cannot be affected by the check's code. What the check can affect while it runs is the machine it runs on;
section 6.3 and 6.8 are the whole of that.

## 6. Design

Claims about this repository quote file and line at `53ea10e1`.

**Two surveys of what a page load does.** The planner's (every `.razor` file and the services its lifecycle
methods call, made before the first draft) and the blind reviewer's (2026-12-07: every `OnInitialized*`,
`OnParametersSet*` and `OnAfterRender*` under `Components/`, the layout, the injected services, the outbound
primitives). They agree: **as the check configures the app, nothing a page does when it is loaded leaves the
process, and the only PowerShell on a load path is the DHCP page's server list.** The planner re-read the lines
quoted here; lines marked (survey) or (review) were not re-read.

### 6.1 Where it lives

A separate test project, `ExchangeAdminWeb.Tests/PageLoadCheck/ExchangeAdminWeb.PageLoadCheck.csproj`. Reasons,
each from the code:

- **Its own process.** The check changes process-wide state the 14,075 tests must not see: the environment, the
  current directory (Program.cs:34 writes `logs/app-.log` relative to it), the console, Serilog's static
  `Log.Logger` (Program.cs:18, :595), `MailboxGuidIdentityRefusal.Logger` (Program.cs:421), and a listener on every
  host built in the process.
- **Under `ExchangeAdminWeb.Tests\`, not beside it.** The app project compiles every `.cs` under the repository
  root except what `ExchangeAdminWeb.csproj:10` excludes (`ExchangeAdminWeb.Tests\**`), and the Pester guard at
  `tests/ps/DeployInvariants.Tests.ps1:2238` treats every tracked `.cs` outside `ExchangeAdminWeb.Tests/` as app
  source. A folder anywhere else would need an edit to the shipped project file. The existing test project gets one
  line so it does not compile the nested folder: `<DefaultItemExcludes>$(DefaultItemExcludes);PageLoadCheck\**</DefaultItemExcludes>`.
- **No friend access.** `InternalsVisibleTo` names only `ExchangeAdminWeb.Tests` (`ExchangeAdminWeb.csproj:30`).
  The check uses public members only, with one stated exception (6.3.1, DHCP).

Project file: `Microsoft.NET.Sdk`; `net10.0-windows10.0.17763.0`; `xunit.v3` 3.2.2, `xunit.runner.visualstudio`
3.1.5, `Microsoft.NET.Test.Sdk` 18.5.1 (the existing project's versions); `Microsoft.Playwright` 1.65.2, pinned;
the four NuGet-audit lines of `ExchangeAdminWeb.Tests.csproj:12-17`; the transitive pin
`System.Security.Cryptography.Xml` 10.0.13 that the existing test project carries for the same graph
(`ExchangeAdminWeb.Tests.csproj:41-45`) - an existing pin, not a new package. No `coverlet.collector`: the
coverage floor reads the NEWEST `coverage.cobertura.xml` under `TestResults` (`tools/Test-CoverageFloor.ps1:80-81`),
and a second report from this project could be the one it reads. One assembly-level fixture; test
parallelisation off for the assembly (one operator, one status frame, one log window per test).

### 6.2 Hosting the real program

The check runs the app's own entry point - `Program.cs`, not a copy of its wiring - in the test process, **once
per process**:

1. `typeof(ExchangeAdminWeb.Modules.ModuleCatalog).Assembly.EntryPoint.Invoke(null, [args])` on a background
   thread. `Program.cs:15` passes because `ConfigDbCli.TryRun` returns false unless `args[0]` is `db`
   (`Services/Storage/ConfigDbCli.cs:39`).
2. Before that, the check subscribes to the `Microsoft.Extensions.Hosting` diagnostic listener. Its `HostBuilding`
   event hands over the builder as an `IHostBuilder` while `builder.Build()` (Program.cs:418) is running; the
   callbacks the check registers on it are applied inside that `Build()`, to the app's own configuration and
   service collection, before the container is created (`HostApplicationBuilder.Build` and
   `HostBuilderAdapter.ApplyChanges`, dotnet/runtime `release/10.0`: configuration callbacks first, then service
   callbacks, then `_createServiceProvider()`). Its `HostBuilt` event hands over the `IHost`, still inside
   `Build()`. Neither event is wrapped in a `try`: an exception thrown by the check's handler leaves `Build()`
   (same source, `HostBuilder.cs`; Microsoft's own `HostFactoryResolver` stops an app this way, by throwing from
   its `HostBuilt` handler). A second `HostBuilding` in the process makes the handler throw.
3. The check waits for `IHostApplicationLifetime.ApplicationStarted`, or for the entry point to return first -
   Program.cs:589-592 catches every start-up failure and returns 0, so "returned before started" is the failure
   signal, reported with the captured console text.
4. Stop: `IHost.StopAsync()`; `app.Run()` (Program.cs:587) returns and the thread ends.

Settings go in as command-line arguments, because Program.cs reads configuration before `Build`
(`Security:AllowedGroups` and `AdminGroups` at :36-38, the revalidation settings at :152-155, the vault at :240):

```
--environment=Production            (the app's own default; Development is not used: it changes Program.cs:560-564)
--applicationName=ExchangeAdminWeb  (else the test host's name is used and the static-asset manifest is not found)
--contentRoot=<root>\app            --urls=http://127.0.0.1:0
--Audit:LogRoot=                    (blank on purpose: only the check's hook supplies it - 6.3.2, the three stops)
--ConfigStore:Path=
--Security:AdminGroups:0=<group SID>
--Authentication:RevalidationEnabled=true   --Authentication:RevalidationInterval=00:00:30
--Delinea:SecretServerUrl=  --Delinea:PlatformTokenUrl=
--ExchangeOnline:AppId=     --ExchangeOnline:Organization=
--ServiceNow:Enabled=false  --ServiceNow:InstanceUrl=
--Email:SmtpHost=127.0.0.1  --Email:SmtpPort=<the run's sink port>  --Email:AdminNotificationEmail=
--Serilog:MinimumLevel:Override:Microsoft.AspNetCore.Components.Server.Circuits=Debug
```

The command line outranks every other source for the keys it names. It cannot remove a key it does not name, and
those can come only from the process's environment variables and from `appsettings*.json` in the content root
(Microsoft Learn, Configuration in ASP.NET Core, "Default app configuration sources": command line, non-prefixed
environment variables, user secrets in Development only, the two appsettings files, then the host's own: command
line, `DOTNET_` and `ASPNETCORE_` variables). The check empties both before it starts the app: Stage 0.

`Application:PathBase` is left at its default, so the site is served under `/ExchangeAdminWeb` as Program.cs:554
and `App.razor:10` have it. `<root>` is one new folder from `Directory.CreateTempSubdirectory`, with the prefix
`ExchangeAdminWeb.PageLoadCheck-`.

Static files: in Production the framework does not load the static-web-assets manifest, and the content root has
no `wwwroot`. In its `HostBuilding` callback the check calls
`StaticWebAssetsLoader.UseStaticWebAssets(environment, configuration)` on the registered `IWebHostEnvironment`,
which serves `wwwroot`, the scoped CSS bundle and `_framework/blazor.web.js` (a static web asset in .NET 10)
read-only from where the build left them. The manifest is copied beside the app's assembly in the test output.

**Probed, twice** (throwaway projects in the session scratchpad; nothing of this app was started).
*Hosting and Edge* (a three-file app that is not this one; .NET SDK 10.0.403, runtime 10.0.14, Edge 158.0.4370.61,
Playwright 1.65.2): a top-level `Program` with a swallowing `try`/`catch` hosted exactly this way; `HostBuilding`
payload `HostApplicationBuilder+HostBuilderAdapter`; a service replaced; a setting passed as an argument visible to
a read before `Build`; content root moved; Production; Kestrel bound to `http://127.0.0.1:<dynamic>`; all three
kinds of static file served; headless Edge through channel `msedge` from an agent's shell with no install step; a
page went live, a select round-tripped through JS interop, an enhanced navigation kept the document, a reload came
back live, with no console error across the reload - on WebSockets and, with the browser's `WebSocket` and
`EventSource` removed by an init script, on long polling (0 WebSockets, 47 `/_blazor?id=` requests). Without
`--applicationName` every static file was 404: that argument is load-bearing.
*The PowerShell module path* (Microsoft.PowerShell.SDK 7.6.1, the app's version, in an xUnit test process; it
listed modules and nothing else): 6.3.2, Stage 0c.

### 6.3 The safety rule

The check may never reach a real directory, Exchange, Graph, the vault, ServiceNow, mail or DHCP. Five layers;
none rests on a fact about this environment. What each stops, sees and misses is drawn together in 6.3.5.

**Layer 0 - what the check does.** It loads pages, changes the theme, follows links of the navigation menu, and
reloads. Its page helper has no other verb: no module control is touched and nothing is typed.

#### 6.3.1 Layer 1 - every outbound seam, and how it is closed

"Stand-in" means a class in the check's project registered in place of the app's, refusing by default: every
member that would go outside records the call in the run's refusal ledger and fails the way the seam documents an
outage. The fakes of the existing suite are private to their test classes and in another assembly, so the check
writes its own, on their model (named in the last column).

| Seam (registration) | Reached on a page load? | Closed by | Modelled on |
|---|---|---|---|
| `IOperatorMembershipDirectory` (Program.cs:171): AD read of the operator's groups, and Windows name translation | Yes, every page: the page request (`PageRequestRevalidationMiddleware.cs:78`), the tab's open check, every policy | Stand-in. Answers one account SID - the stand-in operator's - with one group and "enabled"; any other SID, and `TranslateGroupName`, throw `DirectoryUnavailableException` | `StandInDirectory`, `OperatorAccessCheckTests.cs:607`; `PolicyDirectoryRuleTests.cs:890` |
| The same class built outside the container at Program.cs:158 (`new OperatorMembershipDirectory().TranslateGroupName`), BEFORE `Build` and so before any stand-in | Start-up | Not called: it is invoked only for an entry that is a name (`CircuitRevalidationSettings.cs:167-173`). The one entry the check passes is a SID, and Stages 0a and 0b keep the environment and the content root from adding another | - |
| `ISectionAccessGroupDirectory` (Program.cs:320) | Start-up (`sectionAccessSids.Run()`, Program.cs:472), only for stored names; the store is new | Stand-in, refuses | `StandInSectionAccessGroups`, `ModuleGroupVerifyEngineTests.cs:224` |
| `IOperatorDirectory` (Program.cs:312) | Yes: Message Analysis pre-fills the operator's address in its first interactive render (`OperatorEmailResolver.cs:65`) | Stand-in, refuses. The resolver is fail-soft (`OperatorEmailResolver.cs:78-80`), so the page goes live with an empty box. An EXPECTED refusal | - |
| `IGroupGrantDirectory` (Program.cs:314), `IOrganizationalUnitDirectory` (Program.cs:308) | No (a click on Module Configuration) | Stand-ins: `IsAvailable` false, the rest refuse | `SettingsPageHarness.cs:669`, `:746` |
| `ADDirectorySearchService` and `ADOrganizationalUnitService` as CONCRETE registrations (Program.cs:309, :307), injected by type (`AdminSettings.razor:18`, the type-ahead boxes; review). The three rows above replace only the interfaces that forward to them | No. The constructor does nothing (`ADDirectorySearchService.cs:50-53`); the first directory contact is `IsAvailable` (`:30-47`), read from a box's input handler (`ADIdentityAutocomplete.razor:112-123`) or a click | LEFT REAL - sealed classes with no seam. Layer 0 types in no box. If reached anyway: the module cannot be found (Stage 0c) and the runspace is seen (T2) | - |
| `IBitLockerLiveDirectorySearch` (Program.cs:302) | No (a search) | Stand-in, refuses | `FakeLiveDirectorySearch`, `BitLockerRecoveryTests.cs:147` |
| `AdSiteDirectory` (instance, Program.cs:287) | No (a Defender search) | Replaced by `new AdSiteDirectory(() => throw <refusal>)` (public constructor, `AdSiteDirectory.cs:34`) | - |
| `IHttpClientFactory` - Graph, the vault (`DelineaService.cs:80`), ServiceNow, Defender, sign-in logs; the app has no `new HttpClient(` | Yes, up to the factory: Named Locations asks for its Graph client in `OnInitializedAsync`, so in the prerender and again in the circuit (`NamedLocations.razor:289`, `:304`), and Service Health after its first render (`ServiceHealth.razor:345-349`). Both stop at `GraphClientFactory.cs:107-110` (`SecretIdNotSet`) before the vault or any request, because no module has a secret ID in a new store. The other Graph pages only read whether one is set | Stand-in for `IHttpClientFactory` and `IHttpMessageHandlerFactory`: every client's handler refuses every request | `NoNetwork`, `SettingsPageHarness.cs:833`; `NoHttpClients`, `EmergencyDisableSecondSignOutTests.cs:5317` |
| `DhcpAuthorizationService` (Program.cs:297) | YES, unconditionally: `DhcpAuthorization.razor:188` -> `:279` -> `Get-DhcpServerInDC` (`DhcpAuthorizationService.cs:24-41`), in the prerender and again in the circuit | The real class, with its own test seam `NewRunspace` (`DhcpAuthorizationService.cs:62`, "A TEST SEAM") set to a function that refuses before any runspace exists. The seam is `internal`, so the check sets it by reflection and refuses to build if it is not found. The page catches it and shows its load error (`DhcpAuthorization.razor:282-286`). An EXPECTED refusal, twice per load. Second lock: Stage 0c | - |
| The ActiveDirectory and DhcpServer PowerShell modules, imported by name (`ActiveDirectoryModuleImport.cs:28`, `ADDirectorySearchService.cs:721`, `BitLockerLiveDirectorySearch.cs:244`, `PowerShellDirectoryCommands.cs:210`, `DhcpAuthorizationService.cs:33`, `:115`, `:187`): the routes that need no credential, only the account the process runs as | Only the DHCP list (refused first, above) | Unfindable in the check's process, proven before the app is started: Stage 0c | - |
| `ExoConnectionPool` (Program.cs:400), Exchange Online | Yes: Blocked Senders loads its list in its first interactive render (survey: `BlockedSenders.razor:192`, `:210`) | NOT a stand-in. The pool's own refusal: it throws before asking for a slot when `AppId` or `Organization` is blank (`ExoConnectionPool.cs:306-309`), and its import of the Exchange module comes later (`:936`). The store is new, both are passed blank, Stage A proves both blank | - |
| On-premises Exchange and every credentialed AD write | No (an action) | No credential can be had: every one comes from the vault, the vault is HTTP, HTTP refuses | - |
| `EmailService` (Program.cs:365), SMTP | No page sends mail on load (both surveys) | `Email:SmtpHost` defaults to `localhost` (`EmailService.cs:68`), so the check points host and port at its own loopback listener, which accepts, records the attempt and closes. No administrator address is set (`EmailService.cs:116` skips) | - |
| Windows name look-up in page code (`ModuleConfig.razor:2504-2506`) | Only for a stored group that has a stored display name (`ModuleConfig.razor:2530-2531`) | The check stores none; Stage C proves the display-name store empty after seeding | - |
| `PowerShellWarmUp` (Program.cs:443) | Start-up | Left as it is: one local runspace, opened and disposed, nothing run in it (`PowerShellWarmUp.cs:106-110`) | - |
| Sign-in: Negotiate (Program.cs:44-45) | Every request | Every authentication scheme's handler type is replaced by the stand-in sign-in (`AuthenticationOptions.SchemeMap`), so Windows authentication cannot run. The stand-in signs a request in only if it carries the run's random cookie; the listener is `127.0.0.1` only | `ProbeAuthenticationHandler`, `PageRequestRevalidationTests.cs:1850-1858` |
| Config, jobs and usage databases | Start-up and every page | All three are under the content root: `ConfigStorePath.cs:36-37` with the key blank, Program.cs:88, :103 | - |
| Audit and operational logs, exports | Start-up and every page | `Audit:LogRoot` = `<root>\audit`, supplied by the hook (`JsonlLogService.cs:32-33`, `ExtendedLogService.cs:54-55`, `MessageTraceExportStore.cs:57`); `logs/` by the current directory | - |
| Data-protection keys (the framework writes them to the user profile by default) | Start-up | `AddDataProtection().UseEphemeralDataProtectionProvider()`, as `PageRequestRevalidationTests.cs:1993` | that line |
| The browser's own traffic | Whole run | Edge is launched with `--host-resolver-rules=MAP * ~NOTFOUND, EXCLUDE 127.0.0.1` and `--no-proxy-server` (assumption A3) and a profile under `<root>\tmp`. What cannot be claimed of Edge: 6.8, limit 7 | - |
| `C:\ProgramData` | - | No `.cs` or `.razor` of the app names it (search of the tree); only the install and deploy scripts do, and the check runs none | - |

**Not replaced, and why it is still closed for what the check does.** 27 service files open PowerShell
themselves - about 75 `PowerShell.Create()` or `RunspaceFactory.CreateRunspace` sites (a source search; 6.3.4 gives
the exact count) - inside sealed or concrete classes that pages inject by type, so no registration can stand in
for them. Apart from the DHCP list, none is on a load path (both surveys); they run on an operator's action, which
Layer 0 never performs. If one ran all the same: the two modules that work without a credential cannot be found
(Stage 0c), every credential comes from the vault and the vault refuses, and the runspace is seen (T2).

#### 6.3.2 Layer 2 - proofs, in the order the app could act

No proof that guards the outside runs after the thing it guards. Each proof is a pure function of what it is
handed - the environment, a configuration, a service collection, a provider - so its own must-fail tests run on
made-up inputs and never start the app (section 8).

**Stage 0 - before the entry point is invoked.** A failure here means the app is never started.

- 0a. **The environment is emptied.** Every variable of the check's process whose name is not on a pinned list is
  removed; then the check sets its own. What survives - operating-system names only: `ALLUSERSPROFILE`, `APPDATA`,
  `CommonProgramFiles`, `CommonProgramFiles(x86)`, `CommonProgramW6432`, `COMPUTERNAME`, `ComSpec`, `HOMEDRIVE`,
  `HOMEPATH`, `LOCALAPPDATA`, `NUMBER_OF_PROCESSORS`, `OS`, `PATH`, `PATHEXT`, `PROCESSOR_ARCHITECTURE`,
  `PROCESSOR_IDENTIFIER`, `PROCESSOR_LEVEL`, `PROCESSOR_REVISION`, `ProgramData`, `ProgramFiles`,
  `ProgramFiles(x86)`, `ProgramW6432`, `PUBLIC`, `SystemDrive`, `SystemRoot`, `USERNAME`, `USERPROFILE`, `windir`.
  Set by the check: `TEMP` and `TMP` (`<root>\tmp`: the app's `Path.GetTempPath()` at
  `HeaderAnalysisService.cs:116`, Playwright's driver and Edge's profile take it from there), `PSModulePath` (0c),
  `PSModuleAnalysisCachePath` (a file under `<root>\tmp`), `POWERSHELL_TELEMETRY_OPTOUT=1`.
  *Proof:* every name now in the environment is on one of those two lists; none contains `__` or `:`; none begins
  `ASPNETCORE_` or `DOTNET_`. The last two rules are structural: they hold whatever a later edit adds to the list.
  This is what keeps a stray `Security__AllowedGroups__0`, `Kestrel__Endpoints__...` or `Serilog__...` out of the
  app, and with 0b it is the ONLY guard for what Program.cs reads before `Build` (:36-38, :59-61, :152-158, :240):
  a group NAME in either list would send Program.cs:157-158 to a real Windows name look-up before any stand-in
  exists. Probed with exactly this list: PowerShell runspaces of every shape open under it. Not probed:
  Playwright's driver and Edge under it (A8).
- 0b. **Folders.** `<root>` is new. `<root>\app` is created empty by the check - so no `appsettings*.json` is in
  the content root - and is made the current directory (Program.cs:34). From here on the console is captured:
  Program.cs writes a failure before `Build` only to its bootstrap console logger (:18-20, :65, :165, :244, :591).
  Roots of earlier runs older than seven days, recognised by the check's own prefix, are deleted.
- 0c. **The Active Directory and DHCP modules cannot be found.** `PSModulePath` is SET to `<root>\psmodules`, an
  empty folder. It is never left unset: PowerShell 7 rebuilds the process's `PSModulePath` every time a runspace
  is opened (`ModuleIntrinsics` constructor -> `SetModulePath()`, PowerShell v7.6.1,
  `engine/Modules/ModuleIntrinsics.cs`). It puts three folders in front of what the variable held - the user's
  (`Documents\PowerShell\Modules`), the Program Files one (`PowerShell\Modules`) and the hosted engine's own
  `Modules` - and adds the MACHINE's value only when the process's value equals the user-scope variable, which
  includes both being unset. The machine's value is where the Windows PowerShell folders come from, System32 among
  them, and that is where the two modules are installed. It does not append the System32 folder by itself.
  *Proof:* in a runspace of each shape the app's sites use - `RunspaceFactory.CreateRunspace(InitialSessionState.CreateDefault())`
  (`ADDirectorySearchService.cs:719-722`, `BitLockerLiveDirectorySearch.cs:242-246`), the same with
  `ExecutionPolicy.Bypass` (`DirectorySessionPool.cs:56-61`, `PowerShellDirectoryCommands.cs:208-209`), and a bare
  `PowerShell.Create()` - each opened WITHOUT the module import those sites then make -
  `Get-Module -ListAvailable -SkipEditionCheck -Name ActiveDirectory, DhcpServer` returns nothing; and afterwards
  every entry of the process's `PSModulePath` is one of the three folders above (computed as PowerShell computes
  them, not named) or `<root>\psmodules`. The proof lists; it imports nothing and runs no command of either module.
  **Probed on this server.** As inherited: `ActiveDirectory` 1.0.1.0 is listed from
  `System32\WindowsPowerShell\v1.0\Modules`, and `DhcpServer` 2.0.0.0 from the same folder with
  `-SkipEditionCheck`. With 0a and this step: neither is listed, with or without `-SkipEditionCheck`, in any of
  five shapes (the three above, `RunspaceFactory.CreateRunspace()` and `CreateDefault2()`), and the process's
  variable after each open is exactly the four entries. With the variable left unset: the machine's two folders
  are back and `ActiveDirectory` is listed again.
  **Where it cannot hold.** If either module is installed in the user's or the Program Files PowerShell 7 folder,
  the list finds it and the check refuses to start, naming the folder. It does not run unprotected. Those two
  folders cannot be taken off the path without writing outside `<root>`.
  **What it covers.** `Import-Module` by name, `ImportPSModule`, and a command of either module run without an
  import all look along this one variable (same source file, `GetModulePath`). That an import then FAILS was not
  probed - the brief forbade importing - and is read from that source. What it does not cover is 6.3.5.
- 0d. **No outside call is unlisted** (6.3.4): the compiled app holds no outbound call site and no library that is
  not on the check's reviewed list.
- 0e. **The network listener hears** (T5): the check opens one connection to its own mail sink, before the
  refusal ledger is opened, and its listener must report it. A deaf listener refuses.

**Stage A - inside `builder.Build()`, before the container exists** (the hook's service callback; it throws, so
the exception leaves `Build()`, Program.cs:589 catches it and nothing has started).

- A1. **Every configuration key is accounted for.** Each key of the app's configuration that holds a value is
  (i) one the check passed on the command line or supplied in the hook, holding that value; or (ii) a name without
  `:` that is in the scrubbed environment; or (iii) on a pinned list of keys the framework itself adds - empty to
  begin with; a key the first run names is added only where the framework's source or documentation shows the
  framework sets it, is named in the hand-back, and is never a key the app reads. Anything else refuses, by key
  name. Stated on their own as well: `Security:AdminGroups` has exactly one child, the group SID;
  `Security:AllowedGroups`, `Security:SectionAccess` and `Kestrel` have none; `Serilog` holds only the one
  override; `urls` is `http://127.0.0.1:0`; the vault, Exchange Online, ServiceNow and mail keys are as passed.
- A2. **Places.** `IWebHostEnvironment.ContentRootPath`, the current directory, `Path.GetTempPath()` and
  `Audit:LogRoot` are inside `<root>`; `ConfigStore:Path` is blank; `EnvironmentName` is `Production`.
- A3. **Stand-ins are the last word.** After the check's replacements, the last descriptor for each of
  `IOperatorMembershipDirectory`, `ISectionAccessGroupDirectory`, `IOperatorDirectory`, `IGroupGrantDirectory`,
  `IOrganizationalUnitDirectory`, `IBitLockerLiveDirectorySearch`, `IHttpClientFactory`,
  `IHttpMessageHandlerFactory` is the check's type; `AdSiteDirectory` and `DhcpAuthorizationService` are the
  instances the check built (the DHCP seam was found and set); the sign-in replacement and the ephemeral
  data-protection provider are registered.
- A4. **No registration is new.** Every descriptor whose service or implementation type is in the app's assembly
  is on the check's list of known registrations, marked `StandIn` or `Real`. A type not on the list - a service
  added to Program.cs after this plan - refuses until someone adds it. This list makes no claim about what a
  `Real` service does: that evidence is 6.3.4 (its call sites) and the tripwires.

**Stage B - inside `builder.Build()`, the container just built, before Program.cs:421** (the `HostBuilt`
handler; it throws the same way).

- B0. Stage A ran to its end in this process. (A listener that heard `HostBuilt` but not `HostBuilding` stops here.)
- B1. Resolved from the host, each seam of A3 is exactly the check's stand-in type or instance.
- B2. Every scheme of `IAuthenticationSchemeProvider.GetAllSchemesAsync()` has the stand-in sign-in as its handler
  type.
- B3. `IDataProtectionProvider` is the ephemeral one.

**The three stops** that make a missed hook fail closed, each enough on its own:
1. A proof of Stage A or B fails: thrown inside `Build()`; no host exists.
2. `HostBuilt` is heard without Stage A: B0 throws inside `Build()`.
3. Neither event is heard: the app stops itself. `Audit:LogRoot` is blank on the command line, which outranks
   every source the app loads by itself, and only the hook's configuration callback, added after them, supplies
   the real one. Without it Program.cs
   throws at :431-435, after `Build()` (:418) and one logger (:421), and before the PowerShell warm-up (:443), the
   migrations (:445 on) and `app.Run()` (:587). Verified against those lines and against `ApplyChanges`
   (the hook's configuration callbacks are applied to `HostApplicationBuilder.Configuration`). That
   `WebApplicationBuilder.Configuration`, which :431 reads, is that same object was not re-read in source; if it
   were not, the app would stop at :431 on every run - closed, and seen on the first.

**Stage C - after the host has started, before any page is opened.**

- C1. The one bound address is `http://127.0.0.1:<port>` with a non-zero port.
- C2. A request without the run's cookie gets 401. It is made through Playwright's request API - by Playwright's
  driver, another process - so the check's own process still opens no connection (T5).
- C3. After seeding (6.4): every policy alias reads back the stand-in group;
  `SectionAccessService.GetGroupDisplayNames()` is empty; the `ExchangeOnline` module configuration holds no
  `AppId` or `Organization`.
- C4. The check's log sink has received the warm-up's line, waited for up to 60 seconds (so a sink that is not
  wired cannot pass in silence; T2 takes its baseline from the same line).

Between Stage B and Stage C, Program.cs runs its own start-up (:421-551) with the stand-ins already in place: one
local runspace (the warm-up), the stores created under `<root>`, the SID migration through its stand-in.

#### 6.3.3 Layer 3 - tripwires

Checked at the end of every test. T1, T2, T4 and T5 are about the outside: once one has tripped, every later test
fails at once without opening a page. T3 is about the page under test and is judged for that test alone.

- T1. **Refusal ledger.** Only the expected refusals may be in it: the DHCP runspace seam on
  `/dhcp-authorization`, and `IOperatorDirectory.FindUserBySid` on `/message-analysis` and `/message-trace`. Any
  other entry - a stand-in called from a path nobody listed, an HTTP request, a connection to the mail sink -
  trips, with the seam, the member and the call stack. The coder does not extend the expected list: an unlisted
  refusal is handed back as a finding.
- T2. **No PowerShell ran.** `Runspace.Id` is a process-wide counter: `Id = Interlocked.Increment(ref s_globalId)`
  in the `Runspace` constructor (PowerShell v7.6.1 source, `engine/hostifaces/Connection.cs`), and
  `PowerShell.Create()` used without a runspace of its own makes one. After the warm-up's log line
  ("PowerShell started ahead of the first sessions", `PowerShellWarmUp.cs:90-92`, or its warning) the check
  constructs a runspace, reads its `Id` and disposes it; at the end of each test it does so again. The difference
  must equal the number of sentinels the check itself made. Anything more is a runspace the app opened.
- T3. **The server's word on this page** (the check's Serilog sink, registered in the container; Program.cs:31
  reads sinks from it). In this test's window none of these was logged, each a message the code writes when the
  stand-in operator was refused or a circuit broke: "Update root components failed." (`CircuitHost.cs:850`,
  `:1010`, Debug), "Unhandled exception in circuit", "Circuit initialization failed.", "Unhandled error invoking
  circuit handler type", "Refusing inbound activity on a circuit" (`CircuitRevocationGate.cs:411`, `:500`),
  "could not be verified" (`MembershipRevalidatingAuthenticationStateProvider.cs:460-463`), "ended by access
  revalidation" (`:578-580`), "refused by access revalidation" (`PageRequestRevalidationMiddleware.cs:157-159`),
  "The access check for an open tab's activity failed" (`CircuitRevocationGate.cs:341`), "The circuit-open access
  check failed". And the line every first load must have: 6.5, step 3.
- T4. **The module path is as proven.** Every entry of the process's `PSModulePath` is still one of the four of
  Stage 0c.
- T5. **No connection by .NET code.** An in-process `EventListener` on the framework's own networking event
  sources `System.Net.Sockets`, `System.Net.NameResolution` and `System.Net.Http` (Microsoft Learn, Networking
  events in .NET). After its self-test (0e) the check's process has no reason to open a connection: the browser
  and Playwright's driver are other processes, Kestrel accepts and does not connect, the stand-in HTTP factory
  refuses before a socket exists, and C2 is asked by Playwright's driver. So any `ConnectStart`, any `RequestStart`,
  and any `ResolutionStart` for a name other than the empty string, `localhost` or this machine's own name
  (`Environment.MachineName`, read then), trips, whatever it was for. It hears managed code - `HttpClient`,
  `TcpClient`, MailKit, `Dns`. It does not hear native code: a Windows name look-up, ADSI, native LDAP, WMI, a file
  share, PowerShell's own remoting.

#### 6.3.4 Layer 4 - the call-site pin (static; no browser, no app started)

The supervisor's suggestion, taken and widened. A test, and also Stage 0d, so that an unlisted site does not only
turn a test red: it keeps the app from being started. It reads the COMPILED app assembly - the one the check
hosts, so pages and services alike, and exactly the code that will run - with `System.Reflection.Metadata` (part
of the framework; no package).

1. **Libraries.** The app assembly's referenced assemblies are a pinned list, each marked as one of: cannot reach
   outside; can, and is *listed by member* (PowerShell's, `System.Net.Http`, MailKit, the Windows principal types,
   `System.Diagnostics.Process`, the certificate store - the members are in point 2); can, and is taken *whole*,
   every call into it being a site (sockets, name resolution, ping, `System.Net.Mail`, web sockets, `WebRequest`,
   pipes, `System.DirectoryServices*`, WMI). A library that is new refuses until it is added and marked, and is
   taken whole until someone lists it by member. .NET keeps each of the whole kinds in an assembly of its own, and
   a source search finds no use of them in the app's C# today (its one `TcpClient` is PowerShell script text,
   `TrueLastLogonService.cs:70`); the first scan says which the app references (A11). C# that starts to use one is
   caught here whatever it calls.
2. **Call sites.** Every `call`, `callvirt`, `newobj`, `ldftn` and `ldvirtftn` in every method body whose target
   is on the outbound list below, keyed by containing type, containing method (compiler-made names folded back to
   the source member) and target, with a count. The pinned table holds one row per key with its count and its
   classification. A key not in the table, a table row with no site, or a count that differs, refuses.
   The outbound list: `PowerShell.Create*`, every member of `RunspaceFactory`, `InitialSessionState.ImportPSModule*`,
   `WSManConnectionInfo`; `IdentityReference.Translate` and its overrides, the `NTAccount` constructor, every
   member of `WindowsIdentity` and `WindowsPrincipal`, `ClaimsPrincipal.IsInRole` and `IPrincipal.IsInRole`; the
   constructors of `HttpClient`, `HttpMessageInvoker`, `HttpClientHandler`, `SocketsHttpHandler`, and
   `IHttpClientFactory.CreateClient` with its extension; the client constructors of MailKit; `Process.Start` and
   `ProcessStartInfo`; every method with a P/Invoke import; `Type.GetTypeFromProgID` and `GetTypeFromCLSID`;
   `X509Store`; every member of every type in a library taken whole; and four members of the app itself that wrap
   a Windows name look-up, so that a new caller of one is a new site - every constructor of
   `OperatorMembershipDirectory` and of `PowerShellDirectoryCommands`,
   `PowerShellDirectoryCommands.TranslateSidToNTAccount`, and `ModuleConfig.TranslateNetBiosDomain`.
3. **Module imports.** Every method that calls `ImportPSModule`, or holds a string literal containing
   `Import-Module`, is a row that names the module it imports. The modules of Stage 0c are those of these rows
   that work with no credential; a new row is where a third would be noticed.

Classifications, and what each row must say:

- `PowerShell` - a PowerShell or runspace creation. No per-site claim: the modules that need no credential cannot
  be found (0c) and any runspace is seen (T2).
- `StandIn(<service>)` - the site is inside a class the check replaces; B1 proves the replacement.
- `Closed(<proof>)` - cannot be reached as the check configures the app; the proof that shows it.
- `PlainPrincipal` - `IsInRole` on the stand-in's principal, a plain `ClaimsPrincipal`, which compares role claims
  and asks Windows nothing (B2 proves the sign-in is the stand-in's).
- `ThisMachine` - reads this machine and nothing else.
- `Action(<Page>.<handler>)` or `StartUp(<Program.cs line>)` - for a site that goes outside and is none of the
  above: the handler or start-up line it is reached from, and how it is closed. No such row exists today.

The rows that are not `PowerShell`, from a source search at `53ea10e1` (the scan is the authority; where it finds
a site not here, the coder classifies it by this vocabulary and names it in the hand-back; a site that goes outside
with no credential and cannot be shown closed is handed back as a finding, not classified):

| Site | Classification |
|---|---|
| `OperatorMembershipDirectory.TranslateWithLsa`, `new NTAccount(...).Translate` (`Services/OperatorMembershipDirectory.cs:1071`) | In the container: `StandIn(IOperatorMembershipDirectory)`. Outside it: the instance of Program.cs:158, `Closed(0a, A1)` - called only for a name entry |
| `PowerShellDirectoryCommands.TranslateSidToNTAccount` (`Services/PowerShellDirectoryCommands.cs:132-145`) | `StandIn(ISectionAccessGroupDirectory)`: its one caller is `SectionAccessGroupDirectory.cs:256` |
| `ModuleConfig.TranslateNetBiosDomain` (`Components/Pages/ModuleConfig.razor:2500-2516`) | `Closed(C3)`: reached from `DisplayNameFrom` only past its test for a stored display name (`:2528-2538`), and from a pick in a type-ahead box (`:2461`) |
| `GroupAuthorizationHandler` `user.IsInRole` (`Authorization/GroupAuthorizationHandler.cs:233`); `JobAuthorizationSnapshot` `user.IsInRole` (`Services/Jobs/JobAuthorizationSnapshot.cs:84`) | `PlainPrincipal` |
| `EmailService` `new SmtpClient()` (`Services/EmailService.cs:1588`) | `Closed(A1)`: host and port are the run's loopback sink |
| Seven `CreateClient` calls (`CloudPasswordResetService.cs:346`, `CloudSignInService.cs:281`, `DefenderEndpointDeviceService.cs:381`, `DelineaService.cs:80`, `GraphClientFactory.cs:123`, `GraphOnPremisesSidSource.cs:448`, `ServiceNowService.cs:34`) | `StandIn(IHttpClientFactory)` |
| `X509Store` (`Components/Shared/CertificatePicker.razor:69`, `Services/ExoConnectionPool.cs:1166`, `:1177`) | `ThisMachine` |
| `new OperatorMembershipDirectory()` (Program.cs:158); `new PowerShellDirectoryCommands()` (Program.cs:287, `OperatorMembershipDirectory.cs:127`, `:132`, `SectionAccessGroupDirectory.cs:30`) | Program.cs:158: `Closed(0a, A1)`. The others are factories stored, not run, by classes the check replaces: `StandIn` |

**What this pin is.** For a site nobody has listed it is prevention at run time: the app is not started. For a
site somebody listed wrongly it is prevention at review time only: the row is a visible line of a reviewed file,
and nothing checks it mechanically.

**What it does not stop.** A wrong row. An existing site reached by a new path that passes none of the four
pinned app members - the count does not change. A call made by reflection. An outside reach from inside a library
the app already uses, through a member not on the list (a database or log file opened on a file share, for one).
PowerShell script text: the pin sees the runspace being made, not what the script then does.

#### 6.3.5 What the check prevents, what it detects, what it would not see

**Prevents - cannot happen while the check runs:**
- the app starting with the machine's own settings, or with any setting the check did not pass (0a, 0b, A1);
- the app building or starting without the stand-ins (the three stops);
- an answer from the real directory through the six replaced seams, a real web request through the app's HTTP
  clients, mail leaving the machine, Windows sign-in, the DHCP list, an Exchange Online connection (6.3.1);
- the ActiveDirectory or DhcpServer module being loaded by any PowerShell in the process (0c, T4);
- the app starting while its code holds an outside call or a library nobody listed (0d);
- a module's work: the check has no verb for it (Layer 0).

**Detects - the call is made once, then the run fails and stops:**
- any PowerShell the app starts for another reason: script that uses .NET directory types, PowerShell remoting to
  another machine, the Exchange module (T2);
- any connection, name resolution or web request made by managed code in the process (T5);
- a stand-in reached from a path nobody listed - refused, so nothing left the process, and recorded (T1).

**Would not see:**
- a native Windows call to the outside that is not PowerShell - a name look-up through Windows (`NTAccount`,
  `SecurityIdentifier.Translate`, `IsInRole` on a Windows principal), ADSI or `System.DirectoryServices`, native
  LDAP, WMI, a file share - on a page's load path, where 6.3.4 did not stop it: a new site listed wrongly, an
  existing site newly reached, a call by reflection or inside a library;
- which is why where the check runs is put to the owner ("Owner choice").

### 6.4 Sign-in and the access rules

Real, unreplaced: `CircuitRevocationGate`, `MembershipRevalidatingAuthenticationStateProvider`,
`OperatorAccessCheck`, `CircuitMembershipRevalidator`, `AuthorizationGroupInventory`,
`PageRequestRevalidationMiddleware`, `GroupAuthorizationHandler`, `SectionAccessService`,
`ModuleEnablementService` and every policy of `ModuleCatalog.ConfigureAuthorizationPolicies`
(`ModuleCatalog.cs:124-177`). The revalidation switch is on. Only the directory's answers and the browser's
identity are stand-ins.

**The principal.** One `ClaimsIdentity("Negotiate", ClaimTypes.Name, ClaimTypes.Role)` with `Name`
`CONTOSO\operator`, `PrimarySid` `S-1-5-21-<three fixed numbers>-1105`, and one `GroupSid` `...-5001` - the shape
of `PageRequestRevalidationTests.cs:1757-1765`, a new instance per request, in a plain `ClaimsPrincipal`. What the
code requires of it: the account SID is the `PrimarySid` of the one identity the name is read from
(`OperatorAccessCheck.cs:953-981`) and must be an account SID (`:983-996`;
`MembershipRevalidatingAuthenticationStateProvider.cs:355`); groups are read from `GroupSid`, `PrimaryGroupSid`
and `Role` claims (`GroupMembershipChecker.cs:31-36`); a group counts only if it is a domain group SID
(`SectionAccessGroupIdentity.cs:103-126`). The SIDs are invented; nothing translates them.

**Every permission and the admin role, through the app's own public saves** (after start, before the browser):

- Admin role: `Security:AdminGroups:0` is the group SID; the admin policies compare group claims
  (`GroupAuthorizationHandler.cs:222`) and then ask the directory (`:271-272`), which the stand-in answers.
- Every module on: `ModuleEnablementService.SetModulesEnabled` (`ModuleEnablementService.cs:250`) with every
  non-system module true. A disabled module's policy refuses before any page code
  (`GroupAuthorizationHandler.cs:142-158`), and a child is off while its parent is (`ModuleEnablementService.cs:141-146`).
- Every alias granted: `SectionAccessService.SaveEditedAliases` (`SectionAccessService.cs:318`) with, for each
  alias of `ModuleCatalog.GetConfigurablePolicyAliases()` (`ModuleCatalog.cs:108-122`), `loaded` = what
  `TryGetGroupsForSection` returns now and `edited` = the group SID. Almost every permission is `FailClosed`, so
  none is reachable without a stored grant (`SectionAccessService.cs:78-79`).

No module setting is written: every module stays unconfigured, which is what 6.3.1 leans on.

### 6.5 What "goes live and answers a click" means

**The list.** Every type of the app's assembly carrying `RouteAttribute` (what `@page` compiles to). Today: 37
templates on 36 pages; six are outside the catalog - `/`, `/access-denied`, `/Error`, `/module-config/{ModuleId}`,
`/message-trace`, `/message-analysis/reports` (survey). A template without a parameter is visited as written. A
template with a parameter needs a rule in the check; the only one today is `/module-config/{ModuleId}` -> one visit
per `ModuleCatalog.GetAll()` id. A parameterised template with no rule fails the check by name. Each visit is one
test case.

**One page, `GoLive(route)`:**

1. Navigate. The response is 200 and the final path is the one asked for - except that Module Configuration
   sends a config-only module to its own route (`ModuleConfig.razor:1336`, survey), which is expected for those ids.
2. **Live.** `#gp-frame .gp-idle` becomes visible within 30 seconds. The prerendered frame can never show it: the
   page's own request is still in the tracker while it prerenders (`PageLoadMiddleware.cs:42-45`), so the frame
   prerenders "Loading <page>" (`GlobalProgress.razor:135-143`, `:187-189`); "Idle" (`GlobalProgress.razor:77-81`)
   is drawn only by the interactive component, after the circuit added its root components, when the request is
   over and `/_blazor` is not tracked (`PageLoadMiddleware.cs:61-64`). A page that starts work on load shows that
   work first and Idle when it ends; with refusing stand-ins it ends at once.
3. **The framework's word on the whole page.** Steps 2 and 5 show only two parts of the layout - the status frame
   and the theme picker - and a page's own area is an interactive root of its own (every page but the two static
   ones, `/access-denied` and `/Error`, declares `@rendermode InteractiveServer`; the router is static). So, since
   this navigation began, the server must have
   logged "Update root components succeeded." at least once and "Update root components failed." not at all. Both
   are Debug lines of the category `Microsoft.AspNetCore.Components.Server.Circuits.CircuitHost`
   (`CircuitHost.cs:845` and `:850`; declared `:1007`, `:1010`; the logger is made at `CircuitFactory.cs:117`). On
   a tab's first update the first is written only after every root component of the batch has been added and has
   finished its first render and initialisation: `shouldWaitForQuiescence` is set on the first update
   (`CircuitHost.cs:817-820`), the adds are awaited together (`:924-927`), then the browser is told (`:843`), then
   the line (`:845`). The check's sink hears it because the run lowers that one namespace to Debug (6.2); Serilog
   gives a category its override's level even below the default, and a child logger's events are passed up without
   a second level check (Serilog source, `LevelOverrideMap.GetEffectiveLevel`, `Logger.ForContext`, `Logger.Emit`;
   not run here, A4).
   *What else shows the page's own area is interactive: nothing in the browser* - the framework marks no element
   as interactive. What stands for it is this line, and two things that fail the page: an unhandled exception in
   any component ends the circuit and shows the error bar (step 4, T3), and an area whose initialisation never
   ends never produces the line. That the area's own controls answer is not shown: no module control is touched.
4. `#blazor-error-ui` is hidden (`MainLayout.razor:81`), `#access-unverified` still carries `hidden`
   (`MainLayout.razor:73-74`), no `.session-ended` is shown.
5. **Answers a click.** The theme picker (`select[aria-label="Theme"]`, `ThemePicker.razor:9-13`, in the layout of
   every page, `MainLayout.razor:31`) is set to an option other than the document's current `data-theme`. Asserted
   within 15 seconds: `document.documentElement.getAttribute('data-theme')` and `localStorage.theme` both equal
   the chosen id. Only the server can make that true: the change event goes through the circuit and the gate to
   `OnChanged` (`ThemePicker.razor:49-54`), which calls the page's `setTheme` by JS interop (`App.razor:91-95`),
   and the browser's reply is a second inbound activity. It writes the browser's local storage and one row of the
   usage database under `<root>`; it is safe on every page.
6. **The browser's own complaints.** Judged: `error` console messages and uncaught exceptions of the document
   under test, from the moment it is committed until the helper returns, and same-origin responses of 400 or above
   to requests that document made in that window. Not judged, but written to the test's output: anything from a
   document that is on its way out - after the next navigation or reload has been started, which is where a
   dropped long-poll request and the framework's `_blazor/disconnect` beacon belong. Nothing is excluded by its
   text. The probe saw no console error on either transport across a reload and an enhanced navigation; if the
   real app shows one inside the judged window, it is handed back as a finding, not excluded.
7. T1 to T5.

A page that lacks configuration still passes if it goes live and shows its own notice - that is the state every
module is in under the check. A page with no status frame at all cannot be judged live; the check keeps a pinned
set of such routes (expected: empty; the coder records what the first run shows) and fails both a listed route
that has a frame and an unlisted one that has none.

**After a page that does not go live.** The sweep runs in a fixed order. Once three visits in a row have failed
to go live, every remaining visit fails at once - "not attempted: three pages in a row did not go live", with the
first failure's text. They fail; they are not skipped. This keeps a run on broken code (AC6, run (a)) to a few
minutes and its output about the cause, not about the ceiling.

**The paths the defect and its relatives live on** (on each transport; two tabs, each its own browser context,
one wait):

- S1. Tab A, first load of Home: `GoLive("/")`. A new tab is not fresh after its open check - freshness is set
  only by an activity's check (`MembershipRevalidatingAuthenticationStateProvider.cs:389-390`) - so its first
  inbound activity is held, by `HoldAsync` if it arrives before the open check's verdict
  (`CircuitRevocationGate.cs:187-188`) and by `WaitForCheckAsync` after it (`:191-194`, `:208-247`). By the
  supervisor's reading (A5) that activity is the root-component add. Every page of the sweep takes this path.
- S2. Tab A, enhanced navigation while fresh: set `window.__plc = 1`; click the menu link to Admin Settings.
  Asserted: the URL changes; `window.__plc` is still 1 (no new document); a further "Update root components
  succeeded." and no "failed"; the destination's own heading is shown; steps 4 to 7. Then the same to Mailbox
  Permissions. The status frame's Idle is NOT evidence here: on an enhanced navigation the frame is the same
  component as before, and later updates do not wait for the new area to finish (`CircuitHost.cs:817-820` sets
  the wait on the first update only). What carries the new area is the line, the heading, T3 and the error bar.
- Tab B is opened on Home (`GoLive`) and left alone.
- The wait: until 32 seconds after the last round trip of either tab. With the interval at its floor of 30 seconds
  (`CircuitRevalidationSettings.cs:50`, set through the app's own setting) the answer each tab was confirmed on is
  no longer usable (`OperatorAccessCheck.cs:800`), so neither tab is fresh
  (`MembershipRevalidatingAuthenticationStateProvider.cs:276-285`). Nothing shipped behaves differently: 30
  seconds is a value the app accepts.
- S5. Tab B, an enhanced navigation on a tab that is no longer fresh - the first thing it sends after the wait is
  the menu click to Admin Settings. Asserted as S2, and that the count of the gate's line "Access check started
  for an open tab's activity (the tab was not fresh)" (`CircuitRevocationGate.cs:324`, Information) rose during
  it. Here the new area's root-component add is a held activity that the gate releases - the defect's own path,
  for an update.
- S3. Tab A, an action on a tab that is no longer fresh: step 5, and the same line's count rose.
- S4. Tab A, a reload: `GoLive` again.

A tab that was still fresh would not write the gate's line, so S3 and S5 cannot pass on the wrong path. A held
activity is released either after a directory lookup or on an answer already recorded - the second is what dev's
log showed. S5 and S3 follow one another so that both happen, but which test gets which depends on the tabs'
revalidation timers and is not asserted.

**Deliberately not checked:** any module's work; any control but the theme picker and the menu's links; what a
page shows beyond being live; a second operator; a refusal of the operator; a reconnect; the timer's own revocation.

### 6.6 Transports

Dev's log shows its connection is long polling. The check runs S1 to S5 on both transports and the every-page
sweep on long polling only: a page that fails to go live fails for what its components do, which does not depend
on the transport, while the order in which the circuit's first messages reach the gate can. Long polling is
forced in the browser, with nothing changed in the app: an init script removes `WebSocket` and `EventSource`
before the framework's script runs. Each run asserts the transport it got: no WebSocket and at least one
`/_blazor?id=` request, or at least one WebSocket.

### 6.7 The gate, CI, Edge, the package, running beside others

- **Where it runs - lines W1 to W4, the owner's choice.** Written for answer 1; answer 2 replaces these four
  lines with the four given under "Owner choice" and changes nothing else in this plan.
  - W1. On every machine that runs the gate: this server and CI.
  - W2. The project is in `ExchangeAdminWeb.slnx`, so `dotnet test ExchangeAdminWeb.slnx` and CI's line
    (`.github/workflows/ci.yml:21`) run it. `ci.yml` is not edited.
  - W3. The fixture asks nothing about the machine it is on.
  - W4. The acceptance runs (AC6) are made on this server, from two worktrees.
- **Edge.** `Chromium.LaunchAsync(new() { Channel = "msedge", Headless = true })`. Playwright "can operate against
  the branded Google Chrome and Microsoft Edge browsers available on the machine" and "doesn't install them by
  default" (playwright.dev, .NET, Browsers); no `playwright install` step is used. This server has Edge at
  `C:\Program Files (x86)\Microsoft\Edge\Application\msedge.exe`; GitHub's `windows-latest` image lists Microsoft
  Edge (`actions/runner-images`, Windows Server 2025 readme). Absent, the launch throws - probed with a channel
  this machine lacks: `PlaywrightException: Chromium distribution 'msedge-canary' is not found at ...` - and the
  fixture rethrows it under the plain message of section 4. A fixture that throws fails its tests; nothing skips.
- **Package and audit.** NuGet audit is a build error here (`ExchangeAdminWeb.Tests.csproj:12-17`). The probe
  restored `Microsoft.Playwright` 1.65.2 under those four lines with no advisory. If a later advisory lands on it
  or on what it brings, the build fails until the pin moves - the same rule as every other package.
- **Budget.** About 67 page loads on long polling (36 routes without a parameter, 31 module ids), two scenario
  sets with one 32-second wait each, and Stage 0: a target of five minutes on this server run alone, measured and
  recorded by the coder; a ceiling of ten minutes, at which a watchdog fails the run. Waits: 30 seconds to go
  live, 15 for the round trip, 90 for the app to start.
- **Beside others.** The port is dynamic on `127.0.0.1`; `<root>` is new per run; the Edge profile is under it;
  nothing machine-wide is set, and the emptied environment is the check's own process's. Two runs on one machine
  at once - another agent's, or the main suite in the same `dotnet test` - do not collide. They do share the
  processor, which is what the waits are sized for.

### 6.8 Honest limits

1. **What the check would not see** is 6.3.5, third list: a native Windows call to the outside that is not
   PowerShell, on a load path, that the call-site pin did not stop. Nothing in the check's process can watch such
   a call, and no in-process guard can without a change to the app or more software. Whether every directory
   WRITE in the app needs a vault credential was not surveyed (the reviewer spot-checked two write paths), and
   nothing here rests on it.
2. **The module measure is for two modules.** `ExchangeOnlineManagement` stays findable on this server (probed:
   in the user's PowerShell 7 folder); Exchange Online is shut by its blank settings, not by this. PowerShell that
   needs no module at all is detected (T2), not prevented.
3. **The sign-in is not Windows.** The principal is a plain claims identity, not a `WindowsIdentity` with a token;
   `IsInRole` on a Windows token, Kerberos, and a token disposed with its request are not exercised.
4. **Not IIS.** Kestrel in the test process: no in-process IIS module, no application pool, no path-base from
   IIS, no IIS limits or WebSocket feature. Long polling is the browser's choice here, not IIS's refusal.
5. **Not the real directory.** One account, one group, always enabled, answering at once: no slow or failing
   controller, no trust, no large token.
6. **One operator, loopback, one browser engine, pages mostly empty.** Nothing a page does after its first
   render with real data is seen, and no control of a page's own area is tried.
7. **What the check writes and reads.** Controlled, all under `<root>`: the three databases, the audit and
   operational logs, `logs/`, the app's and the browser's temporary files, the browser's profile; data-protection
   keys are kept in memory. `<root>` is under the user's own temp folder; it is removed after a passing run, kept
   after a failing one, and removed by a later run once it is seven days old. NOT claimed: Edge is the browser
   installed on the machine - it writes its own per-user registry keys and obeys the machine's Edge policies; the
   check gives it a throwaway profile, tells it to resolve no host but `127.0.0.1` and to use no proxy, and
   promises no more. Read, outside `<root>`: the build's output and the NuGet cache; the manifests of the modules
   in the user's and Program Files PowerShell 7 folders (Stage 0c); the machine's certificate list, which the
   Exchange Online settings page shows (`CertificatePicker.razor:69`); the system time zones. None leaves the
   machine.
8. A pass is "every page comes alive and answers a click on this build", and no more.

### 6.9 Assumptions (not verified)

- A1. `dotnet test ... --collect:"XPlat Code Coverage"` (ci.yml:21) only warns for a project that has no
  `coverlet.collector`. The coder runs CI's exact line locally and then `./tools/Test-CoverageFloor.ps1`; if either
  fails, stop and hand back - do not edit `ci.yml` or the coverage script.
- A2. The real app starts under Kestrel with the stand-ins. Only a three-file app was probed. Unknowns the first
  run settles: Negotiate's own start-up filter with its handler replaced; every static file of the real app
  resolving; the real pages' load paths matching the surveys (T1, T2 and T5 say so if not).
- A3. The Edge arguments `--host-resolver-rules` and `--no-proxy-server` behave as Chromium documents and do not
  stop headless Edge from starting. If one does, drop it, say so in the hand-back, and the browser row of 6.3.1
  falls back to Playwright's default arguments.
- A4. The check's sink hears what it must: `ReadFrom.Services` (Program.cs:31) picks up an `ILogEventSink`
  registered in the container, and the Debug override reaches it (Serilog's documentation and source; not run).
  It fails closed: C4 refuses a sink that hears nothing, and step 3 of 6.5 fails every page if the Debug lines do
  not arrive. In that case the coder sets the run's default level to Debug with one more argument and says so.
- A5. The cause of the dev defect is the supervisor's reading, not reproduced. AC6 is the reproduction. If the
  check does not fail on `2507a053`, or fails for another reason, the coder stops and reports; the check is not
  bent to fail.
- A6. No page lacks the status frame (the pinned set of 6.5 is empty).
- A7. Every interactive part of a fully loaded page is in the tab's first update, so step 3's line covers the
  page's own area. No page uses stream rendering (a search of `Components/` finds none).
- A8. Playwright's driver and Edge start under the emptied environment of Stage 0a. If one needs a variable that
  is not on the list, the launch fails and so does the check; the coder may add an operating-system variable that
  passes 0a's structural rule, and names it in the hand-back.
- A9. The networking event names of T5, and that every managed connect raises `ConnectStart`, are from
  Microsoft's documentation and were not run. The self-test (0e) proves the listener hears a connect before the
  app starts. If the app's process raises one of these events for a harmless reason, the coder hands it back as a
  finding; he does not widen the rule.
- A10. An import of a module that cannot be found fails (0c): read from PowerShell's source, not probed.
- A11. The outbound list of 6.3.4 names every way C# in the app reaches outside today. It was built from a source
  search, not from the assembly; the first scan is the check on it.

### 6.10 Not taken

- **`WebApplicationFactory<Program>`.** .NET 10 does give it `UseKestrel()`, `UseKestrel(int)`,
  `UseKestrel(Action<KestrelServerOptions>)` and `StartServer()` (Microsoft Learn, API reference for
  `Microsoft.AspNetCore.Mvc.Testing` 10.0), but it is in the package `Microsoft.AspNetCore.Mvc.Testing` - a second
  package, which the owner was not asked for. It does the same thing with the same two events (`release/10.0`
  source, `WebApplicationFactory.cs`, `DeferredHostBuilder.cs`). The cost of not taking it is a screen of code.
- **The app in a child process with network-only, made-up credentials** (the reviewer's second idea), so that
  every authenticated call to a domain controller fails. Not taken now: a larger hosting change that rests on an
  environment fact, and anonymous and locator traffic would still leave the machine.
- **A master switch in the shipped app for its PowerShell.** Withdrawn as a remedy: it would not cover the routes
  that are not PowerShell, and Stage 0c covers the PowerShell routes that need no credential without touching the app.
- **A `powershell.config.json` beside the hosted engine, and `DisableImplicitWinCompat`** (the reviewer's first
  idea, in part). Not needed: the probe shows the module path alone makes both modules unfindable, and a module
  that cannot be found cannot be loaded through the compatibility session either. The file's module-path setting
  would replace the engine's own folder, not the two folders that remain.

### Owner choice

For the supervisor to put to the owner. Whichever he answers is the four lines W1 to W4 of section 6.7.

> **Where should the page-load check run?**
>
> Settled either way. The check replaces the sign-in, the directory questions, every web call, the DHCP list and
> mail with stand-ins that refuse. It hides the Active Directory and DHCP PowerShell modules from its own process
> and will not start the app unless it has shown they cannot be found - tried on this server, they cannot. It will
> not start the app if the app's code holds an outside call that is not on its reviewed list. It opens pages and
> presses no module's button. Two independent readings of every page agree that, set up this way, nothing the app
> does when a page opens leaves the machine today.
>
> What is left. A later change could put a direct Windows call to the directory - in practice a name look-up; not
> PowerShell and not a web call - on a page's opening path. The check stops that only if the new call is entered
> on its list truthfully. Entered as harmless, and missed by the review, the check would make that look-up in the
> real directory every time it ran on this server, and nothing would report it. Nothing inside the check can watch
> such a call as it happens, and nothing could without changing the app or adding software.
>
> **1. Run it on this server and on the build machine, and accept that gap.** It is an exception to "nothing is
> probed against the real directory", limited to that one case, which needs two mistakes in a row. You get the
> check in the local gate: a dead page is found before anything is merged or pushed, today's fix is proved here,
> and the check itself can be built and tried here.
>
> **2. Run it only on GitHub's build machine.** That machine is in no domain and has no route to your directory,
> vault or on-premises Exchange, so no later mistake can reach them; the check asks Windows whether the machine is
> in a domain and refuses to run if it is. The cost: it runs only after a push, so the local gate no longer
> includes it and a dead page is found a step later - still before you deploy, provided you deploy only on a green
> build. Proving today's fix means pushing the fix and the check to GitHub as two pull requests. And the check
> itself must be built through pushes, because it may not be run here; my estimate is most of a day more with dev
> down.
>
> **Recommended: 1.** The gap is narrow and is closed before the run for every call that is honestly listed, and
> the check is worth most where the work is done, and can be built today. If you want no exception at all, answer
> 2: it costs time, not safety.

Answer 2, as lines W1 to W4:

- W1. Only on a machine that is not joined to a domain - in practice CI. Never on this server.
- W2. The project is NOT in `ExchangeAdminWeb.slnx`, so the local gate neither builds nor runs it. `ci.yml` gets
  one step in `build-test`, after "Test": `dotnet format` on the project with `--verify-no-changes`, then
  `dotnet test` on the project, `-c Release`.
- W3. Before Stage 0 the fixture asks Windows whether the machine is joined to a domain (`NetGetJoinInformation`
  in `netapi32`, answered by the machine itself). Joined, or the call failing, refuses: nothing is started and
  every test fails with "this check runs only on a machine that is not in a domain". The tests of section 8 that
  start nothing can still be run here by hand.
- W4. The acceptance runs (AC6) are two pull requests on GitHub: the check on the code as deployed, whose
  page-load step must fail, and the check on the fix, which must pass. Each needs the owner's leave to push
  (`.agents/push-policy.md`: unreviewed work is not pushed without asking). The coder cannot run the browser tests
  while he builds them: each trial is a push.

## 7. Task breakdown - one slice

**The order is binding (AC9).** Tasks 1 to 3 are finished, and their own tests of section 8 pass, before the
app's entry point is invoked for the first time in task 4.

1. The project and where it joins the gate (6.7, W2); the one exclude line in `ExchangeAdminWeb.Tests.csproj`
   (AC1, AC8).
2. Stage 0: the environment, the folders and console capture, the module path and its proof, the call-site pin
   with its table, the network listener; each as a pure function with its must-fail tests on made-up inputs (AC5,
   AC7, AC9).
3. The stand-ins, the hook, Stages A and B as pure functions over a configuration, a service collection and a
   provider, with must-fail tests on made-up inputs; the ledger, the runspace sentinel, the log sink, the mail
   sink (AC5, AC9). **No test here invokes the entry point.**
4. `AppUnderTest` (6.2): the first and only start of the app, then Stage C and seeding (6.4) (AC5).
5. The browser fixture; `GoLive`; the route list and its rules; the sweep (one test case per visit, long polling)
   and S1 to S5 on both transports (AC2 to AC4).
6. The acceptance runs (AC6), then the whole gate (AC8).
7. Text: README, a short "Page-load check" entry where the gate's commands are listed (what it is, that it needs
   Edge and downloads nothing, how to run it alone:
   `dotnet test ExchangeAdminWeb.Tests/PageLoadCheck/ExchangeAdminWeb.PageLoadCheck.csproj`, what a refusal or a
   tripwire message means); `docs/AdminModuleDeveloperGuide.md`, four sentences (a new page is covered with no
   edit; a route with a parameter needs a rule; a new service needs a line in the list of known registrations; a
   new call to the outside needs a row in the call-site table, and one on a page's load path needs a stand-in or
   a proof that it is closed). One line for `.agents/repo-guidance.md`, Verification, is proposed to the
   supervisor, not written by the coder.

**May not change:** `ExchangeAdminWeb.csproj`, `Program.cs`, any `.cs` or `.razor` of the app, any existing test,
anything under `tools/` or `tests/ps/`, and `.github/workflows/ci.yml` unless W2 says so. **Versions:** none -
test-only work. One finding per commit; the slice is one reviewable range.

**Acceptance runs (AC6), made where W4 says.** (a) The check on the app as deployed - the build branch itself,
whose app code is `2507a053`'s: it fails. S1 on each transport and the first three sweep cases wait their 30
seconds for `#gp-frame .gp-idle`, and each failure's text carries the framework's "Update root components failed."
with its exception (`CircuitHost.cs:850`, written when the add of `CircuitHost.cs:891-922` faults); the rest of the
sweep fails at once, naming the first. About three minutes. (b) The check's commits on top of
`fix/gate-release-context`, in a throwaway worktree that the coder neither pushes nor merges unless W4 says to:
every test passes. Both outputs go in the hand-back. If the fix branch is not ready, (a) is handed back and (b) is
recorded as owed.

## 8. Test plan

| Test | Serves | What proves it bites |
|---|---|---|
| The sweep, one case per visit | AC2, AC3 | AC6 run (a): red on the deployed code |
| S1 to S5, both transports | AC4 | AC6 run (a); for S3 and S5 the gate's line count must rise - remove the wait and the test fails on that assertion |
| `TheCheckFailsWhenATabNeverGoesLive`: Home with `_framework/blazor.web.js` aborted in the browser; `GoLive` must throw | AC3 | It is the bite proof, kept for good: it holds once the fix has landed and run (a) can no longer be made |
| `GoLive` rejects: a page with no "succeeded" line in its window; a "failed" line; a console error; a visible error bar; a 404 (the lines fed to the sink by the test, the rest forced in the browser on a live page) | AC3 | Remove the assertion; the test fails |
| Stage 0 on made-up inputs: an environment holding `Security__AllowedGroups__0`, one holding `ASPNETCORE_URLS`, one with `PSModulePath` unset; a module path with a fifth entry; a module listing that is not empty; an assembly with an unlisted call site, a changed count, a new library, a row with no site | AC5, AC9 | Each case must refuse; none starts the app |
| Stages A and B on made-up inputs: a configuration with a key nobody passed, with a second admin group, with a `Kestrel` section; a collection missing one stand-in, with a registration added after the check's, with an unknown app type; a provider that resolves a real seam; a scheme whose handler is not the stand-in's; Stage B without Stage A | AC5, AC9 | Each case must throw; none starts the app |
| The ledger trips on an unlisted refusal; the runspace sentinel sees a runspace the test opens; the module-path wire sees an added entry; the network listener sees a loopback connect the test makes; the log wire fails a listed line | AC5 | Each test makes the event and expects the trip |
| Route rules: a made-up parameterised template with no rule fails | AC2 | The made-up template |
| The sweep's stop: three made-up not-live results in a row fail the rest at once, as failures | AC6, AC7 | The made-up results |
| A browser channel that is absent fails with the plain message and is not skipped | AC7 | The absent channel |
| `TheAppIsStartedOnce`: a second request to start the app in the process is refused by the fixture before the entry point is invoked | AC9 | The second request |
| Whole gate: build, format, `dotnet test` on the solution with CI's line, coverage floor, Pester | AC1, AC8 | - |

The must-fail tests never start `Program.cs`: a second host in the process would run the app's real start-up with
whatever seam the test had left real, would be heard by the check's own hook, and its `Log.CloseAndFlush()`
(Program.cs:595) could silence the sink the tripwires read.

## 9. Traceability check

Everything in 6 and 7 serves AC1 to AC9 except: the random cookie on the stand-in sign-in and the browser's two
launch arguments (6.3.1). Both are safety beyond the listed seams - the first stops another local process using
the stand-in sign-in while the check runs, the second stops the browser itself reaching out. Kept under AC5.

## 10. Review log

**Round 1, 2026-12-07.** One blind review of `1459ea25`, same-family (Claude, a different model from the
planner's; the cross-family harness was down). 2 HIGH, 4 MEDIUM, 4 LOW, nothing CRITICAL; the supervisor admitted
all. Its own survey of every page's load path agrees with the planner's (section 6, opening).

| # | Finding | Resolution in this revision |
|---|---|---|
| F1 HIGH | The exec summary said everything outside is replaced and that the check fails if anything reaches out; neither held, and the stated gap was incomplete | Exec summary rewritten: what is replaced, hidden, left real and why it is not reached, what is detected, what would not be seen. 6.3.5 states the same three lists for the builder |
| F2 HIGH | The accepted gap conflicts with the standing rule, and part of it is preventable with no shipped change | (a) Stage 0c, probed on this server, with a refusal where it cannot hold; (b) recorded in 6.10; (c) the call-site pin, 6.3.4, also a start condition, and the .NET network listener T5; (d) "Owner choice" rewritten, the master switch withdrawn, either answer four lines of 6.7 |
| F3 MEDIUM | Environment variables feed every key the plan does not set; one makes Program.cs:157-158 do a real name look-up before `Build` | Stage 0a (allow-list), 0b (empty content root), A1 (every key accounted for). 6.2's claim about precedence corrected |
| F4 MEDIUM | The proofs ran after start-up; a missed hook failed open | Stages 0, A, B run before the app can act; the three stops; the audit-root stop verified against Program.cs:418-443 and the framework's `ApplyChanges`. The reads before `Build` are guarded by Stage 0, and 0a says it is their only guard |
| F5 MEDIUM | "Live" and the click test only the layout; a dead page body passed | 6.5 step 3 (the framework's line, required on every first load), what S2's Idle does not show, S5 added |
| F6 MEDIUM | Must-fail tests that start `Program.cs` again would run real seams and could silence the log wire | Proofs are pure functions; AC9; section 7's binding order; section 8's closing note; C4 |
| F7 LOW | The classification tables are self-certified | Taken. The registration list claims nothing but "known" (A4); call sites are keyed per site, and every row that is not `PowerShell` states its evidence (6.3.4) |
| F8 LOW | "Writes nothing outside `<root>`" is more than can be shown | Taken. 6.8 limit 7 says what is controlled and what is not claimed of Edge; `--no-proxy-server`; old roots removed |
| F9 LOW | Unload-time console noise, the disconnect beacon, the acceptance run against the ceiling, the Debug override | Taken. 6.5 step 6; the stop after three pages; the override read in Serilog's source and made fail-closed (A4) |
| F10 LOW | "A read, never a write" asserted; small accuracy points; the HTTP row | Taken. The claim is removed (6.8 limit 1); the exec summary names the one line in the test project file; the HTTP row names Named Locations and Service Health; the concrete AD services have a row |
