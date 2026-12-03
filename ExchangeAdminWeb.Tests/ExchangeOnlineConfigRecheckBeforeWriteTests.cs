using ExchangeAdminWeb.Services;
using ExchangeAdminWeb.Services.Storage;
using static ExchangeAdminWeb.Tests.SettingsRecheck;
using ExchangeOnlineConfigPage = ExchangeAdminWeb.Components.Pages.ExchangeOnlineConfig;

namespace ExchangeAdminWeb.Tests;

/// <summary>
/// Exchange Online Config's writes - the module status, the connection settings, and the connection pool drain that
/// follows a connection save - each asked through the shared permission as the last step before it is issued. The
/// permission is withdrawn after the save's first ask and before the write, every way it is withdrawn
/// (<see cref="SettingsRecheck.Withdrawals"/>).
/// </summary>
/// <remarks>
/// The compiled page through <see cref="SettingsPageHarness"/>: the real stores over a temp database, the real audit
/// writer, a pool with nothing pooled. What the administrator sees is read from the page's render tree, held to the
/// renderer's own validity check.
/// </remarks>
public sealed class ExchangeOnlineConfigRecheckBeforeWriteTests : IDisposable
{
    private const string AppId = "6f9619ff-8b86-d011-b42d-00c04fc964ff";

    private readonly SettingsPageHarness _h = new();

    public void Dispose() => _h.Dispose();

    public static TheoryData<string> Ways => Withdrawals;

    // ---- Module status (SaveModuleStatus) ------------------------------------------------------

    [Theory]
    [MemberData(nameof(Ways))]
    public async Task AStatusSave_WhosePermissionIsWithdrawnBeforeTheWrite_WritesNothing_AndSaysWhy(string how)
    {
        var page = StatusToggled();
        var before = _h.StoredEnablement();
        var writes = CountWrites(_h.EnablementStore);
        WithdrawAtTheRecheck(_h, how);

        await _h.RunAsync(page, "SaveModuleStatus");

        Assert.Equal(before, _h.StoredEnablement());
        Assert.Equal(0, writes());
        var record = Assert.Single(_h.AuditEvents());
        AssertRefusedAtTheRecheck(_h, record, "Module:ExchangeOnline", how, Expected(how, afterAWrite: false));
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
    [MemberData(nameof(Ways))]
    public async Task AConnectionSave_WhosePermissionIsWithdrawnBeforeTheWrite_WritesNothing_DrainsNothing_AndSaysWhy(string how)
    {
        var page = ConnectionEntered();
        var before = _h.StoredModuleConfig(ExoConnectionPool.ConfigModuleKey);
        var writes = CountWrites(_h.ModuleConfigStore);
        WithdrawAtTheRecheck(_h, how);

        await _h.RunAsync(page, "SaveExoConfig");

        Assert.Equal(before, _h.StoredModuleConfig(ExoConnectionPool.ConfigModuleKey));
        Assert.Equal(0, writes());
        var record = Assert.Single(_h.AuditEvents());
        AssertRefusedAtTheRecheck(_h, record, "ExchangeOnlineConfig", how, Expected(how, afterAWrite: false));
        var shown = SettingsPageHarness.RenderedText(page);
        Assert.Contains(Expected(how, afterAWrite: false), shown);
        Assert.DoesNotContain("configuration saved", shown, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [MemberData(nameof(Ways))]
    public async Task AConnectionSave_WhosePermissionIsWithdrawnAfterTheSave_KeepsTheSave_SaysSo_AndDoesNotDrain(string how)
    {
        var page = ConnectionEntered();
        var drainRead = false;
        // Between the two writes: after the connection save has committed, before the drain is asked for. The drain is
        // the first read of the connection after the save.
        _h.ModuleConfigStore.AfterWrite = () =>
        {
            _h.ModuleConfigStore.BeforeRead = () => drainRead = true;
            Withdraw(_h, how);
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
        AssertRefusedAtTheRecheck(_h, records[1], "ExchangeOnlineConfig:ConnectionPool", how,
            SettingsPageHarness.Field<string?>(page, typeof(ExchangeOnlineConfigPage), "statusMessage")!);
        // Filed as a drain, so a filter on the drain's action finds it; the save's own row stays the settings change it was.
        Assert.Equal("DrainConnectionPool", Text(records[1], "action"));
        Assert.Equal("UpdateSectionAccess", Text(records[0], "action"));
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

    // The page loaded under one account and the save clicked under another: the row names the account the save's first ask
    // read, and carries the circuit's own address.
    [Fact]
    public async Task AConnectionSave_ClickedUnderAnotherAccount_IsRecordedWithThatAccountAndTheCircuitsAddress()
    {
        var page = ConnectionEntered();
        _h.ClientInfo.IpAddress = "10.0.0.9";
        _h.ChangeTheAccount();

        await _h.RunAsync(page, "SaveExoConfig");

        var record = _h.AuditEvents()[0];
        Assert.Equal("Success", Text(record, "result"));
        Assert.Equal("someone-else", Text(record, "user"));
        Assert.Equal("10.0.0.9", Text(record, "ip"));
    }

    // The page loaded under one account and the save clicked under another that is refused at the first ask: the refusal
    // row names the account the ask read.
    [Fact]
    public async Task AConnectionSave_RefusedAtTheFirstAskUnderAnotherAccount_IsRecordedUnderThatAccount()
    {
        var page = ConnectionEntered();
        _h.ClientInfo.IpAddress = "10.0.0.9";
        _h.ChangeTheAccount();
        _h.AdminAllowed = false;

        await _h.RunAsync(page, "SaveExoConfig");

        var record = Assert.Single(_h.AuditEvents());
        Assert.Equal("someone-else", Text(record, "user"));
        Assert.Equal("10.0.0.9", Text(record, "ip"));
    }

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
}
