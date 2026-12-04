using System.Reflection;
using System.Text.RegularExpressions;
using ExchangeAdminWeb.Services;

namespace ExchangeAdminWeb.Tests;

/// <summary>
/// No audited export hands its file to the browser's script function itself: each goes through the shared hand-over,
/// which writes the audit line when the file is sent. A method anywhere in the app's own code - every <c>.razor</c> and
/// <c>.cs</c> file outside the test project and outside the hand-over itself - that both names <c>downloadFile</c> and
/// writes an audit line is an audited export that bypasses it. The hand-over keeps the function's name private, so the
/// only way to name it elsewhere is the literal this test looks for.
/// </summary>
/// <remarks>
/// <para>
/// The one exception is the Migration module's three exports. That module is closed by the owner's order and was not
/// opened for this change, so its exports keep writing their line after the browser answers.
/// </para>
/// <para>
/// What this still cannot see: an export whose audit line is written by another method it calls (the audit call is
/// looked for in the same method's text only); a function name built at run time rather than written as the literal;
/// and a member the method splitter does not recognise as one, whose text is read as part of the member before it -
/// that can name the wrong method, never hide a bypass.
/// </para>
/// </remarks>
public sealed class FileHandOverTripwireTests
{
    private const string Literal = "\"downloadFile\"";

    private static readonly string[] MigrationExports =
    [
        "Components/Pages/Migration.razor:DownloadReportExportAsync",
        "Components/Pages/Migration.razor:DownloadCsvAsync",
        "Components/Pages/Migration.razor:ExportOpenReportAsync",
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

    private static readonly string[] SkippedFolders = ["bin", "obj", ".git", "node_modules", "ExchangeAdminWeb.Tests"];

    private static readonly Regex MethodStart = new(@"^    (?:private|protected|public|internal)[^\r\n(]*?\b(\w+)\s*\(", RegexOptions.Multiline);

    /// <summary>Each method of a file's code, by name, as its text up to the next member.</summary>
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

    private static string RepoRoot() => Path.GetFullPath(Path.Combine(PagesFolder(), "..", ".."));

    /// <summary>Every .razor and .cs file of the app, as a path relative to the repository, the hand-over excluded.</summary>
    private static IEnumerable<(string Relative, string Full)> AppSources()
    {
        var root = RepoRoot();
        var handOver = Path.GetFullPath(AuditCategoryFilingTests.FindRepoFile("Services", "FileHandOver.cs"));
        return Directory.EnumerateFiles(root, "*.*", SearchOption.AllDirectories)
            .Where(path => path.EndsWith(".razor", StringComparison.OrdinalIgnoreCase) || path.EndsWith(".cs", StringComparison.OrdinalIgnoreCase))
            .Where(path => !string.Equals(Path.GetFullPath(path), handOver, StringComparison.OrdinalIgnoreCase))
            .Select(path => (Relative: Path.GetRelativePath(root, path).Replace('\\', '/'), Full: path))
            .Where(file => !file.Relative.Split('/').Any(part => SkippedFolders.Contains(part, StringComparer.OrdinalIgnoreCase)));
    }

    [Fact]
    public void NoAuditedExportAnywhereInTheApp_NamesTheScriptFunctionItself_ButMigrationsThree()
    {
        var sources = AppSources().ToList();
        Assert.Contains(sources, file => file.Relative == "Components/Pages/BitLockerRecovery.razor");
        Assert.Contains(sources, file => file.Relative.StartsWith("Services/", StringComparison.Ordinal));

        var bypassing = new List<string>();
        foreach (var (relative, full) in sources)
        {
            foreach (var (name, body) in Methods(File.ReadAllText(full)))
            {
                if (body.Contains(Literal, StringComparison.Ordinal) && body.Contains("Audit.", StringComparison.Ordinal))
                    bypassing.Add($"{relative}:{name}");
            }
        }

        Assert.Equal(MigrationExports.Order(StringComparer.Ordinal), bypassing.Order(StringComparer.Ordinal));
    }

    [Fact]
    public void TheHandOver_DoesNotPublishTheScriptFunctionsName()
    {
        var published = typeof(FileHandOver)
            .GetFields(BindingFlags.Public | BindingFlags.Static)
            .Where(field => field.IsLiteral || field.IsInitOnly)
            .Where(field => Equals(field.GetValue(null), "downloadFile"))
            .Select(field => field.Name);

        Assert.Empty(published);
    }

    [Fact]
    public void EachOfTheNineAuditedExports_GoesThroughTheHandOver()
    {
        foreach (var (page, method) in AuditedExports)
        {
            var text = File.ReadAllText(Path.Combine(PagesFolder(), page));
            var body = Assert.Single(Methods(text), m => m.Name == method).Body;
            Assert.True(body.Contains("FileHandOver.SendAsync(", StringComparison.Ordinal), $"{page}:{method} does not use the hand-over");
            Assert.False(body.Contains(Literal, StringComparison.Ordinal), $"{page}:{method} calls the script function directly");
        }
    }
}
