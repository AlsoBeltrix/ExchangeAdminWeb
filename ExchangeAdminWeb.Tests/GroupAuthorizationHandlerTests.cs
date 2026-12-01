using System.Security.Claims;
using ExchangeAdminWeb.Authorization;
using ExchangeAdminWeb.Modules;
using ExchangeAdminWeb.Services;
using ExchangeAdminWeb.Services.Storage;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using NSubstitute;

namespace ExchangeAdminWeb.Tests;

/// <summary>
/// Direct tests for the single gate every privileged policy funnels through.
/// Uses the real SectionAccessService / ModuleEnablementService over a temp
/// config directory (same approach as SectionAccessServiceTests) so the
/// fail-closed semantics under test are the production ones.
/// </summary>
public class GroupAuthorizationHandlerTests : IDisposable
{
    private readonly string _tempDir;
    private readonly string _configDir;
    private readonly SqliteConfigStore _store;
    private readonly ModuleEnablementRepository _enablementRepo;

    // What the handler's two services read through: the same store, each behind its own switch, so a test can make
    // the section-access reads or the enablement reads fail as an unreadable database does.
    private readonly AttributeEditorHarness.SwitchableStore _sectionReads;
    private readonly AttributeEditorHarness.SwitchableStore _enablementReads;

    public GroupAuthorizationHandlerTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"gah-test-{Guid.NewGuid():N}");
        _configDir = Path.Combine(_tempDir, "config");
        Directory.CreateDirectory(_configDir);
        _store = TestConfigStore.Create(_tempDir);
        _enablementRepo = new ModuleEnablementRepository(_store);
        _sectionReads = new AttributeEditorHarness.SwitchableStore(_store);
        _enablementReads = new AttributeEditorHarness.SwitchableStore(_store);
    }

    public void Dispose()
    {
        try { Directory.Delete(_tempDir, true); } catch { }
    }

    private GroupAuthorizationHandler CreateHandler()
    {
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Security:AllowedGroups:0"] = "AllUsersGroup",
                ["Security:AdminGroups:0"] = "AdminGroup"
            })
            .Build();

        var env = Substitute.For<IWebHostEnvironment>();
        env.ContentRootPath.Returns(_tempDir);

        var catalog = new ModuleCatalog();
        var sectionAccess = new SectionAccessService(config, Substitute.For<ILogger<SectionAccessService>>(), env, catalog, new SectionAccessRepository(_sectionReads));
        var moduleConfig = new ModuleConfigService(catalog, env, TestConfigStore.CreateModuleConfig(_tempDir), Substitute.For<ILogger<ModuleConfigService>>());
        var enablement = new ModuleEnablementService(catalog, env, moduleConfig, new ModuleEnablementRepository(_enablementReads), config, Substitute.For<ILogger<ModuleEnablementService>>());

        return new GroupAuthorizationHandler(
            Substitute.For<ILogger<GroupAuthorizationHandler>>(), sectionAccess, catalog, enablement);
    }

    private void WriteSectionAccess(Dictionary<string, string[]> sections)
    {
        // Section access now lives in the DB; seed the shared store the handler's service reads.
        new SectionAccessRepository(_store).SaveAll(sections);
    }

    private void WriteEnablement(Dictionary<string, bool> state)
    {
        // Enablement now lives in the DB; seed the shared store the handler's service reads.
        _enablementRepo.SaveAll(state);
    }

    // Real group SIDs from this deployment, so the fixtures are the shape production stores.
    private const string DomainSid = "S-1-5-21-8915387-325452579-1788637320";
    private const string ExchangeAdminsSid = DomainSid + "-677335";
    private const string OtherGroupSid = DomainSid + "-586078";

    private static ClaimsPrincipal MakeUser(params string[] groups)
    {
        // GroupSid, not Role: that is what Negotiate actually populates (0 of 1687 prod
        // authorizations came through Role). The handler reads both.
        var claims = new List<Claim> { new(ClaimTypes.Name, "CONTOSO\\tester") };
        claims.AddRange(groups.Select(g => new Claim(ClaimTypes.GroupSid, g)));
        return new ClaimsPrincipal(new ClaimsIdentity(claims, "TestAuth"));
    }

    private static async Task<AuthorizationHandlerContext> HandleAsync(
        GroupAuthorizationHandler handler, GroupAuthorizationRequirement requirement, ClaimsPrincipal user)
    {
        var context = new AuthorizationHandlerContext([requirement], user, null);
        await handler.HandleAsync(context);
        return context;
    }

    [Fact]
    public async Task DynamicSection_NoGroupsConfigured_Denies()
    {
        // Fail-closed section with no section-access source at all: deny.
        var handler = CreateHandler();
        var requirement = new GroupAuthorizationRequirement("MailboxPermissions", dynamic: true);

        var context = await HandleAsync(handler, requirement, MakeUser(ExchangeAdminsSid));

        Assert.False(context.HasSucceeded);
        Assert.True(context.HasFailed);
    }

    [Fact]
    public async Task DynamicSection_DisabledModule_DeniesEvenForGroupMember()
    {
        var handler = CreateHandler();
        WriteSectionAccess(new() { ["MailboxPermissions"] = [ExchangeAdminsSid] });
        WriteEnablement(new() { ["ExchangeOnline"] = true, ["MailboxPermissions"] = false });
        var requirement = new GroupAuthorizationRequirement("MailboxPermissions", dynamic: true);

        var context = await HandleAsync(handler, requirement, MakeUser(ExchangeAdminsSid));

        Assert.False(context.HasSucceeded);
        Assert.True(context.HasFailed);
    }

    [Fact]
    public async Task DynamicSection_EnabledModuleAndGroupMember_Succeeds()
    {
        var handler = CreateHandler();
        WriteSectionAccess(new() { ["MailboxPermissions"] = [ExchangeAdminsSid] });
        WriteEnablement(new() { ["ExchangeOnline"] = true, ["MailboxPermissions"] = true });
        var requirement = new GroupAuthorizationRequirement("MailboxPermissions", dynamic: true);

        var context = await HandleAsync(handler, requirement, MakeUser(ExchangeAdminsSid));

        Assert.True(context.HasSucceeded);
    }

    [Fact]
    public async Task DynamicGroups_UnmigratedNameValue_DeniesEveryone()
    {
        // Review finding sid-1. A section whose rows are still names must authorize NOBODY, even
        // the very people the name denotes. Exact comparison alone does not achieve this: a role
        // claim can carry a name, and IsInRole resolves names as well as SIDs, so without the
        // filter this user would be let in on an ambiguous identifier.
        var handler = CreateHandler();
        WriteSectionAccess(new() { ["MailboxPermissions"] = ["ExchangeAdmins"] });
        WriteEnablement(new() { ["ExchangeOnline"] = true, ["MailboxPermissions"] = true });
        var requirement = new GroupAuthorizationRequirement("MailboxPermissions", dynamic: true);

        var user = new ClaimsPrincipal(new ClaimsIdentity(
            [new Claim(ClaimTypes.Name, "CONTOSO\\tester"), new Claim(ClaimTypes.Role, "ExchangeAdmins")],
            "TestAuth"));
        var context = await HandleAsync(handler, requirement, user);

        Assert.False(context.HasSucceeded);
        Assert.True(context.HasFailed);
    }

    [Fact]
    public async Task DynamicGroups_PartiallyMigratedSection_StillHonoursTheMigratedRows()
    {
        // Dropping unmigrated rows must not be all-or-nothing: a section mid-migration keeps
        // working for the groups that did convert.
        var handler = CreateHandler();
        WriteSectionAccess(new() { ["MailboxPermissions"] = ["LegacyName", ExchangeAdminsSid] });
        WriteEnablement(new() { ["ExchangeOnline"] = true, ["MailboxPermissions"] = true });
        var requirement = new GroupAuthorizationRequirement("MailboxPermissions", dynamic: true);

        var context = await HandleAsync(handler, requirement, MakeUser(ExchangeAdminsSid));

        Assert.True(context.HasSucceeded);
    }

    [Fact]
    public async Task StaticGroups_DomainQualifiedConfigEntry_NoLongerMatchesBareRoleClaim()
    {
        // Asserted True until 2026-08-03: the handler stripped "CONTOSO\" and matched any bare
        // "Admins" claim. That normalization WAS the defect - it made CONTOSO\Admins and a
        // different trusted domain's Admins indistinguishable in the field that decides who
        // reaches a privileged module. Stored values are SIDs now, which are self-qualifying, so
        // the comparison is exact and this must NOT match.
        // See docs/SectionAccessSidStorage-Plan.md.
        var handler = CreateHandler();
        var requirement = new GroupAuthorizationRequirement(["CONTOSO\\Admins"]);

        var context = await HandleAsync(handler, requirement, MakeUser("Admins"));

        Assert.False(context.HasSucceeded);
    }

    [Fact]
    public async Task StaticAdminGroups_ByName_StillAuthorize()
    {
        // Review finding sidf-1, and the reason it was HIGH. Security:AdminGroups comes from
        // appsettings, which NO migration converts, and it ships and deploys as DOMAIN\Name -
        // verified against live prod, where AdminGroups is "ANALOG\ExchangeWebAdmins".
        //
        // The sid-1 fix filtered non-SIDs on EVERY requirement, including this one. That emptied
        // the allowed set for the AdminSettings policy and would have locked every administrator
        // out of the admin page on deploy - including the page needed to repair section-access
        // migration fallout. The SID rule is scoped to the dynamic store it governs.
        var handler = CreateHandler();
        var requirement = new GroupAuthorizationRequirement([@"ANALOG\ExchangeWebAdmins"]);

        var user = new ClaimsPrincipal(new ClaimsIdentity(
            [new Claim(ClaimTypes.Name, @"ANALOG\admin"),
             new Claim(ClaimTypes.Role, @"ANALOG\ExchangeWebAdmins")],
            "TestAuth"));
        var context = await HandleAsync(handler, requirement, user);

        Assert.True(context.HasSucceeded);
    }

    [Fact]
    public async Task StaticGroups_ByName_AreNotFilteredWhileDynamicOnesAre()
    {
        // The two halves of the rule, asserted together so a later refactor cannot collapse them:
        // the SAME name value authorizes through a static requirement and is refused through a
        // dynamic one. Static appsettings groups are not migrated; section_access rows are.
        var handler = CreateHandler();
        var user = new ClaimsPrincipal(new ClaimsIdentity(
            [new Claim(ClaimTypes.Name, @"ANALOG\admin"),
             new Claim(ClaimTypes.Role, "ExchangeAdmins")],
            "TestAuth"));

        var staticCtx = await HandleAsync(handler, new GroupAuthorizationRequirement(["ExchangeAdmins"]), user);
        Assert.True(staticCtx.HasSucceeded);

        WriteSectionAccess(new() { ["MailboxPermissions"] = ["ExchangeAdmins"] });
        WriteEnablement(new() { ["ExchangeOnline"] = true, ["MailboxPermissions"] = true });
        var dynamicCtx = await HandleAsync(
            handler, new GroupAuthorizationRequirement("MailboxPermissions", dynamic: true), user);
        Assert.False(dynamicCtx.HasSucceeded);
    }

    [Fact]
    public async Task StaticGroups_MatchIsCaseInsensitive()
    {
        var handler = CreateHandler();
        var requirement = new GroupAuthorizationRequirement([ExchangeAdminsSid.ToLowerInvariant()]);

        var context = await HandleAsync(handler, requirement, MakeUser(ExchangeAdminsSid));

        Assert.True(context.HasSucceeded);
    }

    [Fact]
    public async Task StaticGroups_NonMember_Denies()
    {
        var handler = CreateHandler();
        var requirement = new GroupAuthorizationRequirement([ExchangeAdminsSid]);

        var context = await HandleAsync(handler, requirement, MakeUser(OtherGroupSid));

        Assert.False(context.HasSucceeded);
        Assert.True(context.HasFailed);
    }

    [Fact]
    public async Task StaticGroups_EmptyList_Denies()
    {
        // Empty Security:AllowedGroups must deny everyone, never allow-all.
        var handler = CreateHandler();
        var requirement = new GroupAuthorizationRequirement(Array.Empty<string>());

        var context = await HandleAsync(handler, requirement, MakeUser(ExchangeAdminsSid));

        Assert.False(context.HasSucceeded);
        Assert.True(context.HasFailed);
    }

    // ---- what each denial says of itself ------------------------------------------------------------------

    private static GroupAuthorizationRequirement MailboxPermissions => new("MailboxPermissions", dynamic: true);

    private void GrantAndEnableMailboxPermissions()
    {
        WriteSectionAccess(new() { ["MailboxPermissions"] = [ExchangeAdminsSid] });
        WriteEnablement(new() { ["ExchangeOnline"] = true, ["MailboxPermissions"] = true });
    }

    private static string[] Reasons(AuthorizationHandlerContext context) =>
        context.FailureReasons.Select(reason => reason.Message).ToArray();

    /// <summary>Whether the denial says the store deciding it could not be read, rather than that the operator is refused.</summary>
    private static bool SaysTheStoreWasUnreadable(AuthorizationHandlerContext context) =>
        context.FailureReasons.Any(reason => reason is AuthorizationStoreUnreadable);

    // A denial the stores decided is never filed as a store that could not be read.
    [Theory]
    [InlineData("not a member")]
    [InlineData("module disabled")]
    [InlineData("no groups")]
    public async Task DynamicSection_ADenialTheStoresDecided_DoesNotSayAStoreWasUnreadable(string denial)
    {
        var handler = CreateHandler();
        WriteEnablement(new() { ["ExchangeOnline"] = true, ["MailboxPermissions"] = denial != "module disabled" });
        if (denial != "no groups")
            WriteSectionAccess(new() { ["MailboxPermissions"] = [ExchangeAdminsSid] });

        var context = await HandleAsync(
            handler, MailboxPermissions, MakeUser(denial == "not a member" ? OtherGroupSid : ExchangeAdminsSid));

        Assert.False(context.HasSucceeded);
        Assert.True(context.HasFailed);
        Assert.False(SaysTheStoreWasUnreadable(context));
    }

    [Fact]
    public async Task DynamicSection_NonMember_Denies_AndSaysTheOperatorIsInNoAllowedGroup()
    {
        var handler = CreateHandler();
        GrantAndEnableMailboxPermissions();

        var context = await HandleAsync(handler, MailboxPermissions, MakeUser(OtherGroupSid));

        Assert.False(context.HasSucceeded);
        Assert.True(context.HasFailed);
        Assert.Equal(["User CONTOSO\\tester is not a member of any allowed group for MailboxPermissions"], Reasons(context));
    }

    [Fact]
    public async Task DynamicSection_DisabledModule_SaysTheModuleIsDisabled()
    {
        var handler = CreateHandler();
        WriteSectionAccess(new() { ["MailboxPermissions"] = [ExchangeAdminsSid] });
        WriteEnablement(new() { ["ExchangeOnline"] = true, ["MailboxPermissions"] = false });

        var context = await HandleAsync(handler, MailboxPermissions, MakeUser(ExchangeAdminsSid));

        Assert.False(context.HasSucceeded);
        Assert.Equal(["Module Mailbox Permissions is currently disabled."], Reasons(context));
    }

    // A module is off while the module it depends on is off, whatever its own toggle says.
    [Fact]
    public async Task DynamicSection_ParentModuleDisabled_DeniesEvenForGroupMember_AndSaysTheModuleIsDisabled()
    {
        var handler = CreateHandler();
        WriteSectionAccess(new() { ["MailboxPermissions"] = [ExchangeAdminsSid] });
        WriteEnablement(new() { ["ExchangeOnline"] = false, ["MailboxPermissions"] = true });

        var context = await HandleAsync(handler, MailboxPermissions, MakeUser(ExchangeAdminsSid));

        Assert.False(context.HasSucceeded);
        Assert.Equal(["Module Mailbox Permissions is currently disabled."], Reasons(context));
    }

    [Fact]
    public async Task DynamicSection_EnabledModuleWithNoGroups_SaysNoGroupsAreConfigured()
    {
        var handler = CreateHandler();
        WriteEnablement(new() { ["ExchangeOnline"] = true, ["MailboxPermissions"] = true });

        var context = await HandleAsync(handler, MailboxPermissions, MakeUser(ExchangeAdminsSid));

        Assert.False(context.HasSucceeded);
        Assert.Equal(["No groups configured for MailboxPermissions. Contact your administrator."], Reasons(context));
    }

    // ---- a store that cannot be read ------------------------------------------------------------------------

    // Denied, and said apart from a refusal: nothing is known of the operator's access.
    [Fact]
    public async Task DynamicSection_SectionStoreUnreadable_DeniesEvenForGroupMember_AndSaysTheStoreCouldNotBeRead()
    {
        var handler = CreateHandler();
        GrantAndEnableMailboxPermissions();
        Assert.True((await HandleAsync(handler, MailboxPermissions, MakeUser(ExchangeAdminsSid))).HasSucceeded);

        _sectionReads.ReadsFail = true;
        var context = await HandleAsync(handler, MailboxPermissions, MakeUser(ExchangeAdminsSid));

        Assert.False(context.HasSucceeded);
        Assert.True(context.HasFailed);
        Assert.True(SaysTheStoreWasUnreadable(context));
        Assert.Equal(["The groups allowed for MailboxPermissions could not be read."], Reasons(context));
    }

    [Fact]
    public async Task DynamicSection_EnablementStoreUnreadable_DeniesEvenForGroupMember_AndSaysTheStoreCouldNotBeRead()
    {
        var handler = CreateHandler();
        GrantAndEnableMailboxPermissions();
        Assert.True((await HandleAsync(handler, MailboxPermissions, MakeUser(ExchangeAdminsSid))).HasSucceeded);

        _enablementReads.ReadsFail = true;
        var context = await HandleAsync(handler, MailboxPermissions, MakeUser(ExchangeAdminsSid));

        Assert.False(context.HasSucceeded);
        Assert.True(context.HasFailed);
        Assert.True(SaysTheStoreWasUnreadable(context));
        Assert.Equal(["Whether module Mailbox Permissions is enabled could not be read."], Reasons(context));
    }

    // A read that fails once and then answers: the refusal's reason is the read that decided it - the store could not
    // be read - and not a second read's, which would call an enabled module disabled or a granted section ungranted.
    [Theory]
    [InlineData("section")]
    [InlineData("enablement")]
    public async Task AStoreReadThatFailsOnceThenAnswers_IsRefusedAsUnreadable_NotWithTheSecondReadsReason(string store)
    {
        var handler = CreateHandler();
        GrantAndEnableMailboxPermissions();
        var reads = store == "section" ? _sectionReads : _enablementReads;
        reads.BeforeRead = () => throw new InvalidOperationException("the store could not be read, this once");

        var context = await HandleAsync(handler, MailboxPermissions, MakeUser(ExchangeAdminsSid));

        Assert.False(context.HasSucceeded);
        Assert.True(SaysTheStoreWasUnreadable(context));
        Assert.Equal([store == "section"
            ? "The groups allowed for MailboxPermissions could not be read."
            : "Whether module Mailbox Permissions is enabled could not be read."], Reasons(context));
    }

    // A static requirement carries its own groups and reads neither store.
    [Fact]
    public async Task StaticGroups_AreDecidedWithoutTheStores_SoUnreadableOnesChangeNothing()
    {
        var handler = CreateHandler();
        _sectionReads.ReadsFail = true;
        _enablementReads.ReadsFail = true;
        var requirement = new GroupAuthorizationRequirement([ExchangeAdminsSid]);

        var member = await HandleAsync(handler, requirement, MakeUser(ExchangeAdminsSid));
        var nonMember = await HandleAsync(handler, requirement, MakeUser(OtherGroupSid));

        Assert.True(member.HasSucceeded);
        Assert.False(nonMember.HasSucceeded);
        Assert.Equal(["User CONTOSO\\tester is not a member of any allowed group for Application"], Reasons(nonMember));
    }
}
