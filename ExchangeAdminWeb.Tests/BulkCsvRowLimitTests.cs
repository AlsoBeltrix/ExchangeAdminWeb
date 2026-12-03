using System.Text;
using ExchangeAdminWeb.Models;
using ExchangeAdminWeb.Services;

namespace ExchangeAdminWeb.Tests;

/// <summary>
/// The bulk-upload row cap, previously duplicated verbatim in the two permission services and
/// unreachable by any test (both sat at 0% coverage).
///
/// This is a safety control: every row is a permission grant against a real mailbox, so the cap
/// bounds the damage one mistaken upload can do.
/// </summary>
public class BulkCsvRowLimitTests
{
    [Fact]
    public void ExactlyTheCapIsAccepted()
    {
        // The boundary. A plain >= here would silently break a working 200-row upload, and the
        // condition is written out in two services - so it is pinned rather than left to whoever
        // reads it next.
        Assert.False(BulkCsvRowLimit.Exceeds(200));
    }

    [Fact]
    public void OneOverTheCapIsRejected()
    {
        Assert.True(BulkCsvRowLimit.Exceeds(201));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(199)]
    public void AnythingUnderTheCapIsAccepted(int rows)
    {
        Assert.False(BulkCsvRowLimit.Exceeds(rows));
    }

    [Fact]
    public void ReadingStopsOnePastTheCap()
    {
        // Reading must continue THROUGH row 200 - stopping at 200 would make a valid 200-row file
        // indistinguishable from an oversized one.
        Assert.False(BulkCsvRowLimit.ShouldStopReading(200));
        Assert.True(BulkCsvRowLimit.ShouldStopReading(201));
    }

    [Fact]
    public void RejectionAppliesNothingAndCountsEveryRowFailed()
    {
        // An oversized file must be refused whole. Partially applying the first 200 grants and
        // reporting a limit error would leave real permissions in place that nobody reviewed.
        var result = BulkCsvRowLimit.Rejected(201);

        Assert.Equal(201, result.TotalRows);
        Assert.Equal(201, result.FailedCount);
        Assert.Equal(0, result.SuccessCount);
        Assert.Empty(result.Entries);
    }

    [Fact]
    public void RejectionTellsTheOperatorWhatToDo()
    {
        var result = BulkCsvRowLimit.Rejected(500);

        Assert.Single(result.Errors);
        Assert.Contains("200 row limit", result.Errors[0]);
        Assert.Contains("split", result.Errors[0], StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void TheAdministratorMailOfAnOversizedFile_SaysItWasRefusedForItsSize_AndThatNothingWasWritten()
    {
        var result = BulkCsvRowLimit.Rejected(BulkCsvRowLimit.ReadCeiling);

        Assert.Empty(result.Entries);
        Assert.Equal("The file was refused for its size: it has more than 200 rows, the limit for one file. No row was processed and nothing was written. "
            + "Split it into smaller files and run each.", result.AdminMailDetail());

        var (subject, body) = EmailService.ModuleNotificationMail(@"CONTOSO\operator", "10.0.0.5", "BulkAdd", result.FailedCount == 0, "INC100",
            PermissionChangeNotifier.AdminMailRows("Bulk Operation", "rows.csv", $"{result.TotalRows} rows"), result.AdminMailDetail());
        Assert.Contains("FAILED", subject, StringComparison.Ordinal);
        Assert.Contains("<tr><td>Error</td><td style=\"color: red;\">The file was refused for its size", body, StringComparison.Ordinal);
    }

    [Fact]
    public void ReadCeilingIsOnePastTheCap()
    {
        Assert.Equal(BulkCsvRowLimit.MaxRows + 1, BulkCsvRowLimit.ReadCeiling);
    }

    // ---- the reader the two permission services share ---------------------------------------------

    private static MemoryStream File(string text) => new(Encoding.UTF8.GetBytes(text));

    // A letter outside ASCII, so the file is read as UTF-8 or the name does not come back.
    private const char EAcute = (char)0xE9;

    private static string Rows(int count) =>
        string.Concat(Enumerable.Range(1, count).Select(n => $"room{n}@contoso.test,user{n}@contoso.test,Reviewer\n"));

    [Theory]
    [InlineData(0, 0)]
    [InlineData(1, 1)]
    [InlineData(200, 200)]
    [InlineData(201, 201)]
    [InlineData(1000, 201)]
    public async Task TheReader_ReadsEveryRowUpToOnePastTheCap_AndNoFurther(int inFile, int read)
    {
        var rows = await BulkCsvRowLimit.ReadRowsAsync<CalendarPermissionCsvRow>(File("Target,User,AccessRight\n" + Rows(inFile)));

        Assert.Equal(read, rows.Count);
        Assert.Equal(inFile > BulkCsvRowLimit.MaxRows, BulkCsvRowLimit.Exceeds(rows.Count));
        if (read > 0)
        {
            Assert.Equal("room1@contoso.test", rows[0].Target);
            Assert.Equal($"user{read}@contoso.test", rows[^1].User);
        }
    }

    [Fact]
    public async Task TheReader_BindsColumnsByHeaderName_InAnyOrder_AndLeavesAMissingColumnUnset()
    {
        var rows = await BulkCsvRowLimit.ReadRowsAsync<MailboxPermissionCsvRow>(
            File("SendAs,User,Target,Extra\nTrue,user@contoso.test,shared@contoso.test,ignored\n"));

        var row = Assert.Single(rows);
        Assert.Equal("shared@contoso.test", row.Target);
        Assert.Equal("user@contoso.test", row.User);
        Assert.Equal("True", row.SendAs);
        Assert.Null(row.FullAccess);
        Assert.Null(row.AutoMapping);
    }

    [Fact]
    public async Task TheReader_KeepsAQuotedFieldWhole_SkipsABlankLine_AndDoesNotTrim()
    {
        var rows = await BulkCsvRowLimit.ReadRowsAsync<CalendarPermissionCsvRow>(
            File($"Target,User,AccessRight\n\"Room, North\", user@contoso.test ,Reviewer\n\n{EAcute}cole@contoso.test,b@contoso.test,Editor\n"));

        Assert.Equal(2, rows.Count);
        Assert.Equal("Room, North", rows[0].Target);
        Assert.Equal(" user@contoso.test ", rows[0].User);
        Assert.Equal($"{EAcute}cole@contoso.test", rows[1].Target);
    }
}
