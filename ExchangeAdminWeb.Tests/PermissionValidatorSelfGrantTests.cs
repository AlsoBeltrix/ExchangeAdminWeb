using System.Reflection;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using ExchangeAdminWeb.Models;
using ExchangeAdminWeb.Modules;
using ExchangeAdminWeb.Services;
using ExchangeAdminWeb.Services.Storage;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;

namespace ExchangeAdminWeb.Tests;

/// <summary>
/// The self-grant check. aud-a28y: after its string match it compared the acting user and the grantee through a lookup
/// that answered a failure as "no recipient", so the grant was allowed exactly while Exchange could not answer. aud-a43:
/// the operator was put to Exchange as the Windows logon name, which Exchange need not resolve; a grantee Exchange Online
/// has no recipient for was compared by string only, though on the on-premises path it is not Exchange Online that
/// resolves it; and a grant to a group the operator belongs to was not seen at all.
/// </summary>
/// <remarks>
/// The validator over <see cref="ExchangeWriteHarness"/> with nothing protected, Exchange answering through a stand-in
/// resolver and the directory through <see cref="SelfGrantDirectoryStandIn"/>; the bulk loops write through the harness's
/// pool and stand-in cmdlets. Nothing here reaches Exchange or a directory. <see cref="PermissionValidatorConfigReadTests"/>
/// holds the case where the real resolver cannot read the Exchange Online config, and
/// <see cref="PermissionPagesSelfGrantTests"/> the two pages.
/// </remarks>
public sealed class PermissionValidatorSelfGrantTests : IDisposable
{
    private const string Logon = @"CONTOSO\jdoe";
    private const string Upn = "jdoe@contoso.test";

    // The operator's own mailbox by other names. "jdoe" and these do not match as strings.
    private const string CloudAlias = "jdoe.cloud@contoso.test";
    private const string OnPremAlias = "jd.legacy@contoso.test";
    private const string Nickname = "johnd";

    private const string Other = "other@contoso.test";
    private const string Target = "shared@contoso.test";
    private const string Delegates = "delegates@contoso.test";
    private static readonly Guid TargetMailbox = Guid.Parse("0f0f0f0f-2222-4333-8444-666666666666");

    private const string SelfGrantRefusal = "Access denied: You cannot grant permissions to yourself.";

    // sweep-c item 18: a grant to a group the operator is in still refuses, naming the group and how they are in it.
    private static string MemberOf(string group) =>
        $"Access denied: You are a member of the group '{group}', so a permission granted to that group is granted to you.";

    private static string MemberThrough(string group, string path) =>
        $"Access denied: You are a member of the group '{group}' through {path}, so a permission granted to that group is granted to you.";

    private static string IsPrimaryGroup(string group) =>
        $"Access denied: The group '{group}' is your primary group, so a permission granted to that group is granted to you.";

    private static string MemberPathUnread(string group) =>
        $"Access denied: You are a member of the group '{group}' (the groups that membership runs through could not be read), so a permission granted to that group is granted to you.";

    private readonly ExchangeWriteHarness _h = new();
    private readonly SelfGrantDirectoryStandIn.Entry _jdoe;
    private readonly SelfGrantDirectoryStandIn.Entry _other;

    public PermissionValidatorSelfGrantTests()
    {
        _h.AddMailbox(Target, TargetMailbox);
        _jdoe = _h.Forest.AddUser("jdoe", upn: Upn, mail: Upn, nickname: Nickname,
            proxies: [$"SMTP:{Upn}", $"smtp:{OnPremAlias}"]);
        _other = _h.Forest.AddUser("other", upn: Other, mail: Other, proxies: [$"SMTP:{Other}"]);
        // They hold an entry on the calendar, as Exchange requires of a permission that is removed - under what the
        // command names them by.
        _h.HoldsACalendarEntry(Other, _other.Guid.ToString("D"));
    }

    public void Dispose() => _h.Dispose();

    private ClaimsPrincipal Jdoe => SelfGrantDirectoryStandIn.Principal(Logon, _jdoe.Sid);

    private static string Incomplete(string identity) =>
        $"Access denied: The self-grant check could not be completed: Exchange Online could not resolve '{identity}'; nothing was written. Contact your administrator.";

    private static string IncompleteBecause(string reason) =>
        $"Access denied: The self-grant check could not be completed: {reason}; nothing was written. Contact your administrator.";

    private static string Text(JsonElement record, string property) =>
        record.TryGetProperty(property, out var value) ? value.GetString() ?? "" : "";

    private static ResolvedRecipient Recipient(string primary, string? objectId) =>
        new(primary, objectId, "UserMailbox", ExistsOnPrem: true, ExchangeGuid: Guid.NewGuid());

    private static ResolvedRecipient GroupRecipient(string primary) =>
        new(primary, "ext-" + primary, "MailUniversalSecurityGroup", ExistsOnPrem: true);

    /// <summary>Exchange knows the bulk loops' target mailbox; every other identity is "no such recipient" until stubbed.</summary>
    private static IIdentityResolver ExchangeKnowsTheTarget() =>
        ExchangeWriteHarness.ExchangeKnows(Target, Target, TargetMailbox);

    /// <summary>A lookup of <paramref name="identity"/> that cannot run: Exchange gives no answer at all.</summary>
    private static void Unreachable(IIdentityResolver resolver, string identity) =>
        resolver.ResolveRecipientAsync(identity).Returns(
            Task.FromException<ResolvedRecipient?>(new InvalidOperationException("Exchange Online is unreachable")));

    private EmailService Email() => Substitute.For<EmailService>(_h.Config, Substitute.For<ILogger<EmailService>>());

    // ---- DOMAIN\name names the account of that domain, as the binding of a grantee takes it ---------------------------

    private SelfGrantDirectoryStandIn.Entry ANamesakeInAnotherDomain()
    {
        _h.Forest.AddDomainCrossRefs();
        _h.Forest.DefaultDomainDn = SelfGrantDirectoryStandIn.DomainDn; // the domain the stand-in's root DSE answers for
        return _h.Forest.AddUser("jdoe", upn: "jdoe@fabrikam.test", domainDn: SelfGrantDirectoryStandIn.OtherDomainDn,
            domainSid: SelfGrantDirectoryStandIn.OtherDomainSid);
    }

    [Fact]
    public async Task ADomainQualifiedGrantee_OfAnotherDomain_ThatSharesTheOperatorsAccountName_IsNotTheOperator_AndIsTheObjectTheBindingTakes()
    {
        var namesake = ANamesakeInAnotherDomain();
        var typed = $@"{SelfGrantDirectoryStandIn.OtherNetBiosName}\jdoe";
        // A validator whose protection service reads the stand-in forest too, so the binding of the same name is made.
        var validator = _h.ProtectedValidator(ExchangeKnowsTheTarget(), new ProtectedPrincipalConfig());

        var selfGrant = await validator.ValidateSelfGrantAsync(Jdoe, Jdoe.Identity?.Name, typed);
        var bound = await validator.BindGranteeOnBothSidesAsync(typed);

        Assert.Null(selfGrant);
        Assert.Equal(namesake.Guid, Guid.Parse(bound.DirectoryObjectGuid!));
        Assert.NotEqual(_jdoe.Guid, namesake.Guid);
        Assert.Empty(_h.Forest.Errors);
    }

    [Fact]
    public async Task ADomainQualifiedGrantee_OfTheOperatorsOwnDomain_IsStillTheOperator_WithANamesakeElsewhere()
    {
        ANamesakeInAnotherDomain();
        var validator = _h.NothingProtectedValidator(ExchangeKnowsTheTarget());

        // By the logon name's own domain the string refuses, before any read. By the same domain's DNS name the string
        // cannot say, and the forest's own domains do: the domain half reads as the operator's own.
        var netBios = await validator.ValidateSelfGrantAsync(Jdoe, Jdoe.Identity?.Name, $@"{SelfGrantDirectoryStandIn.NetBiosName}\jdoe");
        var dnsName = await validator.ValidateSelfGrantAsync(Jdoe, Jdoe.Identity?.Name, $@"{SelfGrantDirectoryStandIn.DomainName(SelfGrantDirectoryStandIn.DomainDn)}\jdoe");

        Assert.Equal(SelfGrantRefusal, netBios);
        Assert.Equal(SelfGrantRefusal, dnsName);
    }

    [Fact]
    public async Task ADomainQualifiedGrantee_WhoseDomainTheForestDoesNotHold_OrCannotBeRead_IsRefused_NeverPassedByItsNameHalf()
    {
        ANamesakeInAnotherDomain();
        var validator = _h.NothingProtectedValidator(ExchangeKnowsTheTarget());

        var noSuchDomain = await validator.ValidateSelfGrantAsync(Jdoe, Jdoe.Identity?.Name, @"NOSUCHDOMAIN\jdoe");

        _h.Forest.Failures["Get-ADRootDSE"] = "The server is not operational.";
        var unreadable = await validator.ValidateSelfGrantAsync(Jdoe, Jdoe.Identity?.Name, $@"{SelfGrantDirectoryStandIn.OtherNetBiosName}\jdoe");

        Assert.Equal(NotInTheForest(@"NOSUCHDOMAIN\jdoe", "NOSUCHDOMAIN"), noSuchDomain);
        Assert.Equal(IncompleteBecause($@"the on-premises directory could not resolve '{SelfGrantDirectoryStandIn.OtherNetBiosName}\jdoe'"), unreadable);
    }

    // ---- a grantee typed DOMAIN\name: its domain half is read against the forest before anything is compared ------------

    private static string NotInTheForest(string grantee, string domain) =>
        $"Access denied: '{grantee}' is not an account of this forest: the forest holds no domain named '{domain}', "
        + "and a grant can be made only to an account or group the checks can examine. Nothing was written. "
        + "Name the grantee by an address, or by a domain of this forest.";

    private static string Malformed(string grantee) =>
        $"Access denied: '{grantee}' is not a well-formed DOMAIN\\name: a domain and a name, with no white space beside the backslash "
        + "and no control characters. Nothing was written.";

    private static string OwnDomainDnsName => SelfGrantDirectoryStandIn.DomainName(SelfGrantDirectoryStandIn.DomainDn);

    /// <summary>
    /// Exchange Online answers every one of <paramref name="typed"/> with a recipient that is somebody else: what would
    /// let such a grantee through once the directory dropped the operator's account for its unmatched domain half.
    /// </summary>
    private static IIdentityResolver ExchangeNamesSomebodyElseAs(params string[] typed)
    {
        var resolver = ExchangeKnowsTheTarget();
        resolver.ResolveRecipientAsync(Upn).Returns(Recipient(Upn, "ext-jdoe"));
        foreach (var name in typed)
            resolver.ResolveRecipientAsync(name).Returns(Recipient(Other, "ext-other"));
        return resolver;
    }

    /// <summary>The searches for a grantee by name: the directory's half of the comparison, which a refusal by the name alone never reaches.</summary>
    private List<string> GranteeSearches() =>
        _h.Forest.Searches.Where(search => search.Contains("(sAMAccountName=jdoe)", StringComparison.Ordinal)).ToList();

    public static TheoryData<string, string> DomainHalvesTheForestDoesNotMatch => new()
    {
        { "contoso.test.", "a trailing dot" },
        { "contoso.test.local", "a suffix the forest does not carry" },
        { "corp", "an alias" },
        { "PARTNER", "a domain of another forest" },
    };

    [Theory]
    [MemberData(nameof(DomainHalvesTheForestDoesNotMatch))]
    public async Task TheOperatorsOwnAccountName_UnderADomainHalfTheForestDoesNotMatch_IsRefusedByItsName_WhateverExchangeMakesOfIt(string domain, string what)
    {
        // The directory drops the operator's own account for a domain half it cannot match, so a recipient Exchange
        // Online names under the string as somebody else would carry the grant through: the name is refused first, on
        // the forest's own answer.
        Assert.NotEmpty(what);
        ANamesakeInAnotherDomain();
        var typed = $@"{domain}\jdoe";
        var resolver = ExchangeNamesSomebodyElseAs(typed);

        var result = await _h.NothingProtectedValidator(resolver).ValidateSelfGrantAsync(Jdoe, Jdoe.Identity?.Name, typed);

        Assert.Equal(NotInTheForest(typed, domain), result);

        // Refused on the name and the forest's own domains, before either side is asked who the grantee is.
        await resolver.DidNotReceive().ResolveRecipientAsync(Arg.Any<string>());
        Assert.Empty(GranteeSearches());
        Assert.Empty(_h.Forest.Errors);
    }

    [Theory]
    [InlineData(Logon)]
    [InlineData(Upn)]
    public async Task TheOperatorsOwnAccountName_UnderTheirOwnDomainByItsOtherName_IsRefusedByItsName_AndUnderAnotherDomainOfTheForest_GoesToTheDirectory(string logonName)
    {
        // A logon name in either form: DOMAIN\name, and the user principal name, which carries no domain half at all.
        var namesake = ANamesakeInAnotherDomain();
        var principal = SelfGrantDirectoryStandIn.Principal(logonName, _jdoe.Sid);
        var own = logonName == Logon ? $@"{OwnDomainDnsName}\jdoe" : $@"{SelfGrantDirectoryStandIn.NetBiosName}\jdoe";
        var other = $@"{SelfGrantDirectoryStandIn.OtherNetBiosName}\jdoe";
        var resolver = ExchangeNamesSomebodyElseAs(own);
        var validator = _h.NothingProtectedValidator(resolver);

        var ownDomain = await validator.ValidateSelfGrantAsync(principal, principal?.Identity?.Name, own);

        // Their own domain, under the name the logon name does not carry: refused as themselves, on the name alone.
        Assert.Equal(SelfGrantRefusal, ownDomain);
        await resolver.DidNotReceive().ResolveRecipientAsync(Arg.Any<string>());
        Assert.Empty(GranteeSearches());

        // Another domain of the forest is positively not theirs: not refused on the name, and the directory compares
        // the account of that domain, which is not the operator.
        var otherDomain = await validator.ValidateSelfGrantAsync(principal, principal?.Identity?.Name, other);

        Assert.Null(otherDomain);
        Assert.NotEmpty(GranteeSearches());
        await resolver.Received().ResolveRecipientAsync(other);
        Assert.NotEqual(_jdoe.Guid, namesake.Guid);
        Assert.Empty(_h.Forest.Errors);
    }

    public static TheoryData<string> WaysADomainHalfCannotBeRead => ["the read fails", "it answers as two domains", "no credential"];

    [Theory]
    [MemberData(nameof(WaysADomainHalfCannotBeRead))]
    public async Task TheOperatorsOwnAccountName_UnderADomainHalfThatCannotBeRead_IsRefusedAsIncomplete_BeforeAnythingIsCompared(string how)
    {
        ANamesakeInAnotherDomain();
        var typed = $@"{SelfGrantDirectoryStandIn.OtherNetBiosName}\jdoe";
        var reason = $"the on-premises directory could not resolve '{typed}'";
        switch (how)
        {
            case "the read fails":
                _h.Forest.Failures["Get-ADRootDSE"] = "The server is not operational.";
                break;
            case "it answers as two domains":
                _h.Forest.Add(new SelfGrantDirectoryStandIn.Entry
                {
                    Dn = $"CN=FABRIKAM2,CN=Partitions,CN=Configuration,{SelfGrantDirectoryStandIn.DomainDn}",
                    Class = "crossRef",
                    NetBiosName = SelfGrantDirectoryStandIn.OtherNetBiosName,
                    DnsRoot = "fabrikam2.test",
                });
                break;
            default:
                reason += ": " + _h.WithholdDirectoryReadCredential("absent");
                break;
        }
        var resolver = ExchangeNamesSomebodyElseAs(typed);

        var result = await _h.NothingProtectedValidator(resolver).ValidateSelfGrantAsync(Jdoe, Jdoe.Identity?.Name, typed);

        // Not read is not "another domain": refused, and as a check that could not be completed - not as a self-grant.
        Assert.Equal(IncompleteBecause(reason), result);
        await resolver.DidNotReceive().ResolveRecipientAsync(Arg.Any<string>());
        Assert.Empty(GranteeSearches());
    }

    [Fact]
    public async Task ADomainOfTheForest_ForAnOperatorWithNoOnPremisesAccount_GoesToTheDirectory_WhichComparesTheAccountOfThatDomain()
    {
        // A sign-in by a user principal name the forest holds no account for. The domain half is the forest's, so the
        // directory keeps the account it names and compares it: there is nothing of the operator's to refuse it for.
        ANamesakeInAnotherDomain();
        var typed = $@"{SelfGrantDirectoryStandIn.OtherNetBiosName}\jdoe";
        var principal = SelfGrantDirectoryStandIn.Principal(Logon, sid: null, upn: "jdoe.claim@contoso.test");
        var resolver = ExchangeNamesSomebodyElseAs(typed);

        var result = await _h.NothingProtectedValidator(resolver).ValidateSelfGrantAsync(principal, principal?.Identity?.Name, typed);

        Assert.Null(result);
        Assert.NotEmpty(GranteeSearches());
    }

    public static TheoryData<string, string> SpellingsOfTheOperatorsNameThatAreNotAName => new()
    {
        { @"corp\ jdoe", "a space after the backslash" },
        { @"corp \jdoe", "a space before the backslash" },
        { "corp\\\tjdoe", "a tab after the backslash" },
        { "corp\\jd\u0001oe", "a control character inside the name" },
        { @"corp\jdoe\x", "a second backslash" },
        { @"\jdoe", "no domain half" },
        { @"corp\", "no name half" },
        { @"co rp\jdoe", "a space inside the domain half" },
        { @"corp\j  doe", "two spaces inside the name half" },
    };

    [Theory]
    [MemberData(nameof(SpellingsOfTheOperatorsNameThatAreNotAName))]
    public async Task AGranteeWhoseBackslashSeparatesNoWellFormedDomainAndName_IsRefusedAsMalformed_BeforeAnythingIsAsked(string typed, string what)
    {
        // The string comparison and the directory read such a spelling differently - one as it stood, the other trimmed -
        // so the operator's own account could be named by it, dropped by the directory and passed by Exchange's answer.
        Assert.NotEmpty(what);
        ANamesakeInAnotherDomain();
        var resolver = ExchangeNamesSomebodyElseAs(typed);
        var searchesBefore = _h.Forest.Searches.Count;

        var result = await _h.NothingProtectedValidator(resolver).ValidateSelfGrantAsync(Jdoe, Jdoe.Identity?.Name, typed);

        Assert.Equal(Malformed(PermissionValidator.Shown(typed)), result);
        Assert.DoesNotContain("\u0001", result, StringComparison.Ordinal);
        await resolver.DidNotReceive().ResolveRecipientAsync(Arg.Any<string>());
        Assert.Equal(searchesBefore, _h.Forest.Searches.Count); // neither side was asked anything
    }

    // ---- a calendar's built-in entries: Default and Anonymous name no account ---------------------------------------------

    [Theory]
    [InlineData("Default", "Default", true)]
    [InlineData("anonymous", "Anonymous", true)]
    [InlineData("Default", "Default", false)]
    [InlineData("ANONYMOUS", "Anonymous", false)]
    public async Task ACalendarGrantToABuiltInEntry_IsNotPutToTheSelfGrantCheck_WhateverTheSetting_AndNothingIsLookedUpForIt(string typed, string entry, bool prevented)
    {
        // Owner ruling 2026-12-01: "prevent self grant does not apply to default or anonymous." No directory is asked
        // who the entry is - it is no account.
        if (!prevented)
            _h.ModuleConfig.SaveModuleConfig("MailboxPermissions", new Dictionary<string, string> { ["PreventSelfGrant"] = "false" });
        var resolver = ExchangeNamesSomebodyElseAs();
        var searchesBefore = _h.Forest.Searches.Count;

        var result = await _h.NothingProtectedValidator(resolver).ValidateCalendarSelfGrantAsync(Jdoe, Jdoe.Identity?.Name, typed);

        Assert.True(entry is "Default" or "Anonymous");
        Assert.Null(result);
        await resolver.DidNotReceive().ResolveRecipientAsync(Arg.Any<string>());
        Assert.Equal(searchesBefore, _h.Forest.Searches.Count);
        Assert.Equal(0, _h.DirectoryReadFetches);
    }

    [Fact]
    public async Task TheCalendarCheck_IsTheOrdinaryCheckForEveryOtherGrantee_AndAMailboxRightToThoseTwoNamesIsCheckedAsAnyName()
    {
        // Only a calendar has built-in entries. The operator's own address through the calendar check is the self-grant
        // it always was; and "Default" as the grantee of a mailbox right is a name like any other - one neither
        // directory holds.
        var validator = _h.NothingProtectedValidator(ExchangeNamesSomebodyElseAs());

        var ownByTheCalendarCheck = await validator.ValidateCalendarSelfGrantAsync(Jdoe, Jdoe.Identity?.Name, Upn);
        var ownByTheOrdinaryCheck = await validator.ValidateSelfGrantAsync(Jdoe, Jdoe.Identity?.Name, Upn);
        var aMailboxRightToDefault = await validator.ValidateSelfGrantAsync(Jdoe, Jdoe.Identity?.Name, "Default");

        Assert.NotNull(ownByTheCalendarCheck);
        Assert.Equal(ownByTheOrdinaryCheck, ownByTheCalendarCheck);
        Assert.Equal(IncompleteBecause("neither Exchange Online nor the on-premises directory holds 'Default', so whether it is you could not be checked"),
            aMailboxRightToDefault);
    }

    [Theory]
    [InlineData("Default User")]
    [InlineData(@"CONTOSO\Default")]
    [InlineData("Defaults")]
    [InlineData("default@contoso.test")]
    public async Task ACalendarGrantToANameThatIsNotExactlyABuiltInEntry_IsTheOrdinarySelfGrantCheck(string typed)
    {
        // The exemption is for the two names exactly: a name beside them is asked as any grantee is.
        var validator = _h.NothingProtectedValidator(ExchangeNamesSomebodyElseAs());

        var byTheCalendarCheck = await validator.ValidateCalendarSelfGrantAsync(Jdoe, Jdoe.Identity?.Name, typed);

        Assert.NotNull(byTheCalendarCheck);
        Assert.Equal(await validator.ValidateSelfGrantAsync(Jdoe, Jdoe.Identity?.Name, typed), byTheCalendarCheck);
    }

    [Theory]
    [InlineData(@"corp\jdoe ", "corp")]
    [InlineData(@"  corp\jdoe", "corp")]
    [InlineData("contoso.test.\\jdoe\t", "contoso.test.")]
    public async Task WhiteSpaceRoundTheWholeGrantee_IsNotPartOfTheName_SoTheUntrimmedCellOfACsvRowIsReadAsTheNameItIs(string typed, string domain)
    {
        // A CSV cell is not trimmed. The string comparison read the name half with its space and the directory without.
        ANamesakeInAnotherDomain();
        var resolver = ExchangeNamesSomebodyElseAs(typed);

        var result = await _h.NothingProtectedValidator(resolver).ValidateSelfGrantAsync(Jdoe, Jdoe.Identity?.Name, typed);

        Assert.Equal(NotInTheForest(typed.Trim(), domain), result);
        await resolver.DidNotReceive().ResolveRecipientAsync(Arg.Any<string>());
        Assert.Empty(GranteeSearches());
    }

    [Theory]
    [InlineData(@"CONTOSO\john.doe")]
    [InlineData("john.doe@contoso.test")]
    public async Task TheOperatorsOwnAccount_IsToldFromTheirEstablishedAccountName_NotFromTheLogonString(string logonName)
    {
        // A renamed account, or a sign-in whose name is not the account's sAMAccountName: the logon string does not carry
        // "jdoe", and the account the SID finds does.
        ANamesakeInAnotherDomain();
        var principal = SelfGrantDirectoryStandIn.Principal(logonName, _jdoe.Sid);
        var own = $@"{OwnDomainDnsName}\JDOE";
        var unknown = @"corp\jdoe";
        var resolver = ExchangeNamesSomebodyElseAs(own, unknown);
        var validator = _h.NothingProtectedValidator(resolver);

        var ownAccount = await validator.ValidateSelfGrantAsync(principal, principal?.Identity?.Name, own);
        var underAnUnknownDomain = await validator.ValidateSelfGrantAsync(principal, principal?.Identity?.Name, unknown);

        Assert.Equal(SelfGrantRefusal, ownAccount);
        Assert.Equal(NotInTheForest(unknown, "corp"), underAnUnknownDomain);
        await resolver.DidNotReceive().ResolveRecipientAsync(Arg.Any<string>());
        Assert.Empty(GranteeSearches());
    }

    [Fact]
    public async Task AGroupTheOperatorIsIn_UnderADomainHalfTheForestDoesNotMatch_IsRefused_AndUnderItsOwnDomain_IsRefusedAsTheirGroup()
    {
        // The directory dropped the group, matched by its account name, for the domain half it could not match - and
        // with it the membership that makes a grant to it a grant to the operator.
        ANamesakeInAnotherDomain();
        _h.Forest.AddGroup("Helpdesk", members: [_jdoe]);
        var unmatched = @"contoso.test.\Helpdesk";
        var resolver = ExchangeNamesSomebodyElseAs(unmatched);
        var validator = _h.NothingProtectedValidator(resolver);

        var underAnUnmatchedDomain = await validator.ValidateSelfGrantAsync(Jdoe, Jdoe.Identity?.Name, unmatched);
        var underItsOwnDomain = await validator.ValidateSelfGrantAsync(Jdoe, Jdoe.Identity?.Name, $@"{SelfGrantDirectoryStandIn.NetBiosName}\Helpdesk");

        Assert.Equal(NotInTheForest(unmatched, "contoso.test."), underAnUnmatchedDomain);
        Assert.Equal(MemberOf("Helpdesk"), underItsOwnDomain);
    }

    [Fact]
    public async Task AnyGranteeUnderADomainHalf_ThatIsNotTheForests_IsRefused_AndThatCannotBeRead_OrWhoseAccountCannotBeRead_IsIncomplete()
    {
        // Somebody else's name, not the operator's: the same rule, since an unresolved domain half drops whoever it names.
        ANamesakeInAnotherDomain();
        _h.Forest.AddUser("other", upn: "other@fabrikam.test", domainDn: SelfGrantDirectoryStandIn.OtherDomainDn, domainSid: SelfGrantDirectoryStandIn.OtherDomainSid);
        var validator = _h.NothingProtectedValidator(ExchangeKnowsTheTarget());
        var typed = $@"{SelfGrantDirectoryStandIn.OtherNetBiosName}\other";

        var allowed = await validator.ValidateSelfGrantAsync(Jdoe, Jdoe.Identity?.Name, typed);
        var notTheForests = await validator.ValidateSelfGrantAsync(Jdoe, Jdoe.Identity?.Name, @"PARTNER\other");

        // The domain is read and is the forest's, and then the search for the account it names fails.
        _h.Forest.Failures["Get-ADObject (|(userPrincipalName="] = "The server is not operational.";
        var accountNotRead = await validator.ValidateSelfGrantAsync(Jdoe, Jdoe.Identity?.Name, typed);

        _h.Forest.Failures.Clear();
        _h.Forest.Failures["Get-ADRootDSE"] = "The server is not operational.";
        var domainNotRead = await validator.ValidateSelfGrantAsync(Jdoe, Jdoe.Identity?.Name, typed);

        Assert.Null(allowed);
        Assert.Equal(NotInTheForest(@"PARTNER\other", "PARTNER"), notTheForests);
        Assert.Equal(IncompleteBecause($"the on-premises directory could not resolve '{typed}'"), accountNotRead);
        Assert.Equal(IncompleteBecause($"the on-premises directory could not resolve '{typed}'"), domainNotRead);
    }

    [Theory]
    [InlineData("jdoe", "Plain", "", "jdoe")]
    [InlineData("  jdoe@contoso.test ", "Plain", "", "jdoe@contoso.test")]
    [InlineData(@"CN=Doe\, John,OU=Staff,DC=contoso,DC=test", "Plain", "", @"CN=Doe\, John,OU=Staff,DC=contoso,DC=test")]
    [InlineData(@"CONTOSO\jdoe", "DomainQualified", "CONTOSO", "jdoe")]
    [InlineData(@" contoso.test\Relay Senders ", "DomainQualified", "contoso.test", "Relay Senders")]
    [InlineData(@"corp\ jdoe", "Malformed", "corp", " jdoe")]
    [InlineData(@"\jdoe", "Malformed", "", "jdoe")]
    [InlineData(@"corp\", "Malformed", "corp", "")]
    public void AGranteeIsReadAsAName_Once_ForEveryReader(string typed, string kind, string domain, string name)
    {
        var read = SelfGrantDirectory.ReadName(typed);

        Assert.Equal((Enum.Parse<GranteeNameKind>(kind), domain, name), (read.Kind, read.Domain, read.Name));
        Assert.Equal(kind == "DomainQualified" ? (domain, name) : null, SelfGrantDirectory.DomainQualified(typed));

        // The string comparison takes the same name half: a spelling the directory would trim is not a different name to it.
        Assert.True(PermissionValidator.IdentitiesMatch(@"CONTOSO\jdoe", @"corp\ jdoe"));
        Assert.True(PermissionValidator.IdentitiesMatch("jdoe ", @"CONTOSO\jdoe"));
    }

    [Theory]
    [InlineData(@"CONTOSO\jdoe", @"CONTOSO\jdoe", true)]
    [InlineData(@"CONTOSO\jdoe", @"contoso\JDOE", true)]
    [InlineData(@"CONTOSO\jdoe", "jdoe", true)]
    [InlineData(@"CONTOSO\jdoe", "jdoe@contoso.test", true)]
    [InlineData(@"CONTOSO\jdoe", @"FABRIKAM\jdoe", false)]
    [InlineData(@"CONTOSO\jdoe", @"contoso.test\jdoe", false)]
    [InlineData("jdoe@contoso.test", @"CONTOSO\jdoe", false)]
    [InlineData(@"CONTOSO\jdoe", @"CONTOSO\other", false)]
    public void TheLogonNameRefusesAGranteeAsAString_ExceptADomainQualifiedOneOfADomainItDoesNotCarry_WhichIsTheDirectorysToSay(
        string logonName, string grantee, bool refusedAsAString) =>
        Assert.Equal(refusedAsAString, PermissionValidator.LogonNameIsTheGrantee(logonName, grantee));

    // ---- who the operator is ---------------------------------------------------------------------

    [Fact]
    public async Task TheOperatorIsPutToExchange_AsTheDirectorysUserPrincipalNameForTheirSid_NotTheLogonName()
    {
        // Exchange knows the operator by their UPN and by an alias only it carries, and not by the logon name; it names
        // their mailbox by an address the directory does not carry either. The string match misses the alias and the
        // directory holds neither address, so only Exchange - asked about the right name - can say the two are one mailbox.
        var resolver = ExchangeKnowsTheTarget();
        var own = Recipient("jdoe.mailbox@contoso.test", "ext-jdoe");
        resolver.ResolveRecipientAsync(Upn).Returns(own);
        resolver.ResolveRecipientAsync(CloudAlias).Returns(own);

        var result = await _h.NothingProtectedValidator(resolver).ValidateSelfGrantAsync(Jdoe, Jdoe.Identity?.Name, CloudAlias);

        Assert.Equal(SelfGrantRefusal, result);
        await resolver.Received().ResolveRecipientAsync(Upn);
        await resolver.DidNotReceive().ResolveRecipientAsync(Logon);
        Assert.Contains(_h.Forest.Searches, search => search.Contains($"(objectSid={_jdoe.Sid})", StringComparison.Ordinal)
            && search.StartsWith($"Get-ADObject {SelfGrantDirectoryStandIn.GlobalCatalogEndpoint} ", StringComparison.Ordinal));
        Assert.Empty(_h.Forest.Errors);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AUserPrincipalNameClaim_IsPutToExchangeAsGiven(bool withSid)
    {
        // A sign-in that carries a UPN claim names the operator itself; the directory is then asked by the SID when there
        // is one, else by that UPN - which this forest holds no account for, so nothing on-premises can be the operator.
        const string claimed = "jdoe.claim@contoso.test";
        var resolver = ExchangeKnowsTheTarget();
        var own = Recipient(claimed, "ext-jdoe");
        resolver.ResolveRecipientAsync(claimed).Returns(own);
        resolver.ResolveRecipientAsync(CloudAlias).Returns(own);
        var principal = SelfGrantDirectoryStandIn.Principal(Logon, withSid ? _jdoe.Sid : null, upn: claimed);

        var result = await _h.NothingProtectedValidator(resolver).ValidateSelfGrantAsync(principal, principal?.Identity?.Name, CloudAlias);

        Assert.Equal(SelfGrantRefusal, result);
        await resolver.DidNotReceive().ResolveRecipientAsync(Upn);
        Assert.Empty(_h.Forest.Errors);
    }

    public static TheoryData<string> UnestablishedOperators =>
    [
        "no principal", "not signed in", "neither claim", "malformed SID", "SID unknown", "SID twice", "no UPN",
        "runspace", "module", "forest", "no catalog", "read fails",
    ];

    [Theory]
    [MemberData(nameof(UnestablishedOperators))]
    public async Task AnOperatorTheDirectoryCannotEstablish_IsRefused_AndExchangeIsNotAsked(string shape)
    {
        // Who is granting has to be established before anything can be compared with them. Every way it cannot be is a
        // check that could not be completed - never a grant cleared by the string match alone.
        var resolver = ExchangeKnowsTheTarget();
        ClaimsPrincipal? principal = Jdoe;
        var unreadable = "the on-premises directory could not be read";
        string reason;
        switch (shape)
        {
            case "no principal":
                principal = null;
                reason = "the signed-in operator could not be identified";
                break;
            case "not signed in":
                principal = SelfGrantDirectoryStandIn.Principal(Logon, _jdoe.Sid, authenticated: false);
                reason = "the signed-in operator could not be identified";
                break;
            case "neither claim":
                principal = SelfGrantDirectoryStandIn.Principal(Logon);
                reason = $"the signed-in operator '{Logon}' carries neither a user principal name nor a security identifier";
                break;
            case "malformed SID":
                principal = SelfGrantDirectoryStandIn.Principal(Logon, "BA");
                reason = $"the signed-in operator '{Logon}' carries a malformed security identifier";
                break;
            case "SID unknown":
                principal = SelfGrantDirectoryStandIn.Principal(Logon, SelfGrantDirectoryStandIn.DomainSid + "-9999");
                reason = $"the on-premises directory holds no account for the signed-in operator '{Logon}'";
                break;
            case "SID twice":
                _h.Forest.Add(new SelfGrantDirectoryStandIn.Entry
                {
                    Dn = $"CN=jdoe-copy,OU=Staff,{SelfGrantDirectoryStandIn.OtherDomainDn}",
                    Class = "user",
                    Sid = _jdoe.Sid,
                    Upn = "jdoe-copy@contoso.test",
                });
                reason = $"the on-premises directory holds 2 accounts for the signed-in operator '{Logon}'";
                break;
            case "no UPN":
                var noUpn = _h.Forest.AddUser("noupn");
                principal = SelfGrantDirectoryStandIn.Principal(@"CONTOSO\noupn", noUpn.Sid);
                reason = @"the signed-in operator 'CONTOSO\noupn' has no user principal name in the on-premises directory";
                break;
            case "runspace":
                _h.Forest.RunspaceFailure = "the session could not be created";
                reason = unreadable;
                break;
            case "module":
                _h.Forest.Failures["Import-Module"] = "The specified module 'ActiveDirectory' was not loaded because no valid module file was found.";
                reason = unreadable;
                break;
            case "forest":
                _h.Forest.Failures["Get-ADForest"] = "Unable to find a default server with Active Directory Web Services running.";
                reason = unreadable;
                break;
            case "no catalog":
                _h.Forest.GlobalCatalogs = [];
                reason = unreadable;
                break;
            default:
                _h.Forest.Failures["Get-ADObject (objectSid="] = "The server has returned the following error: invalid enumeration context.";
                reason = unreadable;
                break;
        }

        var result = await _h.NothingProtectedValidator(resolver).ValidateSelfGrantAsync(principal, principal?.Identity?.Name, Other);

        Assert.Equal(IncompleteBecause(reason), result);
        await resolver.DidNotReceive().ResolveRecipientAsync(Arg.Any<string>());
        Assert.Equal(0, _h.Connects);
        Assert.Empty(_h.Forest.Errors);
    }

    // ---- the directory, every time ---------------------------------------------------------------

    [Theory]
    [InlineData(OnPremAlias)]
    [InlineData(Nickname)]
    [InlineData("the account's DN")]
    public async Task AGranteeOnlyTheDirectoryNames_IsComparedAsADirectoryObject_AndTheOperatorIsRefused(string grantee)
    {
        // Exchange has no recipient for any of these, so its comparison cannot see them - and on the on-premises path it is
        // not Exchange Online that resolves the grantee. The directory names each as the operator's own account.
        if (grantee == "the account's DN")
            grantee = _jdoe.Dn;
        var resolver = ExchangeKnowsTheTarget();
        resolver.ResolveRecipientAsync(Upn).Returns(Recipient(Upn, "ext-jdoe"));

        var result = await _h.NothingProtectedValidator(resolver).ValidateSelfGrantAsync(Jdoe, Jdoe.Identity?.Name, grantee);

        Assert.Equal(SelfGrantRefusal, result);
        Assert.Empty(_h.Forest.Errors);
    }

    [Fact]
    public async Task AnotherDirectoryObjectCarryingTheOperatorsPrimaryAddress_IsTheOperator()
    {
        // Not their account, but the object their primary address belongs to - the mailbox Exchange would grant on.
        _h.Forest.Add(new SelfGrantDirectoryStandIn.Entry
        {
            Dn = $"CN=jdoe-linked,OU=Resources,{SelfGrantDirectoryStandIn.DomainDn}",
            Class = "user",
            Sam = "jdoe-linked",
            Proxies = [$"SMTP:{Upn}"],
        });
        var resolver = ExchangeKnowsTheTarget();

        var result = await _h.NothingProtectedValidator(resolver).ValidateSelfGrantAsync(Jdoe, Jdoe.Identity?.Name, "jdoe-linked");

        Assert.Equal(SelfGrantRefusal, result);
        Assert.Empty(_h.Forest.Errors);
    }

    [Theory]
    [InlineData("S-1-5-32-544", true)]
    [InlineData("S-1-5-21-1111111111-2222222222-3333333333-7777", false)]
    public async Task AGranteeTypedAsTheDistinguishedNameOfAListedWindowsPrincipal_IsRefusedByWhatItIs_NotByItsMembership(string sid, bool listed)
    {
        // The operator is not a member: only what the object is can refuse it.
        var dn = $"CN=Administrators,CN=Builtin,{SelfGrantDirectoryStandIn.DomainDn}";
        _h.Forest.Add(new SelfGrantDirectoryStandIn.Entry { Dn = dn, Class = "group", Sam = "Administrators", Sid = sid, Members = [_other.Dn] });
        var resolver = ExchangeKnowsTheTarget();
        resolver.ResolveRecipientAsync(Upn).Returns(Recipient(Upn, "ext-jdoe"));

        var result = await _h.NothingProtectedValidator(resolver).ValidateSelfGrantAsync(Jdoe, Jdoe.Identity?.Name, dn);

        if (listed)
        {
            Assert.Equal($"Refused: '{dn}' resolved to the Windows principal BUILTIN\\Administrators (S-1-5-32-544), not to an account, and a name that "
                + "does not spell such a principal never selects one: to name it deliberately, type its SID (S-1-5-32-544) or its full name "
                + "(BUILTIN\\Administrators). Nothing was written.", result);
        }
        else
        {
            Assert.Null(result);
        }
    }

    [Fact]
    public async Task ADirectoryObjectThatIsNotTheOperator_IsAllowed()
    {
        // The control: both directories name someone else.
        var resolver = ExchangeKnowsTheTarget();
        resolver.ResolveRecipientAsync(Upn).Returns(Recipient(Upn, "ext-jdoe"));
        resolver.ResolveRecipientAsync(Other).Returns(Recipient(Other, "ext-other"));

        var result = await _h.NothingProtectedValidator(resolver).ValidateSelfGrantAsync(Jdoe, Jdoe.Identity?.Name, Other);

        Assert.Null(result);
        // aud-a69: the grantee is looked up under the directory-read credential.
        Assert.Equal(ExchangeWriteHarness.DirectoryReadAccount, Assert.Single(_h.Forest.CallsAs, read => read.Call == GranteeLookup(Other, Other)).As);
        Assert.Empty(_h.Forest.Errors);
    }

    [Fact]
    public async Task AGranteeTheDirectoryCannotBeAskedAbout_IsRefused_AsIncomplete()
    {
        _h.Forest.Failures["Get-ADObject (mailNickname="] = "The server is not operational.";
        var resolver = ExchangeKnowsTheTarget();

        var result = await _h.NothingProtectedValidator(resolver).ValidateSelfGrantAsync(Jdoe, Jdoe.Identity?.Name, Other);

        Assert.Equal(IncompleteBecause($"the on-premises directory could not resolve '{Other}'"), result);
    }

    // ---- groups ----------------------------------------------------------------------------------

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task AGroupTheOperatorIsADirectMemberOf_IsRefused(bool otherDomain, bool universal)
    {
        // Their own domain's group and a universal one, both in the token their own domain computes for them (kd-88); and a
        // domain-local group of another domain - the scope a group of another domain needs to hold them at all - asked in its
        // own domain, the only place its links are held (aud-a52: the evaluator's reads).
        var domain = otherDomain ? SelfGrantDirectoryStandIn.OtherDomainDn : SelfGrantDirectoryStandIn.DomainDn;
        var group = _h.Forest.AddGroup("Mailbox Delegates", mail: Delegates, domainDn: domain,
            domainSid: otherDomain ? SelfGrantDirectoryStandIn.OtherDomainSid : SelfGrantDirectoryStandIn.DomainSid,
            universal: universal, domainLocal: otherDomain && !universal, members: [_other, _jdoe]);
        var resolver = ExchangeKnowsTheTarget();
        resolver.ResolveRecipientAsync(Delegates).Returns(GroupRecipient(Delegates));

        var result = await _h.NothingProtectedValidator(resolver).ValidateSelfGrantAsync(Jdoe, Jdoe.Identity?.Name, Delegates);

        Assert.Equal(otherDomain && !universal ? MemberPathUnread("Mailbox Delegates") : MemberOf("Mailbox Delegates"), result);
        string[] seeds = [_jdoe.Dn, _h.Forest.DomainUsers.Dn];
        var decisive = (otherDomain, universal) switch
        {
            (true, false) => $"Get-ADGroup fabrikam.test {ProtectedGroupMembership.GroupContainsAnyFilter(group.Dn, seeds)}",
            _ => $"Get-ADObject contoso.test {ProtectedGroupMembership.GroupLookupFilter(GroupLookupKey.Sid, _jdoe.Sid!)} {SelfGrantDirectoryStandIn.TokenGroups}",
        };
        Assert.Contains(decisive, _h.Forest.Searches);
        Assert.Empty(_h.Forest.Errors);
    }

    [Fact]
    public async Task TheOperatorsPrimaryGroup_IsAGroupTheyAreAMemberOf()
    {
        // No member link holds an account in its primary group; primaryGroupID does. The grantee names both domains'
        // Domain Users groups; the operator's own domain's is their primary group.
        var resolver = ExchangeKnowsTheTarget();

        var result = await _h.NothingProtectedValidator(resolver).ValidateSelfGrantAsync(Jdoe, Jdoe.Identity?.Name, "Domain Users");

        Assert.Equal(IsPrimaryGroup("Domain Users"), result);
        Assert.Empty(_h.Forest.Errors);
    }

    [Fact]
    public async Task AGroupWithoutTheOperator_IsAllowed_AndItsMembershipIsAskedInItsOwnDomain()
    {
        var group = _h.Forest.AddGroup("Shared Readers", mail: Delegates, domainDn: SelfGrantDirectoryStandIn.OtherDomainDn,
            domainSid: SelfGrantDirectoryStandIn.OtherDomainSid, domainLocal: true, members: [_other]);
        var resolver = ExchangeKnowsTheTarget();
        resolver.ResolveRecipientAsync(Delegates).Returns(GroupRecipient(Delegates));

        var result = await _h.NothingProtectedValidator(resolver).ValidateSelfGrantAsync(Jdoe, Jdoe.Identity?.Name, Delegates);

        Assert.Null(result);
        var server = SelfGrantDirectoryStandIn.DomainName(SelfGrantDirectoryStandIn.OtherDomainDn);
        Assert.Contains($"Get-ADGroup {server} {ProtectedGroupMembership.ExactDnFilter(group.Dn)}", _h.Forest.Searches);
        Assert.Contains($"Get-ADGroup {server} {ProtectedGroupMembership.GroupContainsAnyFilter(group.Dn, [_jdoe.Dn, _h.Forest.DomainUsers.Dn])}",
            _h.Forest.Searches);
        Assert.Empty(_h.Forest.Errors);
    }

    [Theory]
    [InlineData("the member read fails")]
    [InlineData("the group's domain cannot be reached")]
    [InlineData("the group's domain does not answer for it")]
    public async Task AMembershipThatCannotBeRead_IsRefused_AsIncomplete(string shape)
    {
        // The operator is not a member here: the refusal is the unanswered question, not the answer.
        _h.Forest.AddGroup("Mailbox Delegates", mail: Delegates, domainDn: SelfGrantDirectoryStandIn.OtherDomainDn,
            domainSid: SelfGrantDirectoryStandIn.OtherDomainSid, catalogOnly: shape == "the group's domain does not answer for it",
            domainLocal: true, members: [_other]);
        if (shape == "the member read fails")
            _h.Forest.Failures["Get-ADGroup member"] = "The server has returned the following error: invalid enumeration context.";
        if (shape == "the group's domain cannot be reached")
            _h.Forest.Failures["Get-ADGroup fabrikam.test"] = SelfGrantDirectoryStandIn.UnreachableServer;
        var resolver = ExchangeKnowsTheTarget();
        resolver.ResolveRecipientAsync(Delegates).Returns(GroupRecipient(Delegates));

        var result = await _h.NothingProtectedValidator(resolver).ValidateSelfGrantAsync(Jdoe, Jdoe.Identity?.Name, Delegates);

        Assert.Equal(IncompleteBecause($"whether you are a member of the group '{Delegates}' could not be read"), result);
    }

    [Fact]
    public async Task ASyncedGroupExchangeNamesThatTheDirectoryDoesNotHold_IsRefused_AsIncomplete()
    {
        // Exchange calls it synced, so its membership is the directory's - and the directory does not hold it.
        const string syncedGroup = "synced-team@contoso.test";
        var resolver = ExchangeKnowsTheTarget();
        resolver.ResolveRecipientAsync(syncedGroup).Returns(GroupRecipient(syncedGroup));

        var result = await _h.NothingProtectedValidator(resolver).ValidateSelfGrantAsync(Jdoe, Jdoe.Identity?.Name, syncedGroup);

        Assert.Equal(IncompleteBecause(
            $"'{syncedGroup}' is a group the on-premises directory does not hold, so whether you are a member could not be checked"), result);
        await resolver.DidNotReceive().ReadGroupMembersAsync(Arg.Any<string>());
        Assert.Empty(_h.Forest.Errors);
    }

    // ---- aud-a52: nested groups ------------------------------------------------------------------

    public static TheoryData<string> NestedChains =>
    [
        "in their own domain", "a domain-local group of another domain", "universal groups across domains",
        "their primary group", "three deep",
    ];

    [Theory]
    [MemberData(nameof(NestedChains))]
    public async Task AGroupHoldingTheOperatorThroughAnotherGroup_IsRefused(string chain)
    {
        // The granted group holds the operator only through a group nested in it, or through their primary group, so no
        // member link of its own names them: the check that read direct links alone allowed each of these.
        const string OtherDomain = SelfGrantDirectoryStandIn.OtherDomainDn;
        const string OtherDomainSid = SelfGrantDirectoryStandIn.OtherDomainSid;
        switch (chain)
        {
            case "in their own domain":
                var team = _h.Forest.AddGroup("Inner Team", members: [_jdoe]);
                _h.Forest.AddGroup("Mailbox Delegates", mail: Delegates, members: [team]);
                break;
            case "a domain-local group of another domain":
                var global = _h.Forest.AddGroup("Inner Team", members: [_jdoe]);
                _h.Forest.AddGroup("Mailbox Delegates", mail: Delegates, domainDn: OtherDomain, domainSid: OtherDomainSid, domainLocal: true, members: [global]);
                break;
            case "universal groups across domains":
                var universal = _h.Forest.AddGroup("Inner Team", universal: true, members: [_jdoe]);
                _h.Forest.AddGroup("Mailbox Delegates", mail: Delegates, domainDn: OtherDomain, domainSid: OtherDomainSid, universal: true, members: [universal]);
                break;
            case "their primary group":
                _h.Forest.AddGroup("Mailbox Delegates", mail: Delegates, domainDn: OtherDomain, domainSid: OtherDomainSid, domainLocal: true,
                    members: [_h.Forest.DomainUsers]);
                break;
            default:
                var first = _h.Forest.AddGroup("First Team", members: [_jdoe]);
                var second = _h.Forest.AddGroup("Second Team", members: [first]);
                _h.Forest.AddGroup("Mailbox Delegates", mail: Delegates, domainDn: OtherDomain, domainSid: OtherDomainSid, domainLocal: true, members: [second]);
                break;
        }
        var resolver = ExchangeKnowsTheTarget();
        resolver.ResolveRecipientAsync(Delegates).Returns(GroupRecipient(Delegates));

        var result = await _h.NothingProtectedValidator(resolver).ValidateSelfGrantAsync(Jdoe, Jdoe.Identity?.Name, Delegates);

        Assert.Equal(chain switch
        {
            "in their own domain" or "universal groups across domains" => MemberThrough("Mailbox Delegates", "'Inner Team'"),
            // The only link is held by a domain-local group of another domain: the path is not on any link the trace reads.
            _ => MemberPathUnread("Mailbox Delegates"),
        }, result);
        Assert.Empty(_h.Forest.Errors);
    }

    [Fact]
    public async Task AGroupNestingOnlyOthers_IsAllowed()
    {
        var team = _h.Forest.AddGroup("Inner Team", members: [_other]);
        _h.Forest.AddGroup("Mailbox Delegates", mail: Delegates, domainDn: SelfGrantDirectoryStandIn.OtherDomainDn,
            domainSid: SelfGrantDirectoryStandIn.OtherDomainSid, domainLocal: true, members: [team]);
        var resolver = ExchangeKnowsTheTarget();
        resolver.ResolveRecipientAsync(Delegates).Returns(GroupRecipient(Delegates));

        var result = await _h.NothingProtectedValidator(resolver).ValidateSelfGrantAsync(Jdoe, Jdoe.Identity?.Name, Delegates);

        Assert.Null(result);
        Assert.Empty(_h.Forest.Errors);
    }

    [Fact]
    public async Task ANestedMembershipThatCannotBeRead_IsRefused_AsIncomplete()
    {
        // The operator's token cannot be read - the read the universal nesting comes from since kd-88 - so a universal
        // chain to the operator cannot be ruled out.
        _h.Forest.AddGroup("Mailbox Delegates", mail: Delegates, members: [_other]);
        _h.Forest.Failures["Get-ADObject " + SelfGrantDirectoryStandIn.TokenGroups] = "The server is not operational.";
        var resolver = ExchangeKnowsTheTarget();
        resolver.ResolveRecipientAsync(Delegates).Returns(GroupRecipient(Delegates));

        var result = await _h.NothingProtectedValidator(resolver).ValidateSelfGrantAsync(Jdoe, Jdoe.Identity?.Name, Delegates);

        Assert.Equal(IncompleteBecause($"whether you are a member of the group '{Delegates}' could not be read"), result);
    }

    // ---- aud-a52: a group only Exchange Online holds ---------------------------------------------

    private const string CloudGroup = "cloud-team@contoso.test";

    private static ExchangeGroupMember Person(string? address, string? objectId) =>
        new(address, objectId, "UserMailbox", "UserMailbox", IsDirSynced: false);

    private static ExchangeGroupMember GroupMember(string address, bool synced) =>
        new(address, "ext-" + address, "MailUniversalSecurityGroup", "MailUniversalSecurityGroup", synced);

    /// <summary>Exchange knows the operator's mailbox, and the grantee as a group only it holds, with these members.</summary>
    private static IIdentityResolver ExchangeHoldsTheCloudGroup(params ExchangeGroupMember[] members)
    {
        var resolver = ExchangeKnowsTheTarget();
        resolver.ResolveRecipientAsync(Upn).Returns(Recipient(Upn, "ext-jdoe"));
        resolver.ResolveRecipientAsync(CloudGroup).Returns(
            new ResolvedRecipient(CloudGroup, "ext-" + CloudGroup, "MailUniversalSecurityGroup", ExistsOnPrem: false));
        resolver.ReadGroupMembersAsync(CloudGroup).Returns((IReadOnlyList<ExchangeGroupMember>)members);
        return resolver;
    }

    [Theory]
    [InlineData("address")]
    [InlineData("object id")]
    public async Task ACloudOnlyGroupHoldingTheOperator_IsRefused_ExchangeAskedForItsMembers(string by)
    {
        // Its membership is Exchange's, so Exchange is asked; it names the operator's recipient among the members - by its
        // address, or by its object id where it reports no address.
        var resolver = ExchangeHoldsTheCloudGroup(Person(Other, "ext-other"),
            by == "address" ? Person(Upn.ToUpperInvariant(), null) : Person(null, "EXT-JDOE"));

        var result = await _h.NothingProtectedValidator(resolver).ValidateSelfGrantAsync(Jdoe, Jdoe.Identity?.Name, CloudGroup);

        Assert.Equal(MemberOf(CloudGroup), result);
        await resolver.Received(1).ReadGroupMembersAsync(CloudGroup);
        Assert.Empty(_h.Forest.Errors);
    }

    // ---- sweep-c item 18: the refusal names the group and the path -------------------------------

    public static TheoryData<string> MembershipPaths => ["direct", "nested", "their primary group", "through their primary group"];

    [Theory]
    [MemberData(nameof(MembershipPaths))]
    public async Task AGroupRefusal_NamesTheGroupAndHowTheOperatorIsInIt_NotAsIfTheyHadNamedThemselves(string path)
    {
        // A grant to a group the operator is in still refuses - it would grant them - but the refusal said "You cannot grant
        // permissions to yourself" for each of these, naming neither the group nor how they are in it.
        var grantee = Delegates;
        string expected;
        switch (path)
        {
            case "direct":
                _h.Forest.AddGroup("Mailbox Delegates", mail: Delegates, members: [_other, _jdoe]);
                expected = MemberOf("Mailbox Delegates");
                break;
            case "nested":
                var first = _h.Forest.AddGroup("First Team", members: [_jdoe]);
                var second = _h.Forest.AddGroup("Second Team", members: [first]);
                _h.Forest.AddGroup("Mailbox Delegates", mail: Delegates, members: [second]);
                expected = MemberThrough("Mailbox Delegates", "'First Team', which is in 'Second Team'");
                break;
            case "their primary group":
                grantee = "Domain Users";
                expected = IsPrimaryGroup("Domain Users");
                break;
            default:
                var staff = _h.Forest.AddGroup("All Staff", members: [_h.Forest.DomainUsers]);
                _h.Forest.AddGroup("Mailbox Delegates", mail: Delegates, members: [staff]);
                expected = MemberThrough("Mailbox Delegates", "your primary group 'Domain Users', which is in 'All Staff'");
                break;
        }
        var resolver = ExchangeKnowsTheTarget();
        resolver.ResolveRecipientAsync(Delegates).Returns(GroupRecipient(Delegates));

        var result = await _h.NothingProtectedValidator(resolver).ValidateSelfGrantAsync(Jdoe, Jdoe.Identity?.Name, grantee);

        Assert.Equal(expected, result);
        Assert.Empty(_h.Forest.Errors);
    }

    [Fact]
    public async Task AGroupRefusal_WhosePathCannotBeRead_StillRefuses_NamingTheGroup()
    {
        // The path is explanation only: the evaluator found the membership, so a trace that cannot read the links changes the
        // wording, never the answer.
        var team = _h.Forest.AddGroup("Inner Team", members: [_jdoe]);
        _h.Forest.AddGroup("Mailbox Delegates", mail: Delegates, members: [team]);
        _h.Forest.Failures["Get-ADObject memberOf"] = "The server is not operational.";
        var resolver = ExchangeKnowsTheTarget();
        resolver.ResolveRecipientAsync(Delegates).Returns(GroupRecipient(Delegates));

        var result = await _h.NothingProtectedValidator(resolver).ValidateSelfGrantAsync(Jdoe, Jdoe.Identity?.Name, Delegates);

        Assert.Equal(MemberPathUnread("Mailbox Delegates"), result);
    }

    [Fact]
    public async Task ACloudOnlyGroupRefusal_NamesTheCloudGroupsExchangeReadThrough_InnermostFirst()
    {
        var resolver = ExchangeHoldsTheCloudGroup(Person(Other, "ext-other"),
            Person(Upn, "ext-jdoe") with { Via = ["outer-list@contoso.test", "inner-list@contoso.test"] });

        var result = await _h.NothingProtectedValidator(resolver).ValidateSelfGrantAsync(Jdoe, Jdoe.Identity?.Name, CloudGroup);

        Assert.Equal(MemberThrough(CloudGroup, "'inner-list@contoso.test', which is in 'outer-list@contoso.test'"), result);
    }

    [Fact]
    public async Task ACloudOnlyGroupWithoutTheOperator_IsAllowed()
    {
        // aud-a43 refused every grant to such a group outright. A cloud group nested in it is among the members Exchange
        // reads; it is not the operator.
        var resolver = ExchangeHoldsTheCloudGroup(Person(Other, "ext-other"), GroupMember("nested-cloud@contoso.test", synced: false),
            Person("third@contoso.test", null));

        var result = await _h.NothingProtectedValidator(resolver).ValidateSelfGrantAsync(Jdoe, Jdoe.Identity?.Name, CloudGroup);

        Assert.Null(result);
        await resolver.Received(1).ReadGroupMembersAsync(CloudGroup);
        Assert.Empty(_h.Forest.Errors);
    }

    [Theory]
    [InlineData("throws")]
    [InlineData("no answer")]
    public async Task ACloudOnlyGroupWhoseMembersCannotBeRead_IsRefused_AsIncomplete(string shape)
    {
        var resolver = ExchangeHoldsTheCloudGroup();
        resolver.ReadGroupMembersAsync(CloudGroup).Returns(shape == "throws"
            ? Task.FromException<IReadOnlyList<ExchangeGroupMember>>(new InvalidOperationException("Exchange Online is unreachable"))
            : Task.FromResult<IReadOnlyList<ExchangeGroupMember>>(null!));

        var result = await _h.NothingProtectedValidator(resolver).ValidateSelfGrantAsync(Jdoe, Jdoe.Identity?.Name, CloudGroup);

        Assert.Equal(IncompleteBecause($"whether you are a member of the group '{CloudGroup}' could not be read"), result);
    }

    [Fact]
    public async Task ACloudOnlyGroup_WhenExchangeHoldsNoRecipientForTheOperator_IsRefused_AsIncomplete()
    {
        // There is nobody to compare its members with.
        var resolver = ExchangeHoldsTheCloudGroup(Person(Other, "ext-other"));
        resolver.ResolveRecipientAsync(Upn).Returns((ResolvedRecipient?)null);

        var result = await _h.NothingProtectedValidator(resolver).ValidateSelfGrantAsync(Jdoe, Jdoe.Identity?.Name, CloudGroup);

        Assert.Equal(IncompleteBecause(
            $"Exchange Online holds no recipient for you, so whether you are a member of the group '{CloudGroup}' could not be checked"), result);
        await resolver.DidNotReceive().ReadGroupMembersAsync(Arg.Any<string>());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ACloudOnlyGroupMemberThatCannotBeCompared_IsRefused_AsIncomplete(bool memberHasObjectId)
    {
        // A member with no address cannot be told apart from the operator without an object id on both sides.
        var resolver = ExchangeHoldsTheCloudGroup(Person(Other, "ext-other"), Person(null, memberHasObjectId ? "ext-someone" : null));
        if (memberHasObjectId)
            resolver.ResolveRecipientAsync(Upn).Returns(Recipient(Upn, null));

        var result = await _h.NothingProtectedValidator(resolver).ValidateSelfGrantAsync(Jdoe, Jdoe.Identity?.Name, CloudGroup);

        Assert.Equal(IncompleteBecause($"whether you are a member of the group '{CloudGroup}' could not be read"), result);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ASyncedGroupInACloudOnlyGroup_IsAskedOfTheDirectory(bool operatorInside)
    {
        // Exchange lists a synced group in the cloud-only one and does not read into it: its membership is the directory's,
        // which holds the groups nested in it that Exchange does not list at all.
        const string synced = "synced-team@contoso.test";
        var hidden = _h.Forest.AddGroup("Hidden Team", members: [operatorInside ? _jdoe : _other]);
        _h.Forest.AddGroup("Synced Team", mail: synced, members: [hidden]);
        var resolver = ExchangeHoldsTheCloudGroup(Person(Other, "ext-other"), GroupMember(synced, synced: true));

        var result = await _h.NothingProtectedValidator(resolver).ValidateSelfGrantAsync(Jdoe, Jdoe.Identity?.Name, CloudGroup);

        Assert.Equal(operatorInside ? MemberThrough(CloudGroup, "'Hidden Team', which is in 'Synced Team'") : null, result);
        Assert.Empty(_h.Forest.Errors);
    }

    [Fact]
    public async Task ASyncedGroupInACloudOnlyGroup_ThatTheDirectoryDoesNotHold_IsRefused_AsIncomplete()
    {
        var resolver = ExchangeHoldsTheCloudGroup(Person(Other, "ext-other"), GroupMember("synced-gone@contoso.test", synced: true));

        var result = await _h.NothingProtectedValidator(resolver).ValidateSelfGrantAsync(Jdoe, Jdoe.Identity?.Name, CloudGroup);

        Assert.Equal(IncompleteBecause($"whether you are a member of the group '{CloudGroup}' could not be read"), result);
        Assert.Empty(_h.Forest.Errors);
    }

    // ---- aud-a60: a Microsoft 365 group; membership read under the directory-read credential -------------------

    private const string Microsoft365Group = "m365-team@contoso.test";

    /// <summary>Exchange knows the operator's mailbox, and the grantee as a Microsoft 365 group in the shape Get-Recipient gives.</summary>
    private static IIdentityResolver ExchangeHoldsAMicrosoft365Group(params ExchangeGroupMember[] members)
    {
        var resolver = ExchangeKnowsTheTarget();
        resolver.ResolveRecipientAsync(Upn).Returns(Recipient(Upn, "ext-jdoe"));
        resolver.ResolveRecipientAsync(Microsoft365Group).Returns(new ResolvedRecipient(
            Microsoft365Group, "ext-" + Microsoft365Group, "UserMailbox", ExistsOnPrem: false, RecipientTypeDetails: "GroupMailbox"));
        resolver.ReadGroupMembersAsync(Microsoft365Group).Returns((IReadOnlyList<ExchangeGroupMember>)members);
        return resolver;
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AMicrosoft365Group_InTheShapeGetRecipientGives_IsCheckedAgainstItsMembers(bool operatorInside)
    {
        // Get-Recipient reports a Microsoft 365 group with RecipientType UserMailbox and RecipientTypeDetails GroupMailbox. Read
        // by its type alone it was a person: Exchange was never asked for its members, and a grant to one holding the operator
        // went through.
        var resolver = ExchangeHoldsAMicrosoft365Group(Person(Other, "ext-other"),
            operatorInside ? Person(Upn, "ext-jdoe") : Person("third@contoso.test", "ext-third"));

        var result = await _h.NothingProtectedValidator(resolver).ValidateSelfGrantAsync(Jdoe, Jdoe.Identity?.Name, Microsoft365Group);

        Assert.Equal(operatorInside ? MemberOf(Microsoft365Group) : null, result);
        await resolver.Received(1).ReadGroupMembersAsync(Microsoft365Group);
        Assert.Empty(_h.Forest.Errors);
    }

    public static TheoryData<string> HiddenLinks => ["the granted group's own", "a group nested in it"];

    [Theory]
    [MemberData(nameof(HiddenLinks))]
    public async Task AMembershipTheSessionIdentityCannotSee_IsReadUnderTheDirectoryReadCredential_AndRefused(string hidden)
    {
        // The directory finds the group but shows its member links only to an identity that may read them: any other read
        // gets no rows, not an error, and the evaluator took no rows for "not a member". Under the protected-principal
        // directory-read credential - the one the protected-principal check reads with - the links are there.
        if (hidden == "the granted group's own")
        {
            _h.Forest.AddGroup("Mailbox Delegates", mail: Delegates, membersHiddenFromSession: true, members: [_other, _jdoe]);
        }
        else
        {
            var team = _h.Forest.AddGroup("Inner Team", membersHiddenFromSession: true, members: [_jdoe]);
            _h.Forest.AddGroup("Mailbox Delegates", mail: Delegates, members: [team]);
        }
        var resolver = ExchangeKnowsTheTarget();
        resolver.ResolveRecipientAsync(Delegates).Returns(GroupRecipient(Delegates));

        var result = await _h.NothingProtectedValidator(resolver).ValidateSelfGrantAsync(Jdoe, Jdoe.Identity?.Name, Delegates);

        Assert.Equal(hidden == "a group nested in it" ? MemberThrough("Mailbox Delegates", "'Inner Team'") : MemberOf("Mailbox Delegates"), result);
        Assert.NotEmpty(_h.Forest.MembershipReads);
        Assert.All(_h.Forest.CallsAs.Where(read => read.Call.StartsWith("Get-ADGroup ", StringComparison.Ordinal)),
            read => Assert.Equal(ExchangeWriteHarness.DirectoryReadAccount, read.As));
        // kd-88: the operator's groups are their token, read under the credential; the catalog is not needed for it.
        Assert.Contains(_h.Forest.CallsAs, read => read.Call.EndsWith(" " + SelfGrantDirectoryStandIn.TokenGroups, StringComparison.Ordinal)
            && read.As == ExchangeWriteHarness.DirectoryReadAccount);
        // The operator's own lookup stays the session's: a resolver read, outside this finding. aud-a69: the grantee's is the
        // credential's.
        Assert.Contains(_h.Forest.CallsAs, read => read.As is null
            && read.Call.StartsWith($"Get-ADObject {SelfGrantDirectoryStandIn.GlobalCatalogEndpoint} ", StringComparison.Ordinal)
            && read.Call.Contains($"(objectSid={_jdoe.Sid})", StringComparison.Ordinal));
        Assert.Equal(ExchangeWriteHarness.DirectoryReadAccount, Assert.Single(_h.Forest.CallsAs, read => read.Call == GranteeLookup(Delegates, Delegates)).As);
        Assert.Equal(1, _h.DirectoryReadFetches);
        Assert.Empty(_h.Forest.Errors);
    }

    // aud-a70 (6): "the fetch is cancelled" too - no operator's cancel reaches the check's fetch, so a cancellation from it is
    // a fetch that failed.
    public static TheoryData<string> CredentialsNotToBeHad =>
        ["not configured", "its setting cannot be read", "not retrieved", "the fetch throws", "the fetch is cancelled", "a blank account"];

    /// <summary>
    /// A validator over <paramref name="resolver"/> whose directory-read credential cannot be had as <paramref name="shape"/>
    /// says (one of <see cref="CredentialsNotToBeHad"/>), and the problem its refusal names.
    /// </summary>
    private (PermissionValidator Validator, string Problem) WithoutTheCredential(IIdentityResolver resolver, string shape)
    {
        var validator = shape == "its setting cannot be read"
            ? _h.NothingProtectedValidator(resolver, UnreadableModuleConfig())
            : _h.NothingProtectedValidator(resolver);
        var problem = PermissionValidator.DirectoryReadCredentialNotRetrieved;
        switch (shape)
        {
            case "not configured":
                ClearTheDirectoryReadSecretId();
                problem = PermissionValidator.DirectoryReadCredentialNotConfigured;
                break;
            case "its setting cannot be read":
                problem = PermissionValidator.DirectoryReadCredentialUnreadable;
                break;
            case "not retrieved":
                validator.DirectoryReadSecretFetch = _ => Task.FromResult<(string username, string password, string domain)?>(null);
                break;
            case "the fetch throws":
                validator.DirectoryReadSecretFetch = _ =>
                    Task.FromException<(string username, string password, string domain)?>(new InvalidOperationException("the secret store is unreachable"));
                break;
            case "the fetch is cancelled":
                validator.DirectoryReadSecretFetch = _ =>
                    Task.FromCanceled<(string username, string password, string domain)?>(new CancellationToken(canceled: true));
                break;
            default:
                validator.DirectoryReadSecretFetch = _ => Task.FromResult<(string username, string password, string domain)?>((" ", "secret", "CONTOSO"));
                break;
        }
        return (validator, problem);
    }

    [Theory]
    [MemberData(nameof(CredentialsNotToBeHad))]
    public async Task AGroupGrant_WithoutTheDirectoryReadCredential_IsRefused_AsIncomplete_AndNoMembershipIsRead(string shape)
    {
        // The operator is not a member here: the refusal is the question nothing may answer without the credential. The
        // session identity is never asked in its place - its "no rows" is no answer.
        _h.Forest.AddGroup("Mailbox Delegates", mail: Delegates, members: [_other]);
        var resolver = ExchangeKnowsTheTarget();
        resolver.ResolveRecipientAsync(Delegates).Returns(GroupRecipient(Delegates));
        var (validator, problem) = WithoutTheCredential(resolver, shape);

        var result = await validator.ValidateSelfGrantAsync(Jdoe, Jdoe.Identity?.Name, Delegates);

        Assert.Equal(IncompleteBecause($"whether you are a member of the group '{Delegates}' could not be read: {problem}"), result);
        Assert.Empty(_h.Forest.MembershipReads);
        Assert.DoesNotContain(_h.Forest.Calls.Cast<string>(), call => call.StartsWith("Get-ADGroup ", StringComparison.Ordinal));
        Assert.Empty(_h.Forest.Errors);
    }

    [Theory]
    [MemberData(nameof(CredentialsNotToBeHad))]
    public async Task AGrantToAPerson_WithoutTheDirectoryReadCredential_IsRefused_AsIncomplete_AndNotLookedUp(string shape)
    {
        // aud-a70 (6), owner ruling 2026-10-26. A deployment without the credential granted to a person Exchange names: the
        // directory's lookup of the grantee ran as the session, so an object the name also reaches there and that identity
        // cannot see was never compared (aud-a69's residual). Every grant is refused now, in the lookup's words, and nothing
        // is looked up as the session in the credential's place. Exchange's own comparison still runs first.
        var resolver = ExchangeKnowsTheTarget();
        resolver.ResolveRecipientAsync(Upn).Returns(Recipient(Upn, "ext-jdoe"));
        resolver.ResolveRecipientAsync(Other).Returns(Recipient(Other, "ext-other"));
        var (validator, problem) = WithoutTheCredential(resolver, shape);

        var result = await validator.ValidateSelfGrantAsync(Jdoe, Jdoe.Identity?.Name, Other);

        Assert.Equal(IncompleteBecause($"the on-premises directory could not resolve '{Other}': {problem}"), result);
        await resolver.Received(1).ResolveRecipientAsync(Other);
        Assert.DoesNotContain(_h.Forest.Calls.Cast<string>(), call => call == GranteeLookup(Other, Other));
        Assert.Empty(_h.Forest.MembershipReads);
        Assert.Empty(_h.Forest.Errors);
    }

    [Theory]
    [MemberData(nameof(CredentialsNotToBeHad))]
    public async Task ACloudOnlyGroup_WithoutTheDirectoryReadCredential_IsRefused_AsIncomplete_AndItsMembersAreNotRead(string shape)
    {
        // aud-a70 (6). A group only Exchange Online holds, with no synced group among its members, needed no directory read
        // and was granted without the credential once Exchange had read its members - its name looked up as the session.
        // Refused now, before its members are read, in the group refusal's words.
        var resolver = ExchangeHoldsTheCloudGroup(Person(Other, "ext-other"));
        var (validator, problem) = WithoutTheCredential(resolver, shape);

        var result = await validator.ValidateSelfGrantAsync(Jdoe, Jdoe.Identity?.Name, CloudGroup);

        Assert.Equal(IncompleteBecause($"whether you are a member of the group '{CloudGroup}' could not be read: {problem}"), result);
        await resolver.DidNotReceive().ReadGroupMembersAsync(Arg.Any<string>());
        Assert.DoesNotContain(_h.Forest.Calls.Cast<string>(), call => call == GranteeLookup(CloudGroup, CloudGroup));
        Assert.Empty(_h.Forest.MembershipReads);
        Assert.Empty(_h.Forest.Errors);
    }

    // ---- aud-a70 (7): an operator known only by a UPN claim is looked up under the directory-read credential ---------------

    /// <summary>The operator's lookup by <paramref name="upn"/>, at the catalog.</summary>
    private static bool LooksUpTheOperatorBy(string call, string upn) =>
        call.StartsWith($"Get-ADObject {SelfGrantDirectoryStandIn.GlobalCatalogEndpoint} ", StringComparison.Ordinal)
        && call.Contains($"(userPrincipalName={upn})", StringComparison.Ordinal);

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AnOperatorKnownByTheirUpnClaim_HiddenFromTheSessionIdentity_IsFoundUnderTheDirectoryReadCredential(bool operatorInside)
    {
        // A sign-in that carries a UPN claim and no SID - which Negotiate never gives - was looked up as the session: an account
        // that identity cannot see read as no account, no on-premises group was then asked about, and a grant to a group holding
        // the operator went through.
        const string claimed = "jd.hidden@contoso.test";
        var hidden = _h.Forest.Add(new SelfGrantDirectoryStandIn.Entry
        {
            Dn = $"CN=jd.hidden,OU=Staff,{SelfGrantDirectoryStandIn.DomainDn}",
            Class = "user",
            Upn = claimed,
            Mail = claimed,
            Sam = "jd.hidden",
            Sid = SelfGrantDirectoryStandIn.DomainSid + "-7001",
            PrimaryGroupId = SelfGrantDirectoryStandIn.DomainUsersRid,
            Proxies = [$"SMTP:{claimed}"],
            HiddenFromSession = true,
        });
        _h.Forest.AddGroup("Mailbox Delegates", mail: Delegates, members: [operatorInside ? hidden : _other]);
        var resolver = ExchangeKnowsTheTarget();
        resolver.ResolveRecipientAsync(claimed).Returns(Recipient(claimed, "ext-jd-hidden"));
        resolver.ResolveRecipientAsync(Delegates).Returns(GroupRecipient(Delegates));
        var principal = SelfGrantDirectoryStandIn.Principal(@"CONTOSO\jd.hidden", upn: claimed);

        var result = await _h.NothingProtectedValidator(resolver).ValidateSelfGrantAsync(principal, principal?.Identity?.Name, Delegates);

        Assert.Equal(operatorInside ? MemberOf("Mailbox Delegates") : null, result);
        Assert.Equal(ExchangeWriteHarness.DirectoryReadAccount, Assert.Single(_h.Forest.CallsAs, read => LooksUpTheOperatorBy(read.Call, claimed)).As);
        Assert.Equal(1, _h.DirectoryReadFetches);
        Assert.Empty(_h.Forest.Errors);
    }

    [Theory]
    [MemberData(nameof(CredentialsNotToBeHad))]
    public async Task AnOperatorKnownOnlyByTheirUpnClaim_WithoutTheDirectoryReadCredential_IsRefused_AsIncomplete(string shape)
    {
        // Nothing may answer "no account" for them without the credential: the session's identity is not asked in its place.
        const string claimed = "jdoe.claim@contoso.test";
        var resolver = ExchangeKnowsTheTarget();
        var (validator, problem) = WithoutTheCredential(resolver, shape);
        var principal = SelfGrantDirectoryStandIn.Principal(Logon, upn: claimed);

        var result = await validator.ValidateSelfGrantAsync(principal, principal?.Identity?.Name, Other);

        Assert.Equal(IncompleteBecause($"the signed-in operator '{Logon}' could not be looked up in the on-premises directory by their user principal name: {problem}"), result);
        Assert.DoesNotContain(_h.Forest.Calls.Cast<string>(), call => LooksUpTheOperatorBy(call, claimed));
        await resolver.DidNotReceive().ResolveRecipientAsync(claimed);
    }

    // ---- aud-a69: the grantee is looked up under the directory-read credential -----------------------------------------

    /// <summary>The grantee's lookup at the catalog, for <paramref name="grantee"/> and Exchange's address for it.</summary>
    private static string GranteeLookup(string grantee, string? canonicalAddress = null) =>
        $"Get-ADObject {SelfGrantDirectoryStandIn.GlobalCatalogEndpoint} {SelfGrantDirectory.GranteeFilter(grantee, canonicalAddress)}";

    private const string HiddenGroup = "Hidden Delegates";

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AGroupOnlyTheDirectoryHolds_HiddenFromTheSessionIdentity_IsFoundUnderTheDirectoryReadCredential(bool operatorInside)
    {
        // Exchange holds no recipient for it - a security group only the on-premises directory holds - and the session's
        // identity cannot see it. Looked up as the session, nothing was found, no membership was read and the grant went
        // through. Under the credential the group is there, and its membership is read under it.
        _h.Forest.AddGroup(HiddenGroup, hiddenFromSession: true, members: [operatorInside ? _jdoe : _other]);
        var resolver = ExchangeKnowsTheTarget();

        var result = await _h.NothingProtectedValidator(resolver).ValidateSelfGrantAsync(Jdoe, Jdoe.Identity?.Name, HiddenGroup);

        Assert.Equal(operatorInside ? MemberOf(HiddenGroup) : null, result);
        Assert.Equal(ExchangeWriteHarness.DirectoryReadAccount, Assert.Single(_h.Forest.CallsAs, read => read.Call == GranteeLookup(HiddenGroup)).As);
        Assert.NotEmpty(_h.Forest.MembershipReads);
        Assert.All(_h.Forest.MembershipReads, read => Assert.Equal(ExchangeWriteHarness.DirectoryReadAccount, read.As));
        Assert.Equal(1, _h.DirectoryReadFetches);
        Assert.Empty(_h.Forest.Errors);
    }

    [Fact]
    public async Task AGranteeNeitherExchangeNorTheDirectoryHolds_IsRefused_AsIncomplete()
    {
        // An empty answer was "nothing here is the operator", and the grant went through. A grantee that exists nowhere
        // cannot be granted anyway, and one the check cannot see must not pass.
        const string ghost = "ghost@contoso.test";
        var resolver = ExchangeKnowsTheTarget();

        var result = await _h.NothingProtectedValidator(resolver).ValidateSelfGrantAsync(Jdoe, Jdoe.Identity?.Name, ghost);

        Assert.Equal(IncompleteBecause(
            $"neither Exchange Online nor the on-premises directory holds '{ghost}', so whether it is you could not be checked"), result);
        Assert.Equal(ExchangeWriteHarness.DirectoryReadAccount, Assert.Single(_h.Forest.CallsAs, read => read.Call == GranteeLookup(ghost)).As);
        Assert.Empty(_h.Forest.MembershipReads);
        Assert.Empty(_h.Forest.Errors);
    }

    [Theory]
    [MemberData(nameof(CredentialsNotToBeHad))]
    public async Task AGranteeExchangeDoesNotName_WithoutTheDirectoryReadCredential_IsRefused_AsIncomplete_AndNotLookedUp(string shape)
    {
        // Only the directory can answer for it, and nothing may answer without the credential: the session's identity is not
        // asked in its place - its "no rows" is no answer. The directory holds an account by this name that is not the
        // operator, and the grant went through on the session's read of it.
        var resolver = ExchangeKnowsTheTarget();
        var (validator, problem) = WithoutTheCredential(resolver, shape);

        var result = await validator.ValidateSelfGrantAsync(Jdoe, Jdoe.Identity?.Name, Other);

        Assert.Equal(IncompleteBecause($"the on-premises directory could not resolve '{Other}': {problem}"), result);
        Assert.DoesNotContain(_h.Forest.Calls.Cast<string>(), call => call == GranteeLookup(Other));
        Assert.Empty(_h.Forest.MembershipReads);
        Assert.Empty(_h.Forest.Errors);
    }

    [Fact]
    public async Task OneRun_HasTheDirectoryReadCredentialOnce_AndLooksEveryGranteeUpUnderIt()
    {
        // aud-a61's run carries the credential: the rows of a bulk file each look their grantee up under it, fetched once.
        const string third = "third@contoso.test";
        _h.Forest.AddUser("third", upn: third, mail: third, proxies: [$"SMTP:{third}"]);
        var validator = _h.NothingProtectedValidator(ExchangeKnowsTheTarget());
        var run = new SelfGrantRun();

        Assert.Null(await validator.ValidateSelfGrantAsync(Jdoe, Jdoe.Identity?.Name, Other, run));
        Assert.Null(await validator.ValidateSelfGrantAsync(Jdoe, Jdoe.Identity?.Name, third, run));
        Assert.Null(await validator.ValidateSelfGrantAsync(Jdoe, Jdoe.Identity?.Name, Other, run));

        Assert.Equal(1, _h.DirectoryReadFetches);
        var lookups = _h.Forest.CallsAs.Where(read => read.Call == GranteeLookup(Other) || read.Call == GranteeLookup(third)).ToList();
        Assert.Equal(3, lookups.Count);
        Assert.All(lookups, read => Assert.Equal(ExchangeWriteHarness.DirectoryReadAccount, read.As));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ASyncedGroupInACloudOnlyGroup_HiddenFromTheSessionIdentity_IsFoundUnderTheDirectoryReadCredential(bool operatorInside)
    {
        // Looked up as the session it was not found and the grant was refused unevaluated, though the credential the
        // evaluation reads under sees it. Found under that credential, it is evaluated.
        const string synced = "synced-team@contoso.test";
        _h.Forest.AddGroup("Synced Team", mail: synced, hiddenFromSession: true, members: [operatorInside ? _jdoe : _other]);
        var resolver = ExchangeHoldsTheCloudGroup(Person(Other, "ext-other"), GroupMember(synced, synced: true));

        var result = await _h.NothingProtectedValidator(resolver).ValidateSelfGrantAsync(Jdoe, Jdoe.Identity?.Name, CloudGroup);

        Assert.Equal(operatorInside ? MemberThrough(CloudGroup, "'Synced Team'") : null, result);
        Assert.Equal(ExchangeWriteHarness.DirectoryReadAccount, Assert.Single(_h.Forest.CallsAs, read => read.Call == GranteeLookup(synced, synced)).As);
        Assert.Empty(_h.Forest.Errors);
    }

    [Fact]
    public async Task ASyncedGroupInACloudOnlyGroup_WithoutTheDirectoryReadCredential_IsRefused_NamingIt_AndNotLookedUpAsTheSession()
    {
        // The evaluation it would join cannot be made without the credential, so it is not looked up as the session first.
        const string synced = "synced-team@contoso.test";
        _h.Forest.AddGroup("Synced Team", mail: synced, members: [_other]);
        var validator = _h.NothingProtectedValidator(ExchangeHoldsTheCloudGroup(Person(Other, "ext-other"), GroupMember(synced, synced: true)));
        ClearTheDirectoryReadSecretId();

        var result = await validator.ValidateSelfGrantAsync(Jdoe, Jdoe.Identity?.Name, CloudGroup);

        Assert.Equal(IncompleteBecause(
            $"whether you are a member of the group '{CloudGroup}' could not be read: {PermissionValidator.DirectoryReadCredentialNotConfigured}"), result);
        Assert.DoesNotContain(_h.Forest.Calls.Cast<string>(), call => call == GranteeLookup(synced, synced));
        Assert.Empty(_h.Forest.MembershipReads);
        Assert.Empty(_h.Forest.Errors);
    }

    // ---- aud-a72: a dynamic distribution group's members are read -------------------------------------------------------

    private const string DynamicGroup = "dynamic-team@contoso.test";

    /// <summary>
    /// Exchange knows the operator's mailbox, and the grantee as a dynamic distribution group only it holds, whose members -
    /// <paramref name="members"/> - the real resolver reads through the harness's pool and stand-ins: the reader itself, not a
    /// stub of it.
    /// </summary>
    private IIdentityResolver ExchangeHoldsADynamicGroup(params string[] members)
    {
        var resolver = ExchangeKnowsTheTarget();
        resolver.ResolveRecipientAsync(Upn).Returns(Recipient(Upn, "ext-jdoe"));
        resolver.ResolveRecipientAsync(DynamicGroup).Returns(new ResolvedRecipient(DynamicGroup, "ext-" + DynamicGroup,
            "DynamicDistributionGroup", ExistsOnPrem: false, RecipientTypeDetails: "DynamicDistributionGroup"));
        _h.AddMailbox(DynamicGroup, Guid.NewGuid(), recipientTypeDetails: "DynamicDistributionGroup");
        foreach (var member in members)
            _h.ListMembers.Add(member);
        var reader = new ExchangeIdentityResolver(_h.Pool, null!, NullLogger<ExchangeIdentityResolver>.Instance, _h.Config);
        resolver.ReadGroupMembersAsync(DynamicGroup).Returns(_ => reader.ReadGroupMembersAsync(DynamicGroup));
        return resolver;
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ADynamicDistributionGroup_IsCheckedAgainstTheMembersExchangeCalculated(bool operatorInside)
    {
        // A group to the check (aud-a60) that no cmdlet read, so every grant to one was refused as incomplete though
        // Exchange can say who its members are.
        var resolver = ExchangeHoldsADynamicGroup(Other, operatorInside ? Upn : "third@contoso.test");

        var result = await _h.NothingProtectedValidator(resolver).ValidateSelfGrantAsync(Jdoe, Jdoe.Identity?.Name, DynamicGroup);

        Assert.Equal(operatorInside ? MemberOf(DynamicGroup) : null, result);
        Assert.Equal("Unlimited",
            ExchangeWriteHarness.Bound(Assert.Single(_h.CallsTo("Get-DynamicDistributionGroupMember")), "ResultSize")?.ToString());
        Assert.Empty(_h.Forest.Errors);
    }

    [Theory]
    [InlineData("the read fails")]
    [InlineData("no member is reported")]
    public async Task ADynamicDistributionGroupWhoseMembersCannotBeRead_IsRefused_AsIncomplete(string shape)
    {
        // A calculated membership that is empty cannot be told from one not yet calculated: no answer, never "not a member".
        var resolver = shape == "the read fails" ? ExchangeHoldsADynamicGroup(Other) : ExchangeHoldsADynamicGroup();
        if (shape == "the read fails")
            _h.Failures["Get-DynamicDistributionGroupMember"] = "The operation couldn't be performed because the server is busy.";

        var result = await _h.NothingProtectedValidator(resolver).ValidateSelfGrantAsync(Jdoe, Jdoe.Identity?.Name, DynamicGroup);

        // aud-a70 (11): no member reported is still a refusal, and it now says so - the group and why - where it read as the
        // same "could not be read" as an outage.
        Assert.Equal(shape == "no member is reported"
                ? IncompleteBecause($"Exchange Online reports no member of the dynamic distribution group '{DynamicGroup}', and an empty membership cannot be told from one it has not calculated yet, so whether you are a member of '{DynamicGroup}' could not be checked")
                : IncompleteBecause($"whether you are a member of the group '{DynamicGroup}' could not be read"),
            result);
        Assert.Single(_h.CallsTo("Get-DynamicDistributionGroupMember"));
    }

    /// <summary>The directory-read Secret ID the harness stored, cleared: the credential is not configured.</summary>
    private void ClearTheDirectoryReadSecretId() =>
        _h.ModuleConfig.UpdateModuleValues(ProtectedPrincipalService.ProtectedPrincipalsModuleKey,
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { [ProtectedPrincipalService.DirectoryReadSecretConfigKey] = "" });

    /// <summary>Module config over the harness's database through a store whose every read fails.</summary>
    private ModuleConfigService UnreadableModuleConfig()
    {
        var env = Substitute.For<IWebHostEnvironment>();
        env.ContentRootPath.Returns(_h.Dir);
        return new ModuleConfigService(new ModuleCatalog(), env,
            new ModuleConfigRepository(new UnreadableStore(TestConfigStore.Create(_h.Dir))), NullLogger<ModuleConfigService>.Instance);
    }

    /// <summary>A config store whose every read fails; writes pass.</summary>
    private sealed class UnreadableStore(IConfigStore inner) : IConfigStore
    {
        public long GetChangeToken() => inner.GetChangeToken();

        public T Read<T>(Func<SqliteConnection, T> read) => throw new InvalidOperationException("config store unreadable");

        public T Write<T>(Func<SqliteConnection, SqliteTransaction, T> write) => inner.Write(write);

        public void Write(Action<SqliteConnection, SqliteTransaction> write) => inner.Write(write);
    }

    // ---- aud-a61: one run reads each group once; the nesting bound named ---------------------------------------

    [Fact]
    public async Task OneRun_ReadsACloudGroupsMembersOnce_ForEveryCheckThatNamesIt_AndANewRunReadsAgain()
    {
        // A bulk file's rows naming one large group each read its whole membership: 200 rows, 200 traversals.
        var resolver = ExchangeHoldsTheCloudGroup(Person(Other, "ext-other"));
        var validator = _h.NothingProtectedValidator(resolver);
        var run = new SelfGrantRun();

        for (var row = 0; row < 3; row++)
            Assert.Null(await validator.ValidateSelfGrantAsync(Jdoe, Jdoe.Identity?.Name, CloudGroup, run));

        await resolver.Received(1).ReadGroupMembersAsync(CloudGroup);
        Assert.Null(await validator.ValidateSelfGrantAsync(Jdoe, Jdoe.Identity?.Name, CloudGroup));
        await resolver.Received(2).ReadGroupMembersAsync(CloudGroup);
    }

    [Fact]
    public async Task OneRun_KeepsAReadThatFailed_AndRefusesEveryCheckAlike()
    {
        // The failure is kept with the run, not retried row by row: every row naming the group is told the same.
        var resolver = ExchangeHoldsTheCloudGroup();
        resolver.ReadGroupMembersAsync(CloudGroup).Returns(
            Task.FromException<IReadOnlyList<ExchangeGroupMember>>(new InvalidOperationException("Exchange Online is unreachable")));
        var validator = _h.NothingProtectedValidator(resolver);
        var run = new SelfGrantRun();

        for (var row = 0; row < 3; row++)
            Assert.Equal(IncompleteBecause($"whether you are a member of the group '{CloudGroup}' could not be read"),
                await validator.ValidateSelfGrantAsync(Jdoe, Jdoe.Identity?.Name, CloudGroup, run));

        await resolver.Received(1).ReadGroupMembersAsync(CloudGroup);
    }

    [Fact]
    public async Task OneRun_EvaluatesADirectoryGroupOnce_AndHasItsCredentialOnce()
    {
        _h.Forest.AddGroup("Mailbox Delegates", mail: Delegates, members: [_other]);
        var resolver = ExchangeKnowsTheTarget();
        resolver.ResolveRecipientAsync(Delegates).Returns(GroupRecipient(Delegates));
        var validator = _h.NothingProtectedValidator(resolver);
        var run = new SelfGrantRun();

        Assert.Null(await validator.ValidateSelfGrantAsync(Jdoe, Jdoe.Identity?.Name, Delegates, run));
        var oneEvaluation = _h.Forest.MembershipReads.Count;
        Assert.Null(await validator.ValidateSelfGrantAsync(Jdoe, Jdoe.Identity?.Name, Delegates, run));
        Assert.Null(await validator.ValidateSelfGrantAsync(Jdoe, Jdoe.Identity?.Name, Delegates, run));

        Assert.True(oneEvaluation > 0);
        Assert.Equal(oneEvaluation, _h.Forest.MembershipReads.Count);
        Assert.Equal(1, _h.DirectoryReadFetches);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task BothBulkLoops_ReadAGroupTheirRowsShare_Once(bool calendar, bool readFails)
    {
        // The loop is one run: three rows granting one cloud group read its members once - and, when that read fails, fail
        // all three alike, each recorded with the validator's refusal.
        var resolver = ExchangeHoldsTheCloudGroup(Person(Other, "ext-other"));
        if (readFails)
            resolver.ReadGroupMembersAsync(CloudGroup).Returns(
                Task.FromException<IReadOnlyList<ExchangeGroupMember>>(new InvalidOperationException("Exchange Online is unreachable")));
        var rows = string.Concat(Enumerable.Repeat(Row(calendar, CloudGroup), 3));

        var bulk = await RunBulk(calendar, grant: true, rows, resolver);

        await resolver.Received(1).ReadGroupMembersAsync(CloudGroup);
        if (readFails)
        {
            Assert.Equal(3, bulk.FailedCount);
            var refusal = IncompleteBecause($"whether you are a member of the group '{CloudGroup}' could not be read");
            Assert.All(bulk.Entries, entry => Assert.Equal(refusal, entry.Message));
            Assert.Equal(3, _h.AuditRows().Count(row => Text(row, "action").EndsWith("_SelfGrantAttempt", StringComparison.Ordinal)
                && Text(row, "error") == refusal));
        }
        else
        {
            Assert.Equal(3, bulk.SuccessCount);
        }
    }

    [Fact]
    public async Task ACloudGroupNestingPastTheBound_IsRefused_SayingSo()
    {
        // A traversal cut off at the bound is no answer: refused as incomplete, and the refusal names the bound rather than
        // reading as a membership that could not be read for any reason.
        var resolver = ExchangeHoldsTheCloudGroup();
        resolver.ReadGroupMembersAsync(CloudGroup).Returns(Task.FromException<IReadOnlyList<ExchangeGroupMember>>(
            new ExchangeGroupNestingBoundException(CloudGroup, ExchangeGroupMembers.MaxNestedGroups)));

        var result = await _h.NothingProtectedValidator(resolver).ValidateSelfGrantAsync(Jdoe, Jdoe.Identity?.Name, CloudGroup);

        Assert.Equal(IncompleteBecause(
            $"the group '{CloudGroup}' holds more than {ExchangeGroupMembers.MaxNestedGroups} nested groups, more than the check reads"), result);
    }

    // ---- Exchange Online (aud-a28y) ----------------------------------------------------------------

    [Theory]
    [InlineData(Upn)]
    [InlineData(CloudAlias)]
    public async Task ACheckExchangeCannotAnswer_IsRefused_NamingWhoCouldNotBeResolved(string unreachable)
    {
        // The other side is what Exchange would name as the operator's own mailbox, so the comparison - had it been
        // made - refuses. Clearing the grant on the string match alone because one lookup could not run was the defect.
        var resolver = ExchangeKnowsTheTarget();
        var own = Recipient(Upn, "ext-jdoe");
        resolver.ResolveRecipientAsync(Upn).Returns(own);
        resolver.ResolveRecipientAsync(CloudAlias).Returns(own);
        Unreachable(resolver, unreachable);

        var result = await _h.NothingProtectedValidator(resolver).ValidateSelfGrantAsync(Jdoe, Jdoe.Identity?.Name, CloudAlias);

        Assert.Equal(Incomplete(unreachable), result);
        Assert.Equal(0, _h.Connects);
    }

    [Fact]
    public async Task NoIdentityResolver_RefusesTheGrant_AsACheckThatCouldNotBeCompleted()
    {
        var result = await _h.NothingProtectedValidator(null!).ValidateSelfGrantAsync(Jdoe, Jdoe.Identity?.Name, Other);

        Assert.Equal(Incomplete(Upn), result);
    }

    [Theory]
    [InlineData("ext-jdoe", "ext-jdoe")]
    [InlineData(null, null)]
    [InlineData("", "")]
    public async Task AnAliasExchangeNamesAsTheOperator_IsRefused_AsASelfGrant(string? operatorId, string? aliasId)
    {
        // One recipient, by its object id and its address; then by the address alone, when Exchange reports no object id
        // (absent or blank) - the primary address is Exchange's own name for the recipient, compared regardless of case.
        var resolver = ExchangeKnowsTheTarget();
        resolver.ResolveRecipientAsync(Upn).Returns(Recipient(Upn, operatorId));
        resolver.ResolveRecipientAsync(CloudAlias).Returns(Recipient(Upn.ToUpperInvariant(), aliasId));

        var result = await _h.NothingProtectedValidator(resolver).ValidateSelfGrantAsync(Jdoe, Jdoe.Identity?.Name, CloudAlias);

        Assert.Equal(SelfGrantRefusal, result);
    }

    [Theory]
    [InlineData("ext-jdoe", "ext-other")]
    [InlineData(null, null)]
    [InlineData("", "")]
    public async Task TwoRecipientsExchangeNamesApart_AreAllowed(string? operatorId, string? otherId)
    {
        // The control. Two blank object ids are no object id, not one shared id: they no longer make two recipients one.
        var resolver = ExchangeKnowsTheTarget();
        resolver.ResolveRecipientAsync(Upn).Returns(Recipient(Upn, operatorId));
        resolver.ResolveRecipientAsync(Other).Returns(Recipient(Other, otherId));

        Assert.Null(await _h.NothingProtectedValidator(resolver).ValidateSelfGrantAsync(Jdoe, Jdoe.Identity?.Name, Other));
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(false, false)]
    public async Task ExchangeReportingNoSuchRecipient_IsAnAnswer_AndTheStringMatchStands(bool operatorKnown, bool otherKnown)
    {
        // A lookup that ran and found no recipient leaves Exchange nothing to compare, as the excluded-user check reads the
        // same null (aud-a2b); the directory still names the grantee. The string match still refuses on its own.
        var resolver = ExchangeKnowsTheTarget();
        if (operatorKnown)
            resolver.ResolveRecipientAsync(Upn).Returns(Recipient(Upn, "ext-jdoe"));
        if (otherKnown)
            resolver.ResolveRecipientAsync(Other).Returns(Recipient(Other, "ext-other"));
        var validator = _h.NothingProtectedValidator(resolver);

        Assert.Null(await validator.ValidateSelfGrantAsync(Jdoe, Jdoe.Identity?.Name, Other));
        Assert.Equal(SelfGrantRefusal, await validator.ValidateSelfGrantAsync(Jdoe, Jdoe.Identity?.Name, Upn));
    }

    // ---- the bulk loops --------------------------------------------------------------------------

    [Theory]
    [InlineData("unreachable")]
    [InlineData("alias")]
    [InlineData("no operator")]
    public async Task TheMailboxPermissionsBulkLoop_RefusesTheRow_AndRecordsTheValidatorsReason(string shape)
    {
        // The row passes the protected-target check, so the self-grant check is what refuses it - and the record carries
        // its reason: a check that could not be completed is not recorded as an operator granting themselves access.
        var (resolver, grantee, expected, actingUser) = Shape(shape);
        var csv = "Target,User,FullAccess,SendAs,AutoMapping\n" + $"{Target},{grantee},True,False,False\n";

        var bulk = await new MailboxPermissionService(_h.Pool, null!, NullLogger<MailboxPermissionService>.Instance, _h.Config, null!, _h.Trace)
            .ProcessMailboxPermissionsCsvAsync(
                new MemoryStream(Encoding.UTF8.GetBytes(csv)), isAdd: true, _h.NothingProtectedValidator(resolver), Logon,
                _h.Audit, Email(), "10.0.0.5", "INC100", actingUser, permission: WriteAuthorityStandIn.Permission(_ => true));

        Assert.Equal(0, bulk.SuccessCount);
        Assert.Equal(1, bulk.FailedCount);
        Assert.Empty(_h.Writes);
        Assert.Equal(0, _h.Connects);

        var record = Assert.Single(_h.AuditRows());
        Assert.Equal("BulkAddFullAccess_SelfGrantAttempt", Text(record, "action"));
        Assert.Equal(expected, Text(record, "error"));
    }

    [Theory]
    [InlineData("unreachable")]
    [InlineData("alias")]
    [InlineData("no operator")]
    public async Task TheCalendarPermissionsBulkLoop_RefusesTheRow_AndRecordsTheValidatorsReason(string shape)
    {
        var (resolver, grantee, expected, actingUser) = Shape(shape);
        var csv = "Target,User,AccessRight\n" + $"{Target},{grantee},Reviewer\n";

        var bulk = await new CalendarPermissionService(_h.Pool, null!, NullLogger<CalendarPermissionService>.Instance, _h.Config, null!, _h.Trace)
            .ProcessCalendarPermissionsCsvAsync(
                new MemoryStream(Encoding.UTF8.GetBytes(csv)), isSet: true, _h.NothingProtectedValidator(resolver), Logon,
                _h.Audit, Email(), "10.0.0.5", "INC100", actingUser, permission: WriteAuthorityStandIn.Permission(_ => true));

        Assert.Equal(0, bulk.SuccessCount);
        Assert.Equal(1, bulk.FailedCount);
        Assert.Empty(_h.Writes);
        Assert.Equal(0, _h.Connects);

        var record = Assert.Single(_h.AuditRows());
        Assert.Equal("BulkSetCalendar_SelfGrantAttempt", Text(record, "action"));
        Assert.Equal(expected, Text(record, "error"));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ABulkRowWhoseUserCellIsTheOperatorsNameUnderAnUnmatchedDomain_OrMalformed_IsRefused_HoweverTheCellIsSpaced(bool mailbox)
    {
        // A cell is taken as it stands in the file: a space after the name, or after the backslash, is in the string
        // every reader is handed. Exchange Online names somebody else under each, which is what would carry the row through.
        ANamesakeInAnotherDomain();
        var (trailingSpace, spaceAfterTheBackslash) = (@"corp\jdoe ", @"corp\ jdoe");
        var resolver = ExchangeNamesSomebodyElseAs(trailingSpace, spaceAfterTheBackslash);
        var validator = _h.NothingProtectedValidator(resolver);
        var rows = new[] { trailingSpace, spaceAfterTheBackslash };

        var bulk = mailbox
            ? await new MailboxPermissionService(_h.Pool, null!, NullLogger<MailboxPermissionService>.Instance, _h.Config, null!, _h.Trace)
                .ProcessMailboxPermissionsCsvAsync(
                    new MemoryStream(Encoding.UTF8.GetBytes("Target,User,FullAccess,SendAs,AutoMapping\n" + string.Concat(rows.Select(user => $"{Target},{user},True,False,False\n")))),
                    isAdd: true, validator, Logon, _h.Audit, Email(), "10.0.0.5", "INC100", Jdoe, permission: WriteAuthorityStandIn.Permission(_ => true))
            : await new CalendarPermissionService(_h.Pool, null!, NullLogger<CalendarPermissionService>.Instance, _h.Config, null!, _h.Trace)
                .ProcessCalendarPermissionsCsvAsync(
                    new MemoryStream(Encoding.UTF8.GetBytes("Target,User,AccessRight\n" + string.Concat(rows.Select(user => $"{Target},{user},Reviewer\n")))),
                    isSet: true, validator, Logon, _h.Audit, Email(), "10.0.0.5", "INC100", Jdoe, permission: WriteAuthorityStandIn.Permission(_ => true));

        Assert.Equal((0, 2), (bulk.SuccessCount, bulk.FailedCount));
        Assert.Equal([NotInTheForest(@"corp\jdoe", "corp"), Malformed(@"corp\ jdoe")], bulk.Entries.Select(entry => entry.Message));
        Assert.Empty(_h.Writes);
        Assert.Equal(0, _h.Connects);
        var records = _h.AuditRows();
        Assert.Equal(2, records.Count);
        Assert.All(records, record => Assert.EndsWith("_SelfGrantAttempt", Text(record, "action"), StringComparison.Ordinal));
        Assert.Equal(bulk.Entries.Select(entry => entry.Message), records.Select(record => Text(record, "error")));
    }

    // aud-a50, part 3: a row that names no user is an invalid row, refused before any check.

    private const string NoUser = "No user specified (the User column is empty)";

    public static TheoryData<bool, bool, string> BlankUserRows => new()
    {
        { false, true, "" }, { false, true, "   " }, { false, false, "" }, { false, false, "   " },
        { true, true, "" }, { true, true, "   " }, { true, false, "" }, { true, false, "   " },
    };

    private static string Row(bool calendar, string user) =>
        calendar ? $"{Target},{user},Reviewer\n" : $"{Target},{user},True,False,False\n";

    /// <summary>The Mailbox Permissions or Calendar Permissions bulk loop over <paramref name="rows"/>, run as the operator.</summary>
    private async Task<BulkOperationResult> RunBulk(bool calendar, bool grant, string rows, IIdentityResolver resolver)
    {
        var validator = _h.NothingProtectedValidator(resolver);
        if (calendar)
        {
            return await new CalendarPermissionService(_h.Pool, null!, NullLogger<CalendarPermissionService>.Instance, _h.Config, null!, _h.Trace)
                .ProcessCalendarPermissionsCsvAsync(
                    new MemoryStream(Encoding.UTF8.GetBytes("Target,User,AccessRight\n" + rows)), isSet: grant, validator, Logon,
                    _h.Audit, Email(), "10.0.0.5", "INC100", Jdoe, permission: WriteAuthorityStandIn.Permission(_ => true));
        }

        return await new MailboxPermissionService(_h.Pool, null!, NullLogger<MailboxPermissionService>.Instance, _h.Config, null!, _h.Trace)
            .ProcessMailboxPermissionsCsvAsync(
                new MemoryStream(Encoding.UTF8.GetBytes("Target,User,FullAccess,SendAs,AutoMapping\n" + rows)), isAdd: grant, validator, Logon,
                _h.Audit, Email(), "10.0.0.5", "INC100", Jdoe, permission: WriteAuthorityStandIn.Permission(_ => true));
    }

    private static string NoUserAction(bool calendar, bool grant) => calendar
        ? $"Bulk{(grant ? "Set" : "Remove")}Calendar_NoUser"
        : $"Bulk{(grant ? "Add" : "Remove")}_NoUser";

    [Theory]
    [MemberData(nameof(BlankUserRows))]
    public async Task ABulkRowThatNamesNoUser_IsAnInvalidRow_RefusedBeforeAnyCheck(bool calendar, bool grant, string user)
    {
        var resolver = ExchangeKnowsTheTarget();

        var bulk = await RunBulk(calendar, grant, Row(calendar, user), resolver);

        Assert.Equal(0, bulk.SuccessCount);
        Assert.Equal(1, bulk.FailedCount);
        var record = Assert.Single(_h.AuditRows());
        Assert.Equal(NoUserAction(calendar, grant), Text(record, "action"));
        Assert.Equal(NoUser, Text(record, "error"));
        Assert.Equal("Failed", Text(record, "result"));
        var entry = Assert.Single(bulk.Entries);
        Assert.Equal("FAILED", entry.Status);
        Assert.Equal("No user specified", entry.Message);
        Assert.Equal($"{Target}/{user}: {NoUser}", Assert.Single(bulk.Errors));
        await resolver.DidNotReceive().ResolveRecipientAsync(Arg.Any<string>());
        Assert.Empty(_h.Forest.Calls);
        Assert.Empty(_h.Writes);
        Assert.Equal(0, _h.Connects);
    }

    [Theory]
    [InlineData(false, true)]
    [InlineData(false, false)]
    [InlineData(true, true)]
    [InlineData(true, false)]
    public async Task ARowAfterOneThatNamesNoUser_IsStillProcessed(bool calendar, bool grant)
    {
        // The control: the invalid row ends that row only.
        var resolver = ExchangeKnowsTheTarget();
        resolver.ResolveRecipientAsync(Upn).Returns(Recipient(Upn, "ext-jdoe"));

        var bulk = await RunBulk(calendar, grant, Row(calendar, "") + Row(calendar, Other), resolver);

        Assert.Equal(1, bulk.SuccessCount);
        Assert.Equal(1, bulk.FailedCount);
        Assert.Equal(["FAILED", "SUCCESS"], bulk.Entries.Select(entry => entry.Status));
        Assert.Single(_h.AuditRows(), row => Text(row, "action") == NoUserAction(calendar, grant));
        Assert.NotEmpty(_h.Writes);
    }

    // aud-a70 (6): without the directory-read credential every grant row of a file is refused; a removal row is written.

    /// <summary>aud-a70 (6): the bulk loops this is pinned on - Mailbox Permissions' (false) and Calendar Permissions' (true).</summary>
    private static readonly bool[] CredentialLoops = [false, true];

    /// <summary>Each loop, and each way the credential cannot be had (<see cref="ExchangeWriteHarness.DirectoryReadCredentialsWithheld"/>).</summary>
    public static TheoryData<bool, string> LoopsWithoutTheCredential
    {
        get
        {
            var data = new TheoryData<bool, string>();
            foreach (var calendar in CredentialLoops)
                foreach (var shape in ExchangeWriteHarness.DirectoryReadCredentialsWithheld)
                    data.Add(calendar, shape);
            return data;
        }
    }

    [Theory]
    [MemberData(nameof(LoopsWithoutTheCredential))]
    public async Task ABulkFile_WithoutTheDirectoryReadCredential_RefusesEveryGrantRow_RecordedAsTheChecksRefusal(bool calendar, string shape)
    {
        // aud-a70 (6), owner ruling 2026-10-26. A row granting to a person Exchange names was written without the credential,
        // one granting to a group was refused. Both are refused now, each recorded as the self-grant check's refusal with its
        // reason - the shape the group's always had - nothing written, and the credential asked for once for the whole file.
        _h.Forest.AddGroup("Mailbox Delegates", mail: Delegates, members: [_other]);
        var resolver = ExchangeKnowsTheTarget();
        resolver.ResolveRecipientAsync(Upn).Returns(Recipient(Upn, "ext-jdoe"));
        resolver.ResolveRecipientAsync(Other).Returns(Recipient(Other, "ext-other"));
        resolver.ResolveRecipientAsync(Delegates).Returns(GroupRecipient(Delegates));
        var problem = _h.WithholdDirectoryReadCredential(shape);

        var bulk = await RunBulk(calendar, grant: true, Row(calendar, Other) + Row(calendar, Delegates), resolver);

        string[] refusals =
        [
            IncompleteBecause($"the on-premises directory could not resolve '{Other}': {problem}"),
            IncompleteBecause($"whether you are a member of the group '{Delegates}' could not be read: {problem}"),
        ];
        Assert.Equal(0, bulk.SuccessCount);
        Assert.Equal(2, bulk.FailedCount);
        Assert.Equal(["FAILED", "FAILED"], bulk.Entries.Select(entry => entry.Status));
        Assert.Equal(refusals, bulk.Entries.Select(entry => entry.Message));
        var records = _h.AuditRows();
        Assert.Equal(2, records.Count);
        Assert.All(records, record =>
        {
            Assert.Equal(calendar ? "BulkSetCalendar_SelfGrantAttempt" : "BulkAddFullAccess_SelfGrantAttempt", Text(record, "action"));
            Assert.Equal("Failed", Text(record, "result"));
        });
        Assert.Equal(refusals, records.Select(record => Text(record, "error")));
        Assert.Empty(_h.Writes);
        Assert.Equal(0, _h.Connects);
        Assert.Equal(shape == "absent" ? 0 : 1, _h.DirectoryReadFetches);
        Assert.Empty(_h.Forest.MembershipReads);
    }

    [Theory]
    [MemberData(nameof(LoopsWithoutTheCredential))]
    public async Task ABulkRemoval_WithoutTheDirectoryReadCredential_IsWritten_TheSelfGrantCheckNotAsked(bool calendar, string shape)
    {
        // aud-a70 (6). A removal grants no one anything: the loops ask the self-grant check for a grant row alone, so a removal
        // row needs no credential and is written as before.
        var resolver = ExchangeKnowsTheTarget();
        resolver.ResolveRecipientAsync(Other).Returns(Recipient(Other, "ext-other"));
        _h.WithholdDirectoryReadCredential(shape);

        var bulk = await RunBulk(calendar, grant: false, Row(calendar, Other), resolver);

        Assert.Equal(1, bulk.SuccessCount);
        Assert.Equal(0, bulk.FailedCount);
        Assert.Equal(calendar ? "Remove-MailboxFolderPermission" : "Remove-MailboxPermission", Assert.Single(_h.Writes));
        Assert.Equal(calendar ? "BulkRemoveCalendar" : "BulkRemove_FullAccess", Text(Assert.Single(_h.AuditRows()), "action"));
        Assert.Equal(0, _h.DirectoryReadFetches);
        Assert.Empty(_h.Forest.Calls);
        await resolver.DidNotReceive().ResolveRecipientAsync(Other);
    }

    // aud-a59: a row that names no target is an invalid row too, refused before any check - it was recorded under the
    // protected-target check's action.

    private const string NoTarget = "No target specified (the Target column is empty)";

    public static TheoryData<bool, bool, string> BlankTargetRows => new()
    {
        { false, true, "" }, { false, true, "   " }, { false, false, "" }, { false, false, "   " },
        { true, true, "" }, { true, true, "   " }, { true, false, "" }, { true, false, "   " },
    };

    private static string RowFor(bool calendar, string target, string user) =>
        calendar ? $"{target},{user},Reviewer\n" : $"{target},{user},True,False,False\n";

    private static string NoTargetAction(bool calendar, bool grant) => calendar
        ? $"Bulk{(grant ? "Set" : "Remove")}Calendar_NoTarget"
        : $"Bulk{(grant ? "Add" : "Remove")}_NoTarget";

    [Theory]
    [MemberData(nameof(BlankTargetRows))]
    public async Task ABulkRowThatNamesNoTarget_IsAnInvalidRow_RefusedBeforeAnyCheck(bool calendar, bool grant, string target)
    {
        var resolver = ExchangeKnowsTheTarget();

        var bulk = await RunBulk(calendar, grant, RowFor(calendar, target, Other), resolver);

        Assert.Equal(0, bulk.SuccessCount);
        Assert.Equal(1, bulk.FailedCount);
        var record = Assert.Single(_h.AuditRows());
        Assert.Equal(NoTargetAction(calendar, grant), Text(record, "action"));
        Assert.Equal(NoTarget, Text(record, "error"));
        Assert.Equal("Failed", Text(record, "result"));
        var entry = Assert.Single(bulk.Entries);
        Assert.Equal("FAILED", entry.Status);
        Assert.Equal("No target specified", entry.Message);
        Assert.Equal($"{target}/{Other}: {NoTarget}", Assert.Single(bulk.Errors));
        await resolver.DidNotReceive().ResolveRecipientAsync(Arg.Any<string>());
        Assert.Empty(_h.Forest.Calls);
        Assert.Empty(_h.Writes);
        Assert.Equal(0, _h.Connects);
    }

    // The 200-row cap, through each service. Every row names no target, so a row that is reached is refused there, before
    // any check, lookup or write.

    private static string NoTargetFile(bool calendar, int rows) =>
        string.Concat(Enumerable.Repeat(RowFor(calendar, "", Other), rows));

    [Theory]
    [InlineData(false, true, 201)]
    [InlineData(false, false, 201)]
    [InlineData(true, true, 201)]
    [InlineData(true, false, 201)]
    [InlineData(false, true, 1000)]
    [InlineData(true, true, 1000)]
    public async Task ABulkFileOfMoreThan200Rows_IsRefusedWhole_AndNoRowIsTouched(bool calendar, bool grant, int rows)
    {
        var resolver = ExchangeKnowsTheTarget();

        var bulk = await RunBulk(calendar, grant, NoTargetFile(calendar, rows), resolver);

        Assert.Equal("CSV exceeds 200 row limit. Please split into smaller files.", Assert.Single(bulk.Errors));
        Assert.Equal(201, bulk.TotalRows);
        Assert.Equal(201, bulk.FailedCount);
        Assert.Equal(0, bulk.SuccessCount);
        Assert.Empty(bulk.Entries);
        Assert.Empty(_h.AuditRows());
        await resolver.DidNotReceive().ResolveRecipientAsync(Arg.Any<string>());
        Assert.Empty(_h.Forest.Calls);
        Assert.Empty(_h.Writes);
        Assert.Equal(0, _h.Connects);
    }

    [Theory]
    [InlineData(false, true)]
    [InlineData(false, false)]
    [InlineData(true, true)]
    [InlineData(true, false)]
    public async Task ABulkFileOfExactly200Rows_IsAccepted_AndEveryRowIsAnswered(bool calendar, bool grant)
    {
        var bulk = await RunBulk(calendar, grant, NoTargetFile(calendar, 200), ExchangeKnowsTheTarget());

        Assert.Equal(200, bulk.TotalRows);
        Assert.Equal(200, bulk.FailedCount);
        Assert.Equal(200, bulk.Entries.Count);
        Assert.All(bulk.Entries, entry => Assert.Equal("No target specified", entry.Message));
        Assert.Equal(200, _h.AuditRows().Count(row => Text(row, "action") == NoTargetAction(calendar, grant)));
        Assert.Empty(_h.Writes);
        Assert.Equal(0, _h.Connects);
    }

    [Theory]
    [InlineData(false, true)]
    [InlineData(false, false)]
    [InlineData(true, true)]
    [InlineData(true, false)]
    public async Task ARowAfterOneThatNamesNoTarget_IsStillProcessed(bool calendar, bool grant)
    {
        // The control: the invalid row ends that row only.
        var resolver = ExchangeKnowsTheTarget();
        resolver.ResolveRecipientAsync(Upn).Returns(Recipient(Upn, "ext-jdoe"));

        var bulk = await RunBulk(calendar, grant, RowFor(calendar, "", Other) + Row(calendar, Other), resolver);

        Assert.Equal(1, bulk.SuccessCount);
        Assert.Equal(1, bulk.FailedCount);
        Assert.Equal(["FAILED", "SUCCESS"], bulk.Entries.Select(entry => entry.Status));
        Assert.Single(_h.AuditRows(), row => Text(row, "action") == NoTargetAction(calendar, grant));
        Assert.NotEmpty(_h.Writes);
    }

    // aud-a59: the harness resolver answers no membership a test did not give it.

    [Fact]
    public async Task TheHarnessResolver_ReadsNoMembershipItWasNotGiven()
    {
        // NSubstitute answered an unset ReadGroupMembersAsync with an empty list, so a cloud-only group test that forgot its
        // members read "nobody is a member" and passed as allowed.
        var resolver = ExchangeKnowsTheTarget();

        await Assert.ThrowsAsync<InvalidOperationException>(() => resolver.ReadGroupMembersAsync(CloudGroup));
    }

    [Fact]
    public async Task ACloudOnlyGroupWhoseMembersNoTestSet_IsRefused_AsIncomplete()
    {
        var resolver = ExchangeKnowsTheTarget();
        resolver.ResolveRecipientAsync(Upn).Returns(Recipient(Upn, "ext-jdoe"));
        resolver.ResolveRecipientAsync(CloudGroup).Returns(
            new ResolvedRecipient(CloudGroup, "ext-" + CloudGroup, "MailUniversalSecurityGroup", ExistsOnPrem: false));

        var result = await _h.NothingProtectedValidator(resolver).ValidateSelfGrantAsync(Jdoe, Jdoe.Identity?.Name, CloudGroup);

        Assert.Equal(IncompleteBecause($"whether you are a member of the group '{CloudGroup}' could not be read"), result);
    }

    /// <summary>
    /// "unreachable": Exchange cannot answer for the operator, so the check cannot be completed. "alias": Exchange names
    /// the grantee as the operator's own mailbox, a self-grant the string match misses. "no operator": the loop was handed
    /// no principal, so who is granting cannot be established.
    /// </summary>
    private (IIdentityResolver resolver, string grantee, string expected, ClaimsPrincipal? actingUser) Shape(string shape)
    {
        var resolver = ExchangeKnowsTheTarget();
        switch (shape)
        {
            case "unreachable":
                Unreachable(resolver, Upn);
                return (resolver, Other, Incomplete(Upn), Jdoe);
            case "no operator":
                return (resolver, Other, IncompleteBecause("the signed-in operator could not be identified"), null);
            default:
                var own = Recipient(Upn, "ext-jdoe");
                resolver.ResolveRecipientAsync(Upn).Returns(own);
                resolver.ResolveRecipientAsync(CloudAlias).Returns(own);
                return (resolver, CloudAlias, SelfGrantRefusal, Jdoe);
        }
    }

    // ---- the source ------------------------------------------------------------------------------

    [Theory]
    [InlineData("Components/Pages/MailboxPermissions.razor", 2, 1)]
    [InlineData("Components/Pages/CalendarPermissions.razor", 2, 1)]
    [InlineData("Services/MailboxPermissionService.cs", 1, 0)]
    [InlineData("Services/CalendarPermissionService.cs", 1, 0)]
    public void EverySelfGrantRecord_CarriesTheValidatorsOwnRefusal(string relativePath, int sites, int atWrite)
    {
        // The two bulk loops are driven above and the two pages in PermissionPagesSelfGrantTests; this reads every record
        // from the source, comments blanked. Each records the refusal it was handed, as their protected-target denials
        // already do, rather than a fixed sentence that says every refusal was a self-grant. aud-a50: each page records
        // the refusal in SubmitSingle and again in ExecuteOnPrem, which checks the grantee right before the on-prem write;
        // aud-a61: that one under its own action, *_SelfGrantAttemptAtWrite.
        var path = AuditCategoryFilingTests.FindRepoFile(relativePath.Split('/'));
        var code = RazorSyntax.CommentsBlanked(File.ReadAllText(path));

        var records = Regex.Matches(code, @"_SelfGrantAttempt(?:AtWrite)?""").ToList();
        Assert.Equal(sites, records.Count);
        Assert.Equal(atWrite, Regex.Matches(code, @"_SelfGrantAttemptAtWrite""").Count);
        foreach (var record in records)
        {
            var detail = Regex.Match(code[record.Index..], @"errorDetail:\s*([^,)]+)");

            Assert.True(detail.Success, $"{relativePath}: a self-grant record names no errorDetail.");
            Assert.Equal("selfGrantError", detail.Groups[1].Value.Trim());
        }
    }

    [Theory]
    [InlineData("Components/Pages/MailboxPermissions.razor", new[] { "clickAccount", "clickAccount" })]
    [InlineData("Components/Pages/CalendarPermissions.razor", new[] { "clickAccount", "clickAccount" })]
    [InlineData("Services/MailboxPermissionService.cs", new[] { "actingUser" })]
    [InlineData("Services/CalendarPermissionService.cs", new[] { "actingUser" })]
    public void EverySelfGrantCheck_IsHandedTheSignedInPrincipal_NeverTheLogonName(string relativePath, string[] principals)
    {
        // The pages hand over the token the protected-target check was decided against - SubmitSingle's, and ExecuteOnPrem's
        // own re-check's (aud-a50); the bulk loops the principal they already hold for it. The logon name (currentUser)
        // stays the audit's actor and nothing more. Calendar Permissions asks the check through its own entry point,
        // which knows a calendar's built-in entries and hands every other grantee to the same check.
        var path = AuditCategoryFilingTests.FindRepoFile(relativePath.Split('/'));
        var code = RazorSyntax.CommentsBlanked(File.ReadAllText(path));

        var calls = Regex.Matches(code, @"Validate(?:Calendar)?SelfGrantAsync\(\s*([^,]+?)\s*,").Select(call => call.Groups[1].Value).ToArray();
        Assert.Equal(relativePath.Contains("Calendar", StringComparison.Ordinal) ? principals.Length : 0,
            Regex.Matches(code, @"ValidateCalendarSelfGrantAsync\(").Count);

        Assert.Equal(principals, calls);
    }

    // The operator's principal answers its name with a throw once the click's ask has read it, or the ask read none: the
    // check reads no name from the principal. A grant to someone else goes through; a grant to the operator is refused -
    // by the string match on the name the ask read, before Exchange is asked, or, with no name read, by the check that
    // establishes the operator from the SID.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task APrincipalWhoseNameThrows_IsCheckedOnTheNameTheClicksAskRead(bool nameRead)
    {
        var principal = new ClaimsPrincipal(new NameThrowingIdentity(_jdoe.Sid!));
        var accountRead = nameRead ? Logon : null;

        var allowed = await _h.NothingProtectedValidator(ExchangeKnowsTheTarget()).ValidateSelfGrantAsync(principal, accountRead, Other);
        var selfResolver = ExchangeKnowsTheTarget();
        var self = await _h.NothingProtectedValidator(selfResolver).ValidateSelfGrantAsync(principal, accountRead, Upn);

        Assert.Null(allowed);
        Assert.Equal(SelfGrantRefusal, self);
        if (nameRead)
            await selfResolver.DidNotReceiveWithAnyArgs().ResolveRecipientAsync(default!);
        else
            await selfResolver.ReceivedWithAnyArgs().ResolveRecipientAsync(default!);
    }

    private sealed class NameThrowingIdentity(string accountSid) : ClaimsIdentity([new Claim(ClaimTypes.PrimarySid, accountSid)], "Negotiate")
    {
        public override string? Name => throw new InvalidOperationException("the account's name could not be looked up");
    }

    [Fact]
    public void TheStringOnlySelfGrantCheck_IsGone_AndTheCheckTakesThePrincipal()
    {
        const BindingFlags Every = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static;

        Assert.DoesNotContain(typeof(PermissionValidator).GetMethods(Every), method => method.Name == "ValidateSelfGrant");
        // The check every page calls, and aud-a61's overload the bulk loops call within one run: each takes the principal
        // and the grantee first.
        var checks = typeof(PermissionValidator).GetMethods(Every)
            .Where(method => method.Name == nameof(PermissionValidator.ValidateSelfGrantAsync)).ToList();
        Assert.Equal(2, checks.Count);
        var check = Assert.Single(checks, method => method.IsPublic);
        Assert.Equal(new[] { typeof(ClaimsPrincipal), typeof(string), typeof(string) }, check.GetParameters().Select(p => p.ParameterType));
        var withinARun = Assert.Single(checks, method => !method.IsPublic);
        Assert.Equal(new[] { typeof(ClaimsPrincipal), typeof(string), typeof(string), typeof(SelfGrantRun) },
            withinARun.GetParameters().Select(p => p.ParameterType));
    }
}
