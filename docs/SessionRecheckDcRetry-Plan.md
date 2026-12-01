# Session re-check: a membership read asks a second domain controller when the first does not answer

Status: Implemented
Owner: Michael
Last verified against code: the branch `fix/session-recheck-dc-retry-7`, cut from master `99575860` / 2026-12-01
Evidence: `Services/OperatorMembershipDirectory.cs`, `Services/DirectoryFailure.cs`,
`Services/DomainControllerLocator.cs`, `Services/PowerShellDirectoryCommands.cs`,
`Services/SectionAccessGroupDirectory.cs`, `Authorization/IOperatorMembershipDirectory.cs`,
`Authorization/CircuitMembershipRevalidator.cs`.
Authority: subordinate to `docs/ProjectConstitution.md` and `AGENTS.md`. Approval: owner ruling 2026-11-13,
"go" (`.agents/decisions.md`, "session re-check retries another domain controller"). The first slice merged at
`b312c95e` and the first review's repairs at `3d1b5c02`; this record now also covers the repairs the second
review asked for ("The second review's repairs", below), the third's ("The third review's repair") and the
fourth's ("The fourth review's repairs (fifth round)"), the fifth's ("The fifth review's repairs (sixth
round)") and the sixth's ("The sixth review's repairs (seventh round)").

## Exec summary

**What happened before this work.** Every few minutes, and before each page, the app asks Active Directory
whether an operator is still in the groups their access comes from. It asked the domain by name and let Windows
pick the domain controller. If that controller was down for maintenance but Windows still handed it out, the read
failed. The app did not try another controller. Two failed reads in a row end the operator's session, although
dozens of other controllers are up.

**What this does.** Before each read the app asks Windows for a domain controller and asks that controller by
name. That controller is the one the app believes: whatever it answers within the read's 60 seconds is the
answer, including "no such account", which is a failed read as it always was. A second controller is asked in
one case only: a call to the first fails to be answered (it cannot be contacted, the connection fails). Then a
different one is asked in what is left of the 60 seconds and its answer is used. A controller that is slow, or
says nothing until the 60 seconds are up, is waited for and nothing else is asked: a silent read is one failed
read, as before this work. The rule that two failed reads in a row end a session, the re-check interval
and what ends a session all stay exactly as they are. The app never names a controller: it asks Windows to find
one.

**What you get.** A controller being rebooted no longer signs operators out. One that hangs without failing
costs a failed read, as it always did. A controller that is merely slow is never overruled by another that might not have heard of a deletion or a removal yet, and
a slow read against the only controller that can be reached succeeds, as it did before this work. The log names
each controller and the kind of failure. When a session is ended for failed reads, its audit line says which
controllers were asked, for what, and which answered.

**What it costs.** Shared code only, no module changes, no new setting, no new credential or permission. A read
still has the same 60 seconds in total; a read the first controller answers is as fast as ever. Telling Windows
to find another controller changes the controller Windows remembers for every program on the server, not just
this app. So the session re-check does it only after a call that failed to be answered, never because a
controller is slow, and at most once a minute for a domain, shared by every read that needs it at that moment.

**Biggest risk.** The app tells "did not answer" from "answered" by the kind of error the Active Directory
tools raise, and Microsoft does not publish a list of those kinds. An outage the app does not recognise is
treated exactly as before this work - one failed read, no second controller - and the audit line says that the
failure's kind was not recognised and names it. So the worst case is that the second controller is not asked
when it could have been, never that a session is kept that should have ended. The dev check has to show a real
outage being recognised. The off switch for the whole re-check is unchanged.

**What is not covered.** A directory command that never returns keeps one of the four read slots busy until the
app pool is recycled, as it did before; the read itself does not wait for it, and when all four are held the log
and the audit line say so. Two controllers that disagree because a change has not replicated are not
reconciled: the one asked first is believed unless a call to it failed to be answered, and then the second may not
yet have heard of a recent change - as is true of whichever controller Windows picks. After Windows has been told
to find another controller, later reads ask the one it found, as every program on the server does.

**What approving it authorises.** The change described here in the session re-check and its directory read,
the wording in README, and the tests. Nothing else.

## What the code did before the first slice (read at `3e0f11c9`)

- `OperatorMembershipDirectory.Read` resolved the account's NetBIOS domain to its DNS root
  (`ResolveServer` -> `SectionAccessGroupDirectory.ResolveDomainServer`) and passed that DNS name as `-Server`
  to both `Get-ADUser` reads. With no domain it passed no `-Server` at all. Windows' locator chose the
  controller either way.
- One command session (a fresh runspace) per read; at most `MaxConcurrentLookups` (4) reads at once; the
  caller's token stopped the running `Get-ADUser`.
- Any failure threw `DirectoryUnavailableException` after `Forget(netBiosDomain)`. There was no second attempt.
- `SectionAccessGroupDirectory.ResolveDomainServer` ran `Get-ADRootDSE` and `Get-ADObject` through the overload
  that cannot be stopped, so a hung route lookup outlived the re-check's 60 seconds.
- `CircuitMembershipRevalidator` bounds one whole check with `LookupTimeout` (60 s) and counts failed reads per
  account: the second in a row refuses (`FailedReadsThatEndTheSession = 2`). Unchanged throughout.

## Design, as it stands

### 1. Which controller is asked

- `Services/DomainControllerLocator.cs` asks the locator through the directory command seam:
  `Get-ADDomainController -Discover -Service ADWS [-DomainName <dns>]`. It returns the controller's host name
  and, where the answer says, the DNS name of the controller's domain; or none, why, and what the discovery
  ended with.
- Every step of an attempt names a located host as `-Server`: the route lookups ask a controller of the host's
  own domain, the two reads of the account a controller of the account's domain. A controller that has answered
  for a domain in an attempt is the one asked of that domain for the rest of the attempt: where the route's
  controller says it is of the account's domain, it is asked for the account too, with no second discovery.
- No controller, site or domain is named in source; the domain is the one the forest's partitions name for the
  account, or the host's own.

### 2. Who is believed, and when a second controller is asked

- **The controller asked first is the one believed.** Whatever the first attempt ends with while the caller is
  still waiting is the read's result: a membership, or the controller's own failure, or a failure taken as its
  answer (below), or the session failing. A second controller's answer never takes its place, even where the
  second answered sooner. Two answers are never merged or compared.
- **A second controller is asked in one case, one attempt runs at a time, and there are never more than two.**
  Where the first attempt ends with a call to its controller not answered (`DirectoryFailureKind.DidNotAnswer`),
  a second attempt is made in what is left of the read's bound, and its result is the read's. Slowness and
  silence are not evidence: a first attempt still running when the caller's time is up ends the read as the
  caller's cancel - one failed read, charged once - and nothing else is asked or rediscovered, then or at the next
  read. (The third round's timer-started second attempt and its held answer were withdrawn in the fourth: see
  "The third review's repair".)
- **Did not answer** is read only from the failure's structure by `Services/DirectoryFailure.cs` - exception
  types through the inner-exception chain and through PowerShell's error records, and the error record's
  category - never from words in a message:
  - `Microsoft.ActiveDirectory.Management.ADServerDownException` (by full type name, through base types);
  - `System.TimeoutException`;
  - `System.ServiceModel.CommunicationException` and types derived from it (by name), except
    `System.ServiceModel.FaultException`;
  - an error record of category `ConnectionError`.
- **An answer wins.** A failure that carries a mark only a server's answer carries is an answer, whatever else
  it carries and whichever is outermost: `Microsoft.ActiveDirectory.Management.ADIdentityNotFoundException`,
  `System.ServiceModel.FaultException`, an error record of category `ObjectNotFound` or `PermissionDenied`. So
  "no such account" wrapped in, or wrapping, a timeout is one failed read and no second controller. A failure
  made of nothing but the app's own `DirectoryUnavailableException` is an answer too: the read raises it over
  what a command returned (no account, no groups, an unreadable `Enabled`, no crossRef for the NetBIOS domain).
- **Everything else is not recognised** (`DirectoryFailureKind.Unrecognised`). It is not evidence that a server
  is down, so nothing is asked of another server for it: it is taken as the controller's answer, and said as
  that (section 6), with the exception type and category that name the shape to add. An error that crossed the
  command seam as words alone is of this kind; every command of the read passes `-ErrorAction Stop`, so in
  production a cmdlet's failure is thrown with its structure.
- A failure of the session itself - the runspace cannot be opened (`DirectorySessionException`, thrown by
  `PowerShellDirectoryCommands`, with the cause's own words) or the session does not have the command
  (`CommandNotFoundException`) - is said as that, is no controller's failure, and ends the read: neither another
  controller nor the domain's own name is tried, since each would need the same session. It is checked before
  the answer marks, because PowerShell files a command it does not have under `ObjectNotFound` too.
- A locator that names no controller is no evidence about any controller. The step is then asked by the domain's
  own name, where Windows picks the controller, with a warning, and that step's failure is the read's. In a
  second attempt this is done only for a domain known to be another than that of the controller gone round - the
  locator said which domain that controller is of, or it was located for a named domain - because by the same
  domain's name Windows could pick that controller again.

### 3. The second attempt, and rediscovery

- The second attempt first replaces the controller that did not answer, once, before any other step: the
  locator is asked again for the same request through `ForcedRediscoveryLimit.Rediscover`, the read's only call
  that can force. A locator that names that controller again, or none, ends the attempt with no other controller
  asked. (An attempt ends as not answered only while asking a controller the locator named, so there is no other
  case.)
- Every later step of the second attempt that needs a controller for the same request uses the replacement; a
  step for another request asks the locator as a first attempt does, never forced, and a locator that names the
  controller gone round ends the attempt. A domain whose controller has answered is not rediscovered.
- `ForcedRediscoveryLimit` (one per directory, so one per process: the directory is a singleton):
  - forces (`-ForceDiscover`) when no forced discovery of the domain has named a controller within
    `RediscoveryWindow` (60 seconds, a read's whole bound) and none is under way;
  - a caller that comes while one is under way waits for it, inside its own time, and is handed what it named.
    It asks the locator nothing meanwhile: asked unforced before the discovery ends it would be handed the
    controller that is being replaced;
  - inside the window of one that named a controller, the locator is asked without forcing;
  - a forced discovery that named no controller, or whose command was stopped by its caller giving it up,
    starts no window: the next caller forces its own. One its caller gave up is under way until its command has
    returned, since a command asked to stop may still complete and replace what Windows remembers; if it then
    names a controller it starts the window and is handed to whoever waited. So two forced discoveries of a
    domain never fall inside one window. A discovery command that never returns costs each read that waits for
    it its second controller, inside that read's own time - the read is then as it was before this work.
- A caller waits for a discovery under way never past the window from when it began: one under way for the whole
  window is waited for by no one, no other is begun while it is, and the caller is handed no controller
  (`Rediscovery.Stalled`) - one failed read, as before this work - until its command returns.
- The domain is counted under the name the locator gave for the controller's domain; where it gave none, under
  the domain the locator was asked for (the host's own being the empty name). So a discovery for one domain is
  never handed to a read of another. The cost, where the locator names no domain, is that the host's own domain
  asked as such and asked by its name have a window each.

### 4. Time, and who knows when it is up

- The caller's token bounds the whole read and both attempts: worst case 60 seconds, unchanged. Nothing in the
  read ends the first attempt sooner, and nothing is started on a timer.
- A cancelled read ends as the caller's cancel. `CircuitMembershipRevalidator` treats its own bound as it did
  before this work: a timed-out check is one failed read, falls back or fails, and says how far its read got.
- Each attempt runs on a worker of its own, in a session of its own that its worker closes when its command
  returns, under a token of its own linked to the caller's.
- Each new session imports the ActiveDirectory module. The module is told not to mount its `AD:` drive
  (`ADPS_LoadDefaultDrive=0`, set by `PowerShellDirectoryCommands.SessionState`), because mounting it contacts
  the controller the locator remembers. The variable is the process's, so it holds for every session the app
  opens from then on. Nothing in the app uses the drive: the only use in the repository is
  `tools/Discover-GroupMembershipDelegation.ps1`, a hand-run script in a process of its own.

### 5. When the read ends

- With a result, a failure or the caller's cancel, whichever attempt is still running is asked to stop and is
  not waited for: a directory command that has been asked to stop is not known to return.
- From that moment an attempt writes nothing. Every write an attempt makes - an ask in the report, how an ask
  ended, the route mapping, a log line - goes through the read's gate (`Read` in
  `OperatorMembershipDirectory`), which is closed, under one lock, before the route is forgotten and before the
  attempts are asked to stop, and which also refuses an attempt whose own token is cancelled. So an answer a
  command returns after the read has ended reaches nothing; and before it gets that far the command's answer is
  already refused by the shared `InvokeCancellable`, which looks at the token after the command.
- The route mapping a read has once had stands for both its attempts, whatever another read's failure does to
  the shared mapping meanwhile.

### 6. What is said

- One vocabulary for a failed read and for a check whose time ran out, built by `MembershipReadReport.Describe`:
  `Asked: <host> for the route to the account's domain, which answered; <host> for the account, which did not
  answer; ...`. States: `which answered`, `which answered with a failure`, `whose failure is taken as its
  answer`, `which did not answer`, `which had not answered yet`. Where no controller could be named: `the
  domain's own name, where Windows picks the domain controller, for ...`. Nothing asked: `No domain controller
  had been asked.`
- Each attempt's own account in full:
  `<host> answered: <the failure>`;
  `<host> did not answer: <the failure>`;
  `<host> failed in a way that is not recognised as a domain controller not answering (<type>, <category>), so
  the failure is taken as its answer: <the failure>`;
  `The locator, told to discover again for <domain>, named <host> once more, so no second domain controller was
  asked.` (or `asked again for <domain> without discarding what it remembers`, or `The discovery another read
  had under way for <domain> named ...`; or `named no domain controller (<why>)`);
  `The locator, asked for a domain controller of <domain>, named <host>, which had not answered, so it was not
  asked a second time.`;
  `The locator named no domain controller of <domain> (<why>), and <domain> is not known to be another domain
  than that of <host>, which had not answered: its own name, where Windows could pick the same domain
  controller, was not asked.`;
  `The directory session could not be used: <the failure>`;
  `No domain controller of <domain> could be located: <why>. Asked by the domain's own name, where Windows picks
  the domain controller, the read failed: <the failure>`;
  `A forced discovery of a domain controller for <domain> had been under way for more than 60 seconds without
  ending, so it was not waited for, no other was begun, and no second domain controller was asked.`
- A timed-out check: `The directory did not answer within 60 seconds. ` followed by the report's line.
- The read's log lines carry the controller and the kind of failure only - the type of the exception and the
  category of its error record - never the command's message, which for "not found" names the account. The full
  text goes where a failed read's text went before the first slice: the re-check's own warning and the audit
  line.

### 7. Slots

- A read holds one of the four slots from its admission until the read and every attempt it started have really
  ended; there are never more than two workers to a slot. A command that never returns keeps its slot until the
  app pool is recycled. The limit is not changed.
- A read that has to wait for a slot says so in its report from the moment it waits (`MembershipReadReport.
  Waiting`), in words made when they are read: `No domain controller had been asked, because the read was still
  waiting for one of the 4 membership-read slots: 4 were held by earlier reads, the oldest for <n> seconds.` So
  a check whose time runs out during the wait says that, whichever of its two timers fires first. A read given
  up while it waits logs one warning with the same words.

### 8. The route lookups (first slice, unchanged)

`ResolveDomainServer` takes the caller's token and an optional server and runs both commands through the
stoppable overload. Running a command under a token, and having a cancel stop the running command, are shared
pieces (`DirectoryCommandInvocation`). `SectionAccessGroupDirectory.FindGroupsByName` takes the token; its server
choice is unchanged, and its failure ends no session.

## Facts taken from Microsoft's documentation

Nothing here was probed on this host. Each fact the work rests on is quoted with its source.

- **What forcing a rediscovery does, and when it is meant to be used.**
  `Get-ADDomainController`, `-ForceDiscover`: "Indicates that the cmdlet to clears any cached domain controller
  information and perform a new discovery. If this parameter is not specified the cmdlet may return cached domain
  controller information." `-Discover`: "To get a domain controller by using the discovery mechanism of
  DCLocator, use the Discover parameter."
  <https://learn.microsoft.com/en-us/powershell/module/activedirectory/get-addomaincontroller>
  `DsGetDcName`, `DS_FORCE_REDISCOVERY`: "This flag should not be used under normal conditions, as using the
  cached domain controller information has better performance characteristics and helps to ensure that the same
  domain controller is used consistently by all applications. This flag should be used only after the
  application determines that the domain controller returned by DsGetDcName (when called without this flag) is
  not accessible." Remarks: "The DsGetDcName function is sent to the Netlogon service on the remote computer
  specified by ComputerName. If ComputerName is NULL, the function is processed on the local computer." and
  "By default, this function does not ensure that the returned domain controller is currently available.
  Instead, the caller should attempt to use the returned domain controller. If the domain controller is not
  available, the caller should call the DsGetDcName function again, specifying the DS_FORCE_REDISCOVERY flag."
  <https://learn.microsoft.com/en-us/windows/win32/api/dsgetdc/nf-dsgetdc-dsgetdcnamew>
  So: forcing is for a controller found not accessible, and what it replaces is shared by "all applications" on
  the computer. A call that fails to be answered is the app's reading of "not accessible"; silence is not.
- **How long a discovery can take.** Same page, Response Time: "DsGetDcName makes network calls and can take
  from a few seconds up to one minute, depending on network traffic, topology, DC load, and so on." This is why
  the second controller is sought at half the bound and not later.
- **How long the directory web service may hold a request.** ADWS configuration, `OperationTimeout`, default
  "2 minutes": "Specifies the timeout limit for any ADWS service-based query request." That is longer than the
  re-check's 60 seconds, so a controller can stay silent for the whole of a read. The same page: "If the ADWS
  service on a Windows Server 2008 R2 server is stopped or disabled, client applications, such as the Active
  Directory module for Windows PowerShell ... will not be able to access or manage any directory service
  instances that are running on this server."
  <https://learn.microsoft.com/en-us/previous-versions/windows/it-pro/windows-server-2008-r2-and-2008/dd391908(v=ws.10)>
- **Importing the module contacts a controller, and how that is turned off.** The Active Directory PowerShell
  team: "during the import-module phase, the AD provider tries to mount a new drive with the name 'AD' targeting
  a Domain Controller (DC). It locates the DC by using the DsGetDcName APIs implemented by the Netlogon
  service." and "If for some reason, you want to disable the loading of the default drive, then all you have to
  do is set the value of the environment variable 'ADPS_LoadDefaultDrive' to '0'. ... Now when you import the AD
  module, the default drive will not be loaded."
  <https://learn.microsoft.com/en-us/archive/blogs/adpowershell/disable-loading-the-default-drive-ad-during-import-module>
  This is an archived team blog, not reference documentation; Microsoft publishes no reference page for the
  variable. The same fact is recorded in this repository (`ADDirectorySearchServiceTests`: "the module's import
  connects to a domain controller for its AD: drive").
- **The communication failures.** WCF, expected exceptions: "Expected exceptions from communication methods on a
  WCF client include TimeoutException, CommunicationException, and any derived class of CommunicationException.
  These indicate a problem during communication".
  <https://learn.microsoft.com/en-us/dotnet/framework/wcf/samples/expected-exceptions>
  `EndpointNotFoundException`: "The exception that is thrown when a remote endpoint could not be found or
  reached." <https://learn.microsoft.com/en-us/dotnet/api/system.servicemodel.endpointnotfoundexception>
  `FaultException`: "Represents a SOAP fault." and "Because FaultException extends CommunicationException" -
  a fault is the server's answer, which is why it is not read as "did not answer" and is an answer mark.
  <https://learn.microsoft.com/en-us/dotnet/api/system.servicemodel.faultexception>
  `CommunicationException` (fetched 2026-12-01): "Represents a communication error in either the service or client
  application." Its derived types include `ProtocolException`, `ServerTooBusyException`, `MessageSecurityException`
  and `CommunicationObjectAbortedException` as well as `EndpointNotFoundException`.
  <https://learn.microsoft.com/en-us/dotnet/api/system.servicemodel.communicationexception>
  `ProtocolException`: "The exception seen on the client that is thrown when communication with the remote party
  is impossible due to mismatched data transfer protocols." and "can be caused by incompatible bindings between
  endpoints, the use of an incorrect remote endpoint address, or similar incorrect configuration."
  <https://learn.microsoft.com/en-us/dotnet/api/system.servicemodel.protocolexception>
  So the family as a whole is not evidence of no reply, and since the fifth round only `EndpointNotFoundException`
  of it is read as "did not answer".
  `SocketException`: "The exception that is thrown when a socket error occurs." and "is thrown by the Socket and
  Dns classes when an error occurs with the network."
  <https://learn.microsoft.com/en-us/dotnet/api/system.net.sockets.socketexception>
  `SocketError`: `ConnectionRefused` "The remote host is actively refusing a connection."; `ConnectionReset` "The
  connection was reset by the remote peer."; `TimedOut` "The connection attempt timed out, or the connected host
  has failed to respond."; `HostDown` "The operation failed because the remote host is down."; `HostUnreachable`
  "There is no network route to the specified host."; `NetworkUnreachable` "No route to the remote host exists.";
  `HostNotFound` "No such host is known." - the seven read as "did not answer". Others, such as
  `NoBufferSpaceAvailable` or `ConnectionAborted` ("aborted by .NET or the underlying socket provider"), are this
  host's own and are not.
  <https://learn.microsoft.com/en-us/dotnet/api/system.net.sockets.socketerror>
- **The error categories.** `ErrorCategory`, fetched 2026-12-01: `ConnectionError` = 27, "The operation depends
  on a network connection that cannot be established or maintained."; `ObjectNotFound` = 13, "Object can not be
  found (file, directory, computer, system resource, etc.)"; `PermissionDenied` = 18, "Operation not permitted."
  `ResourceUnavailable` and `OperationTimeout` have no description on the page and are not relied on.
  <https://learn.microsoft.com/en-us/dotnet/api/system.management.automation.errorcategory>
  `ObjectNotFound` can be said of a computer as well as of an account. Read as an answer, the worst it can do is
  keep a second controller from being asked: one failed read, as before this work.
- **What the documentation does not settle.** Microsoft publishes no reference for the ActiveDirectory module's
  exception types. `ADServerDownException` is evidenced by this repository instead:
  `ExchangeAdminWeb.Tests/AdManagementExceptionDoubles.cs` ("verified against the live assembly, it derives
  directly from System.Exception") and `Comms10kReplaceWriter`, which already matches the module's types by full
  name for the same reason. `ADIdentityNotFoundException` under the `ObjectNotFound` category is recorded in
  `ExchangeAdminWeb.Tests/ExchangeWriteHarness.cs` and named in `Comms10kReplaceWriterTests`. That the module
  raises `ADServerDownException` for an unreachable server - its message is "Unable to contact the server. This
  may be because this server does not exist, it is currently down, or it does not have the Active Directory Web
  Services running." - under which category, and that the module's client is a WCF one, are not documented. The
  cautious behaviour is built: anything not recognised is not asked of another controller, and is said as not
  recognised. All are dev checks.

## The first review's repairs (D1-D6, merged at `3d1b5c02`)

One blind review of `b312c95e` found no CRITICAL, no HIGH and no fail-open path except the narrow one in D1.

- **D1** - a second controller only when the first did not answer: section 2.
- **D2** - forced rediscovery bounded and said: section 3; README.
- **D3** - the second attempt has time: the drive switch (section 4). The other half of D3 as it was built -
  the first attempt given 30 seconds and then abandoned - was what the brief asked for and was wrong; the second
  review found it, and E1 replaces it.
- **D4** - one vocabulary: section 6.
- **D5** - no more of the operator in the log: section 6.
- **D6** - the remark that a cancelled read "caches nothing" corrected; `StandInDomain` gained a second domain,
  a controller that does not answer as distinct from one that answers with a failure, a command that never
  returns, and a scripted locator; time is `D7Clock`. The wiring test stays as it is: the app's container is
  built only inside `Program`, whose registrations run with the rest of start-up, so it cannot be resolved
  without starting the app; the test says so.

## The second review's repairs (this round)

One blind review of `3d1b5c02`: no CRITICAL, no HIGH; the slot's acquire and release balance on every path. Its
two MEDIUM findings both come from the abandonment in D3.

- **E1** - at 30 seconds a second controller is asked as well; the first is never abandoned before the read's
  bound, and its answer stands: sections 2, 4 and 5. Real as described. `GiveUp` returned "did not answer" for a
  first attempt that was only slow and nothing read its worker's result afterwards. So a slow first controller's
  true answer ("no such account", disabled, removed from a group) was thrown away for a second controller that
  might not have heard yet; and a read of 30 to 60 seconds against the only reachable controller failed where it
  used to succeed.
- **E2** - one forced rediscovery per window is shared by the reads that need it: section 3. Real as described,
  all four parts: reads inside the window asked unforced before the forced discovery had ended; a failed or
  cancelled discovery used up the window; another read's `Forget` made a second attempt skip the rediscovery
  (the second attempt now replaces what the first was asking before anything else, and the read keeps the route
  it has once had); and the key counted the host's domain twice where the locator gave no `Domain`.
- **E3** - the classifier is cautious when a failure carries both marks: section 2, "An answer wins".
- **E4** - texts say what is known: section 6. The 30 seconds are said of the read, with what the first attempt
  was doing and what had answered; the domain's own name is named where it was what was being asked; a failure
  of no recognised kind is said as that; a domain located for the first time in a second attempt is not said to
  have been "asked again", and its own name is refused only where Windows could pick the controller gone round;
  README says the limit is the session re-check's.
- **E5** - slots that are never returned are said: section 7.
- **E6** - tests: an attempt that outlives its read and then returns an answer, at each stage; the drive-switch
  test no longer compares a constant with a literal - it sets the variable to what a process might have started
  with and reads it back by the name the module documents.

Not in this round: moving Conference Rooms, AD Attribute Editor and DHCP Authorization onto
`DomainControllerLocator`.

Guard proofs, each made by hand and undone, each seen to fail the tests named for it: the first attempt
abandoned at 30 seconds; the second's answer returned while the first runs; a later answer of the first ignored
where the second holds one; the second attempt never started beside the first; the re-check not taking a held
answer at its bound; a held answer not dropped when the first answers; a silent read by the domain's own name
asked by that name a second time; an attempt writing the report after its read closed; a failed forced discovery
using up the window; a read asking unforced while a discovery is under way; a discovery given up by its caller
no longer counted as under way; a mixed failure read as "did not answer"; the drive switch not set, or set under
another name. An attempt's token not linked to the caller's fails nothing on its own: the read's end cancels
every attempt as well, and the caller's cancel always ends the read. Without both, every token test fails.

The re-check test whose bound is real time (`AFirstControllerThatStaysSilent_TheCheckIsAnswered...`, 8 seconds)
stays on real time: the re-check's bound is not on its clock, and putting it there would move every re-check
test's bound.

## The third review's repair (fourth round)

One blind review of the third round's merge found a HIGH: at 30 seconds a second attempt started on the timer
alone, with no evidence the first controller was down, and forced a rediscovery, which replaces the controller
Windows remembers for the whole server; from then on every re-check asked the second controller, and one that had
not yet heard of a deletion, a disable or a group removal answered "member" with nothing charged, for as long as
replication took. And at the bound the second's held "member" was taken as the read's answer while the first,
which would have said "no such account", was still working. Real as described: a removed operator could stay
signed in.

The repair is the owner's original request and nothing more: a second controller only on positive evidence that
a call to the first failed to be answered. Removed: the timer (`SecondControllerAfter`), the held answer
(`MembershipReadReport.Hold` / `HeldAnswer` / `DropHeldAnswer`), the report's remarks that existed only to say
what the timer did, the re-check's `AtTheBound` / `FromHeldAnswer`, and the texts and README sentences for them.
`MembershipAskState.TakenAsAnswer` is kept: it is the ask state of a failure of no recognised kind, not of the
held answer. One attempt at a time; the first has the whole bound.

From the review's LOW list: a discovery is counted under the domain it was asked for where the locator names none
(section 3); an under-way discovery older than the window is waited for by no one (section 3); a first controller
that answered the read's first call and then failed to answer its second is gone round like any other, and README
says what a failover relies on.

Guard proofs, each made by hand and undone, each seen to fail the tests named for it: a second attempt started on
a 30-second timer (the slow and silent tests); a second attempt after a controller's answer (the
answer-is-believed tests and the rediscovery theory); a forced discovery after silence to the bound (the silence
tests, the rediscovery theory, the re-check's silent test); the second attempt's answer waited for past the
caller's cancel (the outliving and cancel tests); the old key (the two discovery-key tests); an under-way
discovery waited for without the window (the stalled-discovery theory).

## The fourth review's repairs (fifth round)

One cross-family review of the fourth round's merge (`bd4ef281`): the rule holds - a second controller only after
a call to the first failed to be answered - and five findings remain, none declined. The owner's request stands as
made: a second controller's answer after a real failure of the first is accepted, replication lag and all; keeping
the first controller's revocation bound past its outage is not built.

- **G1** - evidence of revocation in hand is never discarded. Real as described: the lookup by SID returned
  `Enabled` and only its distinguished name was used, so a controller that said "disabled" and then lost the
  connection for the group read was gone round, and a second that had not heard answered enabled and a member. The
  lookup now asks for `Enabled` by name (the reference page lists no default set in words, so nothing rests on
  one), and a lookup that says disabled is the read's answer at once: no group read, no second controller. The
  route lookups say nothing about the operator, and an account read that refuses is already an answer, so this is
  the only partial refusal a first controller can give before failing.
- **G2** - one physical domain, one forced discovery per window. Real as described: the key was
  `Domain ?? Request ?? ""`, so where the locator gave no `Domain` the host's own domain (empty key) and the
  account's domain by name were counted apart, and the one-domain test required two forces. Sharing a discovery
  under way is still decided by the exact key, so the two-domain isolation stands; the window is counted more
  widely: a refresh under the empty key refuses a force of every domain inside its window, and one under any name
  refuses a force under the empty key. Not covered: two such discoveries begun at the same moment, before either
  has ended, are each made (the isolation test requires it); README says so.
- **G3** - a check settled as failed does not later publish its answer. Real as described:
  `ReadDirectoryAsync` ran `Record(userSid, membership, started)` with no look at whether the bound had settled
  the check, and the settle (`FallBackOrFail`) returned early, unsettled, where there was nothing to fall back to.
  The answer is now published and the check settled on it under the one lock a timeout settles under
  (`Publish`), and a timeout settles the check in every case. Tests: the group read held past the bound (a late
  "member" and a late "no such account" change nothing) and a directory answer delivered after the bound settled a
  check with no prior answer (nothing recorded; the next page request reads).
- **G4** - elapsed time, not the wall clock. Real as described: the age of a discovery under way and the window
  were `clock.GetUtcNow()` differences. Both are now `GetTimestamp()` / `GetElapsedTime()`. The test clock
  (`D7Clock`) gained elapsed timestamps and a wall-clock step that moves neither them nor its timers; its
  Defender users read neither.
- **G5** - the classifier, from the review's table. Real as described: every `CommunicationException` that was not
  a fault read as "did not answer", `ProtocolException` - raised over a reply that was received - included. "Did not
  answer" is now `ADServerDownException`, `TimeoutException`, `EndpointNotFoundException`, a `SocketException` of
  seven remote-host errors, and the `ConnectionError` category (see "Facts taken from Microsoft's documentation");
  the rest of the family is unrecognised: one failed read, no second controller. An answer mark still decides.
- **G6** - what is said. Real as described: a read that waited for another read's discovery to its limit was told
  the discovery "was not waited for". It now reads "had reached its 60-second limit without ending, no other was
  begun, and no second domain controller was available", true for a caller that waited and one that came after.
  README drops "as it always did" for a controller that hangs (the version before could take a held answer at the
  bound and charge nothing), says a first call that answers "disabled" is the lookup's result, and says how a
  domain not known by name is counted for the rediscovery limit.

Guard proofs, each made by hand with the Edit tool and undone, each seen to fail the tests named for it: the
disabled lookup's early return disabled (the read-level and re-check-level disabled tests); the window counted by
exact name only (the two-key limit theory, the one-domain test); the publish not checking the settled state (the
late-answer test with no prior answer); the window and age on the wall clock (both clock-correction tests); the
whole `CommunicationException` family read as "did not answer" again (the four new unrecognised shapes); the old
stalled text (the waited-to-the-limit test). The held-group-read theory passes under every single one of these: the
directory discards a late answer three ways (the command's post-cancel check, the read's wait on the caller's
token, an attempt's cancel turning its failure into a cancel). With all three removed and the publish check and the
settle-once check removed as well, both cases fail; with the three removed and those two kept, both pass.

## The fifth review's repairs (sixth round)

One cross-family review of the fifth round's merge (`91343c79`), four findings, none declined.

- **H1** (the review's finding 2) - an answer anywhere in a failure wins. Real as described: the walker of what a
  failure carries followed `InnerException` only, which of an `AggregateException` is its first child, so a refusal
  in a later child was missed and a reset connection beside it read as "did not answer". The walker now visits every
  child of an aggregate; nothing else it walks carries more than one exception (an error record carries one). The
  precedence is unchanged. `DirectoryCredentialRejection` keeps its own walk: it does not visit error records, and
  sharing this walker would change what it decides. Tests: the mixed failure in both child orders at the classifier
  and at the read (one session, nothing forced, the second controller never asked).
- **H2** (finding 1) - one decision, under the lock, about a check at its bound. Real as described: the publisher
  checked only that the check was not yet settled, so an answer that took the lock after the 60-second wait had
  expired but before the timeout's settlement recorded the membership, and the timeout returned it uncharged. The
  check's start is now taken on the monotonic clock; the publication decides under the lock whether the answer came
  inside the check's time, and one that did not is not recorded: the check is a failed read, settled and charged
  once. The normal return is the publication's decision, not a second comparison. Test: the deadline passes with
  both the publication and the timeout's settlement pending, each order of taking the lock held by a test hook.
- **H3** (finding 3) - a forced discovery is counted under the domain it turned out to be for. Real as described:
  the window was recorded under the request's key, so a discovery under the empty name whose answer said
  `corp.test` still refused, for 60 seconds, a forced discovery of every other domain. A discovery that names a
  controller is now recorded under the domain its answer gives, and under the name it was asked by where that is a
  name; one under the empty name whose answer gives its domain teaches the limit the host's own domain, and later
  callers under the empty name are counted (and share a discovery under way) as that domain's. The all-domain
  restriction stays only while the host's domain is not known by name. README's "at most once in 60 seconds for a
  domain" keeps its one remaining qualification - overlapping lookups by name and by no name, before the host's
  domain is known - in the same sentence. Tests: the reviewer's case at the limit and at the read, and the empty
  name, once learned, not held back by another domain's open window.
- **H4** (finding 4) - the text says what happened. Real as described: the stalled branch said "no second domain
  controller was available", a claim about the directory, where what was seen is a wait that ran out. It now reads
  "The pending discovery of a domain controller for {domain} did not return within 60 seconds, so this read
  obtained no second domain controller." The test that pinned the old wording pins this one.

Guard proofs, each made with the Edit tool and undone, each seen to fail the tests named: the walker following the
first child only (the answer-second cases at the classifier and at the read); the publication taking any unsettled
answer whatever the time (the answer-first order of the bound test); the window recorded under the request's key
alone (the reviewer's case at the limit and at the read); the empty name not translated once learned (the limit
test's last step); the old stalled text (the waited-to-the-limit test).

## The sixth review's repairs (seventh round)

One cross-family review of the sixth round's merge (`27b72eac`), six findings. Held to four narrow changes.

- **Declined: the review's finding 1** (a second controller's "member" after a real failure of the first should
  not stand unless confirmed). That is the owner's request itself, replication lag included, and README's limits
  say so. The behaviour and the test that expects the second controller's answer stay.
- **Finding 3** - a timely answer is not lost to the lock. The answer's arrival is taken on the monotonic clock as
  the read returns, before the lock, and the one decision under the lock is made against it: an answer that came in
  time is the check's result on either path, a denial included; one that came after the bound is never recorded.
  Tests (with finding 5's demands): a "disabled" just inside the bound, its publication held past it, in each
  order of taking the lock; a "member" after the bound, with a membership distinguishable from the recorded one,
  records nothing. Both paths are gated, every gate fails the test on expiry, and both are seen to finish before
  the assertions (test seams: `AfterSettling`, `RecordedMembershipFor`).
- **Finding 2** - the branches of an aggregate are judged apart. An answer mark anywhere still decides; otherwise
  "did not answer" only where every child of an aggregate, judged by itself, is; a chain of wrappers is one branch.
  Tests: the protocol-reply-plus-reset aggregate in both orders, at the classifier and at the read (one session,
  nothing forced, the second controller never asked).
- **Finding 4** - a discovery under way is handed to a waiter that asked by name only when the answer's domain, if
  it names one, is the waiter's; otherwise the waiter has no second controller from it. Test: the reviewer's case.
- **Finding 6** - README: the window starts when a forced discovery returns a controller, and the all-domain
  counting holds only until the server's own domain is known.

Guard proofs, each made with the Edit tool and undone, each seen to fail the tests named: the decision taken at
lock time (both orders of the disabled test); the deadline dropped (both orders of the late-answer test); the old
any-child "did not answer" (both orders at the classifier and at the read); the shared answer handed over
whatever its domain (the reviewer's case at the limit).

## Callers of the shared pieces to move later (not edited here)

- `Services/ConferenceRoomService.cs`, `LocateDomainController`; its private `ExceptionsCarriedBy` is the same
  walk as `DirectoryFailure.ExceptionsCarriedBy`.
- `Services/ADAttributeEditorService.cs`, `DiscoverWritableDomainController` (inside `PinDomainController`).
- `Services/DhcpAuthorizationService.cs`, `DiscoverDomainController`: the same discovery with a credential and
  no domain named, and a fall-back to listing the domain's controllers.

Each runs the discovery on a PowerShell session of its own, so moving them means either running it through the
command seam or taking `DomainControllerLocator.DiscoveryParameters` and the host-name reading onto their
session. Conference Rooms forces a rediscovery of its own, outside the limit; when it moves it should share one
`ForcedRediscoveryLimit` with the membership read. Until then README says the limit is the session re-check's.

## Tests (fakes only; no directory is contacted)

- `ExchangeAdminWeb.Tests/StandInDomain.cs`: the stand-in forest. A controller can be slow: it holds a command
  until the test lets it go, whatever its session is told, and then answers.
- `MembershipReadSecondControllerTests.cs`: the read's own rules, the report, the locator, the limit.
- `DirectoryFailureTests.cs`: how a failure is read, a failure that carries both marks, and the session's part.
- `PageRequestRevalidationTests.cs`, section "a read asks a second domain controller before it fails": the
  re-check over the real read - what is counted, what ends a session, what the audit line says, a silent or slow
  controller rediscovering nothing.
- `OperatorMembershipDirectoryTests.cs`: the read over a domain of one controller.
- `SectionAccessGroupDirectoryTests.cs` (Cancellation): the group lookup.

Time in the read is `D7Clock`, moved by the test. The re-check's own bound is real time in its harness, so the
tests that need it use a bound of a few seconds.

## What tests cannot prove (dev check)

1. `Get-ADDomainController -Discover -Service ADWS` answers under the app pool identity, with and without
   `-DomainName`, and its `HostName` is accepted as `-Server` by `Get-ADRootDSE`, `Get-ADObject` and
   `Get-ADUser`.
2. Its answer carries a `Domain` property naming the controller's domain. Without it the app asks the locator a
   second time for the account's domain (never forced), counts every domain as one for the rediscovery limit,
   and in a second attempt does not ask a domain's own name.
3. A read against a controller that cannot be contacted fails as `ADServerDownException` (or carries an
   `EndpointNotFoundException`, a `SocketException` of one of the seven errors above, a `TimeoutException`, or the
   `ConnectionError` category), and does not also carry
   the `ObjectNotFound` or `PermissionDenied` category. If it fails in a shape the app does not recognise, or
   one read as an answer, the second controller is not asked and the read is one failed read; the audit line
   then reads `failed in a way that is not recognised as a domain controller not answering (<type>, <category>)`
   or `answered: ...`, and names the shape to add.
4. `-ForceDiscover` names a different controller when the first is down or silent.
5. With `ADPS_LoadDefaultDrive=0` a new session's first command does not wait on the remembered controller.
6. A hung directory command asked to stop: whether it returns. The read does not depend on it; a command that
   never returns keeps one of the four slots, and the log says so once all four are held.
7. A controller that still answers the locator while its directory web service fails every read can be named
   again; then no second controller is asked.
8. A controller that hangs without failing: the check takes its full 60 seconds and is one failed read; no
   forced discovery is logged, and the next check asks the same controller.
