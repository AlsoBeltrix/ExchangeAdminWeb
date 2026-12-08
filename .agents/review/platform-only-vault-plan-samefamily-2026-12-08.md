# The plan for the Platform-only vault (36a05455) - same-family review, 2026-12-08

One Opus agent (the author Fable), read-only, blind, one pass on a short clock. The Codex harness could not run.
The prompt is the scratchpad's `codex\plat-plan-review-prompt.txt`. Triage: `reviewer-comparison.md`. The report
follows verbatim.

---

BLIND REVIEW - docs/PlatformOnlyVault-Plan.md at 36a05455 (branch feat/platform-only, worktree D:\source\ExchangeAdminWeb-wt\plat)
Reviewer: Claude (same-family fallback; read-only; nothing built, run or changed; nothing contacted)

CAPABILITY PROOF
(1) First heading of AGENTS.md: "# Agent Guidance"
(2) git rev-parse 36a05455: 36a054557e437c246cb9c59ac3887de2bb56287e

VERDICT
No CRITICAL found. Prod is safe through the shared database as the plan is written. Two HIGH findings. One is the
security cost of moving the vault connection onto a web page. The other is a prerequisite for tomorrow that the Exec
summary leaves out. Four MEDIUM and five LOW. The Exec summary needs two lines added before the owner approves it.

======================================================================
FINDINGS
======================================================================

H1. The Vault tab lets any Admin Settings holder send the vault's master login to an address of their choosing
Severity: HIGH. This changes a trust boundary, and the Exec summary does not tell the owner. Today, redirecting the
vault login takes write access to the server's appsettings.json. Under the plan it takes membership of the
AdminSettings policy. Approving the plan approves that change without the owner seeing it.
Plan: 3.3 ("None of the three is a secret: an address with a user name or password in it is refused before the write"),
3.4, 5 ("Prod and dev then use the same vault connection"), Exec summary bullet 3.
Evidence:
- The token request carries the stored client secret: DelineaService.cs:123-131 (client_id = _apiUsername, client_secret =
  _apiKey) is POSTed to _tokenUrl. Under the plan, _tokenUrl becomes whatever the Vault tab holds.
- The secret request carries the bearer token: DelineaService.cs:108-116 (Authorization: Bearer <token>) is sent to the vault
  address, which the plan also makes editable.
- The stored credential name picks an entry from the pool account's credential locker (CredentialManagerService.ReadCredential,
  PasswordVault::FindAllByResource; page-load CallSiteTable rows). Whatever entry is named is sent as client_id/client_secret.
- Who may save: the plan's save is `.Requiring("AdminSettings", ...)` (3.3), the same right that changes the log level.
What goes wrong: an Admin Settings holder (or a hijacked admin session) types an https address they control. The next
secret read POSTs the Platform client ID and secret there. That login reads every secret the vault client can see:
every module's AD and Graph credential, past the app's own per-module permission model. The name box does the same for
any other entry in the pool account's locker. The value audit gives a record afterwards; it does not prevent anything.
Once prod runs this build, the same rows steer prod too (plan section 5), so a dev admin moves prod's vault. That is
the opposite of the owner's "clear separation".
Change to the plan:
(a) Add one Exec-summary line: "Anyone with Admin Settings can change where the app sends its vault login; today only
    someone who can edit the server's file can." The owner decides whether that is acceptable.
(b) Mitigations that name no environment and fit the slice:
    - Send an administrator notification on every saved change, through EmailService. This is the Constitution
      Notifications rule for token/session state.
    - Refuse a query string on the token address as well as on the vault address.
    - Show the old and new values on the confirmation of the save.
(c) Record as an open question for promotion day: whether the connection rows should be per instance. Not this slice.

H2. The Exec summary leaves out the one server-side prerequisite, the stored Platform login
Severity: HIGH. Without it nothing works tomorrow. Fixing it is an action on the server under the pool identity, not on
Admin Settings, and the summary does not mention it.
Plan: Exec summary bullet 7 ("Tomorrow: deploy dev, enter the three values, save, check one module"). Body 14 already
says it is NOT VERIFIED "that the Platform client ID and secret are stored in Windows Credential Manager for dev's account,
and under which name ... storing them is a one-time action on the server that this change cannot make." Body 5 adds that
on promotion day the same name must exist for prod's account.
What goes wrong: the owner deploys, types three values, sees "In use." (the status line validates only the form of the
values; 3.3 and 3.5), and every module still refuses. The only trace is "Delinea credentials not found in Credential
Manager (target: ...)" in the log. He does not know which name to type (body 14 cites the vault team's name only from
another plan) or where the two addresses come from.
Change to the plan:
(a) Exec summary: "Before the check: the Platform client ID and secret must already be stored for dev's app-pool
    account under the name you type; the two addresses are the ones the vault team gave."
(b) Make the status line say "Saved; not yet tested", not "In use.", until a secret read has succeeded since the save.
    The status line can then report the last read's refusal or success, which it can do without a new control.

M1. "The Platform IDs you entered on 2026-11-12 carry over" undersells what is empty, and what an empty box does
Severity: MEDIUM. The owner's check list can pass while most of dev refuses.
Plan: Exec summary bullet 2 and bullet 7; 13.3; 3.2 (the fallback is removed).
Evidence: ProtectedPrincipalService.cs:2201-2203 and :410-411. On dev today, an old-vault instance, the Directory Read ID
falls back to Security:ProtectedPrincipalDirectoryReadSecretId in appsettings. After the change it is the Platform key
only, which 13.3 says is probably empty. PermissionValidator.cs:1765-1767 returns DirectoryReadCredentialNotConfigured.
The protected-principal check, which every mutating module except the three exempt ones runs, uses the same credential
(ProtectedPrincipalService.cs:641, :806, :1629, :1712).
What goes wrong:
- Until both Directory Read boxes are filled, every write on dev fails closed. That is correct behaviour, but the
  summary calls those boxes a "may".
- Any module whose second box was left blank on 2026-11-12 now refuses. Its old ID is no longer read, and nothing on
  the page says so beyond "not configured".
Change: Exec summary bullet 7 should say "Until the two Directory Read boxes are filled, every change on dev is refused;
check every module's box, since a box left empty on 2026-11-12 is now empty." Add to the owner's check: Module Config's
"not configured" markers are zero.

M2. The acceptance tests do not pin the production constructor, and T8's ban on reading settings can be bypassed
Severity: MEDIUM. A coder could ship a constructor that still reads the settings or the credential store, or a read
from appsettings, and the gates would stay green. Only the page-load check, run afterwards on another branch, would
catch it.
Plan: 3.4 (public constructor (IHttpClientFactory, VaultConnectionSettings, ...); internal constructor with
Func<VaultConnectionRead>), 8 (T1, T2, T8), 11 criteria 4-5.
What goes wrong:
- T1 and T2 build the internal constructor with stand-in functions. The public constructor, the one the container uses,
  is never run by a test. A `settings.Read()` call, or a credential load, added there or in a registration factory
  passes T1.
- T8 is a text search for `"Delinea:`. `config.GetSection("Delinea")["CredentialTarget"]` or binding an options class
  passes it.
- The page-load pin (`.ctor` -> ReadCredential, count 1) counts a method-group reference. It cannot tell a reference
  from a call.
Change:
(a) Add a source or reflection tripwire. The public constructor is only `: this(...)`. The internal constructor's body
    makes no call except `CreateClient`. No constructor of DelineaService, VaultConnectionSettings or ModuleConfigService
    takes IConfiguration.
(b) Extend T8 to `GetSection("Delinea")` and the word `Delinea` used as a configuration-section name.
(c) T15 states which constructor its harness uses. It should run the container's registration with a stand-in
    credential reader, so the real path is covered without touching the real store.

M3. The five-hour estimate is not credible for one slice. Here is what can be cut without losing correctness.
Severity: MEDIUM. The owner's deadline is tomorrow's end of day, and the plan says nothing else can be separated (12).
Scope as written:
- 76 test files move to TestVault, 58 rename stored keys, 11 change their URL expectations.
- About 25 message sites (6.3) and 27 field-help lines (6.1).
- A README rewrite, three docs and the Constitution.
- A new tab with the full save pattern.
- 19 new tests, each with a must-fail proof.
- The page-load check update and run (9).
Cuts that keep correctness:
(a) The "Secret Server" to "Delinea" wording in 27 field-help lines, the two docs, the Constitution line and the sample
    file's two words. Keep only text that becomes false: the Module Config notice, the Admin Settings note and caption,
    and README 3486-3544. Moving these to Later also removes the Exec summary's Constitution item.
(b) T19's whole-tree "Secret Server" ban. It is the only reason comments in IntuneDeviceService.cs:35,
    RiskyUsersService.cs:36, ServiceHealthService.cs:36, CloudSignInService.cs:154 and others get touched.
(c) Optional: keep `SecretIdFieldName` as an identity function for this slice, not touching about 25 call sites and
    their pins. The plain name it returns is what the plan wants anyway. Then drop `SecretIdFieldName(` from T8.
Keep: section 3 whole, T1-T18, and section 9. The page-load check closure depends on criteria 4-5.

M4. Promotion day is not the clear separation the owner ordered, and the Exec summary does not say so
Severity: MEDIUM. Nothing is wrong today, but it is decided today.
Plan: 5, "The day prod is promoted ... Prod and dev then use the same vault connection and the same stored-credential
name".
What goes wrong: the shared-database design means there is never a dev-only vault connection once prod runs this
build. A save on dev's Vault tab, during a dev test, moves prod's vault the same second (3.4, "a change saved ... on the
other instance ... takes effect the same way").
Change: one Exec-summary sentence: "When prod later runs this build it uses the same three values; a change on dev's
Vault tab then changes prod." Name the option of per-instance rows in Later. Combine with H1(c).

L1. Audit content of two existing events changes on dev, although the plan says "No existing event ... changes"
Severity: LOW. The values already exist on a Platform instance, so this is additive across the app, but not on dev.
Evidence: AdminSettingsSecretAuditKeyTests.cs (section "ProtectedPrincipals:DirectoryReadSecretId" on an old-vault
instance and "ProtectedPrincipals:PlatformDirectoryReadSecretId" on the Platform). Module Config saves record the changed
key, which becomes PlatformDelineaSecretId.
Change: say so in 3.3 and README. A consumer filtering on the plain section names stops seeing dev's rows.

L2. The session swap is not specified as compare-and-swap
Severity: LOW. No secret is misdirected, but the behaviour is untidy.
Plan 3.4: "a different connection: a new, empty session replaces it."
What goes wrong: two reads that straddle a save can flip the session back and forth. A read that read the old values
just before the save replaces the new session with an old one. That causes extra token requests. A read that read the
values just before a clear still goes to the old vault after the clear (inherent in reading at the start).
Change: replace the session only if it is still the one observed (Interlocked.CompareExchange). Add one theory case
to T6.

L3. Approval scope in the Exec summary: a merge, and the sample file
Severity: LOW.
Plan 9 step 1: "Approving this plan is the authority for that one merge". The Exec summary says only "the page-load
check's update on its own branch". AGENTS.md requires explicit authority for each merge, so the summary should say "one
merge into the check's branch". 6.5's edit of appsettings.json.sample is not in the summary at all, and it goes beyond
the owner's order.

L4. A wrong or unreachable address makes reads hang, not fail fast
Severity: LOW. This already happens today; the new page makes it more likely.
Evidence: DelineaService uses `httpClientFactory.CreateClient()` (default 100 s timeout). Named Locations and Service Health
ask for a Graph client while loading (plan 9).
Change: name it in 16's "wrong value typed" risk. Optionally use a named client with a short timeout.

L5. The lock-out proof misses one injected service; the conclusion still holds
Severity: LOW. It is an omission in the proof, not a defect.
AdminSettings.razor:20 injects DirectoryObjectVerifier, which Program.cs:374-375 builds from ProtectedPrincipalService.
It is covered by the same constructor change. ADDirectorySearchService(ILogger) (ADDirectorySearchService.cs:50) needs
nothing. Add both to section 4, item 4.

======================================================================
CHECKED AND FOUND SOUND
======================================================================

1. Prod and the shared database:
- ModuleConfigRepository writes are upserts of the named keys only: UpdateModule (:105-115), UpdateModuleIf (:124 on),
  InsertValues (:392 ON CONFLICT DO UPDATE).
- The only DELETEs are :90, in internal SaveModule (a test fixture, guarded by a tripwire), and :247, in RemapKey.
- Module Config saves only the changed keys (ModuleConfig.razor:1574-1575 -> SaveChangedValues). A dev save therefore
  cannot write, blank or delete an old-key row the re-keyed fields do not show.
- The Directory Read saves write the one key each (ProtectedPrincipalService.cs:2264-2310).
- No code copies between the plain and Platform keys. PlatformSecretIdKey is used only in ModuleCatalog.cs:54 and
  ModuleConfigService.SecretIdKey (:89).
- The start-up remap (Program.cs:487-492 -> ModuleConfigService.cs:335-374 -> RemapKey :212-252) moves only
  DelineaSecretId to GraphDelineaSecretId on Graph-only modules and deletes the old row. The plan's claim is accurate.
  Removing it on dev changes nothing for prod, whose own build keeps running its own copy.
- Non-catalog module keys already exist in the table (ExoConnectionPool.ConfigModuleKey "ExchangeOnline",
  "ProtectedPrincipals"), so "VaultConnection" is not a new kind of row.
- The one ConfigSaved subscriber acts only on "MailboxPermissions" (PermissionValidator.cs:104-111).
2. Start-up: Program.cs:443-500 resolves the migrator, enablement, section access, the SID migration, the servicer
   report, revalidation, ModuleConfigService and BulkJobService. None reads a secret. Once the constructor is changed
   to read nothing, a missing vault cannot stop start-up. No IHostedService or BackgroundService exists in Services,
   Authorization or Components.
3. Lock-out: sign-in, the policy handler, revalidation, the page's load (AdminSettings.razor:793-812; LoadProtectedPrincipals
   :1025-1062, database reads only) and the log-level save pattern (:956-1023) are as the plan quotes them. The only
   blocker today is DelineaService.cs:85 (the throw) and :94-95 (LoadCredentials), reached through ProtectedPrincipalService
   (constructor parameter at :370) and DirectoryObjectVerifier.
4. One box per secret: the only module secret-ID keys are DelineaSecretId and GraphDelineaSecretId (ModuleCatalog.cs:64-65).
   That includes BitLocker's optional "AD Reader" ID (:743-745) and the on-prem Exchange IDs. The two Directory Read IDs
   are covered. ServiceNow and SMTP take their passwords from appsettings (ServiceNowService.cs:29, EmailService.cs:73),
   not from the vault, so neither has a secret ID to re-key. Every secret ID is read through GetSecretId, and the
   tripwire is at SharedPieceTripwireTests.cs:491-511. The fallback's only allowance is :508-509, as the plan says.
   IsModuleConfigured (:122-131) and the Module Config notice (:422 Contains("DelineaSecretId")) work with re-keyed
   fields. Nothing else consumes ConfigFields by secret key.
5. No secret is kept outside DelineaService: GraphClientFactory "nothing is kept between calls" (GraphClientFactory.cs:62-63,
   :104-126), and DirectoryReadOperation's cache is per operation. Dropping the session therefore drops everything kept.
6. The page-load check: CallSiteTable.cs:132 (count 2, method-group uses at DelineaService.cs:59 and :65) and :184. The
   CredentialLocker evidence text, which becomes false. The C3 closure proposed in 9 is sound if M2's constructor
   tripwire is added.
7. The tests the plan lists as pinning "Secret Server" text match a search of ExchangeAdminWeb.Tests
   (DefenderEndpointDeviceServiceTests.cs:1920, GraphClientCallerRefusalTests.cs:28/41/55/137/139,
   GraphClientFactoryTests.cs:160/163, DelineaPlatformTests.cs:348, ModuleSecretIdResolverTests.cs:134). The
   "76 files" count matches (76 files contain `new DelineaService(`).

======================================================================
NOT CONFIRMED WITHOUT RUNNING ANYTHING
======================================================================
- Which build prod runs, and whether it reads module settings by exact key (the plan's ASSUMPTION).
- What the shared database holds (the Platform IDs, the Directory Read IDs).
- Whether the Platform login is stored for dev's pool account, and under which name.
- The real Platform's token and v2 secret responses. Delinea's public documentation was not fetched.
- Whether SettingsPageHarness (T15) builds DelineaService through the container or the internal constructor.
- Whether SaveProtectedPrincipals runs a directory check on save itself. Only its secret-ID compares were seen, at
  :1880 and :1904.
- Every line number in sections 6-9. Spot checks matched; the rest were not checked.
- Whether the five-hour estimate holds (M3 is a judgement).
