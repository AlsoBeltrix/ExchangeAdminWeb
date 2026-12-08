using System.Text.Json;
using ExchangeAdminWeb.Services;
using ExchangeAdminWeb.Services.Storage;
using AdminSettingsPage = ExchangeAdminWeb.Components.Pages.AdminSettings;

namespace ExchangeAdminWeb.Tests;

/// <summary>
/// The audit rows the Protected Principals pane writes for its two Directory Read credential IDs name the key that
/// was written: the Platform key. No row names the declared key, which this build neither writes nor reads.
/// The compiled page through <see cref="SettingsPageHarness"/>; no directory, vault or Graph.
/// </summary>
public sealed class AdminSettingsSecretAuditKeyTests : IDisposable
{
    private const string Cfo = "cfo@contoso.com";
    private const string Ceo = "ceo@contoso.com";
    private const string Section = "ProtectedPrincipals:" + StoredKey.DirectoryRead;
    private const string GraphSection = "ProtectedPrincipals:" + StoredKey.GraphDirectoryRead;
    private const string OldSection = "ProtectedPrincipals:DirectoryReadSecretId";
    private const string OldGraphSection = "ProtectedPrincipals:GraphDirectoryReadSecretId";

    private readonly SettingsPageHarness _h;

    public AdminSettingsSecretAuditKeyTests()
    {
        _h = new SettingsPageHarness();
        new ProtectedPrincipalRepository(TestConfigStore.Create(_h.Root)).Save(new ProtectedPrincipalData([Cfo, Ceo], [], [], [], []));
    }

    public void Dispose() => _h.Dispose();

    private static string Text(JsonElement record, string property) =>
        record.TryGetProperty(property, out var value) ? value.GetString() ?? "" : "";

    private static string[] Names(JsonElement record, string property) =>
        record.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.Array
            ? value.EnumerateArray().Select(v => v.GetString() ?? "").ToArray()
            : [];

    private AdminSettingsPage OpenWithBothIdsTyped()
    {
        var page = _h.OpenAdminSettings();
        Assert.True(SettingsPageHarness.Field<List<string>>(page, typeof(AdminSettingsPage), "ppUsers").Remove(Ceo));
        SettingsPageHarness.SetField(page, typeof(AdminSettingsPage), "ppDirectoryReadSecretId", "7001");
        SettingsPageHarness.SetField(page, typeof(AdminSettingsPage), "ppGraphReadSecretId", "7002");
        return page;
    }

    [Fact]
    public async Task AChangedId_IsRecordedUnderTheKeyThatWasWritten()
    {
        var page = OpenWithBothIdsTyped();

        await _h.RunAsync(page, "SaveProtectedPrincipals");

        var stored = _h.ModuleConfig.GetModuleConfig(ProtectedPrincipalService.ProtectedPrincipalsModuleKey);
        Assert.Equal(
            new[] { StoredKey.DirectoryRead + "=7001", StoredKey.GraphDirectoryRead + "=7002" },
            stored.OrderBy(p => p.Key, StringComparer.Ordinal).Select(p => p.Key + "=" + p.Value));

        var records = _h.AuditEvents();
        var secret = Assert.Single(records, r => Text(r, "section") == Section);
        Assert.Equal("Success", Text(secret, "result"));
        Assert.Equal(["7001"], Names(secret, "added"));
        var graph = Assert.Single(records, r => Text(r, "section") == GraphSection);
        Assert.Equal("Success", Text(graph, "result"));
        Assert.Equal(["7002"], Names(graph, "added"));
        Assert.Equal(3, records.Count); // the rules, and one row for each ID
        Assert.DoesNotContain(records, r => Text(r, "section") is OldSection or OldGraphSection);
    }

    // A value changed elsewhere between the save's check and its write: each ID's write is refused, under its own key.
    [Fact]
    public async Task ARefusedIdSave_IsRecordedUnderTheKeyItWouldHaveWritten()
    {
        var page = OpenWithBothIdsTyped();
        _h.ProtectedStore.BeforeWrite = () => new ModuleConfigRepository(TestConfigStore.Create(_h.Root)).SaveModule(
            ProtectedPrincipalService.ProtectedPrincipalsModuleKey,
            new Dictionary<string, string>
            {
                [_h.ProtectedPrincipals.DirectoryReadSecretKey] = "88",
                [_h.ProtectedPrincipals.GraphDirectoryReadSecretKey] = "89",
            });

        await _h.RunAsync(page, "SaveProtectedPrincipals");

        var records = _h.AuditEvents();
        var secret = Assert.Single(records, r => Text(r, "section") == Section);
        Assert.Equal("ConcurrentChange", Text(secret, "refusedAt"));
        var graph = Assert.Single(records, r => Text(r, "section") == GraphSection);
        Assert.Equal("ConcurrentChange", Text(graph, "refusedAt"));
        Assert.DoesNotContain(records, r => Text(r, "section") is OldSection or OldGraphSection);
    }

    // A write that throws after the rules were saved: the failed row names the key too.
    [Fact]
    public async Task AnIdSaveThatThrows_IsRecordedUnderTheKeyItWouldHaveWritten()
    {
        var page = OpenWithBothIdsTyped();
        _h.ProtectedStore.BeforeWrite = () => _h.ModuleConfigStore.WritesFail = true;

        await _h.RunAsync(page, "SaveProtectedPrincipals");
        _h.ModuleConfigStore.WritesFail = false;

        var records = _h.AuditEvents();
        Assert.Equal("Failed", Text(Assert.Single(records, r => Text(r, "section") == Section), "result"));
        Assert.Equal("Failed", Text(Assert.Single(records, r => Text(r, "section") == GraphSection), "result"));
        Assert.DoesNotContain(records, r => Text(r, "section") is OldSection or OldGraphSection);
    }
}
