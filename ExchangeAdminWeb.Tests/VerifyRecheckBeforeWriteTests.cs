using System.Text.Json;
using ExchangeAdminWeb.Services;
using ExchangeAdminWeb.Services.Storage;
using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.Logging.Abstractions;
using static ExchangeAdminWeb.Tests.SettingsRecheck;
using AdminSettingsPage = ExchangeAdminWeb.Components.Pages.AdminSettings;
using ModuleConfigPage = ExchangeAdminWeb.Components.Pages.ModuleConfig;

namespace ExchangeAdminWeb.Tests;

/// <summary>
/// The Verify actions and presses of Admin Settings (the protected principals) and Module Configuration (the Access tab and
/// the config pane): each write - an action's write, its retry after the ignore list changed, and a press's record - asked
/// through the shared permission as the last step before it is issued. The permission is withdrawn after the click's first
/// ask, every way it is withdrawn (<see cref="SettingsRecheck.Withdrawals"/>), at each of those asks; it holds and the write
/// is made once; the config pane's either-or decides on the module admin grant at the write's ask; and Admin Settings'
/// Replace refused at its first ask makes no directory lookup.
/// </summary>
/// <remarks>
/// The compiled pages through <see cref="SettingsPageHarness"/>: the real stores over a temp database, the real audit writer.
/// No Verify reaches a directory, Exchange or a vault: the Module Configuration presses run over a stand-in that asks none,
/// and Admin Settings' over the harness's protection service, which has no directory-read credential.
/// </remarks>
public sealed class VerifyRecheckBeforeWriteTests : IDisposable
{
    private const string GroupSid = "S-1-5-21-1000000000-1000000000-1000000000-2001";
    private const string OtherSid = "S-1-5-21-1000000000-1000000000-1000000000-2002";
    private const string GroupDn = "CN=Tier0 Admins,OU=Groups,DC=contoso,DC=com";
    private const string OtherDn = "CN=Ops,OU=Groups,DC=contoso,DC=com";
    private const string GroupModule = "BlockedSenders";
    private const string ConfigModule = "EmergencyDisable";
    private const string ConfigKey = "LockdownOuDn";
    private const string Gone = "OU=Gone,DC=contoso,DC=com";

    private const string PpDenied = "Authorization check failed. Nothing was changed.";
    private const string GroupDenied = "Only global admins can act on Verify results here. Nothing was changed.";
    private const string ConfigDenied = "Only global admins and this module's admins can act on Verify results here. Nothing was changed.";
    private const string PpPressDenied = "Authorization check failed.";
    private const string GroupPressDenied = "Only global admins can verify these groups.";
    private const string ConfigPressDenied = "Only global admins and this module's admins can verify these settings.";

    private readonly SettingsPageHarness _h = new();

    public void Dispose() => _h.Dispose();

    public static TheoryData<string> Ways => Withdrawals;

    public static TheoryData<string> DirectoryAnswers => ["confirmed", "disabled", "unavailable"];

    /// <summary>Every kind of click, by page: an action's write, an action's retry after the ignore list changed, a press's record.</summary>
    public static TheoryData<string, string> ClicksAndWays
    {
        get
        {
            var data = new TheoryData<string, string>();
            foreach (var click in new[] { "pp-write", "pp-retry", "pp-press", "group-write", "group-retry", "group-press", "config-write", "config-retry", "config-press" })
                foreach (var how in Withdrawals)
                    data.Add(click, how);
            return data;
        }
    }

    // ---- every withdrawal, at every kind of ask ------------------------------------------------------

    [Theory]
    [MemberData(nameof(ClicksAndWays))]
    public async Task AVerifyWrite_WhosePermissionIsWithdrawnAtItsAsk_WritesNothing_AndSaysWhy(string click, string how)
    {
        var c = Prepare(click);
        var before = c.Stored();
        // The click's first ask passes; the permission goes at the write's ask - for a retry, once the first attempt's ask
        // has passed too.
        WithdrawAtTheRecheck(_h, how, firstAskCalls: click.EndsWith("-retry", StringComparison.Ordinal) ? 2 : 1);

        await c.Run();

        Assert.Equal(before, c.Stored());
        var expected = Expected(how, afterAWrite: false, c.Denied);
        var record = Assert.Single(_h.AuditEvents());
        AssertRefusedAtTheRecheck(_h, record, c.Section, how, expected);
        var shown = SettingsPageHarness.RenderedText(c.Page);
        Assert.Contains(c.IsPress ? expected + ProtectedPrincipalVerifyActions.PressNotRecorded : expected, shown);
        Assert.DoesNotContain(AuthorizationRecheck.UnreadableAfterAWrite, shown);
        if (c.IsPress)
            Assert.Null(c.Report());
    }

    [Theory]
    [InlineData("pp-write")]
    [InlineData("pp-retry")]
    [InlineData("pp-press")]
    [InlineData("group-write")]
    [InlineData("group-retry")]
    [InlineData("group-press")]
    [InlineData("config-write")]
    [InlineData("config-retry")]
    [InlineData("config-press")]
    public async Task AVerifyWrite_WhosePermissionHolds_IsWrittenOnce(string click)
    {
        var c = Prepare(click);
        var before = c.Stored();

        await c.Run();

        Assert.NotEqual(before, c.Stored());
        var record = Assert.Single(_h.AuditEvents());
        Assert.Equal("Success", Text(record, "result"));
        Assert.Equal(c.Section, Text(record, "section"));
        Assert.Equal(_h.AdminSam, Text(record, "user"));
        if (c.IsPress)
        {
            Assert.NotNull(c.Report());
            Assert.True(record.GetProperty(ProtectedPrincipalVerifyActions.SummarySavedKey).GetBoolean());
        }
    }

    // A press whose summary - the last-verified line - cannot be saved still verified: its findings are shown with a sentence
    // that says the summary was not saved, its row says the same, and the line stored before it stands.
    [Theory]
    [InlineData("pp-press")]
    [InlineData("group-press")]
    [InlineData("config-press")]
    public async Task AVerifyPress_WhoseSummaryCannotBeSaved_ShowsItsFindings_AndSaysTheSummaryWasNotSaved(string click)
    {
        var c = Prepare(click);
        new AppSettingRepository(TestConfigStore.Create(_h.Root)).Set(VerifyIgnoreList.LastVerifiedKey, "{}");
        var store = click switch
        {
            "pp-press" => _h.ProtectedStore,
            "group-press" => _h.SectionStore,
            _ => _h.ModuleConfigStore,
        };
        store.WritesFail = true;

        await c.Run();

        Assert.Equal("{}", c.Stored());
        Assert.NotNull(c.Report());
        var record = Assert.Single(_h.AuditEvents());
        Assert.Equal("Success", Text(record, "result"));
        Assert.Equal(c.Section, Text(record, "section"));
        Assert.False(record.GetProperty(ProtectedPrincipalVerifyActions.SummarySavedKey).GetBoolean());
        Assert.Contains(ProtectedPrincipalVerifyActions.SummaryNotSaved, SettingsPageHarness.RenderedText(c.Page));
    }

    // The config pane's either-or at the write's ask: the Admin Settings policy withdrawn there, the module admin grant decided
    // on the directory's answer - confirmed, written; refused, the denial; not had, a check that could not be made.
    [Theory]
    [MemberData(nameof(DirectoryAnswers))]
    public async Task AConfigVerifyWrite_WhosePolicyIsWithdrawnAtItsAsk_IsDecidedOnTheModuleAdminGrant(string directory)
    {
        GrantTheModuleAdminDecidedBy(_h, directory, ConfigModule);
        var c = Prepare("config-write");
        var before = c.Stored();
        WithdrawAtTheRecheck(_h, "denied");

        await c.Run();

        var record = Assert.Single(_h.AuditEvents());
        if (directory == "confirmed")
        {
            Assert.NotEqual(before, c.Stored());
            Assert.Equal("Success", Text(record, "result"));
            return;
        }

        Assert.Equal(before, c.Stored());
        var expected = directory == "disabled" ? ConfigDenied : AuthorizationRecheck.UnreadableNothingWritten;
        AssertRefusedAtTheRecheck(_h, record, ModuleConfigVerifyActions.Section, "denied", expected);
        Assert.Contains(expected, SettingsPageHarness.RenderedText(c.Page));
    }

    // The config pane's either-or at the write's ask, with the module admin store unreadable then: not written, said as a
    // check that could not be made, never as the denial.
    [Fact]
    public async Task AConfigVerifyWrite_WhoseModuleAdminStoreCannotBeReadAtItsAsk_SaysItCouldNotBeRechecked()
    {
        _h.ModuleAdmins.SetModuleAdmins(ConfigModule, [SettingsPageHarness.AdminSid]);
        var c = Prepare("config-write");
        var before = c.Stored();
        _h.AdminsStore.ReadsFail = true;
        WithdrawAtTheRecheck(_h, "denied");

        await c.Run();

        Assert.Equal(before, c.Stored());
        var record = Assert.Single(_h.AuditEvents());
        AssertRefusedAtTheRecheck(_h, record, ModuleConfigVerifyActions.Section, "denied", AuthorizationRecheck.UnreadableNothingWritten);
        var shown = SettingsPageHarness.RenderedText(c.Page);
        Assert.Contains(AuthorizationRecheck.UnreadableNothingWritten, shown);
        Assert.DoesNotContain(ConfigDenied, shown);
    }

    // Replace's first ask is made before the replacement is looked up: an operator refused there causes no directory lookup.
    // (Another account signed in before a click's first ask is the account that click runs on: not a withdrawal there.)
    [Theory]
    [InlineData("denied")]
    [InlineData("anonymous")]
    [InlineData("marked")]
    [InlineData("unreadable")]
    public async Task AReplace_RefusedAtItsFirstAsk_LooksNothingUp_AndWritesNothing(string how)
    {
        var page = PpPage();
        var acted = PpFinding(page);
        SettingsPageHarness.SetField(page, typeof(AdminSettingsPage), "ppReplaceTarget", acted);
        SettingsPageHarness.SetField(page, typeof(AdminSettingsPage), "ppReplaceValue", OtherDn);
        var lookups = 0;
        _h.Progress.Changed += () => lookups++;
        var before = StoredRules();
        Withdraw(_h, how);

        await _h.RunAsync(page, "ReplaceVerifiedAsync");

        Assert.Equal(0, lookups);
        Assert.Equal(before, StoredRules());
        var record = Assert.Single(_h.AuditEvents());
        Assert.Equal(ProtectedPrincipalVerifyActions.Section, Text(record, "section"));
        Assert.Equal(WriteRefusal.AuthorizationStep, Text(record, "refusedAt"));
        Assert.False(record.GetProperty("mutationAttempted").GetBoolean());
        Assert.False(record.TryGetProperty(WriteRefusal.AtRecheckKey, out _));
        Assert.Contains(Expected(how, afterAWrite: false, PpDenied), SettingsPageHarness.RenderedText(page));
    }

    // ---- every row of a click names the account its first ask read, with that account's address ----------------------

    // The page class that declares the page-load account's field, under the harness's handlers-only subclass.
    private static Type PageType(Click c) => c.Page is AdminSettingsPage ? typeof(AdminSettingsPage) : typeof(ModuleConfigPage);

    public static TheoryData<string> ActorClicks => ["pp-write", "pp-press", "group-write", "group-press", "config-write", "config-press"];

    public static TheoryData<string, bool, bool> ActorClicksWithNoCircuitAddress
    {
        get
        {
            var data = new TheoryData<string, bool, bool>();
            foreach (var click in ActorClicks)
            {
                data.Add(click, true, false);
                data.Add(click, false, false);
                data.Add(click, false, true);
            }
            return data;
        }
    }

    // The page opened under one account and the click made under another, who is allowed: the row names the account that
    // clicked.
    [Theory]
    [MemberData(nameof(ActorClicks))]
    public async Task AnAllowedVerifyClick_UnderAnotherAccount_IsRecordedUnderTheAccountThatClicked(string click)
    {
        var c = Prepare(click);
        SettingsClickActorCases.OpenedByAnotherAccount(_h, c.Page, PageType(c));

        await c.Run();

        Assert.Equal("Success", Text(Assert.Single(_h.AuditEvents()), "result"));
        SettingsClickActorCases.AssertEveryRowNames(_h.AuditEvents(), ClickActorCases.Clicker, ClickActorCases.CircuitAddress);
    }

    // With no circuit address, each account has its own: the row, allowed or refused, carries the address of the account
    // that clicked; with no account read, Unknown, never the page-opener's.
    [Theory]
    [MemberData(nameof(ActorClicksWithNoCircuitAddress))]
    public async Task AVerifyClickWithNoCircuitAddress_CarriesTheAddressOfTheAccountItNames(string click, bool allowed, bool readNoAccount)
    {
        var c = Prepare(click);
        SettingsClickActorCases.OpenedByAnotherAccount(_h, c.Page, PageType(c), noCircuitAddress: true);
        if (readNoAccount)
            SettingsClickActorCases.SignInWithoutAnAccountSid(_h);
        _h.AdminAllowed = allowed;

        await c.Run();

        Assert.Equal(allowed ? "Success" : "Failed", Text(Assert.Single(_h.AuditEvents()), "result"));
        SettingsClickActorCases.AssertEveryRowNames(_h.AuditEvents(), readNoAccount ? null : ClickActorCases.Clicker,
            readNoAccount ? "Unknown" : ClickActorCases.ClickerAddress);
    }

    // The write's ask refuses after the circuit came to hold yet another account: the refusal is recorded under the account
    // that clicked, with its address.
    [Theory]
    [MemberData(nameof(ActorClicks))]
    public async Task ARefusalAtALaterAsk_AfterTheAccountChangedAgain_IsRecordedUnderTheAccountThatClicked(string click)
    {
        var c = Prepare(click);
        var before = c.Stored();
        SettingsClickActorCases.OpenedByAnotherAccount(_h, c.Page, PageType(c), noCircuitAddress: true);
        SettingsClickActorCases.AnotherAccountAfterTheFirstAsk(_h);

        await c.Run();

        Assert.Equal(before, c.Stored());
        Assert.Equal(WriteRefusal.AccountChangedStep, Text(Assert.Single(_h.AuditEvents()), "refusedAt"));
        SettingsClickActorCases.AssertEveryRowNames(_h.AuditEvents(), ClickActorCases.Clicker, ClickActorCases.ClickerAddress);
    }

    // A signed-in account whose name throws when read: the click completes as it would have, nothing escapes the handler,
    // and its row names no account rather than the page-opener.
    [Theory]
    [MemberData(nameof(ActorClicks))]
    public async Task AnAccountWhoseNameThrows_VerifyClickCompletesAsItWouldHave_AndNamesNoAccount(string click)
    {
        var c = Prepare(click);
        var before = c.Stored();
        SettingsClickActorCases.OpenedByAnotherAccount(_h, c.Page, PageType(c));
        SettingsClickActorCases.SignInWithANameThatThrows(_h);

        await c.Run();

        Assert.NotEqual(before, c.Stored());
        Assert.Equal("Success", Text(Assert.Single(_h.AuditEvents()), "result"));
        SettingsClickActorCases.AssertEveryRowNames(_h.AuditEvents(), null, ClickActorCases.CircuitAddress);
    }

    // ---- the clicks ----------------------------------------------------------------------------------

    private sealed record Click(ComponentBase Page, Func<Task> Run, Func<string> Stored, Func<VerifyReport?> Report, string Section, string Denied, bool IsPress);

    private Click Prepare(string click) => click switch
    {
        "pp-write" => PpAction(retry: false),
        "pp-retry" => PpAction(retry: true),
        "pp-press" => PpPress(),
        "group-write" => GroupAction(retry: false),
        "group-retry" => GroupAction(retry: true),
        "group-press" => GroupPress(),
        "config-write" => ConfigAction(retry: false),
        "config-retry" => ConfigAction(retry: true),
        "config-press" => ConfigPress(),
        _ => throw new ArgumentOutOfRangeException(nameof(click), click, null),
    };

    // Admin Settings, the protected principals: Remove (the rules and the ignore list), or Ignore after another admin changed
    // the ignore list - the first attempt finds the list changed and writes nothing, and the retry is the write.
    private Click PpAction(bool retry)
    {
        var page = PpPage();
        var acted = PpFinding(page);
        if (retry)
            OtherAdminIgnores(new VerifyIgnoreEntry(VerifyIgnoreList.ProtectedPrincipalsStore, ProtectedPrincipalRepository.KindGroupSid, OtherSid,
                "Missing", VerifyIgnoreList.NotFoundObserved, @"EXAMPLE\other", "2026-11-04T00:00:00.0000000Z"));
        return new Click(page, () => _h.RunAsync(page, "OnVerifyActionAsync", retry ? VerifyAction.Ignore : VerifyAction.Remove, acted),
            () => StoredRules() + StoredIgnores(), () => null, ProtectedPrincipalVerifyActions.Section, PpDenied, IsPress: false);
    }

    private Click PpPress()
    {
        var page = PpPage();
        return new Click(page, () => _h.RunAsync(page, "VerifyProtectedAsync"), StoredLastVerified,
            () => SettingsPageHarness.Field<VerifyReport?>(page, typeof(AdminSettingsPage), "ppVerifyReport"),
            ProtectedPrincipalVerifyActions.Section, PpPressDenied, IsPress: true);
    }

    // Module Configuration's Access tab: Remove of a grant, or Ignore after another admin changed the ignore list.
    private Click GroupAction(bool retry)
    {
        var page = GroupPage();
        var workset = Assert.IsType<ModuleGroupVerifyWorkset>(GroupActions().ReadForVerify(GroupScope()));
        var acted = new VerifyItemResult(Assert.Single(workset.Items, i => i.StoredValue == GroupSid), VerifyFinding.Missing());
        SettingsPageHarness.SetField(page, typeof(ModuleConfigPage), "accessVerifyReport", new VerifyReport(DateTimeOffset.UtcNow, [acted], []));
        SettingsPageHarness.SetField(page, typeof(ModuleConfigPage), "accessVerifyIgnoresRaw", workset.IgnoresRaw);
        if (retry)
            OtherAdminIgnores(new VerifyIgnoreEntry(VerifyIgnoreList.SectionAccessStore, MainAlias, OtherSid,
                "Missing", VerifyIgnoreList.NotFoundObserved, @"EXAMPLE\other", "2026-11-05T00:00:00.0000000Z"));
        return new Click(page, () => _h.RunAsync(page, "OnGroupVerifyActionAsync", retry ? VerifyAction.Ignore : VerifyAction.Remove, acted),
            () => StoredAccess() + StoredIgnores(), () => null, ModuleGroupVerifyActions.SectionOf(VerifyIgnoreList.SectionAccessStore),
            GroupDenied, IsPress: false);
    }

    private Click GroupPress()
    {
        var page = GroupPage();
        return new Click(page, () => _h.RunAsync(page, "VerifyGroupsAsync", VerifyIgnoreList.SectionAccessStore), StoredLastVerified,
            () => SettingsPageHarness.Field<VerifyReport?>(page, typeof(ModuleConfigPage), "accessVerifyReport"),
            ModuleGroupVerifyActions.SectionOf(VerifyIgnoreList.SectionAccessStore), GroupPressDenied, IsPress: true);
    }

    // Module Configuration's config pane: Remove of the lockdown OU, or Ignore after another admin changed the ignore list.
    private Click ConfigAction(bool retry)
    {
        var page = ConfigPage();
        var workset = Assert.IsType<ModuleConfigVerifyWorkset>(ConfigActions().ReadForVerify(new ModuleConfigVerifyScope(ConfigModule)));
        var acted = new VerifyItemResult(Assert.Single(workset.Items, i => i.StoredValue == Gone), VerifyFinding.Missing());
        SettingsPageHarness.SetField(page, typeof(ModuleConfigPage), "configVerifyReport", new VerifyReport(DateTimeOffset.UtcNow, [acted], []));
        SettingsPageHarness.SetField(page, typeof(ModuleConfigPage), "configVerifyValues", workset.Snapshot.Values);
        SettingsPageHarness.SetField(page, typeof(ModuleConfigPage), "configVerifyIgnoresRaw", workset.IgnoresRaw);
        if (retry)
            OtherAdminIgnores(new VerifyIgnoreEntry(VerifyIgnoreList.ConfigStore, ConfigKey, "OU=Other,DC=contoso,DC=com",
                "Missing", VerifyIgnoreList.NotFoundObserved, @"EXAMPLE\other", "2026-11-05T00:00:00.0000000Z"));
        return new Click(page, () => _h.RunAsync(page, "OnConfigVerifyActionAsync", retry ? VerifyAction.Ignore : VerifyAction.Remove, acted),
            () => StoredConfig() + StoredIgnores(), () => null, ModuleConfigVerifyActions.Section, ConfigDenied, IsPress: false);
    }

    private Click ConfigPress()
    {
        var page = ConfigPage();
        return new Click(page, () => _h.RunAsync(page, "VerifyConfigAsync"), StoredLastVerified,
            () => SettingsPageHarness.Field<VerifyReport?>(page, typeof(ModuleConfigPage), "configVerifyReport"),
            ModuleConfigVerifyActions.Section, ConfigPressDenied, IsPress: true);
    }

    // ---- the pages and the stores --------------------------------------------------------------------

    private static string GroupRow => ProtectedPrincipalIdEntry.Format(GroupSid, GroupDn);

    private static string OtherRow => ProtectedPrincipalIdEntry.Format(OtherSid, OtherDn);

    private string MainAlias => _h.Catalog.GetById(GroupModule)!.MainPermission.PolicyAlias;

    private IReadOnlyList<string> Aliases =>
    [
        .. new[] { MainAlias }.Concat(_h.Catalog.GetById(GroupModule)!.GranularPermissions.Select(p => p.PolicyAlias)),
        ProtectedPrincipalServicerService.SectionKeyFor(GroupModule),
    ];

    private ModuleGroupVerifyScope GroupScope() => new(VerifyIgnoreList.SectionAccessStore, GroupModule, Aliases);

    private ModuleGroupVerifyActions GroupActions() => new(_h.SectionAccess, _h.ModuleAdmins, _h.Audit, NullLogger.Instance);

    private ModuleConfigVerifyActions ConfigActions() => new(_h.ModuleConfig, _h.Audit, NullLogger.Instance);

    private AdminSettingsPage PpPage()
    {
        new ProtectedPrincipalRepository(TestConfigStore.Create(_h.Root)).Save(
            ProtectedPrincipalData.Empty with { Groups = [GroupDn, OtherDn], GroupIds = [GroupRow, OtherRow] });
        var page = _h.OpenAdminSettings();
        SettingsPageHarness.SetField(page, typeof(AdminSettingsPage), "tab", "Protected Principals");
        return page;
    }

    // The pane holding a press's report of the one group row, as read now.
    private VerifyItemResult PpFinding(AdminSettingsPage page)
    {
        var workset = Assert.IsType<ProtectedPrincipalVerifyWorkset>(_h.ProtectedPrincipals.ReadForVerify());
        var acted = new VerifyItemResult(Assert.Single(workset.Items, i => i.RowKey == "group_sid" && i.StoredValue == GroupRow), VerifyFinding.Missing());
        SettingsPageHarness.SetField(page, typeof(AdminSettingsPage), "ppVerifyReport", new VerifyReport(DateTimeOffset.UtcNow, [acted], []));
        SettingsPageHarness.SetField(page, typeof(AdminSettingsPage), "ppVerifyIgnoresRaw", workset.IgnoresRaw);
        return acted;
    }

    private ModuleConfigPage GroupPage()
    {
        _h.SectionAccess.SaveSectionAccess(new Dictionary<string, string[]> { [MainAlias] = [GroupSid, OtherSid] });
        _h.ModuleConfigVerifier = NoDirectoryVerifier();
        var page = _h.OpenModuleConfig(GroupModule, handlersOnly: false);
        SettingsPageHarness.SetField(page, typeof(ModuleConfigPage), "tab", "Section Access");
        return page;
    }

    private ModuleConfigPage ConfigPage()
    {
        _h.ModuleConfig.SaveModuleConfig(ConfigModule, new Dictionary<string, string> { [ConfigKey] = Gone });
        _h.ModuleConfigVerifier = NoDirectoryVerifier();
        var page = _h.OpenModuleConfig(ConfigModule, handlersOnly: false);
        SettingsPageHarness.SetField(page, typeof(ModuleConfigPage), "tab", "Configuration");
        return page;
    }

    // Another administrator records an ignore after this page's list was read: the action's first attempt finds the list
    // changed, writes nothing, and is tried once more against the list as it now stands.
    private void OtherAdminIgnores(VerifyIgnoreEntry entry) =>
        new AppSettingRepository(TestConfigStore.Create(_h.Root)).Set(VerifyIgnoreList.SettingKey, VerifyIgnoreList.Serialize([entry]));

    private string StoredRules()
    {
        Assert.True(new ProtectedPrincipalRepository(TestConfigStore.Create(_h.Root)).TryRead(out var data, out _));
        return JsonSerializer.Serialize(data);
    }

    private string StoredIgnores() => new AppSettingRepository(TestConfigStore.Create(_h.Root)).Get(VerifyIgnoreList.SettingKey) ?? "";

    private string StoredAccess() => _h.StoredSectionAccess();

    private string StoredConfig() => _h.StoredModuleConfig(ConfigModule);

    private string StoredLastVerified() => new AppSettingRepository(TestConfigStore.Create(_h.Root)).Get(VerifyIgnoreList.LastVerifiedKey) ?? "";
}
