using System.Text;

namespace ExchangeAdminWeb.Models;

public class BulkOperationResult
{
    public int TotalRows { get; init; }
    public int SuccessCount { get; init; }
    public int FailedCount { get; init; }
    public List<string> Errors { get; init; } = new();
    public List<BulkOperationEntry> Entries { get; init; } = new();
    public string Summary => $"Processed {TotalRows} rows: {SuccessCount} succeeded, {FailedCount} failed";

    /// <summary>How many failed rows the run's administrator mail names before it points to the report for the rest.</summary>
    public const int AdminMailRowLimit = 25;

    /// <summary>How much of one row's reason the run's administrator mail carries before it is cut.</summary>
    public const int AdminMailReasonLimit = 600;

    /// <summary>
    /// Why the whole file was refused before any row was looked at, or null for a file that was run. Such a run has no
    /// entries, so this is all its administrator mail has to say.
    /// </summary>
    public string? Refused { get; init; }

    /// <summary>Whether any row's outcome is unknown: its change was sent and may have been made.</summary>
    public bool AnyUnconfirmed => Entries.Any(entry => entry.Unconfirmed);

    /// <summary>Whether any row failed outright: not done, and not one whose outcome is unknown.</summary>
    public bool AnyFailedOutright => Entries.Any(entry => entry.Status != "SUCCESS" && !entry.Unconfirmed);

    /// <summary>
    /// What the run's one administrator mail says of its failed rows, or null when none failed - for a file refused
    /// whole, why it was refused (<see cref="Refused"/>): how many failed and how
    /// many of those are unconfirmed, then one line per failed row - its number among the data rows
    /// (<see cref="DataRowNumbering"/>), target, user, right and
    /// reason, and for a Send As on a synced mailbox what became of each side - the unconfirmed rows first.
    /// </summary>
    /// <remarks>
    /// After the failed rows, and when there are none: the rows that succeeded and whose audit row could not be written,
    /// each by its number, target, user and right; the rows that were written and whose later step failed; then the rows that changed a built-in calendar entry, and the
    /// removal rows that leave the grantee able to send, and the Send As removals made on one side by a SID. A run with none of these rows has nothing to say, and the mail
    /// reports success alone.
    /// Bounded, so one mail stays one mail for a file of any size: at most <see cref="AdminMailRowLimit"/> rows of each
    /// kind are named and each reason is cut at <see cref="AdminMailReasonLimit"/> characters. What is left out is counted, and
    /// the mail points to the run's downloadable report and the audit log, which carry every row whole.
    /// </remarks>
    /// <summary>
    /// What a row's number in the administrator mail means, said in the mail: its place among the file's data rows, as
    /// the reader hands them over - the header line is not a data row, and a blank line is skipped and not counted. It
    /// is the row's place in the run's report as well, and not its line number in the file.
    /// </summary>
    public const string DataRowNumbering =
        "A data row's number is its place among the rows of data: the header line and blank lines are not counted. It is not the line number in the file.";

    public string? AdminMailDetail()
    {
        // A file refused whole has no rows to name: the mail says why it was refused, and that nothing was written.
        if (Refused is not null)
            return Refused;

        var rows = Entries.Select((entry, index) => (Entry: entry, Row: index + 1)).ToList();
        var failed = rows.Where(row => row.Entry.Status != "SUCCESS").ToList();
        var notRecorded = rows.Where(row => row.Entry.Status == "SUCCESS" && row.Entry.AuditRowNotWritten).ToList();
        var noGrantee = rows.Where(row => row.Entry.Status == "SUCCESS" && row.Entry.NoGranteeNotified is not null).ToList();
        var stillAllowed = rows.Where(row => row.Entry.Status == "SUCCESS" && row.Entry.StillAllowed is not null).ToList();
        var oneSide = rows.Where(row => row.Entry.Status == "SUCCESS" && row.Entry.WrittenOnOneSide is not null).ToList();
        var laterFailed = rows.Where(row => row.Entry.Status == "SUCCESS" && row.Entry.LaterStepFailed).ToList();
        if (failed.Count == 0 && notRecorded.Count == 0 && noGrantee.Count == 0 && stillAllowed.Count == 0 && oneSide.Count == 0 && laterFailed.Count == 0)
            return null;

        var lines = new List<string>();
        var unconfirmed = failed.Count(row => row.Entry.Unconfirmed);
        if (failed.Count > 0)
        {
            lines.Add($"{failed.Count} of {TotalRows} row(s) failed"
                + (unconfirmed > 0
                    ? $"; {unconfirmed} of them UNCONFIRMED: the change was sent and may have been made, so check the permissions before running those rows again."
                    : "."));
        }

        foreach (var (entry, row) in failed.OrderByDescending(row => row.Entry.Unconfirmed).Take(AdminMailRowLimit))
        {
            var reason = entry.Message.Trim();
            if (reason.Length > AdminMailReasonLimit)
                reason = reason[..AdminMailReasonLimit].TrimEnd() + " ... (cut; the report has it whole)";
            var sides = string.IsNullOrWhiteSpace(entry.SendAsSides) ? "" : $" [Send As sides - {entry.SendAsSides}]";
            lines.Add($"{(entry.Unconfirmed ? "UNCONFIRMED" : "FAILED")} - data row {row}: {entry.Target} / {entry.User} ({entry.Permission}): {reason}{sides}");
        }

        if (failed.Count > AdminMailRowLimit)
            lines.Add($"... and {failed.Count - AdminMailRowLimit} more failed row(s), not listed here.");

        // Apart from the failed rows: a row that was written and whose audit row was not. Its change stands, and the
        // audit log does not show it, so the mail is where it is said.
        if (notRecorded.Count > 0)
        {
            lines.Add($"{notRecorded.Count} row(s) succeeded but the audit row could not be written: the change was made and the audit log does not show it.");
            foreach (var (entry, row) in notRecorded.Take(AdminMailRowLimit))
                lines.Add($"NOT RECORDED - data row {row}: {entry.Target} / {entry.User} ({entry.Permission})");
            if (notRecorded.Count > AdminMailRowLimit)
                lines.Add($"... and {notRecorded.Count - AdminMailRowLimit} more such row(s), not listed here.");
        }

        // A row that was written and one of whose later steps failed: its change stands, and what it left undone is said.
        if (laterFailed.Count > 0)
        {
            lines.Add($"{laterFailed.Count} row(s) were written and a later step failed: the change was made, and the row says which step failed and what was not sent.");
            foreach (var (entry, row) in laterFailed.Take(AdminMailRowLimit))
            {
                var said = entry.Message.Trim();
                if (said.Length > AdminMailReasonLimit)
                    said = said[..AdminMailReasonLimit].TrimEnd() + " ... (cut; the report has it whole)";
                lines.Add($"LATER STEP FAILED - data row {row}: {entry.Target} / {entry.User} ({entry.Permission}): {said}");
            }
            if (laterFailed.Count > AdminMailRowLimit)
                lines.Add($"... and {laterFailed.Count - AdminMailRowLimit} more such row(s), not listed here.");
        }

        // A row that changed a calendar's built-in entry: written, and no grantee told, because there is none.
        foreach (var (entry, row) in noGrantee.Take(AdminMailRowLimit))
            lines.Add($"NO GRANTEE NOTIFIED - data row {row}: {entry.Target} / {entry.User} ({entry.Permission}): {entry.NoGranteeNotified}");
        if (noGrantee.Count > AdminMailRowLimit)
            lines.Add($"... and {noGrantee.Count - AdminMailRowLimit} more such row(s), not listed here.");

        // A removal that succeeded and leaves the grantee able to send: the entry it was for is gone, and what still
        // grants the right is said, so nobody reads the run as having taken the right away.
        foreach (var (entry, row) in stillAllowed.Take(AdminMailRowLimit))
            lines.Add($"STILL ALLOWED - data row {row}: {entry.Target} / {entry.User} ({entry.Permission}): {entry.StillAllowed}");
        if (stillAllowed.Count > AdminMailRowLimit)
            lines.Add($"... and {stillAllowed.Count - AdminMailRowLimit} more such row(s), not listed here.");

        // A Send As removal typed as a SID on a synced mailbox: made on one side alone, the other side's entry untouched.
        foreach (var (entry, row) in oneSide.Take(AdminMailRowLimit))
            lines.Add($"ONE SIDE ONLY - data row {row}: {entry.Target} / {entry.User} ({entry.Permission}): {entry.WrittenOnOneSide}");
        if (oneSide.Count > AdminMailRowLimit)
            lines.Add($"... and {oneSide.Count - AdminMailRowLimit} more such row(s), not listed here.");

        lines.Add(DataRowNumbering);
        lines.Add(notRecorded.Count > 0
            ? "Every row's outcome is in the run's report (Download Full Report, on the page); the audit log has every row but those not recorded."
            : "Every row's outcome is in the run's report (Download Full Report, on the page) and in the audit log.");
        return string.Join("\n", lines);
    }

    public byte[] GenerateCsvReport()
    {
        var csv = new StringBuilder();
        csv.AppendLine("Target,User,Permission,Status,Message");

        foreach (var entry in Entries)
        {
            csv.AppendLine($"{SanitizeCsvField(entry.Target)},{SanitizeCsvField(entry.User)},{SanitizeCsvField(entry.Permission)},{SanitizeCsvField(entry.Status)},{SanitizeCsvField(entry.Message)}");
        }

        return Encoding.UTF8.GetBytes(csv.ToString());
    }

    private static string SanitizeCsvField(string field)
    {
        if (string.IsNullOrEmpty(field))
            return "";

        var sanitized = field;
        if (sanitized[0] is '=' or '+' or '-' or '@' or '\t' or '\r' or '\n')
            sanitized = "'" + sanitized;

        if (sanitized.Contains(',') || sanitized.Contains('"') || sanitized.Contains('\n') || sanitized.Contains('\r'))
            return $"\"{sanitized.Replace("\"", "\"\"")}\"";

        return sanitized;
    }
}

public class BulkOperationEntry
{
    public required string Target { get; init; }
    public required string User { get; init; }
    public required string Permission { get; init; }
    public required string Status { get; init; }
    public required string Message { get; init; }

    /// <summary>
    /// True for a failed row whose outcome is unknown: its change was sent and its answer never came back, so it may
    /// have been made. The run's administrator mail flags such a row as unconfirmed.
    /// </summary>
    public bool Unconfirmed { get; init; }

    /// <summary>
    /// True for a row whose change was made and whose own audit row could not be written. The run's administrator mail
    /// names such a row apart from the failed ones: the audit log does not show it.
    /// </summary>
    public bool AuditRowNotWritten { get; init; }

    /// <summary>
    /// For a Send As row on a directory-synced mailbox, what became of each side, in a few words; null for every other
    /// row. The run's administrator mail says it beside a failed row's reason.
    /// </summary>
    public string? SendAsSides { get; init; }

    /// <summary>
    /// For a row that changed a calendar's built-in entry, why no grantee was notified; null for every other row. The
    /// run's administrator mail names such a row.
    /// </summary>
    public string? NoGranteeNotified { get; init; }

    /// <summary>
    /// For a removal row that succeeded and leaves an entry that still lets the grantee send - inherited, or for a wider
    /// right - what still grants it; null for every other row. The run's administrator mail names such a row.
    /// </summary>
    public string? StillAllowed { get; init; }

    /// <summary>
    /// For a Send As removal row typed as a SID on a directory-synced mailbox, that it was made on one side alone and what
    /// that leaves on the other; null for every other row. The run's administrator mail names such a row.
    /// </summary>
    public string? WrittenOnOneSide { get; init; }

    /// <summary>
    /// True for a row whose write returned and one of whose later steps then failed; its <see cref="Message"/> says which
    /// step and what was not sent. The run's administrator mail names such a row when it succeeded.
    /// </summary>
    public bool LaterStepFailed { get; init; }
}

public class MailboxPermissionCsvRow
{
    public string Target { get; set; } = string.Empty;
    public string User { get; set; } = string.Empty;
    public string? FullAccess { get; set; }
    public string? SendAs { get; set; }
    public string? AutoMapping { get; set; }
}

public class CalendarPermissionCsvRow
{
    public string Target { get; set; } = string.Empty;
    public string User { get; set; } = string.Empty;
    public string AccessRight { get; set; } = string.Empty;
}
