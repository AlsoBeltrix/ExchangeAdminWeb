using ExchangeAdminWeb.Services;
using ExchangeAdminWeb.Services.Storage;
using static ExchangeAdminWeb.Tests.SettingsRecheck;
using AdminSettingsPage = ExchangeAdminWeb.Components.Pages.AdminSettings;

namespace ExchangeAdminWeb.Tests;

/// <summary>
/// Admin Settings' saves - module enablement, the extended log level, and the protected principals with the two Secret IDs
/// written after the rules - each write asked through the shared permission as the last step before it is issued. The
/// permission is withdrawn after the save's first ask and before a write, every way it is withdrawn
/// (<see cref="SettingsRecheck.Withdrawals"/>); for the protected principals, also between the rules and each Secret ID.
/// </summary>
public sealed class AdminSettingsRecheckBeforeWriteTests : IDisposable
{
    private const string Module = "MailboxPermissions";
    private const string DirectorySecret = "1234";
    private const string GraphSecret = "5678";

    private readonly SettingsPageHarness _h = new();

    public void Dispose() => _h.Dispose();

    public static TheoryData<string> Ways => Withdrawals;

    private string SecretSection =>
        $"{ProtectedPrincipalService.ProtectedPrincipalsModuleKey}:{_h.ProtectedPrincipals.DirectoryReadSecretKey}";

    private string GraphSecretSection =>
        $"{ProtectedPrincipalService.ProtectedPrincipalsModuleKey}:{_h.ProtectedPrincipals.GraphDirectoryReadSecretKey}";

    // ---- Module enablement (SaveEnablement) ----------------------------------------------------

    [Theory]
    [MemberData(nameof(Ways))]
    public async Task AnEnablementSave_WhosePermissionIsWithdrawnBeforeTheWrite_WritesNothing_AndSaysWhy(string how)
    {
        var page = EnablementToggled();
        var before = _h.StoredEnablement();
        var writes = CountWrites(_h.EnablementStore);
        WithdrawAtTheRecheck(_h, how);

        await _h.RunAsync(page, "SaveEnablement");

        Assert.Equal(before, _h.StoredEnablement());
        Assert.Equal(0, writes());
        Assert.Empty(_h.Navigation.Navigations);
        var record = Assert.Single(_h.AuditEvents());
        AssertRefusedAtTheRecheck(_h, record, "ModuleEnablement", how, Expected(how, afterAWrite: false));
        Assert.Contains(Expected(how, afterAWrite: false), SettingsPageHarness.RenderedText(page));
    }

    [Fact]
    public async Task AnEnablementSave_WhosePermissionHolds_IsWrittenOnce()
    {
        var page = EnablementToggled();
        var before = _h.StoredEnablement();
        var writes = CountWrites(_h.EnablementStore);

        await _h.RunAsync(page, "SaveEnablement");

        Assert.NotEqual(before, _h.StoredEnablement());
        Assert.Equal(1, writes());
        var record = Assert.Single(_h.AuditEvents());
        Assert.Equal("Success", Text(record, "result"));
    }

    // ---- Extended log level (SaveLogLevel) -----------------------------------------------------

    [Theory]
    [MemberData(nameof(Ways))]
    public async Task ALogLevelSave_WhosePermissionIsWithdrawnBeforeTheWrite_WritesNothing_AndSaysWhy(string how)
    {
        var page = LevelChosen();
        var before = _h.StoredLogLevel();
        var writes = CountWrites(_h.LogLevelStore);
        WithdrawAtTheRecheck(_h, how);

        await _h.RunAsync(page, "SaveLogLevel");

        Assert.Equal(before, _h.StoredLogLevel());
        Assert.Equal(0, writes());
        var record = Assert.Single(_h.AuditEvents());
        AssertRefusedAtTheRecheck(_h, record, "ExtendedLogLevel", how, Expected(how, afterAWrite: false));
        Assert.Contains(Expected(how, afterAWrite: false), SettingsPageHarness.RenderedText(page));
    }

    [Fact]
    public async Task ALogLevelSave_WhosePermissionHolds_IsWrittenOnce()
    {
        var page = LevelChosen();
        var writes = CountWrites(_h.LogLevelStore);

        await _h.RunAsync(page, "SaveLogLevel");

        Assert.Equal("Warning", _h.StoredLogLevel());
        Assert.Equal(1, writes());
        Assert.Equal("Success", Text(Assert.Single(_h.AuditEvents()), "result"));
    }

    // Another administrator sets the level while this save's last ask is held: the row's "from" is the level the write
    // replaced, not the one in effect before the ask.
    [Fact]
    public async Task ALogLevelSave_RecordsTheLevelItsWriteReplaced_ChangedElsewhereDuringTheAsk()
    {
        var page = LevelChosen();
        var calls = 0;
        _h.Asking = _ =>
        {
            if (++calls == 2)
                new AppSettingRepository(TestConfigStore.Create(_h.Root)).Set("extended_log_level", "Error");
        };

        await _h.RunAsync(page, "SaveLogLevel");

        Assert.Equal("Warning", _h.StoredLogLevel());
        var record = Assert.Single(_h.AuditEvents());
        Assert.Equal("Success", Text(record, "result"));
        Assert.Equal("Error", Assert.Single(record.GetProperty("removed").EnumerateArray()).GetString());
        Assert.Equal("Warning", Assert.Single(record.GetProperty("added").EnumerateArray()).GetString());
    }

    // The page loaded under one account and the save clicked under another: the row names the account the save's first ask
    // read, and carries the circuit's own address - not one looked up by the page-load account's name.
    [Fact]
    public async Task ALogLevelSave_ClickedUnderAnotherAccount_IsRecordedWithThatAccountAndTheCircuitsAddress()
    {
        var page = LevelChosen();
        _h.ClientInfo.IpAddress = "10.0.0.9";
        _h.ChangeTheAccount();

        await _h.RunAsync(page, "SaveLogLevel");

        var record = Assert.Single(_h.AuditEvents());
        Assert.Equal("Success", Text(record, "result"));
        Assert.Equal("someone-else", Text(record, "user"));
        Assert.Equal("10.0.0.9", Text(record, "ip"));
    }

    // The page loaded under one account and the save clicked under another that is refused at the first ask: the refusal
    // row names the account the ask read, not the page-load account.
    [Fact]
    public async Task ALogLevelSave_RefusedAtTheFirstAskUnderAnotherAccount_IsRecordedUnderThatAccount()
    {
        var page = LevelChosen();
        _h.ClientInfo.IpAddress = "10.0.0.9";
        _h.ChangeTheAccount();
        _h.AdminAllowed = false;

        await _h.RunAsync(page, "SaveLogLevel");

        var record = Assert.Single(_h.AuditEvents());
        Assert.Equal("someone-else", Text(record, "user"));
        Assert.Equal("10.0.0.9", Text(record, "ip"));
    }

    // A first ask that could not establish the account it read names none: the refusal row says Unknown, never the
    // page-load account.
    [Fact]
    public async Task ALogLevelSave_WhoseFirstAskReadNoAccount_IsRecordedUnderUnknown()
    {
        var page = LevelChosen();
        _h.CurrentOperator = new System.Security.Claims.ClaimsPrincipal(new System.Security.Claims.ClaimsIdentity(
            [new System.Security.Claims.Claim(System.Security.Claims.ClaimTypes.Name, "EXAMPLE\\no-account-sid")], "test"));

        await _h.RunAsync(page, "SaveLogLevel");

        var record = Assert.Single(_h.AuditEvents());
        Assert.Equal("Unknown", Text(record, "user"));
    }

    // ---- Protected principals (SaveProtectedPrincipals) ----------------------------------------

    [Theory]
    [MemberData(nameof(Ways))]
    public async Task AProtectedSave_WhosePermissionIsWithdrawnBeforeTheRulesWrite_WritesNothing_AndSaysWhy(string how)
    {
        var page = await RulesAndBothSecretsChanged();
        var rulesBefore = _h.StoredProtectedPrincipals();
        var rulesWrites = CountWrites(_h.ProtectedStore);
        WithdrawAtTheRecheck(_h, how);

        await _h.RunAsync(page, "SaveProtectedPrincipals");

        Assert.Equal(rulesBefore, _h.StoredProtectedPrincipals());
        Assert.Equal(0, rulesWrites());
        Assert.Equal(("", ""), StoredSecrets());
        var record = Assert.Single(_h.AuditEvents());
        AssertRefusedAtTheRecheck(_h, record, "ProtectedPrincipals", how, Expected(how, afterAWrite: false));
        Assert.Contains(Expected(how, afterAWrite: false), SettingsPageHarness.RenderedText(page));
    }

    [Theory]
    [MemberData(nameof(Ways))]
    public async Task AProtectedSave_WhosePermissionIsWithdrawnAfterTheRules_KeepsThem_AndWritesNeitherSecretID(string how)
    {
        var page = await RulesAndBothSecretsChanged();
        var rulesBefore = _h.StoredProtectedPrincipals();
        _h.ProtectedStore.AfterWrite = () => Withdraw(_h, how);

        await _h.RunAsync(page, "SaveProtectedPrincipals");

        Assert.NotEqual(rulesBefore, _h.StoredProtectedPrincipals());
        Assert.Equal(("", ""), StoredSecrets());

        var shown = SettingsPageHarness.RenderedText(page);
        Assert.Contains("The protection rules were saved and are in effect, but the directory-read credential (Delinea Secret ID) was not saved: "
            + Expected(how, afterAWrite: true), shown);
        Assert.Contains("The Graph Directory Read Credential (Delinea Secret ID) was not saved either: it was not attempted.", shown);
        Assert.DoesNotContain("Nothing was written", shown);

        var records = _h.AuditEvents();
        Assert.Equal(2, records.Count);
        Assert.Equal("ProtectedPrincipals", Text(records[0], "section"));
        Assert.Equal("Success", Text(records[0], "result"));
        AssertRefusedAtTheRecheck(_h, records[1], SecretSection, how,
            "The protection rules were saved and are in effect, but the directory-read credential (Delinea Secret ID) was not saved: "
            + Expected(how, afterAWrite: true));
    }

    [Theory]
    [MemberData(nameof(Ways))]
    public async Task AProtectedSave_WhosePermissionIsWithdrawnAfterTheDirectorySecret_KeepsBoth_AndWritesNotTheGraphSecret(string how)
    {
        var page = await RulesAndBothSecretsChanged();
        // The module-config store's next write after the rules is the directory-read Secret ID's.
        _h.ProtectedStore.AfterWrite = () => _h.ModuleConfigStore.AfterWrite = () => Withdraw(_h, how);

        await _h.RunAsync(page, "SaveProtectedPrincipals");

        Assert.Equal((DirectorySecret, ""), StoredSecrets());
        // Each part's outcome: the rules and the directory-read credential saved, the Graph credential not, and why.
        var expected = "The protection rules and the directory-read credential (Delinea Secret ID) were saved and are in effect, "
            + "but the Graph Directory Read Credential (Delinea Secret ID) was not saved: "
            + Expected(how, afterAWrite: true);
        Assert.Contains(expected, SettingsPageHarness.RenderedText(page));

        var records = _h.AuditEvents();
        Assert.Equal(3, records.Count);
        Assert.Equal("Success", Text(records[0], "result"));
        Assert.Equal(SecretSection, Text(records[1], "section"));
        Assert.Equal("Success", Text(records[1], "result"));
        AssertRefusedAtTheRecheck(_h, records[2], GraphSecretSection, how, expected);
    }

    // The directory-read credential's write refused and the Graph credential's saved: the message says both.
    [Fact]
    public async Task AProtectedSave_WhoseDirectorySecretFails_AndGraphSecretSaves_SaysTheGraphSecretWasSaved()
    {
        var page = await RulesAndBothSecretsChanged();
        // Changed elsewhere after the page loaded it: the page's own write of it is refused as a concurrent change.
        _h.ProtectedStore.AfterWrite = () => _h.ModuleConfig.UpdateModuleValues(ProtectedPrincipalService.ProtectedPrincipalsModuleKey,
            new Dictionary<string, string> { [_h.ProtectedPrincipals.DirectoryReadSecretKey] = "999" });

        await _h.RunAsync(page, "SaveProtectedPrincipals");

        Assert.Equal(("999", GraphSecret), StoredSecrets());
        var shown = SettingsPageHarness.RenderedText(page);
        Assert.Contains("The protection rules were saved and are in effect, but the directory-read credential (Delinea Secret ID) was not saved: "
            + "it was changed after this page loaded it - by another administrator, or on the other instance. Reload the page and re-apply your change."
            + " The Graph Directory Read Credential (Delinea Secret ID) was saved.", shown);
    }

    [Fact]
    public async Task AProtectedSave_WhosePermissionHolds_WritesTheRulesAndBothSecretIDsOnce()
    {
        var page = await RulesAndBothSecretsChanged();
        var rulesWrites = CountWrites(_h.ProtectedStore);

        await _h.RunAsync(page, "SaveProtectedPrincipals");

        Assert.Equal(1, rulesWrites());
        Assert.Equal((DirectorySecret, GraphSecret), StoredSecrets());
        Assert.Contains("Protected principals saved.", SettingsPageHarness.RenderedText(page));
        Assert.All(_h.AuditEvents(), record => Assert.Equal("Success", Text(record, "result")));
        Assert.Equal(3, _h.AuditEvents().Count);
    }

    // ---- every row of a save names the account its first ask read, with that account's address ------------------

    public static TheoryData<string> Saves => ["SaveEnablement", "SaveLogLevel", "SaveProtectedPrincipals"];

    public static TheoryData<string, bool, bool> SavesWithNoCircuitAddress
    {
        get
        {
            var data = new TheoryData<string, bool, bool>();
            foreach (var save in Saves)
            {
                data.Add(save, true, false);
                data.Add(save, false, false);
                data.Add(save, false, true);
            }
            return data;
        }
    }

    private async Task<AdminSettingsPage> PageFor(string save) => save switch
    {
        "SaveEnablement" => EnablementToggled(),
        "SaveLogLevel" => LevelChosen(),
        _ => await RulesAndBothSecretsChanged(),
    };

    // The page opened under one account and the save clicked under another, who is allowed: every row names the account
    // that clicked.
    [Theory]
    [MemberData(nameof(Saves))]
    public async Task AnAllowedSave_ClickedUnderAnotherAccount_IsRecordedUnderTheAccountThatClicked(string save)
    {
        var page = await PageFor(save);
        SettingsClickActorCases.OpenedByAnotherAccount(_h, page, typeof(AdminSettingsPage));

        await _h.RunAsync(page, save);

        Assert.All(_h.AuditEvents(), record => Assert.Equal("Success", Text(record, "result")));
        SettingsClickActorCases.AssertEveryRowNames(_h.AuditEvents(), ClickActorCases.Clicker, ClickActorCases.CircuitAddress);
    }

    // With no circuit address, each account has its own: every row, allowed or refused, carries the address of the account
    // that clicked; with no account read, Unknown, never the page-opener's.
    [Theory]
    [MemberData(nameof(SavesWithNoCircuitAddress))]
    public async Task ASaveWithNoCircuitAddress_CarriesTheAddressOfTheAccountItNames(string save, bool allowed, bool readNoAccount)
    {
        var page = await PageFor(save);
        SettingsClickActorCases.OpenedByAnotherAccount(_h, page, typeof(AdminSettingsPage), noCircuitAddress: true);
        if (readNoAccount)
            SettingsClickActorCases.SignInWithoutAnAccountSid(_h);
        _h.AdminAllowed = allowed;

        await _h.RunAsync(page, save);

        Assert.All(_h.AuditEvents(), record => Assert.Equal(allowed ? "Success" : "Failed", Text(record, "result")));
        SettingsClickActorCases.AssertEveryRowNames(_h.AuditEvents(), readNoAccount ? null : ClickActorCases.Clicker,
            readNoAccount ? "Unknown" : ClickActorCases.ClickerAddress);
    }

    // The save's ask before its write refuses after the circuit came to hold yet another account: the refusal is recorded
    // under the account that clicked, with its address.
    [Theory]
    [MemberData(nameof(Saves))]
    public async Task ARefusalAtALaterAsk_AfterTheAccountChangedAgain_IsRecordedUnderTheAccountThatClicked(string save)
    {
        var page = await PageFor(save);
        SettingsClickActorCases.OpenedByAnotherAccount(_h, page, typeof(AdminSettingsPage), noCircuitAddress: true);
        SettingsClickActorCases.AnotherAccountAfterTheFirstAsk(_h);

        await _h.RunAsync(page, save);

        Assert.Equal(WriteRefusal.AccountChangedStep, Text(Assert.Single(_h.AuditEvents()), "refusedAt"));
        SettingsClickActorCases.AssertEveryRowNames(_h.AuditEvents(), ClickActorCases.Clicker, ClickActorCases.ClickerAddress);
    }

    // A signed-in account whose name throws when read: the save completes as it would have, nothing escapes the handler,
    // and its rows name no account rather than the page-opener.
    [Theory]
    [MemberData(nameof(Saves))]
    public async Task AnAccountWhoseNameThrows_SavesAsItWouldHave_AndNamesNoAccount(string save)
    {
        var page = await PageFor(save);
        SettingsClickActorCases.OpenedByAnotherAccount(_h, page, typeof(AdminSettingsPage));
        SettingsClickActorCases.SignInWithANameThatThrows(_h);

        await _h.RunAsync(page, save);

        Assert.All(_h.AuditEvents(), record => Assert.Equal("Success", Text(record, "result")));
        SettingsClickActorCases.AssertEveryRowNames(_h.AuditEvents(), null, ClickActorCases.CircuitAddress);
    }

    // ---- helpers -------------------------------------------------------------------------------

    private AdminSettingsPage EnablementToggled()
    {
        var page = _h.OpenAdminSettings();
        var enablement = SettingsPageHarness.Field<Dictionary<string, bool>>(page, typeof(AdminSettingsPage), "moduleEnablement");
        enablement[Module] = !enablement[Module];
        return page;
    }

    private AdminSettingsPage LevelChosen()
    {
        var page = _h.OpenAdminSettings();
        SettingsPageHarness.SetField(page, typeof(AdminSettingsPage), "selectedLogLevel", "Warning");
        return page;
    }

    private async Task<AdminSettingsPage> RulesAndBothSecretsChanged()
    {
        var page = _h.OpenAdminSettings();
        SettingsPageHarness.SetField(page, typeof(AdminSettingsPage), "ppNewPattern", "svc-audit-*");
        await _h.RunAsync(page, "AddPpPattern");
        SettingsPageHarness.SetField(page, typeof(AdminSettingsPage), "ppDirectoryReadSecretId", DirectorySecret);
        SettingsPageHarness.SetField(page, typeof(AdminSettingsPage), "ppGraphReadSecretId", GraphSecret);
        return page;
    }

    private (string Directory, string Graph) StoredSecrets()
    {
        // A store that could not be read answers empty: it must fail here, never pass as "neither Secret ID written".
        Assert.True(new ModuleConfigRepository(TestConfigStore.Create(_h.Root))
            .TryReadModule(ProtectedPrincipalService.ProtectedPrincipalsModuleKey, out var stored), "the stored Secret IDs could not be read");
        return (stored?.GetValueOrDefault(_h.ProtectedPrincipals.DirectoryReadSecretKey) ?? "",
            stored?.GetValueOrDefault(_h.ProtectedPrincipals.GraphDirectoryReadSecretKey) ?? "");
    }
}
