using System.Text.RegularExpressions;
using ExchangeAdminWeb.Services;

namespace ExchangeAdminWeb.Tests;

/// <summary>
/// Admin Settings' read-only vault status: the page opens with no connection file, says the file has not been read yet,
/// and opening it reads no file and no stored login and sends no request. The status holds no control.
/// </summary>
public sealed class AdminSettingsVaultStatusTests
{
    [Fact]
    public void ThePage_OpensWithNoConnectionFile_SaysTheFileHasNotBeenReadYet_AndReadsNothing()
    {
        using var harness = new SettingsPageHarness();
        Assert.False(File.Exists(Path.Combine(harness.Root, VaultConnectionSettings.FileName)));

        var page = harness.OpenAdminSettings();
        var text = SettingsPageHarness.RenderedText(page);

        Assert.Contains("Vault: vault-connection.json has not been read yet. It is read at the first secret read after the application starts.",
            text, StringComparison.Ordinal);
        Assert.Equal(0, harness.ConnectionFileReads);
        Assert.Equal(0, harness.StoredLoginReads);
        Assert.Equal(0, harness.RequestsSent);
        Assert.Null(harness.Delinea.LastRead());
    }

    // The status is one line of text with its hover tip, above every pane: no input, no button, no handler.
    [Fact]
    public void TheStatus_IsTextAboveThePanes_WithItsTip_AndHoldsNoControl()
    {
        var source = File.ReadAllText(AuditCategoryFilingTests.FindRepoFile("Components", "Pages", "AdminSettings.razor"));

        var status = Assert.Single(Regex.Matches(source, "<p class=\"adm-vault[^\"]*\"[^>]*>.*?</p>", RegexOptions.Singleline));
        Assert.Contains("title=\"@VaultStatus.Tip\"", status.Value, StringComparison.Ordinal);
        Assert.Contains("@VaultStatus.Of(ConnectionFile, Vault)", status.Value, StringComparison.Ordinal);
        foreach (var control in new[] { "<input", "<button", "<select", "<textarea", "<a ", "@onclick", "@bind", "@onchange", "@oninput" })
            Assert.DoesNotContain(control, status.Value, StringComparison.OrdinalIgnoreCase);

        Assert.True(status.Index < source.IndexOf("<div class=\"adm-tabs\">", StringComparison.Ordinal),
            "the vault status is not above the panes");
        Assert.Equal("The vault connection ships with the application in vault-connection.json and cannot be changed here.", VaultStatus.Tip);
    }
}
