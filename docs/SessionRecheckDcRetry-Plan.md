# Session re-check: a failed membership read tries a second domain controller before it counts

Status: Implemented
Owner: Michael
Last verified against code: the branch `fix/session-recheck-dc-retry` at its hand-back, master merged / 2026-11-17
Evidence: `Services/OperatorMembershipDirectory.cs`, `Services/SectionAccessGroupDirectory.cs`,
`Authorization/CircuitMembershipRevalidator.cs`, `.agents/state.md` section 5 (the domain controller finding).
Authority: subordinate to `docs/ProjectConstitution.md` and `AGENTS.md`. Approval: owner ruling 2026-11-13,
"go" (`.agents/decisions.md`, "session re-check retries another domain controller").

## Exec summary

**What happens today.** Every few minutes, and before each page, the app asks Active Directory whether an
operator is still in the groups their access comes from. It asks the domain by name and lets Windows pick the
domain controller. If that controller is down for maintenance but Windows still hands it out, the read fails. The
app does not try another controller. Two failed reads in a row end the operator's session, although dozens of
other controllers are up.

**What this does.** A read that fails is asked again at once, one time, of a different domain controller. Only
if that one fails too does the read count as one failed read. The rule that two failed reads in a row end a
session, the re-check interval and what ends a session all stay exactly as they are. The app never names a
controller: it asks Windows to find one, and after a failure it tells Windows to look again and refuses to
re-use the one that just failed.

**What you get.** A controller being rebooted no longer signs operators out. The log names each controller
that failed and why, and says when a second one answered. When a session is ended for failed reads, its audit
line now says how many controllers were asked.

**What it costs.** One slice of shared code, no module changes, no new setting, no new credential or
permission. A read still has the same 60 seconds in total; the second try uses what is left of them.

**Biggest risk.** The app now asks Windows for a controller before each read, which it did not do before on
this path. If that question fails on your servers where a plain read would have worked, sessions could end.
The plan guards against it: when Windows cannot name any controller, the app makes the read exactly as it does
today (by the domain's name) and says so in the log. It does not guard against a controller that Windows names
but that the read cannot then reach by that name: nothing suggests this can happen where a read by the domain's
name works, and it is the first thing the dev check must show. The off switch for the whole re-check is
unchanged.

**What is not covered.** A controller that neither answers nor refuses for the full 60 seconds leaves no time
for the second try; that read fails as it does today. Two controllers that disagree because a change has not
replicated are not reconciled: the answer of the read that succeeded is used.

**What approving it authorises.** The change described here in the session re-check and its directory read,
the wording in README, and the tests. Nothing else.

## What the code does today (read at `3e0f11c9`)

- `OperatorMembershipDirectory.Read` resolves the account's NetBIOS domain to its DNS root
  (`ResolveServer` -> `SectionAccessGroupDirectory.ResolveDomainServer`) and passes that DNS name as `-Server`
  to both `Get-ADUser` reads (`WithServer(lookup, server)`, `WithServer(groupRead, server)`). With no domain it
  passes no `-Server` at all. Windows' locator chooses the controller either way.
- One command session (a fresh runspace) per read; at most `MaxConcurrentLookups` (4) reads at once; the
  caller's token stops the running `Get-ADUser`.
- Any failure throws `DirectoryUnavailableException` after `Forget(netBiosDomain)`. There is no second attempt
  and nothing asks the locator to discover again.
- `SectionAccessGroupDirectory.ResolveDomainServer` runs `Get-ADRootDSE` and `Get-ADObject` through
  `commands.Invoke(command, parameters)`, the overload that cannot be stopped, with no `-Server`. A hung route
  lookup therefore outlives the re-check's 60 seconds and keeps one of the four slots until it ends by itself.
- `CircuitMembershipRevalidator` bounds one whole check with `LookupTimeout` (60 s), cancels the read's token at
  that point, and counts failed reads per account: the second in a row refuses
  (`FailedReadsThatEndTheSession = 2`).

## Design

### 1. Which controller is asked, and how a different one is reached

- A new shared piece, `Services/DomainControllerLocator.cs`, asks the locator through the existing command
  seam: `Get-ADDomainController -Discover -Service ADWS [-DomainName <dns>]`, with `-ForceDiscover` when asked
  to discover again. It returns the controller's host name, or none and why. It never throws for a locator
  failure.
- Every attempt locates one controller first and names that host as `-Server`. This is how the read knows which
  controller failed.
- First attempt: the locator's ordinary answer, which may come from its cache.
- Second attempt, only after a failure: `-ForceDiscover`. The locator discards its cache and looks again; a
  controller that is down does not answer it, so the one it names is one that answered just now. The app then
  compares host names and refuses to ask the controller that just failed. No controller, site or domain is named
  in source; the domain is the one the forest's partitions name for the account, or the host's own.
- When the locator, asked afresh, still names the controller that failed, no second read is made and the read
  fails. Asking that controller again is what the owner ruled out, and Windows offers no other. This is the one
  case in which a second, different controller is not reached. Not chosen: `-NextClosestSite` (it changes
  nothing while the failed controller's site still answers), `-AvoidSelf` (the app is not a controller),
  listing a site's controllers from the directory or from DNS (it needs a working controller or a second
  seam, and picks without knowing which are reachable from this host).
- The domain's own name is asked only as a last try, and only when no controller that was asked has failed
  and the locator could not name one on either attempt. That read is exactly today's call, so the change can
  never be worse than today where the locator itself is what fails. It is logged as a warning. It is not used
  to go round a controller that failed: Windows would pick that controller again.

### 2. The route lookups

- `ResolveDomainServer` takes the caller's token and an optional server, and runs both commands through the
  stoppable overload where the session has one. Running a command under a token, and having a cancel stop the
  command that is running, are each one shared piece now (`DirectoryCommandInvocation`: `InvokeCancellable`,
  `StopWhenCancelled`); the membership read, the group lookup and the site read (`AdSiteDirectory`) call them
  in place of their own copies.
- Same exposure inside the membership read: with no `-Server` they are answered by a controller of the host's
  own domain that Windows picks, and they run whenever the mapping is not cached (the first read of a domain
  after start, and the first read after a failed one). There they get the same treatment: each attempt asks a
  located controller of the host's own domain, and the second attempt discovers again.
- A mapping learned in the first attempt is kept for the second. It is forgotten when the whole read fails, as
  today. A cancelled lookup throws `OperationCanceledException` before anything is cached and is not turned
  into a directory failure.
- `SectionAccessGroupDirectory.FindGroupsByName` (the start-up SID migration and Verify) takes the token and
  stops with it; its server choice is unchanged. Its failure ends no session, so it is not this ruling's
  exposure.

### 3. Bounds

- One read holds one of the four slots and runs on one worker for both attempts. Each attempt opens its own
  command session and disposes it.
- No attempt has a bound of its own. The re-check's `LookupTimeout` covers the whole read: worst case 60
  seconds before, 60 seconds after. A cancel between or during attempts starts nothing further.
- What does change inside that bound: a check whose first controller fails now goes on to the second where it
  used to answer at once from the recorded answer, so such a check can take longer than it did - never longer
  than the 60 seconds every consumer already allows for.
- Not done, and a choice for later: a bound on the first attempt alone, so that a controller which neither
  answers nor refuses still leaves time for the second. A stopped directory command is not known to return
  promptly, so the second attempt would have to start while the first still holds its session, which changes
  what the limit of four reads at once means.

### 4. What counts

- First controller fails, second answers: a successful read. Nothing is counted, and the answer is recorded as
  any other.
- Both fail, or no second controller can be asked: one failed read, counted by the unchanged rule.
- A read that cannot be made is never "still a member".

### 5. Logging and audit

- Each failed attempt: a warning naming the controller asked and why it failed. A second controller that
  answers: one line naming both. The domain-name last try: a warning.
- The failure a read ends with names every controller asked and how many, so the revalidator's warning and the
  audit line of a session ended by failed reads carry it. When the 60 seconds run out instead, the detail names
  the controllers asked so far.
- A read that is still running when its check's time runs out has no failure to quote. The directory therefore
  keeps a small report current while it reads (which attempt, which controllers asked), through an opt-in
  interface beside the existing one, and the check reads it at the timeout. The existing interface and every
  stand-in of it are unchanged.
- No account name or SID is added to these lines beyond what the cmdlet's own error text already carries today.

Exact texts. A failed read: `2 domain controllers were asked and both failed. First: <host>: <why>. Then: <host>:
<why>.`; with one controller, `1 domain controller was asked and failed. First: <host>: <why>. Then: the locator,
asked to discover again, named <host>, the domain controller that had just failed, so no other was asked.`; with
none, `No domain controller could be located. First: ... Then: ... Last, by the domain's own name: <why>.` A
timed-out check: `The directory did not answer within 60 seconds. Its read was on attempt 2 and had asked 2 domain
controllers: <host>, <host>.`

## Callers of the shared locator to move later (not edited here)

- `Services/ConferenceRoomService.cs`, `LocateDomainController`.
- `Services/ADAttributeEditorService.cs`, `DiscoverWritableDomainController` (inside `PinDomainController`).
- `Services/DhcpAuthorizationService.cs`, `DiscoverDomainController`: the same discovery with a credential and
  no domain named, and a fall-back to listing the domain's controllers.

Each runs the discovery on a PowerShell session of its own, so moving them means either running it through the
command seam or taking `DomainControllerLocator.DiscoveryParameters` and the host-name reading onto their
session.

## Tests (fakes only; no directory is contacted)

First controller fails and the second answers; both fail; no controller can be located; the locator names the
failed controller again; a cancel during an attempt; two failed reads in a row still end the session; a route
lookup cancelled in flight; the audit detail of a timed-out read. Guard proofs: retry against the same
controller; count a recovered read as failed; count two failures for one read; treat the operator as a member
when both fail; ignore the token in a route lookup.

Where they are: `ExchangeAdminWeb.Tests/StandInDomain.cs` is the stand-in (a domain of several controllers behind
a locator that hands out its cached controller until told to discover again).
`MembershipReadSecondControllerTests.cs` holds the read's own tests and the locator's;
`PageRequestRevalidationTests.cs` (the section "a read asks a second domain controller before it fails") runs the
re-check over the real read and the stand-in, for what is counted, what ends a session and what the audit line
says; `SectionAccessGroupDirectoryTests.cs` (Cancellation) holds the group lookup's;
`OperatorMembershipDirectoryTests.cs` keeps its tests, over a domain of one controller.

## What tests cannot prove (dev check)

- That `Get-ADDomainController -Discover -Service ADWS` answers under the app pool identity for the host's own
  domain and for each operator's domain, with a `HostName` the reads accept as `-Server`. If it names a
  controller whose name the reads do not accept, every read fails on both attempts and the domain's own name is
  not tried (a controller was asked and failed): sessions would end at the second re-check. The log shows it at
  the first one, as two warnings per read naming the controller.
- That with no domain named the locator answers for the same domain the route lookups were answered by before
  (the host's own).
- That `-ForceDiscover` names a different controller when the first is down. It replaces the controller Windows
  remembers for that domain for every program on the host, which is the intent.
- How long a read against a powered-off controller takes to fail, which decides how much of the 60 seconds the
  second attempt gets.
- A controller that still answers the locator while its directory web service fails every read: a fresh
  discovery can name it again, and then no second controller is asked.
