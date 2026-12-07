# The page-load check, the whole range 490d97c6..082c9bae - same-family review, 2026-12-07

One Fable agent (the author Opus), read-only, blind, one general pass, read through git only. The Codex harness
could not run. The prompt is the scratchpad's `codex\plcb2-prompt.txt`. It read `082c9bae`; five small commits made
after that head (the run's own parent folder; the S3 scenario) are not in it. Triage: `reviewer-comparison.md`.
The report follows verbatim.

---

# Page-load check, part two - blind review of 490d97c6..082c9bae (feat/page-load-check)

## Capability proof

1. `git show 082c9bae:AGENTS.md` - first heading: `# Agent Guidance`
2. `git rev-parse 082c9bae` - `082c9bae604bd2241defef46505a9ee82fd86302`

## How this was read

Git only, in D:\source\ExchangeAdminWeb: `git show`, `git diff`, `git log --oneline`, `git ls-tree`, `git grep`, `git blame`
against 082c9bae. The git commands were hosted in the PowerShell session the owner's instructions name, and their
output was sliced with `Select-Object` / `ForEach-Object` for line ranges; nothing else was run - no build, test,
script, application, or probe. No tool call was refused. Not read: .agents/state.md, token-log, decisions, anything
under .agents/review, any docs/*-Plan.md or docs/history file, any worktree, any other file of the scratchpad folder.
The commit subjects `git log --oneline` prints mention an earlier review; none of those commits' .agents content was
opened. Beside the range I read, at the head, the app code the check leans on (Program.cs, the layout and status-frame
components, the page-load middleware, the access gate and its provider, PowerShellWarmUp, DhcpAuthorizationService,
ExoConnectionPool, CircuitRevalidationSettings, ModuleEnablementService), CI's workflow, and the main test project's
temp-folder redirect.

## Verdict

I found no path by which the check, as written and as the app stands today, reaches a real directory, session, vault,
Graph, DHCP or mail: the order of the live start is sound and the layers are in place before the entry point on every
path I traced. The findings are of two other kinds: places where the check says "live" or "clean" on less than it
claims (one HIGH, three MEDIUM), and places where it will fail a healthy app (one MEDIUM, several LOW). One MEDIUM is
a design gap of the same shape as the single exception the owner accepted, but for PowerShell, and wants his decision.

---

## Findings

### 1. HIGH - A page whose own body is not interactive passes "goes live and answers a click"

Why HIGH: it is the check's one promise, reported true when false, for a mistake the app has already made once.

Evidence. Every signal of "live" is about the layout or the circuit, none about the routed component:

- Live/Pages.cs:190 `await tab.Page.Locator("#gp-frame .gp-idle").WaitForAsync(...)` - the status frame, a layout
  island (Components/Shared/GlobalProgress.razor:1 `@rendermode InteractiveServer`).
- Live/Pages.cs:280 `var picker = tab.Page.Locator("select[aria-label='Theme']");` - the click is always the layout's
  theme picker (Components/Layout/ThemePicker.razor).
- LogWire.JudgeRootComponents: `if (!lines.Any(l => l.Message.Contains(RootsAdded, StringComparison.Ordinal)))
  failures.Add($"the framework never logged '{RootsAdded}' for this page, so its own area was not shown to be live");`
  - but the framework logs that line once for the circuit's batch of roots, whichever they are. The layout alone has
  five (NavMenu, ThemePicker, UsageTracker, GlobalProgress, SessionEndedNotice), so the line is there with or without
  the page.
- The app: Components/Routes.razor carries no render mode; each page declares its own (34 of the 35 `@page` files;
  AccessDenied.razor is static by design). The only source guard is for the layout:
  ExchangeAdminWeb.Tests/GlobalProgressWiringTests.cs:423 `foreach (var peer in new[] { "NavMenu.razor",
  "ThemePicker.razor", "UsageTracker.razor" })`.

Trigger: a new page added without `@rendermode InteractiveServer`, or an existing page that loses the line (the
developer guide now says "A new page is covered with no edit").
Predicted failure: 200, right path, frame goes Idle, roots line logged, theme changes, no complaint - the sweep is
green, and every button on that page is inert in production. GlobalProgress.razor's own comment records this exact
defect shipping for the frame.
Better: make the page's own root part of the proof. Cheapest and fail-closed: in `Routes.Templates`, read each routed
type's render-mode attribute (what `@rendermode` compiles to) and refuse any routed component without one unless it is
on a short named list of static pages. Or, per visit, require a server-component marker inside the content area of
the prerendered response before the circuit starts. Either way reword the roots failure so it claims only what the
line proves.

### 2. MEDIUM - "Nothing was made outside the run's folder" reads a folder every process of the account writes to; the main test project of the same `dotnet test` run creates an entry there

Why MEDIUM: a red run on a healthy app, by a race, on exactly the two places the gate runs.

Evidence.
- Live/AppUnderTest.cs:306-307 `new(List(Path.GetDirectoryName(Path.TrimEndingDirectorySeparator(Path.GetFullPath(root)))!), List(KeysFolder));`
  and :316-317 `Temp.Except(before.Temp)... .Select(p => "new beside the run's root: " + p)`; the record's own comment,
  :298-299: "That folder is shared: another process of the same account writing there shows here too."
- Live/TheStopTests.cs:47 `Assert.DoesNotContain(created, c => c.StartsWith("new ", StringComparison.Ordinal));`
- ExchangeAdminWeb.Tests/TempRedirect.cs:65-66 `var suiteRoot = Path.Combine(_hostTemp, TestTempFolders.SuiteFolderName);
  Directory.CreateDirectory(suiteRoot);` - the main suite makes `<temp>\ExchangeAdminWebTests` from a module
  initializer and never removes it (only its run folder inside).

Trigger: `dotnet test ExchangeAdminWeb.slnx` runs the three test projects side by side. On a machine where
`<temp>\ExchangeAdminWebTests` does not yet exist - every hosted CI runner; on this server, the first gate run of a
logon session whose temp folder is per-session (`...\Temp\2`) - the main suite creates it during the run. The main
suite's process starts after coverage instrumentation; the live run's "before" reading is taken a few seconds after
its own start. If the folder appears after that reading, it is "new" at the end. Any other process of the account that
leaves a top-level temp entry during the five minutes does the same.
Predicted failure: `TheRunStops_...` fails with "new beside the run's root: ...\ExchangeAdminWebTests" (or another
process's entry) and the folder is kept; nothing is wrong with the app. I could not settle which side wins the race
without running it.
Also: the test's name says more than it reads - two folders (the temp parent, top level only, and the profile's
DataProtection-Keys). ProgramData, the site folders, the rest of the profile and the registry are not looked at.
Better: judge only what this process can have made - e.g. make the root inside a folder of the check's own
(`<temp>\ExchangeAdminWeb.PageLoadCheck\<run>`) and compare that parent, or filter entries by owner and creation time
and report the rest as a note. Name the test for what it reads.

### 3. MEDIUM - What the browser complains of while the new document loads is thrown away, and what it complains of after the read is dropped

Why MEDIUM: a page with a load-time script error or a missing asset is reported healthy; the check's own test
(`AConsoleError_FailsThePage`) proves only the after-live case.

Evidence. Live/Pages.cs:161 `tab.StopJudging();` :165 `response = reload ? await tab.Page.ReloadAsync() : await
tab.Page.GotoAsync(visit.Path.TrimStart('/'));` :173 `tab.Judge();` - `GotoAsync` returns at the load event, so every
console error, uncaught error and same-origin 4xx/5xx of the NEW document up to load lands in the other branch,
:79-83 `if (_judging) _complaints.Enqueue(what); else lock (NotJudged) NotJudged.Add(what);`, and is only written to
the test's output by the sweep. Then :87-90 `_complaints.Clear(); _judging = true;` at the next visit silently drops
anything that arrived after :206 `failures.AddRange(tab.Complaints);`.
Trigger: an inline script that throws while parsing, a stylesheet or script that answers 404, a circuit-start error
logged before load; or any complaint a second after the theme change.
Predicted failure: the page passes; the line appears, if at all, as "not judged: ..." in a green test nobody reads.
Whether a boot-time error is judged depends on whether it beats the load event - the same defect can pass or fail.
Better: navigate with wait-until commit, start judging there, then wait for load; and before `Judge()` clears, move
what is left to a list the run's last test fails on.

### 4. MEDIUM - A PowerShell call site needs no proof; the prevention named for it does not cover what the engine can do by itself. A second exception of the accepted kind, not stated as one

Why MEDIUM: not reachable today (see "sound"), but the owner accepted exactly one such exception and this is wider.

Evidence.
- CallSitePin.cs:59 `public sealed record PowerShell : Classification;` ("no per-site claim; the module path (0c) and
  the runspace tripwire (T2) cover it"); :116 `Classification.PowerShell when !row.Target.StartsWith(
  "System.Management.Automation.", StringComparison.Ordinal) =>` is its only test. About ninety rows of
  CallSiteTable.Sites are `Ps`.
- RunspaceSentinel.cs remarks: "This is detection, after the fact. The prevention is Stage 0c: a module that is neither
  the hosted engine's own nor reviewed cannot be found by any runspace".
- docs/AdminModuleDeveloperGuide.md:1476-1477: "A new call to the outside needs a row in the check's call-site table,
  and one on a page's load path needs a stand-in or a proof that it is closed."

Stage 0c stops ActiveDirectory, DhcpServer and any module exporting an app command. It does not stop what needs no
module: `Invoke-Command` / `New-PSSession` to another machine with the process's own credentials, `Get-WinEvent
-ComputerName`, CIM, and .NET types from script (the app already holds `[System.Net.Sockets.TcpClient]::new()` in a
script literal, Services/TrueLastLogonService.cs:70, behind an AD cmdlet today).
Trigger: a later change puts such a call on a page's opening path (or at start-up). The pin fails until someone adds
a row; the row's class asks for no evidence.
Predicted failure: the gate, on the server that hosts production, runs it as the real account; T2 (or T5, for
in-process .NET sockets only) reports it afterwards and the run stops - after the session was opened.
Better: either put it to the owner as a second stated exception, or close it the way the other classes are closed:
split the class (behind a vault credential, proved by A1 and named; behind a refused seam; engine-local with stated
evidence) so a PowerShell row on an opening path cannot be added without a claim, and correct the guide's sentence.

### 5. LOW - A step that fails before its tripwire read marks its window "judged" anyway

Evidence. Live/Pages.cs:149-156 `try { await step(ledgerMark, logMark); } finally { app.Judged(ledgerMark, logMark); }`;
the ledger is read only at :209 `Outside(app, ledgerMark, visit.Path);`, after :208 `Fail(...)`. AppUnderTest.cs:235
then leaves judged entries out of the last read: `Ledger.Entries.Where(r => !_judgedRefusals.Contains(r.Sequence))`.
Trigger: a page that both fails for an ordinary reason (not live, console error, wrong path) and reached a stand-in
nobody listed; or any of the five PageCheckTests that expect `GoLiveAsync` to throw.
Predicted failure: the unlisted stand-in call is never reported, `LiveRun.Trip` is not set, and the run goes on
opening pages - the README says "the run stops there". In the PageCheckTests the test is green. Nothing real is
reached (the stand-in refused), and T2/T4/T5 are cumulative so they are still read later; only T1 and T3 are lost.
Better: record a window as judged only where `Outside` and `PageTrips` actually ran; leave the rest to the last read.

### 6. LOW - The stop is not verified

Evidence. AppUnderTest.cs:251-253 `StopApplication(); await Task.WhenAny(_exited, Task.Delay(TimeSpan.FromSeconds(30)));
Evidence.Add("entry point after stop: " + _exited.Status + ...)` - a line of evidence, no assertion. TheStopTests.cs:23,
46-47 assert only the tripwires and the folder. Program.cs:589-598 swallows every exception, logs "Application
terminated unexpectedly" and returns 0; that text is on neither list in LogWire.
Trigger: the host does not stop in 30 seconds, or throws while stopping.
Predicted failure: `TheRunStops_...` passes with the app still running; the tripwires are read while it runs and
never again; the folder delete then fails quietly (AppUnderTest.cs:286-292).
Better: assert the entry point returned 0 within the wait, and trip on the app's own Fatal line.

### 7. LOW - A start that fails after the entry point was invoked leaves the app running and its tripwires unread

Evidence. LiveRun.cs:69-76 keeps only the exception (`_failed = ex`); :83-84 `if (_app is not null) await
_app.DisposeAsync();`. AppUnderTest.cs:103-106 builds the object and loses it if `WaitForStartAsync` or `StageCAsync`
throws.
Trigger: the 90-second ceiling passes while the app is still starting; a Stage C refusal (address, seeding, the 401,
the warm-up line); Playwright's driver failing to start.
Predicted failure: every test fails with the start's message (correct, and not skipped), but the host keeps running
on its loopback port until the process ends, nothing stops it, the ledger, the watch and the sentinel are never read,
and for a Stage C refusal the console text and the ledger are not in the message. The safety layers stay in place
(the hook is still subscribed, the audit root is still the hook's to release), so this is about what is reported and
left, not about reach.
Better: on any failure after `thread.Start()`, stop the host if there is one, read every tripwire into the failure's
text, dispose in a `finally`.

### 8. LOW - Stage 0 makes and uses the run's root before it judges where it is, or whether this machine may run it

Evidence. Stage0.cs:95-97 `var machine = WhereItRuns.RefusalForThisMachine() is { } refusal ? ... ; var folders =
RunFolders.Create(); machine.AddRange(folders.ProveLocation());` - the list is judged only at :122. In between: the
environment is emptied, the current directory moved, three runspaces opened, every module listed, and :113
`folders.DeleteOldRoots(DateTime.UtcNow);` deletes beside the root. RunFolders.cs:32 creates under whatever the
inherited TEMP says; :54 is a deny-list of one folder (`commonApplicationData`), plus UNC and drive type.
WhereItRuns.cs:19-20 says "Called before Stage 0; a reason refuses the run before anything is started." - it does not.
Trigger: TEMP under C:\ProgramData or a site folder (a service account, a CI agent); or W3 one day returning a reason.
Predicted failure: six folders made under ProgramData on every run, each left behind, older ones deleted there, and
only then the refusal; a root under a site folder is not refused at all.
Better: prove the temp path before creating anything and return at once on a machine or location refusal; make the
rule an allow-list (inside the account's own local application data) rather than a deny-list.

### 9. LOW - The enhanced-navigation steps never ask for a click, and S5's proof is a counter read at once and not tied to a tab

Evidence. Live/Pages.cs:212-238 `FollowMenuAsync` has no `AnswersAClickAsync`; its proof of life is the roots line and
an `h1` that the navigation itself patches in. Live/ScenarioTests.cs:35-37 `var before = PageCheck.NotFreshChecks(app);
await PageCheck.FollowMenuAsync(...); Assert.True(PageCheck.NotFreshChecks(app) > before, ...)`; Pages.cs:253 counts
every line of every circuit.
Trigger: a gate that takes the held-activity path on tab B and never releases it (the relative of the dev defect this
scenario is named for); or the gate's line landing a moment after `FollowMenuAsync` returns.
Predicted failure: the first passes if the root update is not itself the held activity; the second fails a healthy
run. I could not confirm either without the framework's order of events.
Better: `ClickAsync` on the tab after each enhanced navigation; wait briefly for the counter.

### 10. LOW - The gate

- Nothing proves the live project ran a test. CI's line is `dotnet test ExchangeAdminWeb.slnx -c Release --no-build
  --logger "trx" --collect:"XPlat Code Coverage" --results-directory TestResults`; VSTest answers "no test is
  available" with success unless told otherwise, and no step reads the result. Add
  `-- RunConfiguration.TreatNoTestsAsError=true` or assert the stop test's outcome from the trx.
- A filtered run (`--filter` on the sweep) never runs `TheRunStops_...`, so the start-up's and the between-tests'
  refusals and log lines are never judged and the run can be green.
- LiveRun.cs:18 `Ceiling = TimeSpan.FromMinutes(10)` against about 66 visits, two 32-second waits, a deliberate
  30-second not-live wait, the start, and two other test projects on the same cores: a thin margin on a hosted runner.
  Not measured.
- Live/PageCheckTests.cs:69 `Edge.LaunchAsync(live.App.Playwright, "msedge-canary")` rests on Edge Canary not being
  installed; where it is, the test fails and a browser is left open. Use a channel name that cannot exist.
- Run alone, as the README suggests, the live project has no check that the app's command set is not empty
  (AppCommandsTests is in the other project).
- Sound: both projects are in the solution; no coverlet.collector in either, so the coverage floor still reads the
  main project's report; the audit settings and pins match the main test project; an absent Edge fails every test with
  the plain message and skips none.

### 11. LOW - Edges of the module rule and of the "closed set"

- ModulePath.cs:94-95, :194: an empty command set, or a listing that returns no module at all, passes. Refuse both
  (the engine's own modules must be in the listing; `Get-ADUser` must be in the set).
- The rule reads modules only. A script or executable on PATH named for a command (PATH survives the scrub) is found
  before any module and is not looked at.
- :264 the token shape drops names with `_` or a second hyphen; fine for today's app (I found no command built by
  concatenation or interpolation, no script file or resource carrying commands), silent for tomorrow's.
- :138 `reviewed.ContainsKey(m.Name)`: any folder named ExchangeOnlineManagement in any of the three folders is
  accepted by its name alone.
- CallSitePin.cs:129 `_ => null`: a classification type added later fits by default. Stage0.cs:7-15, :35: the proof
  that Stage 0 passed can be made from a hand-written `Stage0Evidence` (the tests do); "only a passing Stage 0" is by
  convention. NetworkWatch.cs:35 `public void Clear()` on a watch the run exposes.
- LogWire's "could not be verified" is matched in any category at any level; an unrelated line fails a page.

### 12. LOW - The text

- README:3763-3765 "a PowerShell module in the account's own module folders ... until it is removed from that
  account": the rule also reads the machine-wide `C:\Program Files\PowerShell\Modules`.
- README:3762-3763 "(Stage 0 / A / B / C) ... the app was not started, or not served": after a Stage C refusal the app
  is started and stays up until the process ends (finding 7).
- README:3768 "A failing run keeps its folder": a passing run can too, in part, when a file is still held.
- Guide:1477, finding 4. Guide:1474 "A new page is covered with no edit", finding 1.

---

## Checked and found sound

- The order of the live start. `StartGate.Take()`, then Stage 0 (environment emptied before the first use of
  PowerShell, first runspace id proved to be 1, folders, module proof, call-site pin, network self-test, environment
  again), then ledger, stand-ins, hook armed with the passed Stage 0 and subscribed, the sentinel's one reading, and
  only then the thread that invokes the entry point. Nothing else in either project invokes the entry point, builds
  a host, or calls `Stage0.Run`. A second start is refused before Stage 0; a second host refuses in the hook.
- What Program.cs does before `Build()`: nothing that reaches outside under an empty content root and an emptied
  environment; the one name translation (Program.cs:157-158) is called only for a name entry
  (CircuitRevalidationSettings.cs:167-173) and the one entry passed is a SID.
- The held audit root is a real latch: a host built without the hook's Stage B finds it blank and the app stops at
  Program.cs:431-435. A refusal inside `Build()` is caught by the app, kept in `Hook.Refused`, and reported.
- Stage A/B: configuration proved key by key, the Serilog section held to one override, Kestrel section empty, urls
  fixed; every scheme's handler replaced and proved; HTTP, the six directory seams, the subnet directory and DHCP
  replaced and proved by reference; the DHCP service is sealed by the check's factory at construction, so the Stage C
  proof is not late. The log sink reaches Serilog; the Windows event log provider is not used.
- Each repair named in item 9 is real: the locker name is of the run's own and Stage A refuses without it; the hook
  takes only `Stage0Passed` and Stage A reads the live process; the DHCP and subnet tests verify the stand-in before
  calling the app's method; classifications bind to delegates and proved seams with callers pinned; the sentinel
  refuses a second first reading; the key ring is a folder of the run and B3 proves it.
- Seeding goes through `ModuleEnablementService` and `SectionAccessService`, which hold a repository and no
  directory, mail or audit dependency. The bound address is 127.0.0.1 on a port of its own; without the 256-bit cookie
  every request is 401; no Negotiate challenge is ever sent, so Edge never offers Windows credentials.
- "Idle" cannot be read without a live circuit for the swept routes: the prerendered frame shows the request in
  flight (PageLoadMiddleware.cs:42), and only a live re-render says Idle. The theme change needs a server round trip
  (ThemePicker.razor:49-54; no browser-side handler in App.razor).
- The 32-second wait is not a race: a tab is fresh only on an answer whose lookup started under 30 seconds ago
  (OperatorAccessCheck.cs:800), the interval timer does not make a tab fresh, and each tab became fresh before the wait.
- The route list: every `[Route]` of the compiled app; a parameterised template without a rule fails by name; no data
  or a failed start fails, never skips. The three-in-a-row stop fails the rest and says so.
- Long polling is forced before the framework's script and proved by "no WebSocket ever" on the tab.
- Everything the run writes that I could trace is under its root (databases, logs, audit, keys, temp, module cache,
  the browser's profile through the inherited TEMP).

## Not confirmed without running

- That the three test projects' timing makes finding 2 fail on CI, and how often; the run's real duration.
- That the hosted runner's `C:\Program Files\PowerShell\Modules` and the account's own hold nothing the module rule
  refuses; an image update can turn CI red with nothing changed in the repository.
- That `Get-Module -ListAvailable` loads no binary module's assembly for analysis (it runs no module code either way).
- The framework's exact behaviour: whether the first roots line waits for the page's asynchronous start; which
  inbound call the gate sees first after an enhanced navigation.
- What headless Edge does outside Chromium's own network stack on a domain-joined machine (the resolver rule and
  `--no-proxy-server` cover the stack itself), and whether it writes under the profile outside its temp folder.
- That xUnit's own reporting is untouched by the console capture, and that the package versions pinned exist and are
  clear of advisories.
