using System.Text.Json;
using ExchangeAdminWeb.Services;
using ExchangeAdminWeb.Services.Storage;
using ExchangeOnlineConfigPage = ExchangeAdminWeb.Components.Pages.ExchangeOnlineConfig;

namespace ExchangeAdminWeb.Tests;

/// <summary>
/// Exchange Online Config's writes - the module status, the connection settings, and the connection pool drain that
/// follows a connection save - each asked through the shared permission as the last step before it is issued. The
/// permission is withdrawn after the save's first ask and before the write, every way it is withdrawn: the policy
/// refused, the circuit's principal replaced, the circuit's revocation mark set while the principal still passes, the
/// store that decides the policy unreadable, another account signed in.
/// </summary>
/// <remarks>
/// The compiled page through <see cref="SettingsPageHarness"/>: the real stores over a temp database, the real audit
/// writer, a pool with nothing pooled. What the administrator sees is read from the page's render tree, held to the
/// renderer's own validity check.
/// </remarks>
public sealed class ExchangeOnlineConfigRecheckBeforeWriteTests : IDisposable
{
    private const string AppId = "6f9619ff-8b86-d011-b42d-00c04fc964ff";
    private const string Denied = "Authorization check failed.";

    private readonly SettingsPageHarness _h = new();

    public void Dispose() => _h.Dispose();

    public static TheoryData<string> Withdrawals => ["denied", "anonymous", "marked", "unreadable", "account"];

    // ---- Module status (SaveModuleStatus) ------------------------------------------------------

    [Theory]
    [MemberData(nameof(Withdrawals))]
    public async Task AStatusSave_WhosePermissionIsWithdrawnBeforeTheWrite_WritesNothing_AndSaysWhy(string how)
    {
        var page = StatusToggled();
        var before = _h.StoredEnablement();
        var writes = CountWrites(_h.EnablementStore);
        WithdrawAtTheRecheck(how);

        await _h.RunAsync(page, "SaveModuleStatus");

        Assert.Equal(before, _h.StoredEnablement());
        Assert.Equal(0, writes());
        var record = Assert.Single(_h.AuditEvents());
        AssertRefusedAtTheRecheck(record, "Module:ExchangeOnline", how, Expected(how, afterAWrite: false));
        Assert.Contains(Expected(how, afterAWrite: false), SettingsPageHarness.RenderedText(page));
    }

    [Fact]
    public async Task AStatusSave_WhosePermissionHolds_IsWrittenOnce()
    {
        var page = StatusToggled();
        var before = _h.StoredEnablement();
        var writes = CountWrites(_h.EnablementStore);

        await _h.RunAsync(page, "SaveModuleStatus");

        Assert.NotEqual(before, _h.StoredEnablement());
        Assert.Equal(1, writes());
        var record = Assert.Single(_h.AuditEvents());
        Assert.Equal("Success", Text(record, "result"));
        Assert.Equal(_h.AdminSam, Text(record, "user"));
    }

    // ---- Connection settings (SaveExoConfig) ---------------------------------------------------

    [Theory]
    [MemberData(nameof(Withdrawals))]
    public async Task AConnectionSave_WhosePermissionIsWithdrawnBeforeTheWrite_WritesNothing_DrainsNothing_AndSaysWhy(string how)
    {
        var page = ConnectionEntered();
        var before = _h.StoredModuleConfig(ExoConnectionPool.ConfigModuleKey);
        var writes = CountWrites(_h.ModuleConfigStore);
        WithdrawAtTheRecheck(how);

        await _h.RunAsync(page, "SaveExoConfig");

        Assert.Equal(before, _h.StoredModuleConfig(ExoConnectionPool.ConfigModuleKey));
        Assert.Equal(0, writes());
        var record = Assert.Single(_h.AuditEvents());
        AssertRefusedAtTheRecheck(record, "ExchangeOnlineConfig", how, Expected(how, afterAWrite: false));
        var shown = SettingsPageHarness.RenderedText(page);
        Assert.Contains(Expected(how, afterAWrite: false), shown);
        Assert.DoesNotContain("configuration saved", shown, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [MemberData(nameof(Withdrawals))]
    public async Task AConnectionSave_WhosePermissionIsWithdrawnAfterTheSave_KeepsTheSave_SaysSo_AndDoesNotDrain(string how)
    {
        var page = ConnectionEntered();
        var drainRead = false;
        // Between the two writes: after the connection save has committed, before the drain is asked for. The drain is
        // the first read of the connection after the save.
        _h.ModuleConfigStore.AfterWrite = () =>
        {
            _h.ModuleConfigStore.BeforeRead = () => drainRead = true;
            Withdraw(how);
        };

        await _h.RunAsync(page, "SaveExoConfig");

        Assert.True(new ModuleConfigRepository(TestConfigStore.Create(_h.Root))
            .TryReadModule(ExoConnectionPool.ConfigModuleKey, out var stored));
        Assert.Equal("contoso.onmicrosoft.com", stored[ExoConnectionPool.ConfigOrganizationKey]);
        Assert.False(drainRead, "the pool was drained after its permission was withdrawn");

        var refusal = Expected(how, afterAWrite: true);
        var shown = SettingsPageHarness.RenderedText(page);
        Assert.Contains("Exchange Online configuration saved.", shown);
        Assert.Contains($"The Exchange Online connection pool was not drained: {refusal}", shown);
        Assert.Contains("Connections opened before the save may still use the previous settings", shown);
        Assert.DoesNotContain("Nothing was written", shown);
        Assert.DoesNotContain("have been drained", shown);

        var records = _h.AuditEvents();
        Assert.Equal(2, records.Count);
        Assert.Equal("ExchangeOnlineConfig", Text(records[0], "section"));
        Assert.Equal("Success", Text(records[0], "result"));
        AssertRefusedAtTheRecheck(records[1], "ExchangeOnlineConfig:ConnectionPool", how,
            SettingsPageHarness.Field<string?>(page, typeof(ExchangeOnlineConfigPage), "statusMessage")!);
    }

    [Fact]
    public async Task AConnectionSave_WhosePermissionHolds_IsWrittenOnce_AndDrains()
    {
        var page = ConnectionEntered();
        var writes = CountWrites(_h.ModuleConfigStore);
        var drainRead = false;
        _h.ModuleConfigStore.AfterWrite = () => _h.ModuleConfigStore.BeforeRead = () => drainRead = true;

        await _h.RunAsync(page, "SaveExoConfig");

        Assert.Equal(1, writes());
        Assert.True(drainRead, "the pool was not drained");
        Assert.Contains("Existing pooled connections have been drained", SettingsPageHarness.RenderedText(page));
        var record = Assert.Single(_h.AuditEvents());
        Assert.Equal("Success", Text(record, "result"));
        Assert.Equal(_h.AdminSam, Text(record, "user"));
    }

    // ---- helpers -------------------------------------------------------------------------------

    private ExchangeOnlineConfigPage StatusToggled()
    {
        var page = _h.OpenExchangeOnlineConfig();
        var enabled = SettingsPageHarness.Field<bool>(page, typeof(ExchangeOnlineConfigPage), "moduleEnabled");
        SettingsPageHarness.SetField(page, typeof(ExchangeOnlineConfigPage), "moduleEnabled", !enabled);
        return page;
    }

    private ExchangeOnlineConfigPage ConnectionEntered()
    {
        var page = _h.OpenExchangeOnlineConfig();
        SettingsPageHarness.SetField(page, typeof(ExchangeOnlineConfigPage), "exoAppId", AppId);
        SettingsPageHarness.SetField(page, typeof(ExchangeOnlineConfigPage), "exoOrganization", "contoso.onmicrosoft.com");
        SettingsPageHarness.SetField(page, typeof(ExchangeOnlineConfigPage), "exoCertSubject", "CN=EXO-Automation");
        return page;
    }

    /// <summary>
    /// Withdraws the permission once the save's first ask has passed, before its second: the principal is replaced
    /// as the first ask's policy is asked (it has read the operator by then), the rest as the second ask's is.
    /// </summary>
    private void WithdrawAtTheRecheck(string how)
    {
        var calls = 0;
        _h.Asking = _ =>
        {
            calls++;
            if (calls == (how is "anonymous" or "account" ? 1 : 2))
                Withdraw(how);
        };
    }

    private void Withdraw(string how)
    {
        switch (how)
        {
            case "denied": _h.AdminAllowed = false; break;
            case "anonymous": _h.RevokeTheCircuit(); break;
            case "marked": _h.MarkTheCircuitRevoked(); break;
            case "unreadable": _h.PermissionStoreUnreadable = true; break;
            case "account": _h.ChangeTheAccount(); break;
            default: throw new ArgumentOutOfRangeException(nameof(how), how, null);
        }
    }

    private static string Expected(string how, bool afterAWrite) => how switch
    {
        "unreadable" => afterAWrite ? AuthorizationRecheck.UnreadableAfterAWrite : AuthorizationRecheck.UnreadableNothingWritten,
        "account" => AuthorizationRecheck.AccountChanged,
        _ => Denied,
    };

    private void AssertRefusedAtTheRecheck(JsonElement record, string section, string how, string error)
    {
        Assert.Equal("Failed", Text(record, "result"));
        Assert.Equal(section, Text(record, "section"));
        Assert.Equal(_h.AdminSam, Text(record, "user"));
        Assert.Equal(how == "account" ? WriteRefusal.AccountChangedStep : WriteRefusal.AuthorizationStep, Text(record, "refusedAt"));
        Assert.False(record.GetProperty("mutationAttempted").GetBoolean());
        Assert.True(record.GetProperty(WriteRefusal.AtRecheckKey).GetBoolean());
        Assert.Equal(error, Text(record, "error"));
    }

    /// <summary>Counts every write <paramref name="store"/> commits from now on.</summary>
    private static Func<int> CountWrites(AttributeEditorHarness.SwitchableStore store)
    {
        var writes = 0;
        var counting = new CountingHook(() => writes++);
        store.BeforeWrite = counting.Arm(store);
        return () => writes;
    }

    // BeforeWrite runs once; this re-arms it on every write, so every write is counted.
    private sealed class CountingHook(Action counted)
    {
        public Action Arm(AttributeEditorHarness.SwitchableStore store) => () =>
        {
            counted();
            store.BeforeWrite = Arm(store);
        };
    }

    private static string Text(JsonElement record, string property) =>
        record.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() ?? "" : "";
}
