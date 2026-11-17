# Session re-check: a membership read asks a second domain controller when the first does not answer

Status: Implemented
Owner: Michael
Last verified against code: the branch `fix/session-recheck-dc-retry-2` at its hand-back, master merged / 2026-11-17
Evidence: `Services/OperatorMembershipDirectory.cs`, `Services/DirectoryFailure.cs`,
`Services/DomainControllerLocator.cs`, `Services/PowerShellDirectoryCommands.cs`,
`Services/SectionAccessGroupDirectory.cs`, `Authorization/CircuitMembershipRevalidator.cs`.
Authority: subordinate to `docs/ProjectConstitution.md` and `AGENTS.md`. Approval: owner ruling 2026-11-13,
"go" (`.agents/decisions.md`, "session re-check retries another domain controller"). The first slice merged at
`b312c95e`; this record now also covers the repairs its review asked for ("The review's repairs", below).

## Exec summary

**What happened before this work.** Every few minutes, and before each page, the app asks Active Directory
whether an operator is still in the groups their access comes from. It asked the domain by name and let Windows
pick the domain controller. If that controller was down for maintenance but Windows still handed it out, the read
failed. The app did not try another controller. Two failed reads in a row end the operator's session, although
dozens of other controllers are up.

**What this does.** Before each read the app asks Windows for a domain controller and asks that controller by
name. If it does not answer - it cannot be contacted, the connection fails, or 30 seconds pass - the app asks a
different controller, at once, one time. Only if that one does not answer either does the read count as one
failed read. A controller that does answer is believed, whatever it says: "no such account" is a failed read, as
it always was, and is never taken to a second controller that might not have heard of the deletion yet. The rule
that two failed reads in a row end a session, the re-check interval and what ends a session all stay exactly as
they are. The app never names a controller: it asks Windows to find one.

**What you get.** A controller being rebooted, or one that hangs, no longer signs operators out. The log names
each controller and the kind of failure. When a session is ended for failed reads, its audit line says which
controllers were asked, for what, and which answered.

**What it costs.** Shared code only, no module changes, no new setting, no new credential or permission. A read
still has the same 60 seconds in total; the first controller gets 30 of them. Telling Windows to find another
controller changes the controller Windows remembers for every program on the server, not just this app. So the
app does it only when a controller did not answer, and at most once a minute for a domain.

**Biggest risk.** The app tells "did not answer" from "answered" by the kind of error the Active Directory
tools raise, and Microsoft does not publish a list of those kinds. An outage the app does not recognise is
treated exactly as before this work - one failed read, no second controller - so the worst case is that the
second controller is not asked when it could have been, never that a session is kept that should have ended. The
dev check has to show a real outage being recognised. The off switch for the whole re-check is unchanged.

**What is not covered.** A directory command that never returns keeps one of the four read slots busy until it
does, as it did before; the read itself no longer waits for it. Two controllers that disagree because a change
has not replicated are not reconciled: the answer of the read that succeeded is used.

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

### 2. When a second controller is asked (D1)

- Only on positive evidence that the first could not be reached or did not answer, read from the failure's
  structure by `Services/DirectoryFailure.cs` - exception types through the inner-exception chain and through
  PowerShell's error records, and the error record's category - never from words in a message:
  - `Microsoft.ActiveDirectory.Management.ADServerDownException` (by full type name, through base types);
  - `System.TimeoutException`;
  - `System.ServiceModel.CommunicationException` and types derived from it (by name), except
    `System.ServiceModel.FaultException`;
  - an error record of category `ConnectionError`;
  - the first attempt running out of its own time (section 4).
- Everything else is the controller's answer, or undecided, and is the read's failure exactly as before the
  first slice: one failed read, no second controller, no rediscovery. That covers "Cannot find an object with
  identity" (a deleted account), no crossRef for the NetBIOS domain, empty `tokenGroups`, an unreadable
  `Enabled`, and any failure the reading does not recognise. It is said as `<controller> answered: ...`.
- Why this matters: a second controller that has not yet heard of a deletion would answer for the deleted
  account, the read would succeed and the failed-read count would start again.
- A failure of the session itself - the runspace cannot be opened (`DirectorySessionException`, thrown by
  `PowerShellDirectoryCommands`, with the cause's own words) or the session does not have the command
  (`CommandNotFoundException`) - is said as that, is no controller's failure, and ends the read: neither another
  controller nor the domain's own name is tried, since each would need the same session.
- A locator that names no controller is no evidence about any controller. The step is then asked by the domain's
  own name, where Windows picks the controller - the read as it was before the first slice - with a warning, and
  that step's failure is the read's. This happens only while no controller has failed to answer: the domain's
  name is never used to go round one that did not, since Windows would pick it again.
- A failure the cmdlet reports without throwing crosses the seam as text only and is therefore undecided. Every
  command of the read passes `-ErrorAction Stop`, so in production a cmdlet's failure is thrown with its
  structure.

### 3. Rediscovery (D2)

- The second attempt asks the locator again only for the domain of the controller that did not answer, once.
  A domain whose controller answered is not rediscovered, and a controller found healthy in the attempt is kept
  (section 1).
- The locator is told to discard what it remembers (`-ForceDiscover`) unless that was done for the same domain
  less than `OperatorMembershipDirectory.RediscoveryWindow` ago by any read of the process
  (`ForcedRediscoveryLimit`). The window is 60 seconds - a read's whole bound, so every read that was under way
  when a controller was replaced ends inside it and is handed the replacement. Inside the window the locator is
  asked without forcing. The domain is counted under the name the locator gave for the controller's domain, or,
  where it gave none, the name it was asked with.
- Either way a locator that names the controller that did not answer, or none, gets no second read.

### 4. Time (D3)

- The caller's token bounds the whole read, as before: worst case 60 seconds, unchanged.
- The first attempt has `FirstAttemptBound`, half of the re-check's bound (30 seconds), on its own. Why half: a
  read that answers takes a second or two and a refused connection fails at once, so a controller silent for
  half the bound is not answering; the second attempt has the same work to do plus a discovery, which
  Microsoft says can take "from a few seconds up to one minute", and gets the other half.
- When the bound runs out the first attempt is asked to stop and is not waited for; whatever controller it was
  asking is counted as not having answered; the second attempt starts at once.
- Each attempt runs on a worker of its own, in a session of its own that its worker closes when its command
  returns. A read holds one of the four slots from its admission until the read and every attempt it started
  have really ended. So a command that never returns holds its read's slot, as it did before, and there are
  never more than two workers to a slot.
- Each new session imports the ActiveDirectory module. The module is told not to mount its `AD:` drive
  (`ADPS_LoadDefaultDrive=0`, set by `PowerShellDirectoryCommands.SessionState`), because mounting it contacts
  the controller the locator remembers - the one a second attempt is getting away from. The variable is the
  process's, so it holds for every session the app opens from then on. Nothing in the app uses the drive: the
  only use in the repository is `tools/Discover-GroupMembershipDelegation.ps1`, a hand-run script in a process
  of its own (`Get-Acl -Path ("AD:\" + ...)`), which an environment variable set inside the app's process does
  not reach. Self-Service Groups used the drive once and no longer does (its own remark says so).

### 5. What is said (D4, D5)

- One vocabulary for a failed read and for a check whose time ran out, built by `MembershipReadReport.Describe`:
  `Asked: <host> for the route to the account's domain, which answered; <host> for the account, which did not
  answer; <host> for the account, which had not answered yet.` Other states: `which answered with a failure`.
  Where no controller could be named: `the domain's own name, where Windows picks the domain controller, for
  ...`. Nothing asked: `No domain controller had been asked.`
- A failed read's text is that line, then each attempt's own account in full:
  `<host> answered: <the failure>`, `<host> did not answer: <the failure>`,
  `<host> had not answered after 30 seconds, the time the first domain controller is given.`,
  `The locator, asked again, named <host> once more, so no second domain controller was asked.`,
  `The directory session could not be used: <the failure>`,
  `No domain controller of <domain> could be located: <why>. Asked by the domain's own name, where Windows picks
  the domain controller, the read failed: <the failure>`.
- A timed-out check: `The directory did not answer within 60 seconds. ` followed by the same line.
- The log lines this work added carry the controller and the kind of failure only - the type of the exception
  and the category of its error record, for example `ADServerDownException` or
  `InvalidOperationException, ObjectNotFound` - never the command's message, which for "not found" names the
  account. The full text goes where a failed read's text went before the first slice: the re-check's own warning
  and the audit line.
- A forced rediscovery is logged at Information, saying that it affects every program on the server.

### 6. The route lookups (first slice, unchanged)

`ResolveDomainServer` takes the caller's token and an optional server and runs both commands through the
stoppable overload. Running a command under a token, and having a cancel stop the running command, are shared
pieces (`DirectoryCommandInvocation`). `SectionAccessGroupDirectory.FindGroupsByName` takes the token; its server
choice is unchanged, and its failure ends no session.

## Facts taken from Microsoft's documentation

Nothing here was probed on this host. Each fact the repairs rest on is quoted with its source.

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
  So: forcing is for a controller found not accessible (D1's rule), and what it replaces is shared by "all
  applications" on the computer (D2's limit).
- **How long a discovery can take.** Same page, Response Time: "DsGetDcName makes network calls and can take
  from a few seconds up to one minute, depending on network traffic, topology, DC load, and so on." This is why
  the second attempt is given half the bound and not less.
- **How long the directory web service may hold a request.** ADWS configuration, `OperationTimeout`, default
  "2 minutes": "Specifies the timeout limit for any ADWS service-based query request." That is longer than the
  re-check's 60 seconds, so a controller can stay silent for the whole of a read: the reason the first attempt
  has a bound of its own. The same page: "If the ADWS service on a Windows Server 2008 R2 server is stopped or
  disabled, client applications, such as the Active Directory module for Windows PowerShell ... will not be able
  to access or manage any directory service instances that are running on this server."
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
  a fault is the server's answer, which is why it is left out.
  <https://learn.microsoft.com/en-us/dotnet/api/system.servicemodel.faultexception>
  `ErrorCategory.ConnectionError`: "The operation depends on a network connection that cannot be established or
  maintained." <https://learn.microsoft.com/en-us/dotnet/api/system.management.automation.errorcategory>
- **What the documentation does not settle.** Microsoft publishes no reference for the ActiveDirectory module's
  exception types. `ADServerDownException` is evidenced by this repository instead:
  `ExchangeAdminWeb.Tests/AdManagementExceptionDoubles.cs` ("verified against the live assembly, it derives
  directly from System.Exception") and `Comms10kReplaceWriter`, which already matches the module's types by full
  name for the same reason. That the module raises it for an unreachable server - its message is "Unable to
  contact the server. This may be because this server does not exist, it is currently down, or it does not have
  the Active Directory Web Services running." - and that the module's client is a WCF one are not documented.
  The cautious behaviour is built: anything not recognised is not retried. Both are dev checks.
  `ErrorCategory.ResourceUnavailable` and `OperationTimeout` have no documented meaning and are not relied on.

## The review's repairs (this round)

One blind review of `b312c95e` found no CRITICAL, no HIGH and no fail-open path except the narrow one in D1.

- **D1** - a second controller only when the first did not answer: sections 2 and 5. Real as described: the
  first slice retried every failed first attempt.
- **D2** - forced rediscovery bounded and said: section 3; README's sentence.
- **D3** - the second attempt has time: section 4 (the drive switch; the first attempt's bound; the abandoned
  attempt is not waited for).
- **D4** - one vocabulary: section 5. The first slice counted only the controllers that failed in one text and
  listed every controller in the other.
- **D5** - no more of the operator in the log: section 5.
- **D6** - the remark that a cancelled read "caches nothing" was untrue: a route read to its end before the
  cancel is kept, and the class remark now says so. `StandInDomain` gained a second domain, a controller that
  does not answer as distinct from one that answers with a failure, a command that never returns, and a
  scripted locator; time is `D7Clock`, the stand-in clock the Defender tests already had. The wiring test stays
  as it is: the app's container is built only inside `Program`, whose registrations run with the rest of
  start-up, so it cannot be resolved without starting the app; the test says so.

Not in this round: moving Conference Rooms, AD Attribute Editor and DHCP Authorization onto
`DomainControllerLocator`.

## Callers of the shared pieces to move later (not edited here)

- `Services/ConferenceRoomService.cs`, `LocateDomainController`; its private `ExceptionsCarriedBy` is the same
  walk as `DirectoryFailure.ExceptionsCarriedBy`.
- `Services/ADAttributeEditorService.cs`, `DiscoverWritableDomainController` (inside `PinDomainController`).
- `Services/DhcpAuthorizationService.cs`, `DiscoverDomainController`: the same discovery with a credential and
  no domain named, and a fall-back to listing the domain's controllers.

Each runs the discovery on a PowerShell session of its own, so moving them means either running it through the
command seam or taking `DomainControllerLocator.DiscoveryParameters` and the host-name reading onto their
session. Conference Rooms forces a rediscovery of its own; when it moves it should share one
`ForcedRediscoveryLimit` with the membership read.

## Tests (fakes only; no directory is contacted)

- `ExchangeAdminWeb.Tests/StandInDomain.cs`: the stand-in forest.
- `MembershipReadSecondControllerTests.cs`: the read's own rules, the report, the locator, the limit.
- `DirectoryFailureTests.cs`: how a failure is read, and the session's part.
- `PageRequestRevalidationTests.cs`, section "a read asks a second domain controller before it fails": the
  re-check over the real read - what is counted, what ends a session, what the audit line says.
- `OperatorMembershipDirectoryTests.cs`: the read over a domain of one controller.
- `SectionAccessGroupDirectoryTests.cs` (Cancellation): the group lookup.

Each rule's tests were seen to fail with the rule taken out of the code, the change made and undone by hand: a
"not found" answer taken to a second controller; a forced rediscovery inside the window; two in one attempt; a
healthy route controller drawn again; a first attempt given the whole bound; the abandoned attempt waited for; a
did-not-answer text for a definite answer; the account's SID in a new log line; and, beside those, the session
failure, the drive switch, the report's first word, the limit's edge, the locator's domain and cause, the
controller named a second time, the forgotten route and the cancel that ends a command in an error.

Not proven by a test: an attempt that ends in the instant its time runs out is taken at its own word
(`AttemptAsync`). The stand-in clock cannot stage that instant.

## What tests cannot prove (dev check)

1. `Get-ADDomainController -Discover -Service ADWS` answers under the app pool identity, with and without
   `-DomainName`, and its `HostName` is accepted as `-Server` by `Get-ADRootDSE`, `Get-ADObject` and
   `Get-ADUser`.
2. Its answer carries a `Domain` property naming the controller's domain. Without it the app asks the locator a
   second time for the account's domain (never forced), and counts the host's own domain and the same domain
   asked by name apart for the rediscovery limit.
3. A read against a controller that cannot be contacted fails as `ADServerDownException` (or carries a WCF
   communication exception, a `TimeoutException`, or the `ConnectionError` category). If it fails in a shape the
   app does not recognise, the second controller is not asked and the read is one failed read; the log line then
   reads `answered ... with a failure (<type>, <category>)` and names the shape to add.
4. `-ForceDiscover` names a different controller when the first is down.
5. With `ADPS_LoadDefaultDrive=0` a new session's first command does not wait on the remembered controller.
6. A hung directory command asked to stop: whether it returns. The read no longer depends on it; a command that
   never returns keeps one of the four slots.
7. A controller that still answers the locator while its directory web service fails every read can be named
   again; then no second controller is asked.
