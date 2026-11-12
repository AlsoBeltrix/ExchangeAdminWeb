using System.Text.Json;
using ExchangeAdminWeb.Services;
using ExchangeAdminWeb.Services.Storage;
using AdminSettingsPage = ExchangeAdminWeb.Components.Pages.AdminSettings;

namespace ExchangeAdminWeb.Tests;

/// <summary>
/// The audit rows the Protected Principals pane writes for its two Directory Read credential IDs name the key that
/// was written. PlatformCutover: on an instance that is on the Delinea Platform that is the Platform counterpart, and
/// the rows used to name the old vault's key whichever was written. On an old-vault instance the rows are what they were.
/// The compiled page through <see cref="SettingsPageHarness"/>; no directory, vault or Graph.
/// </summary>
public sealed class AdminSettingsSecretAuditKeyTests : IDisposable
{
    private const string Cfo = "cfo@contoso.com";
    private const string Ceo = "ceo@contoso.com";
    private const string OldSection = "ProtectedPrincipals:DirectoryReadSecretId";
    private const string OldGraphSection = "ProtectedPrincipals:GraphDirectoryReadSecretId";

    private SettingsPageHarness? _h;

    public void Dispose() => _h?.Dispose();

    private SettingsPageHarness Harness(bool platform)
    {
        _h = new SettingsPageHarness(platform: platform);
        new ProtectedPrincipalRepository(TestConfigStore.Create(_h.Root)).Save(new ProtectedPrincipalData([Cfo, Ceo], [], [], [], []));
        return _h;
    }

    private static string Section(bool platform) => platform ? "ProtectedPrincipals:PlatformDirectoryReadSecretId" : OldSection;

    private static string GraphSection(bool platform) => platform ? "ProtectedPrincipals:PlatformGraphDirectoryReadSecretId" : OldGraphSection;

    private static string Text(JsonElement record, string property) =>
        record.TryGetProperty(property, out var value) ? value.GetString() ?? "" : "";

    private static string[] Names(JsonElement record, string property) =>
        record.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.Array
            ? value.EnumerateArray().Select(v => v.GetString() ?? "").ToArray()
            : [];

    private static AdminSettingsPage OpenWithBothIdsTyped(SettingsPageHarness h)
    {
        var page = h.OpenAdminSettings();
        Assert.True(SettingsPageHarness.Field<List<string>>(page, typeof(AdminSettingsPage), "ppUsers").Remove(Ceo));
        SettingsPageHarness.SetField(page, typeof(AdminSettingsPage), "ppDirectoryReadSecretId", "7001");
        SettingsPageHarness.SetField(page, typeof(AdminSettingsPage), "ppGraphReadSecretId", "7002");
        return page;
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AChangedId_IsRecordedUnderTheKeyThatWasWritten(bool platform)
    {
        var h = Harness(platform);
        var page = OpenWithBothIdsTyped(h);

        await h.RunAsync(page, "SaveProtectedPrincipals");

        var stored = h.ModuleConfig.GetModuleConfig(ProtectedPrincipalService.ProtectedPrincipalsModuleKey);
        Assert.Equal(
            platform
                ? new[] { "PlatformDirectoryReadSecretId=7001", "PlatformGraphDirectoryReadSecretId=7002" }
                : new[] { "DirectoryReadSecretId=7001", "GraphDirectoryReadSecretId=7002" },
            stored.OrderBy(p => p.Key, StringComparer.Ordinal).Select(p => p.Key + "=" + p.Value));

        var records = h.AuditEvents();
        var secret = Assert.Single(records, r => Text(r, "section") == Section(platform));
        Assert.Equal("Success", Text(secret, "result"));
        Assert.Equal(["7001"], Names(secret, "added"));
        var graph = Assert.Single(records, r => Text(r, "section") == GraphSection(platform));
        Assert.Equal("Success", Text(graph, "result"));
        Assert.Equal(["7002"], Names(graph, "added"));
        Assert.Equal(3, records.Count); // the rules, and one row for each ID
        if (platform)
            Assert.DoesNotContain(records, r => Text(r, "section") is OldSection or OldGraphSection);
    }

    // A value changed elsewhere between the save's check and its write: each ID's write is refused, under its own key.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ARefusedIdSave_IsRecordedUnderTheKeyItWouldHaveWritten(bool platform)
    {
        var h = Harness(platform);
        var page = OpenWithBothIdsTyped(h);
        h.ProtectedStore.BeforeWrite = () => new ModuleConfigRepository(TestConfigStore.Create(h.Root)).SaveModule(
            ProtectedPrincipalService.ProtectedPrincipalsModuleKey,
            new Dictionary<string, string>
            {
                [h.ProtectedPrincipals.DirectoryReadSecretKey] = "88",
                [h.ProtectedPrincipals.GraphDirectoryReadSecretKey] = "89",
            });

        await h.RunAsync(page, "SaveProtectedPrincipals");

        var records = h.AuditEvents();
        var secret = Assert.Single(records, r => Text(r, "section") == Section(platform));
        Assert.Equal("ConcurrentChange", Text(secret, "refusedAt"));
        var graph = Assert.Single(records, r => Text(r, "section") == GraphSection(platform));
        Assert.Equal("ConcurrentChange", Text(graph, "refusedAt"));
        if (platform)
            Assert.DoesNotContain(records, r => Text(r, "section") is OldSection or OldGraphSection);
    }

    // A write that throws after the rules were saved: the failed row names the key too.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AnIdSaveThatThrows_IsRecordedUnderTheKeyItWouldHaveWritten(bool platform)
    {
        var h = Harness(platform);
        var page = OpenWithBothIdsTyped(h);
        h.ProtectedStore.BeforeWrite = () => h.ModuleConfigStore.WritesFail = true;

        await h.RunAsync(page, "SaveProtectedPrincipals");
        h.ModuleConfigStore.WritesFail = false;

        var records = h.AuditEvents();
        Assert.Equal("Failed", Text(Assert.Single(records, r => Text(r, "section") == Section(platform)), "result"));
        Assert.Equal("Failed", Text(Assert.Single(records, r => Text(r, "section") == GraphSection(platform)), "result"));
        if (platform)
            Assert.DoesNotContain(records, r => Text(r, "section") is OldSection or OldGraphSection);
    }
}
