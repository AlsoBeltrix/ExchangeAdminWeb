using System.Security.Claims;
using ExchangeAdminWeb.Authorization;
using ExchangeAdminWeb.Modules;
using ExchangeAdminWeb.Services;
using ExchangeAdminWeb.Services.Storage;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;

namespace ExchangeAdminWeb.Tests;

/// <summary>
/// A store that cannot be read, carried from the handler that decides a policy to the shared ask: the operator is
/// not told they were denied - nothing is known of their access - they are told the check could not be made. Nothing
/// is written either way.
/// </summary>
/// <remarks>
/// The application's own policies, as the catalog generates them, decided by the real handler from real stores whose
/// reads can be made to fail as an unreadable database does.
/// </remarks>
public sealed class UnreadableAuthorizationStoreRecheckTests : IDisposable
{
    private const string Policy = "MailboxPermissions";
    private const string Denied = "Authorization denied.";
    private const string Recorded = "Authorization denied - MailboxPermissions";
    private const string GroupSid = "S-1-5-21-1000-2000-3000-1111";
    private const string OtherGroupSid = "S-1-5-21-1000-2000-3000-4444";
    private const string AdminGroupSid = "S-1-5-21-1000-2000-3000-9999";

    private readonly string _root = Path.Combine(Path.GetTempPath(), $"unreadable-authz-{Guid.NewGuid():N}");
    private readonly AttributeEditorHarness.SwitchableStore _sectionReads;
    private readonly AttributeEditorHarness.SwitchableStore _enablementReads;
    private readonly SectionAccessRepository _sections;
    private readonly ModuleEnablementRepository _enablement;
    private readonly ServiceProvider _provider;

    private readonly ClaimsPrincipal _operator = new(new ClaimsIdentity(
        [
            new Claim(ClaimTypes.Name, "CONTOSO\\operator"),
            new Claim(ClaimTypes.PrimarySid, RecheckBeforeWriteHarness.OperatorSid),
            new Claim(ClaimTypes.GroupSid, GroupSid),
            new Claim(ClaimTypes.GroupSid, AdminGroupSid),
        ],
        "Negotiate"));

    public UnreadableAuthorizationStoreRecheckTests()
    {
        Directory.CreateDirectory(Path.Combine(_root, "config"));
        var store = TestConfigStore.Create(_root);
        _sectionReads = new AttributeEditorHarness.SwitchableStore(store);
        _enablementReads = new AttributeEditorHarness.SwitchableStore(store);
        _sections = new SectionAccessRepository(store);
        _enablement = new ModuleEnablementRepository(store);

        var config = new ConfigurationBuilder().Build();
        var env = Substitute.For<IWebHostEnvironment>();
        env.ContentRootPath.Returns(_root);
        var catalog = new ModuleCatalog();
        var sectionAccess = new SectionAccessService(
            config, NullLogger<SectionAccessService>.Instance, env, catalog, new SectionAccessRepository(_sectionReads));
        var moduleConfig = new ModuleConfigService(
            catalog, env, TestConfigStore.CreateModuleConfig(_root), NullLogger<ModuleConfigService>.Instance);
        var enablement = new ModuleEnablementService(
            catalog, env, moduleConfig, new ModuleEnablementRepository(_enablementReads), config, NullLogger<ModuleEnablementService>.Instance);

        var services = new ServiceCollection().AddLogging();
        services.AddAuthorization(options => catalog.ConfigureAuthorizationPolicies(options, [AdminGroupSid]));
        services.AddSingleton<IAuthorizationHandler>(new GroupAuthorizationHandler(
            NullLogger<GroupAuthorizationHandler>.Instance, sectionAccess, catalog, enablement));
        _provider = services.BuildServiceProvider();

        Allow(GroupSid);
        Enable(true);
    }

    public void Dispose()
    {
        _provider.Dispose();
        try { Directory.Delete(_root, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    private void Allow(string groupSid) => _sections.SaveAll(new Dictionary<string, string[]> { [Policy] = [groupSid] });

    private void Enable(bool mailboxPermissions) =>
        _enablement.SaveAll(new Dictionary<string, bool> { ["ExchangeOnline"] = true, ["MailboxPermissions"] = mailboxPermissions });

    private void MakeUnreadable(string store)
    {
        if (store == "section access")
            _sectionReads.ReadsFail = true;
        else
            _enablementReads.ReadsFail = true;
    }

    /// <summary>A write permission over the application's policies, of the operator in the granted group.</summary>
    private WritePermission Permission(string policy = Policy)
    {
        var authState = Substitute.For<AuthenticationStateProvider>();
        authState.GetAuthenticationStateAsync().Returns(_ => Task.FromResult(new AuthenticationState(_operator)));
        return new WritePermission(
                authState, _provider.GetRequiredService<IAuthorizationService>(), new CircuitRevocation(), NullLogger.Instance, "a test write")
            .Requiring(policy, Denied, Recorded);
    }

    [Fact]
    public async Task AnOperatorInTheGroupOfAnEnabledModule_MayWrite()
    {
        var permission = Permission();

        Assert.True((await permission.AskOperatorAsync()).Granted);
        Assert.Null(await permission.ForTarget(TargetProtection.NotProtected).AskAsync());
    }

    // The store goes unreadable after the write's first check: the re-check is one that could not be made.
    [Theory]
    [InlineData("section access")]
    [InlineData("enablement")]
    public async Task AStoreThatCannotBeReadAtTheRecheck_IsACheckThatCouldNotBeMade_NotADenial(string store)
    {
        var permission = Permission();
        var authority = permission.ForTarget(TargetProtection.NotProtected);
        Assert.True((await permission.AskOperatorAsync()).Granted);

        MakeUnreadable(store);
        var refusal = await authority.AskAsync();

        Assert.NotNull(refusal);
        Assert.True(refusal.CouldNotBeMade);
        Assert.Equal("Authorization could not be re-checked. Nothing was written.", refusal.Message);
        Assert.Equal(refusal.Message, refusal.Recorded);
        Assert.Equal(WriteRefusal.AuthorizationStep, refusal.RefusedAt);
        Assert.True(refusal.AtRecheck);
    }

    // Unreadable from the start: the page's own first ask says the same, and is not a re-check.
    [Theory]
    [InlineData("section access")]
    [InlineData("enablement")]
    public async Task AStoreThatCannotBeReadAtTheFirstCheck_IsACheckThatCouldNotBeMade_NotADenial(string store)
    {
        MakeUnreadable(store);

        var asked = await Permission().AskOperatorAsync();

        Assert.False(asked.Granted);
        Assert.True(asked.Refusal.CouldNotBeMade);
        Assert.Equal(AuthorizationRecheck.UnreadableNothingWritten, asked.Refusal.Message);
        Assert.False(asked.Refusal.AtRecheck);
    }

    // What the stores decide is still a denial, in the policy's own words and its own record.
    [Theory]
    [InlineData("group removed")]
    [InlineData("module disabled")]
    public async Task ADenialTheStoresDecided_IsStillADenial(string denial)
    {
        var permission = Permission();
        var authority = permission.ForTarget(TargetProtection.NotProtected);
        Assert.True((await permission.AskOperatorAsync()).Granted);

        if (denial == "group removed")
            Allow(OtherGroupSid);
        else
            Enable(false);
        var refusal = await authority.AskAsync();

        Assert.NotNull(refusal);
        Assert.False(refusal.CouldNotBeMade);
        Assert.Equal(Denied, refusal.Message);
        Assert.Equal(Recorded, refusal.Recorded);
    }

    // What a module adds beyond its policies asks the same way: a policy whose store cannot be read is not answered
    // "not held", which the requirement would take for a refusal of its own.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task WhatAModuleAdds_AskedOfAStoreThatCannotBeRead_IsACheckThatCouldNotBeMade(bool unreadable)
    {
        var notHeld = new WriteRefusal("The added permission is not held.", "LevelCheck");
        var authority = Permission("AdminSettings")
            .Also(async ask => await ask.Holds(Policy) ? null : notHeld)
            .ForTarget(TargetProtection.NotProtected);
        Assert.Null(await authority.AskAsync());

        if (unreadable)
            MakeUnreadable("section access");
        else
            Allow(OtherGroupSid);
        var refusal = await authority.AskAsync();

        Assert.NotNull(refusal);
        Assert.Equal(unreadable, refusal.CouldNotBeMade);
        Assert.Equal(unreadable ? AuthorizationRecheck.UnreadableNothingWritten : notHeld.Message, refusal.Message);
    }
}
