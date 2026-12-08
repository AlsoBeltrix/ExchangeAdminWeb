# The Platform-only vault change, the later part (f91287a1..0da55398) - same-family review, 2026-12-08

One Fable agent (the author Opus), read-only, blind, read by git only; one pass (the status line, the wording, the
docs, the version, their tests). The Codex harness could not run. The prompt is the scratchpad's
`codex\plat-tail-prompt.txt`. Triage: `reviewer-comparison.md`. The report follows verbatim.

---

REVIEW - feat/platform-only, later part (f91287a1..0da55398) - blind defect hunt, read-only

Capability proof
(1) First heading of `git show 0da55398:AGENTS.md`: "# Agent Guidance"
(2) `git rev-parse 0da55398`: 0da55398a0cb851e6a0d43d6d1330a28e405fa8b

How this was read
Git only, from D:\source\ExchangeAdminWeb (log, diff, show, ls-tree, grep, `git worktree list`). No worktree was entered, no
file on disk in the folder was read as the range, nothing was built or run. Not read: .agents/state.md, .agents/token-log.md,
.agents/decisions.md, .agents/review/*, any docs/*-Plan.md, docs/history/*. Two public pages were fetched to check two
claims in finding 7 (dotnet/runtime JsonReaderHelper.Unescaping.cs; Microsoft Learn, Lazy<T>.IsValueCreated); nothing about
this project was sent. Line numbers are 1-based at HEAD 0da55398.

Verdict
The range is NOT clean. No CRITICAL or HIGH finding: nothing found in this part reads a wrong secret, writes an old key,
weakens fail-closed or the protected-principal check, or lets the status line read the file, the credential store or the
network. Two MEDIUM findings (operator-visible help text broken on 27 fields; the module spec stamped as verified at 2.37.95
while it still states the old vault) and seven LOW findings follow.

==========================================================================================================================
FINDING 1 - MEDIUM - The wording commit glued words together in 27 secret-ID help strings of the module catalog
==========================================================================================================================
Severity reason: operator-visible on every module's Module Config pane that has a secret-ID box (27 fields), as BOTH the
box's placeholder and the help line under it; it is the exact deliverable of this range (wording an operator sees); no
functional harm, so not HIGH. The range's own test that claims to check "the catalog's help" passes over it.

Evidence (Modules/ModuleCatalog.cs, introduced by 2bbf8843, still at HEAD; `git grep -c "secret IDfor" 0da55398` = 13,
`"secret ID for"` = 0; at BASE `"Secret Server ID for"` = 13; the bytes after "ID" were checked: 0049 0044 0066 006F 0072):
  line 704: new("DelineaSecretId", "Enterprise Admin Delinea Secret ID", "Delinea secret IDfor the Enterprise Admin credential used for DHCP operations")
  line 211: "Delinea secret IDof the on-prem Exchange credential, used for on-premises mailboxes and for the on-premises half of Send As on a synced cloud mailbox"
  line 487: "Delinea secretcontaining Tenant ID, Application ID, and Client Secret fields"
  line 658: "Delinea secret(Tenant ID, Application ID, Client Secret) ..."
  line 427: "Delinea secretwith fields: Tenant ID, Application ID, Client Secret ..."
  line 735: "Delinea secretfor the AD account allowed to read msFVE-RecoveryPassword; needed only for the live AD fallback."
All 27 lines: 211, 233, 266, 289, 318, 338, 359, 407, 427, 447, 467, 487, 512, 543, 566, 599, 620, 621, 658, 683, 704, 735,
786, 828, 863, 884, 916 (13 x "IDfor", 3 x "IDof", 6 x "secretcontaining", 3 x "secret(Tenant", 1 x "secretfor",
1 x "secretwith"). The replace took "Secret Server ID " / "Secret Server secret " with its trailing space and put back
"Delinea secret ID" / "Delinea secret" without one.
Where it shows (Components/Pages/ModuleConfig.razor):
  line 469: placeholder="@field.Description"
  line 483: <div class="form-text">@field.Description</div>      (also 540/544, 559/561, 568/573)
Why no test caught it (ExchangeAdminWeb.Tests/PlatformOnlySourceTests.cs:82, test
ThePagesTheOwnerOpens_AndTheCatalogsHelp_DoNotSaySecretServer):
  Assert.DoesNotContain("Secret Server", text, StringComparison.OrdinalIgnoreCase);
It only proves the old words are gone, not that the new ones are right.
Trigger: open Module Config for any module with a secret-ID box (Mailbox Permissions, Group Management, DHCP, MFA Reset ...).
Predicted failure: the box's placeholder and help read "Delinea secret IDfor the AD credential used by ..." /
"Delinea secretcontaining Tenant ID ...".
Better approach: restore the space in the 27 strings ("Delinea secret ID for ...", "Delinea secret containing ...",
"Delinea secret (Tenant ID ...", "Delinea secret with fields ...", "Delinea secret for ..."), and make the test bite on the
new wording: e.g. assert no catalog field Description matches `Delinea secret( ID)?[A-Za-z(]`, or that every secret-ID
field's Description starts with "Delinea secret ID " or "Delinea secret ". No module version need move (text only; the
owner's "no module version moves" stands).

==========================================================================================================================
FINDING 2 - MEDIUM - The module spec is stamped "verified against 2.37.95" while it and the other developer docs still
state the old vault; the Constitution still says Secret Server is the only backend implemented
==========================================================================================================================
Severity reason: docs/AdminModuleSpec.md is the binding module contract and repo-guidance tells every agent to compare its
version header with the csproj to detect drift ("flag drift, do not silently trust it"). This range moved the header across
91 versions by editing two paragraphs, so the drift signal is now silenced while statements false on this build remain.
No runtime effect, hence not HIGH.

Evidence - the header (docs/AdminModuleSpec.md:3-4), changed by c8b7fc44:
  Version: 2.37.95 (the app version this was verified against)
  Last verified against code: commit 71f5ede5 (2026-11-13)
Commit 71f5ede5 carries <VersionPrefix>2.37.4</VersionPrefix>; the two lines now contradict each other.
Evidence - statements left false on this build in the same file:
  :34   "Secret Server record ID module credentials")
  :198  **Each module that requires privileged credentials MUST have its own Delinea Secret Server secret.**
  :206  5. Module secrets must be directly readable by the Delinea API bootstrap credential ... Noninteractive module calls cannot complete a Secret Server checkout flow.
        (the line directly under rule 4, which this range rewrote)
  :210  1. Declare a module-specific `GraphDelineaSecretId` config field that points to a Secret Server record containing the Graph app fields.
  :220  new("DelineaSecretId", "Enterprise Admin Delinea Secret ID", "Secret Server ID for the Enterprise Admin credential used for DHCP operations")
        (headed "Example (DHCP Authorization)"; it is no longer what the catalog holds)
docs/AdminModuleDeveloperGuide.md (touched by this range at 603-611 only):
  :32   - Optional module-specific privileged credentials from Delinea Secret Server.
  :330  "Secret Server secret containing Tenant ID, Application ID, and Client Secret fields")
  :629-630  Every module that needs privileged credentials must use a module-specific / Delinea Secret Server record.
  :664  - Secret Server records must be directly readable by the Delinea API bootstrap
docs/ProjectConstitution.md:43-44 (highest engineering authority; not touched):
  - The PAM backend is a deployment choice, not a hardcoded assumption. **Delinea Secret
    Server is the only backend implemented today**, ...
Also left: docs/BitLockerRecovery.md:51,65,68; docs/CloudPasswordReset.md:69,97; docs/DefenderEndpointDevices.md:95,106,
118,124,442,449 ("Secret Server record", "read from Secret Server"); appsettings.json.sample:24,69 ("Delinea Secret Server today").
Trigger: a developer or agent builds a module from the guide's or spec's example, or checks the spec's header for drift.
Predicted failure: (a) the header check passes and the stale paragraphs are trusted; (b) a descriptor copied from
DeveloperGuide:330 or Spec:34/220 puts "Secret Server" into Modules/ModuleCatalog.cs and fails this range's own test
(PlatformOnlySourceTests.cs:82) - the docs now give examples the build rejects; (c) the Constitution, which outranks code
when they disagree, says the implemented backend is the one this build removed.
Better approach: either bring every "Secret Server" / "bootstrap credential" sentence in the two developer docs into line
and then set both header lines (version and "last verified against code: <this commit>"), or put the header back and record
the drift. Put the Constitution sentence to the owner (it is his document): one line, "the Delinea Platform is the only
backend implemented today", and, if he wants it carried there, the vault-connection.json exception.

==========================================================================================================================
FINDING 3 - LOW - The application log, which the new status line and README send the operator to, still says "Secret Server"
==========================================================================================================================
Severity reason: wording only, in logs; but VaultStatus.SecretNotReturned says "(the application log has the reason)" and
the lines found there name a product this build never talks to. One of them sits directly above a line this range edited.
Evidence:
  Services/GraphOnPremisesSidSource.cs:433  _logger.LogError("The Graph Directory Read Credential (Secret ID {SecretId}) could not be read from Secret Server", secretId);
  Services/GraphOnPremisesSidSource.cs:434  return (null, secretId, "the Graph Directory Read Credential could not be read from Delinea");   <- edited by this range
  Services/DelineaService.cs:461  _logger.LogError(ex, "Error retrieving credentials from Delinea Secret Server for secret {SecretId}", secretId);
  Services/DelineaService.cs:589  _extLog.Write(LogEventLevel.Debug, "Authenticating to Delinea Secret Server", "Delinea", ...
  Services/DelineaService.cs:621  throw new TokenNotIssuedException($"Failed to authenticate to Delinea Secret Server: {authResponse.StatusCode}");
  Services/DelineaService.cs:630  _logger.LogInformation("Successfully authenticated to Delinea Secret Server");
  Services/DelineaService.cs:631  _extLog.Write(LogEventLevel.Information, "Authenticated to Delinea Secret Server", "Delinea", ...
  Services/CloudPasswordResetService.cs:332  _logger.LogError("CloudPasswordReset could not read its Graph secret from Secret Server");
Trigger: any token request or failed secret read; the extended log is shown on the Event Log page.
Predicted failure: an administrator following the status line to the log reads "Failed to authenticate to Delinea Secret Server".
Better approach: say "the Delinea Platform" / "Delinea" in these eight messages (no test pins them: `git grep` over the test
project finds none). They are log lines, not audit events, so no published name changes. Related naming left behind:
Services/GraphClientFactory.cs:71 `public const string SecretIdFieldLabelOnOldVault = "Graph App Delinea Secret ID";` (used in
9 places whose comments this range rewrote; the tripwire's OldVaultMarks does not look for it).

==========================================================================================================================
FINDING 4 - LOW - The set-up scripts still tell the operator things that are false on this build, and point at a README
heading this range deleted; the Pester tests that pin them now pass on a keyword
==========================================================================================================================
Severity reason: README (3537) and the sample note admit the scripts are not updated, so this is a known remainder, but the
sentences are operator-visible, one gives an instruction that does nothing, and one refusal blocks a fresh install over a
value nothing reads.
Evidence:
  deploy.ps1:92 and tools/Install-ExchangeAdminWeb.ps1:391:
    "-DelineaPlatformTokenUrl was given, but this run keeps the existing $SettingsPath, so the setting was NOT applied and this instance still logs in to the vault the way that file says. To move it to the Delinea Platform, add Delinea:PlatformTokenUrl to that file by hand (README, 'Delinea Platform login') and recycle the app pool."
    BASE README.md:3506 had "#### Delinea Platform login (temporary, during the vault cutover)"; at HEAD no such heading exists.
  deploy.ps1:731   if (-not $DelineaUrl)        { $DelineaUrl        = Prompt-Value "Delinea Secret Server URL" }
  deploy.ps1:751   ... { $errors += "DelineaUrl must be a valid HTTPS URI" }
  tests/ps/DeployInvariants.Tests.ps1:3595-3599:
    It 'the sample settings explain the Platform login without switching it on' {
        $sample._DelineaPlatformNote | Should -Match 'PlatformTokenUrl'
        ... -Because 'a copied sample must not put an instance on the Platform'
  appsettings.json.sample:76 (this range): "This build does not read the Delinea block: ... The set-up scripts still write the block, with PlatformTokenUrl when asked, until they are updated."
Trigger: an upgrade deploy run with -DelineaPlatformTokenUrl; a fresh install without -DelineaUrl; the Pester run.
Predicted failure: the operator is told the instance "still logs in to the vault the way that file says" and to edit
appsettings.json by hand, with a README pointer that leads nowhere; the Pester test named "explain the Platform login" passes
because the new note still contains the word, although the note now explains the opposite.
Better approach: in the same change as the docs, cut the warning to one true sentence (or drop it), fix or drop the README
pointer, retire the -Delinea* prompts/refusal, and rewrite the three Pester cases to what is now true. If that is a separate
planned slice, record it as open work rather than as done wording.

==========================================================================================================================
FINDING 5 - LOW - A sanitisation assertion was made vacuous by this range's own edit
==========================================================================================================================
Evidence (ExchangeAdminWeb.Tests/DefenderEndpointDeviceServiceTests.cs, test
AHuntingClientFactoryThatThrows_LeavesTheCompletedListStandingAndSaysWhyInFixedWords):
  1919-1921  () => throw new InvalidOperationException(
                 "Cannot retrieve the Defender for Endpoint Devices app secret 4242 from Delinea. "      <- changed by this range
                 + GraphClientLookup.CheckTheSecretIdAndItsReader));
  1933       // Nothing out of the exception reaches the operator: not the Secret ID, not the condition.
  1934       Assert.DoesNotContain("4242", result.DiscoveryEnrichmentReason);
  1935       Assert.DoesNotContain("Secret Server", result.DiscoveryEnrichmentReason);                   <- not changed
The thrown message no longer contains "Secret Server", so line 1935 can never fail: the "not the condition" half of the
check is gone. The test's own comment (1906-1913) counts "the two DoesNotContain assertions" as one of its three defences.
The exact-constant assertion at 1931 and the "4242" assertion still bite, so the test as a whole is not vacuous.
Better approach: assert on words the thrown message does hold and the fixed reason does not ("Cannot retrieve", "from Delinea").

==========================================================================================================================
FINDING 6 - LOW - The stored login's real name stays in a second tracked file, and the new test now REQUIRES it there
==========================================================================================================================
Severity reason: the name of a Credential Manager entry is not a secret and a test fixture is exempt from the neutrality
rule, but this dispatch's rule is that only vault-connection.json holds the three values, and commit 0da55398 turns the one
exception into a pin instead of removing it.
Evidence:
  tests/ps/DeployInvariants.Tests.ps1:3508  Set-Variable -Name DelineaCredentialTarget -Value 'Delinea_Platform_Client'
  tests/ps/DeployInvariants.Tests.ps1:3512  $with.Delinea.CredentialTarget | Should -Be 'Delinea_Platform_Client'
  vault-connection.json:4                   "CredentialTarget": "Delinea_Platform_Client"
  ExchangeAdminWeb.Tests/VaultConnectionSettingsTests.cs:285-286
    private static readonly string FixtureNamingTheCredential = Path.Combine("tests", "ps", "DeployInvariants.Tests.ps1");
    private const int FixtureLinesNamingTheCredential = 2;
  :316-321
    var lines = File.ReadAllLines(file).Count(line => line.Contains(connection.CredentialTarget, StringComparison.OrdinalIgnoreCase));
    if (lines != FixtureLinesNamingTheCredential)
        offenders.Add($"{relative}: the stored credential's name on {lines} lines, not {FixtureLinesNamingTheCredential}");
Trigger: someone does the right thing and changes the Pester fixture to a made-up name (0 lines), or adds a third use.
Predicted failure: TheShippedValues_AreWrittenInNoOtherFile fails for removing the deployment's value from the other file;
and whenever the shipped name changes, the C# test fails until a Pester fixture is edited to match a real value.
Better approach: give the Pester fixture a made-up name (the comment already calls it "a made-up parameter value"; the README
uses "Example_Platform_Client") and delete the counted exception, so the rule has no exception at all. (The two addresses are
in no other file: checked, only vault-connection.json.)

==========================================================================================================================
FINDING 7 - LOW - A connection file whose text makes the parser throw leaves the status saying "has not been read yet"
for the life of the process, and Read()'s "this never throws" is false (earlier-part code that this range's Peek() rests on)
==========================================================================================================================
Evidence (Services/VaultConnectionSettings.cs):
  :79   _read = new Lazy<VaultConnectionRead>(() => ReadFile(filePath), LazyThreadSafetyMode.ExecutionAndPublication);
  :84   /// answer kept for the life of the process; this never throws.
  :92   public VaultConnectionRead? Peek() => _read.IsValueCreated ? _read.Value : null;                 <- this range
  :110  return Parse(text);                      (outside ReadFile's try)
  :135  catch (JsonException)                    (Parse catches nothing else)
  :149-150  return value.ValueKind == JsonValueKind.String ? new FileValue(true, true, value.GetString())
Trigger: a file that is valid JSON but holds a string with a lone surrogate escape, e.g. {"TokenUrl":"\ud800", ...} (a
hand-edit on the instance; the shipped file is test-guarded, so a deployed build cannot carry it).
Mechanism, checked against public sources: JsonElement.GetString() unescapes through JsonReaderHelper.TryUnescape, which
calls ThrowHelper.ThrowInvalidOperationException_ReadInvalidUTF16 / _ReadIncompleteUTF16 for such a value (dotnet/runtime,
JsonReaderHelper.Unescaping.cs) - an InvalidOperationException, not a JsonException. With ExecutionAndPublication "that
exception is cached and rethrown on subsequent accesses of the Lazy<T>.Value property. No value is created ... IsValueCreated
returns false" (Microsoft Learn).
Predicted failure: every secret read still refuses (DelineaService.ReadConnection, :163-174, catches it and refuses with
FileUnreadable - fail-closed holds, and it logs the exception on every read), but Peek() answers null for ever, so Admin
Settings keeps saying "Vault: vault-connection.json has not been read yet. It is read at the first secret read after the
application starts." while reads are being refused because of that file. Not confirmed by running.
Better approach: make Parse total - catch (Exception ex) when (ex is JsonException or InvalidOperationException) and refuse
with FileNotJson - or wrap the Lazy's factory so it can only return a refusal; add the lone-surrogate case to the tests.

==========================================================================================================================
FINDING 8 - LOW - The status line is a snapshot of the last render; its two undated sentences can be false on an open page
==========================================================================================================================
Evidence: Components/Pages/AdminSettings.razor:53
  <p class="adm-vault text-muted mb-2" title="@VaultStatus.Tip"><small>@VaultStatus.Of(ConnectionFile, Vault)</small></p>
Nothing re-renders the page when a read finishes on another circuit, and the line (rightly) holds no control.
Services/DelineaService.cs:327-330 and :444-447 rethrow a caller's cancellation without Record(...).
Trigger: (a) an administrator opens Admin Settings after a restart, tests a module in another tab, looks back; (b) the first
read after a restart is in flight against a vault that does not answer, or is cancelled by the operator leaving the page.
Predicted failure: (a) the page still says "has not been read yet" / "No secret read has asked the vault yet." after a read
has failed, until a tab click or reload; (b) "No secret read has asked the vault yet." while a read has asked and had no
answer - and it stays so if every such read is cancelled. The dated sentences ("worked (time)", "failed (time)") stay true.
It never claims the connection works before a read has worked - that holds in every state.
Better approach: accept and say so in README ("as of when the page was drawn; reload to refresh"), or word the third state
"No secret read has finished yet."; optionally record a cancelled read's start.

==========================================================================================================================
FINDING 9 - LOW - README's rule for VaultUrl reads as "must be the same as TokenUrl"
==========================================================================================================================
Evidence: README.md:3502-3505
  | Value | What it is | It must be |
  | `VaultUrl` | The https address secrets are read from (`<VaultUrl>/api/v2/secrets/<id>`). | The same as `TokenUrl`. |
Trigger: a fresh install filling its own vault-connection.json from this table.
Predicted failure: VaultUrl set to the token address; every read then fails as "the vault did not return the secret".
Better approach: repeat the rule ("An absolute https address with no user name, password, query or fragment in it.").

==========================================================================================================================
What was checked and found sound
==========================================================================================================================
Status line (item 6)
- Opening Admin Settings reads no file, no stored login and sends nothing: VaultStatus.Of (Services/VaultStatus.cs:24-25) calls
  only Peek() (Lazy.IsValueCreated, then the kept value) and LastRead() (`Volatile.Read(ref _session)?.LastRead`,
  DelineaService.cs:180). Both injected services are singletons whose constructors read nothing (Program.cs:234, 385);
  OnInitializedAsync (AdminSettings.razor:776-795) reads only the config store. Covered by
  AdminSettingsVaultStatusTests (page render, counters 0/0/0) and DelineaVaultClientTests (fileReads()==0; LastRead test) -
  both bite (the old LastRead() read the connection).
- The line is inside the authChecked guard, above `<div class="adm-tabs">`, a <p> with a title and text, no control.
- Every text against every state: not read yet / file refused (the refusal constant, never file content) / good file and no
  read / worked / NoStoredLogin / LoginNotAccepted / SecretNotReturned - true as dated statements, with the two caveats in
  findings 7 and 8. "Worked" is produced only from a recorded Worked outcome. No token, client secret or secret value can
  reach the line: VaultLastRead holds a time, an outcome and the credential name. In production the session's connection is
  always the Peek()'d one (the Lazy keeps one answer), so dropping the connection comparison from LastRead() changes nothing.
- Longest status text is well under 350 characters and two sentences; the tip is one sentence.
Wording, help, README, docs (item 10)
- Source strings changed by 2bbf8843 other than the catalog are correct (AdminSettings.razor GraphSecretHelpText and the
  two "Refusing to save" messages, ModuleConfig notice, GraphClientLookup messages, Defender messages,
  TokenResponseNotReadable). No app string is matched by text anywhere, so no behaviour hung on the old words.
- Module Config notice: 3 sentences, about 273 characters, true; the README section it names ("### Delinea Platform",
  README.md:3488) exists. No .razor/.cs source says "Secret Server" outside the log lines in finding 3 and code comments.
- README's new section was checked claim by claim against code and scripts and is true: no default and no fallback
  (Security:ProtectedPrincipalDirectoryReadSecretId is read by no application source), read once at first secret read,
  "Set DelineaSecretId in Module Config." (ModuleConfigService.SecretIdFieldName returns its argument), the stored keys, the
  audit sections, tools\test-delinea.ps1's parameters, the scripts' parameter names, deploy.ps1's https refusal, the mirror
  (robocopy /MIR /XF appsettings*.json /XD logs config in deploy.ps1, the installer and promote-dev-to-prod.ps1 - the file
  is copied and nothing excludes it). No reference to a "Vault" pane, to "(Delinea Platform)" fields, to PlatformTokenUrl as
  a setting, or to switching vaults remains in README.
- The two developer-doc paragraphs the range rewrote (DeveloperGuide 606-610, Spec 190) match ModuleCatalog.cs:31-55.
- Comments in lines the range adds or edits carry no history, finding ID or "PlatformCutover" tag.
- The merge 43084802 brought docs only (README, sample, two docs, one plan file); no code was lost in it.
Versions (item 11)
- VersionPrefix 2.37.95, AssemblyVersion and FileVersion 2.37.95.0 (ExchangeAdminWeb.csproj:11,14,15). No `Version =` line
  of Modules/ModuleCatalog.cs moved in this range or in ff5d661e..f91287a1. Nothing outside .agents/plans pins 2.37.94.
Tests (item 9)
- No test was deleted in this range. The new tests use made-up fixtures, a counted fake network and an injected stored-login
  reader; SettingsPageHarness now roots the connection file in its temp folder with no file and a reader that stores no
  login. None can reach the real credential store, an instance's files or the network. Worktrees are siblings of the
  repository folder, so the two repo-walking tests do not walk into them.
- Weak spots, not findings of their own: VaultStatus.Time's format is asserted only through itself; the Delinea
  configuration-read tripwire would miss a read through a constant (GetSection(SomeConst)); the catalog test is finding 1.
Items 1-5, 7, 8 as far as this range reaches
- This range changes no read or write of any secret-ID key, no start-up step, no token or secret request, and nothing in
  ProtectedPrincipalService, ModuleConfigService, AuditService or Program.cs. The csproj item is unchanged
  (`<Content Remove=... />` then `<Content Include="vault-connection.json" CopyToPublishDirectory="Always"
  CopyToOutputDirectory="PreserveNewest" />`, so no duplicate item).
- Audit: no action, category or section name is renamed or dropped by this range. What a secret-ID save records now (code
  of the earlier part, as README.md:3520-3527 states): Module Config - section `ModuleConfig:<module>`, removed/added entries
  `PlatformDelineaSecretId=<id>` or `PlatformGraphDelineaSecretId=<id>`; Admin Settings - section
  `ProtectedPrincipals:PlatformDirectoryReadSecretId` or `ProtectedPrincipals:PlatformGraphDirectoryReadSecretId`, the ID as
  a one-element before/after value. The plain section names are no longer written by this build - that is the earlier
  part's to judge, and README says it.
- Observation for the other review, not counted here: module refusals name the setting "DelineaSecretId" while Module
  Config names the same box "<label> (PlatformDelineaSecretId)" (ModuleConfig.razor:1496).

==========================================================================================================================
Not confirmed without running
==========================================================================================================================
- That the solution builds, that the C# and Pester suites pass, and that `dotnet format --verify-no-changes` is clean.
- That `dotnet publish` output holds vault-connection.json exactly once at the content root (read from the csproj only).
- Finding 7's end-to-end behaviour (the two mechanisms were checked against public documentation and source, not executed).
- How the status line looks in a browser (`adm-vault` has no style rule of its own; it relies on text-muted mb-2).
- The tool layer used to read the range abbreviates long output; every line quoted above was re-read in a short, unabridged
  form, and finding 1 was confirmed three ways (diff, git grep counts, character codes).
