using System.Security.Claims;
using System.Text.Json;
using System.Text.RegularExpressions;
using ExchangeAdminWeb.Authorization;
using ExchangeAdminWeb.Modules;
using ExchangeAdminWeb.Services;
using ExchangeAdminWeb.Services.Storage;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.AspNetCore.Components.Server;
using Microsoft.AspNetCore.Components.Server.Circuits;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using NSubstitute.ExceptionExtensions;

namespace ExchangeAdminWeb.Tests;

/// <summary>
/// aud-a29b: a circuit's group membership is re-derived from the directory while it is open, and
/// a circuit whose access was removed - or can no longer be confirmed - stops working.
/// </summary>
/// <remarks>
/// Every directory answer here comes from a substitute <see cref="IOperatorMembershipDirectory"/>;
/// nothing in this file reaches Active Directory. The section-access and module-admin stores are
/// the real services over a throwaway SQLite file, so the compared set is the one production
/// computes rather than a list the test made up.
/// </remarks>
public class CircuitRevalidationTests
{
    private const string DomainSid = "S-1-5-21-1000-2000-3000";
    private const string OperatorSid = DomainSid + "-1105";
    private const string OperatorName = @"CONTOSO\operator";
    private const string DomainUsersSid = DomainSid + "-513";
    private const string SectionGroupSid = DomainSid + "-5001";
    private const string ModuleAdminGroupSid = DomainSid + "-5002";
    private const string UnconsultedGroupSid = DomainSid + "-5003";
    private const string NamedAdminGroupSid = DomainSid + "-5004";
    private const string LaterGrantedGroupSid = DomainSid + "-5005";
    private const string OtherTeamSid = DomainSid + "-5006";
    private const string OtherOperatorSid = DomainSid + "-1106";
    private const string OtherOperatorName = @"CONTOSO\other";
    private const string NamedAdminGroup = @"CONTOSO\App-Admins";

    // ------------------------------------------------------------------ the verdict

    [Fact]
    public async Task UnchangedMembership_StaysValid()
    {
        using var h = new Harness();
        h.Grant("MailboxPermissions", SectionGroupSid);
        h.DirectoryReturns(enabled: true, SectionGroupSid, DomainUsersSid);

        var valid = await h.Provider().ValidateAsync(Operator(SectionGroupSid, DomainUsersSid), "Interval", Ct);

        Assert.True(valid);
        Assert.False(h.Revocation.IsRevoked);
        Assert.Empty(h.AuditEvents());
    }

    [Fact]
    public async Task RemovedConsultedSid_InvalidatesTheCircuit()
    {
        using var h = new Harness();
        h.Grant("MailboxPermissions", SectionGroupSid);
        h.DirectoryReturns(enabled: true, DomainUsersSid);

        var valid = await h.Provider().ValidateAsync(Operator(SectionGroupSid, DomainUsersSid), "Interval", Ct);

        Assert.False(valid);
        Assert.Equal(CircuitRevocationReason.MembershipChanged, h.Revocation.Reason);
    }

    [Fact]
    public async Task AddedSid_StaysValid()
    {
        using var h = new Harness();
        h.Grant("MailboxPermissions", SectionGroupSid);
        h.Grant("CalendarPermissions", LaterGrantedGroupSid);

        // The directory now reports a consulted group the token does not carry, and an
        // unconsulted one besides. Gaining access is not a reason to end a session.
        h.DirectoryReturns(enabled: true, SectionGroupSid, LaterGrantedGroupSid, UnconsultedGroupSid, DomainUsersSid);

        var valid = await h.Provider().ValidateAsync(Operator(SectionGroupSid, DomainUsersSid), "Interval", Ct);

        Assert.True(valid);
        Assert.False(h.Revocation.IsRevoked);
    }

    [Fact]
    public async Task RemovedSidThatNoGateConsults_StaysValid()
    {
        using var h = new Harness();
        h.Grant("MailboxPermissions", SectionGroupSid);
        h.DirectoryReturns(enabled: true, SectionGroupSid, DomainUsersSid);

        var valid = await h.Provider().ValidateAsync(
            Operator(SectionGroupSid, UnconsultedGroupSid, DomainUsersSid), "Interval", Ct);

        Assert.True(valid);
    }

    [Fact]
    public async Task DisabledAccount_InvalidatesTheCircuit()
    {
        using var h = new Harness();
        h.Grant("MailboxPermissions", SectionGroupSid);
        h.DirectoryReturns(enabled: false, SectionGroupSid, DomainUsersSid);

        var valid = await h.Provider().ValidateAsync(Operator(SectionGroupSid, DomainUsersSid), "Interval", Ct);

        Assert.False(valid);
        Assert.Equal(CircuitRevocationReason.AccountDisabled, h.Revocation.Reason);
    }

    [Fact]
    public async Task ThrowingResolver_InvalidatesTheCircuit()
    {
        using var h = new Harness();
        h.Grant("MailboxPermissions", SectionGroupSid);
        h.Directory.GetMembershipAsync(AnySid, AnyDomain, AnyToken)
            .ThrowsAsync(new DirectoryUnavailableException("no domain controller answered"));

        var valid = await h.Provider().ValidateAsync(Operator(SectionGroupSid), "Interval", Ct);

        Assert.False(valid);
        Assert.Equal(CircuitRevocationReason.LookupFailed, h.Revocation.Reason);
    }

    [Fact]
    public async Task ResolverThatThrowsBeforeReturningATask_InvalidatesTheCircuit()
    {
        using var h = new Harness();
        h.Grant("MailboxPermissions", SectionGroupSid);
        h.Directory.GetMembershipAsync(AnySid, AnyDomain, AnyToken)
            .Throws(new InvalidOperationException("the runspace could not be opened"));

        var valid = await h.Provider().ValidateAsync(Operator(SectionGroupSid), "Interval", Ct);

        Assert.False(valid);
        Assert.Equal(CircuitRevocationReason.LookupFailed, h.Revocation.Reason);
    }

    [Fact(Timeout = 20000)]
    public async Task ResolverThatNeverAnswers_InvalidatesWhenTheLookupTimesOut()
    {
        using var h = new Harness(lookupTimeout: TimeSpan.FromMilliseconds(250));
        h.Grant("MailboxPermissions", SectionGroupSid);
        var never = new TaskCompletionSource<OperatorDirectoryMembership>();
        h.Directory.GetMembershipAsync(AnySid, AnyDomain, AnyToken).Returns(never.Task);

        var valid = await h.Provider().ValidateAsync(Operator(SectionGroupSid), "Interval", Ct);

        Assert.False(valid);
        Assert.Equal(CircuitRevocationReason.LookupFailed, h.Revocation.Reason);
        var audit = Assert.Single(h.AuditEvents()).RootElement;
        Assert.Contains("did not answer", audit.GetProperty("error").GetString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task PrincipalWithoutAnAccountSid_InvalidatesWithoutTouchingTheDirectory()
    {
        using var h = new Harness();
        h.Grant("MailboxPermissions", SectionGroupSid);

        var valid = await h.Provider().ValidateAsync(
            Principal(primarySid: null, OperatorName, [SectionGroupSid]), "Interval", Ct);

        Assert.False(valid);
        Assert.Equal(CircuitRevocationReason.LookupFailed, h.Revocation.Reason);
        _ = h.Directory.DidNotReceive().GetMembershipAsync(AnySid, AnyDomain, AnyToken);
    }

    [Fact]
    public async Task OperatorHoldingNoConsultedGroup_IsNotLookedUp()
    {
        using var h = new Harness();
        h.Grant("MailboxPermissions", SectionGroupSid);

        var valid = await h.Provider().ValidateAsync(Operator(UnconsultedGroupSid, DomainUsersSid), "Interval", Ct);

        Assert.True(valid);
        _ = h.Directory.DidNotReceive().GetMembershipAsync(AnySid, AnyDomain, AnyToken);
    }

    [Fact]
    public async Task TheLookupIsKeyedByTheAccountSidAndRoutedByTheAccountsOwnDomain()
    {
        using var h = new Harness();
        h.Grant("MailboxPermissions", SectionGroupSid);
        h.DirectoryReturns(enabled: true, SectionGroupSid, DomainUsersSid);

        await h.Provider().ValidateAsync(Operator(SectionGroupSid), "Interval", Ct);

        _ = h.Directory.Received(1).GetMembershipAsync(OperatorSid, "CONTOSO", Arg.Any<CancellationToken>());
    }

    // ------------------------------------------------------------------ what is consulted

    [Fact]
    public async Task NameConfiguredAdminGroup_IsComparedByItsTranslatedSid()
    {
        using var h = new Harness(adminGroups: [NamedAdminGroup]);
        h.Directory.TranslateGroupName(NamedAdminGroup).Returns(NamedAdminGroupSid);
        h.DirectoryReturns(enabled: true, DomainUsersSid);

        var valid = await h.Provider().ValidateAsync(Operator(NamedAdminGroupSid, DomainUsersSid), "Interval", Ct);

        Assert.False(valid);
        var audit = Assert.Single(h.AuditEvents()).RootElement;
        Assert.Equal(new[] { NamedAdminGroupSid }, RemovedSids(audit));
    }

    [Fact]
    public async Task SidConfiguredAllowedGroup_IsConsultedWithoutTranslation()
    {
        using var h = new Harness(allowedGroups: [SectionGroupSid]);
        h.DirectoryReturns(enabled: true, DomainUsersSid);

        var valid = await h.Provider().ValidateAsync(Operator(SectionGroupSid), "Interval", Ct);

        Assert.False(valid);
        h.Directory.DidNotReceiveWithAnyArgs().TranslateGroupName(default!);
    }

    [Fact]
    public async Task UnmappedNameConfiguredGroup_IsSkipped()
    {
        using var h = new Harness(adminGroups: [NamedAdminGroup]);
        h.Directory.TranslateGroupName(NamedAdminGroup).Returns((string?)null);

        var valid = await h.Provider().ValidateAsync(Operator(NamedAdminGroupSid), "Interval", Ct);

        Assert.True(valid);
        _ = h.Directory.DidNotReceive().GetMembershipAsync(AnySid, AnyDomain, AnyToken);
    }

    [Fact]
    public async Task NameTranslationFailure_InvalidatesTheCircuit()
    {
        using var h = new Harness(adminGroups: [NamedAdminGroup]);
        h.Directory.TranslateGroupName(NamedAdminGroup)
            .Throws(new DirectoryUnavailableException("the trust could not be reached"));

        var valid = await h.Provider().ValidateAsync(Operator(NamedAdminGroupSid), "Interval", Ct);

        Assert.False(valid);
        Assert.Equal(CircuitRevocationReason.LookupFailed, h.Revocation.Reason);
    }

    [Fact]
    public async Task ModuleAdminGrant_IsConsulted()
    {
        using var h = new Harness();
        h.ModuleAdmins.SetModuleAdmins("Migration", [ModuleAdminGroupSid]);
        h.DirectoryReturns(enabled: true, DomainUsersSid);

        var valid = await h.Provider().ValidateAsync(Operator(ModuleAdminGroupSid), "Interval", Ct);

        Assert.False(valid);
        Assert.Equal(CircuitRevocationReason.MembershipChanged, h.Revocation.Reason);
    }

    [Fact]
    public async Task AServicerGrant_IsConsultedLikeAnyOther()
    {
        // The protected-principal servicer gate reads these as SIDs only (aud-a29f), so what it
        // honours is exactly what is compared here.
        using var h = new Harness();
        h.Grant(ProtectedPrincipalServicerService.SectionKeyFor("BlockedSenders"), SectionGroupSid);
        h.DirectoryReturns(enabled: true, DomainUsersSid);

        Assert.False(await h.Provider().ValidateAsync(Operator(SectionGroupSid, DomainUsersSid), "Interval", Ct));
        Assert.Equal(CircuitRevocationReason.MembershipChanged, h.Revocation.Reason);
    }

    [Fact]
    public void ARetiredAliasesStoredGroup_IsNoGrant()
    {
        // The rows stay stored for an older version sharing the database; no gate reads them, so they grant nothing.
        using var h = new Harness();
        h.Grant("MailboxPermissions", SectionGroupSid);
        h.Grant("MailboxPermissionsOnPrem", "S-1-5-21-900-900-900-1001");
        h.Grant("CalendarPermissionsOnPrem", "S-1-5-21-900-900-900-1002");

        var inventory = h.Inventory().Read();

        Assert.Equal(new[] { SectionGroupSid }, inventory.Grants.Select(grant => grant.Sid).Distinct(StringComparer.OrdinalIgnoreCase).ToArray());
        Assert.DoesNotContain(inventory.Grants, grant => grant.Source.EndsWith("PermissionsOnPrem", StringComparison.Ordinal));
    }

    [Fact]
    public void TheInventoryHoldsOnlyUsableDomainSids()
    {
        using var h = new Harness(adminGroups: ["S-1-5-32-544", NamedAdminGroup]);
        h.Grant("MailboxPermissions", SectionGroupSid, @"CONTOSO\NotMigrated", "S-1-1-0");
        h.Directory.TranslateGroupName(NamedAdminGroup).Returns("S-1-5-32-545");

        var consulted = h.Inventory().Read().Grants.Select(grant => grant.Sid).Distinct(StringComparer.OrdinalIgnoreCase);

        // A name nothing migrated, a well-known SID, and a name that translates to a BUILTIN
        // group are none of them a directory group this check can re-derive.
        Assert.Equal(new[] { SectionGroupSid }, consulted.ToArray());
        h.Directory.DidNotReceive().TranslateGroupName("S-1-5-32-544");

        // The two static ones can still grant through IsInRole, so they are reported, not dropped
        // (aud-a29e). The stored ones cannot grant at all: the gates read stored values as SIDs only.
        Assert.Equal(
            new[] { "S-1-5-32-544", "S-1-5-32-545" },
            h.Inventory().Read().Unrevalidatable
                .Where(grant => grant.Source == "Security:AdminGroups")
                .Select(grant => grant.Sid)
                .Order(StringComparer.Ordinal)
                .ToArray());
        Assert.Equal(2, h.Inventory().Read().Unrevalidatable.Count);
    }

    // ------------------------------------------------------------------ static groups that cannot be revalidated (aud-a29e)

    [Theory]
    [InlineData("Security:AdminGroups", "S-1-5-32-544", null)]
    [InlineData("Security:AdminGroups", @"BUILTIN\Administrators", "S-1-5-32-544")]
    [InlineData("Security:AllowedGroups", "Everyone", "S-1-1-0")]
    [InlineData("Security:AllowedGroups", "S-1-5-11", null)]
    [InlineData("Security:AdminGroups", DomainSid, null)]
    public void AStaticGroupThatCannotBeRevalidated_RefusesStartupNamingTheEntry(string key, string entry, string? translatesTo)
    {
        string[] list = [SectionGroupSid, entry];
        var ex = Assert.Throws<InvalidOperationException>(() => CircuitRevalidationSettings.EnsureStaticGroupsCanBeRevalidated(
            enabled: true,
            allowedGroups: key == "Security:AllowedGroups" ? list : [],
            adminGroups: key == "Security:AdminGroups" ? list : [],
            translateName: name => name == entry ? translatesTo : null));

        Assert.Contains($"{key} contains '{entry}'", ex.Message, StringComparison.Ordinal);
        Assert.Contains("Use a domain group instead", ex.Message, StringComparison.Ordinal);
        Assert.Contains("Authentication:RevalidationEnabled", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void DomainStaticGroups_PassStartupValidation()
    {
        var translations = new Dictionary<string, string?>
        {
            [NamedAdminGroup] = NamedAdminGroupSid,
            [@"CONTOSO\Helpdesk"] = DomainSid + "-5007",
            [@"CONTOSO\NoSuchGroup"] = null,
        };

        // Domain SIDs, names that translate to domain SIDs, a name that maps to nothing and a value
        // that is not a SID at all: the last two grant nothing, so they are not refused either.
        var warnings = CircuitRevalidationSettings.EnsureStaticGroupsCanBeRevalidated(
            enabled: true,
            allowedGroups: [SectionGroupSid, @"CONTOSO\Helpdesk", "  "],
            adminGroups: [NamedAdminGroup, @"CONTOSO\NoSuchGroup", "S-1-5-not-a-sid"],
            translateName: name => translations[name]);

        Assert.Empty(warnings);
    }

    [Fact]
    public void TheDisabledSwitch_SkipsStaticGroupValidation()
    {
        var translated = 0;

        var warnings = CircuitRevalidationSettings.EnsureStaticGroupsCanBeRevalidated(
            enabled: false,
            allowedGroups: ["Everyone"],
            adminGroups: [@"BUILTIN\Administrators", "S-1-5-32-544"],
            translateName: _ =>
            {
                translated++;
                return "S-1-5-32-544";
            });

        Assert.Empty(warnings);
        Assert.Equal(0, translated);
    }

    [Fact]
    public void AStaticNameThatCannotBeTranslatedAtStartup_IsReportedNotFatal()
    {
        var warnings = CircuitRevalidationSettings.EnsureStaticGroupsCanBeRevalidated(
            enabled: true,
            allowedGroups: [],
            adminGroups: [NamedAdminGroup],
            translateName: _ => throw new DirectoryUnavailableException("the trust could not be reached"));

        var warning = Assert.Single(warnings);
        Assert.Contains($"Security:AdminGroups contains '{NamedAdminGroup}'", warning, StringComparison.Ordinal);
        Assert.Contains("could not be translated", warning, StringComparison.Ordinal);
        Assert.Contains("fails closed", warning, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("S-1-5-32-544", null)]
    [InlineData(NamedAdminGroup, "S-1-5-32-544")]
    public async Task AStaticGroupThatCannotBeRevalidated_FailsClosedForATokenThatCarriesIt(string entry, string? translatesTo)
    {
        // What startup refuses, should it ever get past (a name that could not be translated then).
        using var h = new Harness(adminGroups: [entry]);
        if (translatesTo is not null)
            h.Directory.TranslateGroupName(entry).Returns(translatesTo);
        h.DirectoryReturns(enabled: true, DomainUsersSid);

        Assert.False(await h.Provider().ValidateAsync(Operator("S-1-5-32-544", DomainUsersSid), "Interval", Ct));

        Assert.Equal(CircuitRevocationReason.LookupFailed, h.Revocation.Reason);
        var error = Assert.Single(h.AuditEvents()).RootElement.GetProperty("error").GetString();
        Assert.Contains("Security:AdminGroups", error, StringComparison.Ordinal);
        Assert.DoesNotContain("App-Admins", error, StringComparison.Ordinal);
        _ = h.Directory.DidNotReceive().GetMembershipAsync(AnySid, AnyDomain, AnyToken);
    }

    [Fact]
    public async Task AStaticGroupThatCannotBeRevalidated_LeavesATokenWithoutItAlone()
    {
        using var h = new Harness(adminGroups: ["S-1-5-32-544"]);
        h.Grant("RiskyUsers", SectionGroupSid);
        h.DirectoryReturns(enabled: true, SectionGroupSid, DomainUsersSid);

        Assert.True(await h.Provider().ValidateAsync(Operator(SectionGroupSid, DomainUsersSid), "Interval", Ct));
        Assert.False(h.Revocation.IsRevoked);
    }

    // ------------------------------------------------------------------ the grants a circuit came through (aud-a29d)

    [Fact]
    public async Task AGrantRemovedFromTheStore_RevokesTheOpenCircuitWithoutADirectoryChange()
    {
        using var h = new Harness();
        h.Grant("RiskyUsers", SectionGroupSid);
        h.DirectoryReturns(enabled: true, SectionGroupSid, DomainUsersSid);
        using var provider = h.Provider();
        var user = Operator(SectionGroupSid, DomainUsersSid);
        Assert.True(await provider.ValidateAsync(user, "CircuitOpened", Ct));

        // The administrator takes the group out of the section; the directory has not changed.
        h.Grant("RiskyUsers");
        h.Directory.ClearReceivedCalls();

        Assert.False(await provider.ValidateAsync(user, "Interval", Ct));
        Assert.Equal(CircuitRevocationReason.GrantRemoved, h.Revocation.Reason);
        var audit = Assert.Single(h.AuditEvents()).RootElement;
        Assert.Equal("GrantRemoved", audit.GetProperty("reason").GetString());
        Assert.Equal("Interval", audit.GetProperty("trigger").GetString());
        Assert.Equal(new[] { SectionGroupSid }, RemovedSids(audit));
        _ = h.Directory.DidNotReceive().GetMembershipAsync(AnySid, AnyDomain, AnyToken);
    }

    [Fact]
    public async Task RemovingAGrantTheOperatorNeverHeld_DoesNotRevoke()
    {
        using var h = new Harness();
        h.Grant("RiskyUsers", SectionGroupSid);
        h.Grant("MessageTrace", OtherTeamSid);
        h.DirectoryReturns(enabled: true, SectionGroupSid, DomainUsersSid);
        using var provider = h.Provider();
        var user = Operator(SectionGroupSid, DomainUsersSid);
        Assert.True(await provider.ValidateAsync(user, "CircuitOpened", Ct));

        h.Grant("MessageTrace");

        Assert.True(await provider.ValidateAsync(user, "Interval", Ct));
        Assert.False(h.Revocation.IsRevoked);
    }

    [Fact]
    public async Task AGrantRemovedFromOneSection_RevokesWhileTheGroupStaysGrantedInAnother()
    {
        using var h = new Harness();
        h.Grant("RiskyUsers", SectionGroupSid);
        h.Grant("MessageTrace", SectionGroupSid);
        h.DirectoryReturns(enabled: true, SectionGroupSid, DomainUsersSid);
        using var provider = h.Provider();
        var user = Operator(SectionGroupSid, DomainUsersSid);
        Assert.True(await provider.ValidateAsync(user, "CircuitOpened", Ct));

        // The group still reaches Message Trace; the Risky Users grant the open page may be using is gone.
        h.Grant("RiskyUsers");

        Assert.False(await provider.ValidateAsync(user, "Interval", Ct));
        Assert.Equal(CircuitRevocationReason.GrantRemoved, h.Revocation.Reason);
    }

    [Fact]
    public async Task AGrantAddedWhileTheCircuitIsOpen_IsCapturedSoItsRemovalIsSeen()
    {
        using var h = new Harness();
        h.Grant("RiskyUsers", SectionGroupSid);
        h.DirectoryReturns(enabled: true, SectionGroupSid, LaterGrantedGroupSid, DomainUsersSid);
        using var provider = h.Provider();
        var user = Operator(SectionGroupSid, LaterGrantedGroupSid, DomainUsersSid);
        Assert.True(await provider.ValidateAsync(user, "CircuitOpened", Ct));

        h.Grant("MessageTrace", LaterGrantedGroupSid);
        Assert.True(await provider.ValidateAsync(user, "Interval", Ct));
        Assert.Contains(new AuthorizationGrant("SectionAccess:MessageTrace", LaterGrantedGroupSid), provider.CapturedGrants);

        h.Grant("MessageTrace");

        Assert.False(await provider.ValidateAsync(user, "Interval", Ct));
        Assert.Equal(CircuitRevocationReason.GrantRemoved, h.Revocation.Reason);
        Assert.Equal(new[] { LaterGrantedGroupSid }, RemovedSids(Assert.Single(h.AuditEvents()).RootElement));
    }

    [Fact]
    public async Task AModuleAdminGrantRemoved_RevokesTheOpenCircuit()
    {
        using var h = new Harness();
        h.ModuleAdmins.SetModuleAdmins("Migration", [ModuleAdminGroupSid]);
        h.DirectoryReturns(enabled: true, ModuleAdminGroupSid, DomainUsersSid);
        using var provider = h.Provider();
        var user = Operator(ModuleAdminGroupSid, DomainUsersSid);
        Assert.True(await provider.ValidateAsync(user, "CircuitOpened", Ct));

        h.ModuleAdmins.SetModuleAdmins("Migration", []);

        Assert.False(await provider.ValidateAsync(user, "Interval", Ct));
        Assert.Equal(CircuitRevocationReason.GrantRemoved, h.Revocation.Reason);
    }

    [Fact]
    public async Task TheCapturedGrantsNeverShrink_AndStayComparedWhenALaterTokenStopsCarryingTheGroup()
    {
        using var h = new Harness();
        h.Grant("RiskyUsers", SectionGroupSid);
        h.DirectoryReturns(enabled: true, SectionGroupSid, DomainUsersSid);
        using var provider = h.Provider();
        Assert.True(await provider.ValidateAsync(Operator(SectionGroupSid, DomainUsersSid), "CircuitOpened", Ct));
        var captured = new AuthorizationGrant("SectionAccess:RiskyUsers", SectionGroupSid);

        // A reconnect brings a token without the group. The grant the circuit came through is still
        // compared with the directory, which here still has the account in the group.
        var reconnected = Operator(DomainUsersSid);
        Assert.True(await provider.ValidateAsync(reconnected, "Interval", Ct));
        Assert.Contains(captured, provider.CapturedGrants);
        _ = h.Directory.Received(2).GetMembershipAsync(AnySid, AnyDomain, AnyToken);

        // Now the directory says the account left the group.
        h.DirectoryReturns(enabled: true, DomainUsersSid);

        Assert.False(await provider.ValidateAsync(reconnected, "Interval", Ct));
        Assert.Equal(CircuitRevocationReason.MembershipChanged, h.Revocation.Reason);
        Assert.Equal(new[] { SectionGroupSid }, RemovedSids(Assert.Single(h.AuditEvents()).RootElement));
    }

    [Fact]
    public async Task ConfiguringSectionAccessForTheFirstTime_RevokesTheCircuitsThatRodeTheAllowedGroupsFallback()
    {
        // Unconfigured, every section that is not fail-closed answers to Security:AllowedGroups.
        using var h = new Harness(allowedGroups: [SectionGroupSid]);
        h.DirectoryReturns(enabled: true, SectionGroupSid, DomainUsersSid);
        using var provider = h.Provider();
        var user = Operator(SectionGroupSid, DomainUsersSid);
        Assert.True(await provider.ValidateAsync(user, "CircuitOpened", Ct));
        Assert.Contains(new AuthorizationGrant("SectionAccess:*", SectionGroupSid), provider.CapturedGrants);

        h.Grant("RiskyUsers", OtherTeamSid);

        Assert.False(await provider.ValidateAsync(user, "Interval", Ct));
        Assert.Equal(CircuitRevocationReason.GrantRemoved, h.Revocation.Reason);
    }

    [Theory]
    [InlineData("section_access")]
    [InlineData("module_admins")]
    public async Task AGrantStoreThatCannotBeRead_IsALookupFailure(string table)
    {
        using var h = new Harness();
        h.Grant("RiskyUsers", SectionGroupSid);
        h.DirectoryReturns(enabled: true, SectionGroupSid, DomainUsersSid);
        var user = Operator(SectionGroupSid, DomainUsersSid);

        h.DropTable(table);

        // Even a circuit with nothing captured yet: an unreadable store is not "nothing granted".
        Assert.False(await h.Provider().ValidateAsync(user, "CircuitOpened", Ct));
        Assert.Equal(CircuitRevocationReason.LookupFailed, h.Revocation.Reason);
        Assert.Contains("could not be read", Assert.Single(h.AuditEvents()).RootElement.GetProperty("error").GetString(), StringComparison.Ordinal);
    }

    // ------------------------------------------------------------------ the audit line

    [Theory]
    [InlineData(CircuitRevocationReason.MembershipChanged)]
    [InlineData(CircuitRevocationReason.AccountDisabled)]
    [InlineData(CircuitRevocationReason.LookupFailed)]
    public async Task Invalidation_WritesOneAuditLineWithItsReason(CircuitRevocationReason reason)
    {
        using var h = new Harness();
        h.Grant("MailboxPermissions", SectionGroupSid);
        switch (reason)
        {
            case CircuitRevocationReason.MembershipChanged:
                h.DirectoryReturns(enabled: true, DomainUsersSid);
                break;
            case CircuitRevocationReason.AccountDisabled:
                h.DirectoryReturns(enabled: false, SectionGroupSid, DomainUsersSid);
                break;
            default:
                h.Directory.GetMembershipAsync(AnySid, AnyDomain, AnyToken)
                    .ThrowsAsync(new DirectoryUnavailableException("no domain controller answered"));
                break;
        }

        var provider = h.Provider();
        Assert.False(await provider.ValidateAsync(Operator(SectionGroupSid), "Interval", Ct));
        Assert.False(await provider.ValidateAsync(Operator(SectionGroupSid), "Interval", Ct));

        // One line per circuit, however many checks find it invalid afterwards.
        var audit = Assert.Single(h.AuditEvents()).RootElement;
        Assert.Equal("SessionRevalidation", audit.GetProperty("action").GetString());
        Assert.Equal("Authentication", audit.GetProperty("category").GetString());
        Assert.Equal("Failed", audit.GetProperty("result").GetString());
        Assert.Equal("operator", audit.GetProperty("user").GetString());
        Assert.Equal(OperatorName, audit.GetProperty("target").GetString());
        Assert.Equal("192.0.2.10", audit.GetProperty("ip").GetString());
        Assert.Equal(reason.ToString(), audit.GetProperty("reason").GetString());
        Assert.Equal("Interval", audit.GetProperty("trigger").GetString());
        Assert.False(string.IsNullOrWhiteSpace(audit.GetProperty("error").GetString()));

        if (reason == CircuitRevocationReason.MembershipChanged)
        {
            Assert.Equal(new[] { SectionGroupSid }, RemovedSids(audit));
        }
        else
        {
            Assert.False(audit.TryGetProperty("removedGroupSids", out _));
        }
    }

    [Fact]
    public async Task AnAuditFailure_DoesNotStopTheRevocation()
    {
        using var h = new Harness();
        h.Grant("MailboxPermissions", SectionGroupSid);
        h.DirectoryReturns(enabled: true, DomainUsersSid);

        // An audit service with no sink throws from inside LogModuleAction.
        var provider = new MembershipRevalidatingAuthenticationStateProvider(
            NullLoggerFactory.Instance, h.Revalidator(), h.Revocation, h.Options,
            new AuditService(null!, null!), h.ClientInfo, h.AccessCheck, h.Notice);

        Assert.False(await provider.ValidateAsync(Operator(SectionGroupSid), "Interval", Ct));
        Assert.True(h.Revocation.IsRevoked);
    }

    [Fact]
    public void ARevocationIsRecordedOnceAndKeepsItsFirstReason()
    {
        // The open check and the interval loop can both find a circuit invalid; only the first
        // may audit, and the reason the operator is shown must not change under them.
        var revocation = new CircuitRevocation();

        Assert.True(revocation.TryRevoke(CircuitRevocationReason.AccountDisabled));
        Assert.False(revocation.TryRevoke(CircuitRevocationReason.LookupFailed));
        Assert.Equal(CircuitRevocationReason.AccountDisabled, revocation.Reason);
    }

    [Fact]
    public async Task ARevokedCircuit_IsNotLookedUpAgain()
    {
        using var h = new Harness();
        h.Grant("MailboxPermissions", SectionGroupSid);
        h.DirectoryReturns(enabled: true, DomainUsersSid);
        var provider = h.Provider();

        Assert.False(await provider.ValidateAsync(Operator(SectionGroupSid), "Interval", Ct));
        h.Directory.ClearReceivedCalls();
        h.DirectoryReturns(enabled: true, SectionGroupSid, DomainUsersSid);

        Assert.False(await provider.ValidateAsync(Operator(SectionGroupSid), "Interval", Ct));
        _ = h.Directory.DidNotReceive().GetMembershipAsync(AnySid, AnyDomain, AnyToken);
    }

    // ------------------------------------------------------------------ the circuit

    [Fact(Timeout = 20000)]
    public async Task TheFrameworkLoop_SignsTheCircuitOutWhenRevalidationFails()
    {
        using var h = new Harness(interval: TimeSpan.FromMilliseconds(50));
        h.Grant("MailboxPermissions", SectionGroupSid);
        h.DirectoryReturns(enabled: true, DomainUsersSid);
        using var provider = h.Provider();

        var signedOut = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        provider.AuthenticationStateChanged += async task =>
        {
            if ((await task).User.Identity?.IsAuthenticated != true)
                signedOut.TrySetResult();
        };

        ((IHostEnvironmentAuthenticationStateProvider)provider).SetAuthenticationState(
            Task.FromResult(new AuthenticationState(Operator(SectionGroupSid))));

        await signedOut.Task.WaitAsync(TimeSpan.FromSeconds(15), Ct);

        Assert.True(h.Revocation.IsRevoked);
        Assert.False((await provider.GetAuthenticationStateAsync()).User.Identity?.IsAuthenticated);
        var audit = Assert.Single(h.AuditEvents()).RootElement;
        Assert.Equal("Interval", audit.GetProperty("trigger").GetString());
    }

    [Fact]
    public async Task ARevokedCircuit_IsNeverGivenAnAuthenticatedPrincipalAgain()
    {
        using var h = new Harness();
        h.Grant("MailboxPermissions", SectionGroupSid);
        h.DirectoryReturns(enabled: true, DomainUsersSid);
        using var provider = h.Provider();
        var host = (IHostEnvironmentAuthenticationStateProvider)provider;

        Assert.False(await provider.ValidateAsync(Operator(SectionGroupSid), "Interval", Ct));

        // What a SignalR reconnect does: ComponentHub.ConnectCircuit -> SetCircuitUser hands the
        // circuit the new connection's principal, which under Kerberos is the stale one.
        host.SetAuthenticationState(Task.FromResult(new AuthenticationState(Operator(SectionGroupSid))));

        Assert.False((await provider.GetAuthenticationStateAsync()).User.Identity?.IsAuthenticated);
    }

    [Fact]
    public async Task AnUnrevokedCircuit_TakesTheHostPrincipal()
    {
        using var h = new Harness();
        using var provider = h.Provider();
        var principal = Operator(SectionGroupSid);

        ((IHostEnvironmentAuthenticationStateProvider)provider).SetAuthenticationState(
            Task.FromResult(new AuthenticationState(principal)));

        Assert.Same(principal, (await provider.GetAuthenticationStateAsync()).User);
    }

    [Fact]
    public async Task TheCircuitOpenCheck_RevokesAndSignsOut()
    {
        using var h = new Harness();
        h.Grant("MailboxPermissions", SectionGroupSid);
        h.DirectoryReturns(enabled: true, DomainUsersSid);
        using var provider = h.Provider();
        ((IHostEnvironmentAuthenticationStateProvider)provider).SetAuthenticationState(
            Task.FromResult(new AuthenticationState(Operator(SectionGroupSid))));

        await provider.CheckAtCircuitOpenAsync();

        Assert.Equal(CircuitRevocationReason.MembershipChanged, h.Revocation.Reason);
        Assert.False((await provider.GetAuthenticationStateAsync()).User.Identity?.IsAuthenticated);
        var audit = Assert.Single(h.AuditEvents()).RootElement;
        Assert.Equal("CircuitOpened", audit.GetProperty("trigger").GetString());
    }

    [Fact]
    public async Task TheCircuitOpenCheck_LeavesAValidSessionAlone()
    {
        using var h = new Harness();
        h.Grant("MailboxPermissions", SectionGroupSid);
        h.DirectoryReturns(enabled: true, SectionGroupSid, DomainUsersSid);
        using var provider = h.Provider();
        var principal = Operator(SectionGroupSid);
        ((IHostEnvironmentAuthenticationStateProvider)provider).SetAuthenticationState(
            Task.FromResult(new AuthenticationState(principal)));

        await provider.CheckAtCircuitOpenAsync();

        Assert.False(h.Revocation.IsRevoked);
        Assert.Same(principal, (await provider.GetAuthenticationStateAsync()).User);
    }

    [Fact]
    public async Task TheCircuitOpenCheck_SkipsAnUnauthenticatedCircuit()
    {
        using var h = new Harness();
        h.Grant("MailboxPermissions", SectionGroupSid);
        using var provider = h.Provider();
        ((IHostEnvironmentAuthenticationStateProvider)provider).SetAuthenticationState(
            Task.FromResult(new AuthenticationState(new ClaimsPrincipal(new ClaimsIdentity()))));

        await provider.CheckAtCircuitOpenAsync();

        Assert.False(h.Revocation.IsRevoked);
        _ = h.Directory.DidNotReceive().GetMembershipAsync(AnySid, AnyDomain, AnyToken);
    }

    [Fact]
    public async Task TheCircuitOpenCheck_FailsClosedWhenThereIsNoStateToCheck()
    {
        using var h = new Harness();
        using var provider = h.Provider();

        // ServerAuthenticationStateProvider throws when asked before any state was set.
        await provider.CheckAtCircuitOpenAsync();

        Assert.Equal(CircuitRevocationReason.LookupFailed, h.Revocation.Reason);
        Assert.False((await provider.GetAuthenticationStateAsync()).User.Identity?.IsAuthenticated);
        Assert.Equal("Unknown", Assert.Single(h.AuditEvents()).RootElement.GetProperty("target").GetString());
    }

    [Fact]
    public async Task TheCircuitOpenCheck_StopsQuietlyOnceTheCircuitIsGone()
    {
        using var h = new Harness();
        h.Grant("MailboxPermissions", SectionGroupSid);
        h.DirectoryReturns(enabled: true, DomainUsersSid);
        var provider = h.Provider();
        ((IHostEnvironmentAuthenticationStateProvider)provider).SetAuthenticationState(
            Task.FromResult(new AuthenticationState(Operator(SectionGroupSid))));

        ((IDisposable)provider).Dispose();
        await provider.CheckAtCircuitOpenAsync();

        // A closed circuit has no session left to end, and no operator to audit against.
        Assert.False(h.Revocation.IsRevoked);
        Assert.Empty(h.AuditEvents());
    }

    [Fact]
    public async Task AnUnexpectedFailureInsideTheCheck_IsALookupFailure()
    {
        using var h = new Harness();

        var valid = await h.Provider().ValidateAsync(null!, "Interval", Ct);

        Assert.False(valid);
        Assert.Equal(CircuitRevocationReason.LookupFailed, h.Revocation.Reason);
    }

    [Fact]
    public async Task ADirectoryWithNoAnswer_IsALookupFailure()
    {
        using var h = new Harness();
        h.Grant("MailboxPermissions", SectionGroupSid);
        h.Directory.GetMembershipAsync(AnySid, AnyDomain, AnyToken).Returns(Task.FromResult<OperatorDirectoryMembership>(null!));

        var valid = await h.Provider().ValidateAsync(Operator(SectionGroupSid), "Interval", Ct);

        Assert.False(valid);
        Assert.Equal(CircuitRevocationReason.LookupFailed, h.Revocation.Reason);
    }

    [Fact]
    public async Task TheGate_LeavesOpenAloneWithoutTheRevalidatingProvider()
    {
        using var h = new Harness();
        var gate = h.Gate(Substitute.For<AuthenticationStateProvider>());

        await gate.OnCircuitOpenedAsync(null!, Ct);

        Assert.True(gate.OpenCheck.IsCompletedSuccessfully);
        Assert.False(h.Revocation.IsRevoked);
    }

    [Fact]
    public async Task TheGate_PassesActivityThroughWhileTheCircuitIsValid()
    {
        using var h = new Harness();
        h.Grant("MailboxPermissions", SectionGroupSid);
        using var provider = h.Provider();
        SignIn(provider, Operator(UnconsultedGroupSid, DomainUsersSid));
        var gate = h.Gate(provider);
        await gate.OnCircuitOpenedAsync(null!, Ct);

        var ran = 0;
        var handler = gate.CreateInboundActivityHandler(_ =>
        {
            ran++;
            return Task.CompletedTask;
        });
        await handler(null!);
        await handler(null!);

        Assert.Equal(2, ran);
        Assert.False(h.Revocation.IsRevoked);
    }

    [Fact]
    public async Task TheGate_DropsEveryInboundActivityOnceRevoked()
    {
        using var h = new Harness();
        using var provider = h.Provider();
        var gate = h.Gate(provider);
        h.Revocation.TryRevoke(CircuitRevocationReason.MembershipChanged);

        var ran = 0;
        var handler = gate.CreateInboundActivityHandler(_ =>
        {
            ran++;
            return Task.CompletedTask;
        });

        await handler(null!);
        await handler(null!);

        Assert.Equal(0, ran);
    }

    [Fact]
    public async Task TheGate_StartsTheCircuitOpenCheck()
    {
        using var h = new Harness();
        h.Grant("MailboxPermissions", SectionGroupSid);
        h.DirectoryReturns(enabled: true, DomainUsersSid);
        using var provider = h.Provider();
        ((IHostEnvironmentAuthenticationStateProvider)provider).SetAuthenticationState(
            Task.FromResult(new AuthenticationState(Operator(SectionGroupSid))));
        var gate = h.Gate(provider);

        // A circuit whose access the open check did not confirm is not initialized (aud-a29c).
        await Assert.ThrowsAsync<InvalidOperationException>(() => gate.OnCircuitOpenedAsync(null!, Ct));
        Assert.False(await gate.OpenCheck.WaitAsync(TimeSpan.FromSeconds(15), Ct));

        Assert.Equal(CircuitRevocationReason.MembershipChanged, h.Revocation.Reason);
    }

    [Fact]
    public void TheGate_RunsAfterTheHandlersThatCaptureCircuitContext()
    {
        using var h = new Harness();
        using var provider = h.Provider();
        var gate = h.Gate(provider);
        var clientInfo = new ClientInfoCircuitHandler(
            h.ClientInfo, Substitute.For<Microsoft.AspNetCore.Http.IHttpContextAccessor>(),
            NullLogger<ClientInfoCircuitHandler>.Instance);

        // The open check audits with the circuit's IP, which ClientInfoCircuitHandler captures in
        // its own OnCircuitOpenedAsync. Handlers run in ascending Order.
        Assert.True(gate.Order > clientInfo.Order);
        Assert.True(gate.Order > new UsageSessionCircuitHandler(new UsageSession()).Order);
    }

    // ------------------------------------------------------------------ the pending circuit (aud-a29c)

    [Fact(Timeout = 20000)]
    public async Task ActivityBeforeTheOpenCheckCompletes_IsHeldThenPassedWhenAccessIsConfirmed()
    {
        using var h = new Harness();
        h.Grant("MailboxPermissions", SectionGroupSid);
        var (asked, answer) = h.DirectoryAnswersLater();
        using var provider = h.Provider();
        SignIn(provider, Operator(SectionGroupSid, DomainUsersSid));
        var gate = h.Gate(provider);

        var opened = gate.OnCircuitOpenedAsync(null!, Ct);
        var ran = 0;
        var activity = gate.CreateInboundActivityHandler(_ =>
        {
            ran++;
            return Task.CompletedTask;
        })(null!);
        await asked.Task.WaitAsync(TimeSpan.FromSeconds(15), Ct);

        // The directory has not answered: the circuit's initialization and the activity both wait.
        Assert.False(opened.IsCompleted);
        Assert.False(activity.IsCompleted);
        Assert.Equal(0, ran);

        answer.SetResult(Membership(enabled: true, SectionGroupSid, DomainUsersSid));
        await opened.WaitAsync(TimeSpan.FromSeconds(15), Ct);
        await activity.WaitAsync(TimeSpan.FromSeconds(15), Ct);

        Assert.Equal(1, ran);
        Assert.False(h.Revocation.IsRevoked);
        Assert.Empty(h.AuditEvents());
    }

    [Fact(Timeout = 20000)]
    public async Task ActivityBeforeTheOpenCheckCompletes_IsDroppedWhenTheCheckRevokes()
    {
        using var h = new Harness();
        h.Grant("MailboxPermissions", SectionGroupSid);
        var (asked, answer) = h.DirectoryAnswersLater();
        using var provider = h.Provider();
        SignIn(provider, Operator(SectionGroupSid, DomainUsersSid));
        var gate = h.Gate(provider);

        var opened = gate.OnCircuitOpenedAsync(null!, Ct);
        var ran = 0;
        var activity = gate.CreateInboundActivityHandler(_ =>
        {
            ran++;
            return Task.CompletedTask;
        })(null!);
        await asked.Task.WaitAsync(TimeSpan.FromSeconds(15), Ct);
        Assert.False(activity.IsCompleted);

        answer.SetResult(Membership(enabled: true, DomainUsersSid));

        await Assert.ThrowsAsync<InvalidOperationException>(() => opened.WaitAsync(TimeSpan.FromSeconds(15), Ct));
        await activity.WaitAsync(TimeSpan.FromSeconds(15), Ct);
        Assert.Equal(0, ran);
        Assert.Equal(CircuitRevocationReason.MembershipChanged, h.Revocation.Reason);
        Assert.Equal("CircuitOpened", Assert.Single(h.AuditEvents()).RootElement.GetProperty("trigger").GetString());
    }

    [Fact(Timeout = 20000)]
    public async Task ActivityThatReachesTheGateBeforeTheCircuitOpens_StartsTheCheckAndIsHeld()
    {
        using var h = new Harness();
        h.Grant("MailboxPermissions", SectionGroupSid);
        var (asked, answer) = h.DirectoryAnswersLater();
        using var provider = h.Provider();
        SignIn(provider, Operator(SectionGroupSid, DomainUsersSid));
        var gate = h.Gate(provider);

        // The framework rebuilds the inbound pipeline before it calls OnCircuitOpenedAsync, so an
        // activity can get here first.
        var ran = 0;
        var activity = gate.CreateInboundActivityHandler(_ =>
        {
            ran++;
            return Task.CompletedTask;
        })(null!);
        await asked.Task.WaitAsync(TimeSpan.FromSeconds(15), Ct);
        var opened = gate.OnCircuitOpenedAsync(null!, Ct);

        Assert.False(activity.IsCompleted);
        Assert.False(opened.IsCompleted);
        Assert.Equal(0, ran);

        answer.SetResult(Membership(enabled: true, SectionGroupSid, DomainUsersSid));
        await activity.WaitAsync(TimeSpan.FromSeconds(15), Ct);
        await opened.WaitAsync(TimeSpan.FromSeconds(15), Ct);

        Assert.Equal(1, ran);
        _ = h.Directory.Received(1).GetMembershipAsync(AnySid, AnyDomain, AnyToken);
    }

    [Fact(Timeout = 20000)]
    public async Task AnOpenCheckThatTimesOut_RevokesAndDropsTheHeldActivity()
    {
        using var h = new Harness(lookupTimeout: TimeSpan.FromSeconds(1));
        h.Grant("MailboxPermissions", SectionGroupSid);
        h.Directory.GetMembershipAsync(AnySid, AnyDomain, AnyToken)
            .Returns(new TaskCompletionSource<OperatorDirectoryMembership>().Task);
        using var provider = h.Provider();
        SignIn(provider, Operator(SectionGroupSid));
        var gate = h.Gate(provider);

        var ran = 0;
        var activity = gate.CreateInboundActivityHandler(_ =>
        {
            ran++;
            return Task.CompletedTask;
        })(null!);
        await activity.WaitAsync(TimeSpan.FromSeconds(15), Ct);
        // kd-82. The activity can be dropped before the check's audit line is written. The check revokes the circuit
        // and then writes its line (Revoke: TryRevoke, then WriteAuditLine - revocation before audit, aud-a29b), and on a
        // starved pool the gate's backstop can time the hold out in between: it finds the circuit revoked, writes nothing -
        // the line is the check's - and drops the activity. So the line is read once the check itself has returned, which
        // is after its Revoke has.
        Assert.False(await gate.OpenCheck.WaitAsync(TimeSpan.FromSeconds(15), Ct));

        Assert.Equal(0, ran);
        Assert.Equal(CircuitRevocationReason.LookupFailed, h.Revocation.Reason);
        Assert.Contains("did not answer", Assert.Single(h.AuditEvents()).RootElement.GetProperty("error").GetString(), StringComparison.Ordinal);
        await Assert.ThrowsAsync<InvalidOperationException>(() => gate.OnCircuitOpenedAsync(null!, Ct));
    }

    [Fact(Timeout = 20000)]
    public async Task AnOpenCheckThatNeverFinishes_IsRevokedWhenTheHoldRunsOut()
    {
        using var h = new Harness(lookupTimeout: TimeSpan.FromMilliseconds(200));
        using var provider = h.Provider();

        // A state that never resolves keeps the open check from ever reaching a verdict.
        ((IHostEnvironmentAuthenticationStateProvider)provider).SetAuthenticationState(
            new TaskCompletionSource<AuthenticationState>().Task);
        var gate = h.Gate(provider);

        var ran = 0;
        var activity = gate.CreateInboundActivityHandler(_ =>
        {
            ran++;
            return Task.CompletedTask;
        })(null!);
        await activity.WaitAsync(TimeSpan.FromSeconds(15), Ct);

        Assert.Equal(0, ran);
        Assert.Equal(CircuitRevocationReason.PendingCheckTimedOut, h.Revocation.Reason);
        var audit = Assert.Single(h.AuditEvents()).RootElement;
        Assert.Equal("PendingCheckTimedOut", audit.GetProperty("reason").GetString());
        Assert.Equal("CircuitOpened", audit.GetProperty("trigger").GetString());
        Assert.Equal("Unknown", audit.GetProperty("target").GetString());
        Assert.False((await provider.GetAuthenticationStateAsync()).User.Identity?.IsAuthenticated);
        await Assert.ThrowsAsync<InvalidOperationException>(() => gate.OnCircuitOpenedAsync(null!, Ct));
    }

    [Fact(Timeout = 20000)]
    public async Task ACircuitThatClosesBeforeItsOpenCheckCompletes_RunsNothingItHeld()
    {
        using var h = new Harness();
        h.Grant("MailboxPermissions", SectionGroupSid);
        var (asked, _) = h.DirectoryAnswersLater();
        var provider = h.Provider();
        SignIn(provider, Operator(SectionGroupSid));
        var gate = h.Gate(provider);

        var ran = 0;
        var activity = gate.CreateInboundActivityHandler(_ =>
        {
            ran++;
            return Task.CompletedTask;
        })(null!);
        await asked.Task.WaitAsync(TimeSpan.FromSeconds(15), Ct);
        ((IDisposable)provider).Dispose();
        await activity.WaitAsync(TimeSpan.FromSeconds(15), Ct);

        // Nothing to end and no one to audit, but nothing held runs either.
        Assert.Equal(0, ran);
        Assert.False(h.Revocation.IsRevoked);
        Assert.Empty(h.AuditEvents());
    }

    [Fact(Timeout = 20000)]
    public async Task TheGate_HoldsNothingWhenRevalidationIsSwitchedOff()
    {
        using var h = new Harness(lookupTimeout: TimeSpan.FromMilliseconds(200), enabled: false);
        using var provider = h.Provider();

        // Were the open check run at all, this state would hold it until the backstop revoked.
        ((IHostEnvironmentAuthenticationStateProvider)provider).SetAuthenticationState(
            new TaskCompletionSource<AuthenticationState>().Task);
        var gate = h.Gate(provider);

        var ran = 0;
        var activity = gate.CreateInboundActivityHandler(_ =>
        {
            ran++;
            return Task.CompletedTask;
        })(null!);
        await activity.WaitAsync(TimeSpan.FromSeconds(15), Ct);
        await gate.OnCircuitOpenedAsync(null!, Ct);

        Assert.Equal(1, ran);
        Assert.False(h.Revocation.IsRevoked);
        Assert.Empty(h.AuditEvents());
    }

    [Fact]
    public void TheTracedCircuitPipelineIsTheOneRunning()
    {
        // aud-a29c's safety argument quotes the framework's circuit start-up order (handlers'
        // OnCircuitOpenedAsync awaited before the root components are added, and those added inside
        // the inbound-activity pipeline). It was traced against ASP.NET Core 10; a new major version
        // must be traced again before this holds.
        Assert.True(
            typeof(CircuitHandler).Assembly.GetName().Version?.Major == 10,
            "Microsoft.AspNetCore.Components.Server is no longer version 10: re-trace the circuit "
            + "pipeline order recorded in .agents/review/findings/aud-a29c.md before trusting the gate.");
    }

    // ------------------------------------------------------------------ what the browser sends on an opened tab

    private static readonly AsyncLocal<string?> ActivityLabel = new();

    // A tab opened as the app opens one: the open check reads the directory, and its answer is shared with the access check.
    private static async Task<(CircuitRevocationGate Gate, MembershipRevalidatingAuthenticationStateProvider Provider)> OpenedTabAsync(
        Harness h, ClaimsPrincipal user)
    {
        var provider = h.Provider(shareAnswers: true);
        SignIn(provider, user);
        var gate = h.Gate(provider);
        await gate.OnCircuitOpenedAsync(null!, Ct);
        return (gate, provider);
    }

    // The gate's handler, recording each activity it runs by the label its caller set.
    private static Func<CircuitInboundActivityContext, Task> Recording(
        CircuitRevocationGate gate, System.Collections.Concurrent.ConcurrentQueue<string> ran, Action? whileRunning = null) =>
        gate.CreateInboundActivityHandler(_ =>
        {
            ran.Enqueue(ActivityLabel.Value ?? "?");
            whileRunning?.Invoke();
            return Task.CompletedTask;
        });

    private static Task Send(Func<CircuitInboundActivityContext, Task> handler, string label)
    {
        ActivityLabel.Value = label;
        try
        {
            return handler(null!);
        }
        finally
        {
            ActivityLabel.Value = null;
        }
    }

    private static int DirectoryCalls(Harness h) =>
        h.Directory.ReceivedCalls().Count(call => call.GetMethodInfo().Name == nameof(IOperatorMembershipDirectory.GetMembershipAsync));

    private static Task<OperatorDirectoryMembership> DirectoryDown() =>
        Task.FromException<OperatorDirectoryMembership>(new InvalidOperationException("The controller did not answer (stand-in)."));

    [Fact(Timeout = 20000)]
    public async Task AFreshTab_PassesAnActivitySynchronouslyWithNoCheckAndNoAllocation()
    {
        using var h = new Harness();
        h.Grant("MailboxPermissions", SectionGroupSid);
        h.DirectoryReturns(enabled: true, SectionGroupSid, DomainUsersSid);
        var (gate, _) = await OpenedTabAsync(h, Operator(SectionGroupSid, DomainUsersSid));

        var sentinel = Task.FromResult(0);
        var handler = gate.CreateInboundActivityHandler(_ => sentinel);

        // The first activity after the tab opened is checked once, on the answer the open check recorded.
        await handler(null!).WaitAsync(TimeSpan.FromSeconds(15), Ct);
        Assert.Equal(1, gate.ChecksStarted);
        var calls = DirectoryCalls(h);

        for (var i = 0; i < 10; i++)
            _ = handler(null!);

        // The very task the activity returned: run in the caller's own call, nothing awaited in between.
        var other = 0;
        var before = GC.GetAllocatedBytesForCurrentThread();
        for (var i = 0; i < 100; i++)
        {
            if (!ReferenceEquals(sentinel, handler(null!)))
                other++;
        }

        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        Assert.Equal(0, other);
        Assert.Equal(0, allocated);
        Assert.Equal(1, gate.ChecksStarted);

        // The one check is the one Information line the dev gate counts; the fresh activities wrote none.
        Assert.Single(h.GateLog.Entries, entry =>
            entry.Level == LogLevel.Information && entry.Message.StartsWith("Access check started", StringComparison.Ordinal));
        Assert.Equal(calls, DirectoryCalls(h));
    }

    [Fact(Timeout = 20000)]
    public async Task ATabThatIsNotFresh_HoldsTheActivityUntilItsCheckConfirms_ThenRunsIt()
    {
        using var h = new Harness();
        h.Grant("MailboxPermissions", SectionGroupSid);
        h.DirectoryReturns(enabled: true, SectionGroupSid, DomainUsersSid);
        var (gate, _) = await OpenedTabAsync(h, Operator(SectionGroupSid, DomainUsersSid));
        var ran = new System.Collections.Concurrent.ConcurrentQueue<string>();
        var handler = Recording(gate, ran);
        await Send(handler, "first").WaitAsync(TimeSpan.FromSeconds(15), Ct);

        // The answer ages out: the next activity waits for a lookup.
        h.Clock.Advance(h.Options.Interval);
        var (asked, answer) = h.DirectoryAnswersLater();
        var held = Send(handler, "held");
        await asked.Task.WaitAsync(TimeSpan.FromSeconds(15), Ct);

        Assert.False(held.IsCompleted);
        Assert.Equal(["first"], ran.ToArray());

        answer.SetResult(Membership(enabled: true, SectionGroupSid, DomainUsersSid));
        await held.WaitAsync(TimeSpan.FromSeconds(15), Ct);

        Assert.Equal(["first", "held"], ran.ToArray());
        Assert.Equal(2, gate.ChecksStarted);
        Assert.False(h.Revocation.IsRevoked);
        Assert.False(h.Notice.IsRaised);
        Assert.Empty(h.AuditEvents());
    }

    [Fact(Timeout = 20000)]
    public async Task NoActivityPassesATabThatIsNotFresh_WithoutACheck()
    {
        using var h = new Harness();
        h.Grant("MailboxPermissions", SectionGroupSid);
        h.DirectoryReturns(enabled: true, SectionGroupSid);
        var (gate, provider) = await OpenedTabAsync(h, Operator(SectionGroupSid));
        var ran = new System.Collections.Concurrent.ConcurrentQueue<string>();
        var handler = Recording(gate, ran);
        await Send(handler, "first").WaitAsync(TimeSpan.FromSeconds(15), Ct);
        Assert.True(provider.IsFreshForActivity());

        // One tick short of the interval the answer is still usable; at the interval it is not, and every activity from
        // then on starts or joins a check before it runs.
        h.Clock.Advance(h.Options.Interval - TimeSpan.FromTicks(1));
        Assert.True(provider.IsFreshForActivity());
        h.Clock.Advance(TimeSpan.FromTicks(1));
        Assert.False(provider.IsFreshForActivity());

        var (asked, answer) = h.DirectoryAnswersLater();
        var a = Send(handler, "a");
        var b = Send(handler, "b");
        await asked.Task.WaitAsync(TimeSpan.FromSeconds(15), Ct);

        Assert.False(a.IsCompleted);
        Assert.False(b.IsCompleted);
        Assert.Equal(["first"], ran.ToArray());
        Assert.Equal(2, gate.ChecksStarted);

        answer.SetResult(Membership(enabled: true, SectionGroupSid));
        await Task.WhenAll(a, b).WaitAsync(TimeSpan.FromSeconds(15), Ct);
        Assert.Equal(["first", "a", "b"], ran.ToArray());
    }

    [Fact(Timeout = 20000)]
    public async Task ARefusedCheck_DropsTheActivity_RevokesAndAuditsOnceWithTriggerActivity()
    {
        using var h = new Harness();
        h.Grant("MailboxPermissions", SectionGroupSid);
        h.DirectoryReturns(enabled: true, SectionGroupSid, DomainUsersSid);
        var (gate, provider) = await OpenedTabAsync(h, Operator(SectionGroupSid, DomainUsersSid));
        var ran = new System.Collections.Concurrent.ConcurrentQueue<string>();
        var handler = Recording(gate, ran);

        h.Clock.Advance(h.Options.Interval);
        h.DirectoryReturns(enabled: true, DomainUsersSid);
        await Send(handler, "refused").WaitAsync(TimeSpan.FromSeconds(15), Ct);
        await Send(handler, "after").WaitAsync(TimeSpan.FromSeconds(15), Ct);

        Assert.Empty(ran);
        Assert.Equal(CircuitRevocationReason.MembershipChanged, h.Revocation.Reason);
        Assert.False((await provider.GetAuthenticationStateAsync()).User.Identity?.IsAuthenticated);
        var audit = Assert.Single(h.AuditEvents()).RootElement;
        Assert.Equal("MembershipChanged", audit.GetProperty("reason").GetString());
        Assert.Equal("Activity", audit.GetProperty("trigger").GetString());
        Assert.Equal([SectionGroupSid], RemovedSids(audit));
        Assert.False(h.Notice.IsRaised);
    }

    [Fact(Timeout = 20000)]
    public async Task AnUnverifiedCheck_DropsEverythingThatWaited_EndsNothing_RaisesTheNoticeAndAuditsOnce()
    {
        using var h = new Harness();
        h.Grant("MailboxPermissions", SectionGroupSid);
        h.DirectoryReturns(enabled: true, SectionGroupSid, DomainUsersSid);
        var user = Operator(SectionGroupSid, DomainUsersSid);
        var (gate, provider) = await OpenedTabAsync(h, user);
        var ran = new System.Collections.Concurrent.ConcurrentQueue<string>();
        var handler = Recording(gate, ran);
        await Send(handler, "first").WaitAsync(TimeSpan.FromSeconds(15), Ct);
        var grants = provider.CapturedGrants;

        h.Clock.Advance(h.Options.Interval);
        var (asked, answer) = h.DirectoryAnswersLater();
        var waited = new[] { Send(handler, "a"), Send(handler, "b"), Send(handler, "c") };
        await asked.Task.WaitAsync(TimeSpan.FromSeconds(15), Ct);
        answer.SetException(new InvalidOperationException("The controller did not answer (stand-in)."));
        await Task.WhenAll(waited).WaitAsync(TimeSpan.FromSeconds(15), Ct);

        Assert.Equal(["first"], ran.ToArray());
        Assert.False(h.Revocation.IsRevoked);
        Assert.Same(user, (await provider.GetAuthenticationStateAsync()).User);
        Assert.Equal(grants, provider.CapturedGrants);
        Assert.True(h.Notice.IsRaised);
        Assert.False(provider.IsFreshForActivity());
        var audit = Assert.Single(h.AuditEvents()).RootElement;
        Assert.Equal("Unverified", audit.GetProperty("reason").GetString());
        Assert.Equal("Activity", audit.GetProperty("trigger").GetString());
        Assert.Contains("controller did not answer", audit.GetProperty("error").GetString(), StringComparison.Ordinal);
    }

    [Fact(Timeout = 20000)]
    public async Task AfterAFailedCheck_TheDirectoryAnsweringAgainAndIntervalsPassing_NothingTheTabSendsIsCheckedOrRun()
    {
        using var h = new Harness();
        var (gate, _, handler, ran, _) = await MarkedTabAsync(h);
        var calls = DirectoryCalls(h);

        // The directory answers "member, enabled" to anything asked from here on, and the answers age out again and again.
        h.DirectoryReturns(enabled: true, SectionGroupSid);
        for (var i = 0; i < 3; i++)
        {
            await Send(handler, "after").WaitAsync(TimeSpan.FromSeconds(15), Ct);
            h.Clock.Advance(h.Options.Interval);
        }

        Assert.Equal(["first"], ran.ToArray());
        Assert.Equal(calls, DirectoryCalls(h));
        Assert.Equal(2, gate.ChecksStarted);
        Assert.True(h.Notice.IsRaised);
        Assert.False(h.Revocation.IsRevoked);
        Assert.Single(h.AuditEvents());
    }

    // An opened tab, one activity run on the open check's answer, the answer aged out, and one activity whose check could not
    // be made: from there the tab is marked. The directory answers "member, enabled" to anything asked after that failure.
    private static async Task<(CircuitRevocationGate Gate, MembershipRevalidatingAuthenticationStateProvider Provider,
        Func<CircuitInboundActivityContext, Task> Handler, System.Collections.Concurrent.ConcurrentQueue<string> Ran, ClaimsPrincipal User)>
        MarkedTabAsync(Harness h)
    {
        h.Grant("MailboxPermissions", SectionGroupSid);
        h.DirectoryReturns(enabled: true, SectionGroupSid);
        var user = Operator(SectionGroupSid);
        var (gate, provider) = await OpenedTabAsync(h, user);
        var ran = new System.Collections.Concurrent.ConcurrentQueue<string>();
        var handler = Recording(gate, ran);
        await Send(handler, "first").WaitAsync(TimeSpan.FromSeconds(15), Ct);
        h.Clock.Advance(h.Options.Interval);

        h.Directory.GetMembershipAsync(AnySid, AnyDomain, AnyToken).Returns(
            _ => DirectoryDown(), _ => Task.FromResult(Membership(enabled: true, SectionGroupSid)));
        await Send(handler, "dropped").WaitAsync(TimeSpan.FromSeconds(15), Ct);

        Assert.Equal(["first"], ran.ToArray());
        Assert.True(h.Notice.IsRaised);
        return (gate, provider, handler, ran, user);
    }

    // Lines at Information or above from the gate, the provider and the access check.
    private static int LinesLogged(Harness h) =>
        new[] { h.GateLog, h.ProviderLog, h.AccessLog }.Sum(log => log.Entries.Count(entry => entry.Level >= LogLevel.Information));

    [Fact(Timeout = 20000)]
    public async Task AFailedCheck_MarksTheTab_AndALaterActivityIsDroppedWithNoCheckNoLookupNoLogLineAndNoAuditLine()
    {
        using var h = new Harness();
        var (gate, provider, handler, ran, user) = await MarkedTabAsync(h);
        var grants = provider.CapturedGrants;
        var checks = gate.ChecksStarted;
        var calls = DirectoryCalls(h);
        var logged = LinesLogged(h);

        await Send(handler, "later").WaitAsync(TimeSpan.FromSeconds(15), Ct);

        Assert.Equal(["first"], ran.ToArray());
        Assert.Equal(checks, gate.ChecksStarted);
        Assert.Equal(calls, DirectoryCalls(h));
        Assert.Equal(logged, LinesLogged(h));

        // Not ended, the principal and the grants as they were, and the one line written when the tab was marked.
        Assert.False(h.Revocation.IsRevoked);
        Assert.Same(user, (await provider.GetAuthenticationStateAsync()).User);
        Assert.Equal(grants, provider.CapturedGrants);
        Assert.False(provider.IsClosed);
        var audit = Assert.Single(h.AuditEvents()).RootElement;
        Assert.Equal("Unverified", audit.GetProperty("reason").GetString());
        Assert.Equal("Activity", audit.GetProperty("trigger").GetString());
    }

    [Fact(Timeout = 20000)]
    public async Task NoActivitySentAfterOneAFailedCheckDropped_EverRuns()
    {
        using var h = new Harness();
        h.Grant("MailboxPermissions", SectionGroupSid);
        h.DirectoryReturns(enabled: true, SectionGroupSid);
        var (gate, _) = await OpenedTabAsync(h, Operator(SectionGroupSid));
        var ran = new System.Collections.Concurrent.ConcurrentQueue<string>();
        var handler = Recording(gate, ran);
        await Send(handler, "first").WaitAsync(TimeSpan.FromSeconds(15), Ct);
        h.Clock.Advance(h.Options.Interval);

        // The first lookup waits and then fails; every lookup after it would answer "member, enabled" at once.
        var asked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var failing = new TaskCompletionSource<OperatorDirectoryMembership>(TaskCreationOptions.RunContinuationsAsynchronously);
        h.Directory.GetMembershipAsync(AnySid, AnyDomain, AnyToken).Returns(
            _ =>
            {
                asked.TrySetResult();
                return failing.Task;
            },
            _ => Task.FromResult(Membership(enabled: true, SectionGroupSid)));

        var waited = new List<Task> { Send(handler, "a"), Send(handler, "b"), Send(handler, "c") };
        await asked.Task.WaitAsync(TimeSpan.FromSeconds(15), Ct);
        waited.Add(Send(handler, "in flight"));
        Task? fromTheMark = null;
        h.Notice.Changed += () => fromTheMark = Send(handler, "from the mark");

        failing.SetException(new InvalidOperationException("The controller did not answer (stand-in)."));
        await Task.WhenAll(waited).WaitAsync(TimeSpan.FromSeconds(15), Ct);
        Assert.NotNull(fromTheMark);
        await fromTheMark.WaitAsync(TimeSpan.FromSeconds(15), Ct);
        await Send(handler, "afterwards").WaitAsync(TimeSpan.FromSeconds(15), Ct);

        Assert.Equal(["first"], ran.ToArray());
        Assert.Equal(2, gate.ChecksStarted);
        Assert.Single(h.AuditEvents());
    }

    [Fact(Timeout = 20000)]
    public async Task AnOpenCheckThatCouldNotBeMade_DoesNotMarkTheTab_AndSendsNoNotice()
    {
        using var h = new Harness();
        h.Grant("MailboxPermissions", SectionGroupSid);
        h.Directory.GetMembershipAsync(AnySid, AnyDomain, AnyToken).Returns(_ => DirectoryDown());
        var provider = h.Provider(shareAnswers: true);
        SignIn(provider, Operator(SectionGroupSid));
        var gate = h.Gate(provider);

        // Not opened, as before: the tab never runs anything, so there is nothing to mark.
        await Assert.ThrowsAsync<InvalidOperationException>(() => gate.OnCircuitOpenedAsync(null!, Ct));
        await gate.OnConnectionUpAsync(null!, Ct);

        Assert.True(h.Revocation.IsRevoked);
        Assert.False(h.Notice.IsRaised);
        Assert.Empty(h.Script.Calls);
    }

    [Fact(Timeout = 20000)]
    public async Task APolicyAndTheSharedAskThatCouldNotBeMade_DoNotMarkTheTab_ItsNextBrowserMessageDoes()
    {
        using var h = new Harness();
        h.Grant("MailboxPermissions", SectionGroupSid);
        h.DirectoryReturns(enabled: true, SectionGroupSid);
        var user = Operator(SectionGroupSid);
        var (gate, provider) = await OpenedTabAsync(h, user);
        var ran = new System.Collections.Concurrent.ConcurrentQueue<string>();
        var handler = Recording(gate, ran);
        await Send(handler, "first").WaitAsync(TimeSpan.FromSeconds(15), Ct);
        h.Clock.Advance(h.Options.Interval);
        h.Directory.GetMembershipAsync(AnySid, AnyDomain, AnyToken).Returns(_ => DirectoryDown());
        var authorization = h.Authorization();

        // A page's own ask, through the real handler, and a write's shared ask: each refused as "could not be made".
        var policy = await authorization.AuthorizeAsync(user, "MailboxPermissions");
        var refusal = await new WritePermission(provider, authorization, h.Revocation, NullLogger.Instance, "a test write")
            .Requiring("MailboxPermissions", SelfGrantRefusalRecord.ReauthorizationDenied)
            .ForTarget(TargetProtection.NotProtected)
            .AskAsync();

        Assert.False(policy.Succeeded);
        Assert.Contains(policy.Failure!.FailureReasons, reason => reason is AuthorizationStoreUnreadable);
        Assert.NotNull(refusal);
        Assert.True(refusal.CouldNotBeMade);
        Assert.False(h.Notice.IsRaised);
        Assert.Empty(h.Script.Calls);
        Assert.Empty(h.AuditEvents());

        // The tab that asked is checked at the next thing its browser sends, and is marked there.
        await Send(handler, "the repaint's acknowledgement").WaitAsync(TimeSpan.FromSeconds(15), Ct);
        Assert.Equal(["first"], ran.ToArray());
        Assert.True(h.Notice.IsRaised);
        Assert.Equal([CircuitAccessNotice.ScriptFunction], h.Script.Calls.ToArray());
    }

    [Fact(Timeout = 20000)]
    public async Task TheProvidersCheck_HasMarkedTheTabBeforeItReturnsCouldNotBeMade()
    {
        using var h = new Harness();
        h.Grant("MailboxPermissions", SectionGroupSid);
        h.DirectoryReturns(enabled: true, SectionGroupSid);
        var (_, provider) = await OpenedTabAsync(h, Operator(SectionGroupSid));
        h.Clock.Advance(h.Options.Interval);
        h.Directory.GetMembershipAsync(AnySid, AnyDomain, AnyToken).Returns(_ => DirectoryDown());

        var outcome = await provider.CheckForActivityAsync(CancellationToken.None);

        Assert.Equal(ActivityCheckOutcome.Unverified, outcome.Outcome);
        Assert.True(h.Notice.IsRaised);
    }

    [Fact(Timeout = 20000)]
    public async Task ACheckThatThrows_IsCaughtByTheGate_WhichMarksTheTab_WritesOneLine_AndChecksNothingMore()
    {
        using var h = new Harness();
        h.Grant("MailboxPermissions", SectionGroupSid);
        h.DirectoryReturns(enabled: true, SectionGroupSid);
        var user = Operator(SectionGroupSid);
        var (gate, provider) = await OpenedTabAsync(h, user);
        var ran = new System.Collections.Concurrent.ConcurrentQueue<string>();
        var handler = Recording(gate, ran);
        await Send(handler, "first").WaitAsync(TimeSpan.FromSeconds(15), Ct);
        h.Clock.Advance(h.Options.Interval);

        provider.CheckingForActivity = () => throw new InvalidOperationException("The check broke (stand-in).");
        await Send(handler, "dropped").WaitAsync(TimeSpan.FromSeconds(15), Ct);
        provider.CheckingForActivity = null;
        var checks = gate.ChecksStarted;
        await Send(handler, "later").WaitAsync(TimeSpan.FromSeconds(15), Ct);

        Assert.Equal(["first"], ran.ToArray());
        Assert.True(h.Notice.IsRaised);
        Assert.Equal(checks, gate.ChecksStarted);
        Assert.False(h.Revocation.IsRevoked);
        Assert.Same(user, (await provider.GetAuthenticationStateAsync()).User);
        var audit = Assert.Single(h.AuditEvents()).RootElement;
        Assert.Equal("Unverified", audit.GetProperty("reason").GetString());
        Assert.Equal("Activity", audit.GetProperty("trigger").GetString());
        Assert.Equal(OperatorName, audit.GetProperty("target").GetString());
        Assert.Single(h.ProviderLog.Entries, entry => entry.Level == LogLevel.Warning);
        Assert.Equal([CircuitAccessNotice.ScriptFunction], h.Script.Calls.ToArray());
    }

    [Fact(Timeout = 20000)]
    public async Task AMarkedTabThatIsFresh_PassesNothing_AtOnceAndWithNoAllocation()
    {
        using var h = new Harness();
        h.Grant("MailboxPermissions", SectionGroupSid);
        h.DirectoryReturns(enabled: true, SectionGroupSid);
        var (gate, provider) = await OpenedTabAsync(h, Operator(SectionGroupSid));
        var sentinel = Task.FromResult(0);
        var ran = 0;
        var handler = gate.CreateInboundActivityHandler(_ =>
        {
            ran++;
            return sentinel;
        });
        await handler(null!).WaitAsync(TimeSpan.FromSeconds(15), Ct);
        Assert.True(provider.IsFreshForActivity());
        Assert.True(h.Notice.TryRaise());
        var checks = gate.ChecksStarted;

        for (var i = 0; i < 10; i++)
            _ = handler(null!);

        var other = 0;
        var before = GC.GetAllocatedBytesForCurrentThread();
        for (var i = 0; i < 100; i++)
        {
            if (!handler(null!).IsCompletedSuccessfully)
                other++;
        }

        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        Assert.Equal(0, other);
        Assert.Equal(0, allocated);
        Assert.Equal(1, ran);
        Assert.Equal(checks, gate.ChecksStarted);
    }

    [Fact(Timeout = 20000)]
    public async Task AnActivityThatPassedTheFirstReadJustBeforeTheTabWasMarked_IsDroppedWithNoCheckAndNoLookup()
    {
        using var h = new Harness();
        h.Grant("MailboxPermissions", SectionGroupSid);
        h.DirectoryReturns(enabled: true, SectionGroupSid);
        var (gate, _) = await OpenedTabAsync(h, Operator(SectionGroupSid));
        var ran = new System.Collections.Concurrent.ConcurrentQueue<string>();
        var handler = Recording(gate, ran);
        await Send(handler, "first").WaitAsync(TimeSpan.FromSeconds(15), Ct);
        h.Clock.Advance(h.Options.Interval);
        var checks = gate.ChecksStarted;
        var calls = DirectoryCalls(h);

        // The directory would confirm it; the tab is marked after the activity's first read and before it takes the lock.
        gate.PastTheFirstRead = () => h.Notice.TryRaise();
        await Send(handler, "past the first read").WaitAsync(TimeSpan.FromSeconds(15), Ct);
        gate.PastTheFirstRead = null;

        Assert.Equal(["first"], ran.ToArray());
        Assert.Equal(checks, gate.ChecksStarted);
        Assert.Equal(calls, DirectoryCalls(h));
    }

    [Fact(Timeout = 20000)]
    public async Task ACheckUnderWayWhenTheTabIsMarked_ReleasesNothingWhenItConfirms_AndTheTabIsNotFresh()
    {
        using var h = new Harness();
        h.Grant("MailboxPermissions", SectionGroupSid);
        h.DirectoryReturns(enabled: true, SectionGroupSid);
        var (gate, provider) = await OpenedTabAsync(h, Operator(SectionGroupSid));
        var ran = new System.Collections.Concurrent.ConcurrentQueue<string>();
        var handler = Recording(gate, ran);
        await Send(handler, "first").WaitAsync(TimeSpan.FromSeconds(15), Ct);
        h.Clock.Advance(h.Options.Interval);

        var (asked, answer) = h.DirectoryAnswersLater();
        var waiting = new[] { Send(handler, "a"), Send(handler, "b") };
        await asked.Task.WaitAsync(TimeSpan.FromSeconds(15), Ct);
        Assert.True(h.Notice.TryRaise());
        answer.SetResult(Membership(enabled: true, SectionGroupSid));
        await Task.WhenAll(waiting).WaitAsync(TimeSpan.FromSeconds(15), Ct);

        Assert.Equal(["first"], ran.ToArray());
        Assert.False(provider.IsFreshForActivity());
        Assert.False(h.Revocation.IsRevoked);
    }

    [Fact(Timeout = 20000)]
    public async Task AnActivityHeldOnTheOpenCheck_IsNotReleasedOntoATabMarkedMeanwhile()
    {
        using var h = new Harness();
        h.Grant("MailboxPermissions", SectionGroupSid);
        var (asked, answer) = h.DirectoryAnswersLater();
        var provider = h.Provider(shareAnswers: true);
        SignIn(provider, Operator(SectionGroupSid));
        var gate = h.Gate(provider);
        var ran = new System.Collections.Concurrent.ConcurrentQueue<string>();
        var handler = Recording(gate, ran);

        var held = Send(handler, "held on the open check");
        await asked.Task.WaitAsync(TimeSpan.FromSeconds(15), Ct);
        Assert.True(h.Notice.TryRaise());
        answer.SetResult(Membership(enabled: true, SectionGroupSid));
        await gate.OnCircuitOpenedAsync(null!, Ct);
        await held.WaitAsync(TimeSpan.FromSeconds(15), Ct);

        Assert.Empty(ran);
        Assert.False(h.Revocation.IsRevoked);
    }

    [Fact(Timeout = 20000)]
    public async Task AFailedCheck_NeverMakesTheTabFresh_WhateverIsRecordedForTheAccountAfterwards()
    {
        using var h = new Harness();
        var (gate, provider, handler, ran, _) = await MarkedTabAsync(h);

        // Another tab, or a page request, records a usable answer that would confirm this tab.
        h.Clock.Advance(TimeSpan.FromSeconds(1));
        h.AccessCheck.Record(OperatorSid, Membership(enabled: true, SectionGroupSid), h.Clock.GetTimestamp());
        Assert.NotNull(h.AccessCheck.UsableAnswerFor(OperatorSid));
        Assert.False(provider.IsFreshForActivity());

        // Even a confirmation of the tab's own principal on that answer, as a check already under way when the tab was marked
        // would bring, leaves it not fresh: only the mark says so, since the confirmation is on the account's current answer.
        var confirmation = await provider.CheckForActivityAsync(CancellationToken.None);
        Assert.Equal(ActivityCheckOutcome.Confirmed, confirmation.Outcome);
        Assert.False(provider.IsFreshForActivity());

        await Send(handler, "after the new answer").WaitAsync(TimeSpan.FromSeconds(15), Ct);
        Assert.Equal(["first"], ran.ToArray());
        Assert.Equal(2, gate.ChecksStarted);
    }

    [Fact(Timeout = 20000)]
    public async Task AReconnect_LeavesAMarkedTabMarked_AndWhatItSendsAfterwardsIsDroppedWithNoCheck()
    {
        using var h = new Harness();
        var (gate, provider, handler, ran, _) = await MarkedTabAsync(h);
        var checks = gate.ChecksStarted;
        var calls = DirectoryCalls(h);

        SignIn(provider, Operator(SectionGroupSid));
        await gate.OnConnectionUpAsync(null!, Ct);
        await Send(handler, "after the reconnect").WaitAsync(TimeSpan.FromSeconds(15), Ct);

        Assert.True(h.Notice.IsRaised);
        Assert.Equal(["first"], ran.ToArray());
        Assert.Equal(checks, gate.ChecksStarted);
        Assert.Equal(calls, DirectoryCalls(h));
    }

    [Fact(Timeout = 20000)]
    public async Task WorkReleasedBeforeTheTabWasMarked_CompletesNormally_AndNothingIsEndedClosedOrReplaced()
    {
        using var h = new Harness();
        h.Grant("MailboxPermissions", SectionGroupSid);
        h.DirectoryReturns(enabled: true, SectionGroupSid);
        var user = Operator(SectionGroupSid);
        var (gate, provider) = await OpenedTabAsync(h, user);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var finish = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var handler = gate.CreateInboundActivityHandler(_ =>
        {
            started.TrySetResult();
            return finish.Task;
        });

        // A run started before the failure: released, and still running when the tab is marked.
        var running = handler(null!);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(15), Ct);
        Assert.False(running.IsCompleted);
        h.Clock.Advance(h.Options.Interval);
        h.Directory.GetMembershipAsync(AnySid, AnyDomain, AnyToken).Returns(_ => DirectoryDown());
        var dropped = gate.CreateInboundActivityHandler(_ => Task.CompletedTask)(null!);
        await dropped.WaitAsync(TimeSpan.FromSeconds(15), Ct);
        Assert.True(h.Notice.IsRaised);

        finish.SetResult();
        await running.WaitAsync(TimeSpan.FromSeconds(15), Ct);

        Assert.True(running.IsCompletedSuccessfully);
        Assert.False(provider.IsClosed);
        Assert.False(h.Revocation.IsRevoked);
        Assert.Same(user, (await provider.GetAuthenticationStateAsync()).User);
    }

    [Fact(Timeout = 20000)]
    public async Task TheNotice_IsOneScriptCallWhenTheTabIsMarked_WithNoComponentSubscribed_AndOneMoreOnEachReconnect()
    {
        using var h = new Harness();
        h.Grant("MailboxPermissions", SectionGroupSid);
        h.DirectoryReturns(enabled: true, SectionGroupSid);
        var (gate, _) = await OpenedTabAsync(h, Operator(SectionGroupSid));

        // Not marked: a reconnect sends nothing.
        await gate.OnConnectionUpAsync(null!, Ct);
        Assert.Empty(h.Script.Calls);

        var ran = new System.Collections.Concurrent.ConcurrentQueue<string>();
        var handler = Recording(gate, ran);
        await Send(handler, "first").WaitAsync(TimeSpan.FromSeconds(15), Ct);
        h.Clock.Advance(h.Options.Interval);
        h.Directory.GetMembershipAsync(AnySid, AnyDomain, AnyToken).Returns(_ => DirectoryDown());
        Assert.Null(typeof(CircuitAccessNotice)
            .GetField(nameof(CircuitAccessNotice.Changed), System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
            .GetValue(h.Notice));
        await Send(handler, "dropped").WaitAsync(TimeSpan.FromSeconds(15), Ct);
        await Send(handler, "dropped too").WaitAsync(TimeSpan.FromSeconds(15), Ct);

        Assert.Equal([CircuitAccessNotice.ScriptFunction], h.Script.Calls.ToArray());

        await gate.OnConnectionUpAsync(null!, Ct);
        await gate.OnConnectionUpAsync(null!, Ct);
        Assert.Equal(Enumerable.Repeat(CircuitAccessNotice.ScriptFunction, 3), h.Script.Calls.ToArray());
    }

    [Theory(Timeout = 20000)]
    [InlineData(nameof(ScriptAnswer.Throws))]
    [InlineData(nameof(ScriptAnswer.Faults))]
    [InlineData(nameof(ScriptAnswer.NeverAnswers))]
    public async Task AScriptCallThatFailsOrIsNeverAnswered_LeavesTheTabMarked_ThrowsNothing_WaitsForNothing_AndWarnsOfNothing(
        string answer)
    {
        using var h = new Harness();
        h.Script.Answer = Enum.Parse<ScriptAnswer>(answer);
        var (gate, _, handler, ran, _) = await MarkedTabAsync(h);

        var reconnect = gate.OnConnectionUpAsync(null!, Ct);
        Assert.True(reconnect.IsCompletedSuccessfully);
        await Send(handler, "later").WaitAsync(TimeSpan.FromSeconds(15), Ct);

        Assert.True(h.Notice.IsRaised);
        Assert.Equal(["first"], ran.ToArray());
        Assert.Equal(2, h.Script.Calls.Count);
        Assert.DoesNotContain(h.GateLog.Entries, entry => entry.Level >= LogLevel.Warning);
    }

    [Fact(Timeout = 20000)]
    public async Task ActivitiesThatWaitedRunInArrivalOrder_AndOneArrivingWhileTheyWaitRunsAfterThem()
    {
        using var h = new Harness();
        h.Grant("MailboxPermissions", SectionGroupSid);
        h.DirectoryReturns(enabled: true, SectionGroupSid);
        var (gate, _) = await OpenedTabAsync(h, Operator(SectionGroupSid));
        var ran = new System.Collections.Concurrent.ConcurrentQueue<string>();
        Func<CircuitInboundActivityContext, Task>? handler = null;
        Task? late = null;

        // While the first of them runs - the check has confirmed, the tab is fresh again - another arrives. The two still
        // waiting are ahead of it.
        handler = Recording(gate, ran, () =>
        {
            if (ran.Count == 2 && late is null)
                late = Send(handler!, "d");
        });
        await Send(handler, "first").WaitAsync(TimeSpan.FromSeconds(15), Ct);
        h.Clock.Advance(h.Options.Interval);

        var (asked, answer) = h.DirectoryAnswersLater();
        var waited = new[] { Send(handler, "a"), Send(handler, "b"), Send(handler, "c") };
        await asked.Task.WaitAsync(TimeSpan.FromSeconds(15), Ct);
        answer.SetResult(Membership(enabled: true, SectionGroupSid));
        await Task.WhenAll(waited).WaitAsync(TimeSpan.FromSeconds(15), Ct);
        Assert.NotNull(late);
        await late.WaitAsync(TimeSpan.FromSeconds(15), Ct);

        Assert.Equal(["first", "a", "b", "c", "d"], ran.ToArray());
        Assert.Equal(2, gate.ChecksStarted);
    }

    // A tab whose answer has aged out, two activities held on its check, and something done - while the first of them runs on
    // the confirmation - before one more activity arrives. Returns what ran once all three have been answered.
    private static async Task<System.Collections.Concurrent.ConcurrentQueue<string>> DuringTheDrainAsync(
        Harness h, Action<MembershipRevalidatingAuthenticationStateProvider> meanwhile)
    {
        h.Grant("MailboxPermissions", SectionGroupSid);
        h.DirectoryReturns(enabled: true, SectionGroupSid);
        var (gate, provider) = await OpenedTabAsync(h, Operator(SectionGroupSid));
        var ran = new System.Collections.Concurrent.ConcurrentQueue<string>();
        Func<CircuitInboundActivityContext, Task>? handler = null;
        Task? late = null;
        handler = Recording(gate, ran, () =>
        {
            if (ran.Count == 2 && late is null)
            {
                meanwhile(provider);
                late = Send(handler!, "late");
            }
        });
        await Send(handler, "first").WaitAsync(TimeSpan.FromSeconds(15), Ct);
        h.Clock.Advance(h.Options.Interval);

        var (asked, answer) = h.DirectoryAnswersLater();
        var waited = new[] { Send(handler, "a"), Send(handler, "b") };
        await asked.Task.WaitAsync(TimeSpan.FromSeconds(15), Ct);
        answer.SetResult(Membership(enabled: true, SectionGroupSid));
        await Task.WhenAll(waited).WaitAsync(TimeSpan.FromSeconds(15), Ct);
        Assert.NotNull(late);
        await late.WaitAsync(TimeSpan.FromSeconds(15), Ct);
        return ran;
    }

    [Fact(Timeout = 20000)]
    public async Task AnActivityArrivingAfterARemovalWasRecordedDuringTheDrain_IsNotRunOnTheOldConfirmation()
    {
        using var h = new Harness();

        // Another tab records that the account has left the group; then the tab sends one more thing.
        var ran = await DuringTheDrainAsync(h, _ =>
        {
            h.Clock.Advance(TimeSpan.FromSeconds(1));
            h.AccessCheck.Record(OperatorSid, Membership(enabled: true, DomainUsersSid), h.Clock.GetTimestamp());
        });

        // What waited on the confirmation ran; the late one was decided on its own, on the removal, and the session ended.
        Assert.Equal(["first", "a", "b"], ran.ToArray());
        Assert.Equal(CircuitRevocationReason.MembershipChanged, h.Revocation.Reason);
    }

    [Fact(Timeout = 20000)]
    public async Task APrincipalHandedOverDuringTheDrain_HasWhatIsLeftDecidedForIt_InOrder()
    {
        using var h = new Harness();

        // The replacement holds a group the directory does not show it in.
        var ran = await DuringTheDrainAsync(h, provider =>
        {
            h.DirectoryReturnsFor(OtherOperatorSid, enabled: true, DomainUsersSid);
            SignIn(provider, OtherOperator(SectionGroupSid));
        });

        // The old confirmation released nothing after the hand-over: what was left, and the late one, were refused for it.
        Assert.Equal(["first", "a"], ran.ToArray());
        Assert.Equal(CircuitRevocationReason.MembershipChanged, h.Revocation.Reason);
        var audit = Assert.Single(h.AuditEvents()).RootElement;
        Assert.Equal([SectionGroupSid], RemovedSids(audit));
        Assert.Equal(OtherOperatorName, audit.GetProperty("target").GetString());
    }

    [Fact(Timeout = 20000)]
    public async Task ATabClosedDuringTheDrain_RunsNothingMore()
    {
        using var h = new Harness();

        var ran = await DuringTheDrainAsync(h, provider => ((IDisposable)provider).Dispose());

        Assert.Equal(["first", "a"], ran.ToArray());
        Assert.False(h.Revocation.IsRevoked);
        Assert.Empty(h.AuditEvents());
    }

    // ------------------------------------------------------------------ the context an activity arrived on

    // The gate's handler, recording each activity it runs by its label and by where it ran.
    private static Func<CircuitInboundActivityContext, Task> RecordingWhere(
        CircuitRevocationGate gate, OneThreadContext renderer, System.Collections.Concurrent.ConcurrentQueue<string> ran) =>
        gate.CreateInboundActivityHandler(_ =>
        {
            var where = renderer.HasAccess ? "on the context"
                : SynchronizationContext.Current is null ? "on no context"
                : "on another context";
            ran.Enqueue($"{ActivityLabel.Value ?? "?"} {where}");
            return Task.CompletedTask;
        });

    // Sends an activity from the context's own thread, as the framework sends the root-component add from the renderer's
    // dispatcher. The task is the gate handler's.
    private static async Task<Task> SendOn(OneThreadContext renderer, Func<CircuitInboundActivityContext, Task> handler, string label) =>
        await renderer.Run(() => Send(handler, label)).WaitAsync(TimeSpan.FromSeconds(15), Ct);

    // Sends an activity from a pool thread with no synchronization context.
    private static async Task<Task> SendOffContext(Func<CircuitInboundActivityContext, Task> handler, string label) =>
        await Task.Factory.StartNew(
            () =>
            {
                Assert.Null(SynchronizationContext.Current);
                return Send(handler, label);
            },
            CancellationToken.None, TaskCreationOptions.DenyChildAttach, TaskScheduler.Default).WaitAsync(TimeSpan.FromSeconds(15), Ct);

    private static async Task Until(Func<bool> condition)
    {
        for (var i = 0; i < 1500 && !condition(); i++)
            await Task.Delay(10, Ct);

        Assert.True(condition(), "The condition did not come true within 15 seconds.");
    }

    [Fact(Timeout = 20000)]
    public async Task TheFirstActivityOfATab_ArrivingOnTheRenderersContext_RunsOnThatContext_AfterACheckEndedOnAnotherThread()
    {
        using var h = new Harness();
        h.Grant("MailboxPermissions", SectionGroupSid);
        h.DirectoryReturns(enabled: true, SectionGroupSid, DomainUsersSid);
        var (gate, provider) = await OpenedTabAsync(h, Operator(SectionGroupSid, DomainUsersSid));
        using var renderer = new OneThreadContext();
        var ran = new System.Collections.Concurrent.ConcurrentQueue<string>();

        // Opened, and not fresh: the first activity is held on a check that confirms on the recorded answer, off the
        // context's thread.
        Assert.False(provider.IsFreshForActivity());
        var first = await SendOn(renderer, RecordingWhere(gate, renderer, ran), "first");
        await first.WaitAsync(TimeSpan.FromSeconds(15), Ct);

        Assert.Equal(["first on the context"], ran.ToArray());
        Assert.Equal(1, gate.ChecksStarted);
        Assert.Empty(renderer.Faults);
        Assert.False(h.Revocation.IsRevoked);
    }

    [Fact(Timeout = 20000)]
    public async Task AnActivityHeldOnTheOpenCheck_ArrivingOnTheRenderersContext_RunsOnThatContext()
    {
        using var h = new Harness();
        h.Grant("MailboxPermissions", SectionGroupSid);
        var (asked, answer) = h.DirectoryAnswersLater();
        using var provider = h.Provider(shareAnswers: true);
        SignIn(provider, Operator(SectionGroupSid));
        var gate = h.Gate(provider);
        using var renderer = new OneThreadContext();
        var ran = new System.Collections.Concurrent.ConcurrentQueue<string>();

        var held = await SendOn(renderer, RecordingWhere(gate, renderer, ran), "held on the open check");
        await asked.Task.WaitAsync(TimeSpan.FromSeconds(15), Ct);
        answer.SetResult(Membership(enabled: true, SectionGroupSid));
        await gate.OnCircuitOpenedAsync(null!, Ct);
        await held.WaitAsync(TimeSpan.FromSeconds(15), Ct);

        Assert.Equal(["held on the open check on the context"], ran.ToArray());
        Assert.Empty(renderer.Faults);
    }

    [Fact(Timeout = 20000)]
    public async Task AnActivityThatArrivedOnNoContext_IsStillRun_OnTheOpenHoldAndOnTheTabsCheck()
    {
        using var h = new Harness();
        h.Grant("MailboxPermissions", SectionGroupSid);
        var (asked, answer) = h.DirectoryAnswersLater();
        using var provider = h.Provider(shareAnswers: true);
        SignIn(provider, Operator(SectionGroupSid));
        var gate = h.Gate(provider);
        using var renderer = new OneThreadContext();
        var ran = new System.Collections.Concurrent.ConcurrentQueue<string>();
        var handler = RecordingWhere(gate, renderer, ran);

        var held = await SendOffContext(handler, "held on the open check");
        await asked.Task.WaitAsync(TimeSpan.FromSeconds(15), Ct);
        answer.SetResult(Membership(enabled: true, SectionGroupSid));
        await gate.OnCircuitOpenedAsync(null!, Ct);
        await held.WaitAsync(TimeSpan.FromSeconds(15), Ct);

        Assert.False(provider.IsFreshForActivity());
        await (await SendOffContext(handler, "checked")).WaitAsync(TimeSpan.FromSeconds(15), Ct);

        Assert.Equal(["held on the open check on no context", "checked on no context"], ran.ToArray());
        Assert.Equal(1, gate.ChecksStarted);
    }

    [Fact(Timeout = 20000)]
    public async Task ABatchMixingActivitiesWithAndWithoutAContext_RunsInArrivalOrder_EvenWhileTheContextIsBusy()
    {
        using var h = new Harness();
        h.Grant("MailboxPermissions", SectionGroupSid);
        h.DirectoryReturns(enabled: true, SectionGroupSid);
        var (gate, _) = await OpenedTabAsync(h, Operator(SectionGroupSid));
        using var renderer = new OneThreadContext();
        var ran = new System.Collections.Concurrent.ConcurrentQueue<string>();
        var handler = RecordingWhere(gate, renderer, ran);
        await (await SendOffContext(handler, "first")).WaitAsync(TimeSpan.FromSeconds(15), Ct);

        h.Clock.Advance(h.Options.Interval);
        var (asked, answer) = h.DirectoryAnswersLater();
        var a = await SendOn(renderer, handler, "a");
        await asked.Task.WaitAsync(TimeSpan.FromSeconds(15), Ct);
        var b = await SendOffContext(handler, "b");
        var c = await SendOn(renderer, handler, "c");
        var d = await SendOffContext(handler, "d");

        // The context is busy when the check confirms: what is behind its first activity waits until that has started there.
        using var busy = renderer.Hold();
        answer.SetResult(Membership(enabled: true, SectionGroupSid));
        await Until(() => renderer.Queued > 0 || ran.Count > 1);
        await Task.Delay(200, Ct);
        Assert.Equal(["first on no context"], ran.ToArray());

        busy.Set();
        await Task.WhenAll(a, b, c, d).WaitAsync(TimeSpan.FromSeconds(15), Ct);

        Assert.Equal(
            ["first on no context", "a on the context", "b on no context", "c on the context", "d on no context"],
            ran.ToArray());
        Assert.Equal(2, gate.ChecksStarted);
        Assert.Empty(renderer.Faults);
    }

    [Fact(Timeout = 20000)]
    public async Task AnActivityRunOnTheContextItArrivedOn_SeesTheExecutionContextItArrivedIn()
    {
        using var h = new Harness();
        h.Grant("MailboxPermissions", SectionGroupSid);
        h.DirectoryReturns(enabled: true, SectionGroupSid);
        var (gate, _) = await OpenedTabAsync(h, Operator(SectionGroupSid));
        using var renderer = new OneThreadContext();
        var ran = new System.Collections.Concurrent.ConcurrentQueue<string>();

        // The label is set only around the send; the context's thread holds none when the activity is started there.
        var sent = await SendOn(renderer, RecordingWhere(gate, renderer, ran), "the arrival's own label");
        await sent.WaitAsync(TimeSpan.FromSeconds(15), Ct);
        Assert.Null(await renderer.Run(() => ActivityLabel.Value).WaitAsync(TimeSpan.FromSeconds(15), Ct));

        Assert.Equal(["the arrival's own label on the context"], ran.ToArray());
        Assert.Equal(1, gate.ChecksStarted);
    }

    // A tab whose answer has aged out, one activity held on its check that arrived on the context, the check confirming
    // while the context is busy, and something done once the release is waiting there. Returns what ran.
    private static async Task<System.Collections.Concurrent.ConcurrentQueue<string>> WhileAReleaseWaitsOnTheContextAsync(
        Harness h, Action<MembershipRevalidatingAuthenticationStateProvider> meanwhile)
    {
        h.Grant("MailboxPermissions", SectionGroupSid);
        h.DirectoryReturns(enabled: true, SectionGroupSid);
        var (gate, provider) = await OpenedTabAsync(h, Operator(SectionGroupSid));
        using var renderer = new OneThreadContext();
        var ran = new System.Collections.Concurrent.ConcurrentQueue<string>();
        var handler = RecordingWhere(gate, renderer, ran);
        await (await SendOffContext(handler, "first")).WaitAsync(TimeSpan.FromSeconds(15), Ct);

        h.Clock.Advance(h.Options.Interval);
        var (asked, answer) = h.DirectoryAnswersLater();
        var held = await SendOn(renderer, handler, "held");
        await asked.Task.WaitAsync(TimeSpan.FromSeconds(15), Ct);
        using var busy = renderer.Hold();
        answer.SetResult(Membership(enabled: true, SectionGroupSid));
        await Until(() => renderer.Queued > 0 || ran.Count > 1);
        meanwhile(provider);
        busy.Set();
        await held.WaitAsync(TimeSpan.FromSeconds(15), Ct);

        Assert.Empty(renderer.Faults);
        return ran;
    }

    [Fact(Timeout = 20000)]
    public async Task APrincipalHandedOverWhileAReleaseWaitsOnTheContext_IsNotRunOnTheOldConfirmation_ButDecidedAgain()
    {
        using var h = new Harness();

        // The replacement holds a group the directory does not show it in.
        var ran = await WhileAReleaseWaitsOnTheContextAsync(h, provider =>
        {
            h.DirectoryReturnsFor(OtherOperatorSid, enabled: true, DomainUsersSid);
            SignIn(provider, OtherOperator(SectionGroupSid));
        });

        Assert.Equal(["first on no context"], ran.ToArray());
        Assert.Equal(CircuitRevocationReason.MembershipChanged, h.Revocation.Reason);
        var audit = Assert.Single(h.AuditEvents()).RootElement;
        Assert.Equal(OtherOperatorName, audit.GetProperty("target").GetString());
    }

    [Fact(Timeout = 20000)]
    public async Task ATabClosedWhileAReleaseWaitsOnTheContext_RunsNothing()
    {
        using var h = new Harness();

        var ran = await WhileAReleaseWaitsOnTheContextAsync(h, provider => ((IDisposable)provider).Dispose());

        Assert.Equal(["first on no context"], ran.ToArray());
        Assert.False(h.Revocation.IsRevoked);
        Assert.Empty(h.AuditEvents());
    }

    [Theory(Timeout = 20000)]
    [InlineData("throws on the context")]
    [InlineData("cannot be posted")]
    public async Task AReleaseThatFailsOnTheArrivalContext_DropsWhatWaited_LogsAnError_AndALaterActivityIsDecidedAfresh(
        string how)
    {
        using var h = new Harness();
        h.Grant("MailboxPermissions", SectionGroupSid);
        h.DirectoryReturns(enabled: true, SectionGroupSid);
        var (gate, _) = await OpenedTabAsync(h, Operator(SectionGroupSid));
        using var renderer = new OneThreadContext();
        var ran = new System.Collections.Concurrent.ConcurrentQueue<string>();
        var handler = RecordingWhere(gate, renderer, ran);
        await (await SendOffContext(handler, "first")).WaitAsync(TimeSpan.FromSeconds(15), Ct);

        h.Clock.Advance(h.Options.Interval);
        var (asked, answer) = h.DirectoryAnswersLater();
        var a = await SendOn(renderer, handler, "a");
        await asked.Task.WaitAsync(TimeSpan.FromSeconds(15), Ct);
        var b = await SendOn(renderer, handler, "b");
        var c = await SendOffContext(handler, "c");

        if (how == "throws on the context")
            gate.Releasing = () => throw new InvalidOperationException("The release failed (stand-in).");
        else
            renderer.RefusesPosts = true;

        answer.SetResult(Membership(enabled: true, SectionGroupSid));
        await Task.WhenAll(a, b, c).WaitAsync(TimeSpan.FromSeconds(15), Ct);
        gate.Releasing = null;
        renderer.RefusesPosts = false;

        Assert.Equal(["first on no context"], ran.ToArray());
        var error = Assert.Single(h.GateLog.Entries, entry => entry.Level == LogLevel.Error);
        Assert.StartsWith("Releasing an open tab's held activity failed", error.Message, StringComparison.Ordinal);
        Assert.Empty(renderer.Faults);
        Assert.False(h.Notice.IsRaised);
        Assert.False(h.Revocation.IsRevoked);

        // The decider has ended: what the tab sends next starts a check of its own, and runs on its confirmation.
        h.Clock.Advance(h.Options.Interval);
        var checks = gate.ChecksStarted;
        await (await SendOn(renderer, handler, "later")).WaitAsync(TimeSpan.FromSeconds(15), Ct);

        Assert.Equal(["first on no context", "later on the context"], ran.ToArray());
        Assert.Equal(checks + 1, gate.ChecksStarted);
    }

    // The framework's own dispatcher and its own access check: the root-component add arrives on the dispatcher, does not
    // move itself onto it, and the renderer asserts access before it renders.

    [Fact(Timeout = 20000)]
    public async Task TheFirstActivityOfATab_ArrivingOnTheFrameworksDispatcher_PassesTheDispatchersAccessCheck()
    {
        using var h = new Harness();
        h.Grant("MailboxPermissions", SectionGroupSid);
        h.DirectoryReturns(enabled: true, SectionGroupSid, DomainUsersSid);
        var (gate, provider) = await OpenedTabAsync(h, Operator(SectionGroupSid, DomainUsersSid));
        var dispatcher = Microsoft.AspNetCore.Components.Dispatcher.CreateDefault();
        var ran = 0;
        var handler = gate.CreateInboundActivityHandler(_ =>
        {
            dispatcher.AssertAccess();
            Interlocked.Increment(ref ran);
            return Task.CompletedTask;
        });

        // The check confirms on the recorded answer, off the dispatcher's thread.
        Assert.False(provider.IsFreshForActivity());
        await dispatcher.InvokeAsync(() => handler(null!)).WaitAsync(TimeSpan.FromSeconds(15), Ct);

        Assert.Equal(1, ran);
        Assert.Equal(1, gate.ChecksStarted);
    }

    [Fact(Timeout = 20000)]
    public async Task AnActivityHeldOnTheOpenCheck_ArrivingOnTheFrameworksDispatcher_PassesTheDispatchersAccessCheck()
    {
        using var h = new Harness();
        h.Grant("MailboxPermissions", SectionGroupSid);
        var (asked, answer) = h.DirectoryAnswersLater();
        using var provider = h.Provider(shareAnswers: true);
        SignIn(provider, Operator(SectionGroupSid));
        var gate = h.Gate(provider);
        var dispatcher = Microsoft.AspNetCore.Components.Dispatcher.CreateDefault();
        var ran = 0;
        var handler = gate.CreateInboundActivityHandler(_ =>
        {
            dispatcher.AssertAccess();
            Interlocked.Increment(ref ran);
            return Task.CompletedTask;
        });

        var held = dispatcher.InvokeAsync(() => handler(null!));
        await asked.Task.WaitAsync(TimeSpan.FromSeconds(15), Ct);
        await Task.Run(() => answer.SetResult(Membership(enabled: true, SectionGroupSid)), Ct);
        await dispatcher.InvokeAsync(() => gate.OnCircuitOpenedAsync(null!, Ct)).WaitAsync(TimeSpan.FromSeconds(15), Ct);
        await held.WaitAsync(TimeSpan.FromSeconds(15), Ct);

        Assert.Equal(1, ran);
    }

    [Fact(Timeout = 20000)]
    public async Task ANewTab_OnTheFrameworksDispatcher_RunsItsRootComponentAddAndThenAClick_InOrder_WithNoFault()
    {
        using var h = new Harness();
        h.Grant("MailboxPermissions", SectionGroupSid);
        h.DirectoryReturns(enabled: true, SectionGroupSid);
        using var provider = h.Provider(shareAnswers: true);
        SignIn(provider, Operator(SectionGroupSid));
        var gate = h.Gate(provider);
        var dispatcher = Microsoft.AspNetCore.Components.Dispatcher.CreateDefault();
        var ran = new System.Collections.Concurrent.ConcurrentQueue<string>();

        // As the framework opens a circuit: the handlers' open, on the dispatcher. The tab is then not fresh.
        await dispatcher.InvokeAsync(() => gate.OnCircuitOpenedAsync(null!, Ct)).WaitAsync(TimeSpan.FromSeconds(15), Ct);
        Assert.False(provider.IsFreshForActivity());

        // The root-component add: sent from the dispatcher and awaited there, not moved onto it again.
        var add = gate.CreateInboundActivityHandler(_ =>
        {
            dispatcher.AssertAccess();
            ran.Enqueue("add");
            return Task.CompletedTask;
        });

        // A click, as the hub sends one: from no context, moving itself onto the dispatcher.
        var click = gate.CreateInboundActivityHandler(_ => dispatcher.InvokeAsync(() =>
        {
            dispatcher.AssertAccess();
            ran.Enqueue("click");
        }));

        var arrived = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var added = dispatcher.InvokeAsync(async () =>
        {
            var adding = add(null!);
            arrived.SetResult();
            await adding;
        });
        await arrived.Task.WaitAsync(TimeSpan.FromSeconds(15), Ct);
        var clicked = await SendOffContext(click, "click");
        await Task.WhenAll(added, clicked).WaitAsync(TimeSpan.FromSeconds(15), Ct);

        Assert.Equal(["add", "click"], ran.ToArray());
        Assert.Equal(1, gate.ChecksStarted);
        Assert.False(h.Revocation.IsRevoked);
        Assert.False(h.Notice.IsRaised);
        Assert.DoesNotContain(h.GateLog.Entries, entry => entry.Level >= LogLevel.Warning);
    }

    [Theory(Timeout = 20000)]
    [InlineData("refused")]
    [InlineData("marked")]
    [InlineData("ended")]
    public async Task AnActivityThatArrivedOnAContext_IsNeverRun_WhenTheCheckRefuses_OrTheTabIsMarkedOrEndedBeforeItsTurnThere(
        string what)
    {
        using var h = new Harness();
        h.Grant("MailboxPermissions", SectionGroupSid);
        h.DirectoryReturns(enabled: true, SectionGroupSid);
        var (gate, _) = await OpenedTabAsync(h, Operator(SectionGroupSid));
        using var renderer = new OneThreadContext();
        var ran = new System.Collections.Concurrent.ConcurrentQueue<string>();
        var handler = RecordingWhere(gate, renderer, ran);
        await (await SendOffContext(handler, "first")).WaitAsync(TimeSpan.FromSeconds(15), Ct);

        h.Clock.Advance(h.Options.Interval);
        var (asked, answer) = h.DirectoryAnswersLater();
        var held = await SendOn(renderer, handler, "held");
        await asked.Task.WaitAsync(TimeSpan.FromSeconds(15), Ct);
        using var busy = renderer.Hold();
        await MeanwhileAsync(h, renderer, answer, what, () => ran.Count > 1);
        busy.Set();
        await held.WaitAsync(TimeSpan.FromSeconds(15), Ct);

        Assert.Equal(["first on no context"], ran.ToArray());
        Assert.Empty(renderer.Faults);
    }

    [Theory(Timeout = 20000)]
    [InlineData("refused")]
    [InlineData("marked")]
    [InlineData("ended")]
    public async Task AnActivityHeldOnTheOpenCheck_OnAContext_IsNeverRun_WhenTheCheckRefuses_OrTheTabIsMarkedOrEndedBeforeItsTurnThere(
        string what)
    {
        using var h = new Harness();
        h.Grant("MailboxPermissions", SectionGroupSid);
        var (asked, answer) = h.DirectoryAnswersLater();
        using var provider = h.Provider(shareAnswers: true);
        SignIn(provider, Operator(SectionGroupSid));
        var gate = h.Gate(provider);
        using var renderer = new OneThreadContext();
        var ran = new System.Collections.Concurrent.ConcurrentQueue<string>();

        var held = await SendOn(renderer, RecordingWhere(gate, renderer, ran), "held on the open check");
        await asked.Task.WaitAsync(TimeSpan.FromSeconds(15), Ct);
        using var busy = renderer.Hold();
        await MeanwhileAsync(h, renderer, answer, what, () => !ran.IsEmpty);
        busy.Set();
        await held.WaitAsync(TimeSpan.FromSeconds(15), Ct);

        Assert.Empty(ran);
        Assert.Empty(renderer.Faults);
    }

    // With the context busy: the directory refuses; or it confirms and, once what may run is waiting for the context (or has
    // already run elsewhere), the tab is marked or ended.
    private static async Task MeanwhileAsync(
        Harness h, OneThreadContext renderer, TaskCompletionSource<OperatorDirectoryMembership> answer, string what,
        Func<bool> heldRan)
    {
        if (what == "refused")
        {
            answer.SetResult(Membership(enabled: true, DomainUsersSid));
            return;
        }

        answer.SetResult(Membership(enabled: true, SectionGroupSid));
        await Until(() => renderer.Queued > 0 || heldRan());
        if (what == "marked")
            Assert.True(h.Notice.TryRaise());
        else
            h.Revocation.TryRevoke(CircuitRevocationReason.AccountDisabled);
    }

    [Theory(Timeout = 20000)]
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(true, true)]
    [InlineData(false, true)]
    public async Task AnActivityThatFailsOnTheContextItArrivedOn_FaultsTheGatesTaskWithItsOwnException_AndNothingElse(
        bool thrown, bool onTheOpenHold)
    {
        using var h = new Harness();
        h.Grant("MailboxPermissions", SectionGroupSid);
        using var renderer = new OneThreadContext();
        var failure = new InvalidOperationException("The activity failed (stand-in).");
        CircuitRevocationGate gate;
        TaskCompletionSource<OperatorDirectoryMembership>? answer = null;
        if (onTheOpenHold)
        {
            (_, answer) = h.DirectoryAnswersLater();
            var provider = h.Provider(shareAnswers: true);
            SignIn(provider, Operator(SectionGroupSid));
            gate = h.Gate(provider);
        }
        else
        {
            h.DirectoryReturns(enabled: true, SectionGroupSid);
            (gate, _) = await OpenedTabAsync(h, Operator(SectionGroupSid));
        }

        var failing = gate.CreateInboundActivityHandler(_ => thrown ? throw failure : Task.FromException(failure));
        var held = await SendOn(renderer, failing, "failing");
        if (answer is not null)
        {
            answer.SetResult(Membership(enabled: true, SectionGroupSid));
            await gate.OnCircuitOpenedAsync(null!, Ct);
        }

        Assert.Same(failure, await Assert.ThrowsAsync<InvalidOperationException>(() => held.WaitAsync(TimeSpan.FromSeconds(15), Ct)));

        // The tab goes on: what it sends next runs.
        var ran = new System.Collections.Concurrent.ConcurrentQueue<string>();
        await (await SendOn(renderer, RecordingWhere(gate, renderer, ran), "after")).WaitAsync(TimeSpan.FromSeconds(15), Ct);

        Assert.Equal(["after on the context"], ran.ToArray());
        Assert.Empty(renderer.Faults);
        Assert.False(h.Revocation.IsRevoked);
        Assert.False(h.Notice.IsRaised);
        Assert.DoesNotContain(h.GateLog.Entries, entry => entry.Level >= LogLevel.Warning);
    }

    [Fact(Timeout = 20000)]
    public async Task OnAnEndedTab_EverythingIsDropped()
    {
        using var h = new Harness();
        h.Grant("MailboxPermissions", SectionGroupSid);
        h.DirectoryReturns(enabled: true, SectionGroupSid);
        var (gate, _) = await OpenedTabAsync(h, Operator(SectionGroupSid));
        var ran = new System.Collections.Concurrent.ConcurrentQueue<string>();
        var handler = Recording(gate, ran);
        await Send(handler, "first").WaitAsync(TimeSpan.FromSeconds(15), Ct);

        h.Revocation.TryRevoke(CircuitRevocationReason.AccountDisabled);
        await Send(handler, "fresh but ended").WaitAsync(TimeSpan.FromSeconds(15), Ct);
        h.Clock.Advance(h.Options.Interval);
        await Send(handler, "aged and ended").WaitAsync(TimeSpan.FromSeconds(15), Ct);

        Assert.Equal(["first"], ran.ToArray());
        Assert.Equal(1, gate.ChecksStarted);
    }

    [Fact(Timeout = 20000)]
    public async Task WithTheOffSwitch_NothingOnAnOpenedTabIsHeldOrChecked()
    {
        using var h = new Harness(enabled: false);
        h.Grant("MailboxPermissions", SectionGroupSid);
        var (gate, _) = await OpenedTabAsync(h, Operator(SectionGroupSid));
        var sentinel = Task.FromResult(0);
        var handler = gate.CreateInboundActivityHandler(_ => sentinel);

        Assert.Same(sentinel, handler(null!));
        h.Clock.Advance(h.Options.Interval * 3);
        Assert.Same(sentinel, handler(null!));

        Assert.Equal(0, gate.ChecksStarted);
        Assert.Equal(0, DirectoryCalls(h));
        Assert.False(h.Notice.IsRaised);
        Assert.Empty(h.AuditEvents());
    }

    [Fact(Timeout = 20000)]
    public async Task ATabThatClosesWhileAnActivityWaits_RunsNothingAndAuditsNothing()
    {
        using var h = new Harness();
        h.Grant("MailboxPermissions", SectionGroupSid);
        h.DirectoryReturns(enabled: true, SectionGroupSid);
        var (gate, provider) = await OpenedTabAsync(h, Operator(SectionGroupSid));
        var ran = new System.Collections.Concurrent.ConcurrentQueue<string>();
        var handler = Recording(gate, ran);
        await Send(handler, "first").WaitAsync(TimeSpan.FromSeconds(15), Ct);
        h.Clock.Advance(h.Options.Interval);

        var (asked, answer) = h.DirectoryAnswersLater();
        var activity = Send(handler, "waiting");
        await asked.Task.WaitAsync(TimeSpan.FromSeconds(15), Ct);
        ((IDisposable)provider).Dispose();
        await activity.WaitAsync(TimeSpan.FromSeconds(15), Ct);

        // Nothing to end and no one to audit, but nothing held runs either; the lookup goes on and records.
        Assert.Equal(["first"], ran.ToArray());
        Assert.False(h.Revocation.IsRevoked);
        Assert.False(h.Notice.IsRaised);
        Assert.Empty(h.AuditEvents());

        answer.SetResult(Membership(enabled: true, SectionGroupSid));
        for (var i = 0; i < 150 && h.AccessCheck.UsableAnswerFor(OperatorSid) is null; i++)
            await Task.Delay(100, Ct);
        Assert.NotNull(h.AccessCheck.UsableAnswerFor(OperatorSid));
        Assert.Equal(["first"], ran.ToArray());
    }

    [Fact(Timeout = 20000)]
    public async Task ATabConfirmedOnAnAnswerSinceReplaced_IsNotFresh()
    {
        using var h = new Harness();
        h.Grant("MailboxPermissions", SectionGroupSid);
        h.DirectoryReturns(enabled: true, SectionGroupSid);
        var (gate, provider) = await OpenedTabAsync(h, Operator(SectionGroupSid));
        var ran = new System.Collections.Concurrent.ConcurrentQueue<string>();
        var handler = Recording(gate, ran);
        await Send(handler, "first").WaitAsync(TimeSpan.FromSeconds(15), Ct);
        Assert.True(provider.IsFreshForActivity());

        // Another path read the account a second later, still inside the interval, and the directory no longer shows the
        // group: the tab's confirmation rested on the answer that is no longer the account's.
        h.Clock.Advance(TimeSpan.FromSeconds(1));
        h.AccessCheck.Record(OperatorSid, Membership(enabled: true, DomainUsersSid), h.Clock.GetTimestamp());

        Assert.False(provider.IsFreshForActivity());
        await Send(handler, "after the new answer").WaitAsync(TimeSpan.FromSeconds(15), Ct);

        Assert.Equal(["first"], ran.ToArray());
        Assert.Equal(2, gate.ChecksStarted);
        Assert.Equal(CircuitRevocationReason.MembershipChanged, h.Revocation.Reason);
    }

    [Fact(Timeout = 20000)]
    public async Task ATabHandedAPrincipal_IsNotFresh()
    {
        using var h = new Harness();
        h.Grant("MailboxPermissions", SectionGroupSid);
        h.DirectoryReturns(enabled: true, SectionGroupSid);
        var (gate, provider) = await OpenedTabAsync(h, Operator(SectionGroupSid));
        var ran = new System.Collections.Concurrent.ConcurrentQueue<string>();
        var handler = Recording(gate, ran);
        await Send(handler, "first").WaitAsync(TimeSpan.FromSeconds(15), Ct);
        Assert.True(provider.IsFreshForActivity());

        // A reconnect hands the tab a principal: what it sends next is checked for that one, inside the interval too.
        SignIn(provider, Operator(SectionGroupSid));

        Assert.False(provider.IsFreshForActivity());
        await Send(handler, "after the reconnect").WaitAsync(TimeSpan.FromSeconds(15), Ct);
        Assert.Equal(["first", "after the reconnect"], ran.ToArray());
        Assert.Equal(2, gate.ChecksStarted);
        Assert.True(provider.IsFreshForActivity());
    }

    [Fact(Timeout = 20000)]
    public async Task ACheckUnderWayForAPrincipalSinceReplaced_ConfirmsNothing()
    {
        using var h = new Harness();
        h.Grant("MailboxPermissions", SectionGroupSid, OtherTeamSid);
        h.DirectoryReturns(enabled: true, SectionGroupSid);
        var (gate, provider) = await OpenedTabAsync(h, Operator(SectionGroupSid));
        var ran = new System.Collections.Concurrent.ConcurrentQueue<string>();
        var handler = Recording(gate, ran);
        await Send(handler, "first").WaitAsync(TimeSpan.FromSeconds(15), Ct);
        h.Clock.Advance(h.Options.Interval);

        var (asked, answer) = h.DirectoryAnswersLater();
        var waiting = Send(handler, "waiting");
        await asked.Task.WaitAsync(TimeSpan.FromSeconds(15), Ct);

        // While the old principal's check waits, the tab is handed one that also holds a group the directory does not show.
        SignIn(provider, Operator(SectionGroupSid, OtherTeamSid));
        answer.SetResult(Membership(enabled: true, SectionGroupSid));
        await waiting.WaitAsync(TimeSpan.FromSeconds(15), Ct);

        // The old principal's confirmation released nothing; the new principal was checked, and refused.
        Assert.Equal(["first"], ran.ToArray());
        Assert.Equal(CircuitRevocationReason.MembershipChanged, h.Revocation.Reason);
        Assert.Equal([OtherTeamSid], RemovedSids(Assert.Single(h.AuditEvents()).RootElement));
    }

    // A tab opened for one account, its answer aged out, and the next activity's check held on that account's lookup.
    private static async Task<(MembershipRevalidatingAuthenticationStateProvider Provider, Task Waiting,
        TaskCompletionSource<OperatorDirectoryMembership> OldAnswer, System.Collections.Concurrent.ConcurrentQueue<string> Ran)>
        HeldCheckForTheOldAccountAsync(Harness h)
    {
        h.Grant("MailboxPermissions", SectionGroupSid);
        h.DirectoryReturns(enabled: true, SectionGroupSid);
        var (gate, provider) = await OpenedTabAsync(h, Operator(SectionGroupSid));
        var ran = new System.Collections.Concurrent.ConcurrentQueue<string>();
        var handler = Recording(gate, ran);
        await Send(handler, "first").WaitAsync(TimeSpan.FromSeconds(15), Ct);
        h.Clock.Advance(h.Options.Interval);

        var (asked, answer) = h.DirectoryAnswersLaterFor(OperatorSid);
        var waiting = Send(handler, "waiting");
        await asked.Task.WaitAsync(TimeSpan.FromSeconds(15), Ct);
        return (provider, waiting, answer, ran);
    }

    [Fact(Timeout = 20000)]
    public async Task TheOldAccountRefusedAfterTheHandOver_DoesNotEndTheReplacementsSession()
    {
        using var h = new Harness();
        var (provider, waiting, oldAnswer, ran) = await HeldCheckForTheOldAccountAsync(h);

        // The hand-over completes while the old account's check waits; then the directory says the old account is disabled.
        h.DirectoryReturnsFor(OtherOperatorSid, enabled: true, SectionGroupSid);
        SignIn(provider, OtherOperator(SectionGroupSid));
        oldAnswer.SetResult(Membership(enabled: false, SectionGroupSid));
        await waiting.WaitAsync(TimeSpan.FromSeconds(15), Ct);

        // The old account's "no" counted for nothing: the replacement was checked, confirmed, and what waited ran.
        Assert.Equal(["first", "waiting"], ran.ToArray());
        Assert.False(h.Revocation.IsRevoked);
        Assert.Empty(h.AuditEvents());
        Assert.True(provider.IsFreshForActivity());
    }

    [Fact(Timeout = 20000)]
    public async Task TheOldAccountUnverifiedAfterTheHandOver_RaisesNoNoticeForTheReplacement()
    {
        using var h = new Harness();
        var (provider, waiting, oldAnswer, ran) = await HeldCheckForTheOldAccountAsync(h);

        h.DirectoryReturnsFor(OtherOperatorSid, enabled: true, SectionGroupSid);
        SignIn(provider, OtherOperator(SectionGroupSid));
        oldAnswer.SetException(new InvalidOperationException("The controller did not answer (stand-in)."));
        await waiting.WaitAsync(TimeSpan.FromSeconds(15), Ct);

        Assert.Equal(["first", "waiting"], ran.ToArray());
        Assert.False(h.Notice.IsRaised);
        Assert.Empty(h.AuditEvents());
    }

    [Fact(Timeout = 20000)]
    public async Task ACheckStartedInsideTheHandOver_IsMadeForTheReplacement_AndTheOldAccountsAnswerMakesNothingFresh()
    {
        using var h = new Harness();
        h.Grant("MailboxPermissions", SectionGroupSid);
        h.DirectoryReturns(enabled: true, SectionGroupSid);
        var (gate, provider) = await OpenedTabAsync(h, Operator(SectionGroupSid));
        var ran = new System.Collections.Concurrent.ConcurrentQueue<string>();
        var handler = Recording(gate, ran);
        await Send(handler, "first").WaitAsync(TimeSpan.FromSeconds(15), Ct);

        // The old account's answer is still usable. The activity arrives inside the hand-over, after the tab's principal has
        // moved and before the framework's own state has; the replacement's lookup fails.
        h.Directory.GetMembershipAsync(OtherOperatorSid, AnyDomain, AnyToken).Returns(_ => DirectoryDown());
        Task? sent = null;
        provider.HandingOver = () => sent ??= Send(handler, "inside the hand-over");
        SignIn(provider, OtherOperator(SectionGroupSid));
        provider.HandingOver = null;
        Assert.NotNull(sent);
        await sent.WaitAsync(TimeSpan.FromSeconds(15), Ct);

        Assert.Equal(["first"], ran.ToArray());
        Assert.False(provider.IsFreshForActivity());
        Assert.True(h.Notice.IsRaised);
        Assert.False(h.Revocation.IsRevoked);
    }

    [Fact(Timeout = 20000)]
    public async Task ACheckStartedAfterTheHandOver_AsksForTheReplacementsAccountOnly()
    {
        using var h = new Harness();
        h.Grant("MailboxPermissions", SectionGroupSid);
        h.DirectoryReturns(enabled: true, SectionGroupSid);
        var (gate, provider) = await OpenedTabAsync(h, Operator(SectionGroupSid));
        var ran = new System.Collections.Concurrent.ConcurrentQueue<string>();
        var handler = Recording(gate, ran);
        await Send(handler, "first").WaitAsync(TimeSpan.FromSeconds(15), Ct);

        var (asked, answer) = h.DirectoryAnswersLaterFor(OtherOperatorSid);
        SignIn(provider, OtherOperator(SectionGroupSid));
        var waiting = Send(handler, "after the hand-over");
        await asked.Task.WaitAsync(TimeSpan.FromSeconds(15), Ct);
        Assert.False(waiting.IsCompleted);
        answer.SetResult(Membership(enabled: true, SectionGroupSid));
        await waiting.WaitAsync(TimeSpan.FromSeconds(15), Ct);

        Assert.Equal(["first", "after the hand-over"], ran.ToArray());
        Assert.True(provider.IsFreshForActivity());
        Assert.NotNull(h.AccessCheck.UsableAnswerFor(OtherOperatorSid));
    }

    [Fact(Timeout = 20000)]
    public async Task ATabWithNothingToConfirm_IsNeverFresh()
    {
        using var h = new Harness();
        h.Grant("MailboxPermissions", SectionGroupSid);
        var (gate, provider) = await OpenedTabAsync(h, Operator(UnconsultedGroupSid, DomainUsersSid));
        var ran = new System.Collections.Concurrent.ConcurrentQueue<string>();
        var handler = Recording(gate, ran);

        await Send(handler, "a").WaitAsync(TimeSpan.FromSeconds(15), Ct);
        Assert.False(provider.IsFreshForActivity());
        await Send(handler, "b").WaitAsync(TimeSpan.FromSeconds(15), Ct);

        // Each passes on its own check; none of them reads the directory or makes the tab fresh.
        Assert.Equal(["a", "b"], ran.ToArray());
        Assert.Equal(2, gate.ChecksStarted);
        Assert.False(provider.IsFreshForActivity());
        Assert.Equal(0, DirectoryCalls(h));
        Assert.Empty(h.AccessCheck.RecordedAccountSids);
    }

    [Fact]
    public void TheHarness_DisposesEveryProviderItMade()
    {
        var h = new Harness();
        var made = new[] { h.Provider(), h.Provider(shareAnswers: true) };
        h.Dispose();

        Assert.All(made, provider => Assert.True(provider.IsClosed));
    }

    [Fact(Timeout = 20000)]
    public async Task TheTimersOwnConfirmationOfTheTabsPrincipal_LeavesAMarkedTabMarked_AndWhatItSendsAfterIsDropped()
    {
        using var h = new Harness();
        var (gate, provider, handler, ran, user) = await MarkedTabAsync(h);
        var checks = gate.ChecksStarted;

        Assert.True(await provider.ValidateAsync(user, "Interval", Ct));
        await Send(handler, "after the timer").WaitAsync(TimeSpan.FromSeconds(15), Ct);

        Assert.True(h.Notice.IsRaised);
        Assert.Equal(["first"], ran.ToArray());
        Assert.Equal(checks, gate.ChecksStarted);
    }

    [Fact(Timeout = 20000)]
    public async Task TheTimersRefusalOnAMarkedTab_EndsTheSession_WithItsOneLineOfTriggerInterval()
    {
        using var h = new Harness();
        var (_, provider, _, _, user) = await MarkedTabAsync(h);
        h.DirectoryReturns(enabled: true, DomainUsersSid);

        Assert.False(await provider.ValidateAsync(user, "Interval", Ct));

        Assert.Equal(CircuitRevocationReason.MembershipChanged, h.Revocation.Reason);
        var lines = h.AuditEvents().Select(e => e.RootElement).ToArray();
        Assert.Equal(2, lines.Length);
        Assert.Equal("Unverified", lines[0].GetProperty("reason").GetString());
        Assert.Equal("MembershipChanged", lines[1].GetProperty("reason").GetString());
        Assert.Equal("Interval", lines[1].GetProperty("trigger").GetString());
    }

    [Fact(Timeout = 20000)]
    public async Task TheTimersFallbackToAnOlderAnswer_LeavesTheNoticeUp()
    {
        using var h = new Harness();
        h.Grant("MailboxPermissions", SectionGroupSid);
        h.DirectoryReturns(enabled: true, SectionGroupSid);
        var user = Operator(SectionGroupSid);
        var (_, provider) = await OpenedTabAsync(h, user);
        Assert.True(h.Notice.TryRaise());

        // The read fails; the open check's answer stands in for it.
        h.Directory.GetMembershipAsync(AnySid, AnyDomain, AnyToken).Returns(_ => DirectoryDown());
        Assert.True(await provider.ValidateAsync(user, "Interval", Ct));

        Assert.True(h.Notice.IsRaised);
        Assert.False(h.Revocation.IsRevoked);
    }

    [Fact(Timeout = 20000)]
    public async Task OneDeadlineCoversTheWholeWait_AStateReadThatResolvesLateLeavesTheCheckOnlyWhatIsLeft()
    {
        var timeout = TimeSpan.FromSeconds(3);
        using var h = new Harness(lookupTimeout: timeout);
        h.Grant("MailboxPermissions", SectionGroupSid);
        h.DirectoryReturns(enabled: true, SectionGroupSid);
        var (gate, provider) = await OpenedTabAsync(h, Operator(SectionGroupSid));
        var ran = new System.Collections.Concurrent.ConcurrentQueue<string>();
        var handler = Recording(gate, ran);
        await Send(handler, "first").WaitAsync(TimeSpan.FromSeconds(15), Ct);
        h.Clock.Advance(h.Options.Interval);

        // A hand-over whose state comes late, then a directory that does not answer.
        var state = new TaskCompletionSource<AuthenticationState>(TaskCreationOptions.RunContinuationsAsynchronously);
        ((IHostEnvironmentAuthenticationStateProvider)provider).SetAuthenticationState(state.Task);
        var (asked, _) = h.DirectoryAnswersLater();
        var waited = System.Diagnostics.Stopwatch.StartNew();
        var waiting = Send(handler, "held");
        await Task.Delay(timeout * 0.8, Ct);
        state.SetResult(new AuthenticationState(Operator(SectionGroupSid)));
        await asked.Task.WaitAsync(TimeSpan.FromSeconds(15), Ct);
        await waiting.WaitAsync(TimeSpan.FromSeconds(15), Ct);
        waited.Stop();

        // Ended at the one deadline from the activity's arrival, not a lookup's time after the state came.
        Assert.True(waited.Elapsed < timeout * 1.5, $"The wait took {waited.Elapsed.TotalSeconds:0.0} s.");
        Assert.Equal(["first"], ran.ToArray());
        Assert.True(h.Notice.IsRaised);
        Assert.False(h.Revocation.IsRevoked);
        Assert.Equal("Unverified", Assert.Single(h.AuditEvents()).RootElement.GetProperty("reason").GetString());
    }

    // A principal whose name is one identity's while its account and groups are another's.
    private static ClaimsPrincipal TwoIdentities()
    {
        var named = new ClaimsIdentity("Negotiate", ClaimTypes.Name, ClaimTypes.Role);
        named.AddClaim(new Claim(ClaimTypes.Name, OperatorName));
        var other = new ClaimsIdentity("Negotiate", ClaimTypes.Name, ClaimTypes.Role);
        other.AddClaim(new Claim(ClaimTypes.PrimarySid, OperatorSid));
        other.AddClaim(new Claim(ClaimTypes.GroupSid, SectionGroupSid));
        return new ClaimsPrincipal([named, other]);
    }

    [Fact(Timeout = 20000)]
    public async Task AnOpenedTabHandedAnUnauthenticatedPrincipal_RunsNothingItSends()
    {
        using var h = new Harness();
        h.Grant("MailboxPermissions", SectionGroupSid);
        h.DirectoryReturns(enabled: true, SectionGroupSid);
        var (gate, provider) = await OpenedTabAsync(h, Operator(SectionGroupSid));
        var ran = new System.Collections.Concurrent.ConcurrentQueue<string>();
        var handler = Recording(gate, ran);
        await Send(handler, "first").WaitAsync(TimeSpan.FromSeconds(15), Ct);

        SignIn(provider, new ClaimsPrincipal(new ClaimsIdentity()));
        await Send(handler, "anonymous").WaitAsync(TimeSpan.FromSeconds(15), Ct);

        // Never confirmed: what it sent is not run, nothing is ended, and the notice is up.
        Assert.Equal(["first"], ran.ToArray());
        Assert.False(h.Revocation.IsRevoked);
        Assert.True(h.Notice.IsRaised);
        Assert.False(provider.IsFreshForActivity());
        Assert.Equal("Unverified", Assert.Single(h.AuditEvents()).RootElement.GetProperty("reason").GetString());
    }

    [Fact(Timeout = 20000)]
    public async Task AnOpenedTabHandedAPrincipalOfTwoIdentities_RunsNothingOnTheOtherIdentitysAnswer()
    {
        using var h = new Harness();
        h.Grant("MailboxPermissions", SectionGroupSid);
        h.DirectoryReturns(enabled: true, SectionGroupSid);
        var (gate, provider) = await OpenedTabAsync(h, Operator(SectionGroupSid));
        var ran = new System.Collections.Concurrent.ConcurrentQueue<string>();
        var handler = Recording(gate, ran);
        await Send(handler, "first").WaitAsync(TimeSpan.FromSeconds(15), Ct);

        // The other identity's account has a usable answer that would confirm it.
        SignIn(provider, TwoIdentities());
        await Send(handler, "two identities").WaitAsync(TimeSpan.FromSeconds(15), Ct);

        Assert.Equal(["first"], ran.ToArray());
        Assert.False(h.Revocation.IsRevoked);
        Assert.True(h.Notice.IsRaised);
        Assert.False(provider.IsFreshForActivity());
    }

    [Fact(Timeout = 20000)]
    public async Task TheSessionComparison_ConfirmsNothingForAPrincipalOfTwoIdentities()
    {
        using var h = new Harness();
        h.Grant("MailboxPermissions", SectionGroupSid);
        h.AccessCheck.Record(OperatorSid, Membership(enabled: true, SectionGroupSid), h.Clock.GetTimestamp());

        var result = await h.AccessCheck.CheckAsync(TwoIdentities(), new HashSet<AuthorizationGrant>(), "test", Ct);

        Assert.Equal(AccessCheckOutcome.Unverified, result.Outcome);
    }

    [Fact(Timeout = 20000)]
    public async Task TheCircuitOpenCheck_EndsAPrincipalOfTwoIdentities()
    {
        using var h = new Harness();
        h.Grant("MailboxPermissions", SectionGroupSid);
        h.DirectoryReturns(enabled: true, SectionGroupSid);
        var provider = h.Provider(shareAnswers: true);
        SignIn(provider, TwoIdentities());

        Assert.False(await provider.CheckAtCircuitOpenAsync());
        Assert.Equal(CircuitRevocationReason.LookupFailed, h.Revocation.Reason);
        Assert.Equal(0, DirectoryCalls(h));
    }

    [Fact(Timeout = 20000)]
    public async Task WithTheSwitchOnAndAProviderThatIsNotThisApps_NothingRuns()
    {
        using var h = new Harness();
        var gate = h.Gate(Substitute.For<AuthenticationStateProvider>());
        var ran = new System.Collections.Concurrent.ConcurrentQueue<string>();
        var handler = Recording(gate, ran);

        await Send(handler, "before it opened").WaitAsync(TimeSpan.FromSeconds(15), Ct);
        await gate.OnCircuitOpenedAsync(null!, Ct);
        await Send(handler, "after it opened").WaitAsync(TimeSpan.FromSeconds(15), Ct);

        Assert.Empty(ran);
        Assert.Equal(0, gate.ChecksStarted);
    }

    [Fact]
    public void TheAccessNotice_IsOneNoteOfThreeSentencesUnder350Characters()
    {
        var message = CircuitAccessNotice.Message;

        Assert.Equal(
            "Access could not be verified with Active Directory just now. Reload the page to continue. "
            + "Work already started on this page may still be running, and reloading can stop it - check what it changed "
            + "before repeating it.",
            message);
        Assert.True(message.Length < 350);
        var sentences = message.Split(". ", StringSplitOptions.None);
        Assert.Equal(3, sentences.Length);
        Assert.Equal(3, message.Count(c => c == '.'));
        Assert.Contains("Reload the page to continue", sentences);
        Assert.DoesNotContain("not carried out", message, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("Try again", message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void TheAccessNotice_IsRaisedOnce_AndNothingTakesItDown()
    {
        var notice = new CircuitAccessNotice();
        var changes = 0;
        notice.Changed += () => changes++;

        Assert.True(notice.TryRaise());
        Assert.False(notice.TryRaise());

        Assert.True(notice.IsRaised);
        Assert.Equal(1, changes);

        // Its only members: the flag, the one way to raise it, and the event. No member can lower it.
        var members = typeof(CircuitAccessNotice)
            .GetMembers(System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic
                | System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.DeclaredOnly)
            .OfType<System.Reflection.MethodInfo>()
            .Select(method => method.Name)
            .Order(StringComparer.Ordinal)
            .ToArray();
        Assert.Equal(["TryRaise", "add_Changed", "get_IsRaised", "remove_Changed"], members);
    }

    [Fact]
    public void TheAccessNoticeObject_IsNeitherMarkedNorRegisteredForCircuitStatePersistence()
    {
        var all = System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic
            | System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Static;
        var attributes = typeof(CircuitAccessNotice).GetCustomAttributes(inherit: true)
            .Concat(typeof(CircuitAccessNotice).GetMembers(all).SelectMany(member => member.GetCustomAttributes(inherit: true)));

        Assert.DoesNotContain(attributes, attribute => attribute.GetType().Name.StartsWith("PersistentState", StringComparison.Ordinal));
        Assert.DoesNotContain("RegisterPersistentService", ProgramCode(), StringComparison.Ordinal);
    }

#pragma warning disable BL0006 // the render tree is read as the renderer reads it
    // A component's own render tree - its BuildRenderTree into a builder, checked as the renderer checks it - written out as
    // markup: elements with their attributes, text and markup as they are, a child component as an empty element of its type
    // name. An attribute holding anything but text or true (an event handler) is written with its type name.
    private static string RenderedMarkup(Microsoft.AspNetCore.Components.IComponent component)
    {
        using var builder = new Microsoft.AspNetCore.Components.Rendering.RenderTreeBuilder();
        component.GetType().GetMethod("BuildRenderTree", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
            .Invoke(component, [builder]);
        (typeof(Microsoft.AspNetCore.Components.Rendering.RenderTreeBuilder)
                .GetMethod("AssertTreeIsValid", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)
            ?? throw new InvalidOperationException("RenderTreeBuilder.AssertTreeIsValid not found - this test is stale"))
            .Invoke(builder, [component]);
        var frames = builder.GetFrames();
        var markup = new System.Text.StringBuilder();
        Write(frames.Array.Take(frames.Count).ToArray(), 0, frames.Count, markup);
        return markup.ToString();

        static void Write(Microsoft.AspNetCore.Components.RenderTree.RenderTreeFrame[] all, int from, int to, System.Text.StringBuilder markup)
        {
            for (var i = from; i < to;)
            {
                var frame = all[i];
                switch (frame.FrameType)
                {
                    case Microsoft.AspNetCore.Components.RenderTree.RenderTreeFrameType.Element:
                        var end = i + frame.ElementSubtreeLength;
                        var j = i + 1;
                        markup.Append('<').Append(frame.ElementName);
                        for (; j < end && all[j].FrameType == Microsoft.AspNetCore.Components.RenderTree.RenderTreeFrameType.Attribute; j++)
                        {
                            switch (all[j].AttributeValue)
                            {
                                case false:
                                    break;
                                case true:
                                    markup.Append(' ').Append(all[j].AttributeName);
                                    break;
                                case string text:
                                    markup.Append(' ').Append(all[j].AttributeName).Append("=\"").Append(text).Append('"');
                                    break;
                                case var other:
                                    markup.Append(' ').Append(all[j].AttributeName).Append("=\"{").Append(other?.GetType().Name).Append("}\"");
                                    break;
                            }
                        }

                        markup.Append('>');
                        Write(all, j, end, markup);
                        markup.Append("</").Append(frame.ElementName).Append('>');
                        i = end;
                        break;
                    case Microsoft.AspNetCore.Components.RenderTree.RenderTreeFrameType.Text:
                        markup.Append(frame.TextContent);
                        i++;
                        break;
                    case Microsoft.AspNetCore.Components.RenderTree.RenderTreeFrameType.Markup:
                        markup.Append(frame.MarkupContent);
                        i++;
                        break;
                    case Microsoft.AspNetCore.Components.RenderTree.RenderTreeFrameType.Component:
                        markup.Append('<').Append(frame.ComponentType.Name).Append("></").Append(frame.ComponentType.Name).Append('>');
                        i += frame.ComponentSubtreeLength;
                        break;
                    case Microsoft.AspNetCore.Components.RenderTree.RenderTreeFrameType.Region:
                        Write(all, i + 1, i + frame.RegionSubtreeLength, markup);
                        i += frame.RegionSubtreeLength;
                        break;
                    default:
                        i++;
                        break;
                }
            }
        }
    }
#pragma warning restore BL0006

    [Fact]
    public void TheLayoutAsTheServerFirstDrawsIt_CarriesTheNoticeHidden_WithItsWordsAndAPlainFullLoadReload()
    {
        var layout = RenderedMarkup(new ExchangeAdminWeb.Components.Layout.MainLayout());

        var notice = Regex.Match(layout, @"<div id=""access-unverified""(?<attributes>[^>]*)>(?<inside>.*?)</div>\s*</div>", RegexOptions.Singleline);
        Assert.True(notice.Success, "The layout does not draw the access notice.");
        Assert.Matches(new Regex(@"(^|\s)hidden(\s|$)"), notice.Groups["attributes"].Value);
        Assert.Contains(CircuitAccessNotice.Message, notice.Groups["inside"].Value, StringComparison.Ordinal);

        var reload = Regex.Match(notice.Groups["inside"].Value, @"<a (?<attributes>[^>]*)>Reload</a>");
        Assert.True(reload.Success, "The notice has no Reload link.");
        Assert.Contains("data-enhance-nav=\"false\"", reload.Groups["attributes"].Value, StringComparison.Ordinal);
        Assert.DoesNotMatch(new Regex(@"(^|\s)on\w+="), reload.Groups["attributes"].Value);
        Assert.DoesNotContain("{", reload.Groups["attributes"].Value, StringComparison.Ordinal);

        // Drawn by the layout itself, after the page's content and the ended-session island, inside neither: the page's
        // content is what the script blocks, and that content is the layout's app shell.
        Assert.Contains("<div class=\"app-shell\"", layout, StringComparison.Ordinal);
        Assert.True(notice.Index > layout.IndexOf("<SessionEndedNotice>", StringComparison.Ordinal));
        Assert.True(layout.IndexOf("<SessionEndedNotice>", StringComparison.Ordinal) > layout.IndexOf("<div class=\"app-shell\"", StringComparison.Ordinal));
    }

    [Fact]
    public void TheSessionEndedNotice_DrawsNoAccessNotice()
    {
        var notice = new ExchangeAdminWeb.Components.Shared.SessionEndedNotice();
        var type = notice.GetType();
        var all = System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Public;
        Assert.DoesNotContain(type.GetProperties(all), property => property.PropertyType == typeof(CircuitAccessNotice));
        Assert.DoesNotContain(type.GetFields(all), field => field.FieldType == typeof(CircuitAccessNotice));

        type.GetProperty("Revocation", all)!.SetValue(notice, new CircuitRevocation());
        var markup = RenderedMarkup(notice);

        Assert.DoesNotContain(CircuitAccessNotice.Message, markup, StringComparison.Ordinal);
        Assert.DoesNotContain("access-unverified", markup, StringComparison.Ordinal);
    }

    [Fact]
    public void TheRootDocumentAsTheServerRendersIt_DefinesTheFunctionTheServerCalls_UnderExactlyThatName()
    {
        var app = new ExchangeAdminWeb.Components.App();
        typeof(ExchangeAdminWeb.Components.App)
            .GetProperty("Configuration", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Public)!
            .SetValue(app, new ConfigurationBuilder().Build());

        var document = RenderedMarkup(app);
        var defined = Regex.Matches(document, @"<script>(?<code>.*?)</script>", RegexOptions.Singleline)
            .SelectMany(script => Regex.Matches(script.Groups["code"].Value, @"window\[\s*'(?<name>[^']+)'\s*\]\s*=\s*function\b"))
            .Select(definition => definition.Groups["name"].Value)
            .ToArray();

        Assert.Contains(CircuitAccessNotice.ScriptFunction, defined);
    }

    // This holds the TEXT of the browser function's steps in the document and layout the server renders, not what a browser
    // does with them: the project has no browser test runner, and the behaviour is the dev check's (plan, section 14).
    [Fact]
    public void TheNoticesScriptAndStyle_AsTheServerRendersThem_CarryEveryStepOfTheBlock_TextNotBehaviour()
    {
        var app = new ExchangeAdminWeb.Components.App();
        typeof(ExchangeAdminWeb.Components.App)
            .GetProperty("Configuration", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Public)!
            .SetValue(app, new ConfigurationBuilder().Build());
        var definition = $"window['{CircuitAccessNotice.ScriptFunction}'] = function";
        var script = Squash(Assert.Single(
            Regex.Matches(RenderedMarkup(app), @"<script>(?<code>.*?)</script>", RegexOptions.Singleline)
                .Select(match => match.Groups["code"].Value),
            code => code.Contains(definition, StringComparison.Ordinal)));

        // The page's scroll area is found, everything in it and around it is made inert, and it is not.
        Assert.Contains("var scroller = content.querySelector('article.content');", script, StringComparison.Ordinal);
        Assert.Contains("if (!element.hasAttribute('inert')) { element.setAttribute('inert', ''); }", script, StringComparison.Ordinal);
        Assert.Contains(
            "for (var child = scroller.firstElementChild; child; child = child.nextElementSibling) { block(child); }",
            script, StringComparison.Ordinal);
        Assert.Contains("if (sibling !== node) { block(sibling); }", script, StringComparison.Ordinal);
        Assert.Contains("content.classList.add('access-blocked')", script, StringComparison.Ordinal);

        // The notice is shown, its Reload points at this page, and the block is kept through every rewrite of the page.
        Assert.Contains("notice.removeAttribute('hidden');", script, StringComparison.Ordinal);
        Assert.Contains("var here = window.location.href.split('#')[0];", script, StringComparison.Ordinal);
        Assert.Contains("reload.setAttribute('href', here);", script, StringComparison.Ordinal);
        Assert.Contains(
            "new MutationObserver(apply).observe(document.body, { childList: true, subtree: true, attributes: true, "
            + "attributeFilter: ['inert', 'hidden', 'class', 'href'] });",
            script, StringComparison.Ordinal);
        Assert.Contains("window.Blazor.addEventListener('enhancedload', apply);", script, StringComparison.Ordinal);

        // The layout draws the scroll area the script looks for, and the notice under the stylesheet's scope, whose rule
        // keeps it hidden until the script unhides it.
        var layout = RenderedMarkup(new ExchangeAdminWeb.Components.Layout.MainLayout());
        Assert.Matches(new Regex(@"<article [^>]*class=""content(\s[^""]*)?"""), layout);
        Assert.Matches(new Regex(@"<div id=""access-unverified"" class=""access-unverified""[^>]* b-[a-z0-9]{10}[\s>]"), layout);
        var css = Squash(File.ReadAllText(Path.Combine(RepoRoot(), "Components", "Layout", "MainLayout.razor.css")));
        Assert.Contains(".access-unverified[hidden] { display: none; }", css, StringComparison.Ordinal);
    }

    [Fact]
    public void ProgramCs_RegistersTheAccessNoticePerCircuit() =>
        Assert.Contains("builder.Services.AddScoped<CircuitAccessNotice>();", ProgramCode(), StringComparison.Ordinal);

    // ------------------------------------------------------------------ the off-switch

    [Fact]
    public async Task DisabledRevalidation_NeverLooksUpAndNeverRevokes()
    {
        using var h = new Harness(enabled: false);
        h.Grant("MailboxPermissions", SectionGroupSid);

        // Enabled, this answer would revoke the circuit at once.
        h.DirectoryReturns(enabled: true, DomainUsersSid);
        using var provider = h.Provider();
        var principal = Operator(SectionGroupSid);
        ((IHostEnvironmentAuthenticationStateProvider)provider).SetAuthenticationState(
            Task.FromResult(new AuthenticationState(principal)));

        Assert.True(await provider.ValidateAsync(principal, "Interval", Ct));
        await provider.CheckAtCircuitOpenAsync();

        Assert.False(h.Revocation.IsRevoked);
        Assert.Same(principal, (await provider.GetAuthenticationStateAsync()).User);
        _ = h.Directory.DidNotReceive().GetMembershipAsync(AnySid, AnyDomain, AnyToken);
        h.Directory.DidNotReceiveWithAnyArgs().TranslateGroupName(default!);
        Assert.Empty(h.AuditEvents());
    }

    [Fact]
    public void DisabledRevalidation_IsReportedAtStartupWithOneWarningAndOneAuditLine()
    {
        using var h = new Harness(enabled: false);
        var log = new WarningLog();

        Assert.True(MembershipRevalidatingAuthenticationStateProvider.ReportIfDisabled(h.Options, h.Audit, log));

        var warning = Assert.Single(log.Warnings);
        Assert.Contains("revalidation is disabled by configuration", warning, StringComparison.Ordinal);
        Assert.Contains("Authentication:RevalidationEnabled", warning, StringComparison.Ordinal);

        // The audit trail shows the gap, in the same action as the revocations it stands in for.
        var audit = Assert.Single(h.AuditEvents()).RootElement;
        Assert.Equal("SessionRevalidation", audit.GetProperty("action").GetString());
        Assert.Equal("Authentication", audit.GetProperty("category").GetString());
        Assert.Equal("Disabled", audit.GetProperty("reason").GetString());
        Assert.Equal("Startup", audit.GetProperty("trigger").GetString());
        Assert.Equal("Failed", audit.GetProperty("result").GetString());
        Assert.Equal("Authentication:RevalidationEnabled", audit.GetProperty("target").GetString());
        Assert.Equal("System", audit.GetProperty("user").GetString());
        Assert.Contains("disabled by configuration", audit.GetProperty("error").GetString(), StringComparison.Ordinal);
    }

    [Fact]
    public void DisabledRevalidation_SaysThatNothingReChecksMembership_NotEvenAReload()
    {
        // aud-a29h. Both lines said a removed operator kept their access "until it is reloaded". With
        // the switch off nothing consults the directory - no tab, no reload, no page request (aud-a29g) -
        // and under Kerberos a reload brings back the ticket's groups, so that told an operator turning
        // revalidation off during an incident that a reload would cut someone off. Written out here, not
        // read from the provider's constant, so changing the constant cannot pass this.
        const string consequence =
            "Nothing re-checks an operator's group membership against the directory - not an open tab, not a "
            + "reload, not a page request. An operator removed from an AD group, or disabled, keeps the access "
            + "their Windows sign-in carries: under Kerberos every reload and page request brings back the same "
            + "groups until their ticket is renewed or expires, and a tab already open keeps its access until it "
            + "is closed or the app restarts.";

        using var h = new Harness(enabled: false);
        var log = new WarningLog();
        MembershipRevalidatingAuthenticationStateProvider.ReportIfDisabled(h.Options, h.Audit, log);

        Assert.Equal(
            "Revocation revalidation is disabled by configuration (Authentication:RevalidationEnabled = false). " + consequence,
            Assert.Single(log.Warnings));
        Assert.Equal(
            "Revocation revalidation is disabled by configuration. " + consequence,
            Assert.Single(h.AuditEvents()).RootElement.GetProperty("error").GetString());
    }

    [Fact]
    public void Readme_SaysTheOffSwitchLeavesEveryReloadAndPageRequestUnchecked()
    {
        // aud-a29h, the README half: the old bullet said removed operators "keep their open tabs until
        // they reload".
        var readme = Squash(File.ReadAllText(Path.Combine(RepoRoot(), "README.md")));

        Assert.DoesNotContain("until they reload", readme, StringComparison.Ordinal);
        Assert.Contains(
            "Nothing then re-checks an operator's group membership against the directory - not an open tab, not a "
            + "reload, not a page request - so an operator removed from an AD group, or disabled, keeps the access "
            + "their Windows sign-in carries: under Kerberos every reload and page request brings back the same "
            + "groups until their ticket is renewed or expires, and a tab already open keeps its access until it "
            + "is closed or the app restarts.",
            readme,
            StringComparison.Ordinal);
    }

    [Fact]
    public void EnabledRevalidation_ReportsNothingAtStartup()
    {
        using var h = new Harness();
        var log = new WarningLog();

        Assert.False(MembershipRevalidatingAuthenticationStateProvider.ReportIfDisabled(h.Options, h.Audit, log));

        Assert.Empty(log.Warnings);
        Assert.Empty(h.AuditEvents());
    }

    [Fact]
    public void RevalidationIsOnUnlessSaidOtherwise() =>
        Assert.True(new CircuitRevalidationOptions(TimeSpan.FromMinutes(5), TimeSpan.FromSeconds(60)).Enabled);

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void TheOffSwitchDefaultsToOn(string? configured) =>
        Assert.True(CircuitRevalidationSettings.ResolveEnabled(configured));

    [Theory]
    [InlineData("false", false)]
    [InlineData("False", false)]
    [InlineData("FALSE", false)]
    [InlineData("true", true)]
    [InlineData(" True ", true)]
    public void TheOffSwitchReadsTrueAndFalse(string configured, bool expected) =>
        Assert.Equal(expected, CircuitRevalidationSettings.ResolveEnabled(configured));

    [Theory]
    [InlineData("no")]
    [InlineData("0")]
    [InlineData("off")]
    public void AnUnreadableOffSwitchIsRefused(string configured)
    {
        // Refused rather than guessed: either guess is wrong for someone, and the safe one (on)
        // would silently ignore an operator who meant to switch it off during an incident.
        var ex = Assert.Throws<InvalidOperationException>(() => CircuitRevalidationSettings.ResolveEnabled(configured));
        Assert.Contains("Authentication:RevalidationEnabled", ex.Message, StringComparison.Ordinal);
    }

    // ------------------------------------------------------------------ the interval

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void TheIntervalDefaultsToFiveMinutes(string? configured) =>
        Assert.Equal(TimeSpan.FromMinutes(5), CircuitRevalidationSettings.ResolveInterval(configured));

    [Theory]
    [InlineData("00:00:30", 30)]
    [InlineData("00:05:00", 300)]
    [InlineData("01:00:00", 3600)]
    public void AnIntervalWithinBoundsIsTaken(string configured, int seconds) =>
        Assert.Equal(TimeSpan.FromSeconds(seconds), CircuitRevalidationSettings.ResolveInterval(configured));

    [Theory]
    [InlineData("00:00:29")]
    [InlineData("00:00:05")]
    [InlineData("00:00:00")]
    public void TheIntervalFloorIsEnforced(string configured)
    {
        var ex = Assert.Throws<InvalidOperationException>(() => CircuitRevalidationSettings.ResolveInterval(configured));
        Assert.Contains("minimum", ex.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("01:00:01")]
    [InlineData("5")]
    public void TheIntervalCeilingIsEnforced(string configured)
    {
        var ex = Assert.Throws<InvalidOperationException>(() => CircuitRevalidationSettings.ResolveInterval(configured));
        Assert.Contains("maximum", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void AnUnparseableIntervalIsRefused() =>
        Assert.Throws<InvalidOperationException>(() => CircuitRevalidationSettings.ResolveInterval("five minutes"));

    // ------------------------------------------------------------------ wiring

    [Fact]
    public void ProgramCs_RegistersTheRevalidatingProviderAndTheGate()
    {
        var program = Squash(ProgramCode());

        const string provider =
            "AddScoped<Microsoft.AspNetCore.Components.Authorization.AuthenticationStateProvider, MembershipRevalidatingAuthenticationStateProvider>()";
        const string gate =
            "AddScoped<Microsoft.AspNetCore.Components.Server.Circuits.CircuitHandler, CircuitRevocationGate>()";

        var interactive = program.IndexOf(".AddInteractiveServerComponents()", StringComparison.Ordinal);
        var registration = program.IndexOf(provider, StringComparison.Ordinal);

        Assert.True(interactive >= 0, "AddInteractiveServerComponents() is gone from Program.cs.");
        Assert.True(registration > interactive,
            "The revalidating provider must be registered after AddInteractiveServerComponents(), which "
            + "registers the framework's non-revalidating default.");
        Assert.Contains(gate, program, StringComparison.Ordinal);
        Assert.Matches(
            new Regex(@"CircuitRevalidationSettings\.ResolveInterval\(\s*builder\.Configuration\[CircuitRevalidationSettings\.IntervalKey\]\s*\)"),
            program);

        // Nothing registered afterwards can take its place.
        Assert.Single(Regex.Matches(program, @"\bAuthenticationStateProvider\s*[,>]"));

        // Negotiate and the group handler are untouched.
        Assert.Contains("AddAuthentication(NegotiateDefaults.AuthenticationScheme) .AddNegotiate()", program, StringComparison.Ordinal);
        Assert.Contains("AddSingleton<IAuthorizationHandler, GroupAuthorizationHandler>()", program, StringComparison.Ordinal);
    }

    [Fact]
    public void ProgramCs_ResolvesTheOffSwitchAndReportsItAtStartup()
    {
        var program = ProgramCode();

        Assert.Matches(
            new Regex(@"revalidationEnabled\s*=\s*CircuitRevalidationSettings\.ResolveEnabled\(\s*builder\.Configuration\[CircuitRevalidationSettings\.EnabledKey\]\s*\)"),
            program);
        Assert.Matches(
            new Regex(@"new CircuitRevalidationOptions\(\s*revalidationInterval,\s*CircuitRevalidationSettings\.LookupTimeout,\s*revalidationEnabled\s*\)"),
            program);

        // Reported once the app is built - the audit service exists only then - and before it
        // serves anything, so the gap is on record before the first request it affects.
        var built = program.IndexOf("builder.Build()", StringComparison.Ordinal);
        var report = program.IndexOf("MembershipRevalidatingAuthenticationStateProvider.ReportIfDisabled(", StringComparison.Ordinal);
        var run = program.IndexOf("app.Run()", StringComparison.Ordinal);

        Assert.True(built >= 0 && run > built, "Program.cs no longer builds and runs the app where expected.");
        Assert.True(report > built && report < run,
            "The disabled switch must be reported at startup: after builder.Build(), before app.Run().");
    }

    [Fact]
    public void ProgramCs_RefusesStaticGroupsThatCannotBeRevalidatedBeforeTheAppIsBuilt()
    {
        var program = ProgramCode();

        var call = Regex.Match(
            program,
            @"CircuitRevalidationSettings\.EnsureStaticGroupsCanBeRevalidated\(\s*revalidationEnabled,\s*allowedGroups,\s*adminGroups,\s*new OperatorMembershipDirectory\(\)\.TranslateGroupName\s*\)");
        Assert.True(call.Success, "Program.cs no longer validates the static groups for revalidation at startup.");

        // Inside the block whose InvalidOperationException is logged as fatal and rethrown, after the
        // switch is resolved, and before the app is built - so a refused configuration never serves.
        var resolved = program.IndexOf("CircuitRevalidationSettings.ResolveEnabled(", StringComparison.Ordinal);
        var fatal = program.IndexOf("catch (InvalidOperationException ex)", resolved, StringComparison.Ordinal);
        var built = program.IndexOf("builder.Build()", StringComparison.Ordinal);
        Assert.True(resolved >= 0 && call.Index > resolved && call.Index < fatal && fatal < built,
            "The static-group check must run after the switch is resolved, inside the fatal block, before builder.Build().");
        Assert.Contains("Log.Fatal(ex.Message);", program.Substring(fatal, 120), StringComparison.Ordinal);
    }

    [Fact]
    public void TheContainer_ResolvesTheRevalidatingProviderOverTheFrameworkDefault()
    {
        var services = new ServiceCollection();
        services.AddLogging();

        // What AddInteractiveServerComponents() registers, then the Program.cs registrations.
        services.TryAddScoped<AuthenticationStateProvider, ServerAuthenticationStateProvider>();
        services.TryAddScoped(_ => Substitute.For<Microsoft.JSInterop.IJSRuntime>());
        services.AddSingleton(new CircuitRevalidationOptions(TimeSpan.FromMinutes(5), TimeSpan.FromSeconds(60)));
        services.AddSingleton(Substitute.For<IOperatorMembershipDirectory>());
        services.AddSingleton<SectionAccessService>(_ => null!);
        services.AddSingleton<ModuleAdminService>(_ => null!);
        services.AddSingleton<AuditService>(_ => null!);
        services.AddScoped<ClientInfoService>();
        services.AddSingleton<AuthorizationGroupInventory>();
        services.AddSingleton<CircuitMembershipRevalidator>();
        services.AddSingleton<OperatorAccessCheck>();
        services.AddScoped<CircuitRevocation>();
        services.AddScoped<CircuitAccessNotice>();
        services.AddScoped<AuthenticationStateProvider, MembershipRevalidatingAuthenticationStateProvider>();
        services.AddScoped<CircuitHandler, CircuitRevocationGate>();

        using var root = services.BuildServiceProvider(new ServiceProviderOptions
        {
            ValidateOnBuild = true,
            ValidateScopes = true,
        });
        using var circuit = root.CreateScope();

        Assert.IsType<MembershipRevalidatingAuthenticationStateProvider>(
            circuit.ServiceProvider.GetRequiredService<AuthenticationStateProvider>());
        Assert.Single(circuit.ServiceProvider.GetServices<CircuitHandler>().OfType<CircuitRevocationGate>());

        // One revocation per circuit, shared by the provider that sets it and the gate that reads it.
        using var other = root.CreateScope();
        Assert.NotSame(
            circuit.ServiceProvider.GetRequiredService<CircuitRevocation>(),
            other.ServiceProvider.GetRequiredService<CircuitRevocation>());

        // One access notice per circuit too, raised by that circuit's provider and read by that circuit's gate only.
        Assert.NotSame(
            circuit.ServiceProvider.GetRequiredService<CircuitAccessNotice>(),
            other.ServiceProvider.GetRequiredService<CircuitAccessNotice>());
    }

    [Fact]
    public void TheContainer_BuildsTheMembershipDirectoryWithItsLog()
    {
        // The directory also has a constructor without a log, which Program.cs uses before there is a container. Built
        // by the container it takes the one with a log: that is where a failed attempt names its domain controller.
        // The app's own container exists only inside Program, whose registrations run with the rest of start-up - the
        // config database, the directory migration, the warm-up - so it cannot be built here without starting the app.
        // The registration is therefore read from Program's source, and made again below exactly as it is written.
        Assert.Contains(
            "AddSingleton<IOperatorMembershipDirectory, OperatorMembershipDirectory>()", Squash(ProgramCode()), StringComparison.Ordinal);

        var factory = Substitute.For<ILoggerFactory>();
        factory.CreateLogger(Arg.Any<string>()).Returns(NullLogger.Instance);
        var services = new ServiceCollection();
        services.AddSingleton(factory);
        services.AddSingleton(typeof(ILogger<>), typeof(Logger<>));
        services.AddSingleton<IOperatorMembershipDirectory, OperatorMembershipDirectory>();
        using var root = services.BuildServiceProvider();

        // Building it opens no directory session: one is opened per attempt of a read, and none is made here.
        Assert.IsType<OperatorMembershipDirectory>(root.GetRequiredService<IOperatorMembershipDirectory>());
        factory.Received(1).CreateLogger(typeof(OperatorMembershipDirectory).FullName!);
    }

    [Fact]
    public void TheLayout_RendersTheSessionEndedNoticeOnEveryPage()
    {
        var layout = File.ReadAllText(Path.Combine(RepoRoot(), "Components", "Layout", "MainLayout.razor"));
        var notice = layout.IndexOf("<SessionEndedNotice", StringComparison.Ordinal);

        Assert.True(notice >= 0, "MainLayout no longer renders <SessionEndedNotice />.");

        // Outside every AuthorizeView: the layout is rendered statically, so a view's verdict is
        // the request's, and the notice must not depend on it.
        Assert.True(notice > layout.LastIndexOf("</AuthorizeView>", StringComparison.Ordinal),
            "The notice must sit outside the layout's AuthorizeView blocks.");
    }

    [Fact]
    public void TheNotice_IsAnInteractiveIslandThatReloadsInFull()
    {
        var notice = File.ReadAllText(Path.Combine(RepoRoot(), "Components", "Shared", "SessionEndedNotice.razor"));

        // Without a render mode it renders once, statically, and can never show.
        Assert.Contains("@rendermode InteractiveServer", notice, StringComparison.Ordinal);
        Assert.Contains("@inject CircuitRevocation Revocation", notice, StringComparison.Ordinal);
        Assert.Contains("[CascadingParameter]", notice, StringComparison.Ordinal);
        Assert.Contains("Task<AuthenticationState>", notice, StringComparison.Ordinal);
        Assert.Contains("SessionEndedMessages.For(reason)", notice, StringComparison.Ordinal);

        // A full load, so the browser re-authenticates; an enhanced navigation would try to reuse
        // the revoked circuit.
        Assert.Matches(new Regex(@"<a [^>]*data-enhance-nav=""false""[^>]*>Reload</a>"), notice);
        Assert.DoesNotContain("@onclick", notice, StringComparison.Ordinal);
    }

    [Fact]
    public void EveryReasonHasItsOwnPlainMessage()
    {
        var messages = Enum.GetValues<CircuitRevocationReason>().Select(SessionEndedMessages.For).ToList();

        Assert.Equal(messages.Count, messages.Distinct(StringComparer.Ordinal).Count());
        Assert.All(messages, m => Assert.Contains("Active Directory", m, StringComparison.Ordinal));
        Assert.Contains("Reload", SessionEndedMessages.ReloadAdvice, StringComparison.Ordinal);
    }

    // ------------------------------------------------------------------ helpers

    // ------------------------------------------------------------------ kd-90: a disposed Windows identity

    // kd-90, the dev log of 2026-10-30 09:45:36. The circuit's WindowsIdentity had had its token disposed with the request
    // that carried it; the check revoked, then read the identity's name for the warning, the read threw
    // ObjectDisposedException, and the circuit was signed out with no warning line and no audit row. The identity here
    // throws on every read once disposed, as that one did, and it was handed to the circuit while its request was alive.
    [Fact]
    public async Task ADisposedIdentity_IsRevokedWithItsWarningAndItsAuditLine_AndNothingEscapes()
    {
        using var h = new Harness();
        h.Grant("MailboxPermissions", SectionGroupSid);
        h.DirectoryReturns(enabled: true, DomainUsersSid); // the operator left the group: the revocation is the intended one
        var identity = new DisposableIdentity(OperatorName, OperatorSid, SectionGroupSid, DomainUsersSid);
        var user = new ClaimsPrincipal(identity);
        var logs = new CapturingLoggerProvider();
        using var loggers = LoggerFactory.Create(builder => builder.AddProvider(logs));
        using var provider = h.Provider(loggers);
        SignIn(provider, user);
        identity.Dispose();

        var valid = await provider.ValidateAsync(user, "Interval", Ct);

        Assert.False(valid);
        Assert.Equal(CircuitRevocationReason.MembershipChanged, h.Revocation.Reason);
        var audit = Assert.Single(h.AuditEvents()).RootElement;
        Assert.Equal(OperatorName, audit.GetProperty("target").GetString());
        Assert.Equal("operator", audit.GetProperty("user").GetString());
        Assert.Equal(new[] { SectionGroupSid }, RemovedSids(audit));
        var warning = Assert.Single(logs.Entries, entry => entry.Level == LogLevel.Warning);
        Assert.StartsWith($"Session for {OperatorName} ended by access revalidation (Interval): MembershipChanged.", warning.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(logs.Entries, entry => entry.Exception is ObjectDisposedException);
    }

    // kd-90. The same disposed identity, still in its groups: the check reads the copy taken when the circuit was handed the
    // principal, so it confirms the access - no sign-out beyond the intended one, nothing audited.
    [Fact]
    public async Task ADisposedIdentityWhoseAccessStands_StaysValid()
    {
        using var h = new Harness();
        h.Grant("MailboxPermissions", SectionGroupSid);
        h.DirectoryReturns(enabled: true, SectionGroupSid, DomainUsersSid);
        var identity = new DisposableIdentity(OperatorName, OperatorSid, SectionGroupSid, DomainUsersSid);
        var user = new ClaimsPrincipal(identity);
        using var provider = h.Provider();
        SignIn(provider, user);
        identity.Dispose();

        var valid = await provider.ValidateAsync(user, "Interval", Ct);

        Assert.True(valid);
        Assert.False(h.Revocation.IsRevoked);
        Assert.Empty(h.AuditEvents());
        _ = h.Directory.Received(1).GetMembershipAsync(OperatorSid, "CONTOSO", AnyToken);
    }

    // kd-90. A principal whose identity cannot be read even the first time the circuit reads it cannot be confirmed: it is
    // revoked as a lookup that failed, warned and audited under "Unknown", and nothing escapes to the framework's loop.
    [Fact]
    public async Task AnIdentityAlreadyDisposedWhenFirstRead_IsRevokedWarnedAndAudited_AndNothingEscapes()
    {
        using var h = new Harness();
        h.Grant("MailboxPermissions", SectionGroupSid);
        var identity = new DisposableIdentity(OperatorName, OperatorSid, SectionGroupSid);
        identity.Dispose();
        var logs = new CapturingLoggerProvider();
        using var loggers = LoggerFactory.Create(builder => builder.AddProvider(logs));
        using var provider = h.Provider(loggers);

        var valid = await provider.ValidateAsync(new ClaimsPrincipal(identity), "Interval", Ct);

        Assert.False(valid);
        Assert.Equal(CircuitRevocationReason.LookupFailed, h.Revocation.Reason);
        var audit = Assert.Single(h.AuditEvents()).RootElement;
        Assert.Equal("Unknown", audit.GetProperty("target").GetString());
        Assert.Contains("could not be read", audit.GetProperty("error").GetString(), StringComparison.Ordinal);
        Assert.Single(logs.Entries, entry => entry.Level == LogLevel.Warning && entry.Message.StartsWith("Session for Unknown ended", StringComparison.Ordinal));
        _ = h.Directory.DidNotReceive().GetMembershipAsync(AnySid, AnyDomain, AnyToken);
    }

    // kd-90. The real type, not a stand-in: a WindowsIdentity of this process's own token, disposed before anything read it,
    // throws ObjectDisposedException from its name - the dev log's stack, WindowsIdentity.get_Name over a disposed
    // SafeAccessTokenHandle. Handed to the check in that state it is revoked as unreadable, warned and audited, and nothing
    // escapes. Every Windows process has a token, so this asks nothing of the host's domain.
    [Fact]
    public async Task ARealWindowsIdentityDisposedUnread_IsRevokedWarnedAndAudited_AndNothingEscapes()
    {
        using var h = new Harness();
        var identity = System.Security.Principal.WindowsIdentity.GetCurrent();
        identity.Dispose();
        Assert.Throws<ObjectDisposedException>(() => identity.Name);
        var logs = new CapturingLoggerProvider();
        using var loggers = LoggerFactory.Create(builder => builder.AddProvider(logs));
        using var provider = h.Provider(loggers);

        var valid = await provider.ValidateAsync(new System.Security.Principal.WindowsPrincipal(identity), "Interval", Ct);

        Assert.False(valid);
        Assert.Equal(CircuitRevocationReason.LookupFailed, h.Revocation.Reason);
        Assert.Equal("Unknown", Assert.Single(h.AuditEvents()).RootElement.GetProperty("target").GetString());
        Assert.Single(logs.Entries, entry => entry.Level == LogLevel.Warning && entry.Message.StartsWith("Session for Unknown ended", StringComparison.Ordinal));
    }

    /// <summary>
    /// kd-90. An identity that, once disposed, throws on every read the way a <c>WindowsIdentity</c> whose token was disposed
    /// with its request does - its name, its claims, whether it is authenticated - with the exception the dev log shows.
    /// </summary>
    private sealed class DisposableIdentity : ClaimsIdentity, IDisposable
    {
        private bool _disposed;

        public DisposableIdentity(string name, string sid, params string[] groupSids)
            : base("Negotiate", ClaimTypes.Name, ClaimTypes.Role)
        {
            AddClaim(new Claim(ClaimTypes.Name, name));
            AddClaim(new Claim(ClaimTypes.PrimarySid, sid));
            foreach (var group in groupSids)
                AddClaim(new Claim(ClaimTypes.GroupSid, group));
        }

        public void Dispose() => _disposed = true;

        public override string? Name => _disposed ? throw Gone() : base.Name;

        public override IEnumerable<Claim> Claims => _disposed ? throw Gone() : base.Claims;

        public override bool IsAuthenticated => _disposed ? throw Gone() : base.IsAuthenticated;

        public override string? AuthenticationType => _disposed ? throw Gone() : base.AuthenticationType;

        private static ObjectDisposedException Gone() => new("Microsoft.Win32.SafeHandles.SafeAccessTokenHandle");
    }

    /// <summary>kd-90. Every line the provider logs, with its level and exception.</summary>
    private sealed class CapturingLoggerProvider : ILoggerProvider
    {
        public System.Collections.Concurrent.ConcurrentQueue<(LogLevel Level, string Message, Exception? Exception)> Entries { get; } = new();

        public ILogger CreateLogger(string categoryName) => new Logger(this);

        public void Dispose()
        {
        }

        private sealed class Logger(CapturingLoggerProvider owner) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

            public bool IsEnabled(LogLevel logLevel) => true;

            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
                owner.Entries.Enqueue((logLevel, formatter(state, exception), exception));
        }
    }

    /// <summary>The access check's clock, moving only when told to.</summary>
    private sealed class ManualClock : TimeProvider
    {
        private long _ticks = 1;

        public override long TimestampFrequency => TimeSpan.TicksPerSecond;

        public override long GetTimestamp() => Interlocked.Read(ref _ticks);

        public void Advance(TimeSpan by) => Interlocked.Add(ref _ticks, by.Ticks);
    }

    /// <summary>
    /// The renderer's dispatcher as the gate sees it: one thread that runs what is posted to it, in turn, with itself as the
    /// current synchronization context. Nothing may wait on it. What a posted callback throws is kept, not lost.
    /// </summary>
    private sealed class OneThreadContext : SynchronizationContext, IDisposable
    {
        private readonly System.Collections.Concurrent.BlockingCollection<(SendOrPostCallback Callback, object? State)> _queue = new();
        private readonly Thread _thread;

        public OneThreadContext()
        {
            _thread = new Thread(() =>
            {
                SetSynchronizationContext(this);
                foreach (var (callback, state) in _queue.GetConsumingEnumerable())
                {
                    try
                    {
                        callback(state);
                    }
                    catch (Exception ex)
                    {
                        Faults.Enqueue(ex);
                    }
                }
            })
            {
                IsBackground = true,
                Name = "One-thread context (stand-in)",
            };
            _thread.Start();
        }

        public System.Collections.Concurrent.ConcurrentQueue<Exception> Faults { get; } = new();

        /// <summary>Callbacks posted and not yet taken by the thread.</summary>
        public int Queued => _queue.Count;

        /// <summary>True on the context's own thread with the context current: what the renderer's access check requires.</summary>
        public bool HasAccess => Current == this && Environment.CurrentManagedThreadId == _thread.ManagedThreadId;

        /// <summary>While set, a post is refused with a throw, as a context that has shut down would.</summary>
        public volatile bool RefusesPosts;

        public override void Post(SendOrPostCallback d, object? state)
        {
            if (RefusesPosts)
                throw new InvalidOperationException("The context takes no more work (stand-in).");

            try
            {
                _queue.Add((d, state));
            }
            catch (InvalidOperationException)
            {
                // Disposed: the test is over.
            }
        }

        public override void Send(SendOrPostCallback d, object? state) =>
            throw new NotSupportedException("Nothing may wait on this context.");

        public override SynchronizationContext CreateCopy() => this;

        /// <summary>Runs work on the context's thread and hands back what it returned.</summary>
        public Task<T> Run<T>(Func<T> work)
        {
            var done = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
            Post(_ =>
            {
                try
                {
                    done.SetResult(work());
                }
                catch (Exception ex)
                {
                    done.SetException(ex);
                }
            }, null);
            return done.Task;
        }

        /// <summary>Keeps the context's thread busy until the returned handle is set; returns once the thread is held.</summary>
        public ManualResetEventSlim Hold()
        {
            var release = new ManualResetEventSlim();
            using var taken = new ManualResetEventSlim();
            Post(_ =>
            {
                taken.Set();
                release.Wait(TimeSpan.FromSeconds(15));
            }, null);
            Assert.True(taken.Wait(TimeSpan.FromSeconds(15)), "The context's thread was not held.");
            return release;
        }

        public void Dispose() => _queue.CompleteAdding();
    }

    /// <summary>How the stand-in browser answers a script call.</summary>
    private enum ScriptAnswer
    {
        Answers,
        NeverAnswers,
        Throws,
        Faults,
    }

    /// <summary>The circuit's script runtime, standing in for the browser: records every call's function name.</summary>
    private sealed class ScriptRuntime : Microsoft.JSInterop.IJSRuntime
    {
        public System.Collections.Concurrent.ConcurrentQueue<string> Calls { get; } = new();

        public volatile ScriptAnswer Answer = ScriptAnswer.Answers;

        public ValueTask<TValue> InvokeAsync<TValue>(string identifier, object?[]? args) =>
            InvokeAsync<TValue>(identifier, CancellationToken.None, args);

        public ValueTask<TValue> InvokeAsync<TValue>(string identifier, CancellationToken cancellationToken, object?[]? args)
        {
            Calls.Enqueue(identifier);
            return Answer switch
            {
                ScriptAnswer.Throws => throw new InvalidOperationException("The script call could not be issued (stand-in)."),
                ScriptAnswer.Faults => ValueTask.FromException<TValue>(new Microsoft.JSInterop.JSException("The page's script failed (stand-in).")),
                ScriptAnswer.NeverAnswers => Unanswered<TValue>(cancellationToken),
                _ => ValueTask.FromResult(default(TValue)!),
            };
        }

        // As the framework's runtime does: a call nobody answers ends as a cancellation when its token is cancelled.
        private static ValueTask<TValue> Unanswered<TValue>(CancellationToken cancellationToken)
        {
            var pending = new TaskCompletionSource<TValue>(TaskCreationOptions.RunContinuationsAsynchronously);
            cancellationToken.Register(() => pending.TrySetCanceled(cancellationToken));
            return new ValueTask<TValue>(pending.Task);
        }
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static string AnySid => Arg.Any<string>();

    private static string? AnyDomain => Arg.Any<string?>();

    private static CancellationToken AnyToken => Arg.Any<CancellationToken>();

    private static ClaimsPrincipal Operator(params string[] groupSids) => Principal(OperatorSid, OperatorName, groupSids);

    private static ClaimsPrincipal OtherOperator(params string[] groupSids) => Principal(OtherOperatorSid, OtherOperatorName, groupSids);

    private static void SignIn(MembershipRevalidatingAuthenticationStateProvider provider, ClaimsPrincipal user) =>
        ((IHostEnvironmentAuthenticationStateProvider)provider).SetAuthenticationState(
            Task.FromResult(new AuthenticationState(user)));

    private static OperatorDirectoryMembership Membership(bool enabled, params string[] groupSids) =>
        new(new HashSet<string>(groupSids, StringComparer.OrdinalIgnoreCase), enabled);

    private static ClaimsPrincipal Principal(string? primarySid, string name, IEnumerable<string> groupSids)
    {
        var identity = new ClaimsIdentity("Negotiate", ClaimTypes.Name, ClaimTypes.Role);
        identity.AddClaim(new Claim(ClaimTypes.Name, name));
        if (primarySid is not null)
            identity.AddClaim(new Claim(ClaimTypes.PrimarySid, primarySid));
        foreach (var sid in groupSids)
            identity.AddClaim(new Claim(ClaimTypes.GroupSid, sid));
        return new ClaimsPrincipal(identity);
    }

    private static string Squash(string text) => Regex.Replace(text, @"\s+", " ");

    /// <summary>
    /// Program.cs as code: comments and literals blanked to same-length spaces, newlines kept (aud-a42). Scanned as raw text, a
    /// comment naming a call satisfied these guards while the call itself was gone, and one naming app.Run() early tripped them.
    /// </summary>
    private static string ProgramCode() => RazorSyntax.CodeView(File.ReadAllText(Path.Combine(RepoRoot(), "Program.cs")));

    private static string[] RemovedSids(JsonElement audit) =>
        audit.GetProperty("removedGroupSids").EnumerateArray().Select(e => e.GetString() ?? "").ToArray();

    private static string RepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "ExchangeAdminWeb.csproj")))
                return dir.FullName;

            dir = dir.Parent;
        }

        throw new DirectoryNotFoundException("Could not locate the repository root from the test base directory.");
    }

    /// <summary>Records warning texts, so an assertion can say which warning fired and how often.</summary>
    private sealed class WarningLog : Microsoft.Extensions.Logging.ILogger
    {
        public List<string> Warnings { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(Microsoft.Extensions.Logging.LogLevel logLevel) => true;

        public void Log<TState>(
            Microsoft.Extensions.Logging.LogLevel logLevel,
            Microsoft.Extensions.Logging.EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            if (logLevel == Microsoft.Extensions.Logging.LogLevel.Warning)
                Warnings.Add(formatter(state, exception));
        }
    }

    private sealed class Harness : IDisposable
    {
        private readonly TempDir _temp = new();

        public Harness(
            string[]? allowedGroups = null,
            string[]? adminGroups = null,
            TimeSpan? interval = null,
            TimeSpan? lookupTimeout = null,
            bool enabled = true)
        {
            var settings = new Dictionary<string, string?>
            {
                ["Audit:LogRoot"] = _temp.Path,
                ["Audit:RotationPeriod"] = "daily",
            };
            for (var i = 0; i < (allowedGroups?.Length ?? 0); i++)
                settings[$"Security:AllowedGroups:{i}"] = allowedGroups![i];
            for (var i = 0; i < (adminGroups?.Length ?? 0); i++)
                settings[$"Security:AdminGroups:{i}"] = adminGroups![i];

            var config = new ConfigurationBuilder().AddInMemoryCollection(settings).Build();
            var env = Substitute.For<IWebHostEnvironment>();
            env.ContentRootPath.Returns(_temp.Path);

            Store = TestConfigStore.Create(_temp.Path);
            SectionAccess = new SectionAccessService(
                config, NullLogger<SectionAccessService>.Instance, env, new ModuleCatalog(), new SectionAccessRepository(Store));
            ModuleAdmins = new ModuleAdminService(env, new ModuleAdminRepository(Store), NullLogger<ModuleAdminService>.Instance);

            var log = new JsonlLogService(config, NullLogger<JsonlLogService>.Instance);
            Audit = new AuditService(log, new OperationTraceService(config, log));
            Options = new CircuitRevalidationOptions(
                interval ?? TimeSpan.FromMinutes(5), lookupTimeout ?? TimeSpan.FromSeconds(10), enabled);
        }

        public SqliteConfigStore Store { get; }

        public SectionAccessService SectionAccess { get; }

        public ModuleAdminService ModuleAdmins { get; }

        /// <summary>Damages the store the way a clobbered or half-migrated file does: the table is gone.</summary>
        public void DropTable(string table) =>
            Store.Write((connection, transaction) =>
            {
                using var command = connection.CreateCommand();
                command.Transaction = transaction;
                command.CommandText = $"DROP TABLE {table};";
                command.ExecuteNonQuery();
            });

        public IOperatorMembershipDirectory Directory { get; } = Substitute.For<IOperatorMembershipDirectory>();

        public AuditService Audit { get; }

        public CircuitRevocation Revocation { get; } = new();

        public ClientInfoService ClientInfo { get; } = new() { IpAddress = "192.0.2.10" };

        public CircuitRevalidationOptions Options { get; }

        public void Grant(string section, params string[] groups)
        {
            SectionAccess.TryGetSectionAccess(out var all, out _);
            all[section] = groups;
            SectionAccess.SaveSectionAccess(all);
        }

        public void DirectoryReturns(bool enabled, params string[] groupSids) =>
            Directory.GetMembershipAsync(AnySid, AnyDomain, AnyToken).Returns(
                Task.FromResult(new OperatorDirectoryMembership(
                    new HashSet<string>(groupSids, StringComparer.OrdinalIgnoreCase), enabled)));

        /// <summary>
        /// A directory that answers only when told: <c>asked</c> completes when the lookup is made,
        /// <c>answer</c> is what it then returns.
        /// </summary>
        public (TaskCompletionSource Asked, TaskCompletionSource<OperatorDirectoryMembership> Answer) DirectoryAnswersLater()
        {
            var asked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var answer = new TaskCompletionSource<OperatorDirectoryMembership>(TaskCreationOptions.RunContinuationsAsynchronously);
            Directory.GetMembershipAsync(AnySid, AnyDomain, AnyToken).Returns(_ =>
            {
                asked.TrySetResult();
                return answer.Task;
            });
            return (asked, answer);
        }

        /// <summary><see cref="DirectoryAnswersLater"/> for one account only.</summary>
        public (TaskCompletionSource Asked, TaskCompletionSource<OperatorDirectoryMembership> Answer) DirectoryAnswersLaterFor(string userSid)
        {
            var asked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var answer = new TaskCompletionSource<OperatorDirectoryMembership>(TaskCreationOptions.RunContinuationsAsynchronously);
            Directory.GetMembershipAsync(userSid, AnyDomain, AnyToken).Returns(_ =>
            {
                asked.TrySetResult();
                return answer.Task;
            });
            return (asked, answer);
        }

        /// <summary>What the directory answers for one account, at once.</summary>
        public void DirectoryReturnsFor(string userSid, bool enabled, params string[] groupSids) =>
            Directory.GetMembershipAsync(userSid, AnyDomain, AnyToken).Returns(
                Task.FromResult(new OperatorDirectoryMembership(
                    new HashSet<string>(groupSids, StringComparer.OrdinalIgnoreCase), enabled)));

        public CircuitRevocationGate Gate(AuthenticationStateProvider provider) =>
            new(Revocation, provider, Options, Notice, Script, GateLogFactory.CreateLogger<CircuitRevocationGate>());

        /// <summary>The circuit's script runtime, standing in for the browser.</summary>
        public ScriptRuntime Script { get; } = new();

        /// <summary>Every line the provider logs (the default for <see cref="Provider"/>).</summary>
        public CapturingLoggerProvider ProviderLog { get; } = new();

        /// <summary>Every line the access check logs.</summary>
        public CapturingLoggerProvider AccessLog { get; } = new();

        private ILoggerFactory ProviderLogFactory => _providerLogFactory ??= new LoggerFactory([ProviderLog]);

        private ILoggerFactory? _providerLogFactory;

        private ILoggerFactory AccessLogFactory => _accessLogFactory ??= new LoggerFactory([AccessLog]);

        private ILoggerFactory? _accessLogFactory;

        /// <summary>Every line the gate logs.</summary>
        public CapturingLoggerProvider GateLog { get; } = new();

        private ILoggerFactory GateLogFactory => _gateLogFactory ??= new LoggerFactory([GateLog]);

        private ILoggerFactory? _gateLogFactory;

        public AuthorizationGroupInventory Inventory() => new(SectionAccess, ModuleAdmins, Directory);

        /// <summary>
        /// The app's policy evaluation: the real policy handler over these stores and <see cref="AccessCheck"/>, with Mailbox
        /// Permissions enabled.
        /// </summary>
        public Microsoft.AspNetCore.Authorization.IAuthorizationService Authorization()
        {
            var env = Substitute.For<IWebHostEnvironment>();
            env.ContentRootPath.Returns(_temp.Path);
            var catalog = new ModuleCatalog();
            var config = new ConfigurationBuilder().Build();
            var moduleConfig = new ModuleConfigService(
                catalog, env, TestConfigStore.CreateModuleConfig(_temp.Path), NullLogger<ModuleConfigService>.Instance);
            var enablementStore = new ModuleEnablementRepository(Store);
            enablementStore.SaveAll(new Dictionary<string, bool> { ["ExchangeOnline"] = true, ["MailboxPermissions"] = true });
            var enablement = new ModuleEnablementService(
                catalog, env, moduleConfig, enablementStore, config, NullLogger<ModuleEnablementService>.Instance);
            var handler = new GroupAuthorizationHandler(
                NullLogger<GroupAuthorizationHandler>.Instance, SectionAccess, catalog, enablement, AccessCheck, Options);

            var services = new ServiceCollection().AddLogging();
            services.AddAuthorization(options => catalog.ConfigureAuthorizationPolicies(options, Array.Empty<string>()));
            services.AddSingleton<Microsoft.AspNetCore.Authorization.IAuthorizationHandler>(handler);
            var built = services.BuildServiceProvider();
            _services.Add(built);
            return built.GetRequiredService<Microsoft.AspNetCore.Authorization.IAuthorizationService>();
        }

        private readonly List<ServiceProvider> _services = [];

        public CircuitMembershipRevalidator Revalidator() => new(Directory, Inventory(), Options);

        /// <summary>The app's one access check, as the singleton is one per app, on <see cref="Clock"/>.</summary>
        public OperatorAccessCheck AccessCheck => _accessCheck ??= new OperatorAccessCheck(
            Directory, Inventory(), Options, AccessLogFactory.CreateLogger<OperatorAccessCheck>())
        {
            Clock = Clock,
        };

        private OperatorAccessCheck? _accessCheck;

        public ManualClock Clock { get; } = new();

        public CircuitAccessNotice Notice { get; } = new();

        /// <summary>
        /// The circuit's provider. <paramref name="shareAnswers"/>: its open check's revalidator shares its answers with
        /// <see cref="AccessCheck"/>, as the two singletons do in the app.
        /// </summary>
        public MembershipRevalidatingAuthenticationStateProvider Provider(ILoggerFactory? loggerFactory = null, bool shareAnswers = false)
        {
            var provider = new MembershipRevalidatingAuthenticationStateProvider(
                loggerFactory ?? ProviderLogFactory,
                shareAnswers ? new CircuitMembershipRevalidator(Directory, Inventory(), Options, accessCheck: AccessCheck) : Revalidator(),
                Revocation, Options, Audit, ClientInfo, AccessCheck, Notice);
            _providers.Add(provider);
            return provider;
        }

        // Every provider made here, each with its revalidation timer: disposed with the harness, before its store goes.
        private readonly List<MembershipRevalidatingAuthenticationStateProvider> _providers = [];

        public JsonDocument[] AuditEvents()
        {
            var dir = Path.Combine(_temp.Path, "ExchangeAdminWeb");
            if (!System.IO.Directory.Exists(dir))
                return [];

            return System.IO.Directory.GetFiles(dir, "exchangeadmin_*.jsonl")
                .Where(f => !Path.GetFileNameWithoutExtension(f).EndsWith("_trace", StringComparison.OrdinalIgnoreCase))
                .SelectMany(File.ReadAllLines)
                .Where(line => !string.IsNullOrWhiteSpace(line))
                .Select(line => JsonDocument.Parse(line))
                .Where(e => e.RootElement.TryGetProperty("eventType", out var type) && type.GetString() == "audit")
                .ToArray();
        }

        public void Dispose()
        {
            foreach (var provider in _providers)
                ((IDisposable)provider).Dispose();

            foreach (var services in _services)
                services.Dispose();

            _gateLogFactory?.Dispose();
            _providerLogFactory?.Dispose();
            _accessLogFactory?.Dispose();
            _temp.Dispose();
        }
    }
}
