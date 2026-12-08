# The Platform-only vault change, the core (ff5d661e..f91287a1) - same-family review, 2026-12-08

One Fable agent (the author Opus), read-only, blind, read by git only; the defect hunt. The Codex harness could not
run. The prompt is the scratchpad's `codex\plat-core-prompt.txt`. Triage: `reviewer-comparison.md`. The report follows
verbatim.

---

# Blind defect-hunt review - feat/platform-only, ff5d661e..f91287a1

## Capability proof

1. First heading of `git show f91287a1:AGENTS.md`: `# Agent Guidance`
2. `git rev-parse f91287a1`: `f91287a152c6a1099ea5842c55fb1f09b9c3408f`

## Scope and method

Range: 4 commits (0d72366a, 0817d62a, cbb6c1cc, f91287a1), 132 files, +1659 / -1643. Reviewed as it stands at HEAD,
read with git only from D:\source\ExchangeAdminWeb (`git log`, `git diff`, `git show <rev>:<path>`, `git grep <rev>`,
`git ls-tree`, plus one `git worktree list` to learn where worktrees sit - no worktree was entered). Nothing was built,
run, tested, checked out or written apart from this report. Not read: .agents/state.md, .agents/token-log.md,
.agents/decisions.md, .agents/review/*, docs/*-Plan.md, docs/history/*. Two public sources were fetched to check
claims (dotnet/runtime `JsonReaderHelper.Unescaping.cs`; dotnet/sdk Web SDK props); nothing about this project was sent.

Review type: same-family (a Claude model), blind.

## Verdict

No CRITICAL and no HIGH finding. One MEDIUM (audit section names), ten LOW. The core of the order is met: every
secret ID is read through one resolver under its `Platform...` key, no code path reads, writes, renames or deletes a
declared (old) key, nothing falls back to appsettings.json, no constructor or start-up step reads the file or the
credential store, and a missing/invalid file refuses every read without stopping the application. The findings are
about the audit interface, edge semantics of the lazy read, reporting robustness, and tests.

---

## Findings

### F1 - MEDIUM - The two Directory Read audit section names are renamed; the old names can no longer be emitted

Severity reason: the brief's own invariant ("no action, category or section name may be renamed or dropped by this
range"). Nothing is lost from the directory or the vault; what is lost is continuity of a published audit key.

Evidence (HEAD):

- `Components/Pages/AdminSettings.razor:2007-2009`
  `// The section the secret's audit rows carry: the module and the key that is written, its Platform key.`
  `private string SecretSection =>`
  `    $"{ProtectedPrincipalService.ProtectedPrincipalsModuleKey}:{ProtectedPrincipalService.DirectoryReadSecretKey}";`
- `Components/Pages/AdminSettings.razor:2094-2096` - the same for `GraphSecretSection` / `GraphDirectoryReadSecretKey`.
- `Services/ProtectedPrincipalService.cs:401,404` - `DirectoryReadSecretKey => _moduleConfig.SecretIdKey(DirectoryReadSecretConfigKey)`,
  and `Services/ModuleConfigService.cs:77` - `SecretIdKey(string key) => ModuleCatalog.PlatformSecretIdKey(key)`: now unconditional.
- At BASE the comment over `SecretSection` read: "PlatformCutover: on a Platform instance that key is the Platform
  counterpart; after the cutover this is a constant again." The range makes the Platform form permanent instead.
- The range rewrote every test pin of the old names: at BASE `"ProtectedPrincipals:DirectoryReadSecretId"` was asserted in
  SettingsConnectionAndSecretSaveTests.cs:34, SettingsSaveStoreCheckTests.cs:215 and :239, SettingsStoreBusyTests.cs:358,
  SettingsWholeProtectedSaveTests.cs:24, and `"ProtectedPrincipals:GraphDirectoryReadSecretId"` in
  AdminSettingsGraphSecretTests.cs:17; at HEAD all six are `"ProtectedPrincipals:" + StoredKey.DirectoryRead` /
  `StoredKey.GraphDirectoryRead`, and AdminSettingsSecretAuditKeyTests.cs:69, :92, :108 now assert
  `Assert.DoesNotContain(records, r => Text(r, "section") is OldSection or OldGraphSection);` for every case.

Trigger: any save of either Directory Read ID on Admin Settings - success, refusal (permission, ConcurrentChange,
StoreCorrupt, StoreBusy) or failure.

Predicted failure: the rows are filed under `ProtectedPrincipals:PlatformDirectoryReadSecretId` and
`ProtectedPrincipals:PlatformGraphDirectoryReadSecretId`. Anything that reads the audit log by the previously pinned
names `ProtectedPrincipals:DirectoryReadSecretId` / `ProtectedPrincipals:GraphDirectoryReadSecretId` matches nothing
from this build, and the history of one setting is split across two section names (the older build on the same server
goes on filing under the old names). Nuance: the Platform form already existed at BASE for an instance that had
`Delinea:PlatformTokenUrl`, so for an instance already on the Platform nothing moves; what this range does is make the
plain form unproducible and pin that in tests.

What a secret-ID save records now (exactly):

- Admin Settings, Directory Read ID: one row per ID, `action=UpdateSectionAccess`, `category=AdminSettings`,
  `section=ProtectedPrincipals:PlatformDirectoryReadSecretId` (Graph: `...:PlatformGraphDirectoryReadSecretId`),
  `result=Success`, `removed=[old ID]`, `added=[new ID]` (trimmed; an empty value contributes nothing), plus
  `alreadyApplied` when the row already held the wanted value. Refused and failed attempts carry the same section.
- Module Config, a module's secret ID: one row, same action and category, `section=ModuleConfig:<moduleId>` (unchanged),
  `removed=["PlatformDelineaSecretId=<old>"]`, `added=["PlatformDelineaSecretId=<new>"]` (or `PlatformGraphDelineaSecretId=`);
  the ID is not masked (it is not a secret field). Action, category and section are unchanged there; only the key text
  inside added/removed is the Platform key.

Better approach: keep the section a constant built from the declared name
(`ProtectedPrincipals:DirectoryReadSecretId`, `ProtectedPrincipals:GraphDirectoryReadSecretId`) and add the stored key
as a new field of the row (an addition to the interface), or record an explicit owner ruling that the Platform names
are the published ones and say so where the audit sections are documented.

### F2 - LOW - A first read that fails for a passing reason is kept for the life of the process, and the sentence does not say a restart is needed

Evidence: `Services/VaultConnectionSettings.cs:79`
`_read = new Lazy<VaultConnectionRead>(() => ReadFile(filePath), LazyThreadSafetyMode.ExecutionAndPublication);`
and `:92-102`
`if (!File.Exists(path)) return VaultConnectionRead.Refused(FileMissing);` / `text = File.ReadAllText(path);` /
`catch (Exception) { return VaultConnectionRead.Refused(FileUnreadable); }`

Trigger: at the process's first secret read the file is momentarily locked (a scanner or backup holding it without
read sharing), not yet readable by the pool identity, or absent and put back afterwards.

Predicted failure: the refusal is a value, so `Lazy` keeps it; every secret read then refuses - and every
protection-checked write with it - until the app pool is recycled, although the file is fine. The logged sentence
("...could not be read, so no secret is read.") gives no hint that correcting the cause is not enough; only
`ConnectionChanged` says "Restart the application." Also `File.Exists` answers false for a path the identity may not
see, so an access problem is reported as "is not in the application's folder". "Once per process" is the owner's
order, so this is its consequence rather than a breach; the deploy scripts stop the pool around the mirror, which
makes the window small.

Better approach: either keep only a successful read or a refusal about the file's content, and re-read a
missing/unreadable file on the next secret read; or keep the order literally and add "Recycle the application after
correcting it" to the three file-level sentences.

### F3 - LOW - `VaultConnectionSettings.Read()` can throw, against its own contract, and the throw is cached

Evidence: `Services/VaultConnectionSettings.cs:83-86` "...its answer kept for the life of the process; this never
throws." / `public VaultConnectionRead Read() => _read.Value;`; `:104` `return Parse(text);` (outside the `try`);
`:129` `catch (JsonException)` (the only catch in `Parse`); `:144` `? new FileValue(true, true, value.GetString())`.

Trigger: a string value in the file with an unpaired UTF-16 surrogate escape, e.g. `"TokenUrl": "\ud800"`.
`JsonDocument.Parse` accepts it; `JsonElement.GetString()` throws `InvalidOperationException` (checked against
dotnet/runtime `JsonReaderHelper.Unescaping.cs`: `ThrowInvalidOperationException_ReadInvalidUTF16` /
`_ReadIncompleteUTF16`). It is not a `JsonException`, leaves `Parse`, leaves `ReadFile`, and
`LazyThreadSafetyMode.ExecutionAndPublication` caches the exception: every later `Read()` rethrows it.

Predicted failure: secret reads still refuse, because `DelineaService.ReadConnection` (`Services/DelineaService.cs:163-173`)
catches it and answers `FileUnreadable`. But any caller that takes the documented contract at its word and calls
`settings.Read()` directly - the read-only status on Admin Settings in the later range is the obvious one - gets an
exception while a page renders. Unlikely input (the shipped file is tracked and tested), real contract breach.

Better approach: move `Parse(text)` inside the `try` in `ReadFile`, or catch `Exception` in `Parse` and answer
`FileNotJson`; add the case to the `Refusals` theory.

### F4 - LOW - The report of a refusal is not guarded, so a logging provider that throws turns a refused read into an exception

Evidence: `Services/DelineaService.cs:153-155` (in `CurrentSession`)
`_logger.LogError("No secret was read for secret {SecretId}: {Refusal}", secretId, refusal);`
`_extLog.Write(LogEventLevel.Error, "Vault connection refused", "Delinea", ...);`
`_operationTrace.Step(traceStep, "Failed", backend: "Delinea", ...);`
called from `:280` and `:358`, both before the method's `try`; the same shape in `EnsureStoredLogin` (`:264-268`),
called at `:283` and `:365`, also before the `try`. The class summary (`:31-36`) promises "a refused read (null),
never an exception".

Trigger: a logger provider, the extended log or the trace writer throws while the refusal is reported (the class of
fault this repository has already repaired elsewhere with `ReportSafely`).

Predicted failure: the read throws instead of returning null. It still yields no secret (fail closed), but a caller
that handles null and not an exception shows an error page instead of its refusal.

Better approach: wrap the three report calls in one guarded helper, as `ModuleConfigService.ReportSafely` does.

### F5 - LOW - The recorded outcome says "the vault did not return the secret" for failures that happened at the login

Evidence: `Services/DelineaService.cs:192-193`
`private static VaultReadOutcome FailureOf(Exception ex) =>`
`    ex is TokenNotIssuedException ? VaultReadOutcome.LoginNotAccepted : VaultReadOutcome.SecretNotReturned;`
used at `:350` and `:471`.

Trigger: the token request itself fails with anything but a refusal - DNS, TLS, proxy, a timeout at `:599`
(`HttpRequestException` / `TaskCanceledException`), or a token error body whose `error` member is not text (`:534`
`return error.GetString() ?? "unknown";` throws `InvalidOperationException`, which the `catch (JsonException)` there
does not take).

Predicted failure: `Record(session, SecretNotReturned)` although no secret was asked for; whatever shows the last
read will point the administrator at the secret or its permissions when the token address could not be reached.
(Separate from the already-known `LastRead()` reading the connection.)

Better approach: record by phase - a flag set once a token is in hand - or add an outcome for "the Platform could
not be reached"; make `GetOAuthErrorCode` total (`ValueKind == String` before `GetString`).

### F6 - LOW - `InvalidateToken` runs outside the token lock (left, not added)

Evidence: `Services/DelineaService.cs:302` and `:383` `InvalidateToken(session);` outside `TokenLock`; `:572-576`
`session.AccessToken = null; session.TokenExpiry = DateTime.MinValue;`; `:589`
`if (!string.IsNullOrEmpty(session.AccessToken) && DateTime.UtcNow < session.TokenExpiry.AddMinutes(-5))`.

Trigger: one read gets 401/403 for its secret while another read is inside `GetAccessTokenAsync`. A 403 for one
secret the Platform client may not view is enough - likelier now, since an old-vault ID typed into the one box is
exactly that.

Predicted failure: (a) the second reader sees the old token as non-empty, then `TokenExpiry == DateTime.MinValue`,
and `AddMinutes(-5)` throws `ArgumentOutOfRangeException`; its read ends in the generic catch as a failed read, which
for the protected-principal check starts the credential-failure back-off; or (b) it returns a null token and spends a
round trip on a 401. Also every read of a forbidden ID discards the process-wide token and logs in again. Fails
closed; costs spurious refusals and logins. Same shape as BASE.

Better approach: invalidate under `TokenLock`, and only when the cached token is still the one that was refused.

### F7 - LOW - The address rules pin where the stored login is sent, but the client follows redirects (left, not added)

Evidence: `Services/DelineaService.cs:75` `_httpClient = httpClientFactory.CreateClient();` (default handler,
automatic redirects on) and `:599`, `:611` `_httpClient.PostAsync(session.Connection.TokenUrl, TokenRequestBody(session), ...)`;
against `Services/VaultConnectionSettings.cs:150-151` "An address is taken only whole ... because the token address is
sent the stored login and the vault address the token."

Trigger: the token address answers 307/308 with a Location on another https host.

Predicted failure: the form, client secret included, is re-posted to that host. (The bearer header is dropped on a
redirect by .NET; the form body is not.) Requires the Platform, or something in front of it, to redirect - low
likelihood, and the same at BASE.

Better approach: a named client for the vault with `AllowAutoRedirect = false`, and a redirect treated as a refused
login.

### F8 - LOW - `TheShippedValues_AreWrittenInNoOtherFile` reads the working tree, not the tracked files, and exempts more than its name says

Evidence: `ExchangeAdminWeb.Tests/VaultConnectionSettingsTests.cs:262-290` walks `Directory.GetFiles` from the first
ancestor holding `ExchangeAdminWeb.csproj` (`:201-210`, `:296-321`); skips only
`[".git", "bin", "obj", ".vs", "TestResults", "_not_for_github", "node_modules"]` (`:249`), top-level `.agents` and
`docs/history` (`:308-309`); allow-list `:253-259`:
`"README.md", ...DelineaPlatform-Plan.md, ...PlatformOnlyVault-Plan.md, Path.Combine("tests", "ps", "DeployInvariants.Tests.ps1")`.

Three consequences:

1. It reads files of the machine it runs on. `.gitignore` lists `appsettings.json` and `appsettings.Development.json`
   ("Sensitive configuration"); a checkout that still has one naming the Platform vault or token host (the keys the
   old build read) fails this test, on that machine only. A real, ignored file of an instance decides a unit test.
2. It is narrower than "no other tracked file": files without one of the listed extensions, everything under
   `.agents` and `docs/history`, are never looked at. (The subject of commit 2b3c1ac1 says the addresses are already in
   the history notes; I did not read those files, so that is unverified here.)
3. The third value is in two other tracked files and the test allows it: `Delinea_Platform_Client` in
   `tests/ps/DeployInvariants.Tests.ps1:3508` and `:3512` and in `README.md:3514`. By the brief's rule ("any OTHER file
   holding those values is" a finding) these are findings; both predate the range. The two addresses are in no other
   file I was allowed to read (grep of HEAD minus the barred paths: `vault-connection.json` only).

Better approach: enumerate `git ls-files` (or a checked-in list) rather than the disk; change the Pester fixture to a
made-up name so the allow-list shrinks to the documents; state the exemptions in the test's name or message.

### F9 - LOW - Source-text tests that a rename or a second site would satisfy

Evidence and what each misses:

- `ExchangeAdminWeb.Tests/DelineaVaultClientTests.cs:775-791` `NoSourceRemapsAKey_AndTheRepositoryHasOneDelete`:
  `text.Contains("RemapKey(")`, `text.Contains("MigrateGraphSecretKeys")`,
  `Assert.Single(Regex.Matches(repository, "DELETE FROM module_config"))`. A remap under any other name, a DELETE in
  another file, or one spelled with different spacing, passes. The behaviour is pinned properly elsewhere
  (`SavingTheIdsOnBothPages_LeavesTheOldKeysRowsAsTheyWere` compares value and `updated_at` of the old rows), but
  nothing pins "start-up leaves the old rows as they were" by behaviour.
- `ExchangeAdminWeb.Tests/VaultConnectionSettingsTests.cs:227-241` `TheShippedFile_IsPublished_AndCopiedToTheBuildOutput`
  reads the attributes of the csproj XML; it does not evaluate the project or look at a publish. A later
  `<Content Update=... CopyToPublishDirectory="Never">`, a `Condition`, or a second item spelled `.\vault-connection.json`
  leaves it green. Its build-output half is real.
- `DelineaVaultClientTests.cs:154-161` and `:262-269` count the words `ReadCredential`, `DelineaService`,
  `VaultConnectionSettings` in source text; the second half of the container test (a real container over an empty
  content root) is the part that bites.

Better approach: for the start-up claim, build the services the way Program.cs does over a database holding old
rows and compare the rows before and after; for the publish claim, a CI step that publishes and asserts the file is at
the root of the output once.

### F10 - LOW - The set-up scripts and the sample still write, validate and warn about settings the application no longer reads

Evidence (HEAD, none of it touched by the range): `deploy.ps1:27-28`, `:79-92`, `:517-518`, `:752-754`, `:1169-1170`,
`:1570`; `tools/Install-ExchangeAdminWeb.ps1:102-105`, `:147-157`, `:378-391`, `:647-650`, `:883`;
`appsettings.json.sample:76-79`; `tools/test-delinea.ps1:8-10`. For example `tools/Install-ExchangeAdminWeb.ps1:391`:
"...so the setting was NOT applied and this instance still logs in to the vault the way that file says. To move it to
the Delinea Platform, add Delinea:PlatformTokenUrl to that file by hand (README, 'Delinea Platform login') and recycle
the app pool."

Trigger: an install or deploy given `-DelineaUrl`, `-DelineaPlatformTokenUrl`, `-DelineaCredentialTarget` /
`-DelineaTargetName`.

Predicted failure: nothing breaks - the keys are inert - but the operator is told the file decides the login, is told
to add a key that does nothing, is refused for a rule "the app applies at start-up" that no longer exists, and is
offered `Delinea_Client` as the stored-login name when the build reads `Delinea_Platform_Client` from its own file. If
this is already the subject of the later range or of another branch, discount it; it is listed because the brief's
"not in this range" list names the README and the developer docs, not the scripts.

Better approach: remove the three parameters and their warning (with their Pester pins) in the same work stream that
rewrites the README section.

### F11 - LOW - `IsSecretIdField` is an exact two-name match, with no guard for a third name

Evidence: `Modules/ModuleCatalog.cs:54-55`
`internal static bool IsSecretIdField(ModuleConfigField field) => field.Key is "DelineaSecretId" or "GraphDelineaSecretId";`
and `Services/ModuleConfigService.cs:89-90` `values.TryGetValue(SecretIdKey(key), ...)` (always prefixes).
`EverySecretIdField_IsOneBox_...` (DelineaVaultClientTests.cs:741-771) looks only for those two names.

Trigger: a future descriptor that declares a secret ID under another key (the catalog once had `OnPremDelineaSecretId`),
or a caller that hands the resolver a catalog field's key, which is already prefixed.

Predicted failure: stored under the declared key by Module Config, read under `Platform<key>` (or `PlatformPlatform...`)
by the resolver: the module is "not configured" for ever. Fails closed, never the wrong vault. Not reachable at HEAD -
every catalog key ending in `SecretId` is one of the two.

Better approach: a catalog test that every field whose key ends in `SecretId` is re-keyed, and `SecretIdKey` refusing
a key that already starts with `Platform`.

### Notes, not findings

- `Services/DelineaService.cs:160-161` `ConnectionChanged` cannot fire in production: the public constructor hands
  `settings.Read`, which returns the one cached `VaultConnectionRead` for the life of the process, so
  `session.Connection == connection` always holds. It is reachable only through the test constructor. It cannot wedge
  the process.
- `Services/ProtectedPrincipalService.cs:225,374`: `_config` is now assigned and never read.
- The stored login is read from the credential store once per session and then kept in memory
  (`EnsureStoredLogin`, `:257-260`); removing or changing it in Credential Manager takes effect only when the Platform
  refuses the old one or the pool recycles. Same at BASE (it was read in the constructor).
- `ModuleConfigService.ImportLegacyConfig` (constructor, unchanged) can still insert declared-key rows, but only for a
  module that has no rows at all and only from a legacy JSON file in this instance's own `config` folder.

---

## What was checked and found sound

1. The wrong secret or the wrong vault.
   - Every caller of `DelineaService.GetCredentialsBySecretIdAsync` / `GetSecretFieldsAsync` gets its ID from
     `ModuleConfigService.GetSecretId` (CloudPasswordReset, CloudSignIn, DefenderEndpointDevice, Dhcp, EmergencyDisable,
     GraphClientFactory, GraphOnPremisesSidSource, ModuleCredentialService, Comms10k, PermissionValidator and
     ProtectedPrincipalService through `GetDirectoryReadSecretId`). No literal-key read of a secret ID remains in
     Services, Components, Program.cs or Modules; `SharedPieceTripwireTests.NoReader_ReadsASecretIdSettingItself` now has
     an empty allow-list.
   - Stored key and read key agree: Module Config stores under the catalog field's key (`"Platform" + declared`, set once
     in `WithPlatformSecretIdKeys`), the resolver reads `PlatformSecretIdKey(declared)`; Admin Settings stores and shows
     `DirectoryReadSecretKey` / `GraphDirectoryReadSecretKey`, the lookups read the same through the resolver.
     `IsModuleConfigured` uses the re-keyed field.
   - No C# or Razor source reads `Delinea:*` or `Security:ProtectedPrincipalDirectoryReadSecretId`.
   - Tests: `ModuleSecretIdResolverTests.Store` and a few others seed through `ModuleCatalog.PlatformSecretIdKey` or
     `ProtectedPrincipals.DirectoryReadSecretKey` - the helper the code reads through - but the mapping is pinned by
     literals elsewhere (`StoredKey` constants; `TheResolver_ReadsThePlatformKeyOnly_AndNeverFallsBackToTheDeclaredKey`
     with the four pairs spelled out; old-key-only cases answering "not configured" with no request sent).
2. The old rows and the other build.
   - The only `DELETE FROM module_config` is `ModuleConfigRepository.SaveModule` (`:83-97`), internal, reached only from
     the internal `SaveModuleConfig` test fixture. Module Config saves only the keys whose value differs from what the
     page loaded (`ChangedConfigKeys`, compare-under-lock in `UpdateModuleIf`); an old key is not a field, cannot be
     edited, and is never in the write. Admin Settings writes the two Platform keys only. No start-up step writes
     module config; `RemapKey` and `MigrateGraphSecretKeys` are gone and nothing took their place; no schema step was added.
   - This build writes only `Platform...` rows in addition to what it wrote before; an older build either shows them as its
     optional second box or does not know them. Nothing it reads under a declared key is touched.
3. Fail closed.
   - No fallback: no appsettings read, no default credential name (`CredentialTarget` must be present and non-blank), no
     default address. A refusal is reached before the kept credential, the stored login and the network
     (`CurrentSession` first in both reads).
   - Constructors: `VaultConnectionSettings` builds a `Lazy` and reads nothing; `DelineaService` only creates its
     `HttpClient`; `Program.cs` registers both by type and resolves neither. No hosted service or page-opening path in
     the range reads the file or the credential store. `CredentialManagerService.ReadCredential` swallows its own
     failures.
   - Lazy semantics: `ExecutionAndPublication`, one read under the lock, thread-safe; a refusal is cached as a value
     (F2), an exception would be cached too (F3).
4. The protected-principal check. `GetDirectoryReadSecretId()` is now the resolver alone; with no Platform ID it is
   null, and each of its five users answers unavailable / check-failed / not-run (`ProtectedPrincipalService.cs:635`,
   `:800`, `:1623`, `:1706`, `:2536`; `PermissionValidator.cs:495-496`, `:1758-1767`). The appsettings fallback and
   `FallbackInEffect` are gone with their caption. No module service was touched by the range, so the three scoped
   exemptions (Self-Service Groups, Comms-10k, Conference Rooms) are neither widened nor narrowed.
5. The requests. Token: POST to `TokenUrl` exactly as the file gives it (trimmed), form
   `grant_type=client_credentials&scope=xpmheadless&client_id=<as stored>&client_secret=...`, no prefix. Secret:
   `GET <VaultUrl without trailing slashes>/api/v2/secrets/<id>`, `Authorization: Bearer`, `Accept: application/json`.
   Token kept until five minutes before expiry, taken under `TokenLock`, released in `finally`, cancellation checked
   after the wait. Logs, extended log and trace carry the secret ID, the credential name, statuses and the OAuth `error`
   code only; parser messages are not logged; no client secret, token, secret value or response body reaches them
   (pinned by `NoSecret_Token_OrResponseBody_IsInAnyLogLine`).
7. The file and the build. `ExchangeAdminWeb.csproj:45-46`: `Content Remove` then one `Content Include` with
   `CopyToPublishDirectory="Always" CopyToOutputDirectory="PreserveNewest"` - one item, so no duplicate-item or
   duplicate-publish-path error, and no other default content item is removed. The file is read from
   `Path.Combine(environment.ContentRootPath, FileName)` and nowhere else. `deploy.ps1:1141-1147` and `:1495-1501`,
   `tools/promote-dev-to-prod.ps1:548-554` and `tools/Install-ExchangeAdminWeb.ps1:1340-1346` mirror with
   `/MIR /XF appsettings*.json /XD logs config`: the file is copied, nothing excludes, deletes or refuses it, and no
   script names it. The shipped file passes its own rules.
8. Audit. No action or category changed (`UpdateSectionAccess`, `AdminSettings`); `ModuleConfig:<moduleId>` unchanged;
   the two Directory Read sections are F1.
9. Tests. Deleted tests had deleted subjects (the start-up remap and its repository method, the old-vault login, the
   start-up settings read, the appsettings fallback and its caption); every Platform case of the old
   `DelineaPlatformTests` is carried into `DelineaVaultClientTests`. No test reaches the real credential store: the
   test constructor defaults to "nothing stored", and the three tests that use the public constructor refuse at the
   connection before the store is asked. No test reaches the network: handlers are stubs, addresses are
   `example.test` / `.invalid`.

## What could not be confirmed without running it

- That `dotnet publish` puts `vault-connection.json` at the root of the output exactly once (read from the csproj and
  the SDK's rules, not run), and that a real deploy, promotion or install mirrors it.
- That the suite, the format check, PSScriptAnalyzer and Pester pass at HEAD.
- That the Platform accepts the two requests as built, and what status it answers for a secret the client may not view.
- Whether any checkout on this host holds an ignored `appsettings.json` naming the vault hosts (F8, point 1).
- The contents of `.agents` and `docs/history` with respect to the shipped addresses (barred from this review).
- The `InvalidOperationException` in F3 was confirmed by reading dotnet/runtime, not by running it.
