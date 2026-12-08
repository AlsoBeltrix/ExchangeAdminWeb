using System.Text.RegularExpressions;

namespace ExchangeAdminWeb.Tests;

/// <summary>
/// The application reads no Delinea configuration key and carries nothing of the old vault login; and the help the owner
/// opens - Module Config's notice, Admin Settings and the catalog's field help - names the vault as it is.
/// </summary>
public sealed class PlatformOnlySourceTests
{
    private static readonly string[] SkippedFolders =
        ["bin", "obj", ".git", ".vs", "TestResults", "node_modules", "_not_for_github", "ExchangeAdminWeb.Tests"];

    private static string RepoRoot() =>
        Path.GetDirectoryName(AuditCategoryFilingTests.FindRepoFile("ExchangeAdminWeb.csproj"))!;

    // Every non-test .cs and .razor file of the application.
    private static IEnumerable<string> ApplicationSources(string root)
    {
        var pending = new Stack<string>([root]);
        while (pending.Count > 0)
        {
            var folder = pending.Pop();
            foreach (var sub in Directory.GetDirectories(folder))
            {
                if (!SkippedFolders.Contains(Path.GetFileName(sub), StringComparer.OrdinalIgnoreCase))
                    pending.Push(sub);
            }

            foreach (var file in Directory.GetFiles(folder))
            {
                var extension = Path.GetExtension(file);
                if (extension.Equals(".cs", StringComparison.OrdinalIgnoreCase) || extension.Equals(".razor", StringComparison.OrdinalIgnoreCase))
                    yield return file;
            }
        }
    }

    // A configuration read of the Delinea section in any form. The bare string "Delinea" as a log or trace category is
    // not a configuration read.
    private static readonly Regex DelineaConfigurationRead = new(
        "\"Delinea:|GetSection\\(\\s*\"Delinea|GetRequiredSection\\(\\s*\"Delinea|GetValue<[^>]*>\\(\\s*\"Delinea|Bind\\(\\s*\"Delinea|\\[\\s*\"Delinea\"\\s*\\]",
        RegexOptions.Compiled);

    private static readonly Regex OldVaultMarks = new(
        @"PlatformCutover|UsesPlatformVault|\(Delinea Platform\)|sdk-client-|api/v1/secrets|\bVaultSettings\b",
        RegexOptions.Compiled);

    [Fact]
    public void NoApplicationSource_ReadsADelineaSetting_OrCarriesTheOldVaultLogin()
    {
        var root = RepoRoot();
        Assert.False(File.Exists(Path.Combine(root, "Services", "VaultSettings.cs")), "Services/VaultSettings.cs exists");

        var offenders = new List<string>();
        var scanned = 0;
        foreach (var file in ApplicationSources(root))
        {
            scanned++;
            var text = File.ReadAllText(file);
            foreach (Match match in DelineaConfigurationRead.Matches(text))
                offenders.Add($"{Path.GetRelativePath(root, file)}: {match.Value}");
            foreach (Match match in OldVaultMarks.Matches(text))
                offenders.Add($"{Path.GetRelativePath(root, file)}: {match.Value}");
        }

        Assert.True(scanned > 100, $"only {scanned} source files were found - the walk is wrong");
        Assert.Empty(offenders);
    }

    [Fact]
    public void ThePagesTheOwnerOpens_AndTheCatalogsHelp_DoNotSaySecretServer()
    {
        foreach (var segments in new[]
                 {
                     new[] { "Components", "Pages", "ModuleConfig.razor" },
                     new[] { "Components", "Pages", "AdminSettings.razor" },
                     new[] { "Modules", "ModuleCatalog.cs" },
                 })
        {
            var text = File.ReadAllText(AuditCategoryFilingTests.FindRepoFile(segments));
            Assert.DoesNotContain("Secret Server", text, StringComparison.OrdinalIgnoreCase);
        }
    }

    [Fact]
    public void TheModuleConfigNotice_IsAtMostThreeShortSentences_UnderThreeHundredFiftyCharacters()
    {
        var page = File.ReadAllText(AuditCategoryFilingTests.FindRepoFile("Components", "Pages", "ModuleConfig.razor"));
        var notice = Regex.Match(page, "<small><strong>Delinea Platform:</strong>(?<rest>.*?)</small>", RegexOptions.Singleline);
        Assert.True(notice.Success, "the Module Config notice is not where this test looks for it");

        var text = "Delinea Platform:" + Regex.Replace(notice.Groups["rest"].Value, "<[^>]+>", "");
        Assert.True(text.Length < 350, $"the notice is {text.Length} characters");
        var sentences = Regex.Matches(text, @"[.!?](\s|$)").Count;
        Assert.InRange(sentences, 1, 3);
    }
}
