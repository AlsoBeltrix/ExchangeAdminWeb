# The page-load check's plan (`docs/PageLoadCheck-Plan.md` at 1459ea25) - same-family review, 2026-12-07

One Opus agent (the planner Fable), read-only, blind, told to redo the load-path survey itself. The Codex harness
could not run. The prompt is the scratchpad's `codex\plc-plan-review-prompt.txt`. Triage: `reviewer-comparison.md`.
The report follows verbatim.

---

# Review of docs/PageLoadCheck-Plan.md at 1459ea25 (branch plan/page-load-check)

Reviewer: Claude (Opus 5.5), read-only. This is a same-family review: the Claude fallback, not the cross-family harness.

## Capability proof

1. AGENTS.md, first heading: `# Agent Guidance`
2. `git rev-parse 1459ea25` -> `1459ea2538e07d486adf9a2cefda14f90ab447c7` (also HEAD of the worktree; `git show --stat` shows one file, docs/PageLoadCheck-Plan.md, 514 lines).

Disclosure: one of my early repo-wide Grep calls excluded only ExchangeAdminWeb.Tests and so returned matching lines from files under `.agents/review/` and `.agents/token-log.md`. I did not open those files, and nothing in this report relies on those lines. Every later search excluded `.agents/` and `docs/`. I ran nothing except read-only `git` and Grep/Read, and fetched two public Microsoft Learn pages (about_PSModulePath, about_Windows_PowerShell_Compatibility).

## Summary of findings

| # | Title | Severity |
|---|---|---|
| F1 | The Exec summary says the check "fails if anything reaches for the outside" and that everything is "replaced by a stand-in". Neither is true, and the residual it states is incomplete | HIGH |
| F2 | The accepted residual conflicts with the owner's standing rule, and part of it can be prevented without touching shipped code | HIGH |
| F3 | Machine environment variables still feed every key the plan does not set. One of them makes Program.cs:158 do a real LSA lookup before any stand-in exists | MEDIUM |
| F4 | "The host refuses to start unless the stand-ins are in place" is not what the design does. If the hook is missed, it fails open | MEDIUM |
| F5 | "Live" and "answers a click" only test the layout islands. A page whose own interactive root is dead still passes | MEDIUM |
| F6 | The section 8 SafetyProof mutants, if built by running Program.cs a second time in-process, clobber process-wide state and can blind T3 | MEDIUM |
| F7 | The seam and registration classification tables are self-certified by the coder | LOW |
| F8 | "Writes nothing outside `<root>`" is stronger than can be shown for Edge and for failed runs | LOW |
| F9 | Flake and budget details (console noise on unload, the disconnect beacon, the AC6 run (a) hitting the ceiling) | LOW |
| F10 | Smaller accuracy points in the Exec summary and body | LOW |

---

## Item 1 - my own survey of what runs on a page load

I read Program.cs in full, every lifecycle override under Components/ (Grep for `OnInitialized*`, `OnParametersSet*` and `OnAfterRender*` across `.razor` and `.cs`), the layout, the injected services that matter, and the outbound primitives across the app.

**Hosted services, timers, start-up.** There is no `AddHostedService` or `BackgroundService`. The only timer is ExoConnectionPool.cs:169 (a 5-minute idle cleanup that does nothing on an empty pool; it fires once or twice within the 10-minute ceiling). Start-up runs in this order:

- Pre-Build: config reads (Program.cs:36, :38, :59-61, :152-155, :240) and **`EnsureStaticGroupsCanBeRevalidated(..., new OperatorMembershipDirectory().TranslateGroupName)` (Program.cs:157-158)**. Every entry of AllowedGroups or AdminGroups that is not `S-1-` shaped goes through `translateName` (CircuitRevalidationSettings.cs:167-173), which is the real `TranslateWithLsa` (OperatorMembershipDirectory.cs:126-128).
- Post-Build: `PowerShellWarmUp` opens one local runspace (PowerShellWarmUp.cs:106-110), then the migrator, `SeedMissingModules`, the `SectionAccessService` constructor (legacy import under the content root), the SID migration (using the stand-in, on an empty store), `ReportRetiredGrants`, `ReportIfDisabled`, `MigrateGraphSecretKeys`, and `BulkJobService.InitializeAsync()` (not awaited; the jobs DB). The export and report retention runs under the audit root and `<content>\config\MigrationReports` (MigrationReportStore.cs:74), and usage pruning runs on the usage DB.

**Every request and every tab.**

- Authentication.
- `PageLoadMiddleware` (memory only).
- `PageRequestRevalidationMiddleware` and every policy: `OperatorAccessCheck` / `GroupAuthorizationHandler`, then `IOperatorMembershipDirectory` (stand-in).
- Circuit handlers: the gate's open check, `ClientInfoCircuitHandler`, `UsageSessionCircuitHandler`.
- The revalidating provider's timer every `Interval`, which uses the stand-in directory.

**Layout islands.**

- NavMenu: policies, plus the `ModuleAdminService` and enablement stores.
- UsageTracker: usage DB and JS `getTheme`.
- ThemePicker: JS.
- GlobalProgress: `PageLoadTracker` and `BulkJobService`.
- InFlightWorkGuard and SessionEndedNotice.

**Pages beyond their policy checks.**

| Page | What runs on load |
|---|---|
| AdminEventLog | JSONL files under the audit root, usage DB |
| AdminSettings | Stores. `ProtectedPrincipalService` (store, plus a legacy file under the content root). It injects the concrete `ADDirectorySearchService`, whose constructor does nothing (ADDirectorySearchService.cs:50-53) |
| AdminBulkJobs, Comms10k, ConferenceRooms | Jobs DB |
| BlockedSenders | After first render, `ExoConnectionPool.BorrowAsync`, which throws at ExoConnectionPool.cs:308-309 when AppId or Organization is blank |
| DHCP | PowerShell `Get-DhcpServerInDC` in the prerender and again in the circuit, through `NewRunspace` (DhcpAuthorizationService.cs:28, :62) |
| ExchangeOnlineConfig | Stores, plus CertificatePicker reading LocalMachine\My (CertificatePicker.razor:69-70) |
| MessageTrace (both routes) | After render, `OperatorEmailResolver`, then `IOperatorDirectory` |
| MessageTraceReports | Export store under the audit root |
| Migration, OutOfOffice, RecipientLookup | JS and TimeZoneInfo |
| ModuleConfig | Stores and the allowlist store. LSA lookup only for a group with a stored display name (ModuleConfig.razor:2528-2538, :2500-2506) |
| **NamedLocations** | **`LocationService.GetAllAsync()` in OnInitializedAsync, so in the prerender and in the circuit** (NamedLocations.razor:289, :304), then `GraphClientFactory.GetClientAsync`, which returns `SecretIdNotSet` before any vault or HTTP call (GraphClientFactory.cs:107-110) |
| **ServiceHealth** | After first render, `GetStatusAsync` (ServiceHealth.razor:345-349; ServiceHealthService.cs:79), which stops at the same point |
| Graph pages' `IsAvailable` | Store reads only (for example CloudPasswordResetService.cs:270, IntuneDeviceService.cs:45) |
| TimezonePicker | System time zones |

**Compared with section 6.3.1.** No load-path reach goes outside the process as the plan is configured, and I found no PowerShell site on a load path other than DHCP. The plan's table does omit two load-path callers of the Graph factory (NamedLocations, in both the prerender and the circuit, and ServiceHealth). Both are closed today only by "the store is new" (no secret ID). They are covered by the `IHttpClientFactory` row but not listed, so the "Reached on a page load?" column ("Only if a module had a secret ID") reads as if no page calls Graph on load. Several pages do.

The plan also omits the concrete `ADDirectorySearchService` and `ADOrganizationalUnitService` registrations (Program.cs:307, :309). They stay real, and pages and services inject them by type (AdminSettings.razor:18, ADIdentityAutocomplete.razor:2, ADGroupAutocomplete.razor:2, ProtectedPrincipalService.cs:373, CloudPasswordResetService.cs:256). Replacing `IOperatorDirectory`, `IGroupGrantDirectory` and `IOrganizationalUnitDirectory` replaces only the forwarding registrations. Today these are reached only from input handlers (ADIdentityAutocomplete.razor:123 `IsAvailable`, which probes AD at ADDirectorySearchService.cs:30-47), so nothing runs on load. P3 and the table should name them as "real, ActionOnly", not imply that the AD read path is replaced.

**What a first run on this machine would really do**, with the plan as written and no stray environment variables:

- One local PowerShell runspace (the warm-up).
- One refused DHCP runspace per prerender and per circuit.
- One refused `FindUserBySid` per Message Analysis or Trace load.
- A read of the LocalMachine\My certificate list and the system time zones.
- Writes under `<root>`, plus Edge's own side effects (F8).

With one stray environment variable it also does a real LSA name translation before Build (F3).

---

## F1 - HIGH. The Exec summary overstates the guard; the residual it states is incomplete

**Plan.** Exec summary, "Biggest risk": "Each of those is replaced by a stand-in that refuses ... and it fails if anything reaches for the outside ... if a later change made a page read the directory ... the check would let that one read happen - a read, never a write - and then fail and say so." Section 6.8 limit 1 says only T2 catches it.

**Code.** Runtime detection consists of only three things:

- T1: calls into the check's own stand-ins.
- T2: the process-wide `Runspace` id counter, which sees only PowerShell.
- T3: a fixed list of log lines.

Three kinds of reach are invisible to all three:

- **Non-PowerShell directory reads.** `new SecurityIdentifier(sid).Translate(typeof(NTAccount))` (ModuleConfig.razor:2504-2506), `TranslateWithLsa` (OperatorMembershipDirectory.cs:127), System.DirectoryServices in Services/SelfServiceGroups/GroupMembershipAce.cs, GroupMember.cs, SelfServiceGroupService.cs and ConferenceRoomService.cs, DC location, DNS.
- **Exchange Online.** It is not a stand-in: it is closed by blank configuration (ExoConnectionPool.cs:306-309).
- **The concrete AD services** listed in item 1, and the roughly 80 PowerShell sites, which are real.

`OutboundSeamGuard` is a static scan keyed by file. ModuleConfig.razor is already in its table for `.Translate(typeof(`, so a new LSA call added to that page's load path passes the scan, is invisible to T1, T2 and T3, and the check **passes**. The same holds for a new `DirectoryEntry` call in any already-listed Services file.

**Consequence.** The owner reads only the Exec summary and is told a guarantee the body does not provide. For the non-PowerShell routes the true residual is "the read happens and the check stays green", not "one read, then red".

**Change.**

- Rewrite the Biggest-risk paragraph. Name what is replaced (the directory seams, HTTP, mail, DHCP, sign-in) and what is left real (Exchange Online, closed by empty settings; the AD search and OU services; about 80 PowerShell sites).
- State the detection exactly: stand-in calls, PowerShell runspaces, named log lines. Say that other directory routes (Windows name lookups, System.DirectoryServices) would go unseen.
- Either add a runtime detector for them (none exists in-process without a detouring package, which is a second package) or put the gap to the owner in those words.

## F2 - HIGH. The residual conflicts with a standing rule, and part of it is preventable test-side

**Plan.** 6.8 limit 1 and "Owner choice" recommend accepting it.

**Standing rules.** "No test may open a real session, directory ... nothing is probed against the real directory." A design whose safety for a future change is "detect after the read" does not meet that, and the Exec summary does not tell the owner it is an exception to his rule.

There are prevention measures that touch no shipped file. I checked these against PowerShell's documented behaviour; they are unprobed, so they are labelled as proposals.

**(a) Make the ActiveDirectory and DhcpServer modules unfindable in the check's process, and fail closed if they are not.** Almost every app PowerShell site reaches the directory by importing a module by name:

- `ActiveDirectoryModuleImport.cs:28` (`Import-Module -Name ActiveDirectory -ErrorAction Stop`, used by most services)
- `ADDirectorySearchService.cs:721` and `BitLockerLiveDirectorySearch.cs:244` (`ImportPSModule`)
- `DhcpAuthorizationService.cs:33`, `:115` (DhcpServer)

about_PSModulePath (PowerShell 7) says that at each start PS7:

- compares the inherited `PSModulePath` with the User-scoped value;
- if they differ, treats it "as though user explicitly modified it" and appends neither the AllUsers nor the machine value, which is where the System32 WindowsPowerShell path comes from;
- then always prefixes "PS7 User, System, and $PSHOME paths";
- uses a system-scoped `PSModulePath` in `powershell.config.json` instead of the System default, and a user-scoped one only from the user's own config.

So the check can:

1. set its own process `PSModulePath` to an empty folder under `<root>` before the entry point runs;
2. place a test-only `powershell.config.json` in `$PSHOME` (for the hosted SDK, the check's bin folder) with a system-scoped `PSModulePath` pointing under `<root>` and `DisableImplicitWinCompat: true`.

The user path (`Documents\PowerShell\Modules`) cannot be redirected without writing outside `<root>`. So the check must **verify, or refuse to start**: before the entry point, in one runspace, `Get-Module -ListAvailable ActiveDirectory, DhcpServer` must return nothing. That is a local read of module manifests, with no directory contact.

This turns "one read, then red" into "the import throws, then the refusal is recorded" for the cmdlet route. It does not cover `[adsi]`, System.DirectoryServices or LSA. I did not check how `PowerShellDirectoryCommands` reads RootDSE.

**(b) Strip outbound network credentials from the app's process.** Host the app in a child process (the check's own small host executable, using the same HostBuilding approach) started with `CreateProcessWithLogonW(LOGON_NETCREDENTIALS_ONLY)` and fabricated credentials. Local identity is unchanged, but every Kerberos or NTLM authentication to a DC, ADWS, LDAP bind or SMB uses the bogus identity and fails.

Anonymous RootDSE reads, DNS SRV lookups and the DC locator (netlogon) still leave the host. This needs the Secondary Logon service, an environment fact to verify or fail closed. It is a larger hosting change and unverified.

**(c)** If neither is taken, the Exec summary must say plainly that this is an exception to the "never probe the real directory" rule and ask for it.

**Change.** Add (a) as part of Layer 2 (a new proof, P8: the AD and DHCP modules are not resolvable), and correct the Owner-choice text, which currently says the only prevention is a shipped master switch.

## F3 - MEDIUM. Environment variables feed every unset key; one triggers a real LSA lookup before Build

**Plan, 6.2.** "...the command line is the highest-precedence source ... so no file or environment variable of this machine can outvote them."

This is true only for keys the command line sets. `WebApplication.CreateBuilder(args)` (Program.cs:24) loads every process environment variable as configuration, and the command line cannot delete a key or an array index. Unset keys that matter:

- **`Security:AllowedGroups`** (Program.cs:36) and any **`Security:AdminGroups:1..n`** (the plan sets only `:0`). A name entry reaches the real `TranslateWithLsa` at Program.cs:157-158 (CircuitRevalidationSettings.cs:167-173) before Build. That is before any stand-in, any proof, and the check's sink, so the only record is the bootstrap console logger.
- **`Serilog:*`** through `ReadFrom.Configuration` (Program.cs:30). Any sink whose assembly is present could be added.
- **`Kestrel:Endpoints:*`**, which overrides `--urls`. P2 catches it only after the bind.
- `Security:ProtectedPrincipalDirectoryReadSecretId` (ProtectedPrincipalService.cs:411), `Migration:*` (MigrationService.cs:31, :47), `Application:PublicBaseUrl` (EmailService.cs:1156).
- `DOTNET_STARTUP_HOOKS` and `ASPNETCORE_HOSTINGSTARTUPASSEMBLIES`, which load code.

P5 checks six keys and `Security:SectionAccess`, and only after start. The SID migration has already read the latter at Program.cs:472, through the stand-in.

**Change.**

- Before the entry point, remove from the check's own process environment every variable whose name contains `__`, or begins with `ASPNETCORE_` or `DOTNET_`, other than a pinned allowlist.
- Record that as a proof.
- Add to P5: `Security:AdminGroups` has exactly one child (the SID) and `Security:AllowedGroups` has none.
- Better still, add a proof that every key under the app's sections comes from the CommandLine provider.

This is the "verify or fail closed" rule applied to an environment fact.

## F4 - MEDIUM. The guard is post-start, and fails open if the hook is missed

**Plan.** AC5, 6.3.2: "the host refuses otherwise". Exec summary: "the check will not open a page unless it has shown the stand-ins are in place".

**Code.** The proofs run "After ApplicationStarted". Before that, Program.cs:421-551 run the warm-up, migrations, SID migration and retention, and `app.Run()` binds Kestrel.

If the `HostBuilding` subscription does not fire (a wrong listener name, a subscription race, or a framework change), nothing stops Program.cs. It builds with the real directory, HTTP and Negotiate registrations, runs all of its start-up, and listens. The check learns of it only at P3. Today's start-up on an empty store makes no outside call, so the practical harm is small, but the structure fails open.

**Change.**

1. Run the registration-level proofs (P3 types and P6) inside the ConfigureServices callback, and throw there. The exception leaves `builder.Build()`, Program.cs:589 catches it, and nothing has started.
2. Make "hook never ran" fail closed. Pass `--Audit:LogRoot=` blank on the command line, and add the real `<root>\audit` only from the HostBuilding callback (`ConfigureAppConfiguration` / `AddInMemoryCollection` on the adapter). If the hook did not run, Program.cs:431-435 logs Fatal and throws before the warm-up, migrations or `Run`. This is an idea to probe: that adapter configuration callbacks are applied to `builder.Configuration` before line 431.
3. Say in the Exec summary that the pre-Build reads (F3) are outside any proof.

## F5 - MEDIUM. The "live" criteria can pass on a page whose own body is dead

**Plan, 6.5.** Live means `#gp-frame .gp-idle` is shown. The click is the theme picker.

**Code.** All 36 pages declare their own `@rendermode InteractiveServer` (Grep: 39 files, including every page). The router is static, so each page body is its own interactive root, separate from the layout islands: GlobalProgress (MainLayout.razor:54, GlobalProgress.razor:1) and ThemePicker (MainLayout.razor:31). The Idle frame and the theme round trip prove only that those two islands became interactive.

A page whose own root does not become interactive still shows an Idle frame and a working theme picker. Examples: a hang in the page's circuit-side OnInitializedAsync, or a page-specific dispatcher fault that does not fault the whole batch. The page would pass "goes live and answers a click", which is what the owner asked to be checked per page.

On the first update the server waits for all roots to reach quiescence: `Task.WhenAll(pendingTasks)` (CircuitHost.cs:924-927), then `JS.EndUpdateRootComponents` (:843), then the Debug line "Update root components succeeded." (:845, :1007). The check already raises that category to Debug.

S2 has the same weakness and more. On enhanced navigation the existing GlobalProgress instance is retained, so "the frame returns to Idle" is the old island's state. Later updates do not wait for quiescence (`shouldWaitForQuiescence` is set only on the first update, CircuitHost.cs:817-820). There, only T3 and the error bar carry the signal.

**Change.**

- Add to `GoLive`: exactly one "Update root components succeeded." for this tab's first update, seen after the navigation and before the click. That proves every root on the page, the page body included, reached quiescence.
- State in 6.5 that S2's Idle is not evidence that the new page's root became interactive.
- Otherwise, say in the Exec summary that "goes live" means the frame and theme picker, not the module's own area.

## F6 - MEDIUM. The SafetyProof mutants must not start a second Program.cs in the check process

**Plan, 8.** "`SafetyProof` on a host missing one stand-in, with one unclassified registration, with a content root outside `<root>`: each refuses". Section 6.1 already lists the process-wide state: `Log.Logger` set at Program.cs:18 and closed at :595, `MailboxGuidIdentityRefusal.Logger` (:421), the current directory, `TEMP`, and the process-wide DiagnosticListener subscription.

If a coder builds those mutants the obvious way, by invoking the entry point again, then:

- The mutant host runs the real start-up with a real seam. A missing stand-in means the real class, which is exactly the hazard being guarded.
- The interception hook fires for it too.
- Its `finally { Log.CloseAndFlush(); }` resets the static logger. If the main host's Serilog provider writes through the static `Log.Logger` (the UseSerilog default without `preserveStaticLogger`; I did not verify this against the Serilog.Extensions.Hosting source), T3 goes silent for every later test. That makes T3 vacuous without anything failing.

**Change.** Say that SafetyProof is a pure function over a service collection, provider and configuration snapshot, with its mutant tests run on synthetic inputs. Say that the check process starts Program.cs exactly once. Add an assertion at the end of the run that T3's sink received the warm-up line and at least one line per test, so that a silent sink fails.

## F7 - LOW. Classification is self-certified

P6's table and `OutboundSeamGuard`'s table are written by the coder. 46 non-test `.cs` files contain one of the listed primitives (my count of the Grep). Marking them all `ActionOnly` makes both guards pass while guarding nothing new.

**Change.** Each `ActionOnly` or `InProcess` row must name the entry point (the handler or method) that reaches the primitive. The review verifies a sample. Rows are keyed per file and primitive, not per file only.

## F8 - LOW. "Writes nothing outside `<root>`"

What the check can control:

- Data protection is ephemeral.
- The databases, logs and audit go under the content root and `Audit:LogRoot`.
- `TEMP` is redirected. Playwright's driver and Edge's `--user-data-dir` inherit it, because the driver is spawned after the variable is set.
- The app has no `AppContext.BaseDirectory`, `SpecialFolder` or `ProgramData` use (Grep).
- Logging through Serilog replaces the default Windows EventLog provider.

What it cannot claim:

- Edge writes per-user registry keys and honours machine and enterprise Edge policies (proxy, forced extensions) on a domain-joined server. The resolver rule does not cover IP-literal proxies.
- `<root>` itself sits under the real user TEMP and is kept on start-up failure (section 4), so failed runs accumulate there.

**Change.** Soften the claim to what is controlled, consider `--no-proxy-server`, and add cleanup of `<root>` older than N days on the next run.

## F9 - LOW. Flake and budget

- Forced long polling plus reloads and navigations can log SignalR or Blazor errors to the console during unload, which "no `error` console message" would count. The `_blazor/disconnect` beacon on reload is a same-origin request whose status the ">= 400" rule would also judge. Pin and justify any exclusions rather than leaving them to the coder.
- On AC6 run (a), every page times out at 30 s: 67 x 30 s is over the 10-minute ceiling, so most of the failure output will read "exceeded its ceiling". After the first page that does not go live, the remaining pages should fail fast with the same cause.
- The Debug override relies on Serilog letting an override fall below the default minimum. I believe it does through contextual loggers, but it is not probed. If wrong, only the AC6 text expectation is affected, not safety.

## F10 - LOW. Smaller accuracy points

- "a read, never a write - since every write needs a vault credential" is asserted, not surveyed. I spot-checked: SelfServiceGroupService.cs:86-98 and DhcpAuthorizationService.cs:72-77 use module credentials. Say "by survey" or list the write paths checked.
- Exec summary: "no setting, nothing installed". True for the server. It does add a `PackageReference` line for `System.Security.Cryptography.Xml` in the new project (an existing package and version, not a new one), and edits `ExchangeAdminWeb.Tests.csproj` (test-only). Both are fine, and the Exec summary could say "one line in the test project file".
- In the 6.3.1 IHttpClientFactory row, the "Reached on a page load?" cell should list NamedLocations (prerender and circuit) and ServiceHealth (first render) as load-time callers of the Graph factory, closed by "no secret ID in a new store" (item 1).

---

## Item 3 - would it catch the defect?

Yes, by several independent signals. The criteria, as far as F5 allows, are otherwise sound:

- In the prerender the frame shows "Loading <page>". `PageLoadMiddleware` holds the tracker entry across `_next` (PageLoadMiddleware.cs:42-45), and GlobalProgress renders a Lines entry while it exists (GlobalProgress.razor:77-81, :135-143, :187-189).
- Prerendering waits for OnInitializedAsync, so Idle cannot be in the prerendered HTML.
- A tab whose roots are never added stays "Loading". The theme picker cannot change `localStorage.theme`: only `setTheme` (App.razor:91-95) writes it, and only the circuit calls it (ThemePicker.razor:49-54).
- On the failure path the server also logs "Update root components failed." (CircuitHost.cs:850, Debug at :1010) and notifies the client (:851-852), so T3 and the error bar fire as well.
- `TheCheckFailsWhenATabNeverGoesLive` (aborting blazor.web.js) is a good permanent bite proof.

**S3 is sound against the real code.**

- 30 s is accepted (CircuitRevalidationSettings.cs:50, :69).
- Freshness requires the confirmed answer to be the account's usable answer: `ReferenceEquals(_accessCheck.UsableAnswerFor(...), fresh.Answer)` (MembershipRevalidatingAuthenticationStateProvider.cs:276-285). It is usable only below `Interval` (OperatorAccessCheck.cs:800). Freshness is set only by an activity check (:389-390), and the timer revalidation does not refresh it.
- The asserted line is Information (CircuitRevocationGate.cs:324), so the sink sees it.
- Pages that legitimately show "not configured" or DHCP's load error still go live. That is correct by design.

## Item 4 - hosting

The approach is sound and matches what `WebApplicationFactory` does through the same two events. I checked:

- `ConfigDbCli.TryRun` returns false for `--` arguments.
- Configuration reads before Build see command-line arguments.
- `--applicationName` is needed, because the entry assembly is testhost and the static-web-assets manifest is named by ApplicationName.
- `--contentRoot` moves `appsettings*.json` out of reach.
- Production enables `UseExceptionHandler`/`UseHsts`. `UseHttpsRedirection` with no HTTPS port only warns.
- There are no IIS-specific calls (the ANCM defaults are inert without the IIS environment).
- The migrator creates the database under the content root when `ConfigStore:Path` is blank.
- Negotiate's options are resolved only by its own handler, which A2 rightly leaves to the first run.

Remaining gaps:

- The pre-Build fatal paths (VaultSettings, ConfigStorePath, revalidation settings) log only to the bootstrap Console logger (Program.cs:18-20) and the swallowing catch. Section 4's "Fatal line from the captured log" needs the check to capture Console output as well, because the container sink does not exist yet.
- The single-host, static-state constraints (F6).

What the supported package would change:

- It throws a clear "entry point exited without building a host" error.
- It sets up static web assets itself only in Development.
- It copies the app's deps file.

None of these is needed here, and avoiding the second package is right given the owner's wording.

## Item 5 - the gate

Sound, with A1 open:

- The project under `ExchangeAdminWeb.Tests\` is outside the app's compile glob (ExchangeAdminWeb.csproj:10) and outside the Pester app-source guard (`tests/ps/DeployInvariants.Tests.ps1:2238`).
- The repo-scanning xUnit guards I checked skip `ExchangeAdminWeb.Tests` and `bin`/`obj` (FileHandOverTripwireTests.cs:50, GlobalProgressWiringTests.cs:190-191, DelineaPlatformTests.cs:419-421).
- `dotnet test ExchangeAdminWeb.slnx` and ci.yml:17 and :21 build and run it with no edit.
- The coverage floor reads the newest `coverage.cobertura.xml` (tools/Test-CoverageFloor.ps1:80-81). Its freshness check keys on `ExchangeAdminWeb.Tests.dll` (:96-97), which the new project does not produce. So leaving out coverlet is correct, as long as A1 (the collector only warns) holds.
- Edge being absent throws, and the fixture rethrows, so nothing is skipped.

Note that `dotnet test` on the solution runs both test projects at once, so the 30-s and 15-s waits compete with the main suite for CPU. The plan says so.

## Item 6 - the Exec summary

See F1, F2 and F10. It takes nothing beyond the owner's "a" in shipped code or packages. It does not tell him that:

- the residual contradicts his standing rule;
- detection is PowerShell-only;
- Exchange Online and the AD search services are not replaced;
- the prod server's machine certificate list and Edge policies are touched read-only.

## Item 7 - can a coder pass while guarding nothing?

- F6: mutant hosts can blind T3.
- F7: self-certified tables.
- F5: the criteria test the layout islands, not the page.

Otherwise the bite proofs are well chosen. For example, for S3: "remove the wait and the line-count assertion fails".

## Checked and found sound

- The DHCP seam is `internal ... init` and is invoked before `runspace.Open()` (DhcpAuthorizationService.cs:28-29, :62). Setting it by reflection on an instance the check builds works, and refusing to start if it is not found is right.
- The Exchange Online refusal happens before any slot or connection (ExoConnectionPool.cs:293-309). The fallback keys are `ExchangeOnline:AppId` and `ExchangeOnline:Organization` (ExoConfigFallback.cs:22-23), which the plan blanks.
- The Graph factory refuses before the vault on a new store (GraphClientFactory.cs:107-110).
- The app has no `new HttpClient`, `HttpClientHandler`, `WebRequest` or `Invoke-RestMethod`.
- The mail defaults are as stated (EmailService.cs:68, :80, :114-117).
- The LSA lookup in ModuleConfig needs a stored display name (ModuleConfig.razor:2528-2531). `SaveEditedAliases` stores none (SectionAccessService.cs:318-319). P7 proves the store is empty.
- The warm-up opens one runspace and runs nothing (PowerShellWarmUp.cs:27-30, :106-110).
- The listener on 127.0.0.1 plus a random cookie, with every scheme's handler replaced, means no other user or machine gets a session. Nothing in the check is referenced by the shipped project.
- The `Runspace.Id` counter approach for T2 is sound for PowerShell, including remote runspaces and `PowerShell.Create()` without a runspace. It counts every attempt the warm-up makes, which the plan handles by taking its baseline after the warm-up's log line.
- The route count (37 templates, 36 pages, one parameterised) matches the `@page` Grep.
- The circuit log texts and levels the plan quotes match aspnetcore-src/CircuitHost.cs (:850, :977, :1001, :1010, :1023).
