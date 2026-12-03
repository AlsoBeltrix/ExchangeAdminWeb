using ExchangeAdminWeb.Authorization;
using ExchangeAdminWeb.Services;
using ExchangeAdminWeb.Services.Storage;
using Microsoft.AspNetCore.Components;
using static ExchangeAdminWeb.Tests.SettingsRecheck;
using ModuleConfigPage = ExchangeAdminWeb.Components.Pages.ModuleConfig;

namespace ExchangeAdminWeb.Tests;

/// <summary>
/// Module Configuration's five saves - the configuration values, the module's status, section access with the group display
/// names written after it, the module admins, and the attribute allowlist - each write asked through the shared permission
/// as the last step before it is issued. The permission is withdrawn after the save's first ask and before a write, every
/// way it is withdrawn (<see cref="SettingsRecheck.Withdrawals"/>); for section access also between the grants and the
/// names; and for the two saves a module admin may make, the Admin Settings policy is withdrawn at the write's ask with the
/// module admin grant decided on the directory's answer.
/// </summary>
/// <remarks>
/// The compiled page through <see cref="SettingsPageHarness"/>: the real stores over a temp database, the real audit writer,
/// the group lookups and the module admin grant's directory answered by stand-ins. What the administrator sees is read from
/// the page's render tree, held to the renderer's own validity check.
/// </remarks>
public sealed class ModuleConfigRecheckBeforeWriteTests : IDisposable
{
    private const string Module = "MailboxPermissions";
    private const string ConfigKey = "DelineaSecretId";
    private const string NewGroup = "S-1-5-21-1000-2000-3000-4001";
    private const string ConfigDenied = "You are not authorized to configure this module.";
    private const string StatusDenied = "Only global admins can change module status.";
    private const string AccessDenied = "Only global admins can change section access.";
    private const string AdminsDenied = "Only global admins can assign module admins.";
    private const string AllowlistDenied = "You are not authorized to save the attribute allowlist.";

    private readonly SettingsPageHarness _h = new();

    public ModuleConfigRecheckBeforeWriteTests() => _h.GroupDirectory.Answer = SettingsPageHarness.StandInDirectory.Group;

    public void Dispose() => _h.Dispose();

    public static TheoryData<string> Ways => Withdrawals;

    public static TheoryData<string> DirectoryAnswers => ["confirmed", "disabled", "unavailable"];

    // ---- Configuration values (SaveConfigAsync) ------------------------------------------------

    [Theory]
    [MemberData(nameof(Ways))]
    public async Task AConfigSave_WhosePermissionIsWithdrawnBeforeTheWrite_WritesNothing_AndSaysWhy(string how)
    {
        var page = ConfigEntered();
        var before = _h.StoredModuleConfig(Module);
        var writes = CountWrites(_h.ModuleConfigStore);
        WithdrawAtTheRecheck(_h, how);

        await _h.RunAsync(page, "SaveConfigAsync");

        Assert.Equal(before, _h.StoredModuleConfig(Module));
        Assert.Equal(0, writes());
        var record = Assert.Single(_h.AuditEvents());
        AssertRefusedAtTheRecheck(_h, record, $"ModuleConfig:{Module}", how, Expected(how, afterAWrite: false, ConfigDenied));
        Assert.Contains(Expected(how, afterAWrite: false, ConfigDenied), SettingsPageHarness.RenderedText(page));
    }

    [Fact]
    public async Task AConfigSave_WhosePermissionHolds_IsWrittenOnce()
    {
        var page = ConfigEntered();
        var writes = CountWrites(_h.ModuleConfigStore);

        await _h.RunAsync(page, "SaveConfigAsync");

        Assert.Contains("4242", _h.StoredModuleConfig(Module), StringComparison.Ordinal);
        Assert.Equal(1, writes());
        var record = Assert.Single(_h.AuditEvents());
        Assert.Equal("Success", Text(record, "result"));
        Assert.Equal(_h.AdminSam, Text(record, "user"));
    }

    // The Admin Settings policy withdrawn at the write's ask; the module admin grant decided there, on the directory's
    // answer: confirmed - saved; refused - not, said as the denial; not had - not, said as a check that could not be made.
    [Theory]
    [MemberData(nameof(DirectoryAnswers))]
    public async Task AConfigSave_WhosePolicyIsWithdrawnAtTheRecheck_IsDecidedOnTheModuleAdminGrant(string directory)
    {
        GrantTheModuleAdminDecidedBy(directory);
        var page = ConfigEntered();
        var before = _h.StoredModuleConfig(Module);
        WithdrawAtTheRecheck(_h, "denied");

        await _h.RunAsync(page, "SaveConfigAsync");

        var record = Assert.Single(_h.AuditEvents());
        if (directory == "confirmed")
        {
            Assert.Contains("4242", _h.StoredModuleConfig(Module), StringComparison.Ordinal);
            Assert.Equal("Success", Text(record, "result"));
            return;
        }

        Assert.Equal(before, _h.StoredModuleConfig(Module));
        var expected = directory == "disabled" ? ConfigDenied : AuthorizationRecheck.UnreadableNothingWritten;
        AssertRefusedAtTheRecheck(_h, record, $"ModuleConfig:{Module}", "denied", expected);
        Assert.Contains(expected, SettingsPageHarness.RenderedText(page));
    }

    // The module admin grant decided at the write's ask waits for the directory, and the module's admin groups change
    // during that wait: the answer is held against the groups as they are after it. The only grant removed - not saved, the
    // denial; the store unreadable then - not saved, a check that could not be made; another group added - saved.
    [Theory]
    [InlineData("removed")]
    [InlineData("unreadable")]
    [InlineData("added")]
    public async Task AConfigSave_WhoseModuleAdminGroupsChangeDuringTheDirectoryLookup_IsDecidedOnTheGroupsAfterIt(string change)
    {
        GrantTheModuleAdminDecidedBy("confirmed", Module, change switch
        {
            "removed" => () => _h.ModuleAdmins.SetModuleAdmins(Module, []),
            "unreadable" => () => _h.AdminsStore.ReadsFail = true,
            _ => () => _h.ModuleAdmins.SetModuleAdmins(Module, [SettingsPageHarness.AdminSid, NewGroup]),
        });
        var page = ConfigEntered();
        var before = _h.StoredModuleConfig(Module);
        WithdrawAtTheRecheck(_h, "denied");

        await _h.RunAsync(page, "SaveConfigAsync");

        var record = Assert.Single(_h.AuditEvents());
        if (change == "added")
        {
            Assert.Contains("4242", _h.StoredModuleConfig(Module), StringComparison.Ordinal);
            Assert.Equal("Success", Text(record, "result"));
            return;
        }

        Assert.Equal(before, _h.StoredModuleConfig(Module));
        var expected = change == "removed" ? ConfigDenied : AuthorizationRecheck.UnreadableNothingWritten;
        AssertRefusedAtTheRecheck(_h, record, $"ModuleConfig:{Module}", "denied", expected);
        Assert.Contains(expected, SettingsPageHarness.RenderedText(page));
    }

    // The Admin Settings policy withdrawn at the write's ask, and the module admin store unreadable then: the module admin
    // grant could not be decided - not saved, said as a check that could not be made, never as the denial.
    [Fact]
    public async Task AConfigSave_WhoseModuleAdminStoreCannotBeReadAtTheRecheck_SaysItCouldNotBeRechecked()
    {
        _h.ModuleAdmins.SetModuleAdmins(Module, [SettingsPageHarness.AdminSid]);
        var page = ConfigEntered();
        var before = _h.StoredModuleConfig(Module);
        _h.AdminsStore.ReadsFail = true;
        WithdrawAtTheRecheck(_h, "denied");

        await _h.RunAsync(page, "SaveConfigAsync");

        Assert.Equal(before, _h.StoredModuleConfig(Module));
        var record = Assert.Single(_h.AuditEvents());
        AssertRefusedAtTheRecheck(_h, record, $"ModuleConfig:{Module}", "denied", AuthorizationRecheck.UnreadableNothingWritten);
        var shown = SettingsPageHarness.RenderedText(page);
        Assert.Contains(AuthorizationRecheck.UnreadableNothingWritten, shown);
        Assert.DoesNotContain(ConfigDenied, shown);
    }

    // ---- Module status (SaveModuleEnablementAsync) ---------------------------------------------

    [Theory]
    [MemberData(nameof(Ways))]
    public async Task AStatusSave_WhosePermissionIsWithdrawnBeforeTheWrite_WritesNothing_AndSaysWhy(string how)
    {
        var page = StatusToggled();
        var before = _h.StoredEnablement();
        var writes = CountWrites(_h.EnablementStore);
        WithdrawAtTheRecheck(_h, how);

        await _h.RunAsync(page, "SaveModuleEnablementAsync");

        Assert.Equal(before, _h.StoredEnablement());
        Assert.Equal(0, writes());
        Assert.Empty(_h.Navigation.Navigations);
        var record = Assert.Single(_h.AuditEvents());
        AssertRefusedAtTheRecheck(_h, record, $"Module:{Module}", how, Expected(how, afterAWrite: false, StatusDenied));
        Assert.Contains(Expected(how, afterAWrite: false, StatusDenied), SettingsPageHarness.RenderedText(page));
    }

    [Fact]
    public async Task AStatusSave_WhosePermissionHolds_IsWrittenOnce()
    {
        var page = StatusToggled(withMarkup: false);
        var before = _h.StoredEnablement();
        var writes = CountWrites(_h.EnablementStore);

        await _h.RunAsync(page, "SaveModuleEnablementAsync");

        Assert.NotEqual(before, _h.StoredEnablement());
        Assert.Equal(1, writes());
        Assert.Equal("Success", Text(Assert.Single(_h.AuditEvents()), "result"));
    }

    // ---- Section access and the group display names (SaveSectionAccessAsync) ------------------

    [Theory]
    [MemberData(nameof(Ways))]
    public async Task AnAccessSave_WhosePermissionIsWithdrawnAfterTheGroupLookup_WritesNothing_AndSaysWhy(string how)
    {
        var page = GroupGranted();
        var before = _h.StoredSectionAccess();
        var writes = CountWrites(_h.SectionStore);
        WithdrawAtTheRecheck(_h, how);

        await _h.RunAsync(page, "SaveSectionAccessAsync");

        Assert.Equal([NewGroup], _h.GroupDirectory.Asked);
        Assert.Equal(before, _h.StoredSectionAccess());
        Assert.Equal(0, writes());
        Assert.False(StoredDisplayNames().ContainsKey(NewGroup));
        var record = Assert.Single(_h.AuditEvents());
        AssertRefusedAtTheRecheck(_h, record, Module, how, Expected(how, afterAWrite: false, AccessDenied));
        Assert.Contains(Expected(how, afterAWrite: false, AccessDenied), SettingsPageHarness.RenderedText(page));
    }

    [Theory]
    [MemberData(nameof(Ways))]
    public async Task AnAccessSave_WhosePermissionIsWithdrawnAfterTheGrants_KeepsThem_SaysSo_AndWritesNoDisplayName(string how)
    {
        var page = GroupGranted();
        _h.SectionStore.AfterWrite = () => Withdraw(_h, how);

        await _h.RunAsync(page, "SaveSectionAccessAsync");

        Assert.Contains(NewGroup, _h.StoredSectionAccess(), StringComparison.Ordinal);
        Assert.False(StoredDisplayNames().ContainsKey(NewGroup), "a display name was written after its permission was withdrawn");

        var expected = "Section access saved, but the display names of the groups added were not saved: "
            + Expected(how, afterAWrite: true, AccessDenied);
        var shown = SettingsPageHarness.RenderedText(page);
        Assert.Contains(expected, shown);
        Assert.DoesNotContain("Nothing was written", shown);

        var records = _h.AuditEvents();
        Assert.Equal(2, records.Count);
        AssertRefusedAtTheRecheck(_h, Assert.Single(records, r => Text(r, "result") == "Failed"), Module, how, expected);
        Assert.Single(records, r => Text(r, "result") == "Success" && Text(r, "section") == Module);
    }

    [Fact]
    public async Task AnAccessSave_WhosePermissionHolds_WritesTheGrantsAndTheDisplayNameOnce()
    {
        var page = GroupGranted();
        var writes = CountWrites(_h.SectionStore);

        await _h.RunAsync(page, "SaveSectionAccessAsync");

        Assert.Contains(NewGroup, _h.StoredSectionAccess(), StringComparison.Ordinal);
        Assert.Equal("Picked Group", StoredDisplayNames().GetValueOrDefault(NewGroup));
        Assert.Equal(2, writes());
        Assert.Contains("Section access saved.", SettingsPageHarness.RenderedText(page));
        Assert.All(_h.AuditEvents(), record => Assert.Equal("Success", Text(record, "result")));
    }

    // The grants written and the names' write failing at the store: the grants stand, the page says the names were not
    // saved and why - never "Section access saved." - and the failure is recorded.
    [Fact]
    public async Task AnAccessSave_WhoseDisplayNameWriteFails_KeepsTheGrants_AndSaysTheNamesWereNotSaved()
    {
        var page = GroupGranted();
        _h.SectionStore.AfterWrite = () => _h.SectionStore.WritesFail = true;

        await _h.RunAsync(page, "SaveSectionAccessAsync");

        Assert.Contains(NewGroup, _h.StoredSectionAccess(), StringComparison.Ordinal);
        Assert.False(StoredDisplayNames().ContainsKey(NewGroup));
        var expected = "Section access saved, but the display names of the groups added were not saved: the settings store could not be written. Save again to retry them.";
        var shown = SettingsPageHarness.RenderedText(page);
        Assert.Contains(expected, shown);
        Assert.DoesNotContain("Section access saved.", shown);
        var records = _h.AuditEvents();
        Assert.Single(records, r => Text(r, "result") == "Success" && Text(r, "section") == Module);
        Assert.Equal(expected, Text(Assert.Single(records, r => Text(r, "result") == "Failed"), "error"));
    }

    // The names refused at their ask after the grants were written stay pending: the next Save writes them, and only them.
    [Fact]
    public async Task AnAccessSave_WhoseDisplayNamesWereRefused_WritesThemOnTheNextSave_WithoutTheGrants()
    {
        var page = GroupGranted();
        _h.SectionStore.AfterWrite = () => Withdraw(_h, "denied");
        await _h.RunAsync(page, "SaveSectionAccessAsync");
        Assert.False(StoredDisplayNames().ContainsKey(NewGroup));
        var grantsAfterFirst = _h.StoredSectionAccess();

        _h.AdminAllowed = true;
        var recordsBefore = _h.AuditEvents().Count;
        await _h.RunAsync(page, "SaveSectionAccessAsync");

        Assert.Equal("Picked Group", StoredDisplayNames().GetValueOrDefault(NewGroup));
        Assert.Equal(grantsAfterFirst, _h.StoredSectionAccess());
        // No grant was written again: the second press records no change of section access.
        Assert.Equal(recordsBefore, _h.AuditEvents().Count);
        Assert.Contains("Section access is unchanged; the display names of the groups added earlier were saved.",
            SettingsPageHarness.RenderedText(page));
    }

    // The page loaded under one account and the save clicked under another: the row names the account the save's first ask
    // read, and carries the circuit's own address.
    [Fact]
    public async Task AConfigSave_ClickedUnderAnotherAccount_IsRecordedWithThatAccountAndTheCircuitsAddress()
    {
        var page = ConfigEntered();
        _h.ClientInfo.IpAddress = "10.0.0.9";
        _h.ChangeTheAccount();

        await _h.RunAsync(page, "SaveConfigAsync");

        var record = Assert.Single(_h.AuditEvents());
        Assert.Equal("Success", Text(record, "result"));
        Assert.Equal("someone-else", Text(record, "user"));
        Assert.Equal("10.0.0.9", Text(record, "ip"));
    }

    // The page loaded under one account and the save clicked under another that is refused at the first ask: the refusal
    // row names the account the ask read.
    [Fact]
    public async Task AConfigSave_RefusedAtTheFirstAskUnderAnotherAccount_IsRecordedUnderThatAccount()
    {
        var page = ConfigEntered();
        _h.ClientInfo.IpAddress = "10.0.0.9";
        _h.ChangeTheAccount();
        _h.AdminAllowed = false;

        await _h.RunAsync(page, "SaveConfigAsync");

        var record = Assert.Single(_h.AuditEvents());
        Assert.Equal("someone-else", Text(record, "user"));
        Assert.Equal("10.0.0.9", Text(record, "ip"));
    }

    // ---- Module admins (SaveModuleAdminsAsync) -------------------------------------------------

    [Theory]
    [MemberData(nameof(Ways))]
    public async Task AnAdminsSave_WhosePermissionIsWithdrawnAfterTheGroupLookup_WritesNothing_AndSaysWhy(string how)
    {
        var page = AdminGroupAdded();
        var before = _h.StoredModuleAdmins(Module);
        var writes = CountWrites(_h.AdminsStore);
        WithdrawAtTheRecheck(_h, how);

        await _h.RunAsync(page, "SaveModuleAdminsAsync");

        Assert.Equal([NewGroup], _h.GroupDirectory.Asked);
        Assert.Equal(before, _h.StoredModuleAdmins(Module));
        Assert.Equal(0, writes());
        var record = Assert.Single(_h.AuditEvents());
        AssertRefusedAtTheRecheck(_h, record, $"ModuleAdmins:{Module}", how, Expected(how, afterAWrite: false, AdminsDenied));
        Assert.Contains(Expected(how, afterAWrite: false, AdminsDenied), SettingsPageHarness.RenderedText(page));
    }

    // The early ask: an operator refused at the save's first ask causes no directory lookup.
    [Fact]
    public async Task AnAdminsSave_RefusedAtItsFirstAsk_LooksUpNoGroup()
    {
        var page = AdminGroupAdded();
        _h.AdminAllowed = false;

        await _h.RunAsync(page, "SaveModuleAdminsAsync");

        Assert.Empty(_h.GroupDirectory.Asked);
        Assert.Equal("[]", _h.StoredModuleAdmins(Module));
        var record = Assert.Single(_h.AuditEvents());
        Assert.Equal(AdminsDenied, Text(record, "error"));
        Assert.False(record.TryGetProperty(WriteRefusal.AtRecheckKey, out _));
    }

    [Fact]
    public async Task AnAdminsSave_WhosePermissionHolds_IsWrittenOnce()
    {
        var page = AdminGroupAdded();
        var writes = CountWrites(_h.AdminsStore);

        await _h.RunAsync(page, "SaveModuleAdminsAsync");

        Assert.Contains(NewGroup, _h.StoredModuleAdmins(Module), StringComparison.Ordinal);
        Assert.Equal(1, writes());
        Assert.Equal("Success", Text(Assert.Single(_h.AuditEvents()), "result"));
    }

    // ---- Attribute allowlist (SaveAllowlistAsync) ----------------------------------------------

    [Theory]
    [MemberData(nameof(Ways))]
    public async Task AnAllowlistSave_WhosePermissionIsWithdrawnBeforeTheWrite_WritesNothing_AndSaysWhy(string how)
    {
        var page = await AttributeAdded();
        var writes = CountWrites(_h.AllowlistStore);
        WithdrawAtTheRecheck(_h, how);

        await _h.RunAsync(page, "SaveAllowlistAsync");

        Assert.DoesNotContain("department", StoredAllowlistNames());
        Assert.Equal(0, writes());
        var record = Assert.Single(_h.AuditEvents());
        AssertRefusedAtTheRecheck(_h, record, ADAttributeEditorService.AllowlistAuditSection, how,
            Expected(how, afterAWrite: false, AllowlistDenied));
        Assert.Contains(Expected(how, afterAWrite: false, AllowlistDenied), SettingsPageHarness.RenderedText(page));
    }

    [Fact]
    public async Task AnAllowlistSave_WhosePermissionHolds_IsWritten()
    {
        var page = await AttributeAdded();

        await _h.RunAsync(page, "SaveAllowlistAsync");

        Assert.Contains("department", StoredAllowlistNames());
        Assert.Equal("Success", Text(Assert.Single(_h.AuditEvents()), "result"));
    }

    [Theory]
    [MemberData(nameof(DirectoryAnswers))]
    public async Task AnAllowlistSave_WhosePolicyIsWithdrawnAtTheRecheck_IsDecidedOnTheModuleAdminGrant(string directory)
    {
        GrantTheModuleAdminDecidedBy(directory, "ADAttributeEditor");
        var page = await AttributeAdded();
        WithdrawAtTheRecheck(_h, "denied");

        await _h.RunAsync(page, "SaveAllowlistAsync");

        var record = Assert.Single(_h.AuditEvents());
        if (directory == "confirmed")
        {
            Assert.Contains("department", StoredAllowlistNames());
            Assert.Equal("Success", Text(record, "result"));
            return;
        }

        Assert.DoesNotContain("department", StoredAllowlistNames());
        var expected = directory == "disabled" ? AllowlistDenied : AuthorizationRecheck.UnreadableNothingWritten;
        AssertRefusedAtTheRecheck(_h, record, ADAttributeEditorService.AllowlistAuditSection, "denied", expected);
        Assert.Contains(expected, SettingsPageHarness.RenderedText(page));
    }

    // ---- every row of a save names the account its first ask read, with that account's address ------------------

    public static TheoryData<string> Saves =>
        ["SaveConfigAsync", "SaveModuleEnablementAsync", "SaveSectionAccessAsync", "SaveModuleAdminsAsync", "SaveAllowlistAsync"];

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

    private async Task<ModuleConfigPage> PageFor(string save) => save switch
    {
        "SaveConfigAsync" => ConfigEntered(),
        "SaveModuleEnablementAsync" => StatusToggled(withMarkup: false),
        "SaveSectionAccessAsync" => GroupGranted(),
        "SaveModuleAdminsAsync" => AdminGroupAdded(),
        _ => await AttributeAdded(),
    };

    // The page opened under one account and the save clicked under another, who is allowed: every row names the account
    // that clicked.
    [Theory]
    [MemberData(nameof(Saves))]
    public async Task AnAllowedSave_ClickedUnderAnotherAccount_IsRecordedUnderTheAccountThatClicked(string save)
    {
        var page = await PageFor(save);
        SettingsClickActorCases.OpenedByAnotherAccount(_h, page, typeof(ModuleConfigPage));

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
        SettingsClickActorCases.OpenedByAnotherAccount(_h, page, typeof(ModuleConfigPage), noCircuitAddress: true);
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
        SettingsClickActorCases.OpenedByAnotherAccount(_h, page, typeof(ModuleConfigPage), noCircuitAddress: true);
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
        SettingsClickActorCases.OpenedByAnotherAccount(_h, page, typeof(ModuleConfigPage));
        SettingsClickActorCases.SignInWithANameThatThrows(_h);

        await _h.RunAsync(page, save);

        Assert.All(_h.AuditEvents(), record => Assert.Equal("Success", Text(record, "result")));
        SettingsClickActorCases.AssertEveryRowNames(_h.AuditEvents(), null, ClickActorCases.CircuitAddress);
    }

    // ---- helpers -------------------------------------------------------------------------------

    // With its markup, for reading what it renders; handlers only for a save that renders through the circuit (the status
    // save's reload), whose child components need services this harness does not have.
    private ModuleConfigPage Open(string moduleId = Module, bool withMarkup = true) =>
        _h.OpenModuleConfig(moduleId, moduleId == "ADAttributeEditor" ? _h.CreateAttributeEditor() : null, handlersOnly: !withMarkup);

    private ModuleConfigPage ConfigEntered()
    {
        var page = Open();
        SettingsPageHarness.Field<Dictionary<string, string>>(page, typeof(ModuleConfigPage), "currentConfigState")[ConfigKey] = "4242";
        return page;
    }

    private ModuleConfigPage StatusToggled(bool withMarkup = true)
    {
        var page = Open(withMarkup: withMarkup);
        var enabled = SettingsPageHarness.Field<bool>(page, typeof(ModuleConfigPage), "moduleEnabled");
        SettingsPageHarness.SetField(page, typeof(ModuleConfigPage), "moduleEnabled", !enabled);
        return page;
    }

    private ModuleConfigPage GroupGranted()
    {
        var page = Open();
        SettingsPageHarness.Field<Dictionary<string, List<string>>>(page, typeof(ModuleConfigPage), "accessState")[Module].Add(NewGroup);
        SettingsPageHarness.Field<Dictionary<string, string>>(page, typeof(ModuleConfigPage), "pickedDisplayNames")[NewGroup] = "Picked Group";
        return page;
    }

    private ModuleConfigPage AdminGroupAdded()
    {
        var page = Open();
        SettingsPageHarness.Field<List<string>>(page, typeof(ModuleConfigPage), "moduleAdminGroups").Add(NewGroup);
        return page;
    }

    private async Task<ModuleConfigPage> AttributeAdded()
    {
        var page = Open("ADAttributeEditor");
        SettingsPageHarness.SetField(page, typeof(ModuleConfigPage), "tab", "Editable Attributes");
        await _h.RunAsync(page, "AddAttribute");
        await _h.RunAsync(page, "UpdateAttrName", 0, new ChangeEventArgs { Value = "department" });
        await _h.RunAsync(page, "UpdateAttrLabel", 0, new ChangeEventArgs { Value = "Department" });
        return page;
    }

    private Dictionary<string, string> StoredDisplayNames() =>
        new SectionAccessRepository(TestConfigStore.Create(_h.Root)).GetDisplayNames();

    private List<string> StoredAllowlistNames() =>
        new AttributeEditorRepository(TestConfigStore.Create(_h.Root)).ReadAllowlistSnapshot().Rows.Select(row => row.Name).ToList();

    // The operator a module admin of moduleId, through the module admin grant as the app decides it: the sign-in holds the
    // module's admin group, and the directory's answer for the account is read through the real access check.
    private void GrantTheModuleAdminDecidedBy(string directory, string moduleId = Module, Action? duringTheLookup = null) =>
        SettingsRecheck.GrantTheModuleAdminDecidedBy(_h, directory, moduleId, duringTheLookup);
}
