# Time-zone handling: the copies as they stand

Surveyed at `a6c7a6f3` for plan row 3.12 (`docs/SharedPiecesAndSlop-Plan.md`), ledger row B12. One row per place that
resolves a zone or converts a time and formats it for a person to read. Line numbers are those of `a6c7a6f3`. Not
covered, because no zone is chosen and nothing is shown to a person as a clock time: the round-trip (`"O"`) stamps
written to logs, audit rows and the databases; file-name stamps (`yyyyMMdd_HHmmss`); values sent to Exchange or Graph.

## 1. Already shared

- `OutOfOfficeRequest.ShowReported(time, zone)` (`Models/LookupModels.cs:373`, `:387`): a UTC instant converted into the
  zone and written `yyyy-MM-dd HH:mm (zone id, UTC offset)` with the invariant culture; a time that is not UTC written
  as read with `(time zone not reported)`. Callers: Out of Office (`OutOfOffice.razor:237`, browser zone, UTC until one
  is known - but a schedule is refused meanwhile), Recipient Lookup (`RecipientLookup.razor:262`, browser zone or UTC),
  Migration (`Migration.razor:1236`, `:4387`, always UTC). The zone handed in differs by page; the conversion and the
  format are one piece.
- `OutOfOfficeRequest.ToUtc`, `NoInstantReason`, `ZoneName`, `OffsetAt` (`Models/LookupModels.cs:310-350`): the typed
  wall-clock time to an instant, used by Out of Office and its notification (`EmailService.cs:581`).

## 2. Resolving a zone

| # | Where | Zone source | When it cannot be resolved | Marked |
|---|---|---|---|---|
| Z1 | `OutOfOffice.ReadScheduleZoneAsync` (`OutOfOffice.razor:273-315`) | browser, `getBrowserTimeZone` then `TimeZoneInfo.FindSystemTimeZoneById` | The schedule is refused. Two messages: "browser did not say" (call failed or blank) and a second naming the id and the server's ICU data. Three log lines, each naming Out of Office. On success also re-bases the start and end defaults to "now" in that zone. | differs from Z2 |
| Z2 | `RecipientLookup.ReadBrowserZoneAsync` (`RecipientLookup.razor:228-255`) | browser, same two calls | Nothing is refused and nothing is shown: the zone stays unknown and times show in UTC, labelled UTC. Three log lines, each naming Recipient Lookup. | differs from Z1 |
| Z3 | Migration schedule (`Migration.razor:3259-3270`) | none resolved: the typed wall-clock time is read in the server's zone (`DateTimeKind.Local` then `ToUniversalTime`) | n/a; the resolved UTC is shown before the operator commits (`:3277`) | differs from Z1, Z2 |
| Z4 | `ConferenceRoomService` `:610`, `:1087` | an id the operator picked from `TimezonePicker` (the server's own zone list) | `TimeZoneNotFoundException` becomes a validation refusal of that room | differs: validates a stored id, converts nothing |

**Z1 and Z2 share the two calls and nothing else.** What the administrator sees differs. Z1, zone unresolved: "a
schedule cannot be set here" and the Scheduled write is refused. Z2, zone unresolved: no message; times in UTC. Putting
Z1 on Z2's rule would let a schedule be typed with no zone known; putting Z2 on Z1's would show a refusal on a read-only
page that shows none today. A shared reader would have to hand back which of three failures happened so each page could
keep its own messages, log lines and outcome - a new result type whose only purpose is to carry the difference. Not
moved. Which failure rule every page should have is the audit's B12 question and the owner's to answer.

## 3. A stored time shown on the server's clock

Every row below calls `ToLocalTime()` (the server's zone; a `DateTime` of kind Unspecified is taken as UTC, one of kind
Local is left as it is) and formats with the current culture. There is no zone lookup and so no "zone not found" case.
What differs is the input type, the format, and what is shown when there is no time.

| # | Where | Input | Format | No time | Marked |
|---|---|---|---|---|---|
| L1 | `AdminBulkJobs.LocalTime` (`AdminBulkJobs.razor:519`; 4 call sites) | `DateTime?` | `yyyy-MM-dd HH:mm` | `""` | group A |
| L2 | `ConferenceRooms.LocalTime` (`ConferenceRooms.razor:915`; 5 call sites) | `DateTime?` | `yyyy-MM-dd HH:mm` | `""` | identical to group A (same text as L1) |
| L3 | `BitLockerRecovery.razor:177` (table), `:486`, `:489` (CSV) | `DateTime?` | `yyyy-MM-dd HH:mm` | `""` | identical to group A |
| L4 | `MessageTraceReports.razor:78` | `DateTime` (never absent) | `yyyy-MM-dd HH:mm` | n/a | identical to group A for every input it can pass |
| L5 | `AdminEventLog.RotationFailureText` (`AdminEventLog.razor:490`) | `DateTime` (never absent), in an interpolated string | `yyyy-MM-dd HH:mm` | n/a | identical to group A for every input it can pass (an interpolation hole formats with the current culture, as `ToString(format)` does) |
| L6 | `AdminSettings.VerifiedAt` `:1196`, `ModuleConfig.GroupVerifiedAt` `:2572`, `ModuleConfig.ConfigVerifiedAt` `:2972`; the three `report.Summary(...)` calls `AdminSettings.razor:1309`, `ModuleConfig.razor:2727`, `:3080` | `DateTimeOffset` (`VerifyReport.At`) | `yyyy-MM-dd HH:mm` | `""` when there is no report | differs from A: input is a `DateTimeOffset`. Same text, but each call would need a conversion written at it or the helper a second overload. These are the verify-metadata copies of plan row 3.15. |
| L7 | `AdminSettings.LocalTime(string)` `:1229`, `ModuleConfig.GroupVerifyLocalTime` `:2629` | a stored round-trip string, parsed | `yyyy-MM-dd HH:mm` | the string as stored when it does not parse | differs from A: parses text, and falls back to the text. The two are identical to each other; also verify metadata (3.15). |
| L8 | `DefenderEndpointDevices.FormatTime` `:1266`; `IntuneDevices.razor:201`, `:499`, `:500`; `RiskyUsers.razor:266`, `:414` | `DateTimeOffset?` | `yyyy-MM-dd HH:mm` | `-` | differs from A: a dash, not blank, and a `DateTimeOffset`. Identical to each other. |
| L9 | `Comms10k.JobTime` `:1215` | `DateTime?` | `yyyy-MM-dd HH:mm:ss` | `""` | differs from A: seconds shown |
| L10 | `TrueLastLogon.Local` `:547` | `DateTime` | `yyyy-MM-dd HH:mm:ss` | "No sign-in reported" (its caller) | differs from A and L9: seconds; own absent text |
| L11 | `AdminEventLog.FormatTimestamp` `:1346` | a stored string, parsed with the current culture | `yyyy-MM-dd HH:mm:ss` | the string as stored | differs: parses, seconds |
| L12 | `ServiceHealth.razor:34`, `ServiceHealth.Stamp` `:422`; `AccountLockoutRemediation.razor:94` | `DateTime`, `DateTimeOffset?`, a nullable time | `g` (the culture's short date and time) | n/a, "Unknown", `""` | differs: culture format |
| L13 | `BitLockerRecovery.razor:204`, `MessageTraceReports.razor:88`, `M365GroupManagement.FormatDate` `:942` | `DateTime`, `DateTime`, parsed string | `yyyy-MM-dd` (date only) | n/a, `-`, the string | differs: date only |

Shown without any conversion (as held, no zone named), listed so nobody takes them for copies of the above:
`RiskyUsers.razor:108` (`DateTimeOffset?`, as held, "unknown"), `MessageTrace.razor:104`, `:195`, `:527`, `:568`, and
`CertificatePicker.razor:36`. Shown in UTC and labelled UTC: `Migration.razor:3277`, `:3629`,
`MigrationService.cs:1472`, `MigrationReportExportProcessor.cs:73`, the notification mails in `EmailService.cs` (`:132`,
`:225`, `:588`, `:1078`), `DefenderEndpointDevices.FormatUtc` `:1277`. `EmailService.cs:903` and `:935` put the server's
`DateTime.Now` in a mail with no zone named.

## 4. What moves

Group A: L1 to L5, onto one helper that returns the blank for no time and otherwise the server-clock time to the minute.
The displayed string is the same for every input each can pass: same zone source (the server's), no fallback to differ,
same format, same blank.

What stays, and what an administrator would see change if it were moved onto group A's helper:

- L8: a device or user with no time shows `-` today and would show nothing.
- L9, L10, L11: the seconds would go (`2026-11-12 09:30:15` would read `2026-11-12 09:30`).
- L12: `11/12/2026 9:30 AM` (or the server culture's form) would read `2026-11-12 09:30`.
- L13: a date would gain a time.
- L6, L7: nothing would change on screen; they stay because the input is not a `DateTime?` and they belong to the
  verify-metadata row.
- Z1 to Z4: section 2.
