using System.Reflection;
using System.Text.RegularExpressions;

namespace ExchangeAdminWeb.Tests;

/// <summary>
/// Guards the audit-category-misfiling fix (ProdReadiness review finding
/// "[audit] EmergencyDisable, Comms10k, and LicensingUpdates write audit events under
/// wrong categories via borrowed audit methods"). Those modules used to call
/// category-hardcoding helpers (LogMigrationAction -> "MigrationAction",
/// LogLookupAction -> "Lookup"), so a security-critical EmergencyDisable filed as a
/// migration and license mutations filed as read-only lookups, and a compliance query
/// by category missed them. They must use the generic LogModuleAction with their own
/// module category, and the AdminEventLog filter must offer those categories.
///
/// These are source-text guards because the call sites run live AD / Blazor circuit
/// code with no injection seam, and the plan (Section 2) forbids a testability refactor outside
/// a named finding. The scan walks up from the test base directory to the repo source,
/// mirroring ModuleCatalogTests.GetPagesDirectory.
/// </summary>
public class AuditCategoryFilingTests
{
    internal static string FindRepoFile(params string[] relativeSegments)
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null)
        {
            var candidate = Path.Combine(new[] { dir.FullName }.Concat(relativeSegments).ToArray());
            if (File.Exists(candidate))
                return candidate;
            dir = dir.Parent;
        }

        throw new FileNotFoundException(
            $"Could not locate {string.Join('/', relativeSegments)} from test base directory.");
    }

    /// <summary>
    /// The source text of one method, from its signature to its matching closing brace. Lets a
    /// source-text guard assert a statement sits in a PARTICULAR method rather than somewhere in
    /// a 1000-line page - the false-coverage trap recorded on review finding blr-4. Lives here
    /// beside FindRepoFile because every source-text guard in the suite needs both.
    /// </summary>
    internal static string MethodBody(string text, string signature)
    {
        var start = text.IndexOf(signature, StringComparison.Ordinal);
        Assert.True(start >= 0, $"{signature} is gone from the page.");

        var open = text.IndexOf('{', start);
        Assert.True(open > start, $"{signature} has no body.");

        var depth = 0;
        for (var i = open; i < text.Length; i++)
        {
            if (text[i] == '{')
            {
                depth++;
            }
            else if (text[i] == '}' && --depth == 0)
            {
                return text[start..(i + 1)];
            }
        }

        Assert.Fail($"{signature} has no matching closing brace.");
        return string.Empty;
    }

    [Fact]
    public void EmergencyDisable_AuditsUnderOwnCategory_NotBorrowedMigrationAction()
    {
        var text = File.ReadAllText(FindRepoFile("Services", "EmergencyDisableService.cs"));

        Assert.DoesNotContain("LogMigrationAction", text);
        // Generic helper, with EmergencyDisable as both action and category.
        Assert.Matches(
            new Regex(@"LogModuleAction\(\s*[^;]*?""EmergencyDisable""\s*,\s*""EmergencyDisable""", RegexOptions.Singleline),
            text);
    }

    [Fact]
    public void LicensingUpdates_AuditsMutationsUnderOwnCategory_NotBorrowedLookup()
    {
        var text = File.ReadAllText(FindRepoFile("Services", "LicensingUpdatesService.cs"));

        // LogLookupAction hardcodes category "Lookup" - an AD attribute WRITE must not
        // be filed as a read-only lookup.
        Assert.DoesNotContain("LogLookupAction", text);
        Assert.Matches(
            new Regex(@"LogModuleAction\(\s*[^;]*?""LicensingUpdates_Update""\s*,\s*""LicensingUpdates""", RegexOptions.Singleline),
            text);
    }

    [Fact]
    public void Comms10k_AuditsUnderOwnCategory_NotBorrowedMigrationAction()
    {
        // THE RULE IS UNCHANGED; THE WRITE MOVED. The replace now runs on the background
        // runner (2026-10-01), so the audit for a replace that actually happened is filed by
        // Comms10kReplaceProcessor, not by the page. The page retains exactly one call, for a
        // SUBMISSION failure - no job exists in that case, so nothing downstream would ever
        // file it.
        //
        // Counting both files together is the point: the total is what stops a replace going
        // unaudited, and checking only the page would have passed while the write moved out
        // from under it.
        var page = File.ReadAllText(FindRepoFile("Components", "Pages", "Comms10k.razor"));
        var processor = File.ReadAllText(FindRepoFile("Services", "Jobs", "Comms10kReplaceProcessor.cs"));

        Assert.DoesNotContain("LogMigrationAction", page);
        Assert.DoesNotContain("LogMigrationAction", processor);

        var pattern = new Regex(
            @"LogModuleAction\(\s*[^;]*?""Comms10k_Replace""\s*,\s*""Comms10k""",
            RegexOptions.Singleline);

        Assert.True(pattern.IsMatch(processor),
            "the processor performs the replace and must file its audit under Comms10k");
        Assert.True(pattern.IsMatch(page),
            "the page must still audit a submission failure, which no job will ever record");

        // The page files two kinds of submission outcome itself: a refusal before any change, and a submission whose
        // outcome is not known because it threw and its job could not be found.
        Assert.Equal(3, pattern.Matches(page).Count + pattern.Matches(processor).Count);
    }

    [Fact]
    public void AdminEventLog_CategoryFilter_OffersTheFormerlyMisfiledModules()
    {
        var text = File.ReadAllText(FindRepoFile("Components", "Pages", "AdminEventLog.razor"));

        // Once the events file under their own categories, an operator must be able to
        // filter to them (previously hidden inside MigrationAction / Lookup).
        Assert.Contains("<option value=\"EmergencyDisable\">", text);
        Assert.Contains("<option value=\"LicensingUpdates\">", text);
        Assert.Contains("<option value=\"Comms10k\">", text);
    }

    [Fact]
    public void AdminEventLog_CategoryFilter_OffersEveryModuleThatCanOwnABulkJob()
    {
        // kd-53. Admin Bulk Jobs files a cancel or a removal under the job's own module, so each of those modules is a
        // category an operator must be able to filter to - the rule above, for the surface that reaches every module. The
        // processors are read by reflection rather than listed, so a fifth one is caught here instead of filing into a
        // category the filter does not offer.
        var text = File.ReadAllText(FindRepoFile("Components", "Pages", "AdminEventLog.razor"));

        var processors = typeof(ExchangeAdminWeb.Services.Jobs.IBulkJobProcessor).Assembly.GetTypes()
            .Where(t => t is { IsClass: true, IsAbstract: false }
                        && typeof(ExchangeAdminWeb.Services.Jobs.IBulkJobProcessor).IsAssignableFrom(t))
            .Select(t => t.GetField("ModuleName", BindingFlags.Public | BindingFlags.Static)?.GetRawConstantValue() as string)
            .Where(m => !string.IsNullOrWhiteSpace(m))
            .Distinct()
            .ToList();

        Assert.NotEmpty(processors);
        foreach (var module in processors)
            Assert.Contains($"<option value=\"{module}\">", text);

        // kd-63. And the category a job carrying no module falls back to, read from the page that files it rather than
        // repeated here.
        Assert.Contains($"<option value=\"{ExchangeAdminWeb.Components.Pages.AdminBulkJobs.FallbackCategory}\">", text);
    }
}

/// <summary>
/// Guards the Event Log CSV export wiring (docs/EventLogCsvTicket-Plan.md AC4/AC7):
/// DownloadCsv must go through EventLogCsvFormatter (a page keeping its own
/// WriteField loop would pass the formatter tests while still exporting eight
/// columns), and both JSONL parsers must copy the stored ticket onto the entry
/// the formatter reads. Source-text guards because there is no bUnit harness.
/// </summary>
public class EventLogCsvWiringTests
{
    [Fact]
    public void AdminEventLog_DownloadCsv_CallsEventLogCsvFormatter()
    {
        var text = File.ReadAllText(
            AuditCategoryFilingTests.FindRepoFile("Components", "Pages", "AdminEventLog.razor"));

        var start = text.IndexOf("private async Task DownloadCsv()", StringComparison.Ordinal);
        Assert.True(start >= 0, "DownloadCsv method not found in AdminEventLog.razor.");
        var end = text.IndexOf("\n    private ", start + 1, StringComparison.Ordinal);
        var body = end > start ? text[start..end] : text[start..];

        Assert.Contains("EventLogCsvFormatter.Write", body);
        Assert.DoesNotContain("csv.WriteField(\"Time\")", body);
    }

    [Fact]
    public void ParseAuditLine_and_ParseTraceLine_assign_Ticket()
    {
        var text = File.ReadAllText(
            AuditCategoryFilingTests.FindRepoFile("Components", "Pages", "AdminEventLog.razor"));

        var assignments = Regex.Matches(text, @"Ticket = TryGetString\(root, ""ticket""\) \?\? """"");
        Assert.Equal(2, assignments.Count);
    }
}
