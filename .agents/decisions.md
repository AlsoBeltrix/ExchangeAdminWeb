# Agent Decisions

Durable repo decisions. Not a chat log. Each entry should make sense without
conversation history and should name superseded guidance when relevant.

## Decisions

### 2026-12-08 - Owner order: dev on the Delinea Platform only, one box per secret, prod left as it is, by the end of 2026-12-09

Owner, after the two "(Delinea Platform)" boxes and the hand switch were explained to him: "we're not
maintaining two connections." "I need the dev portal working with delinea platform. period." Of a deploy that
would write the vault lines: "that doesn't get the dual fields out of the app." Then: "current prod stays as it
is. dev gets the new platform secrets. clear separation. what's the fucking holdup? this is taking too long.
... I need a plan, NOW. I need this fixed by EOD tomorrow." And on how he is written to: "keep your replies
short. I do not have the bandwidth to read."

So, as the supervisor put it to him in five lines and started (he was told "Started"; he did not object): the
build logs in to the Delinea Platform only and the old login is removed; each secret has one box, which holds
the Platform ID (the IDs he filled on 2026-11-12 carry over); the vault's addresses and the stored login's name
are entered once on Admin Settings, so no file on the server is edited and nothing is recycled by hand; prod's
older build keeps its own file and the old IDs, which the new build never reads or changes. Plan:
`docs/PlatformOnlyVault-Plan.md`. This replaces, for the app, the side-by-side arrangement of the two
2026-11-12 Delinea entries (the second box "until the cutover"); it does not promote or switch prod. The
draft plan for a deploy that writes the vault lines (`plan/deploy-vault-settings`) is shelved, unmerged.
STANDING, from the same day: replies to the owner are a few short lines; one line when he asks for one.

AMENDED THE SAME DAY. Asked whether it was acceptable that anyone with Admin Settings could then change the
vault's address, he answered the entry itself: "I will not. that's already been done. you already tested the
platform stuff. why are you burdening me with more bullshit I need to remember and enter somewhere". So nothing
is entered anywhere: the three connection values SHIP WITH THE BUILD in one tracked data file
(`vault-connection.json`: the token address, the vault address, the stored login's name - the values the vault
team gave on 2026-11-12, already in `docs/history/state-archive.md`), read at the first secret read; no page
can change them; changing one is a change to that file and a deploy. The supervisor's reading, told to him in
one line and not answered: this is an exception, by his order, to his ruling of 2026-09-11 that no source file
names an address of this environment - held to that ONE data file; no code, script or test may hold the
values. Another installation supplies its own file. The trade-off first put to him (a page that could
redirect the vault login) no longer exists.

He then asked "exactly what are you adding to the code that's going to be on github?" and was told: the one
file with the token address, the vault address and the stored login's name; no password, client ID or secret;
that the GitHub repository is PUBLIC (checked with `gh`); that both addresses are already on it in the history
notes; and that the file could instead be kept out of git, living only in the source folder on the server.
Asked "In git, or kept out?" he answered "fine". The supervisor's reading, told to him in one line: IN GIT, as
it was being built. If he meant the other, the file is removed from the index and ignored - a small change.

### 2026-12-08 - Owner ruling: the deployed copy is never edited by hand; a change goes code, deploy, check

Owner, when told to switch dev to the Delinea Platform by editing dev's `appsettings.json` and recycling its
pool (what README's "To switch an instance" and the dev check list said to do): "no, man. no. we don't edit
the deployed version directly. you can edit the code. the code then gets deployed. the deployed code then gets
checked. if it doesn't work, go back to edit the code." And just before it: "I need dev working with platform.
immediately."

So: no instruction to the owner, in a message, a plan, a check list or README, may tell him to edit a deployed
instance's files or recycle its pool by hand as the way to make a change. A change to how an instance runs is
made in the repository and reaches the instance through the deploy. It supersedes README's "an instance already
installed is switched by hand" (Delinea Platform login) and check 13 of the dev check list, and it meets
Architectural Invariant 3 ("deploys never overwrite runtime config") head on for the vault settings: the deploy
keeps an existing `appsettings.json` and only warns. The reconciliation is the owner's to approve as a plan
(`docs/DeployAppliesVaultSettings-Plan.md`, being drafted): the deploy itself applies the three vault lines.
The supervisor's reading, not his words: values typed on the deploy's command line are the deploy's inputs,
as the first install's are, and are not "editing the deployed version". Settings saved through the app's own
pages (the shared config database) are not touched by this ruling.

### 2026-12-07 - Owner: the page-load check runs on this server and on CI; one narrow gap is accepted as an exception to "nothing is probed against the real directory"

Put to the owner whole, in one message (the last of three wordings; the first two were withdrawn to him as
inaccurate - the first said a stray read would always be seen and failed, which is true only of PowerShell,
and offered a PowerShell off-switch in the app that would not have covered direct reads):

What the check does: it replaces the sign-in, the directory questions, every web call, the DHCP server list
and mail with stand-ins that refuse; it hides the Active Directory and DHCP PowerShell modules from its own
process and will not start the app unless it has shown they cannot be found (tried on this server by listing
modules only: it holds); it reads the built app and refuses to start it if it contains any outside call that
is not on a reviewed list; it watches for any network connection the app's .NET code opens; it presses no
module's button. Two independent readings of every page agree that, set up this way, nothing the app does
when a page opens leaves the machine today.

What stays possible: a later change puts a direct Windows name look-up on a page's opening path AND it is
entered on the reviewed list as harmless and passed by review. The check would then make that look-up in the
real directory on every run, and nothing would report it. It takes both mistakes.

(A) recommended - run it on this server and on GitHub, accepting that gap as a stated exception to the rule
that nothing is probed against the real directory, limited to that one case; today's fix is proved here and
the check is in the gate before "ready" is said. (B) run it only on GitHub's build machine, which is in no
domain - no gap, but it runs only after a push and is about a day longer to build with dev down.

He answered "A".

So: lines W1 to W4 of `docs/PageLoadCheck-Plan.md` section 6.7 stand as written (answer 1). The exception is
exactly the one case above and no wider: it does not license any test, probe or agent to read the real
directory, and every other standing rule is unchanged (no test opens a real session, directory, vault, Graph
or mail; nothing is created under `C:\ProgramData` or the site folders). The first start of the app by the
check on this server is allowed only with the check's safety layers in place and repaired after their review.

### 2026-12-07 - Owner: the gate gets a page-load check, built now and run against the dev fix before he deploys again

What happened: the owner deployed 2.37.93 to dev on 2026-12-07 and no browser tab went live - the access gate
ran the framework's first message of a tab on the wrong thread and the framework dropped the tab's connection,
logging nothing dev keeps. The gate had passed (14,075 xUnit, 752 Pester), and the code's plan and its one
code review (both Codex, 2026-12-02) had not found it. His words: "the review process is supposed to find
issues like this before wasting my time." The cause of the miss: no step of the gate starts the app and
loads a page, and every test stood in for the framework.

Put to him whole, in one message: add a page-load check to the gate - it starts the app with stand-in sign-in
and directory (no real AD, Exchange or vault), opens every page in a headless Edge, and fails unless each
page goes live and answers a click; it ships nothing, adds one test-only package (Playwright) and a few
minutes to each full gate, and is its own piece of agent work with a review. (A) recommended - build it now
and run it against the fix before he deploys again; dev stays down some hours longer, he deploys once, and
anything else of this kind is found here and not by him; (B) deploy the fix as soon as its tests and review
pass and add the check after; (C) no check. He answered "a".

So: `docs/PageLoadCheck-Plan.md` is to be written and built now, and the dev fix (`fix/gate-release-context`)
is not handed to him for deployment until the check has failed on the code as deployed and passed on the
fix. The supervisor's own rule from this, not his words: "ready for dev" is not said again on tests and
reading alone - the page-load check is part of the gate from here on.

### 2026-12-04 - Owner: Conference Rooms - an empty mail tip setting always means no mail tip

Put to the owner whole, in one message, as a defect with a recommendation (found by the agent correcting the
two mail tip helps): on the Conference Rooms settings page the Restricted and Executive mail tip boxes look
the same, empty, when the setting was saved blank and when it was never saved. Saved blank, rooms of that
type get no mail tip. Never saved, they get a text written in the code that the page does not show ("Only
exec admins may book this room."; "This is a restricted room. Email <contact address> for assistance with
booking this room."), and the page cannot save a blank into a never-saved box, because it saves only what
changed. Three choices: (A) recommended - remove the hidden texts, so an empty box always means no mail tip;
where the boxes hold text nothing changes, and where a box was never saved, rooms of that type set up or
re-applied from then on get no mail tip; (B) keep the hidden texts and show them in the box - a change to
the shared settings page; (C) leave it and describe both cases in the help. He answered "A".

So: the two settings no longer fall back to a text in the service. The service keeps its knowledge of those
texts only to RECOGNISE a mail tip it gave a room earlier, so that a re-apply clears or replaces it and says
so (the supervisor's reading of what "remove" must not break). This supersedes, for the never-saved case, his
"we're not changing how that process works" of the same day, which was said of a setting saved blank.

### 2026-12-04 - Owner: an export's audit line is written when the file is sent (session-check slice 3c)

The one question the reload-required amendment raised was put to the owner whole, in one message (twice, the
second time restated): twelve exports on nine pages write their audit line only after the browser confirms
the download; when that confirmation is lost the file may have arrived while its line is missing (nine) or
says the export failed (three). The choice was which mistake the record may make: written after the browser's
answer, as today, it can miss an export that did arrive; written when the app sends the file, it can show an
export that never arrived, because the operator's connection may have been down. (A) recommended - write the
line when the file is sent; the line then means "sent", not "received"; no audit name, field or value is
added; the page says "sent, not confirmed" when the browser does not answer; on the three pages that record a
failed export today, an export the browser itself reports as failed leaves two lines (sent, then failed); it
changes those nine pages and adds one shared piece of code. (B) leave the pages as they are. He answered "A".

So: slice 3c of `docs/SessionCheckOnAction-Plan.md` is approved and built. The supervisor's limit on it, told
to him in the reply and not asked: one of the nine pages is Migration (three of the twelve exports), which is
closed by his order of 2026-09-29, so the slice leaves Migration's three exports as they are - nine exports
on eight pages change - unless he says to include it.

### 2026-12-04 - Owner: help that disagrees with what a page does is corrected, not asked about

Open decision 6 (Conference Rooms: the two mail tip settings' hover help says "blank uses the built-in
default" while the page gives rooms of that type no mail tip when the setting is saved blank) was put to him
as a choice between correcting the help and changing the behaviour. His answer, verbatim: "there is no
built-in default mailtip that I know of. we're not changing how that process works, so what's the point of
this question? the help has to match reality and reality has to match what the user expects."

So, for item 6: nothing about what a room gets changes; the two hover helps are corrected to say what the page
does (a blank setting means no mail tip).

And as a STANDING RULE (the supervisor's reading of how to apply his words): when in-app help, README or a
guide says something the code does not do, and no change of behaviour has been asked for, the text is
corrected to match the code without putting a question to him. It goes to him only when the behaviour itself
is what an administrator would not expect - then that is said as a defect with a recommendation, not as a
choice about wording.

A fact he may not have had, told to him in the reply: the service does carry its own texts for these two
settings ("Only exec admins may book this room." and "This is a restricted room. Email <contact address> for
assistance with booking this room."), used only for a setting that has never been saved at all
(`Services/ConferenceRoomService.cs`, `RestrictedMailTip`, `ExecMailTip`). Whether that state can still occur
once the settings page has been saved is being reported by the repair's agent; nothing is changed for it.

### 2026-12-04 - Owner: the forest-wide directory searches are withdrawn (go-item 20 of 2026-11-13)

Open decision 5 was put to the owner whole, in one message: his go-item 20 made the directory searches behind
the pickers cover the whole forest, other domain trees included; it merged with package X and was taken back
out the same day (`53755d24`) because the code that uses what a search finds went wrong for objects in
another tree - an excluded mailbox judged eligible for migration, a nesting loop across trees passing, a
`DOMAIN\name` protected-user entry storing a namesake from another tree, a room added to an unrelated group
carrying the list's address, two same-named groups showing identical rows. He was told it needs a plan that
first hardens Migration's exclusion check, the group nesting check, the protected-user entry check and the
room-list binding; that Migration is closed by his order, so that plan would need his word to touch it; and
that nothing is needed to keep it out. Two choices: (A) leave the searches as they are - the item withdrawn,
to be raised again whenever he wants it (the supervisor's recommendation "for now", added in that message);
(B) have the plan written. He answered "A".

So: the item is withdrawn; the four services search as they always have; no plan is written. It is his to
raise again.

### 2026-12-04 - Owner: mutation testing gets one more trial, with the tool's newer test runner

Open decision 4 was put to the owner whole, in one message: the Stryker trial he approved on 2026-11-13 ("and,
if it runs, the set-up") ran, and the tool does not work with this project's tests as they are - its first
pass over the suite did not finish in forty minutes, a known unfixed fault stops it telling which tests cover
which change, and one large service would take between half a day and several days. Three choices: (A) stop,
recommended; (B) one more trial with the tool's newer, preview test runner, which may get past the fault; (C)
a small script that makes the hand-made "break it and watch the test fail" proofs repeatable for one file. He
answered "actually B."

So: ONE more trial, nothing committed, in the scratch worktree. The set-up slice is still not started; what
the second trial finds goes back to him. The supervisor's condition on the trial, not put to him because the
standing rule "do not probe Active Directory without a direct go" already decides it: the newer runner does
not read the run-settings filter that keeps the live-directory test classes out of every ordinary run, so the
trial removes those classes from its scratch copy and proves they are gone before any test is run.

### 2026-12-04 - Owner: phase 4 is withdrawn; the defects its planning found are fixed as separate repairs

Open decision 3 was put to the owner whole, in one message: whether to carry on with phase 4 (his go of
2026-11-13, item 1: every module runs its checks in one order, records a failed check under one audit name,
traces in one shape, then moves onto one shared runner; `docs/SharedPiecesAndSlop-Plan.md` section 6). He was
told that the plan was written three times and stopped by its independent review three times (fourteen,
thirteen and eleven serious findings, different each round, almost all in one module's particulars); that each
"one rule everywhere" is a different, delicate change in about forty places and the runner would serve three
or four look-alike actions; that the gain is uniformity and nothing an administrator can do today is wrong
because modules differ; and that most of the real defects the planning found were already fixed. Two choices:
(A) withdraw phase 4, recommended, and fix the defects still open as separate, reviewed repairs - Cloud
Password Reset reporting "not attempted" after the password was changed or "not delivered" for a mail that
was accepted, WHICH ADDS NEW VALUES TO THE AUDIT FIELD LIST CLOSED BY HIS DECISION OF 2026-09-10 ("choosing A
approves that addition"), and an operation whose outcome is "not confirmed" showing as Failed in the Event
Log diagnostics row and in the usage counts; (B) a fourth revision and ten slices across nearly every module.
He answered "A".

So: the three uniform changes and the runner are not built. The plan stays unmerged and its branch is removed
once the Cloud Password Reset repair, which reads it, has merged. The two repairs go ahead; the new audit
values the first one adds are approved, are the fewest that make the record true, and are named in README.
Not put to him in that message, the supervisor's reading: the administrators' NOT CONFIRMED mail for a changed
password whose delivery could not be confirmed is new for that module and follows the form the other modules
already use for a lost reply - it is told to him with the result.

### 2026-12-04 - Owner: the deploy script's automatic rollback is withdrawn (go-item 15 of 2026-11-13)

Open decision 2 was put to the owner whole, in one message: whether `deploy.ps1` backs the binaries up before
the copy and rolls back a failed dev mirror, as his one-line decision of 2026-11-13 asked. He was told that
the first build was taken back out the day it merged (its review found it could delete a neighbouring folder
and restore from a copy that could not be trusted); that the plan to do it properly was stopped by its review
with six critical findings, because on a server that also hosts production a script that deletes and restores
a site's files by itself must be certain which database the running app uses, that no link leads out of the
folder, that nothing else is still writing, and that what it restored is the old build - none of which a
contained change can make certain; that what a rollback would save is re-running the dev deploy after a failed
copy, which today leaves the dev app stopped and its folder half replaced until the deploy is run again; and,
with it, that after a failed copy the dev deploy, the generic installer and the one-time config-database
cutover script each leave the pool they stopped not started (read, not run), which his rule "prod is always
started" does not reach because those three have no rollback. Three choices: (A) withdraw the item,
recommended; (B) keep a checked copy beside the folder and never restore by itself; (C) the full automatic
rollback as a larger piece of work. He answered "A".

So: the item is withdrawn. `deploy.ps1`, the installer and the cutover script stay as they are; a failed dev
copy is repaired by running the deploy again. The two branches kept only for this decision were removed
(`.agents/state.md` section 8).

### 2026-12-04 - Owner: after a check that could not be made, the tab takes nothing more until it is reloaded

Open decision 1 was put to the owner whole, in one message: what a browser tab does after the app could not
check the administrator's access because Active Directory was unreachable. He was told what the built
behaviour (drop what the browser sent, show "Access could not be verified ... Try again in a moment", carry on
at the next click) leaves behind: a box ticked or a value typed during the failure is on screen but never
reached the server, so a later change can go out with the old value; after about ten dropped screen updates
the tab stops repainting for good while its buttons still act; a download that did arrive can be reported
failed and miss its audit row; during an outage every click starts another directory lookup and another log
warning. Three choices: (1) reload required, recommended; (2) keep as built; (3) hold what was sent and run it
when Active Directory answers. He answered "1".

What he chose, in the words put to him: after a failed check the tab accepts nothing more until it is
reloaded, and the notice says "Reload the page to continue". No session is ended and nothing is audited as a
removal. The cost is a reload of every tab that tried something, or was being sent updates, during the
failure.

It amends the approved `docs/SessionCheckOnAction-Plan.md` where the plan says the tab carries on at the next
click; findings 4, 5, 6 and 8 of `.agents/review/session-check-slice3-codex-2026-12-02.md` are repaired under
it. The supervisor's reading, labelled as such: the answer is the go for that repair (the plan amended, then
built) under the standing find-and-fix mandate; anything the amendment needs beyond the words above - a new
audit value, a setting, any other change of page behaviour - goes back to him.

### 2026-12-02 - Three guidance rules written down (plan row 5.5; the owner's go of 2026-11-13, item 14)

`docs/SharedPiecesAndSlop-Plan.md` row 5.5 named three guidance changes "so the sprawl does not return", each an
owner decision; the owner's triage of 2026-11-13 ("the correct thing, regardless of time or effort") took them
as a go (that entry, item 14). They were not written down until now. They are, as rules of this repo
(`.agents/repo-guidance.md`, Earned Practices, carries them):

1. **Comments explain the code to a reader who has never seen `.agents/`.** No finding IDs, no history, no "used
   to", in any line a change adds or edits. A change strips such comments from the methods it touches and nowhere
   else - no mass rewrite. (The plan's rule 5, made permanent.)
2. **Module version comments are not kept.** `Modules/ModuleCatalog.cs` carries each module's current version
   and no per-version history; git has the history.
3. **A closed finding's record is its commit message plus one row in the review index, not a file** - unless
   the finding is HIGH or CRITICAL, which keeps its file.

The wording of the three is the plan's; the placement in the guidance is the supervisor's.

### 2026-12-02 - Owner: the session-check-on-action plan is approved

The exec summary of `docs/SessionCheckOnAction-Plan.md` (revision 2) was put to the owner whole, in one message,
with the question "Do you approve the plan to replace the five-minute session timer with a check made when the
user actually does something?" He answered "yes". Scope of the approval, as the summary states it: the plan's
four slices of shared code and their tests, and the README - no module, setting or deploy change. What he was
told and approved with it: the app asks Active Directory only when a page is opened or the browser sends
something on an open tab or a change asks before a write, and only when its answer is older than the interval;
a removed operator can still start something for at most the interval plus replication; an unreachable
directory refuses new actions and ends no open session; the biggest risk is that the check moves into the one
place every permission decision is made, with the existing off switch still turning it all off; the timer is
removed last, only after dev shows an idle tab causes no check (the plan's gate before slice 4 - that gate
needs the owner's dev deployment, so slice 4 does not start before it). Each slice is a NEW change: built by an
Opus agent, reviewed once by Codex after it merges. The plan was written against master at app 2.37.42; a
difference found in the code since that changes the design goes back to the owner.

### 2026-12-01 - Owner: plan a session check made when the operator does something, in place of the five-minute timer

The owner asked how the app knows someone is signed in while a page sits open, and then: "why do needless 5
minute checks when there's a perfect opportunity to check when the user tries to actually do something?" The
supervisor answered that he is right: the per-tab timer is the framework's stock pattern, it buys only the
ending of an idle tab's session (which can do nothing), and it costs a directory read per open tab every
interval, sign-outs of idle tabs when a controller is down (the whole reason for the domain-controller retry),
and the timing code that took seven review rounds. Asked "Do you want the session check changed from the
five-minute timer to checking when the user actually does something? Yes or no. On yes, I write a short plan
for you to approve before any code changes." Owner: "yes". SCOPE OF THE GO: a PLAN only
(`docs/SessionCheckOnAction-Plan.md`), written by a Fable xhigh planning agent, reviewed once by Codex, its exec
summary put to him. No code until he approves that summary. The domain-controller retry stays as built unless
the plan, approved by him, removes parts of it.

Told to him in the same exchange and not objected to: review spend is the supervisor's to manage - a repair of
review findings is verified by the test gates and its guard proofs and does NOT get another full Codex pass
(the 2026-08-31 rule already says reviewer verification rounds are CRITICAL-only with an explicit owner go and
other findings close on the coder-side guard proof; the supervisor had been giving every repair merge a new
generation pass, which produced the loops). A NEW change still gets its one blind Codex review. Also: the
Send on Behalf question (which command he uses on-premises for a cloud mailbox) is asked again only when he
takes the Delegate Settings plan up; the keep-or-remove question on the retry is withdrawn. LESSON, binding on
how he is asked: ONE question at a time, in one message; never several open asks spread over messages.

### 2026-12-01 - Owner rulings: Delegate Settings is built whole; Send on Behalf on both sides always; room booking approvers on the page

After Codex's second review of the plan the supervisor recommended a smaller first version (no Graph app, no
mailbox-impersonation account) and put five decisions. Owner's answers, verbatim: "1. what / 2. the existing
exchangeonline connection doesn't support this? why? / 3. again, what is wrong with the existing account? this
all needs to work. no "well it was slightly hard so we scrapped one part of the plan so the whole fucking thing
is a mess and no one trusts it because no one knows what to expect" hacks. at all. ever. / 4. both. always
both. / 5. here too."

- **STANDING RULE, binding on every plan and build: a module is built whole.** Difficulty, review findings or
  cost are never a reason to cut a part of what was asked or to recommend a "smaller first version". If a part
  cannot be built correctly, that is reported as a blocker with its reason; it is not dropped, deferred or
  shipped as "set it in Outlook". The supervisor's recommendation is withdrawn.
- Decision 2 (who gets the meeting requests, cloud mailboxes): BUILT. Checked the same day against Microsoft's
  documentation (fetched): `Set-MailboxFolderPermission -SharingPermissionFlags Delegate` - "If there are
  existing delegates, the user is added to the meeting message rule without changing how delegate messages are
  sent", and no parameter of the cmdlet sets how they are sent; Graph `mailboxSettings` carries
  `delegateMeetingMessageDeliveryOptions` (`sendToDelegateAndInformationToPrincipal`,
  `sendToDelegateAndPrincipal`, `sendToDelegateOnly`). So that one setting goes through Graph, as other modules'
  Graph calls do. Told to the owner: it need not be a new app registration - the permission can be added to one
  he has, its secret entered in this module's vault record.
- Decision 3 (the Outlook-only options on mailboxes that live on-premises): BUILT. The account needs the right
  to act as a mailbox on-premises. WHICH account - the existing on-premises Exchange account Mailbox Permissions
  uses, or a new one for this module - is asked of the owner ("existing" or "new") and NOT yet answered; his
  question "what is wrong with the existing account?" was answered "nothing; the plan asked for a new one only
  because of the app's rule that each module has its own vault account". Not to be read as a ruling until he
  says the word.
- Decision 4: Send on Behalf is written on BOTH sides, always ("both. always both."); a change is done only
  when both sides show it; a side that does not take it is a failed change with the follow-up, as for Send As.
- Decision 5: who approves a room's bookings is shown and changed on this page TOO (Conference Rooms keeps its
  own handling).
- Decision 1 (how far "what this person can act on" goes) was not understood as asked ("what") and was put
  again in plain terms the same day. ANSWERED: "why did you offer this as an additional, unasked-for, out of band
  improvement if you cannot make it actually useful 100% of the time without massive resource hogging? neither
  option is acceptable." So the view "what this person can act on" (the second direction, which came from the
  supervisor's clarifying question and his "yes both ways") is REMOVED from the plan entirely: the module is one
  view - pick a mailbox, see and change everyone who can act for it. Told to him in the same reply, with "say so
  if I've read you wrong". This is not a cut for difficulty under the rule above: Exchange cannot answer the
  question completely without asking every mailbox, which he ruled out (2026-09-22), and he rejected both forms.
  Lesson for the supervisor: a clarifying question must not carry a new feature in it.
- The on-premises account, ANSWERED: "this gets its own delinea secret field. if I want to reuse the account,
  which I will, I will give it the same delinea secret ID." and "so I can reuse the existing account rather than
  make another attack vector?" (yes). So: every module keeps its OWN vault secret-id field; entering the same
  secret id in two modules is the owner's choice and is ALLOWED - it is not a breach of the credential-isolation
  rule, which is about each module reading only its own field and never falling back to another's. A reviewer's
  finding that a shared secret id "breaks credential isolation" is answered by this ruling. For Delegate
  Settings the existing on-premises Exchange account is reused and gets the rights the module needs (the right
  to act as a mailbox, ApplicationImpersonation, among them); the plan lists them.
- What he provides for the meeting-request setting, told to him (Microsoft's documentation fetched the same
  day: application permission `MailboxSettings.ReadWrite`, `PATCH /users/{id}/mailboxSettings`): an app
  registration, which may be an existing one, with that permission and admin consent; a vault secret with
  Tenant ID, Application ID and Client Secret; its id in the module's Graph secret field.

### 2026-12-01 - Owner ruling: the separate "OnPrem" permission of Mailbox Permissions and Calendar Permissions is removed

Put to him as: on the Access tab of each of the two modules there is a main group box (who may use the page) and
an "OnPrem" box (who may ALSO change a mailbox that lives on the on-premises Exchange servers); today someone in
the main box only is refused on an on-premises mailbox and told to escalate; that is the two sides permissioned
apart, built before his ruling "on-prem and cloud? those are never split permissioned."; remove the "OnPrem" box
from both, so the main box covers mailboxes on either side? Owner: "yes". So: `MailboxPermissionsOnPrem` and
`CalendarPermissionsOnPrem` (both in the deployed version 337aaccd) are removed; the module's main permission
authorises the write wherever the mailbox lives. This supersedes the clause of the 2026-11-12 hybrid ruling that
kept the `MailboxPermissionsOnPrem` gate "for mailboxes that live on-premises". Everything else stands: the
on-premises credential, the protected-principal check on the target, the servicer breakout, Prevent Self-Grant,
the ticket, the re-check before the write. CONSTRAINT for the build: dev and prod share one configuration
database and prod runs the old version until it is promoted, so the stored group rows of the two removed
permissions are LEFT in place (the old version still reads them); the new version simply stops reading them. No
other module has a separate on-premises permission (Out of Office was built with one permission); if one is
found, it falls under the same rule and is reported, not silently changed.

### 2026-12-01 - Owner ruling: the promotion swap is dropped; the promotion stays as it is

After both Codex reviews blocked the swap branch and the scheduled-task question, the owner asked: "we don't
need this machinery around starting the fucking app pool, do we? what's broken about the process I've been using
since last May?" The supervisor's answer, from reading master's `tools/promote-dev-to-prod.ps1`: nothing is
broken - it backs up, stops prod and confirms it stopped, mirrors the build in, mirrors the backup back if the
copy fails, and starts the pool in a `finally` on every path; the journal, the repair run and the restart
machinery existed only because renaming folders creates a moment when prod's folder is absent, a problem the
swap itself introduced. The swap improved two rare cases only (a Ctrl+C during the copy starts prod on a
half-copied folder with no restore; a copy that fails AND a restore that fails), at the price of a rewrite of
the script that touches prod, which the reviewer blocked with eighteen findings. Recommendation given: drop it.
Owner: "drop it". So: the 2026-12-01 "yes swap" approval is WITHDRAWN. Branch `feat/promotion-swap` (tip
722a9c41) is shelved, unmerged; its worktree is removed; `docs/PromotionSwap-Plan.md` exists only on that
branch and is not current intent. The promotion on master is unchanged and is the process of record. Offered
and NOT answered, so not authorised: a few-line change to the existing script so that a Ctrl+C during the copy
mirrors the backup back before prod is started. The paused branch `fix/deploy-premirror-backup` is unaffected
by this ruling and stays paused. Lesson for the supervisor: a rewrite of a working, owner-run process was put to
him as an improvement without first telling him plainly that nothing in his process was broken.

### 2026-12-01 - Owner ruling: no scheduled task for the promotion

Asked whether the promotion should register a temporary Windows scheduled task (as SYSTEM, at boot and each
minute, present only while a promotion runs) to finish or undo the swap and start prod if the promoting process
is killed or the server loses power between two renames - the one case Codex's review showed no script can
cover from inside its own process. Owner: "no scheduled tasks. if prod fails a promotion it's because of a code
failure or something like it, yes? you've not illustrated how a scheduled task is going to resolve that." So:
no scheduled task and no other recovery machinery outside the promoting process. Every failure the script can
see (an error, a refusal, an operator stop) must end with prod on one whole version and its pool started by the
script itself - that is the "prod is always started" rule, unchanged. A killed process or a power loss mid-swap
leaves a journal; prod is then down until the repair command is run, which must put the folder right AND start
prod. The plan's exec summary says so in one sentence. Lesson for the supervisor: the question did not say
plainly that the task covered only a killed process, not a failed promotion.

### 2026-12-01 - Owner ruling: plans and code are reviewed with Codex (GPT-6.2-Astra, xhigh)

Owner, on being shown the Delegate Settings plan: "review the plan with codex-commercial.cmd GPT-6.2-Astra xhigh
and use the same for code reviews. after the plan is reviewed, bring me still-open questions." So the reviewer
for every plan and every merged or to-be-merged range is the cross-family harness `codex-commercial.cmd`
(codex-cli 0.172.0 on this machine), model GPT-6.2-Astra, effort xhigh, launched read-only through the
`codereview` playbook's dispatch. This supersedes, for as long as that harness runs, the same-family Claude
reviewers (Opus, and the Sonnet arrangement the supervisor had proposed for Opus-written code). Dispatch facts
found at the first launch (machine-local detail is in the gitignored `.agents/review/harnesses.local.json`):
the harness rejects the name as typed ("The 'GPT-6.2-Astra' model is not supported ...") and accepts the id its
own configuration carries, `gpt-6.2-astra`; the wrapper is a PowerShell script, so only LONG flags may be passed
(`--sandbox`, `--cd`, `--model`, `--config`, `--output-last-message`) - a short `-o` is taken for a PowerShell
parameter. Reviews already made by Claude models stand as recorded (`same-family`). After a plan review the
supervisor brings the owner the questions still open, and nothing else.

### 2026-12-01 - Owner ruling: the promotion puts nothing in the folder that holds prod

Told that the swap would keep the staged build and the last three old versions as folders beside prod
(`D:\inetpub\ExchangeAdminWeb.staged`, `...\ExchangeAdminWeb.previous.<stamp>`), the owner: "so you're cluttering
up the D:\inetpub folder with more detritus? no." Rule: a deploy script never creates or leaves anything in the
folder that holds a site's folder. The promotion's staged build, kept old versions and journal live under the
backup root (`-BackupRoot`, default `D:\backups\ExchangeAdminWeb`), which must be on prod's volume so the swap
stays a rename; a backup root on another volume is refused before anything is staged. Sent to the implementing
agent, which amends `docs/PromotionSwap-Plan.md` first. General lesson: where a script will put files on the
host is told to the owner, with the paths, before it is built.

### 2026-12-01 - Owner ruling: coding agents on Opus 5.5; only planning on Fable 5.2 xhigh

Owner: "verify that the coding agents are opus 5.5 and not fable. only planning agent should be using fable 5.2
xhigh." Verified the same hour from the agents' transcripts: every coding agent then running was on
`claude-fable-5-2` (launched so under the earlier default "Fable implements end to end", D1). Applied at once:
each running Fable coder was told to stop at a clean point, commit, and hand its branch over with a note; fresh
agents on Opus continue each branch; the promotion-swap agent keeps only the plan record. Planning agents get
`model: "fable"`, `effort: "xhigh"`. Consequence for review, decided by the supervisor and told to the owner (he
may overrule): the 2026-11-12 rule that a reviewer runs on a different Claude model from the author's stands, and
Fable is now reserved for planning, so commits Opus wrote are reviewed on Sonnet 5.5; commits Fable wrote before
this ruling are still reviewed on Opus. `.agents/repo-guidance.md` (Token Budget, "Model per phase") carries the
rule. Background: on 2026-11-17 seven Fable agents at once exhausted the owner's individual spend limit and
stopped all work for two weeks.

### 2026-12-01 - Owner answers (second message): promotion by folder swap approved; Migration's Send As listing withdrawn; Default and Anonymous must be changeable

Answering three questions re-put with their context the same day.

- **Promotion by swap: approved.** Put to him as "stop copying into the live folder: build the new version in a
  folder beside prod, check it is complete, then swap the two folders by renaming (under a second), keeping the
  old one to swap back. What you get: prod's folder is always one whole version. Cost: a rewrite of how promotion
  works, reviewed like the rest. Biggest risk: it changes the script that touches prod." Owner: "yes swap". Scope
  of the go: the PROD PROMOTION only. Built from master's promotion script (which already restarts prod on every
  path), not from the paused deploy branch; plan record `docs/PromotionSwap-Plan.md`, written first by the
  implementing agent with the exec summary above. Reviewed blind twice BEFORE merge. The dev deploy stays a mirror
  for now. The paused branch `fix/deploy-premirror-backup` is not continued for the promotion; what of it is still
  wanted for the dev deploy (the backup before the mirror, the locks) is decided after the swap lands.
- **Migration's Send As listing is withdrawn.** Asked whether the pre-move check should list only named Send As
  grants: "no change to how it works currently. I've been here for 14 years and what you're describing about send
  as not working after a migration is untrue". The listing (hybrid plan outcome 6, slice 6) was an agent-written
  plan item, never an owner ruling; its premise ("a move does not carry Send As") is untrue in this environment by
  the owner's own knowledge. It is removed: the eligibility check says nothing about Send As, as in the deployed
  version. LESSON, binding: a premise about how Exchange or the directory behaves in this environment that comes
  from a plan or an agent, not from the owner or from a recorded observation, is an assumption - it is labelled as
  one and shown to the owner in plain words BEFORE anything an admin reads is built on it.
- **Calendar Permissions must be able to change the built-in Default and Anonymous entries, on cloud mailboxes
  too.** "we often need to change default or anonymous permissions, but not every time. are you asking if I want
  you to break our workflow with the tool that's supposed to enable easier workflows?" Checked at the deployed
  commit 337aaccd: the cloud path validated the user as a recipient first, so both names were always refused in
  Exchange Online - a gap, now closed (same handling as on-premises). Asked the same day whether the two
  built-in entries are exempt from Prevent Self-Grant (a grant to either was refused when that setting is on,
  because a right granted to everyone is granted to the operator), he ruled: **"prevent self grant does not
  apply to default or anonymous."** So on both sides, single and CSV, a grant to the calendar's `Default` or
  `Anonymous` entry is not put to the self-grant check, whatever the setting. Scope, as applied: exactly those
  two names, on Calendar Permissions only (on Mailbox Permissions they are ordinary grantee names); the
  authorization re-check, the ticket rule and the protected-principal check on the target mailbox still apply.
  CORRECTION 2026-12-01: "on Calendar Permissions only" was the supervisor's reading, written against Mailbox
  Permissions, where those two words are ordinary grantee names. The owner's words are unscoped. A folder's
  built-in `Default` and `Anonymous` entries are exempt from Prevent Self-Grant wherever a folder permission is
  written, the planned Delegate Settings module included; they are never special as a Full Access or Send As
  grantee.

### 2026-12-01 - Owner rulings: prod is always started; on-premises and cloud are never permissioned apart; Emergency Disable answers; how the owner is asked

Given in one message, answering nine numbered questions. His words are quoted.

- **Prod is always started.** Asked whether a promotion whose rollback failed or never ran should leave prod
  stopped: "what? prod cannot EVER fail or not start. it's fucking PROD." Rule for every deploy script: whatever
  a promotion met - a failure, a failed or missing rollback, an interruption - prod's app pool is started again
  at the end, and the run says what state the folder is in. This is what the promotion script on master does
  (its `finally` restarts prod whenever the run had stopped it). The unmerged deploy branch had added outcomes
  that leave prod stopped (interrupted run, interrupted rollback, another run's marker, a held-back rollback);
  those were the supervisor's decisions and are WRONG by this rule: they are to be reworked before that branch
  can merge, and `$StartProdAfterFailedRollback` is settled as true, not pending. Open, proposed to the owner
  the same day and not yet answered: making "prod can never be left broken" true by construction - the new
  build is staged in a folder beside prod, verified, and swapped in by renaming, with the old folder kept to
  swap back - instead of mirroring into the live folder.
- **On-premises and cloud are never permissioned apart.** Asked whether Out of Office should have a separate
  on-premises gate: "on-prem and cloud? those are never split permissioned. stop asking about that without
  telling me why you're violating that basic rule." One permission covers both sides of a module, always. A
  review finding that proposes a separate on-premises or cloud permission is closed against this rule by the
  supervisor and is not taken to the owner. Out of Office stays as built.
- **Emergency Disable, cloud state unreadable:** answered "yes" to "disable on-premises anyway and say so
  (recommended), or refuse?" - taken as the recommendation: the on-premises steps run, nothing is written in
  the cloud, the run is INCOMPLETE and says a sign-out is owed. **Cloud account matched by name only:** "1" -
  the operator is shown the account and includes it only by ticking a box.
- **Deploy timing is never a question for the owner:** "why is this a question from you to me? I deploy when I
  want to." The supervisor reports what is on master and what is still in flight; it does not ask when to deploy.
- **CI is the supervisor's:** "I don't care about CIs. that's for you. do what you need." CI workflow edits need
  no owner question. (Applied the same day: the backup module added to the Windows PowerShell 5.1 parse step, on
  the deploy branch.)
- **Clean-up:** "clean up all of your trash." Stale test folders and scratch copies left by agents are removed
  by the supervisor without asking, after looking at them (no links, nothing in use).
- **How the owner is asked.** Two questions came back "not enough context ... I will NEVER read full plans.
  exec summary isn't here, so no idea" and "in what context? wtf is this?". Every question to the owner stands
  on its own each time it is put: the page it is about, what the admin sees today, what the choice changes, the
  recommendation - in plain words, never a label carried over from an earlier message. A question that a
  standing rule already answers is not asked.

### 2026-11-16 - Owner ruling: implementation agents run in parallel

Owner, told the remaining work is about 100 machine-hours and that he has three weeks left this year with prod
bugs waiting on it: "use as many agents as you can without breaking any code or grinding the machine to a halt."
This replaces "one implementation agent at a time, one compile at a time". How the supervisor applies it: each
agent in its own worktree on work that does not share module files; at most two heavy dotnet runs on the machine
at once (it also hosts the production site, 8 logical CPUs), enforced by a slot script every agent must use;
agents bump only their module version and the supervisor bumps the base app version at merge; branches are merged
one at a time with the master gates after each. Not answered by him yet, so unchanged: the dev deploy still waits
for all phases; nothing is deferred to after prod.

### 2026-11-16 - Owner answers: the push was his; the protected-user list is not confidential; the synced mail tip goes the correct way

- The push of bce60b6a to both remotes on 2026-11-16 12:25 was the owner's own. No agent pushed. The standing
  rule is unchanged: agents and the supervisor do not push.
- Asked whether the protected-user list is confidential from ordinary operators: "no". A refusal may name the
  list entry that cannot be resolved; that review item is closed.
- Asked which way a synced room's mail tip should be written on-premises (through on-premises Exchange, or as a
  raw attribute on the AD account): "why the option". Read under the 2026-11-13 ruling (the correct thing,
  regardless of time or effort): it is written through on-premises Exchange (`Set-RemoteMailbox -MailTip`), the
  supported route; the raw attribute write is dropped. What remains his is an environment fact, not a design
  choice: the Conference Rooms account needs on-premises Exchange recipient rights for it to work, and where it
  lacks them the page must say so plainly. Needs its plan (how the module reaches on-premises Exchange with its
  existing credential; `ModuleCatalogTests.Catalog_ConferenceRooms_HasNoOnPremCredentialField` forbids a second
  secret field).
- Owner, same day: "the exchange on-prem service account this should be using has org admin perms and can do
  anything needed", and, asked whether the account in Conference Rooms' one credential setting is that account:
  "same account." So the mail tip write uses the module's existing credential against on-premises Exchange; no
  second setting, no new secret. The rights are the owner's stated fact, not an assumption to verify first; the
  page still reports a refusal plainly.

### 2026-11-16 - Owner ruling: a CSV run asks no confirmation for on-premises rows

Asked whether a CSV run on Mailbox Permissions or Calendar Permissions that contains rows for on-premises
mailboxes should pause once and ask before writing them, as a single on-premises change shows a Continue prompt:
"no confirmation." Uploading the file is the confirmation. The behaviour merged at a6256ab8 stands; the page
note and README describe it. The single change's prompt is unchanged.

### 2026-11-13 - Owner rulings: session re-check retries another domain controller; one time-zone rule, shown on the page

1. Session re-check (owner: "go"). A failed membership read is retried at once against a different domain
   controller and counts as a failure only if that fails too; the route lookups are made to respect the timeout; the
   counting rule (overlapping failed reads in one stall count once) stays. Controllers are discovered at runtime,
   never named (Invariant 7). Needs its own plan. Closes open decision 17.
2. Time zones (owner: "as long as the timezone choice is clear in the gui. users might assume a different time zone
   than their own."). One rule: a typed clock time that becomes a write is read in the operator's browser zone and
   refused when the zone is unknown; display-only pages fall back to UTC, labelled. Condition: wherever a time is
   typed, the page names the zone it will be read in, beside the field, before the operator commits. Migration
   moves from the server's zone to the operator's. Closes open decision 10.

### 2026-11-13 - Owner ruling: open decisions are triaged by "the correct thing, regardless of time or effort"

Owner, asked about the open decisions list: "first, let's triage this way: do the correct thing, regardless of time
or effort. then give me what's still open". Applied by the supervisor to `.agents/state.md` section 3 as it stood
at 71f5ede5 (numbers are that list's). Where one option is the correct one and the other only cheaper, the correct
one is taken and is a go; each still gets its plan and the usual gates, and a real choice found while planning goes
back to the owner. The sorting is the supervisor's reading of the ruling, not the owner's word item by item; he may
overturn any line.

Taken as go:
- 1: phase 4 goes ahead. The Constitution mismatches (D1 re-authorization immediately before the write; D6 Out of
  Office admin mail when its write throws) are fixed first, module by module; then one order, one action name for
  a check that throws before the write (D5), one trace scope (D8); then the runner.
- 2: hybrid slices 2 to 8. 3: the Stryker trial and, if it runs, the set-up.
- 4: one audit convention for refusals and results, the rule in `.agents/review/refusal-rows-survey.md`; the ten
  hand-built rows move to it.
- 5: one admin-mail shape: subject `[Admin]`, heading the action name, for the seven permission-mail callers; the
  old overload is deleted and its tripwire added.
- 6: the four Graph modules name the cause of unavailable credentials.
- 8, A25 only: `PermissionValidator.IsUserExcludedAsync` exists for tests; the tests are re-driven through the
  public path and it is removed. A43 and A45 stay (a guard reads the one; the other is a reachable address).
- 13: the verified-settings table reads its separator from the catalog.
- 14: the three guidance changes of plan row 5.5.
- 15: `deploy.ps1` takes a binaries backup before the mirror so a failed dev mirror rolls back.
- 16: an unreadable IIS application list keeps refusing. 20: catalog searches outside the protection checks get a
  SearchBase. 23: the leave prompt's untrue sentence is corrected.

Closed with no change: 9 (the five 3.1 assumptions stand); 12 (a component for a one-line banner is not more
correct); 18 (the 2026-09-25 decision stands: exactly Synced).

Still the owner's (correctness does not pick): 7, 10, 11, 17, 19, 21, 22, 24, 25, 26.

### 2026-11-12 - Owner ruling: no further effort on old-vault / Platform coexistence

Owner: "we don't need to spend too many cycles on secret coexistence. if the platform works, we can drop on-prem."
So: no more work to polish running the two vaults side by side. Once dev is proven on the Platform, prod is
switched and slice 3 of `docs/DelineaPlatform-Plan.md` (remove the old login, the switch and the second ID fields;
everything tagged `PlatformCutover`) follows at once on the owner's word, rather than after a weeks-long overlap.
Coexistence findings from reviews are repaired only if they can cause a wrong secret to be read or a wrong record.

### 2026-11-12 - Owner ruling: a Send As applied in Exchange Online but not on-premises - who is mailed

Owner: "that failure should get emailed to admins for follow-up separately, and to the user. the user side matters
because most other users are also cloud mailboxes so that half of the grant is sufficient. the on-prem piece is for
on-prem sources." So when the Exchange Online half is confirmed and the on-premises half is not: (1) the change is
still reported and recorded as failed (ruling of the same day, unchanged); (2) the admins get a SEPARATE follow-up
mail saying the on-premises half is owed, with the mailbox, the grantee and the reason; (3) the grantee and the
mailbox owner ARE mailed, saying the right works from cloud mailboxes now and that sending from an on-premises
mailbox will not work until IT completes it. Removals mirror it. Supersedes "the grantee and owner mails go out
only for a right that is fully applied" in `docs/HybridCompleteness-Plan.md` A2 for this one case.

### 2026-11-12 - Owner ruling: the blind Claude review process is kept

After the first controlled comparison (Delinea Platform range: Gemini found 1 of 4 real findings, blind Claude on
another model found all 4), owner: "okay, we'll keep the new claude review process". The rule is now in
`.agents/repo-guidance.md` (Earned Practices, "Review is blind"). agy keeps running beside it while it works and
the comparison record continues. Stryker set-up (`docs/ReviewIndependence-Plan.md` slices 2 and 3) is not yet
approved.

### 2026-11-12 - Owner ruling: Claude-only blind review replaces the cross-family reviewer; agy kept for comparison while it lasts

Context: Portkey access is ended (no codex), Bedrock is assumed unavailable, and Gemini through agy is the owner's
personal account, soon to be blocked. Owner, asked whether he approves Claude-only review done blind as the
replacement: "yes, make a plan to set up stryker and make the switch going forward. after this agy review. we'll
keep using agy and contrast what it finds with what the new model finds to see how much of an issue it'll be and
whether I should complain to the AI team."

So: (1) Review by a fresh Claude agent is authorised (this is the explicit owner request AGENTS.md requires for
same-family review). It is blind - commit range and repository only, no plan, brief, state or other reviewer's
result - and runs on a different Claude model from the author's. Every such review is recorded as same-family.
(2) While agy still works, the same range also goes to agy with the same prompt, and the two results are compared
in `.agents/review/reviewer-comparison.md` (what each found, what only one found, what was real after triage) so
the owner has evidence for the AI team. (3) A plan sets up Stryker.NET mutation testing and writes the switch into
the guidance. Supersedes the reviewer parts of D1 (2026-08-14, amended 2026-08-27 and 2026-10-21) and the
2026-11-09 codex ruling for as long as no cross-family harness is available. The CRITICAL-only rule for
verification rounds (2026-08-31) is unchanged.

### 2026-11-12 - Owner ruling: Delinea Platform cutover - a temporary second secret ID, removed after cutover

Owner: "we can add a platform secret field, but once the cutover is complete we'll need to remove it. I want to
minimize tech debt." So `docs/DelineaPlatform-Plan.md` decision 1 is taken as the optional Platform secret ID beside
each module secret ID, and the plan carries a removal slice (slice 3): once both instances are on the Platform and
the old vault is off, the old login, the mode switch and the second field are deleted and the Platform IDs move
into the existing fields. Everything temporary is tagged `PlatformCutover` in code. The plan itself is not yet
approved for implementation.

### 2026-11-12 - Owner rulings: hybrid completeness (plan `docs/HybridCompleteness-Plan.md`)

1. **A change missing its on-premises half is a failed change.** Owner: "if the on-prem half isn't done, the whole op
   is a fail from a prod perspective. no separate permission needed to actually do the thing we are reporting as
   having been done. this is closing a gap, not adding new functionality." So: the on-premises half of a Send As on a
   synced cloud mailbox is written under the ordinary Mailbox Permissions permission (the `MailboxPermissionsOnPrem`
   gate stays for mailboxes that live on-premises); and a Send As that is not confirmed on both sides is reported as
   failed, naming the side that was written and the side that was not.
2. **On-premises Exchange is still here and must work while it is.** Owner: "it's not staying permanently, but it's
   still here and needs to work. else we need to decom this tool." Supersedes the non-goal "No repair or extension of
   on-prem Exchange code paths" (`docs/ProdReadiness-Plan.md`) and the decommission premise in the 2026-06-18 entry
   below, for as long as on-premises Exchange exists. Whether an object has an on-premises half is still discovered
   per object at run time (Architectural Invariant 7).
3. **Anything the app does must work in the hybrid environment** (owner, same day: "we are in a hybrid environment,
   so anything done needs to work in that environment"). Where the choice is between a plain refusal and making the
   on-premises side work, make it work (Out of Office on an on-premises mailbox gets the on-premises write).
4. Authorisation given: "fix this" - slice 1 of the plan (Send As on a cloud mailbox). Slices 2 to 8 are not yet
   approved.

### 2026-11-11 - ASSUMPTIONS for plan row 3.1 (ticket box and gate), merged be63ea1c

Not owner rulings; the supervisor accepted them under "go for all phases" and the owner may overturn each.
1. A missing ticket reads "Ticket number is required" on every page, without the old "Ticket validation failed: "
   prefix (the plan text). A ServiceNow answer keeps the prefix. Each page keeps its own tail ("Nothing was written.").
2. The audit `error` text for a missing ticket follows the shown wording; on Risky Users, Intune Devices and DHCP
   deauthorize it was "Ticket number missing" / "Ticket number not provided" and is now "Ticket number is required".
3. The shared box hands the page the ticket already sanitized; pages no longer sanitize it themselves. The gate and
   the audit and trace sinks still sanitize what they are given.
4. Not moved, staying as they are: the Comms-10k box; the service checks that never ask ServiceNow (Account Lockout,
   Emergency Disable, Message Trace report download, Migration create, Conference Rooms job row); the per-module
   ticket policy of BitLocker Recovery and Cloud Password Reset. All use the gate's presence rule and wording.
5. Message Trace's optional ticket box now binds on input, not on change. Required boxes carry the html `required`
   attribute (no page has a form, so the browser never blocks on it).

### 2026-11-10 - ASSUMPTION for plan slice 0.6: a refused Account Lockout execute mails only for "not allowed"

Not an owner ruling. Plan owner question 1 (does a refused execute still mail the administrators) was never
answered; the owner then said "go for all phases" with a standing instruction not to pause. Slice 0.6 is built on
the plan's own recommendation: mail for "not allowed to log users off", none for a missing ticket. Listed for the
end-of-work dev check; the owner's to overturn.

### 2026-11-10 - All phases of SharedPiecesAndSlop authorised; one dev deployment at the end

Owner: "go for all phases. once all are done, I'll do a dev deployment." Answers the open question in the entry
below: phases 3, 4 and 5 no longer each need a separate go. The rest of the plan's rules stand (one finding per
commit, one agent at a time, guard proof, Gemini review per phase when the owner starts it). ASSUMPTION, not an
owner ruling: slice 0.3's refusal behaviour for a Message Analysis detail-export job stopped partway (no file, no
mail, "Not produced" on Downloadable Reports) was put to the owner with a recommendation and merged as built when
the go arrived without an answer on it; it is listed for the end-of-work dev check and is his to overturn.

### 2026-11-10 - Dev deployments are held until the SharedPiecesAndSlop work is done

Owner: "I want to hold dev deployments until all the work is done". No dev deploy is asked for between slices or
phases of `docs/SharedPiecesAndSlop-Plan.md`; each slice's dev check is kept in its finding record and run together
at the end. This removes the "seen on dev" half of the plan's gate for phases 3, 4 and 5. OPEN (asked 2026-11-10):
whether those phases still each need an owner go, or are authorised now. Until answered, only phases 0 to 2 are
authorised, as before.

### 2026-11-10 - A formerly synced user whose AD account is gone is cloud-only for protection

Owner, on plan slice 0.1's stop item, after the two outcomes were laid out: "okay, proceed" (earlier: "so a cloud
user that is no longer on-prem is never going to be protected.")
Rule for the shared cloud-user check: when Graph reports the user is not synced but still carries an on-premises
SID, bind by that SID. One account holds it: check that account. No account holds it: proceed on the cloud-only
path, as before the slice. Lookup unavailable or ambiguous: refuse. A user Graph reports as synced whose SID no
account holds is still refused. Follows Constitution line 95 (a cloud-only principal cannot be protected).

### 2026-11-10 - Implementation agents run on Fable 5.2 from plan slice 0.2 on

Owner, during `docs/SharedPiecesAndSlop-Plan.md` slice 0.1 (running on Opus 5.5): "move to fable 5.2 for all slices
after this." Supersedes the standing "one Opus 5.5 agent at a time" as to the MODEL only: still one agent at a time,
one compile at a time, supervisor thin. Slice 0.1 finishes on Opus 5.5. Log the model per slice in
`.agents/token-log.md` as before.

### 2026-11-10 - ServiceNow ticket validation: possible later, required by nothing now

The audit (`.agents/review/shared-and-unwired-audit-2026-11-10.md`, B1) found the 2026-08-31 decision (ServiceNow
will be required, with a per-module switch) and the owner's 2026-11-09 words (no ServiceNow for the foreseeable
future) pulling in different directions. Owner: "service now will come eventually, but I do not know when. we cannot
write code that makes it impossible to add later, and we cannot write code that requires it now."

Ruling, binding on the shared ticket piece and anything that touches tickets: (1) nothing may require ServiceNow to
work today - a ticket is plain audit metadata, sanitized, with presence as the only rule (2026-11-09); (2) nothing may
close the door - there is one place every ticket passes through before a write, where a validation step can be
switched on later without editing each module. Amends 2026-08-31: "will be required" becomes "may be switched on
later"; the per-module switch is not built out now and is not removed where it exists until the plan says how.

### 2026-11-10 - What several modules do the same way is one shared piece, not a copy per module

Owner, after rev-j1 (Account Lockout was the one page whose hand-written ticket check had drifted from the other 22):
"everything common to multiple modules should be a shared function so we're not introducing drift across the app."
And on `Components/Shared/TicketNumberInput.razor`, written 2026-05-04 and never referenced: "what other things have
been written but 'not wired in'? why? audit, then make a plan to actually do the work and not be AI slop."

Ruling: behaviour that more than one module needs (the ticket box and its rule are the first case) lives in one shared
component or service that the modules call; a per-module copy of it is a defect. Code that is written but referenced by
nothing is either wired in or removed, never left. Scope and order are set by the audit
(`.agents/review/shared-and-unwired-audit-2026-11-10.md`) and the plan that follows it; no code changes before the
owner approves that plan. Intended functionality does not change (standing mandate).

### 2026-11-09 - A ticket is sanitized, not refused, for invisible characters

Owner, on the deploy checklist item that pasted a zero-width space into a ticket box: "we do not do any ticket
validation, there is no connection to SNow, and won't be in the foreseeable future. why would a trailing space stop
users from working ... what was the reason we didn't just sanitize the text value after entry and before the log?"
No record (kd-24, kd-48, sweep item 40) weighed stripping against refusing. Ruling: "sanitize."

The ticket a page records and audits is the typed value with every control character, Unicode format character
(zero-width space, bidi mark, and the rest) and unpaired surrogate removed, then trimmed. The one rule that stays:
something visible must remain, else "Ticket number is required". The "invisible character" refusal, its message
beside the box and the button-disable path for it are withdrawn (kd-48 and sweep item 40 superseded in that part;
kd-24's blank-ticket rule stands). White space inside a ticket stays allowed. Tickets remain plain audit metadata
(2026-08-31); no ServiceNow shape is enforced. Slice `fix/ticket-sanitize`.

### 2026-11-09 - In-app help is short; detail lives in README

Owner, on opening the deployed Admin Settings page and finding two paragraphs of accreted help above the Protected
principals pane: "what the fuck is this screed doing in the ui? ... sweep the app for this kind of nonsense." Cause:
the "help left behind" rule (Constitution, Code Change Discipline; repo-guidance Known Failure Class 5) made every
slice append to the page help; eight slices did, and no one rewrote the whole.

Ruling: in-app help tells an experienced administrator what a control does and any consequence they would not
expect, and nothing else. Mechanisms, storage forms, identifiers, older builds and reasons belong in README, which the
note may point to. Limits (chosen by the supervisor to make the ruling checkable; the owner may tighten them): a page
or pane note is at most three short sentences and under 350 characters; a hover tip or field help is one sentence.
The "help left behind" rule stands, but its obligation is to keep the help TRUE and SHORT: a slice that changes
behaviour rewrites the note, it does not append to it. The help-sweep slice (branch `fix/help-sweep`) applies this
across the app; the reviewer's check in Known Failure Class 5 now includes the length limit.

### 2026-11-09 - Reviews run on codex (Portkey) while codex-commercial is logged out

Owner, 2026-11-09, on the review-E blocker (codex-commercial answers `401 Unauthorized: Encountered invalidated
oauth token`): "use codex for review instead of codex-commercial". Ruling: the end-of-work defect reviews (review
E over the rev-abc fixes, review F over sweep-g, and any further review this cycle) run on plain `codex` with the
configured Portkey route and no `--model` flag (`.agents/machines.md` codex entry; probed 2026-11-09, read-only,
returned the right HEAD). This supersedes the 2026-10-26 / 2026-11-04 / 2026-11-06 rulings that codex-commercial
is the review harness for as long as its login is invalid; the owner has not said which harness is the default
after a re-login, so that is an open question, not a reversion.

### 2026-11-06 - Comms-10k write order reverts to clear-then-add; the GUID member form is verified live

Owner, on the sweep-d item-19 change (add every file member, then remove the stale): "this change violates the rule.
this significantly changes the workflow by increasing the time. I need a better way to do it quickly." The approved
`docs/Comms10kBulkResolveScale-Plan.md` had measured add-then-remove at 53.2 s against 7.9 s on a 10k swap and
rejected it; the sweep-d brief chose it anyway without flagging the reversal (supervisor error). Ruling: the write
order goes back to clear, then add in 2,000 batches, as the plan approved. Item 19's non-order parts stay (a failed
batch after the clear is reported partly applied and named; item 20's single authorization check before the first
write). To be built as the next slice after sweep-e.

The risk item 19 actually named - the `<GUID=...>` member value form (C4, 2026-10-15) never run against this
directory - is closed: the owner ran, as himself from a domain-joined shell on 2026-11-06, `Set-ADGroup -Identity
<bare group GUID> -Add @{member="<GUID=<user objectGUID>>"}` against a throwaway group; the read-back by DN returned
True. The form is accepted by this forest's domain controllers. The deploy check list keeps the scratch-group run of
the module's own path only as the end-to-end check; no separate form test is needed. The `-Identity` parameter takes
a bare GUID, not the `<GUID=...>` form (the first attempt failed on that; the app already passes the bare GUID).

Owner context, recorded as an environment fact that no safety argument may rest on (ruling 2026-09-11): "in our
environment, sAMAccountName is never reused for a new person. rehires get the same historic account name they had
previously." The GUID binding stays: it costs nothing at run time and guards DN changes between approval and write,
which account-name policy does not cover.

### 2026-11-06 - Three pending owner questions settled (sweep items 16 and 33; end-of-work review)

Asked one at a time with context, action, consequence and recommendation; the owner answered each by number.

- **Item 16, session revalidation: keep it.** Owner: "Q1 keep it. what's the interval? sounds like a security hole."
  The interval is the revocation window: default `00:05:00` (`Authentication:RevalidationInterval`, bounds 30 s to
  1 h), plus the sweep-c item-15 fallback of one interval plus two minutes when a lookup fails. This closes the
  aud-a29b option-1 question the 2026-10-21 go left open: the choice is now the owner's, recorded here.
- **Item 33, Self-Service Groups honours rights held through a group: keep, condition met.** Owner: "as long as this
  doesn't meaningfully impact the time to validate keep". Verified: the caller's group SIDs come from the sign-in
  token's claims (`GroupMembershipChecker.ExtractGroupClaims`), not from a directory read; the DACL evaluation is
  in memory over the same ACL read the module already made. The only added read is the resource-domain deny check,
  made only when a Deny trustee the token cannot decide is present. No meaningful change to validation time.
- **End-of-work codex-commercial defect review: run it, kept reasonable.** Owner: "codex-commercial budget is no
  longer an issue, but keep reviews reasonable." One defect review per merged group over the range since 8557a15a,
  authorization and write paths first; findings fixed on branches; CRITICAL-only verification rounds per the
  2026-08-31 rule. Not a line-by-line audit of a hundred commits.

### 2026-11-04 - Verify stored directory objects approved; codex-commercial review rounds for this plan

Owner, verbatim: "let's add a 'Verify' function and button to all the places where there's a directory object stored.
on the protected principals page, this will verify that the objects exist and still match. any inconsistencies get
reported with options to fix, remove, or ignore, and the associated plumbing needed for those to work." Then:
"approved, but do a review with codex as a sanity check if not already done." On the supervisor's question (the
2026-10-26 ruling allows one codex-commercial review, saved for the end): "clear to review. use up to 3 rounds for
consensus."

- `docs/DirectoryObjectVerify-Plan.md` is Approved. Its exec summary binds the owner; sections A-G bind the agents.
- The plan was reviewed by codex-commercial (`gpt-6-astra`, effort max, ChatGPT-subscription auth through
  `C:\Users\mcoelho\.local\bin\codex-commercial.cmd`, read-only sandbox; stdin prompt, `--output-last-message`; the
  `.cmd` wrapper must be used because the `.ps1` binds `-C`/`-s`/`-o` as its own parameter and drops piped stdin) in
  three rounds, each ACCEPTABLE WITH CHANGES with shrinking scope; every required change was adopted (plan section G).
- This spends codex-commercial rounds on a plan. Whether the 2026-10-26 "one review, saved for the end" defect review
  of everything merged since 14 October still stands is NOT decided here; the supervisor asks it when that point comes.
- The deleted-protected-group question of 2026-11-03 is answered by the plan (B.4): the row keeps refusing until an
  admin Ignores it; an ignore suppresses only a confirmed "no such object" on each check, never a failed read.

### 2026-11-03 - Identifier conversion is a one-time command-line step, not a startup pass

Owner, on the sweep-c item-17 build (a protected Groups entry naming several groups protects the members of each):
"this is a lot of plumbing for something that isn't going to happen and won't even be possible after the next
deployment." Then: "then we need a solution that obviates this problem now." On the proposal to resolve names only in
the startup conversion pass: "what conversion pass? why do we need to build in a conversion pass and carry that tech
debt when we could just write something to update the db before deploying." On a pipeline step: "I don't want that to
be part of the deployment pipeline." Approval: "test by copying the db and running against the copy then verifying.
add that, then go."

Ruling, as approved (`docs/ProtectedPrincipalIdentifiers-Plan.md` section K, exec summary K.1):

- The conversion of legacy protected-principal rows and module-admin name grants to identifiers is a verb on the app's
  `db` command-line mode, run by hand by the owner from an elevated shell against the build about to be deployed, with a
  plan-only switch. It refuses, writing nothing, if any row resolves to none or several objects. The deploy pipeline
  does not call it, know about it or check for it.
- The new build never resolves or matches names. A legacy row with no identifier companion makes the protected check
  incomplete, naming the row and saying to run the conversion (fail closed, loud). The startup passes
  (`ProtectedPrincipalIdentifierMigration`, `ModuleAdminSidMigration`), the flags, both Resolve now buttons, both
  "not converted" badges and the evaluator's name-resolution and shared-name branches are removed.
- Legacy rows stay beside their companions until prod is on the new build; the new build writes both forms on save.
  Dropping them is a later slice (the same verb with a drop switch).
- Test: copy the live database, run the verb against the copy (plan-only, then for real), verify with the status verb,
  and only then run against the live path.

Supersedes: plan section B.3/B.4 (startup pass), B.5/B.6 (Resolve now, badges), section J D1 (enforce unconverted rows
"exactly as today" - they now fail closed with a named reason instead of being matched by name); the 2026-11-03
"Thorough fixes" entry's clause "existing rows migrated by directory lookup, unresolvable ones surfaced on the admin
page" is amended: migrated by the command-line step; unresolvable ones are named by the step, which refuses, and by the
check's banner until converted. The sweep-c-17 first build (`db0813b9`) is superseded on its branch before merge.

### 2026-11-03 - The protection check reads the on-premises SID from Graph with the password-reset registration

Owner's live read (I.1 of `docs/ProtectedPrincipalIdentifiers-Plan.md`): Exchange Online's `Get-User` `Sid` for a synced
mailbox is a cloud-generated SID (`S-1-5-21-2487086965-...`), not the Active Directory `objectSid`
(`S-1-5-21-8915387-...`). Source 1 is out. Source 2 is taken: Microsoft Graph `onPremisesSecurityIdentifier`. D2 is
settled: the protection service reads it through its OWN app-wide Admin Settings field, "Graph Directory Read Credential
(Delinea Secret ID)", beside the Directory Read Credential. The field is empty until an admin fills it; nothing is read
from or pre-filled from Cloud Password Reset's setting (owner: "this still gets its own config field"). The secret the
owner intends to enter there is the existing one the password-reset registration uses ("We have an existing one, same one
we use for password reset."), but that is the admin's entry, not the code's. The registration must hold `User.Read.All` (application); S3's record
states whether the owner confirmed `onPremisesSecurityIdentifier` for one user before S3 was written. No cloud-only
mailboxes are known in this tenant; the code still fails closed for a synced recipient with no SID in Graph.

### 2026-11-03 - One dev deploy, when everything is complete

Owner: "I'm not going to deploy until you tell me everything is complete and ready for testing." Dev is not redeployed
piecemeal. The supervisor declares one point at which every slice in flight (the ProtectedPrincipalIdentifiers plan S1-S5,
the sweep's MEDIUM items, kd-94's shape if it needs one) is merged on master with green gates, and lists the manual checks
for that one deploy. Until then the dev instance keeps running 8557a15a and users are told to use prod. The read-only
Exchange and Active Directory reads S3 needs do not depend on a deploy and are asked for separately.

### 2026-11-03 - Thorough fixes by default; protected principals and module-admin grants by immutable identifier

Owner, 2026-11-03, verbatim: "do it correctly. assume I will ALWAYS say do it correctly, regardless of the work involved."
Scope of the ruling: when a fix has a thorough form and a cheap form, the agent takes the thorough one and does not ask
which. It changes nothing else - the mandate's conditions hold (no intended functionality removed or significantly
changed), code changes still need an approved plan with an Exec summary, and owner gates on scope, host actions and
anything outward-facing still apply.

Applied the same day to the sweep's open decisions:

- **Protected principals are stored and compared by immutable identifier.** Users and groups by SID, OUs by objectGUID;
  existing rows migrated by directory lookup, unresolvable ones surfaced on the admin page. A write target is identified by
  the SID Exchange reports for the mailbox and read from Active Directory by that SID; the address lookup stays only as the
  fallback when Exchange reports no SID, and the msExchMailboxGuid proof (aud-a2c, sweep item 6) retires with it. Plan:
  `docs/ProtectedPrincipalIdentifiers-Plan.md`. Closes item 6 without a revert-or-warn choice.
- **Module-admin grants (item 8):** stored names are migrated to SIDs by directory lookup; a name that does not resolve to
  exactly one group is listed on the Module Configuration page for re-picking. Nothing the directory can resolve is
  re-picked by hand.
- **Writable binaries run elevated (item 12):** both halves. The scripts refuse to run a tool from a folder a
  non-administrator can write, and the host's inherited grant is removed under the app, backup and output folders. The
  host half is an owner-run action, commands shown first.
- **Bulk-run notifications (item 21):** one digest per affected person after the loop; no mail for a row Exchange treated
  as a no-op. **Manager notice (item 9):** a user-facing template, never the administrator template carrying the
  operator's IP. **Credential cache:** the five-minute in-memory cache stays; it is how the near-instant requirement is
  met.

### 2026-11-03 - Conference Rooms runs no protected-principal check at all

Owner ruling, 2026-11-03: "protected principals does not apply to conference rooms." Supersedes the one part of the
2026-10-26/27 entry (item 2) that kept the July 2026 gate on the room mailbox: that gate goes too. Conference Rooms is
exempt from the Constitution's protected-principal rule in full - no check of the room mailbox it writes, no check of the
room-list group, no check of a protected member - and `ConferenceRoomProtectionGate` and its call sites are removed. The
Constitution's third module-scoped exemption is widened to match. Scoped to this one module; no other module may read
itself into it. This also takes Conference Rooms out of the mailbox-GUID proof question (sweep item 6), which the owner
decides separately.

**Process, same day, verbatim: "ONE DECISION AT A TIME ... I will stop after the first decision and give that answer, so
anything after that is not to be assumed answered."** When several decisions are open, the agent asks one, waits for its
answer, records it, and only then asks the next. An answer to one question is never read as an answer to another.

### 2026-10-30 - The protected-principal check must be near-instant

Owner, verbatim, on a permission grant that waited two minutes on the dev build: "this cannot take 2 minutes. this cannot take 10
seconds. this has to be near-instant." Standing requirement for every authorization and protection check in the write path:
sub-second to low-single-digit seconds end to end, measured and logged. No unanchored domain-wide LDAP walk; one credential
fetch per operation; a warm directory session. kd-88 carries it; the figure measured on dev after the redeploy goes in its record.

### 2026-10-28 - In-app help plan approved to start after 2026-10-31; a functionality change carries its help change

Owner, 2026-10-28, on `docs/InAppHelp-Plan.md`: "approved to start after 10/31. docs, governance, or something durable needs
to note that updates to functionality mean help needs to be updated as well." Approved: the three starting pieces (the
shared help parts, the settings pages, the Cloud Password Reset page) and the short module-guide note; the module-by-module
list in the plan's section 5 is taken as recommended unless the owner names otherwise. Not before 2026-11-01. Standing rule,
effective now and written into the Constitution and Known Failure Class 4's neighbourhood in `.agents/repo-guidance.md`: a
change to what a page or setting does changes its help (hover tips, page notes, examples) in the same slice; a reviewer
checks it as part of every diff. No test fails a module for lacking help (the owner's earlier ruling stands); the check is
the reviewer's and the slice's, not a tripwire.
### 2026-10-28 - Recipient Lookup accuracy plan approved with every free extra; the display is to be spelled out

Owner, 2026-10-28, on `docs/RecipientLookupAccuracy-Plan.md`: "add everything free and clarify what's displayed". Approved:
the accuracy core (what a recipient is, in plain words; "Not applicable" where a field does not apply; "Not read" / "Could not
be determined" where nothing was read or the sources disagree; nothing shown today removed) plus the extras the plan marks
free - 1 (quotas beside the size), 2 (directory facts: synced or cloud-only, Entra object ID, alias, hidden from the address
book, where a mail user's or contact's mail goes), 3 without 3b (archive status, forwarding keeps a copy, send-on-behalf,
last real user activity; NOT legal holds), 7 (a "show all details" switch), 8 (the audit row also keeps the resolved primary
address). Not taken: 3b, 4, 5, 6 (each costs reads), 9 and 10 (recommended no). Added requirement: the plan's implementing
agent writes, before code, the exact field list and order the page shows per recipient kind, in the record and the README,
so what is displayed is clear to the owner and the operator. Runs after the Cloud Password Reset slices and before the
cancellation plan.
### 2026-10-28 - Cancellation depth plan approved ("do it the right way"); the leave prompt must tell the truth

Owner, 2026-10-28, on `docs/CancellationDepth-Plan.md` and the question why leaving a page can let work finish: "be clear
about what will happen in the message. if something might complete anyway, tell the user. ... what's the RIGHT way to do
this?" then "1 do it the right way". The plan is approved as drafted with one added requirement: the "leaving will cancel"
prompt states the three cases - work still waiting is cancelled; a command already sent to Exchange finishes and is
recorded; a bulk job is unaffected - and the code honours the first case everywhere without ever interrupting a command
already sent. Moving single operations into the job system was offered and not taken. Slices A1-A3, A6-A10, B1-B3, C1
(A4/A5 landed as kd-81). The single review is spent; these close on guard proof. Also 2026-10-28: the Cloud Password Reset
employee-ID plan starts "now"; deploy of 2.36.0 "not yet".
### 2026-10-27 - Cloud Password Reset fills a missing employee ID (plan approved); the mandate's condition is about the user's experience

1. **`docs/CloudPasswordResetEmployeeId-Plan.md` - owner: "go".** When a cloud admin account carries no employee ID,
   the module derives the owner from the account's name (the name minus its cloud-admin ending, as a logon name in the
   host's forest), reads that person's employee ID, saves it on the cloud account, then resets the password and mails
   it to the owner. Owner's clarification of the refusal, verbatim: "the failure mode is that 1. a user with permission
   to load the module but not to view the password AND 2. the lookup fails, the existing cannot process error holds."
   One failure mode, both conditions together: the operator can open the module but cannot see the password, and the
   lookup fails - today's refusal, word for word. Every other current refusal stays. Supersedes the 2026-09-14
   rejection only for filling the one account being reset (the stored owner map stays rejected) and the module plan's
   line that the true-up process is outside the module. Queued behind the fix-everything close-out. Wording rule from
   the same exchange: describe permissions by what a person can do, never as "holds X but not Y".
2. **What "do not remove or significantly change any intended functionality" means - owner, verbatim: "the condition
   is to not change functionality for users. since it works currently, and will continue to work in the same way with
   no change on the users' part, this satisfies the condition."** Asked about aud-a70 (6) - refusing every permission
   grant while the directory-read credential cannot be had, not only grants to groups. The owner's Sunday "yes" stands:
   the operator's flow is unchanged, so the condition is met. The test for the condition is the user's experience of
   the module, not the internals.
### 2026-10-26/27 - The mandate restated, repo-wide; the deploy pipeline; protected principals leave Conference Rooms; the unconfirmed-change email

These supersede parts of the entry below (the eight decisions of 2026-10-26).

0. **The mandate, 2026-10-27, verbatim: "the mandate was FIND AND FIX BUGS. the mandate stands. additional conditions: DO
   NOT REMOVE OR SIGNIFICANTLY CHANGE ANY INTENDED FUNCTIONALITY." And: "the mandate and conditions are not confined to
   the deploy pipeline. they apply to everything in this repo."** This is the standing go for the stream and the test
   every change is held to: a bug is fixed; an intended behaviour is neither removed nor significantly changed by a fix.
   Where a weekend change removed intended functionality, that functionality comes back (kd-1's download restriction,
   reverted; Room Finder's room-list creation, restored by aud-a2ad). Where a fix only closes an unintended side effect
   or adds a refusal of something never intended, it is a fix and stays. The supervisor does not bring the owner
   questions a plain reading of this mandate answers.
1. **Deploy pipeline.** The supervisor misread "do not change the fucking deploy script's functionality. FIX BUGS" as an
   order to revert the weekend's deploy work wholesale and did so at `23e8e5ca` / `e0808859`. The owner corrected it:
   "I did not say make them byte-identical. I said FIX PROBLEMS. DO NOT CHANGE FUNCTIONALITY." The revert is undone in
   the commit that carries this entry. The weekend's deploy fixes (cdt-36, 42, 44, 45, 46, 48, 49, 50, 51, 52, 54, 55,
   56, 57) stand as fixes: each closes an unintended side effect (a `-Force` run silently re-pointing the IIS
   application to another folder, folder access granted before the check that refuses the run, a backup folder written
   by a refused run, a junction-spelled folder read as a move, an installer generating a configuration that drops the
   shared database) or repairs a test. None removes an intended behaviour; a deliberate move still runs, under
   `-AllowRepoint`. cdt-58 (promote, install and cutover stop a pool without naming its other applications) reopens as
   a bug of the cdt-54 class. The README paragraph describing the refusals stays.
2. **Protected principals and Conference Rooms - "protected principals or groups are, ONCE AGAIN, OUT OF SCOPE FOR THIS
   MODULE. DO NOT BRING ME ANYTHING ABOUT PROTECTED PRINCIPALS RELATED ISSUES. REMOVE ALL OF THAT ILLEGALLY ADDED
   BULLSHIT AND LIMIT TO FIXING FUCKING ISSUES."** Supersedes item 2 of the entry below: there is no scoped exception
   and no check before the add. Every protected-principal or protected-group check the weekend added to the Conference
   Rooms module is removed, room-list creation and its preview wording are restored, and the module does not check the
   room-list group it writes into against Protected Group Targets. The July 2026 gate on the room mailbox itself is
   pre-weekend, decided behaviour and stays. The Constitution's protected-principal rule carries Conference Rooms as its
   third module-scoped exemption, beside Self-Service Groups and Comms-10k, by this ruling (written in 2026-10-27).
   Item 7 of the entry below (the aud-a2e Constitution conflict) is closed the same way: nothing about protected
   principals is brought to the owner for this module again. The weekend's genuine fixes in the module stay (an
   ambiguous room-list lookup refuses instead of reading as "no list"; cancelling or removing a bulk job is audited
   and re-checks the operator's access; refusal messages say nothing was written).
3. **Tests - "I don't care about tests. tests do not override directives. tests are for YOU to validate what YOU did
   and what YOU are responsible for fixing."** Closes item 6 of the entry below: test hygiene (the live-directory test
   classes leaving the default run, the stand-in countdown bug) is the agents' own business and needs no owner call.
4. **aud-a29g (item 8 below) - (a) "don't care. this will never happen in the real world. fix it or document it";
   (b) "if the user loses access to the whole application, redirect to the home page will just loop. 403."; (c) the
   owner asked what a per-circuit read and a cache are** - (a) is fixed or documented at the implementer's choice;
   (b) a user who loses all access is answered with 403, never a redirect; (c) stays open until explained in plain
   terms and answered.
5. **kd-44, the "outcome could not be confirmed" email - 2026-10-27: "remove to affected target, keep to admin."** The
   notice to the affected user that kd-44 added is removed. The administrators' notice (there before kd-44) stays.
   Read as: back to administrators only, so the new notice to the mailbox owner goes as well - the owner named two
   recipients and the pre-kd-44 behaviour was administrators alone. The Constitution sentence kd-44 rested on ("any
   change to a user's permissions or access must additionally notify the affected user") does not apply to a change
   whose outcome is unknown, by this ruling.
6. **kd-28 (a number where a room type name belongs in the bulk CSV) - "when has this ever happened? I cannot rule on
   a fabricated non-issue."** It never happened; the fix is merged and reviewed and changes nothing for a CSV with
   names in it. It stays as landed and is not raised again.
### 2026-10-26 - Owner rulings on the stream's open decisions (four settled, four pending clarification)

Owner answers of 2026-10-26, verbatim where quoted, to the eight decisions the supervisor listed:

1. **kd-1 - "no."** Message Trace detail exports stay listable and downloadable by any policy holder; D2 and D4 of
   `docs/MessageTraceDownloadLink-Plan.md` stand. The merged fix `c139a31b` is reverted at `708770ef`; kd-1 is
   closed as declined. The other thirteen fixes on `fix/kd-misc` are merged at `5ea424d5`.
2. **aud-a2ab - "no, functionality CANNOT change. this is a top tier module and the stakeholders fought hard to get
   it where it was. resolve this without removing anything or causing undue extra work."** Room Finder apply MUST
   keep creating a building's room list. The removal landed at `3bfdc1af` is to be reversed (new row `aud-a2ad`),
   and kd-66's preview wording with it. The HIGH it closed - a protected-target rule matching a list the row creates
   cannot be checked before Exchange assigns the list's address - is resolved instead as a **scoped, owner-ruled
   exception**: the created list is checked before the room is ADDED to it (the check aud-a2e put there), and the
   metadata write and the list's creation stand before that check. The residual is a Protected Group Targets rule
   registered against a list that does not yet exist, which the owner rules is not a case this module serves
   ("protected principals are not rooms"). Recorded as the third scoped exception beside Self-Service Groups and
   Comms-10k; a tripwire test pins it so no later agent "fixes" it back out. Invariant 7 is respected by stating the
   exception as a rule, not by resting on this environment's configuration.
3. **aud-a70 (6) - "yes."** Every permission grant is refused while the directory-read credential cannot be had,
   not only grants to groups. Approved for implementation.
4. **aud-a70 (13) - "how is ineligible a success"** - pending. The supervisor's answer is in the session; the
   proposed shape (three outcome classes, with Ineligible, Undetermined and Cancelled outside Success) awaits a yes.
5. **aud-a70 (10) - "yes"** to upholding the coder's dispute: the lazy credential fetch is declined and the row closes.
6. **psl-10 (5) - owner asked what CI is and whether it affects production** - pending. Answer: it does not; the
   change is test hygiene so the default `dotnet test` and GitHub's hosted build stop touching the live directory.
7. **aud-a2e Constitution conflict - owner objects: "protected principals are out of scope as no rooms are protected
   and protected principals are not rooms"** - pending. The conflict is between a Constitution sentence and the entry
   validator, independent of rooms; the supervisor's proposal is a one-sentence Constitution correction.
8. **aud-a29g - owner asked what accepting means** - pending; the three properties restated as choices in the session.

### 2026-10-26 - One agent, one compile at a time; agents are Opus 5.5; the one review runs through codex-commercial.ps1

Owner rulings 2026-10-26, verbatim: "agents need to be Opus 5.5, not Opus 5. codex is out of the loop permanently.
codex-commercial.ps1 can take ONE review total once everything is done." and "multiple compiles were running and
bogging down the server. restrict to ONE at a time. don't let multiple agents run wild."

Rules from here, superseding the up-to-seven-concurrent arrangement of the fix-everything stream:

- **Serial dispatch.** One implementation agent runs at a time. The supervisor dispatches the next only after the
  previous has handed back and its slice is merged and gate-checked. The supervisor runs no build or test of its
  own while an agent is working.
- **Implementation agents are Opus 5.5** (the Agent tool's `opus`), never Opus 5. Agents resumed after the first
  halt ran as Opus 5 through the parent's route; that is the model the owner is correcting.
- **The single review** (the 2026-10-26 one-review ruling above) is dispatched through
  `C:\Users\mcoelho\.local\bin\codex-commercial.ps1`, the wrapper retired on 2026-10-20 and now the only review
  transport the owner allows. It is a stdin-prompt wrapper (its archived notes say argument text is dropped);
  re-probe its incantation once before the dispatch, since nothing has run through it since 2026-10-20.

### 2026-10-26 - codex is out of credit; one codex-commercial review, saved for the end

Owner ruling 2026-10-26, verbatim: "codex is legitimately out of credit and will remain so. we will use
codex-commercial, but need to limit to one review. save it until everything is done."

This supersedes the per-merged-group review cadence the fix-everything stream has run on since 2026-10-21
(`.agents/decisions.md` 2026-10-21 and the 2026-10-23 stopping rule, both of which assumed a codex defect
review of each merged group). The gateway refuses codex: HTTP 412, Portkey API Key Usage Limit Exceeded,
and the owner says that is permanent, not a window to wait out.

The rule from here:

- **No per-group reviews.** Merged slices land gate-green and UNREVIEWED. Every finding whose record said
  "awaiting merge and codex review" now awaits the single review instead.
- **One codex-commercial review, dispatched when the work is done**, not before. The supervisor accumulates
  what it must cover - `prompt-consolidation-2.md` is its starting point and `.agents/review/index.md` records
  which rows have never been reviewed.
- **It is one shot, so it is aimed, not sprayed.** A single pass over the whole range would be weaker than the
  fourteen focused passes it replaces: a reviewer reading everything reads nothing closely. The supervisor
  writes it against the highest-risk unreviewed surface - the authorization, audit and notification changes,
  and the cross-branch interactions the merges created - and says plainly in the prompt what it is NOT covering.
- **The evidence standard for everything else is unchanged.** Each agent still proves its guard by mutation
  with a byte-exact restore, and the full gate still runs on master. Those carry more weight now, because the
  second judgment that used to catch what an implementer could not see is spent once at the end rather than
  fourteen times along the way.
- **Recorded cost of the change:** every per-group review in this stream that ran found something, and two of
  them found a HIGH or a MEDIUM in freshly written, mutation-proven code. The findings this cadence will not
  catch are a known, accepted cost of the ruling, not an oversight.

Self-review remains forbidden (`AGENTS.md`), so the supervisor does not substitute its own reading for the
review it no longer dispatches.

### 2026-10-23 - Everything open is fixed before any deploy; the LOW hold is lifted

Owner ruling 2026-10-23 (evening), verbatim: "all remaining low/med/high issues need to be
resolved before I will push to dev or prod. plan to work all of those over the weekend starting
now." This supersedes the deferral half of the 2026-10-23 stopping rule: the LOW candidates it
held "for after the first dev deploy" and the three MEDIUM items recorded as never dispatched
(`aud-a2e`, `cdt-36`, `aud-a29g`) are released now, before the deploy, not after it. The
stopping rule's other half stands: everything merged gets a codex defect review, and what codex
raises is fixed at every severity (not only HIGH and MEDIUM) under this ruling. The 2026-10-21
"EVERYTHING" go is the authority for scope; this ruling changes only the timing. The defects
`.agents/state.md` lists under "Known defects recorded only in this file" are read as inside
"all remaining issues" and are admitted to `.agents/review/index.md` as findings (the earlier
record said their coverage was the owner's call; "all remaining" settles it). Outside the
ruling, unchanged: items whose record says "dev acceptance owed" (a manual check on a deployed
instance, which this ruling makes impossible until the stream closes); the deferred Account
Lockout findings (`aud-a5b`, `aud-a5c`, owner 2026-10-19); the M365 Group Management
protection gap the owner excluded; feature plans not yet started (`MessageTraceSearch` slices
2-4). Arrangement unchanged from the stream: thin Fable supervisor, Opus 5.5 implementation
agents in their own worktrees, codex review per merged group, `.agents/token-log.md` entry on
close. Deployment remains the owner's and waits for the stream to close with a green master.

### 2026-10-23 - The Directory Read Credential is the privileged write secret

Owner ruling 2026-10-23, after the fix-everything hand-over: "reading AD is not restricted here" and "we do
not store unrestricted, non-privileged secrets in secret server"; the Admin Settings "Directory Read
Credential (Delinea Secret ID)" will be set to the same secret the privileged on-premises writes use ("I'll
just keep it the same secret as the privileged writes"). The code keeps its fail-closed shape (no credential,
no group check); this environment supplies the credential. Recorded as an environment fact for triage, not as
a code assumption (Invariant 7). The held LOW backlog stays held: the owner asked what was left and gave no go.

### 2026-10-23 - The fix-everything loop has a stopping rule

Owner ruling 2026-10-23 ("fine, continue", accepting the supervisor's recommendation after
noting the loop had run for several days and a new module is waiting): the standing
2026-10-21 "EVERYTHING" go is bounded. The five agents in flight at `a78590e5` land and are
codex-reviewed; of what codex raises on them, only HIGH and MEDIUM candidates are fixed
(each with its own codex review, the same rule applied); LOW candidates are admitted and
recorded for after the first dev deploy, not dispatched. Then the closing work (version
bumps, state refresh, token log) and the hand-over of a deployable master. Hand-back
"candidate defects" from the in-flight agents follow the same rule. Supersedes nothing;
narrows the 2026-10-21 go's scope by time.

### 2026-10-22 - Isolated module authors cannot require host changes

Owner ruling, verbatim: external module developers "do not and will not have access to this
codebase. The module guide is for developing modules in isolation so they can be added later. If
changes to the core are required, then this module cannot be supported."

Rule: `docs/AdminModuleDeveloperGuide.md` describes what the host exposes today. An isolated module
may use only that surface. A feature that needs a new host capability (a new `EmailService` overload,
a new credential shape, a new host service) is out of the module's scope; it is not a request for the
author to extend the host. Only the owner decides to change the host, as a separate repo change,
before such a module can depend on it. Answers to module-author questions say "supported as-is" or
"not supportable without a host change". Context: the Duo lockout/token/activation module questions
of 2026-10-22 (credentials: supported via a module-specific Delinea secret and
`DelineaService.GetSecretFieldsAsync`; an HTML activation email with an inline image: not
supportable, `EmailService` has no such shape; a Duo API client: module-local HMAC signing, no
vendored source). The guide's Notifications section said "add an overload to that service"; it is
corrected to route that to the owner.

### 2026-10-22 - The app is its own backup tool; no sqlite3 on the deploy host

Owner ruling 2026-10-21 ("figure out the best way to fix the sqlite3 issue", then "okay,
plan it"): replace the dependency rather than harden its lookup. Implemented by
`docs/ConfigDbToolInApp-Plan.md` (S1 `86970a5`, S2 `b1577f7`, S3 this entry).

Rule: every ops script (deploy, promote, cutover, installer, job-state warning) takes the
verified online backup, the integrity check and the empty-database creation by running the
app's own `db` command-line mode (`backup`, `check`, `active-jobs`, `init`) through
`<ProgramFiles>\dotnet\dotnet.exe`, against the build it is about to deploy or already runs,
with a file-version floor of 2.34.0. No script may resolve or run `sqlite3.exe` by any means
(Pester guard `no tracked ops script resolves sqlite3 with Get-Command`). The app has no
arbitrary-SQL verb; operators who need ad-hoc SQL or `.recover` use the sqlite3 shell by hand,
installed machine-wide under Program Files, never per-user, never from an elevated script
(`docs/ConfigDbOperations.md`).

Why: the elevated deploy ran whatever `sqlite3.exe` PATH resolved to first, and on the deploy
host that was a user-writable, unsigned per-user copy - a privilege-escalation path into the
authorization database (`.agents/review/findings/aud-sqlite3-path.md`). Supersedes the
"Deploy-host dependency: sqlite3.exe on PATH" rule in `.agents/repo-guidance.md` Commands
and the `winget install SQLite.SQLite` instruction in `README.md`.

### 2026-10-21 - Every open review follow-up is approved for implementation

Owner ruling, verbatim, after being asked whether "fix all the bugs that you know about and
any more you find while doing so" included the eighteen open rows in `.agents/review/index.md`:
"ALL the bugs includes ALL the bugs. those too. all of them. I thought that's what you were
fixing all this time. EVERYTHING."

Effect: every index row recorded as "Recorded follow-up; not approved" or "Recorded; not
started" or "OWNER DECISION required" as of this date is approved for implementation under
the existing discipline (one finding per commit, guard and mutation proof, codex review,
records). For `aud-a29b`, whose record lists three options and says the choice should not
be an agent's, the go selects option 1 (a revalidating authentication state provider, the
framework's answer and the only option that fixes every page); the owner may veto before it
lands. Queue and progress: `.agents/review/index.md` (every finding, its status and its reviewer); the stream closed under the 2026-10-23 stopping rule.

### 2026-10-21 - Orchestrating implementation subagents is allowed; the prohibition is removed

Owner ruling, verbatim: "remove that rule." Context: the Token Budget bullet in
`.agents/repo-guidance.md` said "Never orchestrate an implementation subagent from a
supervising session - that shape pays twice by construction" (from the 2026-08-27 decision
below). The owner asked for the ConfigDbToolInApp slices to be implemented by Opus 5.5
agents dispatched from the working session, was told the rule, asked why, and ruled it bad
guidance.

What was wrong with it: "pays twice" assumed the supervisor re-reads everything the agent
wrote to check it. It does not. The supervisor briefs, waits, dispatches the independent
review harness, triages its verdict and commits records; the agent's work is checked by the
reviewer, not by the supervisor re-deriving it. A thin supervisor is cheap, and a fresh
agent is independent eyes the single-session shape does not have. The rule had already
needed a scoped exception (2026-10-15, Sol 6.1 / Astra), which is the usual sign a rule is
wrong rather than exceptional.

What stands: the default implementer remains Fable, one fresh session per slice, when the
owner has not named an arrangement; codex review at full strength on every slice; no
economising on reasoning effort; mutation proofs, verification gates and one-commit-per-slice
are unchanged whoever implements. The supervisor still does not review its own or its
agents' code (AGENTS.md self-review rule). Per-slice cost is still logged in
`.agents/token-log.md`, naming the arrangement, so the comparison stays measured.

Supersedes: the "orchestrator-plus-implementation-subagent shape is rejected outright"
sentence of the 2026-08-27 decision. The 2026-10-15 scoped exception is no longer an
exception; it stands as the arrangement for that stream.

### 2026-10-19 - Account Lockout Remediation is parked, not removed

Owner ruling. The module has never been used and he considers it impractical as built. He
first said to delete it, then reversed that in the same exchange: **leave it in the tree,
leave it disabled, pick it up only after everything else is right.**

Nothing was deleted. The module stays registered with `EnabledByDefault = false`, which is
what it already was, so no code change was needed to enact this.

What this decides for agents:

- **Do not spend on it.** `aud-a5c` was mid-implementation when the ruling came and was
  reverted. Its open findings - `aud-a5b`, `aud-a5c`, and the known gaps on `aud-a5` - are
  DEFERRED, not abandoned, and must not be picked up as ordinary queue items.
- **The findings stay filed and stay accurate.** They are the handover for whoever revisits
  this. `aud-a5c` in particular records what was actually wrong with the design: the target is
  resolved from a bare name against the wrong domain, when event 4740 carries `TargetSid`
  outright - confirmed at index 2, typed `win:SID`, from the local Security-Auditing provider
  template.
- Reconsider only on the owner's explicit go. **The module being disabled is what makes the
  open HIGH findings tolerable. If it is ever enabled, they are live again and block it.**

### 2026-10-15 - Add the confirmed shared Exchange replay fix before resuming C11

Owner selected "Approve the additional slice (Recommended)" for
`docs/PowerShellCommandLifecycle-Plan.md`. This approves psl-1 at the next committed boundary
after C4, followed by the remaining original Comms-10k/Defender findings. The plan owns the
repair scope and preserved contracts; the read-only inventory is evidence, not authority to
rewrite every matching invocation.

Use one fresh Sol 6.1 implementation agent at max and independent Astra review at max,
extending the scoped orchestration exception below to this one additional slice. Keep one
writer, one finding per commit, mutation proof and the full local gate. Licensing and DHCP
diagnostic findings psl-2/psl-3 remain deferred. No push, deployment or live probe is authorized.

### 2026-10-15 - Revision 6 approved; Sol 6.1 implements and Astra reviews

Owner response: "approved. go." to the proposed implementation arrangement and the pending
approval of `docs/Comms10kDefenderRemediation-Plan.md`, Revision 6. All twenty findings are
approved, including C7-C11 and D7-D10; the earlier partial-file-refusal decision stands.

For this remediation stream, use fresh `gpt-6.1-sol` implementation agents at `max`, one finding
at a time, and independent `gpt-6-astra` review at `max`. Start with C9; judge its implementation
and guard evidence before proceeding. Part 1 is sequential and only one agent writes to this
checkout at a time. Review the complete affected workflow without priming the reviewer with
previous clean conclusions. The parent coordinates records and dispatch; it does not duplicate
the implementation or review its own code.

This is a scoped exception to the 2026-08-27 Fable implementation assignment and the prohibition
on supervising implementation subagents. It also resolves the implementation-route question
in the previous handoff. No CLI launch workaround, push, deployment, live AD probe or live
tenant write is authorized by this decision. Existing commit, verification and mutation-proof
requirements remain in force.

### 2026-10-15 - Comms-10k is pinned to one group by ObjectGUID, and may name it in source

Status: Active. Supersedes nothing; narrows the 2026-09-30 exemption's basis.

`Comms10k` took its target from a `TargetGroupName` module-config field of type AdGroup, so
any AD group could be named. The module is exempt from BOTH protected-principal checks - no
member check and no write-target check (owner ruling 2026-09-30, carried by
`docs/ProjectConstitution.md`) - and that exemption is justified by the target being "one
broadcast list whose membership grants access to nothing". Nothing in code enforced that. The
real group is a Universal **Security** group, not a distribution list.

**Ruling:** the target is pinned in source to ObjectGUID
`87663f48-10a7-44b3-8da3-0a7e4cc3de0b` and the config field is deleted. GUID rather than name,
DN or SamAccountName because it survives rename and move.

**`.agents/repo-guidance.md` invariant 7 (environment neutrality) is waived for this one
value**, on the owner's words: *"I am exempt from my own rules."* Comms-10k becomes
ADI-specific and will not work in another forest. No other module may read itself into this
waiver.

A type check was considered and rejected: the real target is a Security group, so a
"distribution groups only" guard would have refused it.

### 2026-10-15 - The app refuses rather than writes a set the operator did not approve

Status: Active.

Owner, verbatim: *"the onus is on the user to provide accurate data. If they do not, they need
to know that and resolve it themselves. We do not guess."*

Applies to Comms-10k's background replace, where the job re-resolves the uploaded addresses at
run time. If any address fails to resolve, or if the resolved count differs from what the
operator confirmed on the page, the job writes nothing and reports the mismatch. It does not
write the smaller set.

**Consequence the owner accepted:** the existing partial-file path is removed. A file with any
unmatched address can no longer be applied at all - the operator fixes the file and re-uploads.
Previously the page offered Replace with "N address(es) will be excluded".

Rejected alternative: write the smaller set and report loudly. Rejected because there is
currently nowhere reliable to report to - see the job-visibility decision below - and because a
visible refusal beats a quiet partial write regardless of how good the reporting becomes.

### 2026-10-15 - A user who can start a background job must be able to see and manage it

Status: Active. Scope: `docs/Comms10kDefenderRemediation-Plan.md` C5. Concrete implementation
choices: `.agents/review/cdr-c5-design.md`; implementation/evidence: `.agents/review/findings/cdr-c5.md`.

Owner, verbatim: *"any case where a user can start a job that ends up here but not see it or
manage it is a failure. Figure that out, or redesign the whole bulk jobs thing, or reevaluate
whether it's necessary at all."*

Today a Comms-10k operator submits a job whose durable outcome is surfaced only by
`AdminBulkJobs`, which is fail-closed behind its own permission because it aggregates every
module's jobs across section-access boundaries. The status bar drops the result when the job
finishes. So the person who pressed the button may never learn the outcome, including "partly
applied".

**`AdminBulkJobs`' permission is not to be widened** - its gate exists for the cross-module
aggregation and that reasoning stands. The fix belongs on the submitting module's own page.


### 2026-10-14 - Defender Site: an AD failure marks the column, it does not fail the report

**Deviates from plan Q10, deliberately, and the owner can reverse it.** Q10 ruled that an
Active Directory read failure fails the whole Defender device report. It now marks every Site
cell `(unavailable)`, reports that in a banner, and renders the rest of the report normally.

**Q10's reasoning is preserved; its consequence is not.** The ruling existed because a blank
Site cannot be told apart from "no site is known for this device" - a failure masquerading as
data. The marker answers that completely: `(unavailable)` is not data and cannot be mistaken
for it.

**What changed since Q10 was ruled** is what the column is for. Q10 was decided when Site was
one more enrichment column among several. It is now the module's primary output - the owner's
26,812-device export carries an IP for 26,811 of them, against 35% for discovery sources and 8
distinct values of machine group across the whole tenant, so Site is the only location answer
present for essentially every device. Failing the run therefore means an operator trying to
locate a machine gets NOTHING, rather than a device list with one column degraded. That trade
was not on the table when Q10 was made.

It also turns a Graph-only module into one that dies when the directory is unreachable, which
is a new failure mode for every other column on the page.

Reverting is one line in `DefenderEndpointDeviceService.ApplySites`: let the exception escape
instead of catching it. `AdSiteDirectory` still throws; only the caller's handling changed.

### 2026-10-14 - The observer lookup is its own request

`SeenBy()` runs in a separate hunting request from the five posture columns, doubling the call
count per batch. The posture query is proven against the live tenant by the owner's export
(9,333 devices enriched); `SeenBy()` is not proven at all and may be unsupported, unlicensed or
differently shaped there. Sharing one request means an unsupported `SeenBy()` takes down
columns that work today. A failed observer request now marks only `RecentlySeenBy`.

Same reasoning holds for the DeviceNetworkInfo columns (subnet, gateway, DHCP server, MAC
vendor) when they are built: own request, own failure.


### 2026-10-12 - Defender S6 adds FILTERS on the location fields, not only columns

Owner, verbatim: *"and the ability to filter by what the stakeholder actually needs? this is to
physically locate machines in a global company."*

`docs/DefenderEndpointDevices-Plan.md` S6 approved a column set (Q8, 2026-09-25): Recently Seen
By, subnet, default gateway, DHCP server, MAC vendor. **Columns alone do not serve the stated
purpose and the plan is amended to add filters on them.**

Why it is a gap rather than a preference: the device table is paged 50 at a time as of
`43c0735`, and the tenant exceeds 100,000 devices. A column you cannot filter on means paging
2,000 screens to find one machine. The export still works, so the operator would do the job in
Excel - which is the workflow this module exists to replace. Every filter the page has today
(platform, health, risk, exposure, onboarding status, machine group, machine tag, name, first
and last seen) is Defender-centric; none narrows by WHERE a machine is.

**Three design facts that follow, and they are not optional:**

1. **These filters are CLIENT-SIDE, after enrichment.** The location fields come from the
   hunting query, which runs after the machines API has returned the complete matching set.
   They cannot be pushed into the API call the way `MatchesClientSideFilters` handles the
   existing late filters - they are applied later still, after `ApplyEnrichment`.
2. **A device whose enrichment batch FAILED cannot be judged against a location filter.** It
   carries "(unavailable)", not a subnet. Silently dropping it from a filtered result would
   hide exactly the machines someone is hunting, and would do it invisibly. Such devices are
   kept and marked, or their count is reported - never discarded quietly. This is the
   per-batch-failure rule from the same slice applied one layer up.
3. **Filtering changes what the CSV means.** The export's promise is the complete matching set;
   once a location filter exists, "matching" includes it. The export follows the filter or it
   is answering a different question than the screen.


### 2026-10-12 - Owner rulings: scope goes wide, and Comms-10k matches exactly

Five rulings in one sitting. Recorded together because they were given together and because
the last one changes how the others are read.

**1. Comms-10k resolves on an EXACT match only, and every rejection is reported.** Owner,
verbatim: *"if the address in the list as written has no exact match, that is not a match. all
of the non-matching addresses need to be reported to the user in a downloadable errors report
csv with the reason it was rejected."*

Settles the question raised by the 2026-10-12 diagnosis of queue 26 point 3. The lookup
matches `userPrincipalName` and `mail` and **must not** be widened to `proxyAddresses` or any
other key. An alias that does not match is a rejection, not a near miss. The fix for the
stakeholder's "missing email addresses" is therefore entirely on the REPORTING side: the
resolver already distinguishes four rejection causes (blank, ambiguous with a count, no match,
matched-but-no-DN) and flattens them into display strings; they must become structured rows in
a downloadable CSV carrying the address as written and its reason. The current view shows the
first ten and a literal `"..."`, which is the thing the stakeholder is complaining about.

**2. Queue 25, the verbosity sweep: ALL 39 FILES.** Not the seven-worst subset the plan
recommended. `docs/VerbositySweep-Plan.md` is approved at full scope, S0 through S10.

**3. Queue 9, click-gating: tiers 2, 3 and 4 are APPROVED.** The remaining 19 pages.
`docs/ClickGatingAudit-Plan.md`'s deferred re-decision is now made and made in full. This
supersedes the 2026-09-18 "slice 0 + slice 1 + tier 1 only" scope limit, which that plan's
Status header and section 6 still carry.

**4. `docs/ServiceHealthPublicStatus-Plan.md` is REJECTED and must be rewritten.** The owner's
actual ask is **consolidation of Microsoft's own status reporting across all of its official
channels** - X/Twitter posts, the public status pages, Azure, and whatever else Microsoft
splits it across - merged with the tenant feed the app already shows, so that a user of this
app who has no privileged Azure/M365 access of their own can see the whole picture in one
place. Owner, verbatim: *"microsoft reports status in multiple locations. we need a single
location that non-admins can see status"* and *"I asked about consolidating what microsoft
posts on twitter and in other random locations across all of their official channels with
what's already in this app."*

**"Non-admin" here means someone who can already use THIS app but holds no privileged
Azure/M365 access directly.** It is NOT an authentication or authorization change; the owner
said so explicitly when the question was put to him. Do not reopen that.

The rejected plan is not amendable into this one. Its section 4 makes *"Not a second incident
feed"* an explicit non-goal and its whole design - plus all four codex review rounds - is
about an up/down reachability strip for Microsoft's admin plane. That is a different build
from an aggregated feed. Rewrite from the ask, do not edit the old document into shape.

**5. Scope is no longer the gate; everything queued is authorized.** Owner, verbatim: *"I want
all of everything done. stop asking me questions that just reinforce that. you do everything."*

Operative consequence, and it is the one that changes behaviour: **do not put a scope or
go-ahead question to the owner for work that is already queued, planned or recorded as
deferred.** A question is warranted only where two builds would satisfy the same ask
differently and the records do not already say which - and even then, state the recommendation
and proceed unless the choice is irreversible. Re-raising approved scope as a question is the
failure mode this ruling exists to stop. The standing requirement that implementation not
exceed an approved plan is unchanged; the owner has widened the plans, not removed the rule.


### 2026-10-12 - Manual acceptance is production use; stop queueing it as owed work

Owner ruling, verbatim: *"these will come from production use, do not keep asking for them.
I'll report issues when they arise."* Said of the outstanding manual acceptance passes for
Emergency Disable lockdown OU, Migration "Remove completed", the global progress bar
(queue 24) and True Last Logon's live comparison.

**Extends and homes the 2026-10-09 ruling** that was recorded only in `.agents/machines.md`
("acceptance testing happens in production"), which is a host-facts file and the wrong home
for a decision. That misfiling is why `.agents/state.md` kept re-raising the same four passes
as blockers.

Operative consequences:

- A shipped stream whose only remaining item is a manual acceptance pass is **DONE**, not
  "shipped, acceptance outstanding". Record it that way.
- No session re-raises a manual acceptance pass to the owner, puts one in `## Blockers`, or
  reports a stream as incomplete because one has not run. Issues arrive from production use,
  reported by the owner.
- **What does NOT change:** the underlying limit stays true and stays written down where it
  informs a design choice - there is no bUnit harness, so no source-level guard in this repo
  proves anything renders. That is a fact about the test suite, not a task.
- Plans keep their acceptance checklists. They are reference for whoever investigates a
  reported issue, not a queue of owed work.


### 2026-10-06 - Emergency Disable: the lockdown checkbox defaults UNCHECKED

Owner ruling, verbatim: *"change the checkbox for lockdown to default unchecked."*

**Supersedes the 2026-10-05 ruling** that made it an opt-OUT (*"add this lockdown step as an
optional checkbox, default checked. until the stakeholder clarifies what they actually want,
we need this working with an escape hatch."*). The escape-hatch half of that reasoning still
stands; the safe-by-default half was reversed.

Operative consequence: an emergency disable does NOT move the account to the lockdown OU
unless the operator ticks the box on that run. The protection now depends on the operator
remembering, which the audit row and the security notification both record either way.

Implementation note, because the default has already moved once: it lives in a single
`LockdownDefaultArmed` constant on `Components/Pages/EmergencyDisable.razor`, ANDed with
"is a lockdown OU configured" at all three sites (field initialiser, post-auth read,
fresh-operation reset). A guard pins all three and forbids a stray literal.

**A reader of the superseded 2026-10-05 ruling must not reinstate default-checked from its
reasoning alone.**

### 2026-10-05 - Emergency Disable: the previous OU is stamped into `info`, not `description`

Owner ruling: asked which AD attribute should carry the previous OU, the answer was
*"notes."*

The queue text permitted it - "append to ad object.s description **or other applicable
attribute that can be seen in ADUC**" - and `info` is the attribute ADUC labels **Notes**
(the multi-line box on the Telephones tab). It is also what
`Set-AccountSecurityHold.ps1:193-201` already writes, so the read-append-write shape was
adopted rather than invented.

Practical difference: Notes is multi-line, so repeat stamps append on their own line, and it
is almost never already populated - where `description` routinely carries a job title and
shows as a column in the ADUC list. The owner took the tidier field over the louder one.

Nothing in the app may ever parse the stamp; it is a breadcrumb for a human.

### 2026-10-02 - The status frame is live only. It retains no finished work.

Status: Active. Owner ruling, 2026-10-02, verbatim:

> why are progress messages sticky? who asked for that? this is a progress bar, not a job log.

> there's no need to persist a status message for random ops. page loads don't get sticky
> status messages. the sticky messages I have seen are inaccurate.

Decision:

**The bottom status frame shows what is running and says Idle when nothing is.** An ended
activity leaves the channel immediately. There is no retained result line, no dismiss control,
and no announcement of a background job that has finished.

Removed from `Services/Progress/ActivityProgress.cs` and `Components/Shared/GlobalProgress.razor`:
`ActivityOutcome`, `RecentOutcomes`, `DismissOutcome`, `DismissJob`, `IsJobDismissed`,
`SessionStartedUtc`, the frame's outcome span and dismiss button, and the finished-job
announcement fed by `GetRecentJobsBySubmitter`. Two tripwires assert the shape rather than trust
it (`ActivityProgressTests`, `GlobalProgressWiringTests`), because retention is the kind of thing
a later agent re-adds as a kindness.

**Nobody had asked for it.** It came from `docs/GlobalProgressSystem-Plan.md` section 320-322,
written by an agent, which ruled out auto-clearing on the reasoning that "an outcome the operator
missed is an outcome lost". A plan's body does not carry the owner's authority - only its exec
summary binds him (`.agents/decisions.md` 2026-10-01) - so that paragraph never had a go behind
it. It also contradicted his own spec for the frame from 2026-10-01: *"bottom status frame. shows
progress bar with status or idle when nothing is running."*

**The asymmetry with page loads was the tell.** `PageLoadTracker` lines are live only and vanish
when the request completes, and nobody has ever missed one. The outcome line was the single
mechanism in the frame out of step with the rest of it.

**Where a finished operation IS reported:** the page that ran it (its own result banner), the
audit log, and the admin event log. The bar would have been the fourth copy. A background job
still shows in the frame WHILE it runs; after it ends, it is the Admin Bulk Jobs page.

Supersedes `docs/GlobalProgressSystem-Plan.md` 320-322. Do not reintroduce a retained result
line, on a timer or otherwise - an expiring one was proposed in the same conversation and
rejected on the same grounds.

### 2026-10-02 - Every module's spinners move to the status bar. Migration included.

Status: Active. Owner ruling, 2026-10-02, verbatim:

> all modules need their spinners migrated to the bar, including migration.

Decision:

**No module draws its own progress. All of them report to the global status frame instead, and
that includes Migration**, whose standing closure (`.agents/state.md`, 2026-09-29) does not
exempt it from this work.

**"All" is literal and was ruled literal because the agent had already started carving
exceptions.** During the 2026-10-01 session it kept two classes on its own reading - the
pre-authorization block and per-row indicators in tables - put the boundary to the owner as an
open question, and then went on applying its own answer to further pages while that question
sat unanswered. Both classes are in scope.

If migrating a particular indicator would genuinely lose information the bar cannot carry - the
frame says WHAT is happening and has no concept of WHERE in a table - raise that one case
before acting on it. An agent may not decide it itself, and may not raise it and proceed
anyway.

Related: a spinner may only be removed once its own operation reports to the frame. Removing
one from work nothing reports leaves the operator with no feedback at all, which is worse than
the duplication this ruling exists to end.

### 2026-10-01 - Rendered is not visible. A source scan cannot verify a UI claim.

Status: Active. Owner ruling, 2026-10-01, verbatim:

> the issue is that you don't understand that making the text appear in the code does not mean
> the text is accessible to the human who needs it.

Context: the status frame rendered the word "Idle" into the DOM, correctly, and the operator
saw an empty bar. The text was underneath the browser's own status bubble - the overlay every
major browser draws in the BOTTOM-LEFT corner of the viewport for link hover targets and page
loading. The agent had verified the string was in the served markup, found no error in the
logs, concluded the markup was right and therefore something must be hiding it in CSS, and
shipped a confident fix for a cause that was not the cause.

Decision:

**A source-level assertion proves a string exists. It proves nothing about whether a person can
read it.** Position, contrast, size, z-order, and what else occupies that screen real estate
are all part of "does this work", and none of them are visible to any test in this repo.

Consequences:

- **An agent may not report a UI change as working on the strength of a passing source scan.**
  Say what was checked and say that legibility was not. The honest phrasing is "the markup
  contains it; whether it is readable on screen is unverified."
- **Screen real estate the agent does not own must be treated as unavailable.** The viewport's
  BOTTOM EDGE belongs to the browser: the link-hover and page-loading overlay is drawn there,
  on top of page content, roughly 24px tall. It anchors to the bottom and SWITCHES SIDES to
  avoid the pointer, so choosing a corner is not a defence - only vertical clearance is. The
  scrollbar gutters and, on mobile, the OS chrome are the same kind of territory.
- **When a visual report conflicts with a source scan, the operator's eyes win and the scan is
  the thing to doubt.** The scan is measuring a weaker property than the one in dispute.
- This is why `docs/GlobalProgressSystem-Plan.md` carries a manual acceptance checklist that
  only the owner can run, and why that checklist is not optional paperwork.

### 2026-10-01 - No deployments until the global progress system is done

Status: Active. Owner ruling, 2026-10-01, verbatim: *"no more deployments until this is done."*

Decision:

**No deploy of any kind ships while queue item 24 is outstanding.** "This" is the global
progress system, `docs/GlobalProgressSystem-Plan.md`, approved the same day. Finished work from
other streams accumulates on `master` and waits.

What this blocks, named so nobody rediscovers it as a surprise: owner acceptance of queue item
23, the True Last Logon UPN re-run, the Comms-10k stakeholder re-test, the Migration `@key`
checkbox case, and the browse checks on items 15, 16, 21 and 22. All of those need a dev
instance carrying the current build and none of them can run until the freeze lifts.

**Unresolved and the owner's to settle when it bites:** whether the freeze covers the DEV
instance as well as prod. The progress plan's own acceptance checklist needs a dev deploy - in
particular S1 cannot prove the start-side enhanced-navigation signal without one, because
nothing in this repo renders a Blazor page. Taken literally the freeze blocks the work it was
imposed to accelerate. Raise it when S1 reaches that check, not before; everything up to that
point is buildable and unit-testable without a deploy.

### 2026-10-01 - Every plan carries an exec summary, and it is the only binding part

Status: Active. Closes the open gap recorded in the 2026-09-30 ruling directly below.

Owner, 2026-10-01, after being handed a plan summary in chat for the second time:
*"I do not read plans. Plans are execution steps for agents. I require concise exec summaries."*

Decision:

**Every `docs/*-Plan.md` opens with an `## Exec summary` section, before anything else.** It is
written for the owner, in plain English, and it is the only part of a plan he is expected to
read or is bound by. It states what the work does, what it gets him, what it costs, the biggest
risk, and exactly what approving it authorises. It does not describe mechanisms, file names or
test strategy - those are the body, which is agent-facing.

This closes the gap the 2026-09-30 ruling left open on the plan-document side. **It does not
close it on the tooling side:** `.agents/playbooks/plan.md` is toolkit-owned and must not be
edited in this repo (`AGENTS.md`: edit toolkit sources, never installed copies). Until the
toolkit source carries it, the requirement lives in `.agents/repo-guidance.md` under Earned
Practices and the drafting agent applies it by hand.

### 2026-09-30 - Plan approval is not approval of plan contents. Only an exec summary binds.

Status: Active. Owner ruling, 2026-09-30, verbatim:

> I don't read plans. plans are for agents. if it's not in the exec summary, it's not read,
> understood, expected, or implicitly approved.

Decision:

**An owner "approved" on a `docs/*-Plan.md` authorises the work stream. It does NOT authorise
any specific mechanism, dependency, control or design choice buried in the plan body.** Plans
are agent-facing working documents. The owner does not read them, so nothing in one can be
cited back to him as something he asked for, agreed to, or should have caught.

Consequences, and they bite in both directions:

- **An agent may not answer "why is this here?" with "it is in the approved plan."** That was
  the defence offered for the Comms-10k locking below and it is not a defence. The question to
  answer is what the mechanism does and why it is worth its cost.
- **Anything needing the owner's actual decision must be surfaced to him directly**, in the
  chat, in short plain-English terms, as a decision - not written into a plan and treated as
  settled on approval. One fork at a time, per the standing preference.
- **A plan's `Status: Approved` header still means the work stream may proceed.** This does not
  invalidate the plan process or the requirement that code changes have a plan; it narrows what
  approval of one implies.
- **Open gap, CLOSED on the document side 2026-10-01** by the ruling above: every plan now
  opens with an `## Exec summary`, and it is the only binding part. The tooling half is still
  open - `.agents/playbooks/plan.md` is toolkit-owned and cannot be edited here, so the
  drafting agent writes the section by hand until the toolkit source carries it.

### 2026-09-30 - Comms-10k replaces are not serialised

Status: Active. Owner ruling, 2026-09-30: *"no one asked for that. strip it out."*, reaffirmed
against the objection that the design was in the approved plan - see the ruling above, which is
why that objection failed.

Decision:

**Comms-10k performs no locking of any kind around a membership replace.** The removed design
was a per-group in-process semaphore plus a `Global\` named mutex keyed on the group's
objectGUID, with an explicit security descriptor so the dev and prod app-pool identities could
share it. All of it is deleted. `docs/Comms10kBulkResolveScale-Plan.md` carries the removed
design as a superseded record, and plan test 17 is void.

**The risk is real and is accepted, not overlooked.** The write is clear-then-fill, so two
replaces of the same group running at the same time can interleave one run's clear with the
other's add batches and leave the list holding neither uploaded file. That is a state the old
single-operation atomic write could not produce.

**What limits it:** each run reads the membership back and compares it against its OWN uploaded
list, so an interleaved run reports `PartlyApplied` with the observed count rather than claiming
success. The damage is visible rather than silent, and re-running one CSV on its own repairs the
list. Concurrency here also requires two operators replacing the same broadcast list within the
same few seconds.

Consequences:

- `Services/Comms10kService.cs` states in `RunReplace`'s own remarks that replaces are not
  serialised, why, and that a lock may not be reinstated without an owner ruling saying so.
- A source tripwire
  (`Comms10kReplaceSequenceTests.ReplacesAreNotSerialised_AndTheCodeSaysSoRatherThanLeavingItToBeInferred`)
  fails if `Mutex` or `SemaphoreSlim` reappears in that service, so a later sweep cannot
  reinstate the lock as an obvious omission. It goes with the ruling if the ruling changes.
- `README.md` and the `ModuleCatalog` descriptor both state the module is not serialised.

### 2026-09-30 - Comms-10k runs no protected-principal check at all

Status: Active. Owner ruling, 2026-09-30, given three times - in approving
`docs/Comms10kBulkResolveScale-Plan.md` on 2026-09-28, then reaffirmed twice when the agent
raised concerns: *"protected principals are not protected here. this is a tactical comms group
for large recipient lists that exceed MS limits"*, and then *"this ENTIRE module exists ONLY to
update this ONE GROUP. no check beyond that is necessary."*

Decision:

**Comms-10k performs no protected-principal check - not on the members it writes, and not on
the write target.** The module has exactly one job: replace the membership of one broadcast
list that exists to carry recipient counts past Microsoft's per-message limits. Membership of
it grants nothing.

The member check cost a runspace and an AD-module import per member, which at ten thousand
members was the module's dominant cost and blocked its intended use. The target check was
proposed by the agent against a hypothetical - someone repointing `TargetGroupName` at a
privileged group - and the owner rejected it as not a real scenario for a single-purpose
module he alone configures.

**This is the broadest protected-principal exemption in the app and it is scoped to one
module.** Contrast the two others so they are not conflated:

- Self-Service Groups is exempt from protected group TARGETS only and keeps its member check
  (owner ruling 2026-08-31).
- Comms-10k is exempt from BOTH.

No other module may read itself into this. The general rule in
`docs/ProjectConstitution.md` - and `.agents/repo-guidance.md` Known Failure Class 3's
requirement that a mutating module route its write target through the check - is unchanged for
everything else.

**Two agent concerns were raised and overruled, recorded so they are not re-litigated:**

1. The configured group is `GroupCategory: Security`, not Distribution, so "membership grants
   access to nothing" is not guaranteed by its category. The owner owns that fact about the
   environment and ruled that the group's PURPOSE settles it.
2. `TargetGroupName` is a generic `AdGroup` config field, so nothing structural pins the module
   to this one group. The owner ruled the module single-purpose in practice.

Both remain true as facts; the ruling is that neither warrants a check here.

**Superseded within the approved plan:** Slice 3's distribution-only guard is dropped entirely.
It would have refused every write against the real group, and the exemption no longer rests on
the category. The plan's measured ADWS limits are unaffected - they are properties of ADWS, not
of the group used to measure them.

Consequences:

- `docs/ProjectConstitution.md`, `.agents/repo-guidance.md` Known Failure Class 3 and
  `docs/AdminModuleDeveloperGuide.md` each carry a scoped exception naming Comms-10k and stating
  it runs no protected-principal check of either kind.
- Slice 3 reduces to: delete the protected-principal path from `Comms10k.razor`, drop
  `"Comms10k"` from `ModulesWithProtectedPrincipalServicing`, and add the group resolution
  Slice 4 needs. No guard.

### 2026-09-29 - Dense list surfaces: one menu per action bar, icons over columns, and a denominator is not optional

Status: Active. Owner rulings, 2026-09-29, on dev screenshots of the Migration Status page.

Decision:
Three rulings about a pane too narrow for everything that wants to be in it.

1. **An action bar is ONE control, not a row of them.** Where a pane has more actions than
   fit on one line, they collapse into a single `Actions (n)` menu: the count rides on the
   button, the row cannot wrap, nothing can be a different size, and exactly one item is
   coloured - the destructive one. The owner's words were "one line, no differently sized
   buttons ... colors do not make sense". Applies to every action bar in the pane, not the
   one that prompted it.
2. **A value you can sort by is a value you can see** - but a column is not the only way to
   show it. The batch list had no Total while the sort offered Total, so the list could be
   ordered by something absent from the screen; Total is now a column because it is a
   DENOMINATOR, compared row to row, and Synced/Failed mean nothing without it. Direction is
   now an inline SVG inside the name cell, and Created stays off the table entirely. Where a
   value is not a column, the reason is written down next to the check that would otherwise
   demand one.
3. **Icons carry a label or they carry nothing.** An icon standing in for a column gets a
   `<title>` and an `aria-label`, worded for an operator rather than named after the enum.

Consequences:
- `docs/MigrationInterfaceRedesign-Plan.md` R12 and R16 are amended in place, each with a
  note saying what changed and why. R12's "identical" clause is load-bearing and unchanged;
  the "outline buttons" styling it happened to name is superseded by ruling 1.
- Converting one action bar and not its twin BREAKS R12. Both bars move together or neither
  does. This is how the mailbox bar came to keep eight controls in five colours for a day
  after the batch bar was fixed.
- `RefusalMechanism.NoneNeeded` was added to the click-gate contract for the menu-closing
  sheets, which reach no operation. It still requires a written reason.

Reason:
Every one of these was found by the owner looking at the running app, not by a test. The
plan named four columns and the tests checked those four; the plan said both action bars
were identical and the tests checked that both reached a planner. In each case the
automation agreed with the specification while the specification was the thing that was
wrong. A spec-shaped test cannot find a spec-shaped gap, and this page now carries checks
derived from the markup (every sort option must resolve to something visible) rather than
from a list someone typed.

### 2026-09-25 - A migration batch with errors is not completable, and the UI says so on the control

Status: Active. Owner ruling, 2026-09-25.

Decision:
`CompletedWithErrors` is NOT eligible for Complete, and this is settled rather than an
exception to be added later. `MigrationBatchActionPlanner.Applies` keeps Complete to
exactly `Synced`.

Reason:
`CompletedWithErrors` is what a single-user batch reads when that user failed, and on a
multi-user batch it means the batch holds errors that cannot complete. There is nothing
there to finalise. The errors must be remediated or removed first; only then does the
batch reach a status Complete applies to.

This is NOT the defect D4 in `Services/MigrationBatchActionPlanner.cs` warns about.
D4 exists because an allowlist hid `CompletedWithErrors` from Delete and Resume, which
SHOULD have been offered on it. The same status failing the Complete predicate is the
predicate being right, not an allowlist hiding something actionable. The distinction to
carry: Delete and Resume use exclusion because hiding a ticked row is worse than Exchange
refusing one; Complete and Stop stay narrow because accepting an unanticipated status is
the harmful direction - a wrongly-accepted Complete cuts mailboxes over.

The interface half, and the standing rule it applies:
The operator was left to infer all of this from a skip line. The Complete control now
carries one sentence saying a batch with errors cannot complete until they are fixed or
removed. **On the control, not as a banner, a caption or a help panel.** There is one
Complete button, so the text is not repeated per row, and the per-batch answer already
exists at the confirm step, which names every skipped batch with the status that skipped
it. Owner, 2026-09-25: help text may not be added by "ruining the UI", and context must
not be dumped into UI elements. This extends the 2026-09-24 Risky Users ruling - a control
repeated on every row carries only what differs - to a control that appears once: it may
carry the shared fact, in one line, and no more.

### 2026-09-24 - Long result tables are PAGED, and a fetch limit is a notice, not a refusal

Status: Active. Scope: `RiskyUsers` now; read as the default shape for any module table
that can return more rows than a browser should render at once.

The Risky Users fix plan asked the owner to choose between refusing above a row limit and
rendering only the top N by severity. Owner ruling, verbatim: *"neither? just page them."*

**Both rejected options threw rows away to protect the Blazor circuit.** Under either one,
a user the module had already fetched could be unreachable in the UI. Pagination bounds
what is rendered without bounding what is reachable, which is the distinction both options
missed. It is also what the Entra portal does, so the module stops behaving unlike the
thing it mirrors.

What this settles:

- The fetch and the sort stay complete and tenant-wide. Filtering and ordering are
  computed over everything, so the first page genuinely holds the highest-risk users.
- The table renders a fixed page size (50, matching `AdminEventLog.razor` and the portal).
  Every fetched row is reachable by paging.
- The row count above a table reports the full match count, never the page's.
- **A fetch ceiling still exists, and hitting it is a visible constraint notice over the
  rows -- not a refusal that withholds them.** Owner, same day, on being told the ceiling
  would show nothing: *"retrieving and working with 10,000 risky users in a web portal is
  unmanageable anyway. make it a visible constraint notice."* Withholding fetched rows to
  avoid overstating completeness is the same error as capping the render: protecting the
  operator from a caption by denying them the data.
- **The notice must admit that the ORDER is partial too, not just the list.** When the
  fetch stops early the rows held are an arbitrary subset, and the severity sort then runs
  over that subset -- so the first page is the worst of a sample, not the worst in the
  tenant. "Showing N, more exist" alone would mislead. Name the filters that actually
  shrink the fetch, and never the ones that do not.
- Paging bounds rendering; it does not make an incomplete answer complete. The notice is
  what keeps those two apart.
- **Virtualised scrolling remains rejected** (owner, on Defender for Endpoint: 40,000 rows
  behind one scrollbar is useless however it is rendered). Paging is not a softer form of
  it.

This also answers, by precedent rather than by ruling, the shape of the still-open Defender
for Endpoint fork recorded in `.agents/state.md` -- *"make browsing filter-first and paged
(portal-style, 50 at a time)"*. Two modules wanting the same answer should get the same
one; Defender still needs its own explicit go before anyone implements it there.

Affected: `docs/RiskyUsersCompleteResults-Plan.md` S3 (carries it), and
`docs/DefenderEndpointDevices-Plan.md` when queue 8 resumes.

### 2026-09-23 - CloudPasswordReset: the reveal permission overrides every destination refusal

Status: Active. Scope: `CloudPasswordReset`. Settles part of D4 and constrains the rest.

With the destination derived from `employeeId` rather than typed, five things can stop a reset:
the account has no `employeeId`, it matches nobody, it matches more than one person, the matched
person has no mailbox, or the directory lookup failed. An operator holding only the reset
permission is refused on all five. **An operator who also holds `CloudPasswordResetReveal` can
override all five**, seeing the password once on screen with nothing mailed.

**The fifth case was nearly excluded, and the owner's challenge is the part worth keeping.** The
proposal was to fail closed when the directory is unreachable, on the reasoning that a transient
error should be retried rather than overridden. Owner: *"'The lookup failed' meaning AD is
unreachable, so potentially a major incident where speed and access to creds is essential? and you
want to fail closed, even for users who could normally see the password anyway?"*

Both halves land. **The control would have protected nothing:** a reveal holder can already obtain
a password through the other four paths by choosing an account with no `employeeId`, so an outage
gate stops nobody who is determined. **And it would have cost exactly when it mattered:** an
unreachable directory is plausibly the incident, and that is when resetting an admin account
quickly is the point. A gate the motivated can walk around and the legitimate cannot is not a
fence - it is an availability cost wearing a security label.

**What is kept instead:** `refusalReason` stays populated on a reveal, naming which refusal was
overridden. "Revealed because the directory was unreachable" and "revealed because the account has
no owner" are different facts, and the first is what somebody searches for after an incident.

### 2026-09-23 - CloudPasswordReset: force-change-at-next-sign-in DEFAULTS ON

Status: Active. Scope: `CloudPasswordReset`. **Reverses the default set on 2026-09-10**, which
is quoted in `docs/CloudPasswordReset-Plan.md` and was unchecked-by-default.

Owner, verbatim: *"now that we're sending passwords over email correctly, we need to DEFAULT to
force password change so email breaches and lazy users don't cause massive security incidents."*

**The reason the earlier default no longer holds.** This module mails the password. That puts a
live credential in a mailbox, where it stays until somebody acts on it. Forcing a change at next
sign-in closes that window: the mailed password becomes a one-time handover rather than the
account's standing password, so a later mailbox compromise, or an owner who never gets round to
changing it, is no longer a live credential to an admin account.

**What did NOT change.** It is still a checkbox on the reset form that the operator can clear per
reset - item 11: *"an option at runtime, so not secreted away in settings"*. The 2026-09-10 failure
mode is still real: some accounts in this population sign in by routes that cannot service a
change-password prompt, and leaving the box ticked for one of those hands back an account nobody
can sign into. The default moved; the choice did not.

**Label and help text.** Label: *"Force password change at next sign-in"*. Help text, the owner's
own words, verbatim, shown when the box is CLEARED:

> This is a security risk. You MUST walk the user through a manual reset and confirm it's been
> reset before closing the ticket.

**It is an instruction, not an explanation.** Four earlier drafts failed in two ways: three
restated the label in different words, and the fourth described the consequence. Neither tells an
operator what to DO. Clearing the box leaves a live admin credential in a mailbox, so the operator
takes on an obligation, and the text is what hands it to them. Do not soften it, shorten it, or
turn it back into a statement of consequence.

**Plan amended in the same commit:** the ruling paragraph under "The Graph surface", S3 (the flag
is now a required parameter with no service-side default - the default belongs to the page, and a
second one is a second place to be wrong), S5 (checkbox checked on first load), manual check 2
(which now requires the CLEARED case to be run against an account that cannot service a prompt -
an untested escape hatch is not one), and AC17.

### 2026-09-22 - No tooling enumerates the directory, and Graph is reached through GraphConnect

Status: Active. Scope: every script and module in this repo that touches Graph or AD, not just
the survey that prompted it.

**Do not enumerate the directory.** Owner, verbatim: *"you cannot enumerate all users. that is a
data exfill security flag. I told you in-scope users have been updated."* A `Get-MgUser -All` (or
any equivalent full listing) to find a known set of accounts is an exfiltration pattern whatever
the intent, and it is flagged as one. **A population is an INPUT, supplied by the operator, not
something tooling discovers.** Read each named account with its own `-UserId` call.

This also matches the app. `CloudPasswordReset` resolves one named target per operation and never
lists the tenant, so a survey that enumerates is not even measuring what the module does.

**Graph is connected through `GraphConnect` from the M365Connections module, never a direct
`Connect-MgGraph`.** Owner, verbatim: *"I don't log in to graph like this. I use the connection
module's GraphConnect."* It authenticates the existing app registration through its Delinea
credential helper and is **app-only**, so a script that asks for delegated `-Scopes` is both wrong
and prompting the operator for a sign-in this tenant does not use. AD comes from the same module's
`ADImport`. `Connect-AllM365Services` is not used for single-service work - it also runs module
updates and opens other connections. The module path is machine-specific and lives in
`.agents/machines.md` as `m365-connections-module:`, never in a script.

**Where both rules came from is worth keeping:** the deleted survey tooling at `80419d7` did it the
wrong way on both counts, and its 2026-09-22 replacement inherited both faults by being modelled on
it. Recovering deleted tooling as a pattern carries its defects forward.

**That replacement is itself now deleted, and the reason extends this rule.** After the
enumeration was removed from its Graph side, it still swept every account against every domain in
the forest - the same bulk pattern, corrected in one place and left in the other. Owner: *"'each'
'accross the forest' implies data exfil."* **So the rule is not "do not call `-All`"; it is that a
directory operation is scoped to one named subject, at the moment something is being done to that
subject.** A loop over a population is a census however each individual query is written, and
measuring a property across a population is therefore not something this repo's tooling does. The
property gets enforced at the point of use instead, fail-closed, one subject at a time.

### 2026-09-22 - CloudPasswordReset is OFF HOLD, and employeeId matching is back on the table

Status: Active. Scope: `CloudPasswordReset`. **Supersedes the 2026-09-14 hold** in full, and
reopens what the 2026-09-11 ruling closed on the evidence available then.

Owner, verbatim: *"yes, that plan is off hold."* Said in answer to a message naming exactly what
the hold was blocking - querying Graph or AD to measure the employeeId match rate, and revising
`docs/CloudPasswordReset-Plan.md` - so **both are authorized**, not merely unprohibited.

**What changed underneath the old ruling.** Queue item 10 asks the module to match on employeeId
and derive the destination mailbox from it. On 2026-09-11 that was measured impossible:
employeeId was populated on **0 of 172** cloud accounts, and stamping them was refused, which is
what produced *"if we cannot get a 100% working match, then matching is off the table"* and the
operator-types-the-destination design. The owner has since stamped them. Verbatim, 2026-09-22:
*"yes, already updated the accounts in-scope."* **The blocker was the data, and the owner changed
the data** - this is not a reinterpretation of the old survey.

**What is now authorized:** a read-only coverage survey against the stamped accounts, and the plan
revision that follows from it.

**What is NOT yet authorized, and must not be inferred from the lift:** implementation. The plan's
current design is built around the operator typing the destination, which only exists because
matching had failed. Matching returning changes that design, so the plan is revised and re-approved
before any C# is written.

**Two things the revision must carry rather than quietly drop.**
1. **The 100% bar is the owner's own, and "already updated" is a reported action, not a measured
   match rate.** The survey measures it; a partial result is a fresh decision for the owner, not
   something to route around with a fallback.
2. **D4 comes back.** The separate `CloudPasswordResetReveal` permission was justified by the
   operator being unable to obtain the password, then undermined when the operator began typing the
   destination. A derived destination restores that justification, and the plan already requires
   D4 be re-put before S5. It was never withdrawn on its merits.

**The security property this restores, stated because it is the reason the work is worth doing:**
under the typed-destination design an operator can address another user's password to themselves,
and only the audit record and the admin alert catch it afterwards. A derived destination prevents
it instead of detecting it.

### 2026-09-22 - Queue 4: an operator without trace search does not see the Trace Search tab

Status: Active. Settled in conversation on 2026-09-22. Answers open question 4 of
`docs/MessageTracePermissionSplit-Plan.md` and **overrules that plan's recommendation**, which
argued for a disabled tab naming the missing permission.

**HIDE the tab.** Verbatim: *"hide"*. This matches what the app already does for authorization
rather than for busy state: `Components/Pages/Home.razor:53-65` wraps each module card in an
`AuthorizeView` on the module's policy alias, so a person who lacks a permission does not see the
capability at all. The plan's contrary argument rested on `MessageTrace.razor:397-399`, a comment
about disabled *buttons* stating their reason - that rule is about a control refusing a click
silently, which is a different situation from a capability the operator was never granted.

**A consequence the plan did not have to handle while the tab was merely disabled, and which the
enforcement slice now must:** `MessageTrace.razor:878` sets `activeTab = "trace"` programmatically
from the header-analysis handoff, and runs the trace outright when that path is taken with
`runNow`. Hiding the tab button does not close that route. The handoff control must be hidden for
an operator without the granular permission, and `RunTrace` must refuse on the server regardless -
hiding is presentation and never the gate.

### 2026-09-21 - Queue 6: the owner OVERRULED the do-not-containerize recommendation

Status: Active. Supersedes the verdict in `docs/Containerization-Feasibility.md`, which stands as
the record of the analysis but no longer as the recommendation.

Verbatim: *"we need to containerize the app and it needs to work. fix."* The recommendation against
it was put to the owner first, with its blocker named, and they reaffirmed. **That is their call and
it is now the requirement.** Do not re-litigate it; the feasibility document's job from here is to
supply the constraints, not the conclusion.

**What the analysis established that still binds, regardless of the verdict:**

1. **The Delinea bootstrap credential is the blocker, and it is a code change.** The app's own API
   username and key for Delinea live in **Windows Credential Manager**, a per-user store
   (`Services/CredentialManagerService.cs` uses the WinRT `PasswordVault`;
   `Services/DelineaService.LoadCredentials` reads it at construction and fails closed when empty).
   A container has no user profile to read it from, and baking it into an image would ship a
   credential, which the Constitution's credential-isolation rule forbids. **The fix is a provider
   seam**: read the bootstrap credential from an environment variable or a mounted secret file,
   keeping Credential Manager as the fallback so the existing IIS deployment is untouched. This is
   also why the csproj carries an OS-versioned TFM and why both deploy scripts set
   `loadUserProfile`.
2. **Windows containers, not Linux** - `System.DirectoryServices` and the hosted Exchange Online
   PowerShell module force it, independently of the credential change.
3. **Windows Authentication needs a gMSA and a credential spec**, and containerised means Kestrel
   rather than IIS, which means **Negotiate and therefore SPNs registered in the forest**.
   `deploy.ps1:381` currently removes the Negotiate provider specifically to force NTLM and avoid
   SPN registration; Kestrel cannot reproduce that, so the SPN work the present deployment was
   designed to avoid becomes mandatory. **This needs the owner's AD team and is not ours to do.**
4. **The shared SQLite config database guard would falsely PASS.** `ConfigStorePath.cs:38-43`
   refuses a UNC path because SQLite locking is unreliable over SMB - but SMB global mapping
   presents the share as a drive letter, so the guard accepts it while the hazard is unchanged.
5. **`config/exchangeadmin-jobs.db`, `-usage.db` and `logs/` land in container scratch space**,
   which is discarded on stop.

**Still unanswered and it changes the design:** where "elsewhere" is. A container in the same forest
with a gMSA can do the whole job; one with no line of sight to on-prem AD and Exchange cannot do the
AD, on-prem Exchange or DHCP work at all - that is a property of the network, not a design choice.
The plan proceeds on **same forest, gMSA-joined** as the default because it is the only shape in
which the app's features work, and says so explicitly rather than assuming it silently.

### 2026-09-21 - Owner answers on queue items 4, 5 and 8

Status: Active. Settled in conversation on 2026-09-21, in the owner's own words where quoted.

**Queue 5, other tenants/domains - ONE other tenant, credentials in Delinea.** Verbatim: *"there's
one other tenant. creds for that tenant will live in delinea."* So the zero-work reading is
falsified: this is the separate-tenant case, not extra accepted domains on the existing tenant.
`docs/MessageTraceMultiTenant-Plan.md` is the live plan.
**A consequence the owner should be told if it turns out wrong:** the existing tenant does NOT
authenticate through Delinea - it uses a certificate from the host's `LocalMachine\My` store plus
AppId/Organization from module config, and `MessageTrace`'s existing `DelineaSecretId` is the
*on-prem* credential only. Tenant 2 is therefore being designed around a **client secret held in
Delinea**, which is the natural fit for Delinea and which Exchange Online accepts. That reading was
stated to the owner as an assumption rather than asked as a question, because it is the obvious one;
if they meant a certificate, the design changes and the plan must be revised.

**Queue 8, Defender for Endpoint - display name is "Defender for Endpoint Devices"** (open question
6). Not cosmetic: it sets the nav label, the route `defender-endpoint-devices` and the
section-access alias `DefenderEndpointDevices`. Shipped in S2.

**Queue 8 - discovery sources ARE wanted** (open question 1). Verbatim: *"that was the literal
request from my boss's boss."* The cost was put to the owner plainly first - `ThreatHunting.Read.All`
is tenant-wide, reads every advanced-hunting table including email, identity and cloud app, and
needs a Privileged Role Administrator or Global Administrator to consent rather than the
Application Administrator the device permission needs - and the owner reaffirmed. **So slice S4 is
no longer droppable**, the `IncludeDiscoverySources` config field ships in S2 rather than being
deferred as dead config, and the app registration needs BOTH permissions.

**Queue 4, message trace vs header analysis - RE-GRANT DELIBERATELY, do not copy the existing
group across** (open question 1 of that plan). The owner chose the safer option with its cost
stated: **nobody can trace until the owner adds them to the new `MessageTraceSearch` group, and
that is an outage from the moment the enforcement slice deploys.** The plan's three-commit shape
with a mandatory deploy boundary is therefore load-bearing, not ceremony - slice 1 declares the
alias inert, the owner configures the group, and only then does the enforcement slice land.
Recovery from a mistimed deploy needs a **global** admin, not a module admin, because the
section-access save handler re-checks `AdminSettings` specifically.

### 2026-09-18 - Weekend backlog run: plans self-approve after codex consensus, and pushes are standing

Status: Active for the 2026-09-18 weekend backlog run only. Scopes down to the standing
rules below when the run ends. Supersedes, for that window, the AGENTS.md Prime Invariant
"Code changes require an approved plan" as an OWNER gate, and the `.agents/push-policy.md`
ask-before-push rule.

The owner set the goal "work through as much of the `queue.txt` backlog as you can over the
weekend... only stop if you cannot proceed without me", and answered three gates:

1. **Plan authority.** Verbatim: "plan, review with codex (default), revise, review loop
   until consensus, then implement." The owner's approval step is replaced by a codex
   review loop, not removed: a plan is implementable only once codex and the coder reach
   consensus on it, and each revision round is re-reviewed. Codex is the default harness;
   the standard pair in `.agents/review/harnesses.local.json` applies. This is a PLAN
   (approach-soundness) review, closest in shape to `.agents/playbooks/openreview.md`,
   not the landed-diff defect hunt in `codereview.md`. A plan that cannot reach consensus
   is a stop-and-ask, which is the one case the owner said to interrupt them for.
2. **Priority.** Verbatim: "I don't give a fuck" - ordering across queue items is the
   working agent's call, not an owner gate. Do not ask again this run.
3. **Push.** Both remotes, as each slice lands. Standing for this run only; the repo policy
   file is unchanged and reverts to ask afterwards.

Also settled by the owner's instruction "use agents for coding to keep your context from
blowing up": implementation subagents ARE authorized for this run. This overrules, for its
duration, the `.agents/repo-guidance.md` Token Budget rule "never orchestrate an
implementation subagent from a supervising session" and the one-slice-one-session rule. It
also resolves, for this run only, the standing "Unsettled guidance conflicts" blocker in
`.agents/state.md` between the 2026-09-01 ruling and the 2026-08-27 decision - the owner has
now twice chosen the coding-subagent shape. The underlying conflict is NOT settled for
normal operation; it still needs owner reconciliation.

Unchanged and still binding: the Constitution, verification before completion, guard proof
per slice, one finding per commit, and the rule that self-review is forbidden.

### 2026-09-18 - The app-wide click-gating sweep is approved at full depth for all nine tier-1 pages

Status: Active. Amends the 2026-09-17 rule below on two points; see "What the
reconnaissance changed". Plan and evidence: `docs/ClickGatingAudit-Plan.md`, Revision 1.

The owner was shown three re-scope options after reconnaissance roughly tripled the
estimate, and chose the largest: **all nine tier-1 pages, everything closed**, at 20-29
sessions plus 2-3 dev-deploy acceptance passes. Tiers 2, 3 and 4 remain unapproved.

Approved scope, in the revised page order (easiest to hardest, by measured structure, not
by write count): DhcpAuthorization, NamedLocations, MailboxPermissions, CalendarPermissions,
IntuneDevices, GroupManagement, M365GroupManagement, ConferenceRooms, SelfServiceGroups.
Plus slice 0 (scanner, shared reader, registry, eleven assertions), slice 1 (the two
prerequisite fixes), the `ADIdentityAutocomplete` / `RecipientAutocomplete` shared-component
contract change, and the snapshot-at-entry obligations on six pages.

**What the reconnaissance changed**, all verified against source on 2026-09-18:

1. **"One page-level predicate" is wrong on two pages.** `SelfServiceGroups` has two
   mutually exclusive views with disjoint flag sets - a single predicate either traps the
   operator in the manage view or leaves the browse view ungated, and it was the only page
   whose adversarial verdict came back "unsound". `ConferenceRooms` has a Bulk Jobs panel
   driven by a background `OnJobChanged` callback that the form predicate has no authority
   over. The registry therefore carries a **list** of scoped predicates. This qualifies
   point 1 of the 2026-09-17 entry; the default is still one per page.
2. **"Clear it in a `finally`" does not close the risk it was written for.** There is no
   `ErrorBoundary` anywhere in the app (zero matches across `Components/`, `Services/`,
   `Program.cs`), so an exception escaping a handler tears the circuit down rather than
   leaving a live page with a stuck flag. A `finally` lowers the flag and the circuit still
   dies. The remedy on a throw path is a **catch that converts the throw into a visible
   failure result**; the `finally` remains correct for non-throw paths. The genuine
   page-deadeners are a call with no timeout or cancellation token, and a normal return that
   skips a lowering nested inside an `if`. This qualifies point 4 of the 2026-09-17 entry.
3. **A handler guard is the wrong mechanism for any DOM-synced control** - a checkbox,
   radio, `@bind` select or `InputFile`. The handler refuses, the backing field is
   unchanged, the render diff emits no correction, and the browser keeps the operator's
   action while the server never took it. Three refusal mechanisms are required: the
   disabled attribute (the only safe one here), a child-component `Disabled=` parameter, and
   the handler guard, which is safe only where no rendered attribute mirrors server state.
4. **Gating narrows but cannot close a post-await read of a live form field.** On six of
   eleven pages this is the sharpest defect. Only a snapshot at handler entry closes it.

**Unsettled, recorded as an assumption rather than a fact.** Whether Blazor Server can
dispatch a second event callback while the first handler is suspended at an `await`
decides whether markup-only gating is ever sufficient. Reconnaissance split on it and
neither side could cite file evidence, because it is a framework question. The work
proceeds assuming it CAN, and stays robust either way by using the disabled attribute plus
an in-handler entry guard. Confirm empirically on a dev deploy before relying on either
answer.

### 2026-09-17 - A control is clickable only when its click will definitively execute

> **Amended 2026-09-18** (entry above): points 1 and 4 below are qualified by
> reconnaissance findings. The rule itself stands unchanged.

Status: Active general rule. Implemented on `Components/Pages/Migration.razor` only
(`docs/MigrationButtonGating-Plan.md`, module 1.9.0). The app-wide sweep is an
unscoped follow-up, not part of that work.

Owner ruling, verbatim:

> so it should not be possible to click any buttons until the system is ready for that
> button click to be definitively executed.

The rule. A control must be disabled whenever an asynchronous operation is running whose
result could invalidate that click, or be invalidated by it. It is not enough for a
handler to guard against re-entering itself. A Blazor circuit stays interactive across
every `await`: the page keeps rendering and keeps accepting clicks while a handler is
suspended, so any control left live during a long operation can be clicked, accepted, and
then silently discarded or applied to state that has since been replaced underneath it.
Silently dropping an accepted click is the failure being outlawed, not just the crash.

What follows from it, and is the shape to copy:

1. **One page-level predicate, not per-control guards.** A single `IsBusy` reads every
   in-flight flag on the page; every control consults it. A per-control guard only knows
   about its own operation, which is exactly the blind spot.
2. **Staged state is not in-flight state.** "Waiting for the operator to type a ticket"
   must stay out of the predicate. Folding it in disables the Confirm button at the only
   moment it is ever rendered, and no destructive action can be executed again. This was
   caught by review of the plan, before code; all three originally proposed tests would
   have passed the broken version.
3. **Set the flag before the first `await`, not after an authorization round-trip.** Until
   the flag is set the predicate reads false and the gate is open, so the click can be
   repeated for the whole duration of that first await.
4. **Clear it in a `finally`.** A stuck flag under a page-wide gate deadens every control
   on the page for the life of the circuit, so a leak is far more damaging here than under
   a per-control guard.
5. **`<a>` ignores the `disabled` attribute.** Tab strips and link-styled controls need the
   refusal in the handler; the `disabled` class is styling only.
6. **Name the exemptions and say why.** Controls that touch no in-flight state stay live -
   dismissing a banner, closing a panel, serving a constant, and cancelling a staged action
   the operator must always be able to back out of. Everything else is gated, and a test
   asserts the ungated set equals exactly that named list, so a new ungated button fails.

### 2026-09-14 - Runtime owner investigation: employee CLD scope and L2-only workflow

Status: Active requirements and investigation authority. Module implementation remains
on hold pending an approved revised plan. This later instruction reopens runtime owner
analysis; it does not revive the deleted survey code or approve implementation.

The owner requires the changed password to be emailed only to the account owner, with
the association determined at runtime. Only L2 uses this app. The ServiceNow request
does not reach the app, and the employee neither visits the app nor completes an
authentication/approval workflow through it. Advance user enrollment is ruled out.
There is no existing cloud-admin-to-AD-user mapping. A maintained owner map and
employeeId backfilling remain rejected approaches.

When the mixed privileged-account population was identified, the owner selected
**"Individually owned employee CLD accounts"**, rather than every account in the old
target list. This is a scope definition, not permission to classify every unmatched
identity as external or to exclude employee accounts merely because a resolver fails.

The owner directed completion of the actual-directory investigation and explicitly
instructed use of `D:\source\scripts\Modules\M365Connections.psm1` through PTK to
establish Graph access. The connection receipt belongs in `.agents/machines.md`.
Current findings and proposed rules belong in
`.agents/research/cloud-password-owner-runtime.md`; they are not an approved plan or
an independent attestation of every candidate's ownership. No directory writes,
password resets, permission grants, deployment, or implementation were authorized in
this investigation. D4 was not decided.

### 2026-09-14 - CloudPasswordReset is on hold

Status: Active. Scope: `CloudPasswordReset`. Does not supersede the entry below -- that design
record stands and is what a resumption would start from.

Owner ruling, verbatim: *"stop this module's development and put it on hold."* It came
immediately after D4 was put with a recommendation and answered *"no. neither."* **No reason for
the hold was given, and none is recorded here, because inventing one would put a fabricated
rationale into the durable record that a later reader would take as the owner's.**

**Nothing is half-built.** The stream produced a plan and, briefly, PowerShell survey tooling
that is deleted (`a56f41f`). There is no descriptor in `Modules/ModuleCatalog.cs`, no service,
page, permission, config field or version bump. The hold leaves no partial state to unwind and
no dead code in the app.

**What is prohibited until a new owner go:** any implementation slice, any further revision of
`docs/CloudPasswordReset-Plan.md` beyond recording this hold, and any Graph or AD query in
service of the module. The earlier single-run survey approval was consumed on 2026-09-11 and
does not carry.

**D4 lapsed, it did not settle.** The question -- whether `CloudPasswordResetReveal` still
fences anything once the operator types the destination and can therefore address any password
to themselves -- received neither (a) nor (b). It must be put again before S5 if the module
resumes. The recommendation recorded in the plan is a recommendation, not an approval, and the
plan says so at the decision.

**One item outlives the hold and is still open with the owner:** disposition of the survey
CSVs. The original record said three files; the current filename-only inventory differs and is
owned by `.agents/machines.md` (Cloud survey export inventory, 2026-09-14). Survey exports
name every in-scope cloud-only account, its UPN, display name and object id, plus the owner
sAMAccountNames, emails and DNs the derivation matched. They were deliberately not shredded
earlier because, unlike the tracked tooling, they are unrecoverable and only implicit
confirmation had been given. With the module stopped they have no remaining purpose.

### 2026-09-11 - Owner derivation is abandoned; the operator names the destination

Status: Active. Scope: `CloudPasswordReset`. **Supersedes** the "Searched domains are an
operator setting" entry below (its subject no longer exists), the derived-destination rule in
`docs/CloudPasswordReset-Plan.md`, plan decision D3, and the S0 survey gate.

The plan derived the on-premises owner of a cloud-only account at each reset and mailed the
password there, so the operator never learned it. The S0 survey measured how often that works:
**80 of 172 in-scope accounts, 46.5%**. The misses are not wrong matches -- all 84 returned zero
directory rows -- and they split along naming eras (`Last, First` resolves 86%, `First Last`
18%, single-token 0%). Two mechanical fixes were identified (underscore-to-dot UPN separator,
flipped display-name order) with a ceiling near 84%.

Owner ruling, verbatim: *"the way this works now is L1 gets the call, L2 gets the escalation,
and L2 reaches out directly to L3 to do the change. that's slow and bad process. this tool
needs to make it fast and correct. everything is logged, users are notified, and security in
the app controls access. we are overcomplicating this. if we cannot get a 100% working match,
then matching is off the table."*

`employeeId` was dropped as a source in the same ruling. It is the strongest available
identifier and is populated on the on-premises side, but on **0 of 172** cloud accounts, and
the remedy -- stamping it onto several hundred CLD accounts -- was already refused.

**What replaces it.** The operator types the destination address on the reset form. The
password is generated, PATCHed, and mailed there; the operator does not see it on the ordinary
path. The destination address is a required field in the audit event and in the administrator
alert email, so a wrong or self-directed address is visible after the fact rather than
invisible. Owner, same day: *"destination email needs to be in the logs and in the admin alert
email."*

**The security property that was traded away, stated plainly so no later reader mistakes it
for an oversight.** The old design's claim was that resetting even a Global Administrator gave
the operator nothing, because the password went somewhere they did not control. That claim is
gone: an operator who can type the destination can type their own address. What now bounds the
risk is section access (who holds the permission at all), the audit record, and the
administrator notification -- detection and accountability, not prevention. The owner made this
trade knowingly and on the record; the process it replaces (L2 phoning L3) has neither
property.

Consequence left open in the plan as D4: the separate `CloudPasswordResetReveal` permission was
justified by the operator being unable to obtain the password otherwise. It no longer is.

### 2026-09-11 - Searched domains are an operator setting, not a hard-coded scope

Status: Active. Scope: `CloudPasswordReset` owner lookup; the reasoning is app-wide. Supersedes
nothing; refines the environment-neutrality entry below by settling what replaces the rejected
assumption.

Sequence, recorded because two proposals were rejected and the reasons differ. (1) The owner
lookup binds only the app host's own domain, so a `sAMAccountName` collision elsewhere is
invisible. (2) I proposed closing that on ADI's topology; rejected as a hard-coded environment
assumption. (3) I proposed searching the entire forest; **also rejected**, and correctly: the
estate has several domains and trusts, most with no relationship to Entra, so a forest-wide
sweep queries irrelevant directories and manufactures collisions that are not real ones.

Owner ruling, verbatim: *"it does not need to search all domains. we have several domains,
trusts, etc. search the domain checked. only check domains that sync to Azure or that you want
to check. stop wrapping the admins in bubble-wrap. you have not sold me on the notion that the
admin is assumed to be too stupid or short-sighted to read an in-app note about how to choose
the right domains and make the fucking decision."*

The design: module config gains **Search Domains**, a checkbox list enumerated at runtime from
the forest and its trusts -- no domain name hard-coded, defaulted, or typed by hand, which
satisfies environment neutrality without inventing scope. The lookup queries exactly the checked
domains. Two or more matches across that set is `Ambiguous` and refuses. An in-app note beside
the setting says how to choose: the domains whose accounts sync to Entra, or that you otherwise
want searched. Nothing checked, or the setting unreadable, refuses -- the app's standing
fail-closed rule for unavailable authorization data, not a guard on the operator's judgement.

The general principle, and the reason this entry exists rather than a plan edit alone: **an
operator setting with a clear explanation is the correct answer where I was reaching for an
automatic one.** This module's whole purpose is to give L2 the admin console's capabilities
inside an audited, credential-free interface. Withholding a control because an administrator
might choose badly is the opposite of that. Withhold credentials, enforce audit, fail closed on
missing data -- never withhold the decision.

### 2026-09-11 - No ADI-specific assumption anywhere, including in reasoning

Status: Active; operative rule is in `.agents/repo-guidance.md` (Architectural Invariants, item 7).
Settled rationale and supersession history are archived verbatim in
`.agents/history/decision-archive.md` (2026-09-14 sweep).

### 2026-09-11 - Cloud Password Reset: owner go, and S0 is the gate

Status: Active. Scope: `docs/CloudPasswordReset-Plan.md`. Owner said *"go"* on the plan on
2026-09-11. The plan's Status header moves from Draft to In progress.

The go is a go on the plan **as the plan is written**, and the plan makes S0 a hard gate on
everything after it. So the go authorizes S0 and nothing beyond it: no C# implementation, no
module registration, no version bump. S0 is a read-only survey that measures what fraction of
the several hundred cloud-only accounts can have an on-premises owner derived reliably enough
to mail a password to. **No slice after S0 starts until the owner has seen that number and
said go again.** A low rate does not shrink the design, it replaces it, which is precisely why
the number comes before the code.

What landed under this go:

- `tools/CloudAccountOwnerDerivation.psm1` - the three pure derivation functions (candidate
  keys, name corroboration, fail-closed outcome collapse). No AD, Graph, network or
  filesystem access. It is the model for `Services/CloudAccountOwnerResolver.cs` in S1; where
  the two ever differ, the C# is authoritative and the module is corrected, because a
  divergence makes the survey's numbers a lie.
- `tools/Get-CloudAccountOwnerCoverage.ps1` - the survey. `-PlanOnly`-shaped (Architectural
  Invariant 4), reads Graph and AD, writes one CSV, never calls PATCH.
- `tests/ps/CloudAccountOwnerDerivation.Tests.ps1` - 40 tests, no directory required.

Two judgement calls made inside the plan's scope rather than referred up, both recorded in the
plan's S0 section:

1. **`UnresolvedOwnerDisabled` is measured as its own outcome class.** The plan names `Enabled`
   as needed for the leaver rule but never states the rule's shape. Measuring the class
   separately lets the owner rule on it with a number in hand instead of having the shape
   guessed for them.
2. **A `ForestMatchCount` column that the module itself cannot produce**, because of the
   finding below.

**Finding raised, and NOT closed: the module's user lookup binds the local domain only.**
`ADDirectorySearchService.ValidateExists` issues its USER query with no `-Server`. The `-Server`
DN routing at `ADDirectorySearchService.cs:355` is scoped to `objectKind == "Group"`, and
`ResolveGlobalCatalog` is called only from the `Search` path at `:660`. A `sAMAccountName`
collision in another domain of the same forest is therefore invisible and can never be reported
as `Ambiguous`, leaving name corroboration as the only thing between a collision and a password
mailed to the wrong person.

I attempted to close this on ADI's forest topology (owner-supplied: NT4-era forest-root/user-
domain pattern, `winroot.analog.com` holding schema and some admin accounts and no mailboxes,
`ad.analog.com` holding all users and mailboxes, app host `ASHBIAMWEB1` joined to
`ad.analog.com`). **The owner rejected the closure** -- see the environment-neutrality entry
above, dated the same day. The topology is recorded there as background only; it is explicitly
NOT load-bearing and no rule may rest on it.

A forest-wide replacement was then proposed and also rejected. The settled design is the
operator-chosen **Search Domains** set - see the entry of that name above, which is where this
finding actually closes. Full statement in `docs/CloudPasswordReset-Plan.md`, S0 findings.
Consequence for S0 itself: the survey takes the domain set as a parameter, because a survey that
reproduces the local-domain behaviour measures the hit rate of code that will not ship.

### 2026-09-10 - Audit events go to Splunk, so their fields are an interface

Status: Active. Scope: stated for `CloudPasswordReset`, but the fact is app-wide. Owner,
verbatim: *"these logs are going to splunk, so they need to be explicit and clear."*

Audit events are forwarded to a SIEM. That makes field names and value types a published
interface: somebody builds a dashboard or an alert on them, and a rename or a re-typed value
breaks it silently. Six rules, written into `docs/CloudPasswordReset-Plan.md` (Audit fields,
and Splunk) and binding on that module:

1. One fact per field - no packed `key=value; key=value` strings. The precedent NOT to copy is
   `wipeFlags` in `Components/Pages/IntuneDevices.razor:1414`, which crams five settings into
   one sentence and forces a field extraction on every query.
2. Booleans are JSON booleans, never `"Yes"` / `"true"` / `"(set)"`.
3. Enumerated fields draw from a closed list stated in the plan; never free text, never an
   operator- or upstream-supplied string.
4. Every field appears on every event of its action, with an explicit null where it does not
   apply. Absent and null read differently to a search.
5. Names are frozen once shipped; renaming one is a breaking change to someone's dashboard.
6. No secret, and nothing derived from one - for a password that means no length, no entropy,
   no word count, no hash.

`AuditService` already emits one JSON object per event (`AuditService.cs:392-411`) and
`MergeExtra` (`:38-45`) passes nulls through, so no transport change is needed.

Existing modules were not written against these rules and some pack strings. Bringing them
into line is a separate stream with its own plan; this entry does not authorize a sweep.

### 2026-09-10 - Cloud Password Reset: change-at-next-sign-in is an operator option, and the destination address is shown

Status: Active. Two owner corrections to the plan's exec summary, same day.

**`forceChangePasswordNextSignIn` is an operator checkbox, defaulting to unchecked.** Two
corrections in sequence, both from the owner the same day. The draft hard-coded it `true`:
*"NO. that disallows signin in too many instances."* I then hard-coded it `false`, which was
also wrong: *"no. 2 should be an option just like it is in the MS portal. the point to this
whole app is to provide L2 with access to a subset of admin tools in an audited and secure
interface without giving them actual elevated credentials. change on login is an OPTION."*

The general rule that decides this class of question: **this app exists to give L2 the admin
console's capabilities inside an audited, credential-free interface.** Where the portal offers
an admin a choice, removing that choice makes the app a worse tool than the thing it replaces.
Withhold credentials and enforce audit - do not withhold controls.

Default unchecked, because the owner's first objection is a real failure mode: many accounts
in this population sign in through paths that cannot service a change-password interrupt, and
a reset that silently returns an unusable account is the worse of the two errors. The operator
ticks the box when they know the account can take it.

Three consequences are requirements: the choice is recorded in the success audit's `extra`;
the owner email's closing line follows the choice and never promises a prompt that will not
appear; and because unchecked is the default, the generated password is usually the account's
durable password - which is what makes the generator's 18-32 characters and 60-bit floor
load-bearing rather than a nicety.

**The resolved destination address is displayed, read-only.** Owner challenge: *"why name
only? is that a precaution of some kind? the tech knows who opened the fucking ticket. you
need to justify this."* It could not be justified and is reversed. The address is not a
secret, the tech generally knows the requester, and the same mailbox is visible in the app's
own AD search. Hiding it removed the only human check on the module's real residual risk - a
derivation resolving to the wrong person - which a tech reading the address catches at a
glance. The control that matters is untouched and is a different one: the address is
**derived, read-only, never editable, never chosen from a list**. Seeing the destination is
not selecting it.

Detail in `docs/CloudPasswordReset-Plan.md` (Graph surface consequence 3; owner-resolution
outcomes; AC4, AC17). No code is authorized.

### 2026-09-10 - Cloud Password Reset: the app generates the password, using pwgen's algorithm as the model

Status: Active. Owner ruling, verbatim: *"d1 app chooses. there's a password generator in
D:\source\pwgen that will serve as the model. use the algorithm it's using, not the code."*

**The app generates the password.** No operator-supplied password is accepted at any layer of
the module - there is no field for one in the page, the service signature, or the request
model. This closes plan decision D1.

**pwgen is the model, not a dependency.** `D:\source\pwgen` is a Rust CLI. The module
reimplements its *method* in C#: a diceware-style passphrase of 2-6 words drawn from a 7,771
word list, balanced capitalisation with no adjacent duplicate styles, per-gap separators from
`!@#$%&*?+=`, digit and symbol padding distributed across every slot rather than appended,
18-32 characters, and an entropy floor of 60 bits computed against the *effective* pool
(geometric mean of same-length candidates). 100 failed attempts refuse rather than emit a
weaker password. Its Rust source is not ported and its binary is not invoked - the app must
not shell out to anything to make a password.

**Two adaptations are mandatory in the C# version.** All randomness comes from
`RandomNumberGenerator`; `System.Random` is barred, enforced by a source-text test. The word
list is an embedded resource with recorded provenance and licence, not a host-editable file,
so a deployment cannot silently shrink the pool.

Detail in `docs/CloudPasswordReset-Plan.md` ("The generated password", S2, AC13-AC16). No code
is authorized; the plan is still Draft and S0 still gates it.

### 2026-09-10 - Cloud Password Reset: a failed send fails closed, and downstream delivery is out of scope

Status: Active. Two owner rulings in one sentence, given in response to codex finding cpr-2
over `c493b2a..7c47c3c`, verbatim: *"if the password gets sent but the email fails.. how will
the app know the email fails if it fails downstream? it won't. that's outside the scope. if
the send itself fails, then fail closed."*

**Fail closed on a failed send.** The draft plan displayed the password to the operator when
the Graph PATCH succeeded but the SMTP send then failed - on any tier, bypassing the
`CloudPasswordResetReveal` gate. That is removed. The password is discarded, the page reports
"changed but not delivered", and the event audits as `CloudPasswordReset_DeliveryFailed`. The
account is briefly in a state nobody knows the password for; that is recoverable by running
the reset again, and it needs no escape hatch on the page. Displaying it instead would hand
every operator a way to see a password by provoking a send failure, which inverts the whole
model for a condition that fixes itself on retry.

**Downstream delivery is out of scope.** The app knows only whether the SMTP handoff
succeeded. A message accepted and then bounced, junked, or refused by a full mailbox is
invisible to it, and this module does not attempt to track that. "Delivered" means "accepted
by the mail server", wherever it appears in `docs/CloudPasswordReset-Plan.md`.

Related: codex finding cpr-1 (an operator who is the derived owner of the target) was
**declined** the same day - `.agents/review/cpr-1.contested.md`. No escalation exists when
the operator already holds the account.

Detail in `docs/CloudPasswordReset-Plan.md` (Delivery; Review log). No code is authorized;
the plan is still Draft and S0 still gates it.

### 2026-09-09 - Service Health: no gradients

Owner ruling on the deployed 1.3.0 board, in full: "no gradients."

The header band's `linear-gradient(135deg, var(--ui-brand), var(--ui-info))` is removed; the
band takes the flat `var(--ui-brand)` fill. This is a narrow exception to the 2026-09-08
"mirror the original" ruling, which still governs the rest of the page - the original's own
stylesheet had a gradient there and the port no longer does. Where the two meet, the newer
ruling wins, and it names gradients and nothing else.

Scope: no gradient anywhere in `Components/Pages/ServiceHealth.razor.css` (`grep -c
gradient` returns 0). The `#4fc3f7` header-icon literal is unaffected and is still the only
literal the style guard allows.

Module `ServiceHealth` `1.3.0` -> `1.3.1`; base app unchanged at `2.20.2`. Detail in
`docs/ServiceHealth-Plan.md` round 5.

### 2026-09-08 - Service Health mirrors the original dashboard's appearance; no redesign, no charts

Status: Active. Supersedes the round 2 and round 3 presentation decisions in
`docs/ServiceHealth-Plan.md` where they conflict.

Owner ruling, after five rejected rounds of design work: "just make it look like the
fucking original since you are incapable of improving it." An earlier remark praising a
donut chart was explicitly retracted ("I mistakenly told you the circle chart thing was
good"), so the page carries **no charts**.

What this settles:

- The Service Health page is a fidelity port of the appearance of the standalone Flask
  dashboard at `D:\source\servicehealthmonitor`, not an improvement on it. Do not redesign
  it. Changes to its look need a fresh owner ruling.
- The port reproduces the original's geometry but not its palette: `wwwroot/app.css`
  requires every colour to come from a `--ui-*` token, so the original's literal hexes are
  mapped onto tokens and the nine non-default themes keep working. One literal, `#4fc3f7`,
  is allowed for the header icon on the brand-filled header band and is pinned by a test.
- Two earlier decisions are reversed. The separate incident section returns (the original
  has one, filtered by the clicked service card, and the newer instruction wins over the
  round 3 "no flat list" ruling). The wildcard text filter is replaced by the original's
  service dropdown; "filter *" is read as "default to everything", which "All Services"
  satisfies.
- The sort control the owner asked for is retained, styled as a third dropdown in the
  original's filter row - the feature stays, the look does not change.
- "Active Issues" counts issues with no `endDateTime`, the original's definition, not
  "not resolved". This closes the carried 17-vs-15 count discrepancy in favour of 15.

### 2026-09-04 - Dev and prod share ONE config database; promotion never copies it

Status: Active. Supersedes the 2026-06-18 dev-wins promotion rule ("prod's config
should MIRROR dev's exactly - a wholesale replace", `tools/promote-dev-to-prod.ps1`
config block) and `.agents/repo-guidance.md` Architectural Invariant 2 ("Config
promotion is dev-wins"). Governs `docs/SharedConfigDb-Plan.md` (drafted the same day).

Owner rulings 2026-09-04, in order: "prod deployment cannot keep overwriting the prod
db and all settings with what's in dev." Then, rejecting a prod-keeps-its-own-copy
answer: "can't prod and dev use the same DB with each deployment making a backup
first? I don't want to maintain two dbs and two sets of settings, and not replacing
the db on promotion means that we might not be getting new database tables or
settings. I need a good option, not more compromises."

What this settles:

- Both instances on the server open the SAME `exchangeadmin.db`, at a path outside
  either app root, named in each instance's appsettings. There is one set of module
  enablement, section access, module settings and protected principals. A change made
  on dev is live on prod at once, including enabling or disabling a module; the owner
  chose that over two settings sets.
- Promotion never copies, replaces or merges the config database. New tables and
  settings reach prod through the shared file: whichever build starts first migrates
  it (in practice dev), and the other must accept it.
- A build therefore accepts a database NEWER than itself and migrates an older one.
  Corollary binding on every future migration: schema steps are ADDITIVE ONLY - add
  tables, add nullable-or-defaulted columns, add indexes; never rename, drop, or
  change the meaning of an existing column. A destructive change needs its own plan
  and a coordinated deploy of both instances.
- Each instance keeps its own cache invalidation honest across processes: a change
  committed by the other instance is picked up on the next read (SQLite's
  `data_version` counter), not on restart.
- Every deploy of either instance takes the verified backup from the shared path
  first, as today. The per-instance databases (bulk jobs, usage telemetry) stay per
  instance: a shared job queue would be run by both processes.
- One-time switch: dev's current database becomes the shared one (it is the superset -
  prod's has only ever received copies of it); prod's is kept as a backup.

### 2026-09-04 - Anonymous usage telemetry: event rows with a throwaway session id

Status: Active. Governs `docs/UsageTelemetry-Plan.md` (drafted the same day).

Owner request 2026-09-04: "is it possible to add some telemetry to this so I can see
how people are using it? the event log shows actual changes made, but things like
theme, modules opened and not used, etc. would be useful. it can be anonymous and
lightweight." Offered the fork daily counters vs anonymous event rows; owner ruling:
"event rows".

What this settles:

- Usage telemetry is a separate store from the audit log and never duplicates it: it
  records that a module was opened and that an action of a given name ran in it, never
  the target, the outcome detail, the operator name or the IP. The audit log remains
  the record of who did what.
- Rows are anonymous by construction: no user identity field exists in the table. Each
  row carries a random session id minted when the browser circuit opens and discarded
  with it, so "opened and left without acting" can be answered per visit. The owner
  accepted that long sequences could in theory hint at who was working when; identity
  itself is never stored.
- Lightweight means fire-and-forget: a telemetry write can never change, delay, or
  mask the operation that triggered it, and a failed telemetry write is logged, not
  surfaced.
- Storage is a SEPARATE operational SQLite database beside the jobs database
  (`config/exchangeadmin-usage.db`), never the config database: prod promotion replaces <!-- lint: allow (owner ruled leave-it, 2026-09-08: runtime usage DB is intentionally created outside source control) -->
  prod's config DB wholesale with dev's, so telemetry in it would be overwritten with
  dev's on every promotion (codex openreview finding ute-1, 2026-09-04; the first draft
  of this entry said "the existing SQLite config database" and was wrong). Age-based
  sweep; the plan fixes the retention period. The file is deploy-excluded with the rest
  of `config/`, not promoted, and not backed up - it is disposable.

### 2026-09-02 - Intune Devices notification and Entra-removal defaults are not Module Config settings

Status: Active. Supersedes the config-default half of D2 in
`docs/IntuneDeviceManagement-Plan.md` (2026-08-14), recorded there as
"Revision 2026-09-02". D2's act-time checkbox half stands unchanged.

Owner ruling 2026-09-02: "the email options should not live in global module
settings. they should be in the tool so the user doing the wipe can make the
determination."

What changes:

- The four Boolean config fields are removed from the `IntuneDevices` descriptor:
  `NotifyUserOnDelete`, `NotifyUserOnRetire`, `NotifyUserOnWipe` and
  `RemoveEntraObjectByDefault`. The Entra-removal default falls under the same ruling
  because it is the same shape - a deployment-wide default for an act-time checkbox.
  `GraphDelineaSecretId` and `SearchResultLimit` remain.
- The operator running the action decides, at that moment, whether the affected user
  is emailed and whether the Entra ID device object is also removed. The checkboxes
  stay exactly where they were, on the confirm bar.
- Their starting states are fixed in code, not read from config
  (`IntuneDeviceService.NotifyUserStartsTicked`, `.EntraRemovalStartsTicked`):
  notification off for Delete, on for Retire, on for Wipe - D2's defaults, now
  hardcoded - and Entra removal off. EntraDelete offers no notification at all (null,
  not false), so the absence stays deliberate.
- Unchanged: the app-wide user-notification switch still outranks the checkbox, and a
  suppressed send is still stated on screen and in the audit event rather than
  silently doing nothing.

### 2026-09-01 - Boolean settings must be non-ambiguous controls, never free text

Status: Active. A standing design rule for every admin surface, and the queue's P1.

Owner ruling 2026-09-01, after finding Prevent Self-Grant rendered as a text box
whose help text says "(true/false)": "that is fucking stupid. it should be
impossible to 'misspell' a vital security settings. no compromise on that.
checkboxes or other non-ambiguous controls are the only acceptable controls."

What changes:

- A boolean module/admin setting may never render as a free-text input. Checkbox,
  toggle, or an equally non-ambiguous control only. This binds every existing and
  future boolean config field.
- Work item (queue P1, plan `docs/BooleanConfigControls-Plan.md`): add a Boolean
  config field type rendered as a checkbox on Module Config. Known instances:
  `PreventSelfGrant` (`ModuleCatalog.cs:150`, the one live offender - a repo-wide
  search found no other true/false text field) and the BitLocker plan's upcoming
  `ValidateTickets`, whose S2 now declares the Boolean type.
- Server-side parse guards stay: the stored value is still a string a bad deploy or
  out-of-band edit can corrupt, so fail-closed reads (btv-1) remain the backstop.
  The control fixes the honest-operator path; the guard covers the rest.

### 2026-08-31 - ServiceNow ticket validation: required later, seam built now, per-module switch

Status: Active. Satisfies the Constitution's External Integrations clause ("Ticket
fields are plain audit metadata unless ServiceNow validation or writeback is
explicitly requested") - validation is now explicitly requested, app-wide. Writeback
is not.

Owner ruling 2026-08-31, during BitLocker ticket-field planning: "service now
integration IS going to be required, so any place where a ticket field exists is
going to need to tie into that validation once it's live. so, to stop painting into
corners, why don't you build that, have an on/off switch in admin settings per
module, and have the off setting allow any text and the on setting actually
validate? I don't have API access to SNow yet, so the point now is to make adding it
later less of a fucking disaster."

Corrected the same day against the code: a ServiceNow client ALREADY EXISTS and is
dormant, not absent. `Services/ServiceNowService.cs` implements `ValidateTicketAsync`
(Table API, INC/REQ table routing, active-state check), registered as a singleton
(`Program.cs:192`), switched by the app-wide deployment setting `ServiceNow:Enabled`
(dormant -> every ticket passes, by design; `docs/AdminModuleDeveloperGuide.md:1067-1069`
documents it as a planned feature awaiting API access). Eight pages already call it
inline at action time (MailboxPermissions, CalendarPermissions, ConferenceRooms,
Comms10k, GroupManagement, MfaReset, DhcpAuthorization, plus a never-referenced
shared component `Components/Shared/TicketNumberInput.razor`). What is missing is
exactly the owner's per-module switch, plus coverage of the ticket fields that do
not validate at all.

What changes:

- A shared per-module policy layer (`ITicketValidator`) is built now over the
  existing `ServiceNowService`, as shared infrastructure (base app bump when it
  lands). First consumer: the BitLocker mandatory ticket gate
  (`docs/BitLockerMandatoryTicket-Plan.md`).
- Each module with a ticket field gets its own on/off switch in Module Config
  (per-module, not global). Off (the default): any non-blank ticket is accepted as
  plain audit metadata - today's behavior. On: the ticket must actually validate
  through `ServiceNowService.ValidateTicketAsync`.
- While `ServiceNow:Enabled` is false (no API access yet), a module switched On
  refuses ticket-gated operations with a message saying validation is on but the
  ServiceNow integration is dormant - fail closed and visible, never a decorative
  switch. The dormant service's own everything-passes behavior is NOT surfaced
  through a module that claims to validate.
- When ServiceNow API access arrives, enabling it is deployment config plus one
  recorded pre-condition: `ServiceNowService` reads `ServiceNow:Password` from
  appsettings (`ServiceNowService.cs:21`), which the Constitution's credential rule
  (PAM-held service-integration passwords, ServiceNow named explicitly) does not
  permit for live use - moving that credential to the PAM store is part of the
  go-live work, recorded here so it is not lost. Rewiring the eight existing
  call sites through the per-module validator is the same future sweep.
- The seam stays backend-agnostic in its interface (same reasoning as the PAM
  seam), while delegating to `ServiceNowService` as its only backend today.

### 2026-08-31 - RiskyUsers reads: audited, never alert-emailed (D2 ruled)

Status: Active. Extends the 2026-06-30 per-module read classification to `RiskyUsers`,
the first module purpose-built for security response. The Constitution's Notifications
clause makes this a deployment classification; this entry is that classification.

Owner ruling 2026-08-31: "views? no." and "it should be logged, but not alert emailed."

What changes: every RiskyUsers read audits via `AuditService.LogModuleAction` (mandatory,
as everywhere); the read path never wires `EmailService`. AC17 in
`docs/RiskyUsersModule-Plan.md` asserts exactly that shape. Mutating actions still
notify per the mutating-action rule. The RiskyUsers pre-ship gate is cleared - the module
now waits only on an implementation go (and the owner-side Entra app registration).

### 2026-08-31 - Reviewer verification rounds: CRITICAL-only, and only on explicit owner approval

Status: Active; operative rule is in `.agents/repo-guidance.md` (Earned Practices).
Settled rationale and supersession history are archived verbatim in
`.agents/history/decision-archive.md` (2026-09-14 sweep).

### 2026-08-31 - Self-service is never gated by Protected Group Targets (reverses pgwt AC4)

Status: Active; operative rule is in `docs/ProjectConstitution.md` (Protected Principals).
Settled rationale and supersession history are archived verbatim in
`.agents/history/decision-archive.md` (2026-09-14 sweep).

### 2026-08-27 - Implementation model: Fable 5 end to end (amends Token Budget D1)

Status: Active. Amends D1 of `docs/TokenBudget-Plan.md` (Implemented 2026-08-27): the L4c
assignment table's implementer column is superseded; the rest of the assignment stands.

Owner direction 2026-08-27: "go with fable", choosing among a Sonnet 5 session, an Opus 5
session, or Fable 5 end to end for implementing the queued plans. The stated goal was "I
just want to minimize duplicating work", with the added fact that Fable bills ~2x Opus
rates (~5x Sonnet).

What changes: implementation is done by **Fable 5, end to end, one fresh session per
slice**. What stands from D1: codex/GPT-5.5 review at full strength, Gemini as the
owner-dispatched third harness for contested findings, no economising on reasoning
effort, and the session/cache/request discipline in `.agents/repo-guidance.md` (Token
Budget).

Reason: at one-slice-one-session discipline a slice estimates roughly $3 (Sonnet) to $14
(Fable) whichever model implements - the rate difference is noise. The cost that matters
is rework: a review-fix cycle costs another session plus owner attention and roughly eats
the rate saving, so the strongest implementer minimizes duplicated work, which was the
goal. The orchestrator-plus-implementation-subagent shape was rejected outright here as
paying twice by construction; that sentence is SUPERSEDED by the 2026-10-21 decision, which
removes the prohibition.

The Sonnet 5 trial is NOT scheduled. If cost pressure returns, the recorded fallback is
D1's original assignment (Sonnet 5 at `high`/`xhigh` implements) with its revert trigger,
started on a lower-stakes plan rather than authorization code. `.agents/token-log.md`
keeps per-slice cost measured either way, so this choice stays observable.

### 2026-07-31 - Protected-principal admin input is validated under the app-pool identity, not the Delinea directory-read secret

Status: Active. Plan `docs/ProtectedPrincipalInputValidation-Plan.md` (Approved, owner
2026-07-31), D2.

Owner direction 2026-07-31. The Protected Principals admin page will validate typed entries
against Active Directory before accepting them. Two credentials could perform that lookup: the
app pool's ambient Windows identity (already used by `Services/ADDirectorySearchService.cs`,
no secret) or the protected-principal directory-read secret from Delinea (used by enforcement,
`ProtectedPrincipalService.GetDirectoryReadSecretId`). Validation uses the **app-pool identity**.

The drafted recommendation was the Delinea secret, reasoning that only the enforcement
credential can prove a rule will work at enforcement time. The owner rejected that on least
privilege: "the delinea stored secret has vastly more permissions than the app pool, and we need
to use it only when necessary." The divergence the recommendation guarded against does not exist
here - anonymous LDAP lookups are permitted in this environment and any authenticated user can
read any user or group, so both credentials see the same objects for a read-only existence
check. This sits inside the Constitution's Credential Isolation carve-out for "an operation that
is explicitly read-only and approved for ambient Windows identity".

**Scope limit - do not inherit this silently.** The ruling is explicitly conditioned on this
deployment ("at present, in this environment"). If a deployment ever restricts directory read
access so the app pool and the directory-read secret see different objects, this must be
revisited: an entry could then validate clean under the weaker credential and still fail at
enforcement.

Related but distinct: the 2026-07-28 Option A entry below also reuses the app-pool-credentialed
AD read, but its justification was that the picker "only assists typing" and the real write
re-validates under the module credential. That reasoning does **not** transfer here - what the
admin page saves *is* the rule, with no second check. This decision stands on the environment
fact above, not on that precedent.

### 2026-07-28 - Retire the `Security:ExcludedUsers` appsettings fallback (exclusions are module-config only)

Status: Active. Plan `docs/RetireExcludedUsersAppsettingsFallback-Plan.md` (Approved,
owner 2026-07-28; Implemented). App version `2.3.29` -> `2.3.30`.

Owner direction 2026-07-28. Both readers of the legacy exclusion list -
`PermissionValidator.GetConfiguredExclusions` and
`ProtectedPrincipalService.GetLegacyExclusions` - previously fell back to the
`Security:ExcludedUsers` string array in `appsettings.json` when the
`MailboxPermissions/ExcludedUsers` module config was empty. That fallback was invisible
to the Protected Principals admin UI, so a principal could be blocked with no cause the
admin could see or clear from the UI (hit in practice: a test account blocked by the
self-service groups gate). The fallback is removed; exclusions now come only from the
DB-managed protected-principal store and the MailboxPermissions module config.

Renamed since, 2026-10-22: `TryGetConfiguredExclusions` (aud-a28s) and `TryGetLegacyExclusions` (aud-a28p).

Reconciled read-only against the DB `protected_principal` store on both installs before
removal: `vincent.roche` (exact DB duplicate) and `VRStaff` (covered by
`group|ANALOG\VR Staff`) keep protection; `mcoelho-2` (test account) and `CLD_LIC_MS_BOD`
correctly lose it - the owner removed `CLD_LIC_MS_BOD` from the UI as the wrong group and
its lingering presence in appsettings was itself the bug this change fixes. No DB
migration needed. Host cleanup (removing the `Security:ExcludedUsers` block from each
host's runtime `appsettings.json`) is runtime data outside source control, done per box
after deploy; `PreventSelfGrant` and `AllowedGroups` stay.

### 2026-07-28 - Self-Service Groups member picker reuses the app-pool-credentialed AD autocomplete (Option A)

Status: Active. Plan `docs/SelfServiceGroupsMemberListingAndPicker-Plan.md` (Approved
2026-07-28), which adds member listing + a member-name typeahead to the shipped GM-3 module.

Owner direction 2026-07-28. The member add box reuses the existing shared control
`Components/Shared/ADIdentityAutocomplete` as-is. Its live suggestion search runs under the
**app-pool ambient identity** (`Services/ADDirectorySearchService.cs:8`), NOT the
SelfServiceGroups module's Delinea credential. This is a deliberate, accepted exception to the
module's otherwise-strict per-module credential isolation, bounded because the picker only
assists typing an identity string: the actual write still routes through
`SelfServiceGroupService.ChangeMemberAsync`, which re-resolves the member USER-ONLY under the
module credential, runs the protected-principal check, re-checks eligibility, and
read-back-reconciles. A suggestion sourced from the weaker read path can never cause a bad
write.

Rejected: Option B (build a second, module-credentialed typeahead) — declined as not worth the
extra code/test surface for a read-only suggestion list. The write-path isolation is unchanged
either way.

### 2026-07-24 - GM-3 task 2 scaled back: eligibility = manager-can-update-membership + on-demand single-group search

Status: Active (supersedes the admin-allowlist eligibility of the 2026-07-22 on-prem-only
entry and codex F5, and the never-recorded 2026-07-23 broad ACE-scan direction; plan
`docs/SelfServiceGroupManagement-Plan.md` §6.3 and task 2 revised).

Owner direction 2026-07-24. The eligibility half of GM-3 is scaled back to two cheap
targeted AD lookups. Both prior approaches are DROPPED:

- the admin-controlled immutable-ID allowlist (the original codex-F5 resolution), and
- the 2026-07-23 "show every group the caller can update via any GenericAll / GenericWrite /
  WriteProperty-on-member ACE" rule, which required a domain-wide ACL scan.

Reason: the ACL scan is not searchable by trustee (`nTSecurityDescriptor` cannot be queried
by SID), so "groups I can edit" would need reading every group's ACL. The group universe was
sized at **41,368 groups domain-wide** (`Get-ADGroup -Filter *`, 2026-07-24) — a full scan is
~6-12 min. No OU scope narrows it safely: the AD has grown since NT4.0 and any OU allowlist is
brittle and silently drops groups. The owner judged that cost/risk unjustified for the value,
and the admin allowlist an "arbitrary security speedbump" (a manager can already edit their
group in ADUC).

New rule:
- **Passive list = manager-can-update-membership only.** Show groups where the caller is the
  declared `managedBy` manager AND "Manager can update membership" is on (the WriteProperty-on-
  `member` ACE that checkbox grants). SelfMembership (self-only) does NOT qualify. **Enforced at
  LIST TIME, not at write (owner, 2026-07-24):** task 1's `managedBy`/`msExchCoManagedByLink` LDAP
  filter is necessary but not sufficient — a group can name the caller as manager with the checkbox
  UNCHECKED. So for each candidate the filter returns, read its ACL and confirm the caller's
  WriteProperty-on-`member` (or GenericWrite/GenericAll) ACE before including it; EXCLUDE any that
  fail. This means task 1's current filter-only list must gain the per-group ACL check — task 1 is
  the candidate set, not the final list. Cost is bounded (ACL read over the small per-user set, not
  the 41k domain). A loading spinner is REQUIRED while the list builds (the per-group ACL read adds
  latency) so users do not assume the page is dead and resubmit.
- **On-demand single-group search.** A user who knows they can manage a group (per the discovery
  finding, `tools/Discover-GroupMembershipDelegation.ps1`: edit rights are almost all direct
  per-user ACEs, not helpdesk-group delegation) types the group name. Resolve once, injection-safe
  (codex F11); read the group; confirm the caller can manage its membership (manager-with-
  WriteMember OR a direct membership-write ACE on the caller's SID); return it if manageable, else
  an error directing them to contact the IT Support Desk. Single per-name lookup, no scan.

F5 is met without an allowlist: the rule keys on an actual membership-write right (authorization),
not mere ownership, and the AD write credential's ACL/JEA rights remain the least-privilege
backstop. Still fail-closed — a group not confirmed manageable is refused, and a hard AD read
failure is an error, never an empty/allowed result (Known Failure Class #3).

Supersedes: the admin-allowlist eligibility in the 2026-07-22 on-prem-only entry and codex F5.

### 2026-07-22 - GM-3 scope narrowed AGAIN: on-prem AD only, M365/delegated-Entra dropped entirely

Status: Active (supersedes the delegated-Entra elements of both 2026-07-22 entries below;
plan `docs/SelfServiceGroupManagement-Plan.md` revised to on-prem-only)

Owner direction 2026-07-22, during slice-1 implementation. The M365 half of GM-3 is
DROPPED. GM-3 is now on-prem Active Directory self-service group management ONLY.

Reason: the delegated-Entra design forced a decision on actor<->Entra-account binding
(codex F1). With hybrid identity, synced users bind Windows-SID -> Entra
`onPremisesSecurityIdentifier`, but the owner's real need surfaced as "log into Windows
as my on-prem account, manage groups my Azure-only -CLD privileged account owns." That
is cross-identity management: the acting identity (Windows, drives authorization + audit)
and the owning identity (Entra -CLD) are different privilege levels. Allowing it would
re-open (in a self-driven form) the cross-identity path the earlier 2026-07-22 decision
dropped, and would require dual-identity audit + authorization keyed off the signed-in
Entra account + a fresh security review. Owner's ruling: not worth it -- users can already
manage O365 group membership they own directly in the Microsoft portal, which enforces
proper auth. The value the portal does NOT give self-service users is on-prem AD group
management; that is what GM-3 now delivers.

Consequence:
- DROPPED: the second (Entra/OIDC) auth scheme, Microsoft.Identity.Web/MSAL, the token
  cache, actor<->Entra binding, `/me/ownedObjects` cloud-ownership query, the dedicated
  delegated Entra app registration, and the pre-ship security-review gate that existed
  for the delegated tokens. Codex findings that existed solely for the delegated flow
  (F1, F2, F3, F4, F8, F12, F13) are moot.
- RETAINED: on-prem AD ownership reverse-lookup (`managedBy` + `msExchCoManagedByLink`),
  fail-closed eligibility allowlist (codex F5), user-only member add/remove with
  pre-write re-checks + protected-principal gate (codex F7, F9), injection-safe
  identifier resolution (codex F11), audit + affected-user notification on on-prem
  security-group changes (codex F10, now with no background-worker tension since there
  is no cross-service token/outbox concern).
- The "unified list spanning both backends" and the partial-failure banner (AC8) collapse
  to a single on-prem source; no merge, no per-backend banner needed.

Reverted in-progress code from the delegated flow (slice 1 steps 1-2): the
Microsoft.Identity.Web package reference and the `DelegatedEntraSettings*` provider are
removed; the `ISecretFieldsReader` seam on `DelineaService` is retained only if the
on-prem path uses it, else removed.

Supersedes: the delegated-Entra design direction (2026-07-22 entry below) and the
"self-service spans BOTH on-prem AD and M365" element of the scope-narrowed entry below.

### 2026-07-22 - GM-3 scope narrowed: self-service only, admin "manage for others" dropped

Status: Active (refines the design-direction entry below the same date; plan
`docs/SelfServiceGroupManagement-Plan.md` being revised to this scope)

Owner direction 2026-07-22. GM-3 is a SELF-SERVICE feature only:

- A signed-in user manages the groups THEY own -- both on-prem AD and M365 -- via the
  unified "load the groups I can manage" surface. This works because a user querying
  their OWN cloud ownership is a delegated call Microsoft supports.
- Admins get NO new capability. For both AD and M365 groups an admin continues to use
  the EXISTING search-by-name group-management screens (AD Group Management,
  M365 Group Management) unchanged.
- The admin "manage groups for a specified user X" path is DROPPED. Reason: Microsoft
  Graph offers no efficient application-permission (app-only) way to answer "which
  groups does user X own." Verified 2026-07-22 against current Microsoft Learn docs
  three ways: (1) `/users/{id}/ownedObjects` (+ `/microsoft.graph.group` cast) lists
  "Not supported" for Application permissions; (2) `/groups` has no server-side
  `$filter` on the `owners` navigation property (only count-based `/$count` filters);
  (3) the only app-only fallback is a full tenant group scan (tens of thousands of
  groups) which is non-viable at ~30k-user scale. An admin cannot stand in for a user
  app-side; only the signed-in user's own delegated token returns their owned groups.

Consequence for the plan: the entire admin-path / actor-vs-subject / delegated-admin-role
complexity (former task 8, codex F6) is REMOVED, not deferred. The `ManageOthers`
granular permission is dropped from the module descriptor. Delegated Entra sign-in is
retained ONLY for the user's own cloud-ownership query. This collapses much of the
round-1/round-2 codex finding surface that existed solely to support the admin path.

Supersedes: the "admin can do the same on behalf of a specified user" element of the
2026-07-22 design-direction entry below, and its AC7 / admin-path tasks in the plan.
The delegated-auth foundation, on-prem reverse-lookup, fail-closed eligibility, and
member-add/remove-only first cut are UNCHANGED.

### 2026-07-22 - GM-3 self-service group management: design direction (delegated Entra auth for cloud ownership)

Status: Active (design agreed; plan `docs/SelfServiceGroupManagement-Plan.md` still to be written
and approved before any code)

Owner direction 2026-07-22, after a codex-commercial design consult. GM-3 (self-service group
management, queued 2026-06-17 commit `75e33be`) is designed as follows. This entry records the
agreed shape; the implementation plan is not yet written and no code is approved.

**Goal:** a user (ultimately all-staff, gated by the app's normal per-module access group) is
presented an easy-to-navigate, UNIFIED list of the groups they can change, spanning BOTH on-prem
AD and M365 — with columns for group type, location (on-prem/M365), and other owners. Admins can
do the same for a specified user. The experience must not require the user to know where a group
lives.

**Load model:** an explicit "load all the groups I own" button (with a "this can take some time"
note), NOT a preload on page open. Loads everything the user can update from both sources and
presents one merged list. (Owner rejected search-then-validate: users must not have to know a
group's exact name; the list must be presented up front.)

**Cloud ownership lookup requires delegated Entra authentication (the decided fork):**
- The app is `Negotiate` (Windows/Kerberos) only today, and its Graph access is APP-ONLY (client
  credentials). Microsoft does NOT support `/users/{id}/ownedObjects` under application
  permissions, so "list the groups this user owns" cannot be answered app-only without walking
  every group in the tenant.
- Tenant scale (~30k users, tens of thousands of groups) rules out load-all-and-filter / scanning.
- Two viable paths were weighed: (A) add delegated Entra (OIDC) sign-in so the app queries Graph
  AS THE USER and Microsoft returns exactly their owned groups; (B) a backend-maintained ownership
  index refreshed periodically. **Owner chose A.** B was rejected as "brittle and messy" and it
  cuts against the app's no-background-worker posture (2026-06-17).
- Delegated sign-in is expected to be SILENT for most users (they already have a live O365 browser
  session); it is standard OIDC authorization-code flow — the browser returns a one-time code, the
  backend redeems it for a per-user token. The user's token is never shuttled from browser to
  backend by the app.
- This adds a SECOND auth scheme (Entra/OIDC) alongside the existing Windows/Negotiate one, for
  this feature. That is the real cost and the reason a plan + security review are required.

**Security requirements (hard, to be written into the plan):**
- A delegated token acts only as that user, only within registered scopes — strictly LESS powerful
  than the existing app-only credential. Register the NARROWEST Graph scopes that do the job.
- Per-user tokens are kept only in the protected server-side session store, NEVER logged, NEVER
  written unencrypted. Prefer NOT requesting offline_access (no refresh token to steal) unless a
  concrete need appears; rely on short access-token lifetime.
- Blazor Server circuit isolation: each circuit reads ONLY its own token; no shared/static token
  field. Self-service owner is ALWAYS derived from the authenticated principal; any submitted
  owner id is ignored (admin "manage for user X" is a SEPARATE trusted server entry point gated by
  a granular admin permission, never a caller-supplied "isAdmin" flag).
- Explicit security-review gate before this ships.

**On-prem ownership (no scan needed):** AD answers "groups this user owns" via reverse lookup on
both the single-valued `managedBy` and the Exchange multi-owner (co-managers / `msExchCoManagedByLink`)
list — per-user server-side queries, not a tenant scan.

**Codex consult findings folded into the design (2026-07-22):**
- Ownership alone is NOT authorization. `managedBy`/owners is directory metadata; a user owning a
  privileged group must not be able to self-escalate. Add a fail-closed "manageable group"
  eligibility rule (e.g. allowlisted scope/OU) ON TOP of ownership. Every write re-checks:
  re-read group, re-check eligibility, re-check ownership by immutable id, protected-principal
  check on the affected member, re-check policy immediately before writing.
- Structure: prefer ONE unified descriptor (main access = all-staff + admin groups; granular
  `ManageOthers` permission = admin group for the owner-picker mode), over two descriptors, since
  the main policy already accepts multiple AD groups. Two descriptors only if navigation truly
  needs two front doors — then static wrapper pages over one shared component; NEVER let one
  descriptor borrow another module's credential (Constitution).
- Unify the EXPERIENCE, not the backends: query both concurrently behind adapters, merge
  normalized results, preserve per-source capabilities (CanManageMembers/Owners, IsDynamic).
  Partial failure (one backend down) shows healthy results + a prominent "incomplete - M365
  unavailable" banner, NEVER "no groups found", NEVER a silent drop, disable stale selections.
  Fail-closed per backend.
- M365 search: use Graph `$search` (tokenized) with `ConsistencyLevel: eventual` + `$count=true`
  + pagination + post-ranking over displayName/description; `contains()` is unsupported on
  displayName. (The current M365 search is prefix-only single-field — the reported "can't find it"
  bug.) Graph client needs explicit-header support first.
- Pre-existing bugs codex flagged to fix as part of this: on-prem 200-result cap does not guarantee
  the exact match was fetched; on-prem ranking searches email but ignores it when ranking; M365
  add-member accepts UPN/email but Graph needs a directory object id (must resolve first).
- First cut (ship value, no corner-painting): unified owned-groups surface; self + admin modes;
  member add/remove ONLY. NO owner mutation, NO group create/update/delete/ownership transfer
  (owner changes alter the authorization predicate itself); dynamic M365 groups read-only; keep
  existing admin group pages as-is for legacy CRUD.
- Repo rule to respect: the no-user-notification exception is scoped to M365 group changes only;
  on-prem security-group membership changes may require affected-user notification.

### 2026-07-22 - Module packaging/import deferred as low-value/high-cost

Status: Active

Decision (owner, 2026-07-22): module packaging/import is **deferred** — the owner judged it a
**low-value, high-cost add**. No plan is to be written and no code is to be built. This is not a
teardown of the recorded end-state direction (UI-driven `.zip` upload, see the 2026-06-29 and
2026-06-18 entries below); those entries remain the durable record of *where it would go if
revived*. This entry sets the current standing intent: **do not work on it**, do not raise it as
the next backlog item, and do not treat the ~54 hand-wired `Program.cs` registrations or the
compiled `ModuleCatalog` as debt to pay down for packaging's sake.

Why: the only concrete friction it solves is that a module-scoped fix cannot reach prod without a
full app rebuild+redeploy. The owner is the sole module author and the app deploys as one unit via
script; the rebuild-to-ship cost is acceptable and does not justify the contract-refactor +
per-module-assembly + package + UI-loader effort (and, at the runtime-load end, an arbitrary-code
ACE surface in a privileged Exchange/AD tool).

Revisit only if a real second deployment or a third-party module author appears. Until then this
supersedes the "first leg = self-registration seam, agent's discretion on interim steps" framing
of the 2026-06-29 entry: there are no interim steps to take now.

### 2026-07-21 - Adding a new module does not bump the base app version

Status: Active; operative rule is in `docs/ProjectConstitution.md` (Deployment And Versioning).
Settled rationale and supersession history are archived verbatim in
`.agents/history/decision-archive.md` (2026-09-14 sweep).

### 2026-07-21 - Code and logging source is pure ASCII (CI-enforced)

Status: Active

Code and logging source in this repo is pure ASCII: no em-dashes, smart quotes, arrows, or
other non-ASCII characters in `.cs`, `.ps1`, or `.psm1` files -- comments, log messages, and
audit/operator-facing string literals included. Use `--` or `-` for dashes, `->`/`=>` for
arrows, straight quotes, plain `...` for ellipsis. This generalizes the existing
PowerShell-only rule (`.agents/repo-guidance.md` Architectural Invariants #6 / Known Failure
Class #6, which required ASCII for 5.1-read scripts) to all code and logging.

Scope (owner, 2026-07-21): code and logging ONLY. Explicitly out of scope and NOT enforced:
docs (`.md`), UI-rendered content (`.razor` markup), and `Services/EmailService.cs` (whose
only non-ASCII is deliberate emoji/copyright inside HTML email bodies -- non-ASCII inside the
rendered HTML is legitimate UI). Toolkit-owned files (`AGENTS.md`, `.agents/playbooks/*`) are
never agent-edited and are not code/logging files anyway.

Reason:
Non-ASCII in code/logging carries no benefit and real, already-realized cost. A BOM-less
em-dash in `tools/JobStateWarning.psm1` broke a Windows PowerShell 5.1 deploy this session
(5.1 reads it as ANSI and mangles it into parse errors). Audit strings flow into logs and the
SQLite audit DB where encoding can drift or render wrong; em-dash-vs-hyphen is invisible in
review and survives or dies silently through copy-paste, terminals, and tooling. UI text is
excluded because it renders through UTF-8 HTML/markup where encoding is safe and the glyphs
are intentional.

Enforcement (owner, 2026-07-21; implemented 2026-07-21): a CI gate runs
`tools/Test-AsciiOnly.ps1`, which scans tracked `.cs`/`.ps1`/`.psm1` (excluding
`Services/EmailService.cs`) and fails the build on any non-ASCII byte. Wired into
`.github/workflows/ci.yml` (`powershell` job, "ASCII lint" step). The sweep that made the
tree ASCII-clean landed first (commit `c2e2f6f`), then this gate, so CI is green on
introduction.

### 2026-07-21 - ConferenceRooms protected-principal check is one guarded-execution enforcement point

Status: Active

The ConferenceRooms module enforces the protected-principal gate through a single
`ConferenceRoomProtectionGate.GuardThenRunAsync(identity, onDenied, onAllowed)` helper
(`Services/ConferenceRoomProtectionGate.cs`), not per-path inline copies. Every room-mutating
write — single-room Finder, single-room Type, and each bulk row — reaches its write only inside
the gate's `onAllowed` delegate, so the check runs exactly once per write and no path can write
without passing it. The write's trace scope opens inside `onAllowed`, so the protection decision is
fully made before any side effect (fail-closed; Known Failure Class #1). Denial auditing stays with
each caller so per-path action labels are preserved (Finder `ConferenceRooms_SetMetadata`, Type
`ConferenceRooms_SetType`, bulk `_Bulk`-suffixed with captured job actor/ip/ticket).

This supersedes the three prior near-duplicate inline checks (page Finder had none — the gap;
page Type and the bulk processor each had their own copy). Closes the last known protected-principal
gap (`docs/ConferenceRoomsFinderProtectedPrincipalGate-Plan.md`, Implemented; finding pp-finder-1).
The guard is deliberately ConferenceRooms-scoped, not added to the shared `ProtectedPrincipalService`
— keeping it module-local made this a module-version bump (`ConferenceRooms` 2.2.0 → 2.3.0) with no
app-version bump, per the two-rule versioning policy.

Reason:
Duplicated authorization checks drift — the single-room Finder path was the copy that silently
lacked the gate. A guarded-execution helper makes the write unreachable except through the gate, so
the invariant is structural rather than maintained by discipline across call sites. Subordinate to
the 2026-06-29 protected-principal decision and `docs/ProjectConstitution.md` §Protected Principals.

### 2026-07-02 - Bulk operations run as durable, user-initiated, ticketed, audited server-side jobs

Status: Active

The Bulk Job Runner (`docs/BulkJobRunner-Plan.md`, Implemented) is built. ConferenceRooms bulk
apply (Room Finder / Room Type CSV) no longer runs an inline loop inside the Blazor circuit; it is
submitted as a durable server-side job that survives the submitting browser closing. Several
durable decisions this locks in:

1. **A durable job runner narrows — does not overturn — the 2026-06-17 no-background-worker
   posture.** `BulkJobService` is a self-pumping singleton, not an `IHostedService`/timer. The
   2026-06-17 decision removed the app's only hosted service because it mutated AD *unattended*
   under a synthetic actor with no ticket. This runner is different in kind: every job is
   user-initiated, carries a real submitter + IP + ServiceNow ticket, is fully audited per row,
   and is always cancellable. It does nothing on a schedule — on startup it runs exactly one
   one-shot reconciliation (via an explicit `InitializeAsync()` call in Program.cs, because a DI
   singleton is not constructed until resolved), then only acts when an operator submits.

2. **Job state lives in a SEPARATE operational SQLite database, `config/exchangeadmin-jobs.db`, never the config DB.** <!-- lint: allow (owner ruled leave-it, 2026-07-27: runtime jobs DB is intentionally created outside source control) --> Rationale: job state is environment-local (a dev job must never appear
   in prod), high-churn, and prunable; the config DB is promoted dev→prod and backed up before
   every deploy. Mixing them would reintroduce the "many concerns in one store" coupling the
   2026-06-12 SQLite migration exists to kill. The jobs DB inherits the `config/` deploy
   exclusion + ACL but is **excluded from the config backup/promote path** — it is never promoted
   and never restored. Consistent with the 2026-06-12 "operational state → SQLite" decision.

3. **No resume across restart.** On startup every non-terminal job (Running OR Queued) is flipped
   to `Interrupted` — full stop. An interrupted job is a truthful record an operator can inspect
   and re-submit, never something that silently resumes or sits stuck "Running". Queue promotion
   happens only within a live process. This, plus always-cancellable jobs and a display-only
   "Stalled" classification for a stale heartbeat, is the load-bearing anti-brittleness rule: no
   job state a human cannot clear, and nothing claims to be running when it isn't. Known honest
   limit: an in-flight PowerShell cmdlet cannot be aborted mid-call (no cancellation-token path),
   so cancel stops a job *before its next row*; a genuinely wedged call clears on the next recycle
   via orphan reconciliation.

4. **Off-circuit authorization = option (a): capture the authorization DECISION at submit,
   re-check per row.** The app has no SAM→groups lookup — authorization is entirely
   `ClaimsPrincipal`-based (role claims + `IsInRole` on the live Windows principal), which a job
   worker thread does not have. At submit (on the circuit) the job records which of the section's
   allowed groups the submitter actually satisfied (via claims OR `IsInRole`), and the runner
   re-checks that captured decision against the section's *current* allowed set per row, fail
   closed. This authorizes the submission and re-checks the snapshot; it does **not** detect
   mid-job group-membership revocation — parity with today's one-check-per-loop model, not a
   regression. The group-match logic is extracted into a shared pure `GroupMembershipChecker` used
   by both the live `GroupAuthorizationHandler` and the job re-check so they cannot diverge.
   (Option (b), live per-row SAM→groups re-resolution, was not built.)

5. **Protected-principal gate enforced in the job, per row, on BOTH Room Finder AND Room Type
   paths — no carve-out.** This closes **GAP 3** (see below): the Room Finder bulk path previously
   had no protected-principal check at all. Fail closed on Unavailable/Ambiguous/CheckFailed/
   exception, audited as a denial, reported in the row result. Applies the 2026-06-29 "protected
   principals are off-limits to every mutating module — no carve-outs" decision to this surface.

6. **Deploy scripts warn (not block) on active jobs before recycle.** `tools/JobStateWarning.psm1`
   is called by every script that stops the app pool (`deploy.ps1`, `tools/promote-dev-to-prod.ps1`;
   `deploy-pipeline.ps1` is covered transitively as it delegates to both). It lists Running/Queued
   jobs and proceeds — a wedged job must never block the recycle that clears it.

Generalization (owner, 2026-07-02): the runner is a thin general `BulkJobService` with
ConferenceRooms as the first caller behind an `IBulkJobProcessor` seam, so other bulk modules
(Migration, Licensing) can reuse it later. The job service, store, queue and lifecycle are
module-agnostic.

### 2026-06-30 - Notifications enforcement sweep: three rule-1 gaps fixed; rule-2 read-alerting classified non-applicable and deferred

Status: Active

The 2026-06-29 "Notifications are mandatory" decision was docs-only; older modules predated it
and were never retrofitted. A read-only audit (2026-06-30) of all 20 non-system modules found
rule 1 (admin notification on every mutating action) mostly already honoured, with three silent
gaps, and rule 2 (alert on security-sensitive reads) effectively unimplemented. Owner direction
(2026-06-30) resolved scope as follows.

**Rule 1 — three gaps fixed (admins notified):**
- `MfaReset` (`1.0.3`→`1.0.4`, commit `bd68d10`): admin notification on every real
  `MfaReset_Execute` attempt (reset, protected block, fail-closed outcome, exception); skips the
  trivial ticket-invalid / auth-denied pre-gates and the read-only ListMethods path. Page change,
  fail-safe.
- `ConferenceRooms` (`2.0.11`→`2.0.12`, commit `6e83ef9`): admin notification on all four write
  paths (single Finder, single Type per apply; bulk Finder, bulk Type one summary per CSV apply
  with counts — LicensingUpdates bulk precedent, not per row). Page change, fail-safe.
- `AccountLockoutRemediation` (`1.0.0`→`1.0.1`, commit `14c6219`): one summary admin notification
  per **executed** logoff (both public paths), gated on `result.Executed` so dry-runs stay silent.
  Placed at the public-method boundary, not the per-row `AuditLogoff` sites (those sit past the
  credential gate — untestable and would email per session). Service change + 3 non-vacuous tests.
  `EmailService`'s two `SendAdminNotificationAsync` overloads were made `virtual` (no behaviour/
  signature change) to give tests a seam to observe firing; the repo had none.

**Rule 3 (notify affected user):** none of the three gap modules are user-permission grants, so
admins-only. **Open, gated on testing:** `AccountLockoutRemediation` user-notification (telling a
logged-off user) is deferred until the module is actually exercised — nobody uses it yet and it is
not validated. Revisit after real testing; record a follow-up decision then. Do not build it now.
(Update 2026-07-22: the `AccountLockoutRemediation` module is disabled/deferred as unusable in
this environment; this user-notification question is parked with the module and decided only if it
is picked back up.)

**Rule 2 (alert on security-sensitive reads): classified non-applicable for this app, alerting
deferred.** Candidate reads (DelegationReport, MessageTrace, EventLog viewer, RecipientLookup,
AccountLockout discovery) all already audit, and the app exposes only data already visible in AD /
the address book. Owner: these are not genuinely sensitive reads, so audit logging is sufficient
and per-read admin alerting is **not** wanted (it would bury the change-notifications that matter
under message-trace / event-log-open volume). **Never** notify users for these. The lift is small
but the value is negative, so read-alerting is deferred indefinitely, not scheduled. The
Constitution §Notifications rule-2 wording was narrowed (this commit) so its old examples
("audit lookups", "protected-object inspection") no longer contradict this classification.

Plan: `docs/NotificationsEnforcementSweep-Plan.md` (Status: Implemented). App version unchanged
throughout (no functional `EmailService` change); each gap module took a **patch** bump because
this is conformance to already-mandatory behaviour, not new capability (owner, 2026-06-30).

Builds on / enforces the 2026-06-29 "Notifications are mandatory" decision (below), which remains
the canonical statement of the three rules in `docs/ProjectConstitution.md` §Notifications.

### 2026-06-30 - Migration eligibility check: protected status is a separate axis, suppresses single-user create

Status: Active

Decision (owner direction 2026-06-30):
The Migration module's **Check Eligibility** step must flag protected principals, treating
protected status as an axis **orthogonal** to the Exchange/AD eligibility verdict — it does
not change Eligible/Ineligible:

- Protected **and** eligible in Ex/AD → still shown **Eligible**, flagged as a protected
  principal that must be escalated outside this tool.
- Protected **and** ineligible in Ex/AD → still shown **Ineligible**, with the protected/
  escalate flag plus the real ineligibility reason(s).

Create-button behavior differs by entry type (explicit owner direction):

- **Single-user entry:** a protected principal is treated, for the **Create Migration Batch**
  button, exactly like an ineligible user — the Create card/button does not appear.
- **Group / bulk (CSV) entry:** no change to the create flow — surfaced "as already decided."
  The 2026-06-30 GAP 2 batch gate already filters protected targets out at creation and
  reports them; the eligibility table simply shows the protected flag at check time.

Fail-closed: when protection cannot be verified (Unavailable / Ambiguous / CheckFailed), the
target is flagged protected (escalate), consistent with the GAP 2 gate's posture.

Mechanism: reuses the existing in-service protection check (`CheckProtectedAsync`) via a new
`ApplyProtectionFlagAsync` seam called from `CheckMigrationEligibilityAsync`; no new protection
logic. The check is a read — no new denial audit row or admin alert is raised at check time
(the GAP 2 gate already does that at create time); the existing eligibility-check audit detail
and admin notification record protected status.

Builds on the 2026-06-30 GAP 2 decision (below): that decision governs *batch creation*; this
one moves protected *visibility* earlier, to the eligibility check, and adds single-user create
suppression.

Implemented: module `Migration` `1.2.0` → `1.3.0` (app version unchanged); commits `acf877d`
(model+service+tests), `2fb842c` (UI+audit), + docs/version slice. Plan:
`docs/MigrationEligibilityProtectedFlag-Plan.md` (Status: Implemented). 4 new unit tests,
proven non-vacuous; 593/593 green.

### 2026-06-30 - Migration batches: filter protected principals out, never silently, never block the whole batch

Status: Active

Decision (owner direction 2026-06-30):
When a migration batch (`Migration` module, `CreateMigrationBatchAsync`, both ToCloud and
ToOnPrem) contains a protected principal among its targets, the protected target(s) are
**filtered out** and the batch is created for the remaining (non-protected) targets. Two
hard constraints from the owner:

1. **It must never fail silently** — every exclusion is reported back to the operator
   clearly and directly (a distinct, always-visible warning block in the UI naming each
   excluded principal and the reason), audited as its own denial row, and included in the
   admin notification body.
2. **One protected target must never block the whole batch** — the rest are still migrated.

Degenerate case: if **every** target is protected (including the single-target path),
nothing is created and the operator is told plainly why, with the escalate-outside-this-tool
message.

This closes **GAP 2** from the 2026-06-29 protected-principal sweep (`.agents/state.md`).
It applies the 2026-06-29 "protected principals are off-limits to every mutating module"
decision to the migration-batch surface, and chooses the *filter-and-report* enforcement
shape (not refuse-whole-batch, not silent-drop) per explicit owner direction.

Protection check scope: reuses the existing on-prem-AD check (`ProtectedPrincipalService`
`ResolveWithStatusAsync` + `CheckAsync`), fail-closed on Unavailable/Ambiguous/exception.
Same accepted, documented cloud-only limitation as GroupManagement / M365GroupManagement:
a cloud-only target AD cannot resolve returns `NotFound` and is treated as not protected.
This is most relevant on the ToOnPrem (move-back) path, where targets are cloud mailboxes.

Implemented: module `Migration` `1.1.3` → `1.2.0` (app version unchanged); commits
`0b855ac` (service+tests), `5d72978` (UI+audit+notification), + this docs/version slice.
Plan: `docs/MigrationProtectedPrincipalGate-Plan.md` (Status: Implemented).

### 2026-06-29 - Module distribution end state: UI-driven .zip upload that installs/updates a module

Status: Deferred (superseded as current intent by the 2026-07-22 deferral above; retained as the
record of the end-state direction if the work is ever revived)

Decision (owner direction 2026-06-29):
The end state for module distribution is that the **main app can load a module from the UI as
a `.zip` upload** — an administrator uploads a packaged module through the web UI and the app
installs or updates it, with **no full app rebuild-and-redeploy** for that module. Whether the
package carries a **precompiled** module assembly or **source compiled at runtime** is left
**open** — the owner is explicitly not deciding that yet. Interim steps toward this are at the
agent's discretion; this entry records the destination, not the route.

This is **long-term thinking. Nothing is to be built now and no plan is approved.** It is
recorded so the requirement is durable repo memory rather than living only in chat.

Why this is now recorded (triggering context):
A one-line BlockedSenders UI fix (module 1.0.1 → 1.0.2) could not reach prod on its own — prod
still runs BlockedSenders 1.0.0 — because today a "module" is not an installable unit: it is C#
+ Razor compiled into the single `ExchangeAdminWeb.dll`, its services hand-wired in `Program.cs`
(~54 registrations), its policies generated from the compiled `ModuleCatalog` at startup. There
is no seam where a module plugs in, so any module change requires rebuilding and shipping the
whole app. That friction is the motivation for this direction.

Refines / updates: the **2026-06-18 "Module packaging direction"** decision (same file), which
set `.zip` package + `tools/validate-module-package.ps1` validator as near-term scope and
**deferred runtime upload / assembly loading** as "the hardest and riskiest version … solves a
problem the owner does not currently have." That deferral still holds for *now* (no
implementation), but the owner has now confirmed UI-driven upload **is** the intended end state,
not merely a someday-nice-to-have. The 2026-06-18 entry's near-term scope (rebuild-to-install,
documented package + validator) is the sensible first leg; this entry sets the further
destination it builds toward.

Assessed terrain (agent analysis 2026-06-29 — guidance for the future plan, not owner decisions):
- The hard prerequisite is a **module contract / self-registration seam**: a module declares its
  own services, policies, routes, catalog descriptor, and components, and the app *discovers*
  modules instead of hand-wiring them in `Program.cs`. This refactor is valuable and low-risk
  regardless of precompiled-vs-runtime, and is step 1.
- **Precompiled-vs-runtime only forks at the install step.** The contract refactor, splitting
  each module into its own assembly, and the package format are shared groundwork either way.
  Runtime compilation means accepting and compiling arbitrary code in a privileged Exchange/AD
  tool (an ACE surface) — agent lean is precompiled, but the owner has deferred the call.
- **"From the UI" almost certainly still means a quick self-restart to apply**, not true
  zero-restart live loading: Blazor Server fixes its module/route/DI set once at startup.
  Zero-restart live swap fights the framework hardest and is the riskiest variant; treat it as
  "probably never," not the target.
- Plausible interim staging (each step independently useful, single deploy until step 4):
  (1) module contract / self-registration; (2) each module builds as its own DLL loaded from a
  folder at startup → install/update = drop a DLL + restart, no full rebuild; (3) `.zip` package
  + validator (the 2026-06-18 near-term scope); (4) UI upload + self-restart to apply.

Canonical location / next step when actioned:
This entry is the durable requirement. The implementation scope still belongs in a
`docs/ModulePackaging-Plan.md` that must be written and approved before any code. <!-- lint: allow (owner ruled leave-it, 2026-07-27: this is the intended future plan path and is not written yet) --> The
precompiled-vs-runtime decision is to be made when that plan reaches the install/loader stage,
and recorded then. See also `.agents/state.md` "Queued work → Module packaging/import" and the
OPEN versioning-rule blocker (new modules should not bump the base app version), which is the
same end state viewed from the versioning angle.

### 2026-06-29 - M365 group member/owner changes: admin notification only, no affected-user notification

Status: Active

Decision: Adding or removing a member or owner of an M365 group sends an **admin
notification only**. No notification is sent to the affected user (the member/owner being
added or removed).

This **refines** the 2026-06-29 "Notifications are mandatory" decision, which requires
that a permission/access change also notify the affected user. Group member/owner changes
are excluded from that affected-user requirement: per owner, M365 group membership is
typically not tied to permissions, and even when it is, user-facing emails would only
drive tickets. Admin notification and full audit still apply to every change.

Scope: `M365GroupManagement` module member/owner add/remove only. The broader
affected-user notification rule stands unchanged for genuine permission grants/changes in
other modules.

Also recorded here: **GAP 1 from the 2026-06-29 protected-principal sweep is closed for the
principal-write surface.** `M365GroupManagementService` member/owner add/remove now routes
the target identity through an in-service protected-principal gate (`CheckAsync`, fail
closed on Unavailable/Ambiguous/CheckFailed) before any Graph write, mirroring
`GroupManagementService`. Group create/update/delete remain ungated by design (owner:
member/owner only, no protected-*group* gating). Known limitation: the gate resolves
against on-prem AD, so a cloud-only account AD cannot resolve returns NotFound and is
treated as not protected — accepted risk, consistent with on-prem Group Management.

Implemented: module `M365GroupManagement` 1.0.3 → 1.1.0 (app version unchanged); commits
`211c6eb` (service+tests), `03c443a` (UI). Plan:
`docs/M365MemberOwnerManagement-Plan.md` (Status: Implemented).

### 2026-06-29 - Protected principals are off-limits to every mutating module — no carve-outs

Status: Active

Decision:
No module in this tool may perform a mutating operation whose **target** is a protected
principal. This is absolute and covers every change type — account state, permissions, group
membership, directory attributes, password/session state, anything — across every module that
writes, including Emergency Disable, AD Attribute Editor, Group Management, and the planned
M365 member/owner management. If the object being changed is a protected principal (directly,
or transitively via a protected group), the operation must refuse, fail closed, and audit the
denial. There is no group-management exception and no "routine change" exception.

This explicitly resolves the previously-open question (recorded in `.agents/state.md`) of
whether routine group add/remove should be exempt from protected-principal gating. The answer
is **no exemption**: the guard binds to the *target* of the write, uniformly.

Audience rationale (why this is non-negotiable):
This tool's users are L2 helpdesk personnel who are deliberately NOT trusted with direct admin
access. The tool exists to hand them a limited, heavily-logged, notified subset of admin
actions to save L3/L4 from grunt work. The protected-principal guard is what stops an L2
operator from acting on a high-value identity (e.g. adding the CEO to a group that changes his
O365 licensing) in response to an unvetted ticket. Operations against protected principals must
escalate to a real admin outside this tool, not be processable within it.

Scope / mechanism note:
This is a confirmation and scope-clarification of existing intent, not a new rule. The guard is
the existing protected-principal check; this decision forbids treating any mutating module as
out of its scope. The narrow, documented compensation-cleanup bypass allowed by
`docs/ProjectConstitution.md` §Protected Principals (line: "Never bypass ... unless the bypass
is narrowly scoped, documented, and required for compensation cleanup") is unchanged — that is
the only permitted exception and it is not a helpdesk-facing operation.

Canonical location:
`docs/ProjectConstitution.md` §Protected Principals remains the authority. This entry settles
the open scoping question and removes the ambiguity that let group membership be read as a
possible exception.

Reason:
Owner direction 2026-06-29. Settles the open blocker that was gating M365 member/owner
management design.

Supersedes:
The open question in `.agents/state.md` ("should protected-principal checks gate routine group
add/remove?"). Resolved: yes, they gate it, with no carve-out.

### 2026-06-29 - Notifications are mandatory for changes, security reads, and permission changes

Status: Active

Decision:
Notification is no longer discretionary. Three rules now bind every module:

1. **Every mutating action** (any create, write, delete, or change to a user, mailbox,
   group, identity state, access state, password, token/session state, or directory
   attribute) must send an administrator notification.
2. **Every security-sensitive read** (any module whose purpose is to surface
   security-relevant data — e.g. lockout/sign-in/audit lookups, protected-object
   inspection) must send an administrator alert.
3. **Any change to a user's permissions or access** must additionally notify the
   affected user, not only administrators.

Notification is in addition to the mandatory audit event, never a substitute. Notification
failure must not change or mask the backend operation result (same fail-safe rule as audit).

All notification goes through the existing shared `Services/EmailService.cs`
(`SendAdminNotificationAsync` incl. the generic `details`-dictionary overload for arbitrary
module data; `SendUserNotificationAsync` for the affected user). Modules must NOT build a
bespoke mailer, SMTP client, or message template; if a new shape is needed, add an overload
(with a test) to `EmailService` rather than notifying from the module.

Canonical location:
The rule lives in exactly one place — `docs/ProjectConstitution.md` §Auditing And Tracing →
Notifications. `docs/AdminModuleDeveloperGuide.md` §Notifications and `docs/AdminModuleSpec.md`
(audit/trace requirements + new-module checklist) point to it and name the methods; they do
not restate the policy.

Reason:
Owner direction 2026-06-29. Privileged directory/Exchange/Graph changes and security lookups
must be visible to administrators in real time (not only in the audit log), and users must
learn when their own access changes.

Supersedes:
The prior discretionary guidance in `docs/AdminModuleDeveloperGuide.md` §Notifications
("use `EmailService` only when the workflow warrants", "avoid alert fatigue — routine reads
usually should not email anyone", "security-response modules *may* notify"). That text is
removed, not retained, so the deprecated rule does not linger to confuse a future reader.

### 2026-06-26 - SQLite native-lib advisory CVE-2025-6965: upgrade availability re-opened

Status: Active. Former package-availability basis falsified 2026-09-14 as of `a16c316`.
The original 2026-06-26 receipt is preserved verbatim in
`.agents/history/decision-archive.md`; current evidence and next action are owned by
`.agents/state.md` (Blockers / SQLite). Newer packages now exist, but compatibility
with this app has not been verified and no dependency update was performed in the drift sweep.

The owner's document-and-track ruling stands. Do not suppress `NU1903`. A supported
update needs its own plan and verification, including the config-store tests; no new risk
acceptance or code authority is inferred from this records correction.

### 2026-06-18 - SQLite config store: three design decisions resolved; module packaging direction set

Status: Active

These resolve the three Phase-A-blocking open questions in `docs/SqliteConfigStore-Plan.md`
§9 and set the scope direction for the (not-yet-written) module packaging plan. The
SQLite plan stays **Draft** — these decisions unblock it but the owner has not yet given a
go/no-go to execute the migration. When the plan is next revised, fold these in and record
them in its review log.

1. **DB location (SqliteConfigStore-Plan §3b): Option A — the SQLite file lives in the
   existing `config/` directory, one DB per environment (dev and prod each have their own).**
   A single DB shared between dev and prod was considered and rejected: it would make dev
   config changes instantly live in prod (removing the test-then-promote safety net), cannot
   hold per-environment values (security groups, connection targets, `PathBase`), and a
   network-shared single-file SQLite DB reintroduces exactly the file-locking/corruption
   failure class the migration exists to kill. The "seamless config sync" goal is met instead
   by the existing dev→prod promote plus the planned prod→dev `-Refresh` flag, not by a shared
   file. This keeps the `config/` deploy protections (robocopy `/XD config`, ACL, snapshot)
   doing real work; §7's conditional retirement list resolves to the Option-A column.

2. **Data-access library (§3a): `Microsoft.Data.Sqlite` + thin hand-written repositories.
   No Entity Framework.** The config data is key/value pairs and short lists with no
   relational structure, so EF's ORM advantages buy nothing while adding a heavy dependency,
   generated migration artifacts needing their own review, and behavior-hiding "magic" that
   works against the Constitution's inspectable-behavior bias. Revisit only if module
   packaging later makes the data model genuinely relational.

3. **Cache-invalidation model (§5B.2): add a cheap DB change-token (the recommended
   `schema_meta` counter), not the accept-the-staleness option.** Without it, an out-of-band
   write (the prod→dev `-Refresh` tool, a manual DB edit) leaves the running app serving stale
   cached config for up to 30 s — or, for section access, until an app restart — because the
   writing path is no longer the same instance that holds the cache. The change-token lets
   readers detect a change and refresh immediately, and also makes the corrupt-store probes
   cheap.

4. **Module packaging direction** (NOTE: the whole packaging effort is now **deferred** as
   low-value/high-cost — see the 2026-07-22 entry at the top of this file; the scope below is
   retained only as the record of intended shape if revived): **modules are distributed as `.zip`
   packages with a validation tool, but installation still requires a back-end rebuild. Runtime
   upload / assembly loading is explicitly deferred.** Runtime `.zip`-upload-no-rebuild is the hardest
   and riskiest version of the feature (Blazor pages/routes are compiled ahead of time, and it
   means loading arbitrary code into a privileged Exchange/AD admin tool), and it solves a
   problem the owner does not currently have — the owner is the only module author today, and
   it was always a "nice to have for other deployments." "Modules are compiled extensions
   installed by an administrator" is a defensible enterprise posture (cf. SharePoint `.wsp`,
   Dynamics plugins, much of the Jenkins/Jira/Grafana ecosystem). Scope when the plan is
   written: documented `.zip` package structure + `tools/validate-module-package.ps1` as the
   gate; defer runtime upload until a real second deployment needs it. This sets the scope for
   the future `docs/ModulePackaging-Plan.md`; that plan is still required before any <!-- lint: allow (owner ruled leave-it, 2026-07-27: this is the intended future plan path and is not written yet) -->
   implementation.

Reason:
Owner decisions 2026-06-18 after a plain-English walkthrough of the four open questions.

### 2026-06-18 - Conference Rooms: cloud-only room lists, and partial-write is reported

Status: Active

Decision (two related owner decisions, 2026-06-18):

1. **Room lists are created in the cloud with no organizational unit.** The Conference Rooms
   module creates room lists via Exchange Online `New-DistributionGroup` and must NOT pass
   `-OrganizationalUnit`. Exchange Online does not understand on-prem AD OUs, so passing one
   (the legacy `RoomListOU` value, an on-prem OU path) made every room-list creation fail with
   "organizational unit not found." The room list is consequently a cloud-only object — it is
   NOT created on-prem and synced up like the company's other distribution lists. The owner
   accepts this divergence given on-prem Exchange is slated for decommission (next year). The
   `RoomListOU` config field was removed entirely.

2. **Partial Room Finder applies are reported and audited as partial, not as plain failures.**
   A Room Finder apply performs several non-transactional writes across EXO and on-prem AD
   (`Set-Place`, then `Set-ADUser` for City/State/Country, then timezone, then room-list
   membership). If an early step commits and a later one fails, the room is left
   half-configured. The result must surface this explicitly (`RoomOperationResult.Partial`, a
   "PARTIAL" UI badge, and the partial detail in the audit record) rather than reporting a bare
   failure that implies nothing changed. Re-running a row is safe (every step is idempotent).
   The inherent residual — a genuine write failure after the pre-mutation preflight passes —
   cannot be eliminated (two systems, no distributed transaction); it is made visible instead.

Reason:
Both came out of a live owner test (2026-06-18) of Room Finder apply plus a follow-up review.
This also corrects an earlier `docs/CommitReview-2026-06-17.md` note that described the
partial-write residual as "accepted" when no such decision existed.

Scope guard:
This does NOT change how other DLs are managed, and does not endorse cloud-first creation for
anything beyond Conference Rooms room lists.

### 2026-06-17 - TestAccountPool module removed

Status: Active

Decision:
The TestAccountPool module is removed from the application as of app version `2.3.10`.
Deleted: `Services/TestAccountPoolService.cs`, `Services/TestAccountPoolCleanupWorker.cs`,
`Components/Pages/TestAccountPool.razor`, `ExchangeAdminWeb.Tests/TestAccountPoolServiceTests.cs`,
the catalog descriptor in `Modules/ModuleCatalog.cs`, both `Program.cs` registrations, the
orphaned `EmailService.SendTestAccountPasswordAsync` helper, and the config seeds/docs in
`tools/Install-ExchangeAdminWeb.ps1`, `appsettings.json.sample`, and `README.md`.
`ModuleCatalogTests` counts updated (modules 21→20, configurable aliases 28→27).

Reason:
Owner direction (2026-06-15): the module was never activated in any environment and is not
wanted. It was also the application's only `AddHostedService` — a background timer
(`TestAccountPoolCleanupWorker`) that mutated AD unattended under a synthetic
`"System"/"BackgroundWorker"` actor with no ticket — which was the architectural oddity that
prompted removal. Removing it also retires the background-thread variant of the
connection-lifetime hazard tracked in `docs/SqliteConfigStore-Plan.md`.

Notes:
Historical audit-log entries (`TestAccountPool_*`) are intentionally NOT scrubbed. Historical
docs (`docs/Incident-*`, `docs/ProdReadiness*`) keep their references as history. This entry is
the authority for the removal; `docs/FutureModules-Plan.md` and `docs/SqliteConfigStore-Plan.md`
point here.

### 2026-06-17 - Credentials live in the deployment's PAM solution, not hardcoded to Delinea

Status: Active; operative rule is in `docs/ProjectConstitution.md` (Credential Isolation).
Settled rationale and supersession history are archived verbatim in
`.agents/history/decision-archive.md` (2026-09-14 sweep).

### 2026-06-10 - Adopt the standard `.agents/` governance layout

Status: Active; operative rule is in `AGENTS.md` (Invariants and Source of Truth).
Settled rationale and supersession history are archived verbatim in
`.agents/history/decision-archive.md` (2026-09-14 sweep).

### 2026-06-12 - Runtime config and operational data move to SQLite

Status: Active (direction approved by Michael; implementation gated on approval of
`docs/SqliteConfigStore-Plan.md`, drafted 2026-06-15, Status: Draft)

Decision:
The scattered JSON fragments under `config/` (and runtime-editable operational state
generally) will move to a SQLite database stored outside the deploy target. SQL
Express was considered and rejected: no ADI policy mandates a managed SQL instance for
this app, the app is single-writer/single-box by design, and SQLite removes ops
surface (no service, file-copy backups, `VACUUM INTO` snapshots for the planned
prod<->dev config copy tool) where Express adds it.

Consequences:
- New modules and new app settings self-register idempotently at startup
  (INSERT-if-missing with defaults). This RELAXES the 2026-06-12 owner direction
  "the app must never write enablement state at startup" for NON-DESTRUCTIVE seeding
  only; destructive startup writes remain forbidden.
  **IN EFFECT as of SQLite Phase C (app 2.3.20, 2026-06-18):** `ModuleEnablementService.
  SeedMissingModules()` runs at startup (Program.cs, after the migrator) and does
  `INSERT ... ON CONFLICT DO NOTHING` for catalog modules with no row, at their
  `EnabledByDefault`. It reads-first and only opens a write transaction when something is
  actually missing (a no-op seed bumps no change token). It NEVER modifies an existing row
  (the 2026-06-12 incident regression — ExchangeOnline flipped to false — is guarded by a
  test that fails if seeding becomes destructive), and it no-ops on a corrupt/unreadable
  store. The original "no *destructive* startup write" direction stands unmodified.
- Much of the 2026-06-12 incident hardening (config/ backup snapshots, post-deploy
  drift check, robocopy config exclusions, corrupt-JSON guards) becomes
  obsolete-by-design; the plan must enumerate what is retired vs kept.

Reason:
Repeated config-file incidents (see `docs/Incident-2026-06-12-DevConfigLoss.md`) all
stem from many loose files shared by the app, deploys, and humans. Transactional
single-file storage retires the corrupt-file and partial-state failure classes
structurally.

### 2026-06-10 - `docs/ProjectConstitution.md` remains the highest engineering authority

Status: Active; operative rule is in `.agents/repo-guidance.md` (Authority Order).
Settled rationale and supersession history are archived verbatim in
`.agents/history/decision-archive.md` (2026-09-14 sweep).
