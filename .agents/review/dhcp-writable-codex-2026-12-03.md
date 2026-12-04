Verbatim result of the cross-family general pass on the DHCP Authorization writable-controller change (the one commit 86dd88f8, merged within a9474507), codex-commercial, gpt-6.2-astra, xhigh, 2026-12-03, name qhd. The narrow write pass of the same commit follows it.

Triage and outcome: .agents/review/reviewer-comparison.md (DHCP AUTHORIZATION, WRITABLE CONTROLLER).

1. First heading in `AGENTS.md` at the head commit — `# Agent Guidance`.
2. `git rev-parse 86dd88f8` printed `86dd88f894b65f01960f5ec5c695bcd98cb13bf2`.

I found two ways the new fallback can refuse a change despite having a writable controller, and a new test that passes for a discovery command the production cmdlet cannot bind. I found no path that sends a mutation after the service has decided to refuse it.

### 1. MEDIUM — The new test and README describe a discovery path that cannot run

The service supplies both `.AddParameter("Discover", true)` and `.AddParameter("Credential", credential)`. The AD cmdlet’s `-Discover` parameter set does not accept `-Credential`. The new test succeeds because its stand-in declares `param($Discover, $Writable, $Service, $Filter, $Credential, $ErrorAction)` and accepts the combination. Another directory test harness in this repository explicitly models the real restriction. [Service call](/D:/source/ExchangeAdminWeb/Services/DhcpAuthorizationService.cs:243) · [DHCP stand-in](/D:/source/ExchangeAdminWeb/ExchangeAdminWeb.Tests/DhcpAuthorizationPowerShellLifecycleTests.cs:357) · [Directory harness](/D:/source/ExchangeAdminWeb/ExchangeAdminWeb.Tests/ExchangeWriteHarness.cs:2281)

On the production cmdlet, parameter binding sends both actions into the fallback even when the locator could name a writable controller. If enumeration fails, the administrator gets a refusal. The incompatible call predates this range. The new defect is that the test certifies this path and the README describes it as working “under the module’s credential.” Model the two parameter sets in the test. To implement the documented behavior while preserving the vault identity, run the locator in a credentialed execution context that supports `-Discover`. [New test](/D:/source/ExchangeAdminWeb/ExchangeAdminWeb.Tests/DhcpAuthorizationPowerShellLifecycleTests.cs:99) · [README](/D:/source/ExchangeAdminWeb/README.md:2163)

### 2. MEDIUM — A wrapped Boolean false is skipped

The fallback requires `r?.Properties["IsReadOnly"]?.Value is false`. If the only writable row has a valid hostname and its property value is a `PSObject` wrapping the Boolean `false`, the C# pattern rejects it. Both actions then report “Could not discover a writable domain controller. Nothing was sent.” This depends on the **property value** being wrapped. A deserialized row whose property contains a plain Boolean works. The repository already handles the wrapped Boolean shape elsewhere with `PSObject { BaseObject: bool wrapped }`. [Fallback predicate](/D:/source/ExchangeAdminWeb/Services/DhcpAuthorizationService.cs:284) · [Existing Boolean reader](/D:/source/ExchangeAdminWeb/Services/ConferenceRoomService.cs:523)

Unwrap the PowerShell scalar and require its underlying value to be Boolean false. Keep strings, missing values, and collections ineligible. Add a case with a wrapped false and a usable hostname for both actions.

### 3. MEDIUM — A nameless writable row hides every usable row after it

The fallback calls `FirstOrDefault` on `IsReadOnly` **before** reading `HostName`. Consider a clean list containing a read-only controller, a row with `IsReadOnly = false` and no hostname, and then a named writable controller. The second row ends the search. Its null hostname leads to refusal, and the third row is never considered. A whitespace-only hostname instead passes `!string.IsNullOrEmpty(dc)` and reaches the remoting call. [Selection and hostname check](/D:/source/ExchangeAdminWeb/Services/DhcpAuthorizationService.cs:284)

Select the first row that supplies **both** a confirmed writable flag and a usable hostname. Test that sequence with two named writable rows at the end and assert the complete remote-call list. The current mixed-list test contains only one writable row and checks only `session.Calls[^1]`, so it cannot detect choosing the last writable controller or an extra earlier send. [Mixed-list test](/D:/source/ExchangeAdminWeb/ExchangeAdminWeb.Tests/DhcpAuthorizationPowerShellLifecycleTests.cs:118)

### 4. LOW — A read error that causes refusal is discarded without a diagnostic

When enumeration emits a row and a non-terminating error, `var clean = !ps.HadErrors` correctly disqualifies the answer. No exception enters the logging `catch`, and `ps.Streams.Error.Clear()` discards the reason. The banner, audit row, and mail correctly say nothing was sent, but an administrator investigating the refusal cannot distinguish that read failure from a clean list containing only read-only controllers. The changed test supplies this exact input with `Write-Error 'filter soft' -ErrorAction Continue`. [Error check](/D:/source/ExchangeAdminWeb/Services/DhcpAuthorizationService.cs:280) · [Stream cleanup](/D:/source/ExchangeAdminWeb/Services/DhcpAuthorizationService.cs:300) · [Test input](/D:/source/ExchangeAdminWeb/ExchangeAdminWeb.Tests/DhcpAuthorizationPowerShellLifecycleTests.cs:89)

Log the discovery stage and a sanitized diagnostic before clearing a rejected invocation’s error stream. Keep the required refusal text and audit fields.

### 5. LOW — The in-app help omits the new prerequisite

The page note still says “All operations require Enterprise Admin credentials and are logged with admin notification.” An administrator working from the page learns about the writable-controller requirement only after a refusal. The README was updated, but the page help was unchanged despite the repository’s same-slice help rule. Add one sentence to the existing note explaining that both actions require a writable controller and send nothing if discovery fails. [Page note](/D:/source/ExchangeAdminWeb/Components/Pages/DhcpAuthorization.razor:33) · [Help rule](/D:/source/ExchangeAdminWeb/docs/ProjectConstitution.md:132)

### Checked and sound

- Both service methods return `NoWritableController` before constructing `Invoke-Command`. A selected controller still goes through the final authorization recheck. The credential arguments, discovery order, and exception handlers are unchanged. No domain or controller name was introduced. [Authorize](/D:/source/ExchangeAdminWeb/Services/DhcpAuthorizationService.cs:107) · [Deauthorize](/D:/source/ExchangeAdminWeb/Services/DhcpAuthorizationService.cs:183)
- The AD import clears its error stream before discovery. Each discovery invocation reads `HadErrors` immediately after `Invoke()`, then clears errors before the next command. A warning alone does not trigger the error check. The changed expectations correctly reject rows returned alongside an error. [Import cleanup](/D:/source/ExchangeAdminWeb/Services/ActiveDirectoryModuleImport.cs:35) · [Discovery cleanup](/D:/source/ExchangeAdminWeb/Services/DhcpAuthorizationService.cs:270)
- For both actions, the banner and notification body receive the refusal message. The audit row records `Failed` with `refusedAt: DomainControllerDiscovery` and `mutationAttempted: false`. A remote-command failure leaves those refusal fields absent. The mail subject says `FAILED` and its body explicitly says nothing was sent. [Authorize reporting](/D:/source/ExchangeAdminWeb/Components/Pages/DhcpAuthorization.razor:370) · [Deauthorize reporting](/D:/source/ExchangeAdminWeb/Components/Pages/DhcpAuthorization.razor:512) · [Audit fields](/D:/source/ExchangeAdminWeb/Services/SelfGrantRefusalRecord.cs:68) · [Mail status](/D:/source/ExchangeAdminWeb/Services/EmailService.cs:173)

This was a static review of the specified commit. I ran no builds, tests, or scripts, used no network, and made no repository changes.

---- The narrow write pass of the same commit (name qhd-writes), verbatim ----

**Capability proof**

1. The first heading in `AGENTS.md` at the reviewed head is `# Agent Guidance`.
2. `git rev-parse 86dd88f8` printed `86dd88f894b65f01960f5ec5c695bcd98cb13bf2`.

### MEDIUM — A collection-valued host name can turn a discovery refusal into a remote write attempt

The new fallback selects a writable row, then converts its entire `HostName` property with `?.Properties["HostName"]?.Value?.ToString()`. The only remaining check is `if (!string.IsNullOrEmpty(dc))`. Both write methods then pass `.AddParameter("ComputerName", dc)`. The repository already models `HostName` as an `ArrayList`, including an empty one. [DHCP fallback, lines 283–289](D:/source/ExchangeAdminWeb/Services/DhcpAuthorizationService.cs:283) · [Authorize, line 117](D:/source/ExchangeAdminWeb/Services/DhcpAuthorizationService.cs:117) · [Deauthorize, line 189](D:/source/ExchangeAdminWeb/Services/DhcpAuthorizationService.cs:189) · [Directory test cases, lines 2329–2333](D:/source/ExchangeAdminWeb/ExchangeAdminWeb.Tests/MembershipReadSecondControllerTests.cs:2329)

**Trigger and effect.** Suppose discovery names nobody. The clean fallback list contains an unnamed read-only row followed by a row with Boolean `IsReadOnly = false` and an empty `ArrayList` for `HostName`. The base stopped at the unnamed first row. The head reaches the second row and passes `System.Collections.ArrayList` to `Invoke-Command`. Although neither row named a writable endpoint, the app attempts remoting. A name-resolution error produces an ordinary failed-write banner, audit row, and email. If the name resolves, the app can send the command to a host whose writability it never established. That makes the README’s writable-controller guarantee too strong. [README, lines 2163–2167](D:/source/ExchangeAdminWeb/README.md:2163)

**Better approach.** Extract a nonblank host string from each candidate, including from a collection-valued property. Continue through the fallback until the *same row* supplies both Boolean false and a usable host name. Apply the same host extraction to the primary answer. Cover an empty collection and a collection containing one real name for both operations.

### Other checks

- Both discovery commands check `HadErrors` immediately after their own invocation. The import and each discovery branch clear the error stream before the next command. Warning records alone do not trigger the refusal.
- The fallback’s `is false` rejects strings, missing values, and collections. It also skips a `PSObject` wrapping Boolean false. With only that row, the old code could proceed and the head refuses, but “Nothing was sent” accurately describes the write outcome.
- Once either method returns the discovery refusal, it cannot reach `Invoke-Command`. Both page handlers show the service message, record `refusedAt = DomainControllerDiscovery` and `mutationAttempted = false`, and pass the same message to administrator mail. An error after dispatch cannot acquire those refusal fields. I found no new half-written state.
- The changed tests distinguish discovery from fallback, check the selected destination, and assert that refusal issues no remote command. Their host-name fixtures are strings, so they miss the finding above. The page test checks the banner and audit row. I verified the mail text by tracing the code. The in-app help text was unchanged.

This was a static review of the specified commit. No builds or tests were run.