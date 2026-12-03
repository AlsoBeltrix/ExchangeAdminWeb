using System.Text;
using ExchangeAdminWeb.Models;

namespace ExchangeAdminWeb.Tests;

public class BulkOperationResultTests
{
    [Fact]
    public void Summary_FormatsCorrectly()
    {
        var result = new BulkOperationResult
        {
            TotalRows = 10,
            SuccessCount = 7,
            FailedCount = 3,
            Errors = new List<string> { "err1", "err2", "err3" },
            Entries = new List<BulkOperationEntry>()
        };

        Assert.Equal("Processed 10 rows: 7 succeeded, 3 failed", result.Summary);
    }

    private static BulkOperationEntry Row(int number, string status, string message = "Access is denied.", bool unconfirmed = false, string? sides = null) => new()
    {
        Target = $"box{number}@co.com",
        User = "user@co.com",
        Permission = "SendAs",
        Status = status,
        Message = message,
        Unconfirmed = unconfirmed,
        SendAsSides = sides,
    };

    [Fact]
    public void AdminMailDetail_IsBounded_NamesTheUnconfirmedRowsFirst_CountsWhatItLeavesOut_AndPointsToTheReport()
    {
        var entries = Enumerable.Range(1, 40).Select(number => number % 4 == 0 ? Row(number, "SUCCESS", "done") : Row(number, "FAILED")).ToList();
        entries[28] = Row(29, "FAILED", "Whether it took could not be confirmed.", unconfirmed: true, sides: "Exchange Online: granted and confirmed; on-premises: outcome unknown");
        entries[1] = Row(2, "ERROR", new string('x', BulkOperationResult.AdminMailReasonLimit + 50));
        var result = new BulkOperationResult { TotalRows = 40, SuccessCount = 10, FailedCount = 30, Entries = entries };

        var lines = result.AdminMailDetail()!.Split('\n');

        Assert.Equal(BulkOperationResult.AdminMailRowLimit + 4, lines.Length);
        Assert.Equal("30 of 40 row(s) failed; 1 of them UNCONFIRMED: the change was sent and may have been made, so check the permissions before running those rows again.", lines[0]);
        Assert.Equal("UNCONFIRMED - data row 29: box29@co.com / user@co.com (SendAs): Whether it took could not be confirmed. "
            + "[Send As sides - Exchange Online: granted and confirmed; on-premises: outcome unknown]", lines[1]);
        Assert.Equal("FAILED - data row 1: box1@co.com / user@co.com (SendAs): Access is denied.", lines[2]);
        Assert.Equal($"FAILED - data row 2: box2@co.com / user@co.com (SendAs): {new string('x', BulkOperationResult.AdminMailReasonLimit)} ... (cut; the report has it whole)", lines[3]);
        Assert.DoesNotContain(lines, line => line.Contains("box4@co.com", StringComparison.Ordinal)); // a row that succeeded is not named
        Assert.Equal("... and 5 more failed row(s), not listed here.", lines[^3]);
        Assert.Equal(BulkOperationResult.DataRowNumbering, lines[^2]);
        Assert.Equal("Every row's outcome is in the run's report (Download Full Report, on the page) and in the audit log.", lines[^1]);
        Assert.True(result.AnyUnconfirmed);
    }

    [Fact]
    public void AdminMailDetail_OfARunWithNoFailedRow_IsNull()
    {
        var result = new BulkOperationResult { TotalRows = 2, SuccessCount = 2, Entries = [Row(1, "SUCCESS"), Row(2, "SUCCESS")] };

        Assert.Null(result.AdminMailDetail());
        Assert.False(result.AnyUnconfirmed);
    }

    private static BulkOperationEntry NotRecorded(int number) => new()
    {
        Target = $"box{number}@co.com",
        User = "user@co.com",
        Permission = "FullAccess",
        Status = "SUCCESS",
        Message = "done The audit row could not be written.",
        AuditRowNotWritten = true,
    };

    [Fact]
    public void AdminMailDetail_NamesTheRowsThatSucceededWithoutAnAuditRow_ApartFromTheFailedRows()
    {
        var result = new BulkOperationResult
        {
            TotalRows = 4,
            SuccessCount = 3,
            FailedCount = 1,
            Entries = [Row(1, "SUCCESS", "done"), NotRecorded(2), Row(3, "FAILED"), NotRecorded(4)],
        };

        Assert.Equal(
        [
            "1 of 4 row(s) failed.",
            "FAILED - data row 3: box3@co.com / user@co.com (SendAs): Access is denied.",
            "2 row(s) succeeded but the audit row could not be written: the change was made and the audit log does not show it.",
            "NOT RECORDED - data row 2: box2@co.com / user@co.com (FullAccess)",
            "NOT RECORDED - data row 4: box4@co.com / user@co.com (FullAccess)",
            BulkOperationResult.DataRowNumbering,
            "Every row's outcome is in the run's report (Download Full Report, on the page); the audit log has every row but those not recorded.",
        ], result.AdminMailDetail()!.Split('\n'));
    }

    // A row that was written and one of whose later steps failed is a success, and the run's mail still says it: how many
    // such rows there are, and each row's own words for which step failed and what was not sent.
    [Fact]
    public void AdminMailDetail_NamesTheRowsThatWereWrittenAndWhoseLaterStepFailed()
    {
        const string said = "jdoe has been granted FullAccess on box2@co.com. The change was written, but the notification to the grantee failed: relay down.";
        var result = new BulkOperationResult
        {
            TotalRows = 2,
            SuccessCount = 2,
            Entries =
            [
                Row(1, "SUCCESS", "done"),
                new BulkOperationEntry { Target = "box2@co.com", User = "user@co.com", Permission = "FullAccess", Status = "SUCCESS", Message = said, LaterStepFailed = true },
            ],
        };

        Assert.Equal(
        [
            "1 row(s) were written and a later step failed: the change was made, and the row says which step failed and what was not sent.",
            $"LATER STEP FAILED - data row 2: box2@co.com / user@co.com (FullAccess): {said}",
            BulkOperationResult.DataRowNumbering,
            "Every row's outcome is in the run's report (Download Full Report, on the page) and in the audit log.",
        ], result.AdminMailDetail()!.Split('\n'));
    }

    [Fact]
    public void AdminMailDetail_OfARunWhoseOnlyTroubleIsAnUnwrittenAuditRow_StillNamesIt_Bounded()
    {
        var entries = Enumerable.Range(1, BulkOperationResult.AdminMailRowLimit + 5).Select(NotRecorded).ToList();
        var result = new BulkOperationResult { TotalRows = entries.Count, SuccessCount = entries.Count, Entries = entries };

        var lines = result.AdminMailDetail()!.Split('\n');

        Assert.Equal(BulkOperationResult.AdminMailRowLimit + 4, lines.Length);
        Assert.Equal("30 row(s) succeeded but the audit row could not be written: the change was made and the audit log does not show it.", lines[0]);
        Assert.Equal("NOT RECORDED - data row 1: box1@co.com / user@co.com (FullAccess)", lines[1]);
        Assert.Equal("... and 5 more such row(s), not listed here.", lines[^3]);
        Assert.DoesNotContain(lines, line => line.Contains("failed", StringComparison.Ordinal));
    }

    [Fact]
    public void TheAdministratorMail_ShowsADetailOfSeveralLines_OneUnderAnother_Encoded()
    {
        var (subject, body) = ExchangeAdminWeb.Services.EmailService.ModuleNotificationMail(@"CONTOSO\operator", "10.0.0.5", "BulkAdd_UNCONFIRMED", false,
            "INC100", ExchangeAdminWeb.Services.PermissionChangeNotifier.AdminMailRows("Bulk Operation", "rows.csv", "3 rows"),
            "2 of 3 row(s) failed.\nFAILED - row 2: a<b@co.com / user@co.com (SendAs): refused");

        Assert.Equal("[Admin] BulkAdd_UNCONFIRMED - FAILED - Ticket #INC100", subject);
        Assert.Contains("<tr><td>Error</td><td style=\"color: red;\">2 of 3 row(s) failed.<br>FAILED - row 2: a&lt;b@co.com / user@co.com (SendAs): refused</td></tr>", body, StringComparison.Ordinal);
        Assert.Contains("<tr><td>Permission Type</td><td>3 rows</td></tr>", body, StringComparison.Ordinal);
    }

    [Fact]
    public void Summary_AllSuccess()
    {
        var result = new BulkOperationResult
        {
            TotalRows = 5,
            SuccessCount = 5,
            FailedCount = 0,
            Errors = new List<string>(),
            Entries = new List<BulkOperationEntry>()
        };

        Assert.Equal("Processed 5 rows: 5 succeeded, 0 failed", result.Summary);
    }

    [Fact]
    public void GenerateCsvReport_IncludesHeaderAndEntries()
    {
        var result = new BulkOperationResult
        {
            TotalRows = 2,
            SuccessCount = 1,
            FailedCount = 1,
            Errors = new List<string> { "target2/user2: Not found" },
            Entries = new List<BulkOperationEntry>
            {
                new()
                {
                    Target = "target1@co.com",
                    User = "user1@co.com",
                    Permission = "FullAccess",
                    Status = "SUCCESS",
                    Message = "Operation completed successfully."
                },
                new()
                {
                    Target = "target2@co.com",
                    User = "user2@co.com",
                    Permission = "SendAs",
                    Status = "FAILED",
                    Message = "Not found"
                }
            }
        };

        var bytes = result.GenerateCsvReport();
        var csv = Encoding.UTF8.GetString(bytes);
        var lines = csv.Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries);

        Assert.Equal(3, lines.Length); // header + 2 entries
        Assert.StartsWith("Target,User,Permission,Status,Message", lines[0]);
        Assert.Contains("target1@co.com", lines[1]);
        Assert.Contains("SUCCESS", lines[1]);
        Assert.Contains("target2@co.com", lines[2]);
        Assert.Contains("FAILED", lines[2]);
    }

    [Fact]
    public void GenerateCsvReport_EscapesQuotesInMessage()
    {
        var result = new BulkOperationResult
        {
            TotalRows = 1,
            SuccessCount = 0,
            FailedCount = 1,
            Errors = new List<string>(),
            Entries = new List<BulkOperationEntry>
            {
                new()
                {
                    Target = "t@co.com",
                    User = "u@co.com",
                    Permission = "FullAccess",
                    Status = "FAILED",
                    Message = "Error: \"bad\" input"
                }
            }
        };

        var csv = Encoding.UTF8.GetString(result.GenerateCsvReport());
        Assert.Contains("\"\"bad\"\"", csv);
    }

    [Fact]
    public void GenerateCsvReport_EmptyEntries_ReturnsHeaderOnly()
    {
        var result = new BulkOperationResult
        {
            TotalRows = 0,
            SuccessCount = 0,
            FailedCount = 0,
            Errors = new List<string>(),
            Entries = new List<BulkOperationEntry>()
        };

        var csv = Encoding.UTF8.GetString(result.GenerateCsvReport());
        var lines = csv.Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries);
        Assert.Single(lines);
        Assert.StartsWith("Target,User,Permission,Status,Message", lines[0]);
    }
}

public class PermissionResultTests
{
    [Fact]
    public void Ok_SetsSuccessTrue()
    {
        var result = PermissionResult.Ok("Done");
        Assert.True(result.Success);
        Assert.Equal("Done", result.Message);
        Assert.Null(result.Detail);
    }

    [Fact]
    public void Ok_DefaultMessage()
    {
        var result = PermissionResult.Ok();
        Assert.True(result.Success);
        Assert.Equal("Operation completed successfully.", result.Message);
    }

    [Fact]
    public void Fail_SetsSuccessFalse()
    {
        var result = PermissionResult.Fail("Something broke", "detail here");
        Assert.False(result.Success);
        Assert.Equal("Something broke", result.Message);
        Assert.Equal("detail here", result.Detail);
    }

    [Fact]
    public void Fail_DetailOptional()
    {
        var result = PermissionResult.Fail("Bad");
        Assert.False(result.Success);
        Assert.Null(result.Detail);
    }
}
