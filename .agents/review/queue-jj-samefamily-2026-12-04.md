# Package JJ (Cloud Password Reset answers by how far the reset got), merge dd52d289 - same-family review, verbatim

Reviewers: two fresh Claude agents on Fable 5.2 (the author was Opus 5.5), read-only, blind; base 7c08fa68 .. head dd52d289; 2026-12-04; a general pass and a narrow write pass. SAME-FAMILY: the Codex harness could not run (its settings file is damaged, `.agents/state.md` Blockers). Prompts: the session scratchpad's `codex\qjj-prompt.txt` and `codex\qjj-writes-prompt.txt`. Triage: `.agents/review/reviewer-comparison.md`.

---

## General pass

# Review of 7c08fa68..dd52d289 - Cloud Password Reset, unexpected-failure repair

## Capability proof

1. `AGENTS.md` at the head: its first heading is `# Agent Guidance`.
2. `git rev-parse dd52d289` prints `dd52d2894051815802b4669c032e347814a2d3d4`.

## Verdict

No CRITICAL and no HIGH finding. One MEDIUM and four LOW.

The handler's stage tracking is sound on every path I could construct: I found no path on which a
changed password is reported not attempted, none on which a password on the page is reported
discarded, and no doubled or missing row or alert. The weak point is one level down, in the mail
service: a send whose answer was lost is still reported as a definite failure, so the new "not
confirmed" answer is not reached by the case it is named for.

Nothing was built or run (read-only review). Every statement below about a test passing or failing
comes from reading the code, not from a run. Line numbers are at the head; the working tree differs
from the head only in `ExchangeAdminWeb.csproj`.

## Findings

### 1. MEDIUM - A password mail whose SMTP answer was lost is still reported "could not be delivered, discarded, run the reset again"; the new `Unconfirmed` answer cannot be reached by an SMTP condition

Severity reason: the operator, the audit row, the Critical log line and the administrators' mail all
say a credential was discarded while it may be sitting, working, in the owner's mailbox. Nothing is
disclosed to a wrong party and a second run supersedes it, so it is not HIGH. The behaviour is older
than the range - the base returned `false` the same way - so the range does not add it. It is
reported because it is exactly the case the range's new state and new README sentence describe, and
the range leaves it filed as failed.

Evidence, `Services/EmailService.cs` 897-911 - every exception out of the send becomes `false`:

    try
    {
        ...
        await SendEmailOrThrowAsync(ownerEmail, subject, body);
    }
    catch (Exception ex)
    {
        ...
        _logger.LogError("Failed to send the cloud password reset mail for {TargetUpn}: {Message}", targetUpn, ex.Message);
        return false;
    }

`Services/EmailService.cs` 1549 - one await covers the whole conversation, from the envelope to the
server's final reply to the message data; no timeout and no cancellation token is set anywhere in
the file:

    await client.SendAsync(message);

`Components/Pages/CloudPasswordReset.razor` 697-711 - what `false` is turned into:

    if (!sent)
    {
        ...
        stage = PasswordStage.Changed;
        resultSuccess = false;
        resultMessage = $"The password for {upn} was changed but could not be delivered. It has been discarded. Run the reset again.";

        AuthorizationRecheck.Report(() => Logger.LogCritical(
            "Cloud password for {Upn} was changed but NOT delivered; the password is discarded and nobody knows it", upn));

        AuditReset(actor, actorAddress, upn, ticket, "CloudPasswordReset_DeliveryFailed", success: false,
            delivery: "SendFailed", refusal: CloudPasswordResetRefusal.None, servicedNote: servicedNote);
        await NotifyAdminsAsync(actor, actorAddress, upn, ticket, success: false, delivery: "SendFailed");

`README.md` 1002-1006 and `docs/CloudPasswordReset.md` 222-225 claim the opposite for this case:

    Handed to the mail with no answer: the password "was changed, but whether it was delivered could
    not be confirmed. ..." - audited `CloudPasswordReset_Execute`, filed Undetermined,
    `passwordDelivery: Unconfirmed`, alert NOT CONFIRMED.

    In the mail step, with no answer from the mail service: the password was changed and its delivery
    is not confirmed ...

Trigger: the SMTP conversation breaks after the message data and its terminator were transmitted
and before the client reads the server's final reply - the connection is reset, or the relay takes
longer to answer end-of-data than the client waits. `client.SendAsync` throws, and the server may
already have queued the mail. (How MailKit 4.16.0 behaves there, and its default wait of two
minutes, are from my knowledge of the library; the package is outside the repository and I did not
read it.)

Predicted failure: the owner receives a working password. The operator reads "It has been
discarded. Run the reset again."; the log says "the password is discarded and nobody knows it"; the
audit row is `CloudPasswordReset_DeliveryFailed` / `SendFailed`, filed Failed; the alert reads
FAILED. A second run changes the password again and mails a second one, so the owner holds two
mails, one of them dead, in no guaranteed order.

With the real mail service, `Unconfirmed` is produced in only two ways, neither an SMTP condition:
`BuildCloudPasswordResetBody` throws (nothing was sent), or the `_logger.LogError` at line 909 throws
while a failure is being recorded (finding 2). The test that pins the answer makes a substitute throw
(`ExchangeAdminWeb.Tests/CloudPasswordResetUnexpectedFailureTests.cs` 201-202), so it proves the
handler's arm and cannot show that the real collaborator never reaches it:

    run.Email.SendCloudPasswordResetAsync(Arg.Any<string>(), ...)
        .Returns<Task<bool>>(_ => throw new InvalidOperationException("The mail step failed."));

Better approach: let the mail service answer three ways instead of two. Not sent: anything that
fails before `client.SendAsync` is called (address parse, connect, authenticate), and a refusal the
server itself stated. Accepted: `SendAsync` returned. Unknown: any other exception out of
`SendAsync`. The handler files Unknown through the `InTheMail` arm it already has. Add a loopback
case in which the stand-in reads the data to its terminator and closes without replying, asserting
the answer is not "not sent". If the two-way answer is kept on purpose, the README and doc sentences
should say that a lost SMTP answer is reported as a failed send.

### 2. LOW - In the mail service, the one log line left unguarded decides which answer the reset gives

Severity reason: needs a logging provider that throws, and the wrong answer errs toward caution. It
is still an answer decided by a log line, which the range's own comments rule out ("a log that fails
decides nothing"). It is better than the base, where the same throw was answered "The reset failed" /
`NotAttempted`.

Evidence, `Services/EmailService.cs` 905-911 (quoted in finding 1): the `_logger.LogError` in the
catch is not wrapped in `AuthorizationRecheck.Report`, unlike the lines at 913, 1570 and 1574. Line
890 (`_logger.LogWarning("User notifications are disabled; ...")`) is the same shape, but the handler
refuses on `Email.UserNotificationsEnabled` before the write, so it is not reached from the page.

Trigger: the server refuses the mail outright (a refused recipient, a refused connection) and the
logging provider throws on that Error line.

Predicted failure: the exception leaves `SendCloudPasswordResetAsync`, the handler is at
`InTheMail`, and a mail that was certainly not sent is recorded `CloudPasswordReset_Execute`,
Undetermined, `Unconfirmed`, alert NOT CONFIRMED. The operator is told to check with an owner who
has nothing, instead of to run the reset again.

Better approach: wrap that line in `AuthorizationRecheck.Report` so the answer stays `false`.

### 3. LOW - The mail client is disposed after the acceptance, outside every guard (not verified against the library)

Severity reason: I know of no case in which MailKit's dispose throws, and could not check it from
inside the repository. Reported because the range's claim is "whatever fails after the acceptance"
and this is the one step after it that is not covered.

Evidence, `Services/EmailService.cs` 1540 and 1564-1575:

    using var client = new SmtpClient();
    ...
    try { await client.DisconnectAsync(true); }
    catch (Exception ex) { AuthorizationRecheck.Report(...); }

    AuthorizationRecheck.Report(() => _logger.LogInformation("Email sent to {To}: {Subject}", to, subject));
    }   // client.Dispose() runs here

Trigger: `SmtpClient.Dispose()` throws after `SendAsync` returned.

Predicted failure: `SendEmailOrThrowAsync` throws after the hand-over, `SendCloudPasswordResetAsync`
returns `false`, and a delivered password is reported discarded (the same end as finding 1).

Better approach: dispose explicitly in a `finally` and absorb a dispose failure once the send has
returned.

### 4. LOW - Two parts of the repair are not held by any test, and one test passes for a different reason than its name gives

Severity reason: no wrong result today. The unproven code has no reachable trigger at the head,
because `AuditReset` and `NotifyAdminsAsync` absorb their own failures; the cost is that a later
change can break it unseen.

Evidence, `ExchangeAdminWeb.Tests/CloudPasswordResetUnexpectedFailureTests.cs` 261-292
(`A_failure_after_the_mail_was_accepted_leaves_the_success_standing_once`): the administrators' mail
throws inside `NotifyAdminsAsync`'s own `try`, and its catch now logs through
`AuthorizationRecheck.Report` (`CloudPasswordReset.razor` 1044-1048). The exception never reaches the
handler's catch. The test does fail on the base, so it is a real test of that guard, but:

- it passes with the `case PasswordStage.Delivered` arm removed. That arm is proven only on the
  reveal route, by `A_failure_after_the_password_was_shown_leaves_the_success_standing_once`;
- every test in the file passes with both `if (!deliveredRecorded)` and `if (!deliveredAlerted)`
  removed (`CloudPasswordReset.razor` 446-458), because no test makes the catch run after
  `DeliveredAsync` has already written its row. "Each exactly once" is asserted only where the row
  and alert are produced once anyway.

No test puts the real `EmailService` in front of an SMTP conversation that breaks after the data;
that is the gap behind finding 1.

Better approach: a case in which the handler's catch runs after the success row is written (a seam
that throws between the row and the alert), counting one row and one alert; and the loopback case
named in finding 1.

### 5. LOW - The two new alerts do not say the password was changed, and one paragraph of the doc was not updated

Severity reason: nothing untrue is said, and the new alerts follow the shape the `SendFailed` and
`RevealRefused` alerts already had. But the reader has to know the vocabulary to act correctly.

Evidence, `Components/Pages/CloudPasswordReset.razor` 745-746 and 762:

    await NotifyAdminsAsync(actor, actorAddress, upn, ticket, success: false, delivery: "Unconfirmed",
        outcomeUnknown: true);
    ...
    await NotifyAdminsAsync(actor, actorAddress, upn, ticket, success: false, delivery: "Discarded");

Neither passes `result:`, the parameter `NotifyAdminsAsync` has for "what was and was not written"
(1035-1037). The audit rows beside them do carry the sentence, in `errorDetail` (743, 761).

Predicted failure: the NOT CONFIRMED mail for `Unconfirmed` (password certainly changed, possibly in
the owner's mailbox) differs from the NOT CONFIRMED mail for `Indeterminate` (password possibly
changed, certainly not delivered) only in the Delivery word and a missing "Refused because" row, and
the two need different follow-up. The FAILED mail for `Discarded` reads as a reset that did not
happen, for an account whose password was changed and is known to nobody.

Also `docs/CloudPasswordReset.md` 167-169, under "What is audited", still names only
`passwordDelivery` `Indeterminate` as filed Undetermined. An Undetermined `CloudPasswordReset_Execute`
row can now also mean a password that certainly changed. The "Failure modes" paragraph at 219-227
says so; the audit paragraph does not.

Better approach: pass the audit row's sentence as `result:` in both new alerts, and add `Unconfirmed`
to the "What is audited" paragraph.

## Checked and found sound

Stage tracking, `Components/Pages/CloudPasswordReset.razor`:

- Changed too late: the stage becomes `Changed` at 657. `ResetPasswordAsync` does nothing after an
  accepted write but a guarded log and a record construction (`Services/CloudPasswordResetService.cs`
  1033-1047), and handler lines 620-654 only read record properties and `authority.ServicedNote`, an
  auto-property (`Services/AuthorizationRecheck.cs` 853). Nothing can throw between Entra's
  acceptance and 657.
- A password write whose reply was lost: the service returns `WriteIndeterminate` (1012-1031, and
  1052-1061 for an answer that does not say); the handler files Undetermined / `Indeterminate`, sends
  NOT CONFIRMED and returns (630-645). The stage is still `NotChanged` in that branch, so a throw
  there would be answered `NotAttempted`, but `AuditReset` and `NotifyAdminsAsync` absorb their own
  failures and I found nothing in the branch that can throw.
- After the employee-ID save: the stage is `NotChanged`, which is true of the password. A throw there
  gives the as-before answer with the save's sentence appended, the save's own row, and the save's
  alert from the `finally`.
- Reveal: `revealedPassword` is assigned at 682 and the stage set at 683 with nothing between;
  before that the field is null (cleared at 392). "Could not be shown ... discarded" is never said
  with the password on the page, and the success is never said without the field set. `Delivered`
  means the field was assigned, not that a browser painted it; that is as it was before the range,
  and I did not trace circuit teardown.
- Mail: the stage becomes `InTheMail` immediately before the call (693-695), `Delivered` immediately
  on `true` (716), `Changed` immediately on `false` (702). There is no gap in the handler in which
  "discarded" can be said after an accepted mail; the only such route is inside the mail service
  (findings 1 and 3). No cancellation token reaches the send.

Rows and alerts, counted per path (the save's own row and alert come on top wherever a save was
made, the alert once, from the `finally`):

- mailed: one `Execute` / `Sent` row, one success alert;
- shown: one `Revealed` row, one success alert;
- a throw after delivery: the same single row and alert - the flags are set before each call, so
  at most once;
- a throw in the mail step: one `Execute` / Undetermined / `Unconfirmed` row, one NOT CONFIRMED;
- a throw after the write and before delivery: one `DeliveryFailed` / `Discarded` row, one FAILED;
- a throw before the write: one `Execute` / `NotAttempted` / `GraphReadFailed` row, no alert, as
  before;
- send returned false: one `DeliveryFailed` / `SendFailed` row, one FAILED;
- reveal refused at disclosure: one `DeliveryFailed` / `RevealRefused` row, one FAILED.

Nothing in the two refusal branches after the write can throw into the catch and add a second row.

- Nothing is re-sent: no catch arm calls `ResetPasswordAsync` or `SendCloudPasswordResetAsync`.
- The password: the new log lines carry the UPN and the exception's type name only; the new
  `errorDetail` texts are constants; the alerts' details are unchanged. The exception and its message
  are used only in the `NotChanged` arm, as before. `revealedPassword` stays null on the `Unconfirmed`
  and `Discarded` ends. I found no new path to a log, an audit field, an exception text or an
  administrators' mail.
- Filing the mail-step case as `CloudPasswordReset_Execute`, Undetermined, `Unconfirmed`: consistent
  with the existing `Indeterminate` end. `AuditService.LogModuleAction` writes result "Undetermined"
  and keeps the error text for any result other than Success (`Services/AuditService.cs` 275-287).
  The one reservation is finding 5.

Shared mail code, `Services/EmailService.cs`:

- `SendEmailOrThrowAsync` has four callers (268, 825, 903, 1515). The change wraps two log calls and
  nothing else. A log failure after an accepted send used to make `SendModuleNoticeAsync` count that
  recipient as not delivered and `SendDeviceActionUserNotificationAsync` return false; both now
  report the send. No caller can now report an unsent mail as sent.
- `AuthorizationRecheck.Report` (`Services/AuthorizationRecheck.cs` 202-211) swallows only what the
  log delegate throws. The guarded calls in the page (671, 706, 726, 737, 755, 766, 999, 1047, 1081)
  hide a failing logger and nothing else; an audit write or an alert that fails is absorbed exactly
  as it was before the range.

Tests:

- Each of the five tests of a new answer fails on the base by my reading. The two "as before" tests
  pass on both sides, which is their purpose.
- `CloudPasswordResetMailAcceptanceTests`: the accepted case fails if either the guard at 1574 or
  the move of the log out of the `try` (913-915) is reverted; the refused case pins `false`.
- The stand-in listens on `IPAddress.Loopback` with an ephemeral port, and the service under test is
  given `127.0.0.1` and that port, so nothing but the local machine can be bound or reached. The
  page-run tests use a substitute `EmailService`; the three members the page calls are all virtual
  and intercepted, so no SMTP connection is opened there.

Text:

- README 994-1007 and `docs/CloudPasswordReset.md` 219-227 match the code sentence by sentence,
  except the "handed to the mail with no answer" sentence (finding 1) and the audit paragraph
  (finding 5).
- The page's own note (line 34) is unchanged and still true; the range adds no control and no
  setting.
- Module version is 1.2.17 in `Modules/ModuleCatalog.cs` and in both version pins. The base app
  version is not bumped inside the range for the shared `EmailService` change; the next commit on
  master (4c664ed0, outside the range) does it.

## Process note

While reading the diff I wrote one scratch file, `qjj-docs.diff`, into the scratchpad's `codex`
folder, outside the repository, and deleted it again once read. That was a write beyond the one
permitted. The repository was not touched.

---

## Narrow write pass

REVIEW - narrow second pass (misreported success / half-written state)
Range 7c08fa68ce67a468e1b19d580fa046c67618e05b .. dd52d2894051815802b4669c032e347814a2d3d4

CAPABILITY PROOF
(1) AGENTS.md at the head: first heading is "# Agent Guidance".
(2) git rev-parse dd52d289 prints dd52d2894051815802b4669c032e347814a2d3d4.

VERDICT
The page's own change is sound: I found no path in Components/Pages/CloudPasswordReset.razor on which a changed
password is reported not attempted, a shown or accepted password is reported discarded, or a row or alert is doubled.
One MEDIUM finding stands in the mail service, on a path the range did not write but now classifies and documents as
closed. Two LOW findings follow. Nothing CRITICAL or HIGH.

Line numbers are at the head. The working tree differs from the head only in ExchangeAdminWeb.csproj, so the files
were read from it.

------------------------------------------------------------------------------------------------------------------
FINDING 1 - MEDIUM - A password mail whose acceptance reply was lost is reported as a definite delivery failure and
"discarded ... Run the reset again"; the new "not confirmed" answer cannot be reached for it
------------------------------------------------------------------------------------------------------------------
Why MEDIUM: the record and the administrators are told a credential was discarded and that nobody knows it, when the
owner may hold it; the range's own rule is that an outcome that is not known is never filed failed. Not HIGH: the
password reaches only its intended owner, the advised action (run it again) retires the first password, and the
trigger is uncommon. This path predates the range. What the range adds is the three-way answer this path now falls
on the wrong side of, and README and docs text that says the case is handled.

Evidence.
Services/EmailService.cs 897-911 - every throw of the send, whatever it means, becomes false:
    try
    {
        ...
        await SendEmailOrThrowAsync(ownerEmail, subject, body);
    }
    catch (Exception ex)
    {
        ...
        _logger.LogError("Failed to send the cloud password reset mail for {TargetUpn}: {Message}", targetUpn, ex.Message);
        return false;
    }
Services/EmailService.cs 1549 - the one call that both transmits the message and waits for the server's answer:
    await client.SendAsync(message);
Components/Pages/CloudPasswordReset.razor 697-711 - false is answered as a certain non-delivery:
    if (!sent)
    {
        ...
        stage = PasswordStage.Changed;
        resultSuccess = false;
        resultMessage = $"The password for {upn} was changed but could not be delivered. It has been discarded. Run the reset again.";

        AuthorizationRecheck.Report(() => Logger.LogCritical(
            "Cloud password for {Upn} was changed but NOT delivered; the password is discarded and nobody knows it", upn));

        AuditReset(actor, actorAddress, upn, ticket, "CloudPasswordReset_DeliveryFailed", success: false,
            delivery: "SendFailed", refusal: CloudPasswordResetRefusal.None, servicedNote: servicedNote);
        await NotifyAdminsAsync(actor, actorAddress, upn, ticket, success: false, delivery: "SendFailed");
Components/Pages/CloudPasswordReset.razor 732-747 - the "not confirmed" answer exists only for a THROW of
SendCloudPasswordResetAsync. With the real service that happens only when BuildCloudPasswordResetBody throws (before
any send) or when the unguarded _logger.LogError at line 909 throws. No answer from the mail server never arrives
there.

Triggering condition. The mail server (or a relay or content filter in front of it) receives the whole message
through the terminating "." and queues it, and the connection drops, or the reply is not read within the client's
time-out, before the "250" reaches the application. client.SendAsync throws; no cancellation token is involved. This
is SMTP's known lost-reply case and the mail-side twin of the Graph case the module already treats as unknown
(CloudPasswordResetService.cs 1012-1031 and 1052-1061). Assumption, not verified: that MailKit surfaces this as an
exception other than a server status refusal - its source is outside the repository. The protocol fact does not
depend on the library.

Predicted failure. Page: "was changed but could not be delivered. It has been discarded. Run the reset again."
Audit: CloudPasswordReset_DeliveryFailed, result Failed, passwordDelivery SendFailed. Administrators' mail: FAILED.
Log at Critical: "discarded and nobody knows it". Meanwhile the owner's mailbox may hold a working password for what
is normally an administrator account. An operator who follows the instruction resets an account whose owner may
already have signed in with the first password; one who does not leaves a record saying nobody knows a credential
that somebody holds.

Help and README that the code does not do (text this range added):
README.md 995-997: "A mail the mail server accepted is reported sent whatever fails after the acceptance (a closing
  connection, a log line)." Not when the connection closes before the acceptance reply is read.
README.md 1002-1006: "Handed to the mail with no answer: the password "was changed, but whether it was delivered
  could not be confirmed ..." - audited `CloudPasswordReset_Execute`, filed Undetermined, `passwordDelivery:
  Unconfirmed`, alert NOT CONFIRMED." A mail server that gives no answer produces SendFailed / FAILED instead.
docs/CloudPasswordReset.md 222-225: "In the mail step, with no answer from the mail service: ... not confirmed".
  True only of the EmailService method throwing; an administrator will read it as the mail server.

Tests. ExchangeAdminWeb.Tests/CloudPasswordResetUnexpectedFailureTests.cs 201-202 reaches the Unconfirmed answer by
making a substitute throw:
    run.Email.SendCloudPasswordResetAsync(...).Returns<Task<bool>>(_ => throw new InvalidOperationException("The mail step failed."));
The real service does not throw for the event the test is named after ("where it cannot be told whether the mail was
accepted"), so the test passes while the real case is filed SendFailed. CloudPasswordResetMailAcceptanceTests has an
accepting stand-in and one that refuses the recipient, and none that takes the message and then goes silent.

Better approach. Let the mail service answer three ways instead of two. Not sent: a failure to connect or
authenticate, and a status refusal from the server. Not known: any other failure of the send once the message
transfer has begun - let it leave SendCloudPasswordResetAsync (or return a third value) so the page's InTheMail case
answers it as Unconfirmed / Undetermined / NOT CONFIRMED. Sent: as now. Add a loopback case in which the stand-in
reads the message through "." and closes without replying, asserting the unconfirmed answer end to end. Until then,
correct the three sentences above.

------------------------------------------------------------------------------------------------------------------
FINDING 2 - LOW - The administrators' mail for the two new outcomes never says the password WAS changed
------------------------------------------------------------------------------------------------------------------
Why LOW: nothing false is stated and the Delivery row carries the word; the existing SendFailed and RevealRefused
alerts have the same shape. It is the mail an administrator acts on, and its headline reads as "the reset did not
happen" or "may not have happened".

Evidence. Components/Pages/CloudPasswordReset.razor 745-746 and 762:
    await NotifyAdminsAsync(actor, actorAddress, upn, ticket, success: false, delivery: "Unconfirmed",
        outcomeUnknown: true);
    await NotifyAdminsAsync(actor, actorAddress, upn, ticket, success: false, delivery: "Discarded");
Neither passes `result`, the parameter that becomes the mail's "Result" row (lines 1035-1037). The audit rows of the
same two cases do carry the sentence, in errorDetail (lines 743 and 761).

Condition and failure. Every Unconfirmed alert has the same subject as the Graph-indeterminate alert, "[Admin] Cloud
password reset - NOT CONFIRMED - Ticket #...". One means the password may not have changed; the other means it
certainly changed and only the delivery is unknown. They differ by one word in the Delivery row (Unconfirmed against
Indeterminate) and by the absence of "Refused because". The Discarded alert reads FAILED for a reset whose password
write succeeded.

Better approach. Pass the sentence already written for the audit row as `result:` in both calls, so the mail says
in words that the password was changed and what is not known or was discarded.

------------------------------------------------------------------------------------------------------------------
FINDING 3 - LOW - One log line in the mail service still decides the answer
------------------------------------------------------------------------------------------------------------------
Why LOW: the error is in the safe direction, and needs a logging provider that throws.

Evidence. Services/EmailService.cs 909, inside the catch, unguarded while the lines after an accepted send were
wrapped:
    _logger.LogError("Failed to send the cloud password reset mail for {TargetUpn}: {Message}", targetUpn, ex.Message);
    return false;

Condition and failure. The server refuses the mail outright (a 550, a refused connection) and the logging provider
throws on that line. The method throws instead of returning false; the page's InTheMail case files
CloudPasswordReset_Execute, Undetermined, Unconfirmed, with "handed to the mail; whether the mail server accepted it
could not be confirmed", and sends NOT CONFIRMED - for a mail the server is known to have refused. The operator is
sent to ask the owner about a mail that never left.

Better approach. Wrap that line in AuthorizationRecheck.Report like its neighbours, so a known refusal stays
SendFailed.

------------------------------------------------------------------------------------------------------------------
CHECKED AND FOUND SOUND
------------------------------------------------------------------------------------------------------------------
Changed password reported not attempted. Between a successful write and `stage = PasswordStage.Changed` (razor
615-657) the only statements are property reads and comparisons; `authority.ServicedNote` is an auto-property
(AuthorizationRecheck.cs 853). ResetPasswordAsync can throw only before the request is issued (the client build, the
request preparation); everything after the send is inside its try or guarded by Report. So NotChanged in the catch
means nothing of the password was sent.

Write whose reply was lost. It comes back as WriteIndeterminate, is answered inside the try and returns; its row
(Indeterminate, Undetermined) and NOT CONFIRMED alert are written once and no NotAttempted row follows.

Stage around the reveal. `revealedPassword` is assigned at 682 and the stage at 683 with nothing between them that
can throw or render; the password is on the page only when the stage is Delivered, and null in every Changed and
InTheMail answer, so "discarded" is true wherever it is said by the page itself.

Stage around the send. InTheMail is set immediately before the call and Delivered only after a true. False is
returned for the user-notification switch (ruled out before the write at 568) and for a throw of the send - see
Finding 1 for the one case where false is not certain.

After the acceptance. The disconnect is caught, both log lines after it are guarded, and in
SendCloudPasswordResetAsync nothing but the send is in the try. Residual, not a finding: `using var client`
(EmailService.cs 1540) is disposed outside any guard, so a throw from Dispose after acceptance would return false. I
believe MailKit's Dispose does no I/O once DisconnectAsync has run; not verified, the package is outside the
repository.

Rows and alerts, counted per path. Mail accepted: one Execute/Sent row, one success alert. Mail returns false: one
DeliveryFailed/SendFailed row, one FAILED. Mail step throws: one Execute/Undetermined/Unconfirmed row, one NOT
CONFIRMED. Shown: one Revealed row, one success alert, also when the REVEALED log line throws and the catch gets
there first. Changed, then a throw before delivery: one DeliveryFailed/Discarded row, one FAILED. Before any write:
one Execute/NotAttempted row and no alert, as before. The employee-ID save adds its own row at the save and its own
alert once, in the finally, after the reset's alert, on every one of these paths. AuditReset and NotifyAdminsAsync
swallow their own failures, which is why the blocks that return after writing a row cannot fall into the catch and
write a second.

DeliveredAsync's flags. Each is set before its call, so a call that failed is not repeated: nothing is sent twice.
The Delivered case of the catch is in practice reached only from the reveal path's unguarded log line.

Employee-ID save. A throw after the save and before the password write is answered NotAttempted with the save's
sentence appended and the save's alert sent; the stage speaks of the password alone and is right.

Filing Unconfirmed under CloudPasswordReset_Execute as Undetermined. It matches the module's other unknown outcome
(Indeterminate, same action, same filing, same alert status) and README and docs describe it as coded. A search of
CloudPasswordReset_DeliveryFailed alone will not find these rows; that is documented, not hidden.

The password. No new path carries it: the catch logs the exception's type name only once a password exists, the new
errorDetail texts are constants, the alerts' details hold no password, and the full exception and ex.Message are
used only at NotChanged, where no throw can carry it.

Other callers of SendEmailOrThrowAsync. SendModuleNoticeAsync, SendDeviceActionUserNotificationAsync and
SendEmailAsync change in one respect: a logging provider that throws after an accepted mail no longer makes them
count or report that mail as failed. No failure of the send itself is hidden; client.SendAsync is unguarded.

Tests. Each new page test fails without its fix: the three post-write cases would read "The reset failed" /
NotAttempted, and the accepted-mail case would let the exception out of the handler. The mail-acceptance test fails
if either guarded line goes back inside the try. The two "as before" cases pin unchanged behaviour by design. The
loopback stand-in binds IPAddress.Loopback on an ephemeral port, the service is pointed at the same literal address
with TLS off and no administrator address, and the stand-in only answers the one socket it accepted: nothing can
leave the machine.

README and docs. Apart from the sentences quoted in Finding 1, what they say of the four stages, the two new
passwordDelivery values, the alerts and the log levels agrees with the code.

NOT RUN
No build and no test was run, by instruction. MailKit's internals were not read.

PROCESS NOTE
One deviation from the read-only instruction, mine: a shell redirect wrote a copy of the README and docs diff to
C:\Users\mcoelho\AppData\Local\Temp\2\qjj-docs.diff, outside the repository. I deleted that file at once without
reading it and confirmed it is gone. Nothing in the repository was created, modified, staged or checked out.
