using System.Collections.Concurrent;
using System.Reflection;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using ExchangeAdminWeb.Authorization;
using ExchangeAdminWeb.Components.Pages;
using ExchangeAdminWeb.Models;
using ExchangeAdminWeb.Modules;
using ExchangeAdminWeb.Services;
using ExchangeAdminWeb.Services.Progress;
using ExchangeAdminWeb.Services.Storage;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.AspNetCore.Components.Endpoints;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;

namespace ExchangeAdminWeb.Tests;

/// <summary>
/// Every policy decision asks the rule: where the sign-in, the module's enablement and the stores would grant, the policy
/// is granted only if the directory's answer for the account agrees - and a check that could not be made fails as "could
/// not be read", never as a grant and never as a denial. Then what that means for the shared ask, for Calendar
/// Permissions' single removal and for a permission CSV run.
/// </summary>
/// <remarks>
/// The real handler, the real access check and the real stores over a temp config database; the directory is a stand-in
/// that answers what a test tells it to and counts its lookups. Nothing reaches a directory, Exchange or a mail relay.
/// </remarks>
public sealed class PolicyDirectoryRuleTests : IDisposable
{
    private const string Module = "CalendarPermissions";
    private const string AccountSid = "S-1-5-21-1000-2000-3000-1001";
    private const string GroupSid = "S-1-5-21-1000-2000-3000-1111";
    private const string OtherGroupSid = "S-1-5-21-1000-2000-3000-4444";
    private const string AdminGroupSid = "S-1-5-21-1000-2000-3000-9999";
    private const string BuiltInAdministrators = "S-1-5-32-544";

    private readonly Rig _rig = new();

    public void Dispose() => _rig.Dispose();

    private static ClaimsPrincipal SignIn(params string[] groups)
    {
        var claims = new List<Claim>
        {
            new(ClaimTypes.Name, "CONTOSO\\operator"),
            new(ClaimTypes.PrimarySid, AccountSid),
        };
        claims.AddRange(groups.Select(group => new Claim(ClaimTypes.GroupSid, group)));
        return new ClaimsPrincipal(new ClaimsIdentity(claims, "Negotiate"));
    }

    private static OperatorDirectoryMembership Member(params string[] groups) =>
        new(new HashSet<string>(groups, StringComparer.OrdinalIgnoreCase), AccountEnabled: true);

    private static bool SaysCouldNotBeRead(AuthorizationHandlerContext context) =>
        context.FailureReasons.Any(reason => reason is AuthorizationStoreUnreadable);

    private static GroupAuthorizationRequirement ModulePolicy => new(Module, dynamic: true);

    private static GroupAuthorizationRequirement AdminPolicy(string group = AdminGroupSid) => new([group], "AdminSettings");

    private async Task<AuthorizationHandlerContext> DecideAsync(
        GroupAuthorizationRequirement requirement, ClaimsPrincipal user, object? resource = null, GroupAuthorizationHandler? handler = null)
    {
        var context = new AuthorizationHandlerContext([requirement], user, resource);
        await (handler ?? _rig.Handler).HandleAsync(context);
        return context;
    }

    // ---- a module's policy --------------------------------------------------------------------------------------------

    [Fact]
    public async Task TheSignInMatches_AndAUsableAnswerAgrees_Granted_CompletedSynchronously_WithNoLookup()
    {
        _rig.Directory.Answer = Member(GroupSid);
        Assert.True((await DecideAsync(ModulePolicy, SignIn(GroupSid))).HasSucceeded);
        Assert.Equal(1, _rig.Directory.Lookups);

        var context = new AuthorizationHandlerContext([ModulePolicy], SignIn(GroupSid), null);
        var deciding = _rig.Handler.HandleAsync(context);

        Assert.True(deciding.IsCompletedSuccessfully);
        Assert.True(context.HasSucceeded);
        Assert.Equal(1, _rig.Directory.Lookups);
    }

    [Fact]
    public async Task NoUsableAnswer_OneLookup_ThenDecided()
    {
        _rig.Directory.Answer = Member(GroupSid);

        var context = await DecideAsync(ModulePolicy, SignIn(GroupSid));

        Assert.True(context.HasSucceeded);
        Assert.Equal(1, _rig.Directory.Lookups);

        // Aged out: one more lookup, and decided on it.
        _rig.Clock.Advance(Rig.Interval);
        _rig.Directory.Answer = Member(OtherGroupSid);
        var aged = await DecideAsync(ModulePolicy, SignIn(GroupSid));

        Assert.False(aged.HasSucceeded);
        Assert.Equal(2, _rig.Directory.Lookups);
    }

    [Fact]
    public async Task TheDirectorySaysTheAccountIsInNoneOfThePolicysGroups_Denied_WhateverTheSignInCarries()
    {
        _rig.Directory.Answer = Member(OtherGroupSid);

        var context = await DecideAsync(ModulePolicy, SignIn(GroupSid));

        Assert.False(context.HasSucceeded);
        Assert.True(context.HasFailed);
        Assert.False(SaysCouldNotBeRead(context));
    }

    [Fact]
    public async Task TheDirectorySaysTheAccountIsDisabled_Denied()
    {
        _rig.Directory.Answer = new OperatorDirectoryMembership(new HashSet<string> { GroupSid }, AccountEnabled: false);

        var context = await DecideAsync(ModulePolicy, SignIn(GroupSid));

        Assert.False(context.HasSucceeded);
        Assert.True(context.HasFailed);
        Assert.False(SaysCouldNotBeRead(context));
    }

    [Fact]
    public async Task TheLookupFails_ThePolicyFailsAsCouldNotBeRead_NotAsADenial()
    {
        _rig.Directory.Failure = new DirectoryUnavailableException("no domain controller answered (stand-in)");

        var context = await DecideAsync(ModulePolicy, SignIn(GroupSid));

        Assert.False(context.HasSucceeded);
        Assert.True(context.HasFailed);
        Assert.True(SaysCouldNotBeRead(context));
        Assert.Equal(1, _rig.Directory.Lookups);
    }

    // What decided before the directory matters decides as it always did, and costs no lookup.
    [Theory]
    [InlineData("not a member")]
    [InlineData("module disabled")]
    [InlineData("store unreadable")]
    public async Task TheSignInDoesNotMatch_OrTheModuleIsDisabled_OrAStoreCannotBeRead_AsToday_WithNoLookup(string why)
    {
        _rig.Directory.Answer = Member(GroupSid);
        var user = SignIn(why == "not a member" ? OtherGroupSid : GroupSid);
        if (why == "module disabled")
            _rig.Enable(false);
        if (why == "store unreadable")
            _rig.SectionReads.ReadsFail = true;

        var withTheRule = await DecideAsync(ModulePolicy, user);
        var withoutIt = await DecideAsync(ModulePolicy, user, handler: _rig.HandlerWithoutTheRule);

        Assert.False(withTheRule.HasSucceeded);
        Assert.Equal(withoutIt.FailureReasons.Select(reason => (reason.GetType(), reason.Message)),
            withTheRule.FailureReasons.Select(reason => (reason.GetType(), reason.Message)));
        Assert.Equal(why == "store unreadable", SaysCouldNotBeRead(withTheRule));
        Assert.Equal(0, _rig.Directory.Lookups);
    }

    [Fact]
    public async Task TheOffSwitch_TodaysDecision_WithNoLookup()
    {
        _rig.Directory.Failure = new DirectoryUnavailableException("the directory must not be asked (stand-in)");
        var handler = _rig.HandlerWithTheSwitchOff();

        var granted = await DecideAsync(ModulePolicy, SignIn(GroupSid), handler: handler);
        var refused = await DecideAsync(ModulePolicy, SignIn(OtherGroupSid), handler: handler);
        var admin = await DecideAsync(AdminPolicy(), SignIn(AdminGroupSid), handler: handler);

        Assert.True(granted.HasSucceeded);
        Assert.False(refused.HasSucceeded);
        Assert.True(admin.HasSucceeded);
        Assert.Equal(0, _rig.Directory.Lookups);
    }

    [Fact]
    public async Task APageRequestsOwnEndpointEvaluation_DoesNotApplyTheRule_AndMakesNoLookup()
    {
        _rig.Directory.Failure = new DirectoryUnavailableException("the directory must not be asked (stand-in)");
        var page = new DefaultHttpContext();
        page.SetEndpoint(new Endpoint(null, new EndpointMetadataCollection(new ComponentTypeMetadata(typeof(CalendarPermissions))), "page"));

        var context = await DecideAsync(ModulePolicy, SignIn(GroupSid), resource: page);

        Assert.True(context.HasSucceeded);
        Assert.Equal(0, _rig.Directory.Lookups);

        // Only a page's own: a request whose endpoint renders no page is decided on the rule.
        var notAPage = new DefaultHttpContext();
        notAPage.SetEndpoint(new Endpoint(null, new EndpointMetadataCollection(), "download"));
        var other = await DecideAsync(ModulePolicy, SignIn(GroupSid), resource: notAPage);

        Assert.False(other.HasSucceeded);
        Assert.True(SaysCouldNotBeRead(other));
        Assert.Equal(1, _rig.Directory.Lookups);
    }

    [Fact]
    public async Task APrincipalKeptFromEarlier_IsDecidedOnTheDirectorysAnswer()
    {
        var kept = SignIn(GroupSid);
        _rig.Directory.Answer = Member(GroupSid);
        Assert.True((await DecideAsync(ModulePolicy, kept)).HasSucceeded);

        // The same principal, its token unchanged, once the directory no longer shows the group.
        _rig.Clock.Advance(Rig.Interval);
        _rig.Directory.Answer = Member();
        var later = await DecideAsync(ModulePolicy, kept);

        Assert.False(later.HasSucceeded);
        Assert.False(SaysCouldNotBeRead(later));
    }

    [Fact]
    public async Task AGroupGrantedToAModuleAfterTheAnswerWasRecorded_IsComparedAgainstTheRecordedMembership()
    {
        var user = SignIn(GroupSid, OtherGroupSid);
        _rig.Directory.Answer = Member(GroupSid);
        Assert.True((await DecideAsync(ModulePolicy, user)).HasSucceeded);

        // The module is now granted through a group the sign-in carries and the recorded answer does not show.
        _rig.Allow(OtherGroupSid);
        var context = await DecideAsync(ModulePolicy, user);

        Assert.False(context.HasSucceeded);
        Assert.False(SaysCouldNotBeRead(context));
        Assert.Equal(1, _rig.Directory.Lookups);
    }

    // ---- an admin policy: the session comparison ---------------------------------------------------------------------

    [Fact]
    public async Task AnAdminPolicy_RunsTheSessionComparison()
    {
        _rig.Directory.Answer = Member(AdminGroupSid);
        Assert.True((await DecideAsync(AdminPolicy(), SignIn(AdminGroupSid))).HasSucceeded);
        Assert.Equal(1, _rig.Directory.Lookups);

        // The directory no longer shows the admin group: denied, as the directory said no.
        _rig.Clock.Advance(Rig.Interval);
        _rig.Directory.Answer = Member();
        var removed = await DecideAsync(AdminPolicy(), SignIn(AdminGroupSid));

        Assert.False(removed.HasSucceeded);
        Assert.False(SaysCouldNotBeRead(removed));
        Assert.Equal(2, _rig.Directory.Lookups);

        // And the directory cannot be asked: could not be read.
        _rig.Clock.Advance(Rig.Interval);
        _rig.Directory.Failure = new DirectoryUnavailableException("no domain controller answered (stand-in)");
        var unreadable = await DecideAsync(AdminPolicy(), SignIn(AdminGroupSid));

        Assert.False(unreadable.HasSucceeded);
        Assert.True(SaysCouldNotBeRead(unreadable));
    }

    [Fact]
    public async Task AnAdminPolicyThroughAStaticGroupTheDirectoryCannotAttest_FailsAsCouldNotBeRead()
    {
        using var rig = new Rig(adminGroups: [BuiltInAdministrators]);
        rig.Directory.Answer = Member(BuiltInAdministrators);

        var context = new AuthorizationHandlerContext([AdminPolicy(BuiltInAdministrators)], SignIn(BuiltInAdministrators), null);
        await rig.Handler.HandleAsync(context);

        Assert.False(context.HasSucceeded);
        Assert.True(SaysCouldNotBeRead(context));
        Assert.Equal(0, rig.Directory.Lookups);
    }

    // An admin list configured by name, passed on the sign-in by a name-form group claim, beside a module group's SID claim.
    private const string AdminGroupName = "CONTOSO\\ExchangeWebAdmins";

    private static ClaimsPrincipal SignInWithTheAdminName(params string[] groups)
    {
        var user = SignIn(groups);
        ((ClaimsIdentity)user.Identity!).AddClaim(new Claim(ClaimTypes.Role, AdminGroupName));
        return user;
    }

    private static Rig WithTheAdminListByName(Rig rig, bool translates = true)
    {
        rig.Directory.Translate = name => translates && name == AdminGroupName ? AdminGroupSid : null;
        return rig;
    }

    [Fact]
    public async Task AnAdminPolicyPassedByANameFormClaim_WhereTheDirectoryConfirmsOnlyAnUnrelatedGroup_IsRefused()
    {
        using var rig = WithTheAdminListByName(new Rig(adminGroups: [AdminGroupName]));
        rig.Directory.Answer = Member(GroupSid);

        var context = new AuthorizationHandlerContext([AdminPolicy(AdminGroupName)], SignInWithTheAdminName(GroupSid), null);
        await rig.Handler.HandleAsync(context);

        Assert.False(context.HasSucceeded);
        Assert.True(context.HasFailed);
        Assert.False(SaysCouldNotBeRead(context));
        Assert.Equal(1, rig.Directory.Lookups);
    }

    [Fact]
    public async Task AnAdminPolicyPassedByANameFormClaim_WhereTheDirectoryConfirmsTheAdminGroup_IsGranted()
    {
        using var rig = WithTheAdminListByName(new Rig(adminGroups: [AdminGroupName]));
        rig.Directory.Answer = Member(GroupSid, AdminGroupSid);

        var context = new AuthorizationHandlerContext([AdminPolicy(AdminGroupName)], SignInWithTheAdminName(GroupSid), null);
        await rig.Handler.HandleAsync(context);

        Assert.True(context.HasSucceeded);
    }

    [Fact]
    public async Task AnAdminPolicyPassedByANameFormClaim_WhoseNameCannotBeTranslated_FailsAsCouldNotBeRead()
    {
        using var rig = WithTheAdminListByName(new Rig(adminGroups: [AdminGroupName]), translates: false);
        rig.Directory.Answer = Member(GroupSid, AdminGroupSid);

        var context = new AuthorizationHandlerContext([AdminPolicy(AdminGroupName)], SignInWithTheAdminName(GroupSid), null);
        await rig.Handler.HandleAsync(context);

        Assert.False(context.HasSucceeded);
        Assert.True(SaysCouldNotBeRead(context));
    }

    // ---- a lookup's waiters are given the answer the store holds -----------------------------------------------------------

    private static async Task Until(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow.AddSeconds(30);
        while (!condition() && DateTime.UtcNow < deadline)
            await Task.Delay(10, TestContext.Current.CancellationToken);
        Assert.True(condition(), "the condition was not reached");
    }

    // Two reads of one account held apart: the policy's lookup, and the circuit's own read, which records what it read
    // through the check's Record as it does in the app. The circuit's read says the account is disabled; it either started
    // after the policy's lookup (and so is newer) or before it.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ALookupFinishingAfterAnotherReadOfTheAccount_HandsItsWaitersTheNewerOfTheTwo(bool theOtherReadStartedLater)
    {
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var beforeTheLookup = _rig.Clock.GetTimestamp();
        _rig.Clock.Advance(TimeSpan.FromSeconds(1));
        _rig.Directory.Answer = Member(GroupSid);
        _rig.Directory.Hold = release.Task;

        var deciding = DecideAsync(ModulePolicy, SignIn(GroupSid));
        await Until(() => _rig.Directory.Lookups == 1);
        _rig.Clock.Advance(TimeSpan.FromSeconds(1));
        _rig.Check.Record(
            AccountSid,
            new OperatorDirectoryMembership(new HashSet<string> { GroupSid }, AccountEnabled: false),
            theOtherReadStartedLater ? _rig.Clock.GetTimestamp() : beforeTheLookup);
        release.SetResult();
        var context = await deciding;

        // The newer refusal decides when the other read is newer; the lookup's own answer when it is.
        Assert.Equal(!theOtherReadStartedLater, context.HasSucceeded);
        Assert.False(SaysCouldNotBeRead(context));
        Assert.Equal(!theOtherReadStartedLater, _rig.Check.UsableAnswerFor(AccountSid)!.Membership.AccountEnabled);
    }

    // ---- settings read before a wait are read again after it ----------------------------------------------------------------

    [Theory]
    [InlineData("module disabled", false, false)]
    [InlineData("the matching group removed", false, false)]
    [InlineData("the store unreadable", false, true)]
    [InlineData("the list changed and still granting", true, false)]
    public async Task ASettingChangedWhileTheDecisionWaitedForTheDirectory_IsReadAgainBeforeItGrants(
        string change, bool granted, bool couldNotBeRead)
    {
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _rig.Directory.Answer = Member(GroupSid);
        _rig.Directory.Hold = release.Task;

        var deciding = DecideAsync(ModulePolicy, SignIn(GroupSid));
        await Until(() => _rig.Directory.Lookups == 1);
        switch (change)
        {
            case "module disabled":
                _rig.Enable(false);
                break;
            case "the matching group removed":
                _rig.Allow(OtherGroupSid);
                break;
            case "the store unreadable":
                _rig.SectionReads.ReadsFail = true;
                break;
            default:
                _rig.Allow(OtherGroupSid, GroupSid);
                break;
        }

        release.SetResult();
        var context = await deciding;

        Assert.Equal(granted, context.HasSucceeded);
        Assert.Equal(!granted, context.HasFailed);
        Assert.Equal(couldNotBeRead, SaysCouldNotBeRead(context));
    }

    // ---- a definite denial is said as a denial ------------------------------------------------------------------------------

    // Trace Search is a granular permission: its policy needs Header Analysis (the main requirement) and Trace Search itself.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AGranularPolicy_WhoseMainLookupFails_IsADenialWhereItsGranularSectionGrantsNothing_AndUnreadableOnlyWhereEveryFailureIs(
        bool theGranularSectionGrants)
    {
        _rig.EnableOnly("MessageTrace");
        var sections = new Dictionary<string, string[]> { ["MessageTrace"] = [GroupSid] };
        if (theGranularSectionGrants)
            sections["MessageTraceSearch"] = [GroupSid];
        _rig.Allow(sections);
        _rig.Directory.Failure = new DirectoryUnavailableException("no domain controller answered (stand-in)");

        var result = await _rig.Authorization.AuthorizeAsync(SignIn(GroupSid), "MessageTraceSearch");

        Assert.False(result.Succeeded);
        Assert.Contains(result.Failure!.FailureReasons, reason => reason is AuthorizationStoreUnreadable);
        Assert.Equal(theGranularSectionGrants, AuthorizationStoreUnreadable.IsWhy(result));
    }

    // ---- the preparation of an admin policy's comparison is bounded --------------------------------------------------------

    [Fact]
    public async Task UnderAStalledNameLookup_AtMostTheBoundPrepareAtOnce_TheRestAreUnverifiedAtTheirDeadline_AndALaterOneIsAnswered()
    {
        var deadline = TimeSpan.FromMilliseconds(500);
        using var rig = new Rig(adminGroups: [AdminGroupName], lookupTimeout: deadline);
        using var stalled = new ManualResetEventSlim(false);
        var inside = 0;
        var mostAtOnce = 0;
        rig.Directory.Translate = name =>
        {
            var now = Interlocked.Increment(ref inside);
            InterlockedMax(ref mostAtOnce, now);
            try
            {
                stalled.Wait(TimeSpan.FromSeconds(30));
            }
            finally
            {
                Interlocked.Decrement(ref inside);
            }

            return name == AdminGroupName ? AdminGroupSid : null;
        };
        rig.Directory.Answer = Member(GroupSid, AdminGroupSid);

        var started = DateTime.UtcNow;
        var evaluations = Enumerable.Range(0, 6).Select(async _ =>
        {
            var context = new AuthorizationHandlerContext([AdminPolicy(AdminGroupName)], SignInWithTheAdminName(GroupSid), null);
            await rig.Handler.HandleAsync(context);
            return context;
        }).ToList();
        var decided = await Task.WhenAll(evaluations);
        var took = DateTime.UtcNow - started;

        Assert.All(decided, context =>
        {
            Assert.False(context.HasSucceeded);
            Assert.True(SaysCouldNotBeRead(context));
        });
        Assert.Equal(OperatorAccessCheck.PreparationSlots, Volatile.Read(ref mostAtOnce));
        Assert.True(took < TimeSpan.FromSeconds(10), $"the callers were answered after {took}, not at their deadline");
        Assert.Equal(0, rig.Directory.Lookups);

        // Released: the stalled preparations give their slots back, and the next evaluation is answered.
        stalled.Set();
        await Until(() => rig.Check.PreparationsUnderWay == 0);
        var later = new AuthorizationHandlerContext([AdminPolicy(AdminGroupName)], SignInWithTheAdminName(GroupSid), null);
        await rig.Handler.HandleAsync(later);

        Assert.True(later.HasSucceeded);
    }

    private static void InterlockedMax(ref int target, int value)
    {
        int seen;
        while ((seen = Volatile.Read(ref target)) < value && Interlocked.CompareExchange(ref target, value, seen) != seen)
        {
        }
    }

    // ---- Module Configuration: a module admin's grant, where it authorises a write ------------------------------------------

    private static readonly Type ModuleConfigPage = typeof(ExchangeAdminWeb.Components.Pages.ModuleConfig);

    // The settings page over its real stores, its Admin Settings check refusing, its operator a module admin of
    // moduleId who holds both the admin group and the module's admin group in the sign-in - and its module-admin grant
    // decided through the real access check, over this rig's stand-in directory, in the given state.
    private SettingsPageHarness DelegatedAdmin(string moduleId, string directory, out ClaimsPrincipal user)
    {
        var h = new SettingsPageHarness();
        h.ModuleAdmins.SetModuleAdmins(moduleId, [SettingsPageHarness.AdminSid]);
        var options = new CircuitRevalidationOptions(Rig.Interval, TimeSpan.FromSeconds(60));
        var check = new OperatorAccessCheck(
            _rig.Directory, new AuthorizationGroupInventory(h.SectionAccess, h.ModuleAdmins, _rig.Directory), options)
        { Clock = _rig.Clock };
        h.ModuleAdminAccess = new ModuleAdminAccess(h.ModuleAdmins, check, options);

        var signedIn = new ClaimsPrincipal(new ClaimsIdentity(
            [
                new Claim(ClaimTypes.Name, h.AdminName),
                new Claim(ClaimTypes.PrimarySid, AccountSid),
                new Claim(ClaimTypes.GroupSid, SettingsPageHarness.AdminSid),
                new Claim(ClaimTypes.GroupSid, AdminGroupSid),
            ], "Negotiate"));
        h.AuthState.GetAuthenticationStateAsync().Returns(_ => new AuthenticationState(signedIn));
        user = signedIn;

        switch (directory)
        {
            case "disabled":
                _rig.Directory.Answer = new OperatorDirectoryMembership(
                    new HashSet<string> { SettingsPageHarness.AdminSid, AdminGroupSid }, AccountEnabled: false);
                break;
            case "confirmed":
                _rig.Directory.Answer = Member(SettingsPageHarness.AdminSid);
                break;
            default:
                _rig.Directory.Failure = new DirectoryUnavailableException("no domain controller answered (stand-in)");
                break;
        }

        return h;
    }

    [Theory]
    [InlineData("disabled")]
    [InlineData("confirmed")]
    [InlineData("unreadable")]
    public async Task ModuleConfig_AModuleAdminsConfigSave_IsDecidedOnTheDirectorysAnswer(string directory)
    {
        using var h = DelegatedAdmin("MailboxPermissions", directory, out _);
        var page = h.OpenModuleConfig("MailboxPermissions");
        SettingsPageHarness.Field<Dictionary<string, string>>(page, ModuleConfigPage, "currentConfigState")["DelineaSecretId"] = "4242";
        h.AdminAllowed = false;

        await h.RunAsync(page, "SaveConfigAsync");

        var saved = h.StoredModuleConfig("MailboxPermissions").Contains("4242", StringComparison.Ordinal);
        Assert.Equal(directory == "confirmed", saved);
        // A directory that cannot answer is a check that could not be made, said in those words; a refusal is the denial.
        if (!saved)
        {
            Assert.Equal(directory == "unreadable" ? AuthorizationRecheck.UnreadableNothingWritten : "You are not authorized to configure this module.",
                SettingsPageHarness.Field<string?>(page, ModuleConfigPage, "statusMessage"));
        }
    }

    [Theory]
    [InlineData("disabled")]
    [InlineData("confirmed")]
    [InlineData("unreadable")]
    public async Task ModuleConfig_AModuleAdminsAllowlistSave_IsDecidedOnTheDirectorysAnswer(string directory)
    {
        using var h = DelegatedAdmin("ADAttributeEditor", directory, out _);
        var page = h.OpenModuleConfig("ADAttributeEditor", h.CreateAttributeEditor());
        await h.RunAsync(page, "AddAttribute");
        await h.RunAsync(page, "UpdateAttrName", 0, new ChangeEventArgs { Value = "department" });
        await h.RunAsync(page, "UpdateAttrLabel", 0, new ChangeEventArgs { Value = "Department" });
        h.AdminAllowed = false;

        await h.RunAsync(page, "SaveAllowlistAsync");

        var stored = new AttributeEditorRepository(TestConfigStore.Create(h.Root)).ReadAllowlistSnapshot();
        Assert.Equal(directory == "confirmed", stored.Rows.Any(row => row.Name == "department"));
        if (directory != "confirmed")
        {
            Assert.Equal(directory == "unreadable" ? AuthorizationRecheck.UnreadableNothingWritten : "You are not authorized to save the attribute allowlist.",
                SettingsPageHarness.Field<string?>(page, ModuleConfigPage, "allowlistError"));
        }
    }

    [Theory]
    [InlineData("disabled")]
    [InlineData("confirmed")]
    [InlineData("unreadable")]
    public async Task ModuleConfig_AModuleAdminsVerify_IsDecidedOnTheDirectorysAnswer(string directory)
    {
        using var h = DelegatedAdmin("EmergencyDisable", directory, out _);
        h.ModuleConfig.SaveModuleConfig("EmergencyDisable", new Dictionary<string, string> { ["LockdownOuDn"] = "OU=Gone,DC=contoso,DC=com" });
        h.ModuleConfigVerifier = SettingsRecheck.NoDirectoryVerifier();
        var page = h.OpenModuleConfig("EmergencyDisable");
        h.AdminAllowed = false;

        // The press's first ask, on the page: the module admin grant decided on the directory's answer.
        await h.RunAsync(page, "VerifyConfigAsync");

        var allowed = h.AuditEvents().Any(e => SettingsRecheck.Text(e, "section") == ModuleConfigVerifyActions.Section && SettingsRecheck.Text(e, "result") == "Success");
        Assert.Equal(directory == "confirmed", allowed);
        if (directory == "unreadable")
            Assert.Equal(AuthorizationRecheck.UnreadableNothingWritten, SettingsPageHarness.Field<string?>(page, ModuleConfigPage, "configVerifyMessage"));
    }

    // ---- one account per decision -----------------------------------------------------------------------------------------

    private const string OtherAccountSid = "S-1-5-21-1000-2000-3000-1002";

    // Account A is the identity the name is read from; account B is a second identity carrying a SID and the module's group.
    // The directory says A is disabled and B is enabled and in the group.
    private ClaimsPrincipal TwoIdentities(bool theNamedOneCarriesItsSid)
    {
        _rig.Directory.AnswerFor[AccountSid] = new OperatorDirectoryMembership(new HashSet<string> { GroupSid }, AccountEnabled: false);
        _rig.Directory.AnswerFor[OtherAccountSid] = Member(GroupSid);

        var named = new List<Claim> { new(ClaimTypes.Name, "CONTOSO\\a") };
        if (theNamedOneCarriesItsSid)
            named.Add(new Claim(ClaimTypes.PrimarySid, AccountSid));
        var other = new List<Claim>
        {
            new(ClaimTypes.Name, "CONTOSO\\b"),
            new(ClaimTypes.PrimarySid, OtherAccountSid),
            new(ClaimTypes.GroupSid, GroupSid),
        };
        return new ClaimsPrincipal([new ClaimsIdentity(named, "Negotiate"), new ClaimsIdentity(other, "Negotiate")]);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task APrincipalOfTwoIdentities_IsGrantedNothing_AndNothingIsWritten(bool theNamedOneCarriesItsSid)
    {
        var user = TwoIdentities(theNamedOneCarriesItsSid);

        var context = await DecideAsync(ModulePolicy, user);
        var sends = 0;
        var sent = await AuthorizationRecheck.SendAsync(
            Permission(user).ForTarget(TargetProtection.NotProtected), NullLogger.Instance, "a test write", () => Task.FromResult(++sends));

        Assert.False(context.HasSucceeded);
        Assert.True(SaysCouldNotBeRead(context));
        Assert.NotNull(sent.Refusal);
        Assert.True(sent.Refusal.CouldNotBeMade);
        Assert.Equal(0, sends);
    }

    [Fact]
    public async Task TheSharedAsksAccountRead_RefusesAPrincipalOfTwoIdentities_AsCouldNotBeMade_WhateverThePoliciesSay()
    {
        var user = TwoIdentities(theNamedOneCarriesItsSid: false);
        var grantsEverything = Substitute.For<IAuthorizationService>();
        grantsEverything.AuthorizeAsync(Arg.Any<ClaimsPrincipal>(), Arg.Any<object?>(), Arg.Any<string>())
            .Returns(Task.FromResult(AuthorizationResult.Success()));
        var authState = Substitute.For<AuthenticationStateProvider>();
        authState.GetAuthenticationStateAsync().Returns(_ => Task.FromResult(new AuthenticationState(user)));
        var permission = new WritePermission(authState, grantsEverything, new CircuitRevocation(), NullLogger.Instance, "a test write")
            .Requiring(Module, SelfGrantRefusalRecord.ReauthorizationDenied);
        var sends = 0;

        var sent = await AuthorizationRecheck.SendAsync(
            permission.ForTarget(TargetProtection.NotProtected), NullLogger.Instance, "a test write", () => Task.FromResult(++sends));

        Assert.NotNull(sent.Refusal);
        Assert.True(sent.Refusal.CouldNotBeMade);
        Assert.Equal(0, sends);
    }

    // ---- the shared ask --------------------------------------------------------------------------------------------------

    private WritePermission Permission(ClaimsPrincipal user, CircuitRevocation? revocation = null)
    {
        var authState = Substitute.For<AuthenticationStateProvider>();
        authState.GetAuthenticationStateAsync().Returns(_ => Task.FromResult(new AuthenticationState(user)));
        return new WritePermission(authState, _rig.Authorization, revocation ?? new CircuitRevocation(), NullLogger.Instance, "a test write")
            .Requiring(Module, SelfGrantRefusalRecord.ReauthorizationDenied);
    }

    [Fact]
    public async Task AnAskThatCouldNotBeVerified_SaysNothingWasWritten_UntilAWriteOfTheActionWasIssued_ThenTheSecondWording()
    {
        var user = SignIn(GroupSid);

        // Never verified: nothing of the action was issued.
        _rig.Directory.Failure = new DirectoryUnavailableException("no domain controller answered (stand-in)");
        var before = await Permission(user).ForTarget(TargetProtection.NotProtected).AskAsync();

        Assert.NotNull(before);
        Assert.True(before.CouldNotBeMade);
        Assert.Equal(AuthorizationRecheck.UnreadableNothingWritten, before.Message);
        Assert.Equal(WriteRefusal.AuthorizationStep, before.RefusedAt);

        // Verified, and a write issued; then the answer ages out and the directory cannot be asked.
        _rig.Directory.Failure = null;
        _rig.Directory.Answer = Member(GroupSid);
        var permission = Permission(user);
        var authority = permission.ForTarget(TargetProtection.NotProtected);
        var sent = await AuthorizationRecheck.SendAsync(authority, NullLogger.Instance, "a test write", () => Task.FromResult(true));
        Assert.Null(sent.Refusal);

        _rig.Clock.Advance(Rig.Interval);
        _rig.Directory.Failure = new DirectoryUnavailableException("no domain controller answered (stand-in)");
        var after = await authority.AskAsync();
        var pageAsk = await permission.AskOperatorAsync();

        Assert.NotNull(after);
        Assert.True(after.CouldNotBeMade);
        Assert.Equal("Access could not be verified for the next change. Check the results before retrying.", after.Message);
        Assert.DoesNotContain("Nothing was written", after.Message, StringComparison.Ordinal);
        Assert.Equal(after.Message, after.Recorded);
        Assert.Equal(WriteRefusal.AuthorizationStep, after.RefusedAt);
        Assert.True(after.AtRecheck);
        Assert.Equal(after.Message, pageAsk.Refusal!.Message);
        Assert.True(pageAsk.Refusal.CouldNotBeMade);

        // A denial after a write keeps its own words.
        _rig.Clock.Advance(Rig.Interval);
        _rig.Directory.Failure = null;
        _rig.Directory.Answer = Member();
        var denied = await authority.AskAsync();
        Assert.Equal(SelfGrantRefusalRecord.ReauthorizationDenied, denied!.Message);
        Assert.False(denied.CouldNotBeMade);
    }

    [Fact]
    public async Task ALookupStillRunningAtTheAsksBound_RefusesTheWrite_NothingIsSent_AndTheLateAnswerServesTheNextAsk()
    {
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _rig.Directory.Answer = Member(GroupSid);
        _rig.Directory.Hold = release.Task;
        var authority = Permission(SignIn(GroupSid)).WithBound(TimeSpan.FromMilliseconds(300)).ForTarget(TargetProtection.NotProtected);
        var sends = 0;

        var refused = await AuthorizationRecheck.SendAsync(authority, NullLogger.Instance, "a test write", () => Task.FromResult(++sends));

        Assert.NotNull(refused.Refusal);
        Assert.Equal(AuthorizationRecheck.UnreadableNothingWritten, refused.Refusal.Message);
        Assert.Equal(0, sends);

        // The lookup runs on to its own bound; its answer is recorded and serves the next ask, with no lookup of its own.
        release.SetResult();
        var deadline = DateTime.UtcNow.AddSeconds(30);
        while (_rig.Check.UsableAnswerFor(AccountSid) is null && DateTime.UtcNow < deadline)
            await Task.Delay(20, TestContext.Current.CancellationToken);

        var next = await AuthorizationRecheck.SendAsync(authority, NullLogger.Instance, "a test write", () => Task.FromResult(++sends));

        Assert.Null(next.Refusal);
        Assert.Equal(1, sends);
        Assert.Equal(1, _rig.Directory.Lookups);
    }

    // ---- Calendar Permissions, single removal (finding 1) ----------------------------------------------------------------

    private const BindingFlags Members = BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public;
    private const string CalendarTarget = "shared@contoso.test";
    private const string Grantee = "other@contoso.test";
    private static readonly Guid CalendarGuid = Guid.Parse("0f0f0f0f-3333-4444-8555-777777777778");

    [Theory]
    [InlineData("unreadable")]
    [InlineData("not a member")]
    public async Task CalendarPermissions_SingleRemoval_ThePagesAskRefuses_AndRemoveMailboxFolderPermissionIsNeverInvoked(string directory)
    {
        using var h = new ExchangeWriteHarness();
        h.AddMailbox(CalendarTarget, CalendarGuid);
        if (directory == "unreadable")
            _rig.Directory.Failure = new DirectoryUnavailableException("no domain controller answered (stand-in)");
        else
            _rig.Directory.Answer = Member(OtherGroupSid);

        var page = new CalendarPermissions();
        page.GetType().GetField("authChecked", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
            .SetValue(page, true); // the page's own check passed when it opened; the single removal is what is driven
        var auth = Substitute.For<AuthenticationStateProvider>();
        auth.GetAuthenticationStateAsync().Returns(new AuthenticationState(SignIn(GroupSid)));
        Set(page, "AuthStateProvider", auth);
        Set(page, "AuthorizationService", _rig.Authorization);
        Set(page, "Revocation", new CircuitRevocation());
        Set(page, "Tickets", new TicketGate(new ServiceNowService(h.Config, NullLogger<ServiceNowService>.Instance, Substitute.For<IHttpClientFactory>())));
        Set(page, "Validator", h.NothingProtectedValidator(ExchangeWriteHarness.ExchangeKnows(CalendarTarget, CalendarTarget, CalendarGuid)));
        Set(page, "Audit", h.Audit);
        Set(page, "Email", Substitute.For<EmailService>(h.Config, Substitute.For<ILogger<EmailService>>()));
        Set(page, "ClientInfo", new ClientInfoService());
        Set(page, "Logger", NullLogger<CalendarPermissions>.Instance);
        Set(page, "Progress", new ActivityProgressService());
        Set(page, "CalendarService", new CalendarPermissionService(h.Pool, null!, NullLogger<CalendarPermissionService>.Instance, h.Config, null!, h.Trace));
        SetField(page, "currentUser", ExchangeWriteHarness.OperatorLogonName);
        SetField(page, "tabIndex", 1);
        SetField(page, "targetMailbox", CalendarTarget);
        SetField(page, "affectedUser", Grantee);
        SetField(page, "ticketNumber", "INC100");

        await (Task)page.GetType().GetMethod("SubmitSingle", Members)!.Invoke(page, null)!;

        var result = Assert.IsType<PermissionResult>(page.GetType().GetField("result", Members)!.GetValue(page));
        Assert.False(result.Success);
        Assert.Equal(
            directory == "unreadable" ? AuthorizationRecheck.UnreadableNothingWritten : SelfGrantRefusalRecord.ReauthorizationDenied,
            result.Message);
        Assert.Empty(h.CallsTo("Remove-MailboxFolderPermission"));
        Assert.Empty(h.Writes);
        var row = Assert.Single(h.AuditRows());
        Assert.Equal("RemoveCalendar", row.GetProperty("action").GetString());
        Assert.Equal(result.Message, row.GetProperty("error").GetString());
    }

    private static void Set(object page, string property, object? value) =>
        page.GetType().GetProperty(property, Members)!.SetValue(page, value);

    private static void SetField(object page, string field, object? value) =>
        page.GetType().GetField(field, Members)!.SetValue(page, value);

    // ---- a permission CSV run ----------------------------------------------------------------------------------------------

    [Fact]
    public async Task APermissionCsvRunWhoseRowAskIsUnverified_RefusesThatRowAndEveryLaterOne_WritesNone_AndTheRowsValidationAndRecordsGoOn()
    {
        using var h = new ExchangeWriteHarness();
        const string otherTarget = "othershared@contoso.test";
        var otherGuid = Guid.Parse("0f0f0f0f-3333-4444-8555-777777777779");
        h.AddMailbox(CalendarTarget, CalendarGuid);
        h.AddMailbox(otherTarget, otherGuid);
        var resolver = ExchangeWriteHarness.ExchangeKnows(CalendarTarget, CalendarTarget, CalendarGuid);
        resolver.ResolveRecipientAsync(otherTarget).Returns(
            new ResolvedRecipient(otherTarget, "ext-" + otherTarget, "UserMailbox", ExistsOnPrem: false, ExchangeGuid: otherGuid));
        var grantee = h.Forest.AddUser("other", upn: Grantee, mail: Grantee, proxies: [$"SMTP:{Grantee}"]);
        h.HoldsACalendarEntry(Grantee, grantee.Guid.ToString("D"));
        _rig.Directory.Failure = new DirectoryUnavailableException("no domain controller answered (stand-in)");

        // The third row names no user: its own validation still answers for it.
        var csv = $"Target,User,AccessRight\n{CalendarTarget},{Grantee},Reviewer\n{otherTarget},{Grantee},Reviewer\n{CalendarTarget},,Reviewer\n";
        var bulk = await new CalendarPermissionService(h.Pool, null!, NullLogger<CalendarPermissionService>.Instance, h.Config, null!, h.Trace)
            .ProcessCalendarPermissionsCsvAsync(new MemoryStream(Encoding.UTF8.GetBytes(csv)), true, h.NothingProtectedValidator(resolver),
                ExchangeWriteHarness.OperatorLogonName, h.Audit, Substitute.For<EmailService>(h.Config, Substitute.For<ILogger<EmailService>>()),
                "10.0.0.5", "INC100", actingUser: h.Operator, permission: Permission(SignIn(GroupSid)));

        Assert.Equal(["FAILED", "FAILED", "FAILED"], bulk.Entries.Select(entry => entry.Status));
        Assert.Equal(AuthorizationRecheck.UnreadableNothingWritten, bulk.Entries[0].Message);
        Assert.Equal(AuthorizationRecheck.UnreadableNothingWritten, bulk.Entries[1].Message);
        Assert.StartsWith("No user specified", bulk.Entries[2].Message, StringComparison.Ordinal);
        Assert.Empty(h.CallsTo("Set-MailboxFolderPermission"));
        Assert.Empty(h.CallsTo("Add-MailboxFolderPermission"));
        Assert.Empty(h.Writes);

        // The row ask was made once, for the first row: the second was refused at its entry in the run's words.
        Assert.Equal(1, _rig.Directory.Lookups);
        var rows = h.AuditRows().Where(row => row.GetProperty("action").GetString() == "BulkSetCalendar").ToList();
        Assert.Equal(2, rows.Count);
        Assert.All(rows, row =>
        {
            Assert.Equal("Failed", row.GetProperty("result").GetString());
            Assert.Equal(AuthorizationRecheck.UnreadableNothingWritten, row.GetProperty("error").GetString());
            Assert.Equal(WriteRefusal.AuthorizationStep, row.GetProperty("refusedAt").GetString());
            Assert.False(row.GetProperty("mutationAttempted").GetBoolean());
        });
        Assert.Single(h.AuditRows(), row => row.GetProperty("action").GetString() == "BulkSetCalendar_NoUser");
    }

    // ---- the rig ----------------------------------------------------------------------------------------------------------

    /// <summary>A clock that moves only when told to.</summary>
    private sealed class ManualClock : TimeProvider
    {
        private long _ticks = 1;

        public override long TimestampFrequency => TimeSpan.TicksPerSecond;

        public override long GetTimestamp() => Interlocked.Read(ref _ticks);

        public void Advance(TimeSpan by) => Interlocked.Add(ref _ticks, by.Ticks);
    }

    /// <summary>The directory stand-in: answers <see cref="Answer"/>, or throws <see cref="Failure"/>; counts its lookups.</summary>
    private sealed class StandInDirectory : IOperatorMembershipDirectory
    {
        private int _lookups;

        public volatile OperatorDirectoryMembership? Answer;
        public volatile Exception? Failure;
        public volatile Task? Hold;

        /// <summary>An answer for one account SID, ahead of <see cref="Answer"/>.</summary>
        public ConcurrentDictionary<string, OperatorDirectoryMembership> AnswerFor { get; } = new(StringComparer.OrdinalIgnoreCase);

        public int Lookups => Volatile.Read(ref _lookups);

        public async Task<OperatorDirectoryMembership> GetMembershipAsync(string userSid, string? netBiosDomain, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _lookups);
            if (Hold is { } hold)
                await hold.WaitAsync(cancellationToken);
            if (Failure is { } failure)
                throw failure;
            if (AnswerFor.TryGetValue(userSid, out var answer))
                return answer;
            return Answer ?? throw new DirectoryUnavailableException("the stand-in was given no answer");
        }

        /// <summary>How a group name translates; none when not set.</summary>
        public volatile Func<string, string?>? Translate;

        public string? TranslateGroupName(string groupName) => Translate?.Invoke(groupName);
    }

    private sealed class Rig : IDisposable
    {
        public static readonly TimeSpan Interval = TimeSpan.FromMinutes(5);

        private readonly TempDir _temp = new();
        private readonly SectionAccessRepository _sections;
        private readonly ModuleEnablementRepository _enablement;
        private readonly SectionAccessService _sectionAccess;
        private readonly ModuleEnablementService _enablementService;
        private readonly ModuleCatalog _catalog = new();
        private readonly ServiceProvider _provider;

        public Rig(string[]? adminGroups = null, TimeSpan? lookupTimeout = null)
        {
            adminGroups ??= [AdminGroupSid];
            var settings = new Dictionary<string, string?>();
            for (var i = 0; i < adminGroups.Length; i++)
                settings[$"Security:AdminGroups:{i}"] = adminGroups[i];
            var config = new ConfigurationBuilder().AddInMemoryCollection(settings).Build();
            var env = Substitute.For<IWebHostEnvironment>();
            env.ContentRootPath.Returns(_temp.Path);

            var store = TestConfigStore.Create(_temp.Path);
            SectionReads = new AttributeEditorHarness.SwitchableStore(store);
            _sections = new SectionAccessRepository(store);
            _enablement = new ModuleEnablementRepository(store);
            _sectionAccess = new SectionAccessService(config, NullLogger<SectionAccessService>.Instance, env, _catalog, new SectionAccessRepository(SectionReads));
            var moduleConfig = new ModuleConfigService(_catalog, env, TestConfigStore.CreateModuleConfig(_temp.Path), NullLogger<ModuleConfigService>.Instance);
            _enablementService = new ModuleEnablementService(_catalog, env, moduleConfig, _enablement, config, NullLogger<ModuleEnablementService>.Instance);
            var moduleAdmins = new ModuleAdminService(env, new ModuleAdminRepository(store), NullLogger<ModuleAdminService>.Instance);

            Allow(GroupSid);
            Enable(true);

            var options = new CircuitRevalidationOptions(Interval, lookupTimeout ?? TimeSpan.FromSeconds(60));
            Check = new OperatorAccessCheck(
                Directory, new AuthorizationGroupInventory(_sectionAccess, moduleAdmins, Directory), options)
            { Clock = Clock };
            Handler = new GroupAuthorizationHandler(
                NullLogger<GroupAuthorizationHandler>.Instance, _sectionAccess, _catalog, _enablementService, Check, options);
            HandlerWithoutTheRule = new GroupAuthorizationHandler(
                NullLogger<GroupAuthorizationHandler>.Instance, _sectionAccess, _catalog, _enablementService);

            var services = new ServiceCollection().AddLogging();
            services.AddAuthorization(options => _catalog.ConfigureAuthorizationPolicies(options, adminGroups));
            services.AddSingleton<IAuthorizationHandler>(Handler);
            _provider = services.BuildServiceProvider();
            Authorization = _provider.GetRequiredService<IAuthorizationService>();
        }

        public StandInDirectory Directory { get; } = new();

        public ManualClock Clock { get; } = new();

        public AttributeEditorHarness.SwitchableStore SectionReads { get; }

        public OperatorAccessCheck Check { get; }

        public GroupAuthorizationHandler Handler { get; }

        public GroupAuthorizationHandler HandlerWithoutTheRule { get; }

        public IAuthorizationService Authorization { get; }

        /// <summary>The handler as the container builds it with <c>Authentication:RevalidationEnabled</c> false.</summary>
        public GroupAuthorizationHandler HandlerWithTheSwitchOff() => new(
            NullLogger<GroupAuthorizationHandler>.Instance, _sectionAccess, _catalog, _enablementService, Check,
            new CircuitRevalidationOptions(Interval, TimeSpan.FromSeconds(60), Enabled: false));

        public void Allow(params string[] groupSids) => _sections.SaveAll(new Dictionary<string, string[]> { [Module] = groupSids });

        public void Allow(Dictionary<string, string[]> sections) => _sections.SaveAll(sections);

        public void EnableOnly(params string[] modules) =>
            _enablement.SaveAll(modules.Append("ExchangeOnline").ToDictionary(module => module, _ => true));

        public void Enable(bool module) => _enablement.SaveAll(new Dictionary<string, bool> { ["ExchangeOnline"] = true, [Module] = module });

        public void Dispose()
        {
            _provider.Dispose();
            _temp.Dispose();
        }
    }
}
