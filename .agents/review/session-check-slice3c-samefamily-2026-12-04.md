# Session check on action, slice 3c (an export's audit line is written when the file is sent), merge 2250f6e4 - same-family review, verbatim

Reviewer: a fresh Claude agent on Fable 5.2 (the author was Opus 5.5), read-only, blind; base 00cd7d4d .. head 2250f6e4; 2026-12-04; one general pass. SAME-FAMILY: the Codex harness could not run (its settings file is damaged, `.agents/state.md` Blockers). Prompt: the session scratchpad's `codex\sc3c-prompt.txt`. Triage: `.agents/review/reviewer-comparison.md`.

---

REVIEW - session check slice 3c (export audit line written when the file is sent)
Range: 00cd7d4d7bf3ed38e04b15c023a04a912a5df580 .. 2250f6e44bda1d7f8db10ec4f00c1cbf1c4c3ba3

CAPABILITY PROOF
(1) AGENTS.md at the head: first heading is "# Agent Guidance".
(2) `git rev-parse 2250f6e4` prints 2250f6e44bda1d7f8db10ec4f00c1cbf1c4c3ba3.

VERDICT
No CRITICAL, HIGH or MEDIUM finding. Four LOW findings: one README sentence that is untrue for three of the nine
exports, one lost test guard, the tripwire's blind spots, and a page notice that outlives what it was about.
The helper's "sent or not" judgement, the line's content on all nine exports, the ordering of sent-then-failed, and
the four operator outcomes read as sound.

How this was done, and its limits: read-only, by `git diff`/`git show` and by reading the files. Nothing was built
and no test was run, so every "would fail without its fix" statement below is by reading. The framework's own
behaviour (how the server-side script runtime issues a call, when it faults, how an answer is dispatched) is from
knowledge of ASP.NET Core, not from its source, which is outside the repository. master moved during the review
(slice 3b's repairs merged); every file quoted below is byte-identical between the range head and the working tree
except README.md, whose line numbers are given as at the head (`git show 2250f6e4:README.md`).

======================================================================================================
FINDINGS
======================================================================================================

F1. README says a call that faults as it is made "records nothing"; three exports write a failure line for it
Severity: LOW - documentation only, and it errs toward more being recorded than the text says; but this section is
what a reader of the Event Log is sent to, and the sentence is false for a third of the exports it covers.

Evidence (head):
  README.md:3319 (section "Export audit lines", 3311)
    "A call that faults as it is made records nothing. When the browser answers that its script failed, the sent line
     stands and the page reports the error as before; Defender for Endpoint Devices, the detail download and
     Downloadable Reports then also write their failure line ..."
  Components/Pages/DefenderEndpointDevices.razor:1112-1125
    "catch (Exception ex) { ... SafeAudit(() => Audit.LogModuleAction(currentUser, clientIpAddress, "ExportCsv",
     "DefenderEndpointDevices", "Device inventory", false, errorDetail: csvExportError, extra: auditDetails)); }"
  Components/Pages/MessageTrace.razor:1353-1355 (the page's own comment)
    "A script error it answers with, and a call that faults as it is made, reach the catch below and write the
     failure line."
  Components/Pages/MessageTrace.razor:1374-1378 and Components/Pages/MessageTraceReports.razor:315-323 (the catches).
  The range's own tests are named for it: ADetailDownloadWhoseCallFaultsAtOnce_LeavesOnlyTheFailureLine,
  ADownloadWhoseCallFaultsAtOnce_LeavesOnlyTheFailureLine, AHandOverThatFaultsAtOnce_LeavesOnlyTheFailureLine_AsBefore.

Trigger: on Defender, the detail download or Downloadable Reports, the circuit is gone for good when the call is
issued (JSDisconnectedException at once).
Predicted failure: the Event Log holds one ExportCsv / MessageTrace_DetailDownload / MessageTrace_ExportDownload
row filed Failed. README tells the reader that case leaves nothing, so the row is read as the other documented
failure - a file that was sent and then reported failed by the browser - when nothing was sent.
Better: "A call that faults as it is made writes no sent line. Defender for Endpoint Devices, the detail download
and Downloadable Reports still write their failure line for it, as before, so that export has one line - failed."

------------------------------------------------------------------------------------------------------
F2. The replaced time-out test no longer holds the catch filter it was written for, and nothing else does
Severity: LOW - no behaviour is wrong at the head; a guard that bit before this range no longer bites.

Evidence (head):
  Components/Pages/MessageTrace.razor:1362
    "catch (OperationCanceledException) when (activity.CancellationToken.IsCancellationRequested)"
  ExchangeAdminWeb.Tests/MessageTraceLiveDownloadCancelTests.cs:111-131
    "public async Task ABrowserCallThatTimesOut_IsASentDownloadNotConfirmed_NotTheOperatorsCancel()" with
    ".Returns(_ => new ValueTask<IJSVoidResult>(TimesOutLater()));"
  Services/FileHandOver.cs:58-61
    "catch (OperationCanceledException) { return false; }"
  At the base the same test returned `ValueTask.FromException<IJSVoidResult>(new TaskCanceledException(...))` and
  asserted a Failed row carrying "the browser call timed out": it failed when the `when` was removed.

Why it no longer bites: the helper now absorbs the later time-out, so the page's cancel catch is never reached in
that test and it passes with or without the filter - its name still says "NotTheOperatorsCancel". The fault-at-once
tests use a JSDisconnectedException, which is not a cancellation. A search of the test project finds no other case
that gives DownloadSelectedDetails a cancellation that is not the activity's own
(MessageTraceDetailDownloadCancelTests.cs:53 throws the operator's token).
Trigger: the `when` is dropped or loosened in a later edit. A cancellation the operator did not ask for - a call
cancelled as it is made, which the helper throws on (FileHandOver.cs:48-49), or one raised by the permission check -
is then filed "Cancelled by the operator" and shown as no error.
Predicted failure: the suite stays green with the second half of that earlier finding regressed.
Better: keep the old case beside the new one. By reading, the base's stub (a cancellation at once) still gives one
Failed row in its own words at the head, so it can be restored unchanged as a second test.

------------------------------------------------------------------------------------------------------
F3. The tripwire sees only the quoted literal, only in Components/Pages/*.razor, and only an audit in the same method
Severity: LOW - at the head it is complete (every caller was enumerated, below); the gaps are for code not yet
written, and one of them is opened by this range.

Evidence (head):
  ExchangeAdminWeb.Tests/FileHandOverTripwireTests.cs:56-61
    "foreach (var file in Directory.GetFiles(PagesFolder(), "*.razor")) ... if (body.Contains("\"downloadFile\"",
     StringComparison.Ordinal) && body.Contains("Audit.", StringComparison.Ordinal))"
  Services/FileHandOver.cs:31
    "public const string ScriptFunction = "downloadFile";"

Trigger, any of: a new audited export written as `await JS.InvokeVoidAsync(FileHandOver.ScriptFunction, ...)`
followed by its audit call (the public constant this range adds is the natural thing to reach for, and the body
then holds no quoted literal); the same export in a component outside Components/Pages or in a .cs file; an export
whose audit line is written by a helper method it calls.
Predicted failure: both tripwire tests pass and the export writes its line only after the browser answers - the
defect this range removes, back without a failing test.
Better: also fail on `FileHandOver.ScriptFunction` (or any call of the function) anywhere but FileHandOver.cs, with
the unaudited exports and the samples allow-listed by name as Migration's three are; scan Components/** and *.cs; or
make the constant internal to the helper so SendAsync is the only way to name the function.

Smaller, same test: the method splitter (line 36) starts a member only on a four-space line with an access modifier
and a word directly before the first "(" - `MaySearchAsync` returning a tuple is not seen as a member, for one. That
only merges text into the previous member, so it can raise a false alarm under the wrong name but cannot hide a
bypass.

------------------------------------------------------------------------------------------------------
F4. "Sent, not confirmed" stays on four pages after what it was about has gone
Severity: LOW - the audit log is right; only the page can mislead, and mildly.

Evidence (head):
  Components/Pages/BitLockerRecovery.razor:141-144 (the notice, drawn above the results card), 512
    "exportNotConfirmed = false;" and 548 "exportNotConfirmed = !answered;" - the only two writes.
  Components/Pages/BitLockerRecovery.razor:308-318 - SearchAsync resets isSearching, errorMessage, revealed, results,
    warnings, truncated and searched, and not this flag.
  The same on BlockedSenders.razor (277, 301), DhcpAuthorization.razor (212, 255) and NamedLocations.razor (687,
  729): cleared only by the next export click. The other four pages clear theirs when the data changes
  (DefenderEndpointDevices.razor LoadAsync; MessageTrace.razor RunTrace and the selection handlers;
  MessageTraceReports.razor Refresh; Comms10k.razor on a new file, a validation and a submitted replace).

Trigger: on BitLocker Recovery, an export whose answer is lost (a short connection drop as the file is sent), then
a new search under another ticket inside or after the minute.
Predicted failure: "The file was sent to the browser, but its arrival was not confirmed." is drawn above the new
search's keys, for which no file was sent; when the first export's minute ends after the new search has landed,
the sentence appears at that moment. It stays until Download CSV is pressed again.
Better: clear the flag where each page replaces its list (SearchAsync, LoadBlockedSenders, LoadServers,
LoadLocations), as the other four pages do.

======================================================================================================
CHECKED AND FOUND SOUND
======================================================================================================

The helper (Services/FileHandOver.cs:40-66)
- How it tells "faulted at once" from "sent": line 48, `answer.IsCompleted && !answer.IsCompletedSuccessfully`, read
  straight after the call is issued. The script extension method is async, so a fault raised while issuing (circuit
  gone for good, static rendering, argument serialisation) comes back as an already-completed task and is thrown on
  at line 49 before `recordSent()` at 51: no sent line. The server-side runtime raises nothing after it has handed
  the message to the connection, so a fault at once means nothing was sent.
- Sent misjudged as faulted: needs the browser's answer, or the one-minute time-out, to land between lines 45 and
  48. An answer is dispatched on the circuit's dispatcher, and all nine handlers are on it at that point (none uses
  ConfigureAwait(false) or Task.Run), so it cannot.
- Not sent misjudged as sent: only a call issued while the tab's connection is down, which raises no fault and is
  never answered - the case the owner accepted. A call that completes successfully at once (test stand-ins only) is
  recorded and returns true.
- An exception between issuing and the line: nothing between 45 and 51 can throw.
- The callback throwing: eight of the nine callbacks cannot (SafeAudit, or their own try/catch). Message Trace's
  (MessageTrace.razor:1356-1357) is bare, so a throwing audit would leave a sent file with a failure line - but the
  same call was bare after the await at the base and ended in the same catch, so this is not added or made worse.
  The helper would then leave `answer` unobserved; wrapping line 51 in the helper would close it for every caller.
- Cancellation: the only cancellation `answer` can carry is the runtime's own time-out; the helper takes no token.
  The operator's cancel on Message Trace is checked in the loop before the file is built, with no await between the
  last check and the send, so it cannot be swallowed and filed as sent. A cancel or navigation during the wait
  happens after the file was sent, and the sent line is true.
- Exactly one call of the callback per SendAsync; no retry anywhere.

The line on each export - action, category, target, result, ticket, actor, address and extra are what the base wrote
- BitLocker ("ExportRecoveryKeysCsv", "{rows.Count} keys", ticket), Blocked Senders, DHCP, Named Locations
  ("ExportCsv", "{rows.Count} rows"), Comms-10k ("Comms10k_Export" / group name; "Comms10k_ExportRejected" /
  "{n} address(es)"), Defender ("ExportCsv", "{rows.Count} rows", FilterAuditDetails(filterAudit, selectedCount)),
  detail download (target, ticket), Downloadable Reports (the click's actor and address, "job {id}", ticket).
- Every count and field is a local taken before the first await; the callback now runs with no await between the
  file being built and the line, so the rows in the file and the rows in the line cannot differ. BitLocker's
  `results` is replaced, not cleared in place, so its snapshot holds.
- Not sent, no line: empty list, busy guard, the Message Trace permission refusal, the live-download ceiling,
  Downloadable Reports' refused check, later refusal (`refusals != seen`) and failed read all return or branch
  before SendAsync; Reports' `recorded` flag writes its miss line only when no sent line was written.
- Twice or once-for-two: Reports cannot write both a sent line and its straight-line line (`if (!recorded)`).
  BitLocker and Blocked Senders have no busy guard and DHCP and Named Locations rely on the disabled button, so a
  double click sends two files and writes two lines, one per file - as at the base.

Sent-then-failed on the three pages
- The sent line is written synchronously inside SendAsync; the failure line in the page's catch after the throw;
  the log writer is synchronous under one lock. The order cannot invert, and the failure line is written exactly as
  before (Defender's SelectedDevices, the detail download's and Reports' ex.Message).

What the operator is told
- Answered: as before. Not answered: the notice, no error, no failure line, handler ends normally. Fault at once
  and script error: the notice flag stays false and the error reaches the page as before (unhandled on BitLocker,
  Blocked Senders, DHCP and Named Locations; beside the button on Comms-10k; the safe sentence on Defender; the
  message on the detail download and Reports). "Sent, not confirmed" cannot show for a script error or a refusal.
- Nothing is left behind: every busy flag is lowered in a finally, the activity is completed or disposed, and the
  encoded file is a local. Completing the activity as a success misleads nothing: ActivityProgressService.Finish
  discards both arguments (Services/Progress/ActivityProgress.cs:301-313).
- A browser answer held or dropped by the access gate (ended tab, blocked tab, a check that outlasts the minute)
  ends as not answered; a late answer is ignored by the runtime.

Tripwire, at the head
- Every direct caller of the function was read: AdminEventLog.DownloadCsv, CalendarPermissions and
  MailboxPermissions DownloadCsvReport and DownloadSampleCsv, MessageTrace.ExportCsv, Comms10k and ConferenceRooms
  samples write no export line (ExportCsv's only audit is the refusal inside MaySearchAsync). The remaining three
  are Migration's DownloadReportExportAsync, DownloadCsvAsync and ExportOpenReportAsync - exactly the exception
  list. Migration.razor is not in the range. No other download mechanism exists in Components, Services or
  Authorization.

Tests
- Per-page and helper tests hold the stand-in's answer until the audit row exists (bounded at five seconds) and
  assert it did: without the fix they fail on that assertion, and the never-answered cases fail on the throw.
- The two Defender counts (2 while in flight; 1 + ownerLines after) and the 3 -> 4 in DefenderFilterAuditTests
  follow from the line being written before the answer and from sent-then-failed; they also assert the failure
  row's content. The eight progress-registry pins and five wiring pins swap one fragment for the other and still
  require the Complete below the transfer; only their prose still names JS.InvokeVoidAsync.
- Module versions: seven modules bumped for eight pages (the two Message Analysis pages share one). The base app
  version for the new shared file was bumped in the next commit on master (8959cf2a), outside the range.

README and page text, other than F1
- The eight per-module sentences, the Comms-10k "same place" sentence, the Defender failure-line clause, the
  session section's exception and the rest of "Export audit lines" match the code; the quoted sentence equals
  FileHandOver.NotConfirmed. No in-app help states when an export line is written, so none was left behind.
