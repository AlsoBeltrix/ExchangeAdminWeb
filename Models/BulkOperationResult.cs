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

    /// <summary>
    /// What the run's one administrator mail says of its failed rows, or null when none failed - for a file refused
    /// whole, why it was refused (<see cref="Refused"/>): how many failed and how
    /// many of those are unconfirmed, then one line per failed row - its number in the file, target, user, right and
    /// reason, and for a Send As on a synced mailbox what became of each side - the unconfirmed rows first.
    /// </summary>
    /// <remarks>
    /// Bounded, so one mail stays one mail for a file of any size: at most <see cref="AdminMailRowLimit"/> rows are
    /// named and each reason is cut at <see cref="AdminMailReasonLimit"/> characters. What is left out is counted, and
    /// the mail points to the run's downloadable report and the audit log, which carry every row whole.
    /// </remarks>
    public string? AdminMailDetail()
    {
        // A file refused whole has no rows to name: the mail says why it was refused, and that nothing was written.
        if (Refused is not null)
            return Refused;

        var failed = Entries.Select((entry, index) => (Entry: entry, Row: index + 1)).Where(row => row.Entry.Status != "SUCCESS").ToList();
        if (failed.Count == 0)
            return null;

        var unconfirmed = failed.Count(row => row.Entry.Unconfirmed);
        var lines = new List<string>
        {
            $"{failed.Count} of {TotalRows} row(s) failed"
            + (unconfirmed > 0
                ? $"; {unconfirmed} of them UNCONFIRMED: the change was sent and may have been made, so check the permissions before running those rows again."
                : "."),
        };

        foreach (var (entry, row) in failed.OrderByDescending(row => row.Entry.Unconfirmed).Take(AdminMailRowLimit))
        {
            var reason = entry.Message.Trim();
            if (reason.Length > AdminMailReasonLimit)
                reason = reason[..AdminMailReasonLimit].TrimEnd() + " ... (cut; the report has it whole)";
            var sides = string.IsNullOrWhiteSpace(entry.SendAsSides) ? "" : $" [Send As sides - {entry.SendAsSides}]";
            lines.Add($"{(entry.Unconfirmed ? "UNCONFIRMED" : "FAILED")} - row {row}: {entry.Target} / {entry.User} ({entry.Permission}): {reason}{sides}");
        }

        if (failed.Count > AdminMailRowLimit)
            lines.Add($"... and {failed.Count - AdminMailRowLimit} more failed row(s), not listed here.");
        lines.Add("Every row's outcome is in the run's report (Download Full Report, on the page) and in the audit log.");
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
    /// For a Send As row on a directory-synced mailbox, what became of each side, in a few words; null for every other
    /// row. The run's administrator mail says it beside a failed row's reason.
    /// </summary>
    public string? SendAsSides { get; init; }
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
