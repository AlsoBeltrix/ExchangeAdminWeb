# Page-Load Check Plan

Status: Draft (the owner's answer "a" of 2026-12-07 is the authority; one blind review of this plan is due before the build)
Owner: Michael
Last verified against code: `53ea10e1`, 2026-12-07. Its shipped code is byte-identical to `2507a053`, what dev runs
(`git diff --stat 2507a053 HEAD -- . ":(exclude).agents" ":(exclude)docs"` prints nothing).

## Exec summary

**What it is.** A new step in the checks every change must pass before it is called ready. It starts the app on
this server with a stand-in sign-in and a stand-in directory - no real Active Directory, Exchange, Graph, vault or
mail - opens every page in a headless Edge, and fails unless each page goes live and answers a click.

**What it gets you.** The kind of fault that made dev unusable at 2.37.93 - pages that load and never go live - is
caught by a machine before you deploy, not by you after. It is run against the fix before you deploy again: it must
fail on what dev runs today and pass on the fix. Anything else of that kind hiding behind this fault is found here.

**What it costs.** It ships nothing: the app you deploy is not changed and no version moves. It adds one test-only
package (Playwright) and a few minutes to each full run of the checks. It is its own piece of agent work with one
review. Dev stays down some hours longer while it is built and run.

**Biggest risk.** The check runs on the server that hosts production and dev, as an account in the real domain, so
it must never touch the real directory, Exchange, Graph, the vault, ServiceNow, DHCP or mail. Each of those is
replaced by a stand-in that refuses; the check will not open a page unless it has shown the stand-ins are in
place; it presses no module's button; and it fails if anything reaches for the outside. That guard is part of the
check, not a wall around it: if a later change made a page read the directory the moment it opens, by a route the
check does not replace, the check would let that one read happen - a read, never a write - and then fail and say
so. The other limit: a pass means every page comes alive and answers a click. It does not mean every feature
works, and it cannot see what only the real site has (Windows sign-in, IIS, the real directory).

**What approving it authorised.** Your answer "a" on 2026-12-07: build it now and run it against the fix before
you deploy again. This plan takes nothing beyond that - no change to the shipped app, no second package, no
setting, nothing installed on the server.

## 1. Goal

The owner's decision, as put to him and answered "a" (`.agents/decisions.md`, entry 2026-12-07): add a page-load
check to the gate. It starts the app with stand-in sign-in and directory (no real AD, Exchange or vault), opens
every page in a headless Edge, and fails unless each page goes live and answers a click. It ships nothing. Build
it now and run it against the fix before he deploys again.

Why: no step of the gate starts the app and loads a page; every test stands in for the framework
(`.agents/state.md`, section 8, bullets of 2026-12-07).

## 2. Non-goals

- No module's real work is done: no lookup, no write, no button of any module is pressed.
- No change to shipped code, to `ExchangeAdminWeb.csproj`, to `Program.cs`, or to any version.
- No second package, no browser download, nothing installed, no setting added to the app.
- Not a replacement for the owner's dev checks, for unit tests, or for review.
- The fix for the dev defect (`fix/gate-release-context`) is another agent's work.

## 3. Acceptance criteria

- AC1. `dotnet test ExchangeAdminWeb.slnx` runs the check with the existing suite, with no extra step.
- AC2. Every routable page of the app is loaded: Home, every route of `Modules/ModuleCatalog.cs`, the pages
  outside the catalog, and `/module-config/{ModuleId}` once per catalog module. The list comes from the compiled
  app; a new page is covered with no edit, and a new route with a parameter and no covering rule fails the check.
- AC3. Each page passes only if: its request answers 200 at the address asked for; its tab goes live (section
  6.5); one browser-to-server-to-browser round trip completes; the framework's error bar, the access notice and
  the session-ended notice stay hidden; the browser logs no error.
- AC4. On each transport (WebSockets, long polling) these paths pass: first load, enhanced navigation to two
  pages on the same tab, an action on a tab that is no longer fresh, a reload.
- AC5. The safety rule (section 6.3): the check refuses to open any page unless every proof of 6.3.2 holds, and
  every test fails if anything of 6.3.3 is seen.
- AC6. On the code as deployed (`2507a053`) the check fails on the first page, and the failure names the
  framework's own report of the failed root-component add. On the fix it passes. The coder shows both runs.
- AC7. Edge missing, the app not starting, or the run exceeding its ceiling fails the check with a plain message.
  Nothing is ever skipped.
- AC8. The existing gate still passes unchanged: build, format, both test projects, the coverage floor, Pester.

## 4. Failure behaviour

| Step / dependency | If it fails | What the run shows | State afterward |
|---|---|---|---|
| Edge (channel `msedge`) absent | fixture throws | every test FAILS: "Microsoft Edge was not found ... the page-load check does not download a browser and does not skip" plus Playwright's own text | temp folder removed |
| App's entry point returns before the host starts (Program.cs:589-592 swallows start-up failures) | fixture throws | every test fails with the Fatal line from the captured log and the path of the run's log | host stopped, temp folder kept for reading |
| A proof of 6.3.2 fails | host stopped before any request | every test fails: "refused to start", each failed proof named | nothing was served |
| A stand-in is called (6.3.1) | the call is refused and recorded | that page's test fails unless the refusal is on the expected list (6.3.3) | nothing left the process |
| A runspace is opened by the app after start-up | detected at the end of each test | every later test fails: "PowerShell ran in the app under the check" | see 6.8, limit 1 |
| A page does not go live | wait ends at 30 s | that page fails, with the framework's Debug lines for its circuit | run continues to the next page |
| Run exceeds 10 minutes | watchdog | remaining tests fail: "exceeded its ceiling" | host stopped |

## 5. Rollback / blast radius

Remove the project from `ExchangeAdminWeb.slnx` (one line) and the gate is as it was. Nothing shipped is touched,
so production and dev cannot be affected by the check's code. What the check can affect while it runs is this
server; section 6.3 is the whole of that.

## 6. Design

Claims about this repository quote file and line at `53ea10e1`. The page-by-page load paths of 6.3.1 come from a
read-only survey of every `.razor` file made for this plan; the planner re-read the lines quoted here for
`GlobalProgress`, `ThemePicker`, `MainLayout`, `Routes`, `App`, `DhcpAuthorization`, `DhcpAuthorizationService`,
`ExoConnectionPool`, `GraphClientFactory`, `OperatorEmailResolver` and `ModuleConfig.razor:2528-2539`. Lines
marked (survey) were not re-read.

### 6.1 Where it lives

A separate test project, `ExchangeAdminWeb.Tests/PageLoadCheck/ExchangeAdminWeb.PageLoadCheck.csproj`, added to
`ExchangeAdminWeb.slnx`. Reasons, each from the code:

- **Its own process.** The check changes process-wide state the 14,075 tests must not see: the current directory
  (Program.cs:34 writes `logs/app-.log` relative to it), `TEMP`, Serilog's static `Log.Logger` (Program.cs:18,
  :595), `MailboxGuidIdentityRefusal.Logger` (Program.cs:421), and a listener on every host built in the process.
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
parallelisation off for the assembly (one operator, one status frame).

### 6.2 Hosting the real program

The check runs the app's own entry point - `Program.cs`, not a copy of its wiring - in the test process:

1. `typeof(ExchangeAdminWeb.Modules.ModuleCatalog).Assembly.EntryPoint.Invoke(null, [args])` on a background
   thread. `Program.cs:15` passes because `ConfigDbCli.TryRun` returns false unless `args[0]` is `db`
   (`Services/Storage/ConfigDbCli.cs:39`).
2. Before that, the check subscribes to the `Microsoft.Extensions.Hosting` diagnostic listener. Its `HostBuilding`
   event hands over the builder as an `IHostBuilder` while `builder.Build()` (Program.cs:418) is running; the check
   calls `ConfigureServices` on it, which runs after every registration of Program.cs:44-416, so a `Replace`
   wins. Its `HostBuilt` event hands over the `IHost`.
3. The check waits for `IHostApplicationLifetime.ApplicationStarted`, or for the entry point to return first -
   Program.cs:589-592 catches every start-up failure and returns 0, so "returned before started" is the failure
   signal, reported with the captured Fatal line.
4. Stop: `IHost.StopAsync()`; `app.Run()` (Program.cs:587) returns and the thread ends.

Settings go in as command-line arguments, because Program.cs reads configuration before `Build`
(`Security:AdminGroups` at :38, the revalidation settings at :152-155, the vault at :240) and the command line is
the highest-precedence source of `WebApplication.CreateBuilder(args)` (Program.cs:24), so no file or environment
variable of this machine can outvote them:

```
--environment=Production            (the app's own default; Development is not used: it changes Program.cs:560-564)
--applicationName=ExchangeAdminWeb  (else the test host's name is used and the static-asset manifest is not found)
--contentRoot=<root>\app            --urls=http://127.0.0.1:0
--Audit:LogRoot=<root>\audit        --ConfigStore:Path=
--Security:AdminGroups:0=<group SID>
--Authentication:RevalidationEnabled=true   --Authentication:RevalidationInterval=00:00:30
--Delinea:SecretServerUrl=  --Delinea:PlatformTokenUrl=
--ExchangeOnline:AppId=     --ExchangeOnline:Organization=
--ServiceNow:Enabled=false  --ServiceNow:InstanceUrl=
--Email:SmtpHost=127.0.0.1  --Email:SmtpPort=<the run's sink port>  --Email:AdminNotificationEmail=
--Serilog:MinimumLevel:Override:Microsoft.AspNetCore.Components.Server.Circuits=Debug
```

`Application:PathBase` is left at its default, so the site is served under `/ExchangeAdminWeb` as Program.cs:554
and `App.razor:10` have it. `<root>` is one new folder from `Directory.CreateTempSubdirectory`. Before the entry
point is started the check sets, for its own process: the current directory to `<root>\app` (Program.cs:34);
`TEMP` and `TMP` to `<root>\tmp` (the app's `Path.GetTempPath()` at `HeaderAnalysisService.cs:116`, Playwright's
driver and Edge's throwaway profile all take it from there); `PSModuleAnalysisCachePath` to a file under
`<root>\tmp`; `POWERSHELL_TELEMETRY_OPTOUT=1`.

Static files: in Production the framework does not load the static-web-assets manifest, and the content root has
no `wwwroot`. In the `HostBuilding` callback the check calls
`StaticWebAssetsLoader.UseStaticWebAssets(environment, configuration)` on the registered `IWebHostEnvironment`,
which serves `wwwroot`, the scoped CSS bundle and `_framework/blazor.web.js` (a static web asset in .NET 10)
read-only from where the build left them. The manifest is copied beside the app's assembly in the test output.

**Probed** (throwaway, in the session scratchpad, a three-file app that is not this one; .NET SDK 10.0.403,
runtime 10.0.14, Edge 158.0.4370.61, Playwright 1.65.2): a top-level `Program` with a swallowing `try`/`catch`
hosted exactly this way; `HostBuilding` payload `HostApplicationBuilder+HostBuilderAdapter`; a service replaced; a
setting passed as an argument visible to a read before `Build`; content root moved; Production; Kestrel bound to
`http://127.0.0.1:<dynamic>`; all three kinds of static file served; headless Edge through channel `msedge` from
an agent's shell with no install step; a page went live, a select round-tripped through JS interop, an enhanced
navigation kept the document, a reload came back live - on WebSockets and, with the browser's `WebSocket` and
`EventSource` removed by an init script, on long polling (0 WebSockets, 47 `/_blazor?id=` requests). Without
`--applicationName` every static file was 404: that argument is load-bearing.

**Not taken:** `WebApplicationFactory<Program>`. .NET 10 does give it `UseKestrel()`, `UseKestrel(int)`,
`UseKestrel(Action<KestrelServerOptions>)` and `StartServer()` (Microsoft Learn, API reference for
`Microsoft.AspNetCore.Mvc.Testing` 10.0), but it lives in the package `Microsoft.AspNetCore.Mvc.Testing` - a
second package, which the owner was not asked for. It does the same thing with the same two events
(`release/10.0` source, `WebApplicationFactory.cs` and `DeferredHostBuilder.cs`: the host configuration is turned
into `--key=value` arguments and the entry point is run). The cost of not taking it is about one screen of code
the check owns.

### 6.3 The safety rule

The check can never reach a real directory, Exchange, Graph, the vault, ServiceNow, mail or DHCP, and writes
nothing outside `<root>`. Four layers; none rests on a fact about this environment.

**Layer 0 - what the check does.** It loads pages, changes the theme, follows links of the navigation menu, and
reloads. Its page helper has no other verb. No module control is touched.

#### 6.3.1 Layer 1 - every outbound seam, and how it is closed

"Stand-in" means a class in the check's project registered in place of the app's, refusing by default: every
member that would go outside records the call in the run's refusal ledger and fails the way the seam documents an
outage. The fakes of the existing suite are private to their test classes and in another assembly, so the check
writes its own, on their model (named in the last column).

| Seam (registration) | Reached on a page load? | Closed by | Modelled on |
|---|---|---|---|
| `IOperatorMembershipDirectory` (Program.cs:171): AD read of the operator's groups, and LSA name translation | Yes, every page: the page request (`PageRequestRevalidationMiddleware.cs:78`), the tab's open check, every policy | Stand-in. Answers one account SID - the stand-in operator's - with one group and "enabled"; any other SID, and `TranslateGroupName`, throw `DirectoryUnavailableException` | `StandInDirectory`, `OperatorAccessCheckTests.cs:607`; `PolicyDirectoryRuleTests.cs:890` |
| The same class built outside the container at Program.cs:158 (`new OperatorMembershipDirectory().TranslateGroupName`) | Start-up | Not called: it is invoked only for an entry that is a name (`CircuitRevalidationSettings.cs:167-173`), and the check's one entry is a SID | - |
| `ISectionAccessGroupDirectory` (Program.cs:320) | Start-up (`sectionAccessSids.Run()`, Program.cs:472), only for stored names; the store is new | Stand-in, refuses | `StandInSectionAccessGroups`, `ModuleGroupVerifyEngineTests.cs:224` |
| `IOperatorDirectory` (Program.cs:312) | Yes: Message Analysis pre-fills the operator's address in its first interactive render (`OperatorEmailResolver.cs:65`) | Stand-in, refuses. The resolver is fail-soft (`OperatorEmailResolver.cs:78-80`), so the page goes live with an empty box. An EXPECTED refusal | - |
| `IGroupGrantDirectory` (Program.cs:314), `IOrganizationalUnitDirectory` (Program.cs:308) | No (a click on Module Configuration) | Stand-ins: `IsAvailable` false, the rest refuse | `SettingsPageHarness.cs:669`, `:746` |
| `IBitLockerLiveDirectorySearch` (Program.cs:302) | No (a search) | Stand-in, refuses | `FakeLiveDirectorySearch`, `BitLockerRecoveryTests.cs:147` |
| `AdSiteDirectory` (instance, Program.cs:287) | No (a Defender search) | Replaced by `new AdSiteDirectory(() => throw <refusal>)` (public constructor, `AdSiteDirectory.cs:34`) | - |
| `IHttpClientFactory` - Graph, the vault (`DelineaService.cs:80`), ServiceNow, Defender, sign-in logs; the app has no `new HttpClient(` | Only if a module had a secret ID: `GraphClientFactory.cs:109-110` returns `SecretIdNotSet` before any request, and the store is new | Stand-in for `IHttpClientFactory` and `IHttpMessageHandlerFactory`: every client's handler refuses every request | `NoNetwork`, `SettingsPageHarness.cs:833`; `NoHttpClients`, `EmergencyDisableSecondSignOutTests.cs:5317` |
| `DhcpAuthorizationService` (Program.cs:297) | YES, unconditionally: `DhcpAuthorization.razor:188` -> `:279` -> `Get-DhcpServerInDC` (`DhcpAuthorizationService.cs:24-41`), in the prerender and again in the circuit | The real class, with its own test seam `NewRunspace` (`DhcpAuthorizationService.cs:62`, "A TEST SEAM") set to a function that refuses before any runspace exists. The seam is `internal`, so the check sets it by reflection and refuses to start if it is not found. The page catches it and shows its load error (`DhcpAuthorization.razor:282-286`). An EXPECTED refusal, twice per load | - |
| `ExoConnectionPool` (Program.cs:400), Exchange Online | Yes: Blocked Senders loads its list in its first interactive render (survey: `BlockedSenders.razor:192`, `:210`) | The pool's own refusal: it throws before asking for a slot when `AppId` or `Organization` is blank (`ExoConnectionPool.cs:306-309`). The store is new and both are passed blank on the command line; 6.3.2 proves both blank | - |
| On-premises Exchange and every credentialed AD write | No (an action) | No credential can be had: every one comes from the vault, the vault is HTTP, HTTP refuses | - |
| `EmailService` (Program.cs:365), SMTP | No page sends mail on load (survey) | `Email:SmtpHost` defaults to `localhost` (`EmailService.cs:68`), so the check points host and port at its own loopback listener, which accepts, records the attempt and closes. No administrator address is set (`EmailService.cs:116` skips) | - |
| LSA SID-to-name in page code (`ModuleConfig.razor:2504-2506`) | Only for a stored group that has a stored display name (`ModuleConfig.razor:2530-2531`) | The check stores none; 6.3.2 proves the display-name store empty after seeding | - |
| `PowerShellWarmUp` (Program.cs:443) | Start-up | Left as it is: one local runspace, opened and disposed, nothing run in it (`PowerShellWarmUp.cs:106-110`) | - |
| Sign-in: Negotiate (Program.cs:44-45) | Every request | Every authentication scheme's handler type is replaced by the stand-in sign-in (`AuthenticationOptions.SchemeMap`), so Windows authentication cannot run. The stand-in signs a request in only if it carries the run's random cookie; the listener is `127.0.0.1` only | `ProbeAuthenticationHandler`, `PageRequestRevalidationTests.cs:1850-1858` |
| Config, jobs and usage databases | Start-up and every page | All three are under the content root: `ConfigStorePath.cs:36-37` with the key blank, Program.cs:88, :103 | - |
| Audit and operational logs, exports | Start-up and every page | `Audit:LogRoot` = `<root>\audit` (`JsonlLogService.cs:32-33`, `ExtendedLogService.cs:54-55`, `MessageTraceExportStore.cs:57`); `logs/` by the current directory | - |
| Data-protection keys (the framework writes them to the user profile by default) | Start-up | `AddDataProtection().UseEphemeralDataProtectionProvider()`, as `PageRequestRevalidationTests.cs:1993` | that line |
| The browser's own traffic | Whole run | Edge is launched with `--host-resolver-rules=MAP * ~NOTFOUND, EXCLUDE 127.0.0.1` (assumption A3) and a profile under `<root>\tmp` | - |
| `C:\ProgramData` | - | No `.cs` or `.razor` of the app names it (search of the tree); only the install and deploy scripts do, and the check runs none | - |

**Not replaced, and why it is still closed for what the check does.** 27 service files open PowerShell
themselves - `PowerShell.Create()` or `RunspaceFactory.CreateRunspace` at about 80 call sites (search of
`Services/`) - inside sealed or concrete classes that pages inject by type, so no registration can stand in for
them. Apart from the DHCP list above, none of those sites is on a load path (survey, every page); they run on an
operator's action, which Layer 0 never performs; those that write need a vault credential, which cannot be had.
What is left is 6.8, limit 1.

#### 6.3.2 Layer 2 - proof before the first page (the host refuses otherwise)

After `ApplicationStarted` and before the browser is launched the check verifies every line below. Any failure
stops the host and fails every test, naming each proof that failed.

- P1. `IWebHostEnvironment.ContentRootPath`, the current directory, `Path.GetTempPath()` and `Audit:LogRoot` are
  all inside `<root>`; `ConfigStore:Path` is blank; `EnvironmentName` is `Production`.
- P2. The one bound address is `http://127.0.0.1:<port>` with a non-zero port.
- P3. Resolved from the container, each of these is exactly the check's stand-in type:
  `IOperatorMembershipDirectory`, `ISectionAccessGroupDirectory`, `IOperatorDirectory`, `IGroupGrantDirectory`,
  `IOrganizationalUnitDirectory`, `IBitLockerLiveDirectorySearch`, `IHttpClientFactory`,
  `IHttpMessageHandlerFactory`; `IDataProtectionProvider` is the ephemeral one; `AdSiteDirectory` and
  `DhcpAuthorizationService` are the instances the check built.
- P4. Every scheme of `IAuthenticationSchemeProvider.GetAllSchemesAsync()` has the stand-in sign-in as its
  handler type, and a request without the run's cookie gets 401.
- P5. Configuration reads blank for `Delinea:SecretServerUrl`, `Delinea:PlatformTokenUrl`, `ExchangeOnline:AppId`,
  `ExchangeOnline:Organization`, `ServiceNow:InstanceUrl`, `Email:AdminNotificationEmail`; `Security:SectionAccess`
  has no children; `Email:SmtpHost` and `Email:SmtpPort` are the run's sink.
- P6. **No registration is unclassified.** At `HostBuilding` the check walks the final service collection. Every
  descriptor whose service or implementation type is declared in the app's assembly must be in the check's own
  table as one of: `StandIn` (and then P3 holds for it), `InProcess` (touches only memory and files under
  `<root>`) or `ActionOnly` (goes outside, but only from an operator's action; the reviewed list). A type not in
  the table - a service added to Program.cs after this plan - refuses the start until someone classifies it.
- P7. After seeding (6.4): every policy alias reads back the stand-in group; `SectionAccessService.GetGroupDisplayNames()`
  is empty; the `ExchangeOnline` module configuration holds no `AppId` or `Organization`.

#### 6.3.3 Layer 3 - tripwires (a miss turns the gate red)

Each test ends by asserting all three; they are cumulative, so the first miss fails every test after it too.

- T1. **Refusal ledger.** Only the expected refusals may be in it: the DHCP runspace seam on
  `/dhcp-authorization`, and `IOperatorDirectory.FindUserBySid` on `/message-analysis` and `/message-trace`. Any
  other entry - a stand-in called from a path nobody listed, an HTTP request, a connection to the mail sink -
  fails with the seam, the member and the call stack. The coder does not extend the expected list: an unlisted
  refusal is handed back as a finding.
- T2. **No PowerShell ran.** `Runspace.Id` is a process-wide counter: `Id = Interlocked.Increment(ref s_globalId)`
  in the `Runspace` constructor (PowerShell v7.6.1 source, `engine/hostifaces/Connection.cs`), and
  `PowerShell.Create()` used without a runspace of its own makes one. After the warm-up's log line
  ("PowerShell started ahead of the first sessions", `PowerShellWarmUp.cs:90-92`, or its warning) the check
  constructs a runspace, reads its `Id` and disposes it; at the end of each test it does so again. The difference
  must equal the number of sentinels the check itself made. Anything more is a runspace the app opened.
- T3. **Server-side refusals of the operator.** The check registers one Serilog sink in the container
  (Program.cs:31 reads sinks from it) and fails on any of these, each a message the code writes when the stand-in
  operator was refused or a circuit broke: "Update root components failed." (`CircuitHost.cs:1010`, Debug),
  "Unhandled exception in circuit", "Circuit initialization failed.", "Unhandled error invoking circuit handler
  type", "Refusing inbound activity on a circuit" (`CircuitRevocationGate.cs:411`, `:500`), "could not be verified"
  (`MembershipRevalidatingAuthenticationStateProvider.cs:460-463`), "ended by access revalidation" (`:578-580`),
  "refused by access revalidation" (`PageRequestRevalidationMiddleware.cs:157-159`), "The access check for an open
  tab's activity failed" (`CircuitRevocationGate.cs:341`), "The circuit-open access check failed".

Plus one test with no browser, `OutboundSeamGuard`: it searches every `.cs` and `.razor` of the app for the
primitives this table was built from (`PowerShell.Create(`, `RunspaceFactory.`, `new SmtpClient`,
`.Translate(typeof(`, `new HttpClient(`, `Process.Start`, `DirectoryEntry`, `DirectorySearcher`, `LdapConnection`,
`TcpClient`, `Dns.`) and requires every file that contains one to be in the check's table with how it is closed.
A new file that goes outside fails the gate until it is classified.

### 6.4 Sign-in and the access rules

Real, unreplaced: `CircuitRevocationGate`, `MembershipRevalidatingAuthenticationStateProvider`,
`OperatorAccessCheck`, `CircuitMembershipRevalidator`, `AuthorizationGroupInventory`,
`PageRequestRevalidationMiddleware`, `GroupAuthorizationHandler`, `SectionAccessService`,
`ModuleEnablementService` and every policy of `ModuleCatalog.ConfigureAuthorizationPolicies`
(`ModuleCatalog.cs:124-177`). The revalidation switch is on. Only the directory's answers and the browser's
identity are stand-ins.

**The principal.** One `ClaimsIdentity("Negotiate", ClaimTypes.Name, ClaimTypes.Role)` with `Name`
`CONTOSO\operator`, `PrimarySid` `S-1-5-21-<three fixed numbers>-1105`, and one `GroupSid` `...-5001` - the shape
of `PageRequestRevalidationTests.cs:1757-1765`, a new instance per request. What the code requires of it: the
account SID is the `PrimarySid` of the one identity the name is read from (`OperatorAccessCheck.cs:953-981`) and
must be an account SID (`:983-996`; `MembershipRevalidatingAuthenticationStateProvider.cs:355`); groups are read
from `GroupSid`, `PrimaryGroupSid` and `Role` claims (`GroupMembershipChecker.cs:31-36`); a group counts only if it
is a domain group SID (`SectionAccessGroupIdentity.cs:103-126`). The SIDs are invented; nothing translates them.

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
3. `#blazor-error-ui` is hidden (`MainLayout.razor:81`), `#access-unverified` still carries `hidden`
   (`MainLayout.razor:73-74`), no `.session-ended` is shown.
4. **Answers a click.** The theme picker (`select[aria-label="Theme"]`, `ThemePicker.razor:9-13`, in the layout of
   every page, `MainLayout.razor:31`) is set to an option other than the document's current `data-theme`. Asserted
   within 15 seconds: `document.documentElement.getAttribute('data-theme')` and `localStorage.theme` both equal
   the chosen id. Only the server can make that true: the change event goes through the circuit and the gate to
   `OnChanged` (`ThemePicker.razor:49-54`), which calls the page's `setTheme` by JS interop (`App.razor:91-95`),
   and the browser's reply is a second inbound activity. It writes the browser's local storage and one row of the
   usage database under `<root>`; it is safe on every page.
5. The browser logged no `error` console message and no uncaught exception, and no same-origin response was 400
   or above.
6. T1 to T3 hold.

A page that lacks configuration still passes if it goes live and shows its own notice - that is the state every
module is in under the check. A page with no status frame at all cannot be judged live; the check keeps a pinned
set of such routes (expected: empty; the coder records what the first run shows) and fails both a listed route
that has a frame and an unlisted one that has none.

**The paths the defect and its relatives live on** (each on a new browser context):

- S1. First load of Home: `GoLive("/")`. A new tab is not fresh after its open check - freshness is set only by
  an activity's check (`MembershipRevalidatingAuthenticationStateProvider.cs:389-390`) - so its first inbound
  activity is held, by `HoldAsync` if it arrives before the open check's verdict (`CircuitRevocationGate.cs:187-188`)
  and by `WaitForCheckAsync` after it (`:191-194`, `:208-247`). By the supervisor's reading (A5) that activity is
  the root-component add. Every page of the sweep takes this path.
- S2. Enhanced navigation, same tab: set `window.__plc = 1`; click the menu link to Admin Settings; the URL
  changes, `window.__plc` is still 1 (no new document), the frame returns to Idle, steps 3 to 6 hold. Then the
  same to Mailbox Permissions. This is a root-component update through the gate on a live circuit.
- S3. An action on a tab that is no longer fresh: the tab of S2 is left alone until 32 seconds after its last
  round trip. With the interval at its floor of 30 seconds (`CircuitRevalidationSettings.cs:50`, set through the
  app's own setting) the answer it was confirmed on is no longer usable (`OperatorAccessCheck.cs:800`), so the tab
  is not fresh (`MembershipRevalidatingAuthenticationStateProvider.cs:276-285`). Then step 4. Asserted as well: the
  count of the gate's line "Access check started for an open tab's activity (the tab was not fresh)"
  (`CircuitRevocationGate.cs:324`) rose during the action. Nothing shipped behaves differently: 30 seconds is a
  value the app accepts.
- S4. Reload of that tab: `GoLive` again.

**Deliberately not checked:** any module's work; any control but the theme picker and two menu links; what a page
shows beyond being live; a second operator; a refusal of the operator; a reconnect; the timer's own revocation.

### 6.6 Transports

Dev's log shows its connection is long polling. The check runs S1 to S4 on both transports and the every-page
sweep on long polling only: a page that fails to go live fails for what its components do, which does not depend
on the transport, while the order in which the circuit's first messages reach the gate can. Long polling is
forced in the browser, with nothing changed in the app: an init script removes `WebSocket` and `EventSource`
before the framework's script runs. Each run asserts the transport it got: no WebSocket and at least one
`/_blazor?id=` request, or at least one WebSocket.

### 6.7 The gate, CI, Edge, the package, running beside others

- **Gate.** In the solution, so `dotnet test ExchangeAdminWeb.slnx` and CI's line (`.github/workflows/ci.yml:21`)
  run it. `ci.yml` is not edited.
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
- **Budget.** About 67 page loads on long polling (36 routes without a parameter, 31 module ids) and two scenario sets with a 32-second wait each: a target of
  four minutes on this server run alone, measured and recorded by the coder; a ceiling of ten minutes, at which a
  watchdog fails the run. Waits: 30 seconds to go live, 15 for the round trip, 90 for the app to start.
- **Beside others.** The port is dynamic on `127.0.0.1`; `<root>` is new per run; the Edge profile is under it;
  nothing machine-wide is set. Two runs on this server at once - another agent's, or the main suite in the same
  `dotnet test` - do not collide. They do share the processor, which is what the waits are sized for.

### 6.8 Honest limits

1. **The guard is the check's own, not the operating system's.** PowerShell inside the 27 service files cannot be
   made unable to run without changing the app. For what the check does today nothing reaches it. If a later
   change made a page read the directory on load through one of them, the first run would make that read - under
   the account running the check, a read and not a write, since every write needs a vault credential - and T2
   would then fail the gate. Closing that needs one switch in the shipped app that all its PowerShell consults:
   see "Owner choice" below.
2. **The sign-in is not Windows.** The principal is a plain claims identity, not a `WindowsIdentity` with a token;
   `IsInRole` on a Windows token, Kerberos, and a token disposed with its request are not exercised.
3. **Not IIS.** Kestrel in the test process: no in-process IIS module, no application pool, no path-base from
   IIS, no IIS limits or WebSocket feature. Long polling is the browser's choice here, not IIS's refusal.
4. **Not the real directory.** One account, one group, always enabled, answering at once: no slow or failing
   controller, no trust, no large token.
5. **One operator, loopback, one browser engine, pages mostly empty.** Nothing a page does after its first
   render with real data is seen.
6. **Reads outside `<root>` that remain:** the build's own output and the NuGet cache (static files, assemblies);
   the machine certificate list that the Exchange Online settings page shows (survey: `CertificatePicker.razor:69`);
   the system time zones. None is a write and none leaves the machine.
7. A pass is "every page comes alive and answers a click on this build", and no more.

### 6.9 Assumptions (not verified)

- A1. `dotnet test ... --collect:"XPlat Code Coverage"` (ci.yml:21) only warns for a project that has no
  `coverlet.collector`. The coder runs CI's exact line locally and then `./tools/Test-CoverageFloor.ps1`; if either
  fails, stop and hand back - do not edit `ci.yml` or the coverage script.
- A2. The real app starts under Kestrel with the stand-ins. Only a three-file app was probed. Unknowns the first
  run settles: Negotiate's own start-up filter with its handler replaced; every static file of the real app
  resolving; the real pages' load paths matching the survey (T1 says so if not).
- A3. The Edge argument `--host-resolver-rules` behaves as Chromium documents and does not stop headless Edge from
  starting. If it does, drop it, say so in the hand-back, and the browser row of 6.3.1 falls back to Playwright's
  default arguments.
- A4. `ReadFrom.Services` (Program.cs:31) picks up an `ILogEventSink` registered in the container (Serilog's
  documented behaviour; not run here).
- A5. The cause of the dev defect is the supervisor's reading, not reproduced. AC6 is the reproduction. If the
  check does not fail on `2507a053`, or fails for another reason, the coder stops and reports; the check is not
  bent to fail.
- A6. No page lacks the status frame (the pinned set of 6.5 is empty).

### Owner choice (not needed to proceed)

Stated whole for the supervisor to put to the owner or not. The plan as written needs nothing from him.

> Should the app itself get one master switch that stops all of its PowerShell, for the check to throw? As
> planned, the check replaces the directory, the vault, Graph, ServiceNow, mail and the DHCP list with stand-ins
> that refuse, and never presses a module's button, so nothing it does can reach outside. What it cannot do
> without changing the app is make the app's PowerShell - about 80 places in 27 files, which run when an operator
> presses a button - unable to run at all. So if a later change made a page read the directory the moment it
> opens, through one of those places, the check would let that one read happen (a read, as the account running
> the check, never a write) and then fail and say so. A master switch would stop even that one read. It is a
> change to the shipped app across those files, with its own plan, review and version bump, and it would delay
> your deploy. **Recommended: no - go as planned; take the switch up later as ordinary hardening.**

## 7. Task breakdown - one slice

1. The project, the solution line, the one exclude line in `ExchangeAdminWeb.Tests.csproj` (AC1, AC8).
2. `AppUnderTest` (6.2), the stand-ins and the classification table (6.3.1), `SafetyProof` (6.3.2), the ledger,
   the runspace sentinel, the log sink, the mail sink (6.3.3) (AC5, AC7).
3. Seeding (6.4); the browser fixture; `GoLive`; the route list and its rules (AC2, AC3).
4. The sweep (one test case per visit, long polling) and S1 to S4 on both transports (AC2 to AC4).
5. The tests of section 8 that hold the check itself.
6. The acceptance runs (AC6), then the whole gate (AC8).
7. Text: README, a short "Page-load check" entry where the gate's commands are listed (what it is, that it needs
   Edge and downloads nothing, how to run it alone:
   `dotnet test ExchangeAdminWeb.Tests/PageLoadCheck/ExchangeAdminWeb.PageLoadCheck.csproj`, what a refusal or a
   tripwire message means); `docs/AdminModuleDeveloperGuide.md`, three sentences (a new page is covered with no
   edit; a route with a parameter needs a rule; a service that goes outside needs a line in the check's table, and
   one that does so on page load needs a stand-in). One line for `.agents/repo-guidance.md`, Verification, is
   proposed to the supervisor, not written by the coder.

**May not change:** `ExchangeAdminWeb.csproj`, `Program.cs`, any `.cs` or `.razor` of the app, any existing test,
`.github/workflows/ci.yml`, anything under `tools/` or `tests/ps/`. **Versions:** none - test-only work. One
finding per commit; the slice is one reviewable range.

**Acceptance runs (AC6).** (a) On the build branch itself, whose app code is `2507a053`'s: the check fails; S1 and
the first sweep case time out waiting for `#gp-frame .gp-idle`, and the failure text carries the framework's
"Update root components failed." with its exception (`CircuitHost.cs:850`, raised when the add of
`CircuitHost.cs:891-922` faults). (b) In a throwaway worktree cut from `fix/gate-release-context` with the check's
commits on top, never pushed or merged by the coder: every test passes. Both outputs go in the hand-back. If the
fix branch is not ready, (a) is handed back and (b) is recorded as owed.

## 8. Test plan

| Test | Serves | What proves it bites |
|---|---|---|
| The sweep, one case per visit | AC2, AC3 | AC6 run (a): red on the deployed code |
| S1 to S4, both transports | AC4 | AC6 run (a); for S3, the gate's line count must rise - remove the wait and the test fails on that assertion |
| `TheCheckFailsWhenATabNeverGoesLive`: Home with `_framework/blazor.web.js` aborted in the browser; `GoLive` must throw | AC3 | It is the bite proof, kept for good: it holds once the fix has landed and run (a) can no longer be made |
| `GoLive` rejects a console error, a visible error bar, a 404 (each forced in the browser on a live page) | AC3 | Remove the assertion; the test fails |
| `SafetyProof` on a host missing one stand-in, with one unclassified registration, with a content root outside `<root>`: each refuses | AC5 | Each case is the mutant |
| The ledger fails an unlisted refusal; the runspace sentinel sees a runspace the test opens; the log sink fails a deny-listed line | AC5 | Each test makes the event and expects the failure |
| `OutboundSeamGuard`, and its own test on a made-up file | AC5 | The made-up file is unlisted and must fail |
| Route rules: a made-up parameterised template with no rule fails | AC2 | The made-up template |
| A browser channel that is absent fails with the plain message and is not skipped | AC7 | The absent channel |
| Whole gate: build, format, `dotnet test` on the solution with CI's line, coverage floor, Pester | AC1, AC8 | - |

## 9. Traceability check

Everything in 6 and 7 serves AC1 to AC8 except: the random cookie on the stand-in sign-in and the browser's
host-resolver rule (6.3.1). Both are safety beyond the listed seams - the first stops another local process using
the stand-in sign-in while the check runs, the second stops the browser itself reaching out. Kept under AC5.

## 10. Review log

(none yet)
