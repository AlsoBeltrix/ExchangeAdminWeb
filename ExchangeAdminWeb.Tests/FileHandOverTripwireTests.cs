using System.Text.RegularExpressions;

namespace ExchangeAdminWeb.Tests;

/// <summary>
/// No audited export hands its file to the browser's script function itself: each goes through the shared hand-over,
/// which writes the audit line when the file is sent. A page method that both calls <c>downloadFile</c> directly and
/// writes an audit line is an audited export that bypasses it.
/// </summary>
/// <remarks>
/// The one exception is the Migration module's three exports. That module is closed by the owner's order and was not
/// opened for this change, so its exports keep writing their line after the browser answers.
/// </remarks>
public sealed class FileHandOverTripwireTests
{
    private static readonly string[] MigrationExports =
    [
        "Migration.razor:DownloadReportExportAsync",
        "Migration.razor:DownloadCsvAsync",
        "Migration.razor:ExportOpenReportAsync",
    ];

    private static readonly (string Page, string Method)[] AuditedExports =
    [
        ("BitLockerRecovery.razor", "DownloadCsvAsync"),
        ("BlockedSenders.razor", "DownloadCsvAsync"),
        ("Comms10k.razor", "DownloadFull"),
        ("Comms10k.razor", "DownloadRejections"),
        ("DhcpAuthorization.razor", "DownloadCsvAsync"),
        ("NamedLocations.razor", "DownloadCsvAsync"),
        ("DefenderEndpointDevices.razor", "DownloadCsvAsync"),
        ("MessageTrace.razor", "DownloadSelectedDetails"),
        ("MessageTraceReports.razor", "Download"),
    ];

    private static readonly Regex MethodStart = new(@"^    (?:private|protected|public|internal)[^\r\n(]*?\b(\w+)\s*\(", RegexOptions.Multiline);

    /// <summary>Each method of a page's code, by name, as its text up to the next member.</summary>
    private static IEnumerable<(string Name, string Body)> Methods(string text)
    {
        var starts = MethodStart.Matches(text).ToList();
        for (var i = 0; i < starts.Count; i++)
        {
            var end = i + 1 < starts.Count ? starts[i + 1].Index : text.Length;
            yield return (starts[i].Groups[1].Value, text[starts[i].Index..end]);
        }
    }

    private static string PagesFolder() =>
        Path.GetDirectoryName(AuditCategoryFilingTests.FindRepoFile("Components", "Pages", "BitLockerRecovery.razor"))!;

    [Fact]
    public void NoAuditedExportCallsTheScriptFunctionDirectly_ButMigrationsThree()
    {
        var bypassing = new List<string>();
        foreach (var file in Directory.GetFiles(PagesFolder(), "*.razor"))
        {
            foreach (var (name, body) in Methods(File.ReadAllText(file)))
            {
                if (body.Contains("\"downloadFile\"", StringComparison.Ordinal) && body.Contains("Audit.", StringComparison.Ordinal))
                    bypassing.Add($"{Path.GetFileName(file)}:{name}");
            }
        }

        Assert.Equal(MigrationExports.Order(StringComparer.Ordinal), bypassing.Order(StringComparer.Ordinal));
    }

    [Fact]
    public void EachOfTheNineAuditedExports_GoesThroughTheHandOver()
    {
        foreach (var (page, method) in AuditedExports)
        {
            var text = File.ReadAllText(Path.Combine(PagesFolder(), page));
            var body = Assert.Single(Methods(text), m => m.Name == method).Body;
            Assert.True(body.Contains("FileHandOver.SendAsync(", StringComparison.Ordinal), $"{page}:{method} does not use the hand-over");
            Assert.False(body.Contains("\"downloadFile\"", StringComparison.Ordinal), $"{page}:{method} calls the script function directly");
        }
    }
}
