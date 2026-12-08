# The Platform-only vault change, the core (ff5d661e..f91287a1), the narrow pass - same-family review, 2026-12-08

One Fable agent (the author Opus), read-only, blind, read by git only; the narrow pass for misreported success and
half-written state. The Codex harness could not run. The prompt is the scratchpad's
`codex\plat-core-writes-prompt.txt`. Triage: `reviewer-comparison.md`. The report follows verbatim.

---

NARROW REVIEW - misreported success and half-written state only
Range ff5d661e..f91287a1 (branch feat/platform-only), code as it stands at f91287a1.
Review kind: same-family (a Claude model), blind, read-only.

CAPABILITY PROOF
(1) First heading of `git show f91287a1:AGENTS.md`:  # Agent Guidance
(2) `git rev-parse f91287a1`:  f91287a152c6a1099ea5842c55fb1f09b9c3408f

HOW THIS WAS DONE
Read with git only, from D:\source\ExchangeAdminWeb (git log, git diff --stat, git diff, git show <rev>:<path>,
git grep, git ls-tree). Nothing was built, run or tested; nothing was checked out; no file in the repository was
written. .agents/state.md, .agents/token-log.md, .agents/decisions.md, .agents/review/, docs/*-Plan.md and docs/history
were not read. Every quotation below is from `git show f91287a1:<path>` with its line number at HEAD.
The eleven production files the range changes were read whole or by their diff: Services/DelineaService.cs,
Services/VaultConnectionSettings.cs, Services/ModuleConfigService.cs, Services/ProtectedPrincipalService.cs,
Services/Storage/ModuleConfigRepository.cs, Modules/ModuleCatalog.cs, Components/Pages/AdminSettings.razor,
Program.cs, ExchangeAdminWeb.csproj, vault-connection.json, Services/VaultSettings.cs (deleted). The unchanged callers
the two questions reach were read at HEAD (listed under "Traced and found sound").

VERDICT
No CRITICAL, HIGH or MEDIUM finding. Five LOW findings. I found no path in the range that reports a secret read, a
saved secret ID, a loaded credential or a directory/Exchange/Graph write as having worked when it did not, and no path
that leaves the configuration database partly written. What I found is: one unsynchronised two-field write on the
token (fails closed, one variant does not heal), four places where the new last-read record names the wrong cause of
a failure or is left as it was, one refusal that outlives its cause, operator scripts that still write and describe
vault settings the application no longer reads, and one status line that leaves out a part that did save.

======================================================================================================================
FINDINGS
======================================================================================================================

F1. The token is dropped outside the token lock: one read can fail without the vault being asked, and one interleaving
    leaves a token with no expiry that breaks every later read until the process restarts
Severity: LOW. It fails closed and both windows are a few instructions wide; but the second variant is a half-written
session that nothing repairs, and the drop happens on every 401/403 - which is every read of a secret the vault client
may not view. The same shape is at BASE (ff5d661e Services/DelineaService.cs:485-489 and 503); the range moved it into
the new Session unchanged.

Services/DelineaService.cs
  572:     private static void InvalidateToken(Session session)
  573:     {
  574:         session.AccessToken = null;
  575:         session.TokenExpiry = DateTime.MinValue;
  576:     }
called with no lock held, from both readers:
  302:                 InvalidateToken(session);
  303:                 token = await GetAccessTokenAsync(session, cancellationToken);
  383:                 InvalidateToken(session);
  384:                 token = await GetAccessTokenAsync(session, cancellationToken);
while the holder of TokenLock reads and writes the same two fields:
  589:             if (!string.IsNullOrEmpty(session.AccessToken) && DateTime.UtcNow < session.TokenExpiry.AddMinutes(-5))
  634:             session.AccessToken = token;
  635:             session.TokenExpiry = DateTime.UtcNow.AddSeconds(expiresIn);
(616-617 are the same pair on the retry.)

Sequence (i), one read lost. Reader A holds TokenLock and is on line 589: it has read AccessToken (not empty). Reader
B's secret request has come back 401 or 403; B runs 574 and 575. A now evaluates session.TokenExpiry.AddMinutes(-5) on
DateTime.MinValue, which THROWS ArgumentOutOfRangeException. The finally at 642-645 releases the lock; the exception
reaches A's caller's catch (Exception ex) at 346-351 or 465-473, which records SecretNotReturned and returns null.
Reported: the log line "Error retrieving ... for secret {SecretId}", the last-read record "the vault did not return the
secret", and the module's "credential not returned" refusal. True: the vault was never asked for A's secret; the token
was being replaced.

Sequence (ii), the session left half-written. A has a new token from the Platform and is at 634; B is at 574.
Order: B574 (AccessToken = null), A634 (AccessToken = token), A635 (TokenExpiry = future), B575 (TokenExpiry = MinValue).
The session now holds a token whose expiry is DateTime.MinValue. Every later GetAccessTokenAsync THROWS at 589 before
any request is sent, and nothing on that path clears AccessToken: InvalidateToken is reached only after a secret
request, which needs a token first. So every vault read fails - kept credentials are still served for what is left of
their five minutes - until the application restarts. Reported on each: SecretNotReturned. True: no request leaves the
process; the cause is the session's own state.

F2. The last-read record names the wrong cause on four paths, and a cancelled read leaves it as it was
Severity: LOW. Every case is a failure recorded as a different failure, or an older record left standing - never a
failure recorded as Worked. Nothing in this range reads LastRead() outside the client; it matters when the status line
shows it.

Services/DelineaService.cs
   14:     /// <summary>No stored login was found under the credential name for this instance's account.</summary>
   17:     /// <summary>The Platform did not accept the stored login, or its answer was not a token.</summary>
   20:     /// <summary>The vault did not return the secret.</summary>
  193:         ex is TokenNotIssuedException ? VaultReadOutcome.LoginNotAccepted : VaultReadOutcome.SecretNotReturned;

(a) A secret the vault DID return, short of a field, is recorded as not returned - and the other reader records the
    same condition as Worked.
  425:             if (string.IsNullOrEmpty(username) || string.IsNullOrEmpty(password))
  431:                 Record(session, VaultReadOutcome.SecretNotReturned);
  435:             if (string.IsNullOrEmpty(domain))
  441:                 Record(session, VaultReadOutcome.SecretNotReturned);
    against GetSecretFieldsAsync, where a secret with no usable field at all is:
  327:                 if (fieldName != null && itemValue != null)
  331:             Record(session, VaultReadOutcome.Worked);
    Mechanism: early return. Reported: "the vault did not return the secret". True: it returned it (HTTP 200, parsed);
    the secret has no Username, Password or Domain. The log line at 428/438 is right; the record is not.
(b) A token address that cannot be reached is recorded as the secret not returned. _httpClient.PostAsync at 599 THROWS
    HttpRequestException (or TaskCanceledException on the client's own timeout, which the filter at 334/451 lets
    through because the caller's token is not cancelled); the catch at 346/465 calls FailureOf, which is
    SecretNotReturned for anything that is not TokenNotIssuedException. True: the login was never answered and the
    vault was never asked.
(c) Any status but success from the token address - 404 from a wrong address, 429, 500, 503 - is recorded as the login
    not accepted:
  601:             if (!authResponse.IsSuccessStatusCode)
  628:                 throw new TokenNotIssuedException($"Failed to authenticate to Delinea Secret Server: {authResponse.StatusCode}");
    Reported: "the Platform did not accept the stored login". True, for 5xx: the Platform did not judge the login.
    (The line at 624-625 also logs the FIRST response's status after the retry failed with its own.)
(d) A credential store that could not be read is recorded as no stored login. Services/CredentialManagerService.cs:
   21:         catch
   22:         {
   23:             return (null, null);
   24:         }
    is a SWALLOWED CATCH over the whole read, so EnsureStoredLogin (DelineaService.cs:264-270) records NoStoredLogin
    and logs "Delinea credentials not found in Credential Manager" whether the entry is absent or the store refused.
(e) A read the caller cancels leaves the record untouched:
  451:         catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
  452:         {
  453:             throw;
  454:         }
    (334-337 the same.) After Worked at T0, a later read that asked the vault and was cancelled while it hung leaves
    "Worked, T0" as "the last secret read that asked the vault" (the summary at 176-178). The time on the record keeps
    it from being false; it is not the last read.
Set on every other path: yes (see "sound", item 1). Set before the outcome is known: no.

F3. A refusal of the connection file is kept for the life of the process and repeated after its cause has gone
Severity: LOW. Fails closed and is deliberate (the summary at 82-85 says so); the defect is only that the sentence
goes on being reported as the present state and does not say a restart is needed.

Services/VaultConnectionSettings.cs
   79:         _read = new Lazy<VaultConnectionRead>(() => ReadFile(filePath), LazyThreadSafetyMode.ExecutionAndPublication);
   86:     public VaultConnectionRead Read() => _read.Value;
   94:             if (!File.Exists(path))
   95:                 return VaultConnectionRead.Refused(FileMissing);
   97:             text = File.ReadAllText(path);
   99:         catch (Exception)
  100:         {
  101:             return VaultConnectionRead.Refused(FileUnreadable);
  102:         }
Sequence: the first secret read after start; File.ReadAllText THROWS (a sharing violation, a scanner holding the
file) and the catch at 99 turns it into the refusal - or the file is not there yet and 94-95 RETURNS EARLY. The Lazy
keeps that answer. Every later read gets it back and DelineaService.cs:153 logs it again:
  153:         _logger.LogError("No secret was read for secret {SecretId}: {Refusal}", secretId, refusal);
Reported, on every read until the pool recycles: "The vault connection file vault-connection.json could not be read"
/ "is not in the application's folder". True after the first read: the file is there and readable; it is simply never
read again. The other refusal of this kind does say what to do (DelineaService.cs:161 "... Restart the application.").
This is a state write (the cached answer) reached on a failure path - failure class 1 in shape - with a transient
cause made permanent.

F4. The deploy script, the installer, the test tool and the settings sample still write and describe vault settings
    the application no longer reads
Severity: LOW as the range stands (nothing is half-written and the application fails closed); it is the one place in
this review where an operator is told something took effect, or tells the tool something, that has no effect. None of
these files is changed by the range; the range is what made them wrong. I cannot see whether a later change retires
them.

At HEAD no application code reads Delinea:SecretServerUrl, Delinea:CredentialTarget or Delinea:PlatformTokenUrl
(`git grep` for "Delinea:" and for the three names outside tests, docs and scripts finds none; Services/VaultSettings.cs
is deleted; Program.cs:233-234 registers VaultConnectionSettings, which reads vault-connection.json only).

deploy.ps1
   28:     [string]$DelineaTargetName = "Delinea_Client",
   92:     return "-DelineaPlatformTokenUrl was given, but this run keeps the existing $SettingsPath, so the setting was NOT applied and this instance still logs in to the vault the way that file says. To move it to the Delinea Platform, add Delinea:PlatformTokenUrl to that file by hand (README, 'Delinea Platform login') and recycle the app pool."
 1532:                     SecretServerUrl = $DelineaUrl
 1533:                     CredentialTarget = $DelineaTargetName
 1570:             if ($DelineaPlatformTokenUrl) { $config.Delinea.PlatformTokenUrl = $DelineaPlatformTokenUrl.Trim() }
 1576:                 Write-Success "appsettings.json generated"
tools/Install-ExchangeAdminWeb.ps1
  102:     [string]$DelineaCredentialTarget = "Delinea_Client",
  391:     (the same warning sentence as deploy.ps1:92)
  624:             SecretServerUrl = $DelineaUrl
  625:             CredentialTarget = $DelineaCredentialTarget
  647:     # PlatformCutover: only when a Platform token address was given; without it the generated
  648:     # file is byte-identical to before and the app uses the Secret Server login.
  650:         $settings.Delinea.PlatformTokenUrl = $DelineaPlatformTokenUrl.Trim()
tools/test-delinea.ps1
    6:     Two logins, chosen the way the app chooses:
    8:       - Without -PlatformTokenUrl: the Secret Server login at <ServerUrl>/oauth2/token and the
appsettings.json.sample
   76:   "_DelineaPlatformNote": "... Without PlatformTokenUrl the app uses the Secret Server login. ..."
   79:     "CredentialTarget": "Delinea_Client"

Sequence: an operator installs or deploys with -DelineaUrl, -DelineaTargetName/-DelineaCredentialTarget or
-DelineaPlatformTokenUrl. The script validates them (Install-ExchangeAdminWeb.ps1:153-157 even refuses a token
address without a vault address), writes them into appsettings.json and ends with its success line. No mechanism
fails: the values are simply never read. Reported: a generated settings file carrying the vault address, the stored
credential's name and the login; on an upgrade, a warning that "this instance still logs in to the vault the way that
file says" with the instruction to add Delinea:PlatformTokenUrl by hand. True: the instance logs in to the address in
vault-connection.json with the login stored under "Delinea_Platform_Client" (vault-connection.json:4), whatever the
script was given or the file says; an operator who stores the login under the name he passed (default
"Delinea_Client") gets NoStoredLogin, and one who meant to point an instance at another vault has not.

F5. Admin Settings, both secret IDs changed in one save: when the first is not written and the second is, the status
    line says only what failed
Severity: LOW. The status is shown as an error, nothing false is said, and each write has its own audit row; the line
leaves out a part that did save. Not changed by the range (it only took the fallback caption out of this page); it is
on the save path the range re-keys, so it is recorded here.

Components/Pages/AdminSettings.razor
 1963:             var (secretFailure, secretRefused) = secretChanged
 1964:                 ? await SaveDirectoryReadSecretAsync(loadedSecretId, secretId, ip, performedBy, authority)
 1970:             else if (graphSecretChanged)
 1977:                 var (graphFailure, _) = await SaveGraphReadSecretAsync(loadedGraphSecretId, graphSecretId, ip, performedBy, authority, savedBefore);
 1978:                 if (graphFailure is not null)
 1979:                     secretFailure = secretFailure is null ? graphFailure : secretFailure + " " + graphFailure;
 1991:                 statusMessage = secretFailure;
Sequence: the rules save; the Directory Read ID's write THROWS (a busy store) or comes back ConcurrentChange, and
SaveDirectoryReadSecretAsync returns its sentence with PermissionRefused false (2055, 2080-2082); the Graph ID's write
is then attempted and succeeds, returning null (2146); 1978 is false and secretFailure is left as it was. Reported:
"The protection rules were saved and are in effect, but the directory-read credential (Delinea Secret ID) was not
saved: ... Save again to retry it." True: the rules AND the Graph Directory Read ID were saved; only the Directory
Read ID was not. The page's own baseline is right (2143), so a second Save writes only what is owed.

======================================================================================================================
TRACED AND FOUND SOUND
======================================================================================================================

1. The vault client's record and what it keeps (Services/DelineaService.cs).
   - Worked is recorded only after the response is parsed and, for a credential, after Username, Password and Domain
     are all present (331; 447-448). Keep runs only on that path (447). No Record precedes its outcome.
   - Every failure path that reached the session records: no stored login (269), a status that is not success
     (314, 396), an incomplete secret (431, 441), a body that is not JSON (343, 462), anything else thrown (350, 471).
     Every credential failure path also drops what was kept for that ID (367, 392, 427, 437, 458, 467).
   - A token is stored only after ReadTokenResponse returned one (615-617, 632-635); a refused login or an answer that
     is not a token THROWS before either field is written. TokenLock.WaitAsync is outside the try (580), so a cancelled
     wait releases nothing; inside, the finally always releases (642-645).
   - A connection that cannot be used refuses before anything kept is served and before the credential store is read
     (358-363, 280-284): CurrentSession returns null at 156 ahead of Kept at 362. LastRead() answers null for that
     connection (182-186), so a refusal before a session exists cannot show an older Worked.
   - The session is created once by compare-and-swap (142); a connection that differs is refused, not switched to
     (143-146). In production the connection cannot differ: VaultConnectionSettings.Read is one cached answer.
   - A kept credential dropped by a concurrent failed read of the same ID (Forget) costs one more fetch and is never
     the wrong way round; Kept removes only the entry it looked at (486).
   - DelineaService is one singleton (Program.cs:385), so the session, the token, the kept credentials and the record
     are one per process.
2. The secret-ID key. ModuleConfigService.cs:77 and 90 read the Platform key and nothing else; ModuleCatalog.cs:40-51
   re-keys each secret-ID field once, keeping its label, help and Required; every read of a secret ID in services goes
   through GetSecretId with the declared key (no caller passes an already-prefixed key, none reads a "...SecretId"
   value from the dictionary directly - checked by grep), and both Admin Settings IDs are shown, compared, written and
   audited under ProtectedPrincipalService.DirectoryReadSecretKey / GraphDirectoryReadSecretKey (401, 404; 2215, 2251,
   2263, 2279, 2291, 2301; AdminSettings.razor 2008-2009, 2095-2096). IsModuleConfigured (ModuleConfigService.cs:104-113)
   checks the same key the resolver reads. Nothing at HEAD reads, writes, renames or deletes a declared key:
   RemapKey and MigrateGraphSecretKeys are gone with their call in Program.cs, and no schema step touches the keys.
   So there is no half-renamed state, and an older build on the same database reads what it read before.
3. The saves themselves (unchanged by the range, read because the question names them). A Module Config or Admin
   Settings secret-ID write is one transaction decided under the write lock against the value the page loaded
   (ModuleConfigService.cs:198-260; ModuleConfigRepository.cs:124-155): a store that cannot be read, a value changed
   elsewhere, or a failed write stores nothing and is reported as a refusal; "already applied" writes nothing and is
   audited as that. On Admin Settings both IDs are compared before the rules are written (1849-1890), a write that
   fails after the rules is reported as "rules saved, ID not saved" under the ID's own section (2040-2056, 2075-2083),
   and the success line is reached only when no part failed (1982-1988). Two saves racing end as one Saved and one
   ConcurrentChange.
4. Callers and "no credential". Read at HEAD: ModuleCredentialService.cs:60-104, GraphClientFactory.cs (GetClientAsync,
   fetch at 112), ProtectedPrincipalService.cs:635-637, 800-805, 1623-1628, 1706-1708, 2536-2541,
   PermissionValidator.cs:1756-1785, GraphOnPremisesSidSource.cs:398-435, EmergencyDisableService.cs:1215-1256,
   3830-3843, 4193-4195, DelegationReportService.cs:129-149 and 176-210. Each turns a missing ID or a null from the
   vault into a refusal, a FAILED step, "unavailable" or a stated "not configured"; none reports success. With the
   appsettings fallback gone, GetDirectoryReadSecretId() answering null refuses at each call site read (the five in
   ProtectedPrincipalService and PermissionValidator.cs:1765; PermissionValidator.cs:496 only picks a message by it).
   The roughly twenty other call sites of GetCredentialsAsync / LookupCredentialsAsync / GetClientAsync are not changed
   by the range and were not each traced to their final verdict.
5. The shipped file. vault-connection.json holds three values that pass Parse's rules; the csproj names it for every
   publish (45-46); a file that is missing, unreadable, not an object, or short of a value is a refusal with its own
   sentence and never a default (VaultConnectionSettings.cs:88-135).

LIMITS
Read-only and by reading alone: F1's interleavings are derived from the code, not observed. I did not read the plan,
the state, the decisions or any earlier review, so I cannot say which of these are already known or accepted.
