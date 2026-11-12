# Bulk upload limits and CSV reading: the paths as they stand

Surveyed at `e359aa12` for plan row 3.10 (`docs/SharedPiecesAndSlop-Plan.md`), ledger row B10. One row per bulk path.
Line numbers are those of `e359aa12`.

What is shared already:

- **`BulkCsvRowLimit`** (`Services/BulkCsvRowLimit.cs`): the 200-row cap as three questions and one answer -
  `ShouldStopReading(n)` (`n > 200`), `Exceeds(n)` (`n > 200`), `Rejected(n)` (a `BulkOperationResult` with
  `TotalRows = FailedCount = n` and the one error "CSV exceeds 200 row limit. Please split into smaller files."). It
  holds no reading code: each caller writes its own reader and its own loop around the three calls.
- **`BulkIdentityList`** (`Services/BulkIdentityList.cs`): the pasted-list parser of Group Management and Self-Service
  Groups (five files). Not a CSV upload; in the last table.
- **`CsvExport`**: writing a CSV for download. Not reading; out of this row.

There is no shared CSV reader.

## 1. CSV uploads

| Path | File size cap, where, message | Reader setup | Header rule | Row cap, where checked | Trimming, blank and duplicate rows | Result | Mark |
|---|---|---|---|---|---|---|---|
| **Mailbox Permissions** - `MailboxPermissions.razor` :695, `MailboxPermissionService.ProcessMailboxPermissionsCsvAsync` :252 | 10 MB at `OpenReadStream`; an oversized file is the stream's `IOException`, shown as its own message through the page's `catch` (`PermissionResult.Fail(ex.Message)`) | `CsvConfiguration(InvariantCulture)` with `HeaderValidated = null`, `MissingFieldFound = null`; `StreamReader(csvStream, Encoding.UTF8)`; `CsvReader`; both in `using` for the whole method | header row required; columns bound by name to `MailboxPermissionCsvRow` (`Target`, `User`, `FullAccess`, `SendAs`, `AutoMapping`); a missing column reads as null/empty | 200 (`BulkCsvRowLimit`). Read loop `GetRecordsAsync<T>`, add, stop when `ShouldStopReading(count)`; then `Exceeds(count)` returns `Rejected(count)` - **before any row is processed** and before any audit row. A 201-row and a 5,000-row file both report 201 | none in the reader (CsvHelper defaults: quoted fields honoured, blank lines skipped); a row with a blank `Target` is refused per row later; duplicates are processed as rows | `BulkOperationResult` (`TotalRows`, `SuccessCount`, `FailedCount`, `Errors`, `Entries`; `Summary` "Processed N rows: S succeeded, F failed") | **group P** (capped permission CSV) |
| **Calendar Permissions** - `CalendarPermissions.razor` :651, `CalendarPermissionService.ProcessCalendarPermissionsCsvAsync` :310 | 10 MB, same place, same message path | the same statements | header row required; bound by name to `CalendarPermissionCsvRow` (`Target`, `User`, `AccessRight`) | the same statements, same cap, same check point, same message | the same | `BulkOperationResult` | **identical to group P** - the reader setup, the loop and the cap check are the same statements, differing only in the row type |
| **Migration eligibility** - `Migration.razor` :2190, `MigrationService.CheckBulkMigrationEligibilityAsync` :630 | **5 MB** at `OpenReadStream`, then copied whole into a `MemoryStream` | the same configuration, `StreamReader(..., Encoding.UTF8)`, `CsvReader` | header row required; bound by name to `MigrationCsvRow` (`EmailAddress`, required) | **none**: every row is read and checked | CsvHelper defaults; no duplicate handling | `MigrationBatchResult` (eligible / ineligible / undetermined counts) | **differs from group P: no row cap** (and another size cap, another result type). Through a capped reader a file of more than 200 rows, accepted today, would be refused |
| **Licensing Updates** - `LicensingUpdates.razor` :325, `LicensingUpdatesService.ParseCsvAsync` :484 | 10 MB at `OpenReadStream`; message through the page's `catch` | `CsvConfiguration(InvariantCulture)` with **`HasHeaderRecord = false`**, `HeaderValidated = null`, `MissingFieldFound = null`, **`BadDataFound = null`**; `StreamReader(csvStream)` (**no encoding named**: UTF-8 with byte-order-mark detection) | **no header required**: first column of every row; the first non-blank row is dropped when it equals one of nine header words (`user`, `name`, `email`, `sam`, `upn`, `identity`, `userprincipalname`, `samaccountname`, `mail`), ignoring case | **none** | first column trimmed; blank first column skipped; no duplicate handling; malformed quoting tolerated | `List<string>`; an empty list is refused "CSV contains no valid user rows." | **differs: header rule, bad-data rule, encoding, no cap, by-index reading** |
| **Conference Rooms, Room Finder** - `ConferenceRooms.razor` :1216, `ConferenceRoomService.ParseFinderCsvAsync` :1377 (reader from `OpenCsv` :1361) | **16 MB** at `OpenReadStream` | the same configuration as group P; `StreamReader(stream)` (**no encoding named**) | header row required and read explicitly (`ReadAsync`, `ReadHeader`); the identity is the first non-blank of `PrimarySmtpAddress`, `Identity`, `EmailAddress`, `Mail`, `Email`; other columns by name | **none** | every field trimmed; a row with no identity is **kept as a skipped result** with a reason and the columns found; `Capacity` defaults to 1 | `List<FinderCsvParseResult>`, one per data row, numbered | **differs: no cap, field-by-field reading, skipped rows reported, encoding** |
| **Conference Rooms, Room Type** - `ConferenceRooms.razor` :1592, `ConferenceRoomService.ParseTypeCsvAsync` :1429 (same `OpenCsv`) | 16 MB | as Room Finder | as Room Finder, plus `RemoveExistingPermissions` validated as True/False | **none** | as Room Finder; an invalid `RemoveExistingPermissions` is a skipped result "Invalid value '...' for RemoveExistingPermissions. Use True or False." | `List<TypeCsvParseResult>` | **differs: as Room Finder.** The two Conference Rooms parsers already share their one reader (`OpenCsv`) and identity rule (`SelectIdentity`) |
| **Comms-10k** - `Comms10k.razor` :614-:681 (in the page) | **16 MB** (`UploadSizeLimitBytes`) at `OpenReadStream`; the oversized `IOException` is caught by name and reported "That file is larger than the 16 MB upload limit. The limit guards against a malformed upload, ..." | the same configuration as group P; `StreamReader(stream)` (**no encoding named**) | header row required and read explicitly; the column is the first header that trims to `Email`, else `UserPrincipalName`, ignoring case; neither is refused "CSV must have an 'Email' or 'UserPrincipalName' column." | **none, by design** ("a malformed-upload guard, not a membership cap") | value trimmed for matching, **raw text kept** for the errors report; a blank row is a rejection ("blank"), a value with no `@` is a rejection, a repeat is recorded as a duplicate and reported only if its address is rejected | parsed addresses, rejections, duplicates and the raw text of each, published together | **differs: no cap by design, raw text kept, rejections and duplicates reported, its own size message** |

## 2. Uploads that are not CSV

| Path | What it is | Mark |
|---|---|---|
| **Message Trace header analysis** - `MessageTrace.razor` :909, `HeaderAnalysisService.AnalyzeFileAsync` :74 | an `.eml` or `.msg` file; 50 MB at `OpenReadStream` and again in the service ("File size (N MB) exceeds the maximum allowed size of 50 MB.") | **not a bulk upload**: one message, no rows |

## 3. Pasted lists (no file)

| Path | Limit and rules | Mark |
|---|---|---|
| **Group Management and Self-Service Groups bulk add/remove** - `BulkIdentityList.Parse` :84 | text split on CR, LF, comma and semicolon; trimmed; blanks dropped; a later line equal (ignoring case) to an earlier one is a Duplicate; lines past **200 kept lines** (`MaxBatch`) are OverCap and reported per line, not refused as a whole | **already one shared piece** for its five files. **Differs from `BulkCsvRowLimit`**: the cap counts kept lines after duplicates are removed and marks the overflow per line, where the CSV cap counts raw rows and refuses the whole file |

## What was moved (branch `refactor/p3-9-runspace-csv`)

- **Group P.** The reader setup and the read-one-past-the-cap loop that Mailbox Permissions and Calendar Permissions
  each held now live once, beside the cap, as `BulkCsvRowLimit.ReadRowsAsync<T>(stream)`. Each service calls it, asks
  `Exceeds` of the count and returns `Rejected` before it touches a row, as before. Same cap, same check point, same
  message, same counts. One difference in timing only: the reader, and with it the upload stream, is closed when the
  rows have been read, where it was closed when the whole run returned; neither service nor page reads the stream
  after that point.
- **Not moved**, each for the difference in its row: Migration eligibility (no row cap; a capped reader would refuse a
  file accepted today), Licensing Updates (no header required, tolerant of bad data, reads by column index, no cap),
  the two Conference Rooms parsers (no cap, field-by-field with skipped rows reported; they already share one reader
  between them), Comms-10k (no cap by design, raw text kept, its own oversize message), and the pasted-list parser
  `BulkIdentityList` (not a CSV; its cap counts kept lines and marks the overflow per line).
- **Upload size caps** (5, 10, 16 and 50 MB) are four different values at eight call sites with three different
  messages; none was moved. Whether there should be one size per kind of upload is a behaviour question, not a copy.

Tests: `BulkCsvRowLimitTests` runs the reader on its own (0, 1, 200, 201 and 1,000 rows; columns by name in any order;
a missing column; a quoted field, a blank line, no trimming). `PermissionValidatorSelfGrantTests` runs the cap through
both services for grant and removal: 201 and 1,000 rows refused whole with no row touched and no audit row, exactly
200 accepted and every row answered.
