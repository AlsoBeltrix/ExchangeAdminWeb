using System.Collections;
using ExchangeAdminWeb.Authorization;
using ExchangeAdminWeb.Services;
using Microsoft.Extensions.Logging;

namespace ExchangeAdminWeb.Tests;

/// <summary>
/// The membership read behind the session re-check asks one located domain controller by name. A controller that
/// answers is believed, whatever it answers; one that does not answer is replaced, once, at once, by a different one.
/// </summary>
/// <remarks>
/// Every answer comes from <see cref="StandInDomain"/>: controllers that answer, answer with a failure, do not
/// answer or hang, behind a locator that hands out the controller it remembers until it is told to discover again.
/// Time is a stand-in clock that moves only when a test moves it. No runspace is opened and no directory is reached.
/// </remarks>
public class MembershipReadSecondControllerTests
{
    private const string DomainSid = "S-1-5-21-1000-2000-3000";
    private const string OperatorSid = DomainSid + "-1105";
    private const string GroupA = DomainSid + "-5001";
    private const string GroupB = DomainSid + "-5002";
    private const string DomainUsers = DomainSid + "-513";
    private const string OperatorDn = "CN=Operator,OU=Staff,DC=contoso,DC=test";
    private const string Dc1 = "dc1.contoso.test";
    private const string Dc2 = "dc2.contoso.test";
    private const string Route1 = "r1.corp.test";
    private const string Route2 = "r2.corp.test";
    private const string Account1 = "a1.contoso.test";
    private const string Account2 = "a2.contoso.test";

    // ------------------------------------------------------------------ which server is asked

    [Fact]
    public async Task EveryStepNamesTheControllerTheLocatorNamed_NeverTheDomain()
    {
        var (domain, _, _) = TwoControllers();

        var membership = await Create(domain).GetMembershipAsync(OperatorSid, StandInDomain.NetBios, Ct);

        Assert.Equal(new[] { DomainUsers, GroupA }.Order(), membership.GroupSids.Order());

        // One controller of the host's own domain is located, with no domain named and nothing forced. It says it is
        // of the account's domain, so it is asked for the account as well: one discovery, one controller.
        var discovery = Assert.Single(domain.Discoveries);
        Assert.Equal(true, discovery.Parameters["Discover"]);
        Assert.Equal("ADWS", discovery.Parameters["Service"]);
        Assert.Equal("Stop", discovery.Parameters["ErrorAction"]);
        Assert.False(discovery.Forced);
        Assert.Null(discovery.DomainName);

        var asked = domain.Calls.Where(c => c.Command != "Get-ADDomainController").ToList();
        Assert.Equal(["Get-ADRootDSE", "Get-ADObject", "Get-ADUser", "Get-ADUser"], asked.Select(c => c.Command));
        Assert.All(asked, call => Assert.Equal(Dc1, call.Server));
    }

    [Fact]
    public async Task WhereTheLocatorDoesNotSayWhichDomainItsControllerIsOf_TheAccountsDomainIsLocatedByItsName()
    {
        var (domain, _, _) = TwoControllers();
        domain.LocatorNamesItsDomain = false;

        await Create(domain).GetMembershipAsync(OperatorSid, StandInDomain.NetBios, Ct);

        // Nothing shows the route's controller is of the account's domain, so the locator is asked for that domain -
        // the DNS root the forest's partitions name - and neither discovery is forced: nothing has failed.
        Assert.Equal([null, StandInDomain.Dns], domain.Discoveries.Select(d => d.DomainName));
        Assert.All(domain.Discoveries, discovery => Assert.False(discovery.Forced));
        Assert.Equal([Dc1, Dc1], domain.AccountReadServers);
    }

    [Fact]
    public async Task WithoutADomain_AControllerOfTheHostsOwnDomainIsLocatedAndNamed()
    {
        var (domain, _, _) = TwoControllers();

        await Create(domain).GetMembershipAsync(OperatorSid, null, Ct);

        var discovery = Assert.Single(domain.Discoveries);
        Assert.Null(discovery.DomainName);
        Assert.DoesNotContain(domain.Calls, c => c.Command == "Get-ADRootDSE");
        Assert.Equal([Dc1, Dc1], domain.AccountReadServers);
    }

    [Fact]
    public async Task InAForestOfTwoDomains_TheRouteIsAskedOfTheHostsDomain_AndTheAccountOfItsOwn()
    {
        var (domain, _, _, _, _) = TwoDomains();

        var membership = await Create(domain).GetMembershipAsync(OperatorSid, StandInDomain.NetBios, Ct);

        Assert.Equal(new[] { DomainUsers, GroupA }.Order(), membership.GroupSids.Order());
        Assert.Equal([null, StandInDomain.Dns], domain.Discoveries.Select(d => d.DomainName));
        Assert.All(domain.Discoveries, discovery => Assert.False(discovery.Forced));
        Assert.Equal([Route1, Route1], domain.Calls.Where(c => c.Command is "Get-ADRootDSE" or "Get-ADObject").Select(c => c.Server));
        Assert.Equal([Account1, Account1], domain.AccountReadServers);
    }

    // ------------------------------------------------------------------ the first does not answer, the second answers

    [Fact]
    public async Task TheFirstControllerDoesNotAnswer_TheSecondAnswers_TheReadSucceeds_AndBothAreLogged()
    {
        var (domain, dc1, _) = TwoControllers();
        var log = new RecordingLog();
        var directory = Create(domain, log);
        await directory.GetMembershipAsync(OperatorSid, StandInDomain.NetBios, Ct);
        var before = domain.Calls.Count;

        // Down for maintenance, and still the controller the locator remembers.
        StandInDomain.TakeDown(dc1);

        var membership = await directory.GetMembershipAsync(OperatorSid, StandInDomain.NetBios, Ct);

        Assert.True(membership.AccountEnabled);
        Assert.Equal(new[] { DomainUsers, GroupA }.Order(), membership.GroupSids.Order());

        var calls = domain.Calls.Skip(before).ToList();
        Assert.Equal(
            ["Get-ADDomainController", "Get-ADUser", "Get-ADDomainController", "Get-ADUser", "Get-ADUser"],
            calls.Select(c => c.Command));
        Assert.False(calls[0].Forced);
        Assert.Equal(Dc1, calls[1].Server);
        Assert.True(calls[2].Forced, "The second discovery did not tell the locator to look again.");
        Assert.Equal(StandInDomain.Dns, calls[2].DomainName);
        Assert.Equal([Dc2, Dc2], calls.Skip(3).Select(c => c.Server));

        // The controller that did not answer is named with the kind of failure, never the command's own words; the
        // rediscovery says what it does to the server; the answer names both controllers.
        var warning = Assert.Single(log.At(LogLevel.Warning));
        Assert.Contains($"domain controller {Dc1}, asked for the account, did not answer (ADServerDownException)", warning, StringComparison.Ordinal);
        Assert.DoesNotContain("Unable to contact", warning, StringComparison.Ordinal);
        var told = log.At(LogLevel.Information);
        Assert.Equal(2, told.Count);
        Assert.Contains("affects every program on this server", told[0], StringComparison.Ordinal);
        Assert.Contains($"{Dc1} did not answer and domain controller {Dc2} answered", told[1], StringComparison.Ordinal);
        Assert.Empty(log.At(LogLevel.Error));
    }

    [Fact]
    public async Task TheSecondAttemptAsksADifferentHostThanTheFirst_InASessionOfItsOwn()
    {
        var (domain, dc1, _) = TwoControllers();
        var directory = Create(domain);
        await directory.GetMembershipAsync(OperatorSid, StandInDomain.NetBios, Ct);
        var sessionsBefore = domain.Sessions.Count;
        StandInDomain.TakeDown(dc1);

        await directory.GetMembershipAsync(OperatorSid, StandInDomain.NetBios, Ct);

        // A fresh command session per attempt, each closed.
        var sessions = domain.Sessions.Skip(sessionsBefore).ToList();
        Assert.Equal(2, sessions.Count);
        await WaitUntil(() => sessions.All(session => session.Disposed), "every attempt's session is closed");

        var first = domain.Calls.Where(c => c.Session == sessions[0].Id && c.Server is not null).ToList();
        var second = domain.Calls.Where(c => c.Session == sessions[1].Id && c.Server is not null).ToList();
        Assert.All(first, call => Assert.Equal(Dc1, call.Server));
        Assert.NotEmpty(second);
        Assert.All(second, call =>
        {
            Assert.NotEqual(Dc1, call.Server);
            Assert.NotEqual(StandInDomain.Dns, call.Server);
        });
    }

    [Fact]
    public async Task TheControllerOfTheRouteLookupsDoesNotAnswer_TheSecondAnswersTheRouteAndTheAccount()
    {
        // Nothing is known yet, so the first step is the route lookup - and its controller is the one that is down.
        var (domain, dc1, _) = TwoControllers();
        StandInDomain.TakeDown(dc1);

        var membership = await Create(domain).GetMembershipAsync(OperatorSid, StandInDomain.NetBios, Ct);

        Assert.Equal(new[] { DomainUsers, GroupA }.Order(), membership.GroupSids.Order());
        Assert.Equal([Dc1, Dc2], domain.Calls.Where(c => c.Command == "Get-ADRootDSE").Select(c => c.Server));
        Assert.Equal([Dc2], domain.Calls.Where(c => c.Command == "Get-ADObject").Select(c => c.Server));
        Assert.Equal([Dc2, Dc2], domain.AccountReadServers);

        // One forced discovery in the second attempt, and no other: the controller it found has just answered for
        // the account's own domain, and is asked for the account.
        Assert.Equal([false, true], domain.Discoveries.Select(d => d.Forced));
    }

    [Fact]
    public async Task TwoControllersThatDisagree_TheAnswerIsTheOneOfTheReadThatSucceeded()
    {
        var (domain, dc1, dc2) = TwoControllers();
        var directory = Create(domain);
        await directory.GetMembershipAsync(OperatorSid, StandInDomain.NetBios, Ct);

        // The removal has reached dc2 and not dc1; dc1 is the one that does not answer.
        dc2.Accounts[OperatorSid] = new StandInDomain.Account(OperatorDn, Enabled: true, [GroupB, DomainUsers]);
        StandInDomain.TakeDown(dc1);

        var membership = await directory.GetMembershipAsync(OperatorSid, StandInDomain.NetBios, Ct);

        Assert.Equal(new[] { DomainUsers, GroupB }.Order(), membership.GroupSids.Order());
    }

    // ------------------------------------------------------------------ a controller that answers is believed

    [Fact]
    public async Task AControllerThatAnswersNoSuchAccount_IsBelieved_AndASecondThatStillHoldsTheAccountIsNeverAsked()
    {
        var (domain, dc1, dc2) = TwoControllers();
        var log = new RecordingLog();
        var directory = Create(domain, log);
        await directory.GetMembershipAsync(OperatorSid, StandInDomain.NetBios, Ct);
        var before = domain.Calls.Count;
        var sessionsBefore = domain.Sessions.Count;

        // The account has been deleted. The first controller knows; the second has not heard yet and would answer for
        // it - and a fresh discovery, were one made, would name that second controller.
        dc1.Accounts.Remove(OperatorSid);
        Assert.True(dc2.Accounts.ContainsKey(OperatorSid));
        domain.Discovers = call => call.Forced ? Dc2 : null;

        var ex = await Assert.ThrowsAsync<DirectoryUnavailableException>(
            () => directory.GetMembershipAsync(OperatorSid, StandInDomain.NetBios, Ct));

        // One failed read, said as the controller's answer - and as nothing else.
        Assert.StartsWith($"Asked: {Dc1} for the account, which answered with a failure. {Dc1} answered: ", ex.Message, StringComparison.Ordinal);
        Assert.Contains("Cannot find an object with identity", ex.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("did not answer", ex.Message, StringComparison.Ordinal);

        // No second controller, no second session, and nothing told to discover again.
        var calls = domain.Calls.Skip(before).ToList();
        Assert.Equal(["Get-ADDomainController", "Get-ADUser"], calls.Select(c => c.Command));
        Assert.False(calls[0].Forced);
        Assert.Equal(Dc1, calls[1].Server);
        Assert.Single(domain.Sessions.Skip(sessionsBefore));

        // The log says which controller answered and the kind of answer. The command's own words name the account
        // that was read, and stay out of it.
        Assert.DoesNotContain(log.Lines, line => line.Message.Contains(OperatorSid, StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(log.Lines, line => line.Message.Contains("Cannot find", StringComparison.OrdinalIgnoreCase));
        var warning = Assert.Single(log.At(LogLevel.Warning));
        Assert.Contains($"domain controller {Dc1} answered for the account with a failure (InvalidOperationException, ObjectNotFound)", warning, StringComparison.Ordinal);
        Assert.Empty(log.At(LogLevel.Information));
    }

    [Theory]
    [InlineData("groups it would not give")]
    [InlineData("no such domain in the forest")]
    [InlineData("an error that shows nothing about the controller")]
    public async Task AnAnswerThatIsAFailure_IsTheReadsFailure_AndIsNotAskedOfAnotherController(string answer)
    {
        var (domain, dc1, _) = TwoControllers();
        var netBiosDomain = StandInDomain.NetBios;
        switch (answer)
        {
            case "groups it would not give":
                dc1.Accounts[OperatorSid] = new StandInDomain.Account(OperatorDn, Enabled: true, []);
                break;
            case "no such domain in the forest":
                netBiosDomain = "ELSEWHERE";
                break;
            default:
                dc1.AnswersWith = "A local error has occurred.";
                break;
        }

        var ex = await Assert.ThrowsAsync<DirectoryUnavailableException>(
            () => Create(domain).GetMembershipAsync(OperatorSid, netBiosDomain, Ct));

        Assert.Contains($"{Dc1} answered: ", ex.Message, StringComparison.Ordinal);
        Assert.Single(domain.Sessions);
        Assert.Single(domain.Discoveries);
        Assert.All(domain.Discoveries, discovery => Assert.False(discovery.Forced));
        Assert.DoesNotContain(domain.Calls, c => c.Server == Dc2);
    }

    [Fact]
    public async Task TheSecondControllerAnswersNoSuchAccount_ThatIsBelievedToo_AndTheReadFailsOnce()
    {
        var (domain, dc1, dc2) = TwoControllers();
        var directory = Create(domain);
        await directory.GetMembershipAsync(OperatorSid, StandInDomain.NetBios, Ct);
        StandInDomain.TakeDown(dc1);
        dc2.Accounts.Remove(OperatorSid);

        var ex = await Assert.ThrowsAsync<DirectoryUnavailableException>(
            () => directory.GetMembershipAsync(OperatorSid, StandInDomain.NetBios, Ct));

        Assert.StartsWith(
            $"Asked: {Dc1} for the account, which did not answer; {Dc2} for the account, which answered with a failure.",
            ex.Message, StringComparison.Ordinal);
        Assert.Contains($"{Dc1} did not answer: ", ex.Message, StringComparison.Ordinal);
        Assert.Contains($"{Dc2} answered: ", ex.Message, StringComparison.Ordinal);
    }

    // ------------------------------------------------------------------ neither answers

    [Fact]
    public async Task NeitherControllerAnswers_TheReadFailsOnce_SayingWhichWasAskedForWhat_AndForgetsTheRoute()
    {
        var (domain, dc1, dc2) = TwoControllers();
        var log = new RecordingLog();
        var directory = Create(domain, log);
        await directory.GetMembershipAsync(OperatorSid, StandInDomain.NetBios, Ct);
        var before = domain.Calls.Count;
        var sessionsBefore = domain.Sessions.Count;

        StandInDomain.TakeDown(dc1);
        dc2.Down = true;

        var ex = await Assert.ThrowsAsync<DirectoryUnavailableException>(
            () => directory.GetMembershipAsync(OperatorSid, StandInDomain.NetBios, Ct));

        Assert.StartsWith(
            $"Asked: {Dc1} for the account, which did not answer; {Dc2} for the account, which did not answer. ",
            ex.Message, StringComparison.Ordinal);
        Assert.Contains($"{Dc1} did not answer: ", ex.Message, StringComparison.Ordinal);
        Assert.Contains($"{Dc2} did not answer: ", ex.Message, StringComparison.Ordinal);
        Assert.Contains(StandInDomain.Unreachable, ex.Message, StringComparison.Ordinal);

        // Two attempts and no more: one read of each controller, and never the domain's own name.
        Assert.Equal(2, domain.Sessions.Count - sessionsBefore);
        Assert.Equal([Dc1, Dc2], domain.Calls.Skip(before).Where(c => c.Command == "Get-ADUser").Select(c => c.Server));

        // Each controller is logged with its kind of failure, and the command's own words are in neither line.
        var warnings = log.At(LogLevel.Warning);
        Assert.Equal(2, warnings.Count);
        Assert.Contains($"domain controller {Dc1}, asked for the account, did not answer (ADServerDownException)", warnings[0], StringComparison.Ordinal);
        Assert.Contains($"domain controller {Dc2}, asked second for the account, did not answer either (ADServerDownException)", warnings[1], StringComparison.Ordinal);
        Assert.All(warnings, warning => Assert.DoesNotContain("Unable to contact", warning, StringComparison.Ordinal));

        // As after any failed read, the next one finds the domain again.
        StandInDomain.BringUp(dc1);
        StandInDomain.BringUp(dc2);
        var routeLookups = domain.Calls.Count(c => c.Command == "Get-ADRootDSE");
        await directory.GetMembershipAsync(OperatorSid, StandInDomain.NetBios, Ct);
        Assert.Equal(routeLookups + 1, domain.Calls.Count(c => c.Command == "Get-ADRootDSE"));
    }

    [Fact]
    public async Task TheLocatorNamesTheControllerThatDidNotAnswerAgain_ItIsNotAskedASecondTime()
    {
        var (domain, dc1, _) = TwoControllers();
        var directory = Create(domain);
        await directory.GetMembershipAsync(OperatorSid, StandInDomain.NetBios, Ct);
        var before = domain.Calls.Count;

        // It cannot be contacted for a read, yet it still answers a fresh discovery - so the locator, told to look
        // again, names it again.
        dc1.Down = true;

        var ex = await Assert.ThrowsAsync<DirectoryUnavailableException>(
            () => directory.GetMembershipAsync(OperatorSid, StandInDomain.NetBios, Ct));

        Assert.StartsWith($"Asked: {Dc1} for the account, which did not answer. ", ex.Message, StringComparison.Ordinal);
        Assert.EndsWith(
            $"The locator, asked again, named {Dc1} once more, so no second domain controller was asked.", ex.Message, StringComparison.Ordinal);

        var calls = domain.Calls.Skip(before).ToList();
        Assert.Equal(["Get-ADDomainController", "Get-ADUser", "Get-ADDomainController"], calls.Select(c => c.Command));
        Assert.True(calls[2].Forced);
    }

    [Fact]
    public async Task AfterAControllerDidNotAnswer_ALocatorThatNamesNone_GetsNoReadByTheDomainsOwnName()
    {
        var (domain, dc1, _) = TwoControllers();
        var directory = Create(domain);
        await directory.GetMembershipAsync(OperatorSid, StandInDomain.NetBios, Ct);
        var before = domain.Calls.Count;

        // The remembered controller is down, and the fresh discovery that should replace it finds none.
        StandInDomain.TakeDown(dc1);
        domain.OnCommand = call =>
        {
            if (call.Forced)
                domain.LocatorFailure = StandInDomain.NoneFound;
        };

        var ex = await Assert.ThrowsAsync<DirectoryUnavailableException>(
            () => directory.GetMembershipAsync(OperatorSid, StandInDomain.NetBios, Ct));

        // By the domain's own name Windows would pick the controller that did not answer, so that read is not made.
        Assert.EndsWith(
            $"The locator, asked again, named no domain controller of {StandInDomain.Dns} ({StandInDomain.NoneFound.TrimEnd('.')}), "
            + "so no second domain controller was asked.",
            ex.Message, StringComparison.Ordinal);
        var calls = domain.Calls.Skip(before).ToList();
        Assert.Equal(["Get-ADDomainController", "Get-ADUser", "Get-ADDomainController"], calls.Select(c => c.Command));
        Assert.DoesNotContain(calls, c => c.Server is null && c.Command != "Get-ADDomainController");
        Assert.DoesNotContain(calls, c => c.Server == StandInDomain.Dns);
    }

    // ------------------------------------------------------------------ no controller can be located

    [Theory]
    [InlineData(StandInDomain.NetBios)]
    [InlineData(null)]
    public async Task NoControllerCanBeLocated_TheReadIsMadeByTheDomainsOwnName_AndTheLogSaysSo(string? netBiosDomain)
    {
        var (domain, _, _) = TwoControllers();
        domain.LocatorFailure = StandInDomain.NoneFound;
        var log = new RecordingLog();

        var membership = await Create(domain, log).GetMembershipAsync(OperatorSid, netBiosDomain, Ct);

        Assert.Equal(new[] { DomainUsers, GroupA }.Order(), membership.GroupSids.Order());

        // A locator that names none is no evidence that a controller is down: it is asked once for each step and
        // never told to discard what Windows remembers. Then the read as it was made before: the route lookups with
        // no server, the account's reads against the domain's name - or, with no domain, against none.
        Assert.All(domain.Discoveries, discovery => Assert.False(discovery.Forced));
        Assert.Single(domain.Sessions);
        var asked = domain.Calls.Where(c => c.Command != "Get-ADDomainController").ToList();
        var warnings = log.At(LogLevel.Warning);
        if (netBiosDomain is null)
        {
            Assert.Single(domain.Discoveries);
            Assert.Equal(["Get-ADUser", "Get-ADUser"], asked.Select(c => c.Command));
            Assert.All(asked, call => Assert.Null(call.Server));
            Assert.Single(warnings);
        }
        else
        {
            Assert.Equal(2, domain.Discoveries.Count);
            Assert.Equal(["Get-ADRootDSE", "Get-ADObject", "Get-ADUser", "Get-ADUser"], asked.Select(c => c.Command));
            Assert.Equal([null, null, StandInDomain.Dns, StandInDomain.Dns], asked.Select(c => c.Server));
            Assert.Equal(2, warnings.Count);
        }

        Assert.All(warnings, warning =>
            Assert.Contains("the domain's own name is asked, where Windows picks the controller", warning, StringComparison.Ordinal));
    }

    [Fact]
    public async Task NoControllerCanBeLocated_AndTheDomainsOwnNameFailsToo_IsOneFailure_WithNoSecondAttempt()
    {
        var (domain, dc1, _) = TwoControllers();
        domain.LocatorFailure = StandInDomain.NoneFound;
        dc1.Down = true;

        var ex = await Assert.ThrowsAsync<DirectoryUnavailableException>(
            () => Create(domain).GetMembershipAsync(OperatorSid, StandInDomain.NetBios, Ct));

        Assert.StartsWith(
            "Asked: the domain's own name, where Windows picks the domain controller, for the route to the account's domain, which did not answer. ",
            ex.Message, StringComparison.Ordinal);
        Assert.Contains($"No domain controller of the host's own domain could be located: {StandInDomain.NoneFound}", ex.Message, StringComparison.Ordinal);
        Assert.Contains("Asked by the domain's own name, where Windows picks the domain controller, the read failed: ", ex.Message, StringComparison.Ordinal);
        Assert.Contains(StandInDomain.Unreachable, ex.Message, StringComparison.Ordinal);

        // No controller was named, so there is none to ask a different one from: one session, one discovery.
        var session = Assert.Single(domain.Sessions);
        Assert.True(session.Disposed);
        Assert.False(Assert.Single(domain.Discoveries).Forced);
    }

    // ------------------------------------------------------------------ the session itself

    [Theory]
    [InlineData("no session can be made")]
    [InlineData("the session has no directory command")]
    public async Task ASessionThatCannotBeUsed_IsSaidAsThat_AndNeitherAnotherControllerNorTheDomainsNameIsTried(string failure)
    {
        var (domain, _, _) = TwoControllers();
        if (failure == "no session can be made")
            domain.SessionFailure = new InvalidOperationException("The runspace could not be opened.");
        else
            domain.ModuleMissing = true;
        var log = new RecordingLog();

        var ex = await Assert.ThrowsAsync<DirectoryUnavailableException>(
            () => Create(domain, log).GetMembershipAsync(OperatorSid, StandInDomain.NetBios, Ct));

        Assert.StartsWith("No domain controller had been asked. The directory session could not be used: ", ex.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("answered", ex.Message, StringComparison.Ordinal);

        // The one command that showed it, at most; no second session; nothing asked by the domain's own name.
        Assert.True(domain.Calls.Count <= 1);
        Assert.True(domain.Sessions.Count <= 1);
        Assert.Contains("the directory session could not be used", Assert.Single(log.At(LogLevel.Warning)), StringComparison.Ordinal);
    }

    // ------------------------------------------------------------------ what is rediscovered, and how often

    [Theory]
    [InlineData("the account's controller")]
    [InlineData("the route's controller")]
    public async Task InAForestOfTwoDomains_OnlyTheDomainWhoseControllerDidNotAnswerIsRediscovered_AndOnce(string notAnswering)
    {
        var (domain, r1, _, a1, _) = TwoDomains();
        StandInDomain.TakeDown(notAnswering == "the account's controller" ? a1 : r1);

        var membership = await Create(domain).GetMembershipAsync(OperatorSid, StandInDomain.NetBios, Ct);

        Assert.Equal(new[] { DomainUsers, GroupA }.Order(), membership.GroupSids.Order());
        var discoveries = domain.Discoveries.Select(d => (d.DomainName, d.Forced)).ToList();
        if (notAnswering == "the account's controller")
        {
            // The route's controller answered: the host's own domain is located once and never again. The account's
            // domain is located, and after its controller did not answer discovered again, forced.
            Assert.Equal([(null, false), (StandInDomain.Dns, false), (StandInDomain.Dns, true)], discoveries);
            Assert.Equal([Route1, Route1], domain.Calls.Where(c => c.Command is "Get-ADRootDSE" or "Get-ADObject").Select(c => c.Server));
            Assert.Equal([Account1, Account2, Account2], domain.AccountReadServers);
        }
        else
        {
            // The host's own domain is discovered again, forced; the account's domain, whose controller has not
            // failed, is located without forcing.
            Assert.Equal([(null, false), (null, true), (StandInDomain.Dns, false)], discoveries);
            Assert.Equal([Route1, Route2], domain.Calls.Where(c => c.Command == "Get-ADRootDSE").Select(c => c.Server));
            Assert.Equal([Account1, Account1], domain.AccountReadServers);
        }
    }

    [Fact]
    public async Task InAForestOfTwoDomains_AFailedReadSaysWhichControllerWasAskedForWhat_AndWhichAnswered()
    {
        var (domain, _, _, a1, a2) = TwoDomains();
        StandInDomain.TakeDown(a1);
        a2.Down = true;

        var ex = await Assert.ThrowsAsync<DirectoryUnavailableException>(
            () => Create(domain).GetMembershipAsync(OperatorSid, StandInDomain.NetBios, Ct));

        // Three controllers were asked, and the text says so: the route's, which answered, is not left out of the
        // count and not mistaken for one that failed.
        Assert.StartsWith(
            $"Asked: {Route1} for the route to the account's domain, which answered; {Account1} for the account, which did not answer; "
            + $"{Account2} for the account, which did not answer. ",
            ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AControllerThatHasJustAnsweredForTheAccountsDomain_IsAskedForTheAccount_NotThrownAwayForAnother()
    {
        // The first controller is down. A fresh discovery finds the second, which answers the route. Asked once more,
        // by the account domain's name, the locator would name the first again.
        var (domain, dc1, _) = TwoControllers();
        StandInDomain.TakeDown(dc1);
        domain.Discovers = call => !call.Forced && call.DomainName is not null ? Dc1 : null;

        var membership = await Create(domain).GetMembershipAsync(OperatorSid, StandInDomain.NetBios, Ct);

        Assert.Equal(new[] { DomainUsers, GroupA }.Order(), membership.GroupSids.Order());
        Assert.Equal([Dc2, Dc2], domain.AccountReadServers);
        Assert.Equal([(null, false), (null, true)], domain.Discoveries.Select(d => (d.DomainName, d.Forced)));
    }

    [Fact]
    public async Task InsideTheWindow_TheLocatorIsAskedWithoutForcing_AndAfterItForcedAgain()
    {
        var (domain, dc1, dc2) = TwoControllers();
        var clock = new D7Clock();
        var log = new RecordingLog();
        var directory = Create(domain, log, clock);
        await directory.GetMembershipAsync(OperatorSid, StandInDomain.NetBios, Ct);

        // The first controller goes down: one forced discovery, which finds the second.
        StandInDomain.TakeDown(dc1);
        await directory.GetMembershipAsync(OperatorSid, StandInDomain.NetBios, Ct);
        Assert.Single(domain.Discoveries, d => d.Forced);

        // A read that had located the first controller before it was replaced finds it down as well, moments later.
        // What Windows remembers was refreshed a moment ago, so the locator is asked again without discarding it -
        // and names the replacement.
        var before = domain.Discoveries.Count;
        var asked = 0;
        domain.Discovers = _ => ++asked switch { 1 => Dc1, 2 => Dc2, _ => null };
        clock.Advance(OperatorMembershipDirectory.RediscoveryWindow - TimeSpan.FromSeconds(1));

        var membership = await directory.GetMembershipAsync(OperatorSid, StandInDomain.NetBios, Ct);

        Assert.Equal(new[] { DomainUsers, GroupA }.Order(), membership.GroupSids.Order());
        Assert.Equal([false, false], domain.Discoveries.Skip(before).Select(d => d.Forced));
        Assert.Contains(log.At(LogLevel.Information), line => line.Contains("less than 60 seconds ago", StringComparison.Ordinal));

        // Once the window has passed, a controller that does not answer is discovered away from again.
        domain.Discovers = null;
        StandInDomain.BringUp(dc1);
        StandInDomain.TakeDown(dc2);
        before = domain.Discoveries.Count;
        clock.Advance(TimeSpan.FromSeconds(1));

        await directory.GetMembershipAsync(OperatorSid, StandInDomain.NetBios, Ct);

        Assert.Equal([false, true], domain.Discoveries.Skip(before).Select(d => d.Forced));
    }

    [Fact]
    public async Task InsideTheWindow_ALocatorThatNamesTheControllerThatDidNotAnswer_StillGetsNoSecondRead()
    {
        var (domain, dc1, dc2) = TwoControllers();
        var clock = new D7Clock();
        var directory = Create(domain, clock: clock);
        await directory.GetMembershipAsync(OperatorSid, StandInDomain.NetBios, Ct);
        StandInDomain.TakeDown(dc1);
        await directory.GetMembershipAsync(OperatorSid, StandInDomain.NetBios, Ct);
        var before = domain.Calls.Count;

        // The replacement stops answering as well, inside the window.
        dc2.Down = true;

        var ex = await Assert.ThrowsAsync<DirectoryUnavailableException>(
            () => directory.GetMembershipAsync(OperatorSid, StandInDomain.NetBios, Ct));

        Assert.EndsWith(
            $"The locator, asked again, named {Dc2} once more, so no second domain controller was asked.", ex.Message, StringComparison.Ordinal);
        var calls = domain.Calls.Skip(before).ToList();
        Assert.Equal(["Get-ADDomainController", "Get-ADUser", "Get-ADDomainController"], calls.Select(c => c.Command));
        Assert.All(calls.Where(c => c.Command == "Get-ADDomainController"), discovery => Assert.False(discovery.Forced));
    }

    [Fact]
    public void TheLimit_AllowsOneForcedRediscoveryOfADomainInAWindow_ForEveryoneWhoSharesIt()
    {
        var clock = new D7Clock();
        var limit = new ForcedRediscoveryLimit(TimeSpan.FromSeconds(60));

        Assert.True(limit.TryTake("contoso.test", clock));
        Assert.False(limit.TryTake("contoso.test", clock));
        Assert.False(limit.TryTake("CONTOSO.TEST", clock));

        // Another domain has a window of its own.
        Assert.True(limit.TryTake("corp.test", clock));

        clock.Advance(TimeSpan.FromSeconds(59));
        Assert.False(limit.TryTake("contoso.test", clock));

        clock.Advance(TimeSpan.FromSeconds(1));
        Assert.True(limit.TryTake("contoso.test", clock));
        Assert.False(limit.TryTake("contoso.test", clock));
    }

    // ------------------------------------------------------------------ time: the first attempt's bound

    [Fact(Timeout = 30000)]
    public async Task AFirstControllerThatHasNotAnsweredInItsTime_IsGivenUp_AndTheSecondAnswersInsideTheSameRead()
    {
        var (domain, dc1, _) = TwoControllers();
        var clock = new D7Clock();
        var log = new RecordingLog();
        var directory = Create(domain, log, clock);
        await directory.GetMembershipAsync(OperatorSid, StandInDomain.NetBios, Ct);
        var sessionsBefore = domain.Sessions.Count;

        // It neither answers nor refuses - and a controller in that state does not answer a discovery either.
        dc1.Hangs = true;
        dc1.AnswersLocator = false;
        var timers = clock.TimerCount;

        var read = directory.GetMembershipAsync(OperatorSid, StandInDomain.NetBios, Ct);
        Assert.True(domain.Hung.Wait(TimeSpan.FromSeconds(10), Ct), "The read never reached the first controller.");
        await WaitUntil(() => clock.TimerCount > timers, "the first attempt's bound is set");
        Assert.False(read.IsCompleted);

        // One second short of its time the read is still waiting on the first controller; at its time it moves on.
        clock.Advance(directory.FirstAttemptBound - TimeSpan.FromSeconds(1));
        await Task.Delay(50, Ct);
        Assert.False(read.IsCompleted);
        Assert.Single(domain.Sessions.Skip(sessionsBefore));
        clock.Advance(TimeSpan.FromSeconds(1));

        var membership = await read.WaitAsync(TimeSpan.FromSeconds(10), Ct);

        Assert.Equal(new[] { DomainUsers, GroupA }.Order(), membership.GroupSids.Order());
        var sessions = domain.Sessions.Skip(sessionsBefore).ToList();
        Assert.Equal(2, sessions.Count);
        Assert.True(sessions[0].StopRequested, "The command still running on the first controller was not asked to stop.");
        Assert.Equal([Dc1, Dc2, Dc2], domain.AccountReadServers.Skip(2));
        Assert.Contains(
            $"domain controller {Dc1}, asked for the account, did not answer (no answer within 30 seconds)",
            Assert.Single(log.At(LogLevel.Warning)), StringComparison.Ordinal);

        // The first attempt's command returned once it was stopped: its session is closed and its slot given back.
        await WaitUntil(() => sessions.All(session => session.Disposed), "both sessions are closed");
        await WaitUntil(() => directory.FreeSlots == OperatorMembershipDirectory.MaxConcurrentLookups, "the read's slot is given back");
    }

    [Fact(Timeout = 30000)]
    public async Task AFirstAttemptThatRunsOutOfItsTimeInTheLocator_IsGivenUp_AndNothingIsRediscoveredForIt()
    {
        var (domain, _, _) = TwoControllers();
        var clock = new D7Clock();
        var log = new RecordingLog();
        var directory = Create(domain, log, clock);
        await directory.GetMembershipAsync(OperatorSid, StandInDomain.NetBios, Ct);
        var before = domain.Discoveries.Count;

        // It is the locator that does not return: no controller was asked, so none has failed to answer.
        domain.HangingDiscoveries = 1;
        var timers = clock.TimerCount;

        var read = directory.GetMembershipAsync(OperatorSid, StandInDomain.NetBios, Ct);
        Assert.True(domain.Hung.Wait(TimeSpan.FromSeconds(10), Ct), "The read never reached the locator.");
        await WaitUntil(() => clock.TimerCount > timers, "the first attempt's bound is set");
        clock.Advance(directory.FirstAttemptBound);

        var membership = await read.WaitAsync(TimeSpan.FromSeconds(10), Ct);

        // The second attempt asks the locator as a first one would - nothing is forced, for there is no controller to
        // get away from - and the controller it names answers.
        Assert.Equal(new[] { DomainUsers, GroupA }.Order(), membership.GroupSids.Order());
        Assert.Equal([false, false], domain.Discoveries.Skip(before).Select(d => d.Forced));
        Assert.Contains(
            "the first attempt ran out of its time while no domain controller was being asked (no answer within 30 seconds)",
            Assert.Single(log.At(LogLevel.Warning)), StringComparison.Ordinal);
    }

    [Fact(Timeout = 30000)]
    public async Task AFirstAttemptWhoseCommandNeverReturns_IsNotWaitedFor_AndHoldsTheReadsSlotUntilItDoesReturn()
    {
        var (domain, dc1, _) = TwoControllers();
        var clock = new D7Clock();
        var workers = new RecordingScheduler();
        var directory = new OperatorMembershipDirectory(domain.OpenSession, _ => null) { Clock = clock, WorkerScheduler = workers };
        await directory.GetMembershipAsync(OperatorSid, StandInDomain.NetBios, Ct);
        var sessionsBefore = domain.Sessions.Count;

        // Asked to stop, the command on the first controller does not return.
        dc1.Hangs = true;
        dc1.NeverReturns = true;
        dc1.AnswersLocator = false;
        var timers = clock.TimerCount;

        var read = directory.GetMembershipAsync(OperatorSid, StandInDomain.NetBios, Ct);
        Assert.True(domain.Hung.Wait(TimeSpan.FromSeconds(10), Ct), "The read never reached the first controller.");
        await WaitUntil(() => clock.TimerCount > timers, "the first attempt's bound is set");
        clock.Advance(directory.FirstAttemptBound);

        // The read ends with the second controller's answer although the first attempt is still where it was.
        var membership = await read.WaitAsync(TimeSpan.FromSeconds(10), Ct);
        Assert.Equal(new[] { DomainUsers, GroupA }.Order(), membership.GroupSids.Order());

        var sessions = domain.Sessions.Skip(sessionsBefore).ToList();
        Assert.Equal(2, sessions.Count);
        var abandoned = workers.Tasks[1];
        Assert.True(sessions[0].StopRequested, "The abandoned attempt was not asked to stop.");
        Assert.False(abandoned.IsCompleted, "The abandoned attempt's worker ended although its command had not returned.");
        Assert.False(sessions[0].Disposed, "A session was closed under a command that was still running in it.");

        // Everything the read could release, it has: the second attempt's session is closed. What it cannot - the
        // abandoned attempt's worker and session - still holds the read's slot, so such attempts cannot pile up.
        await WaitUntil(() => sessions[1].Disposed, "the second attempt's session is closed");
        Assert.Equal(OperatorMembershipDirectory.MaxConcurrentLookups - 1, directory.FreeSlots);

        // When the command does return, its worker closes its session and the slot is given back.
        domain.Release();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => abandoned.WaitAsync(TimeSpan.FromSeconds(10), Ct));
        Assert.True(sessions[0].Disposed, "The abandoned attempt's session was left open.");
        Assert.Equal(OperatorMembershipDirectory.MaxConcurrentLookups, directory.FreeSlots);
    }

    [Fact(Timeout = 30000)]
    public async Task WhenNeitherAttemptsCommandReturns_TheReadStillEndsAtItsCallersBound_AsACancel_AndLeavesOneSlotHeld()
    {
        var (domain, dc1, dc2) = TwoControllers();
        var clock = new D7Clock();
        var workers = new RecordingScheduler();
        var directory = new OperatorMembershipDirectory(domain.OpenSession, _ => null) { Clock = clock, WorkerScheduler = workers };
        await directory.GetMembershipAsync(OperatorSid, StandInDomain.NetBios, Ct);
        var sessionsBefore = domain.Sessions.Count;

        dc1.Hangs = dc1.NeverReturns = true;
        dc1.AnswersLocator = false;
        dc2.Hangs = dc2.NeverReturns = true;
        var timers = clock.TimerCount;
        using var bound = CancellationTokenSource.CreateLinkedTokenSource(Ct);

        var read = directory.GetMembershipAsync(OperatorSid, StandInDomain.NetBios, bound.Token);
        await WaitUntil(() => domain.Hanging == 1 && clock.TimerCount > timers, "the first attempt is waiting on its controller");
        clock.Advance(directory.FirstAttemptBound);
        await WaitUntil(() => domain.Hanging == 2, "the second attempt is waiting on its controller");
        Assert.False(read.IsCompleted);

        // The caller's bound runs out: the read ends there, as the caller's cancel and as nothing else.
        await bound.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => read.WaitAsync(TimeSpan.FromSeconds(10), Ct));

        // Two attempts, no third; both asked to stop; one slot held for the two of them, not two.
        var sessions = domain.Sessions.Skip(sessionsBefore).ToList();
        Assert.Equal(2, sessions.Count);
        Assert.All(sessions, session => Assert.True(session.StopRequested, "An attempt was not asked to stop."));
        Assert.Equal(OperatorMembershipDirectory.MaxConcurrentLookups - 1, directory.FreeSlots);

        domain.Release();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => workers.Tasks[1].WaitAsync(TimeSpan.FromSeconds(10), Ct));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => workers.Tasks[2].WaitAsync(TimeSpan.FromSeconds(10), Ct));
        Assert.All(sessions, session => Assert.True(session.Disposed, "A session was left open."));
        Assert.Equal(OperatorMembershipDirectory.MaxConcurrentLookups, directory.FreeSlots);
    }

    // ------------------------------------------------------------------ the read's bound: the caller's token

    [Fact(Timeout = 20000)]
    public async Task ACancelWhileTheFirstControllerHangs_StopsItAndStartsNoSecondAttempt()
    {
        var (domain, dc1, _) = TwoControllers();
        var directory = Create(domain);
        await directory.GetMembershipAsync(OperatorSid, StandInDomain.NetBios, Ct);
        var sessionsBefore = domain.Sessions.Count;
        var discoveriesBefore = domain.Discoveries.Count;
        dc1.Hangs = true;
        using var bound = CancellationTokenSource.CreateLinkedTokenSource(Ct);

        var read = directory.GetMembershipAsync(OperatorSid, StandInDomain.NetBios, bound.Token);
        Assert.True(domain.Hung.Wait(TimeSpan.FromSeconds(10), Ct), "The read never reached the controller.");
        await bound.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => read);
        var session = Assert.Single(domain.Sessions.Skip(sessionsBefore));
        Assert.True(session.StopRequested, "The running command was not stopped.");
        await WaitUntil(() => session.Disposed, "the session is closed");

        // The read's time is up: no second discovery, no second attempt.
        Assert.Single(domain.Sessions.Skip(sessionsBefore));
        Assert.Equal(discoveriesBefore + 1, domain.Discoveries.Count);
    }

    [Theory(Timeout = 20000)]
    [InlineData("the cancellation itself")]
    [InlineData("an error of its own")]
    public async Task ACancelWhileTheSecondControllerHangs_EndsTheReadAsCancelled_AndNothingFurtherIsAsked(string stoppedCommandEndsWith)
    {
        var (domain, dc1, dc2) = TwoControllers();
        if (stoppedCommandEndsWith == "an error of its own")
            domain.StoppedCommandThrows = new InvalidOperationException("The pipeline has been stopped.");
        var log = new RecordingLog();
        var workers = new RecordingScheduler();
        var directory = new OperatorMembershipDirectory(domain.OpenSession, _ => null, log) { WorkerScheduler = workers };
        await directory.GetMembershipAsync(OperatorSid, StandInDomain.NetBios, Ct);
        var sessionsBefore = domain.Sessions.Count;
        StandInDomain.TakeDown(dc1);
        dc2.Hangs = true;
        using var bound = CancellationTokenSource.CreateLinkedTokenSource(Ct);

        var read = directory.GetMembershipAsync(OperatorSid, StandInDomain.NetBios, bound.Token);
        Assert.True(domain.Hung.Wait(TimeSpan.FromSeconds(10), Ct), "The read never reached the second controller.");
        await bound.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => read);

        // The second attempt's worker itself ends as cancelled, whatever the stopped command ended with: the second
        // controller did not fail, the read was given up. Both sessions are closed by then, and nothing was asked
        // after the cancel.
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => workers.Tasks[2]);
        var sessions = domain.Sessions.Skip(sessionsBefore).ToList();
        Assert.Equal(2, sessions.Count);
        Assert.All(sessions, session => Assert.True(session.Disposed, "An attempt's session was left open."));
        Assert.True(sessions[1].StopRequested, "The running command was not stopped.");
        Assert.DoesNotContain(domain.Calls, c => c.Server == StandInDomain.Dns);

        // Only the first controller is said not to have answered.
        Assert.Contains(Dc1, Assert.Single(log.At(LogLevel.Warning)), StringComparison.Ordinal);

        // And the domain's route, read to its end before the cancel, is kept: the next read does not look it up again.
        StandInDomain.BringUp(dc1);
        dc2.Hangs = false;
        var routeLookups = domain.Calls.Count(c => c.Command == "Get-ADRootDSE");
        await directory.GetMembershipAsync(OperatorSid, StandInDomain.NetBios, Ct);
        Assert.Equal(routeLookups, domain.Calls.Count(c => c.Command == "Get-ADRootDSE"));
    }

    // ------------------------------------------------------------------ the route lookups stop with the token

    [Theory(Timeout = 20000)]
    [InlineData("the cancellation itself")]
    [InlineData("an error of its own")]
    public async Task ARouteLookupCancelledInFlight_Stops_LeavesNoSession_AndIsTheCallersCancelNotAFailure(string stoppedCommandEndsWith)
    {
        var (domain, dc1, _) = TwoControllers();
        if (stoppedCommandEndsWith == "an error of its own")
            domain.StoppedCommandThrows = new InvalidOperationException("The pipeline has been stopped.");
        dc1.Hangs = true;
        var workers = new RecordingScheduler();
        var directory = new OperatorMembershipDirectory(domain.OpenSession, _ => null) { WorkerScheduler = workers };
        using var caller = CancellationTokenSource.CreateLinkedTokenSource(Ct);

        // Nothing is known yet, so the command that hangs is the first route lookup.
        var read = directory.GetMembershipAsync(OperatorSid, StandInDomain.NetBios, caller.Token);
        Assert.True(domain.Hung.Wait(TimeSpan.FromSeconds(10), Ct), "The route lookup never started.");
        Assert.Equal("Get-ADRootDSE", domain.Calls[^1].Command);
        await caller.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => read);

        // The worker itself ends as cancelled: nothing below it turned the cancel into a directory failure, which the
        // re-check would count, and nothing was asked of another controller.
        var worker = Assert.Single(workers.Tasks);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => worker);
        var session = Assert.Single(domain.Sessions);
        Assert.True(session.StopRequested, "The route lookup was not stopped.");
        Assert.True(session.Disposed, "The session was left open.");
        Assert.Single(domain.Discoveries);
    }

    [Fact(Timeout = 20000)]
    public async Task ARouteLookupTheCancelOvertook_IsNotKeptAsTheDomainsAnswer()
    {
        var (domain, _, _) = TwoControllers();
        var directory = Create(domain);
        using var caller = CancellationTokenSource.CreateLinkedTokenSource(Ct);

        // The cancel lands while the partition lookup runs, and that lookup still answers.
        domain.AfterCommand = command =>
        {
            if (command == "Get-ADObject")
                caller.Cancel();
        };

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => directory.GetMembershipAsync(OperatorSid, StandInDomain.NetBios, caller.Token));

        // Waited for without blocking: the cancel was made on the read's own worker, which may be the thread running
        // this, and it is that worker which ends the session.
        while (!domain.Sessions.All(s => s.Disposed))
            await Task.Delay(10, Ct);
        Assert.DoesNotContain(domain.Calls, c => c.Command == "Get-ADUser");

        // Had the answer been kept, this read would not look the domain up again.
        domain.AfterCommand = null;
        await directory.GetMembershipAsync(OperatorSid, StandInDomain.NetBios, Ct);
        Assert.Equal(2, domain.Calls.Count(c => c.Command == "Get-ADRootDSE"));
    }

    [Theory(Timeout = 20000)]
    [InlineData(1, "Get-ADDomainController")]
    [InlineData(2, "Get-ADRootDSE")]
    [InlineData(3, "Get-ADObject")]
    [InlineData(4, "Get-ADDomainController")]
    [InlineData(5, "Get-ADUser")]
    [InlineData(6, "Get-ADUser")]
    public async Task EveryCommandOfTheRead_RunsUnderATokenTheCallersCancelCancels(int ordinal, string command)
    {
        // With a locator that does not say its controller's domain, a read is six commands: a discovery and the two
        // route lookups, a discovery and the two reads of the account. The one under test is held where it arrives.
        var (domain, _, _) = TwoControllers();
        domain.LocatorNamesItsDomain = false;
        using var caller = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        using var arrived = new ManualResetEventSlim();
        using var proceed = new ManualResetEventSlim();
        StandInDomain.Call? reached = null;
        var seen = 0;
        domain.OnCommand = call =>
        {
            if (++seen != ordinal)
                return;

            reached = call;
            arrived.Set();
            proceed.Wait(TimeSpan.FromSeconds(10), CancellationToken.None);
        };

        var read = Create(domain).GetMembershipAsync(OperatorSid, StandInDomain.NetBios, caller.Token);
        Assert.True(arrived.Wait(TimeSpan.FromSeconds(10), Ct), $"The read never reached command {ordinal}.");

        // The stand-in refuses the overload that cannot be stopped, so reaching the command means it did not use it;
        // and the token it was given is one the caller's cancel cancels.
        Assert.Equal(command, reached!.Command);
        Assert.False(reached.Token.IsCancellationRequested);
        await caller.CancelAsync();
        Assert.True(reached.Token.IsCancellationRequested, $"{command} ran under a token the caller's cancel does not cancel.");

        proceed.Set();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => read);
        Assert.Equal(ordinal, domain.Calls.Count);
    }

    // ------------------------------------------------------------------ what a read says of itself

    [Fact]
    public void TheReadsReport_SaysWhichControllerWasAskedForWhat_AndWhichAnswered()
    {
        var report = new MembershipReadReport();
        Assert.False(report.Begun);
        Assert.Equal("No domain controller had been asked.", report.Describe());

        var route = report.Asking(Route1, MembershipAskPurpose.Route);
        report.Settle(route, MembershipAskState.Answered);
        var first = report.Asking(Account1, MembershipAskPurpose.Account);
        report.Settle(first, MembershipAskState.DidNotAnswer);
        var second = report.Asking(Account2, MembershipAskPurpose.Account);
        report.Settle(second, MembershipAskState.AnsweredWithFailure);
        report.Asking(null, MembershipAskPurpose.Account);

        Assert.True(report.Begun);
        Assert.Equal(
            $"Asked: {Route1} for the route to the account's domain, which answered; {Account1} for the account, which did not answer; "
            + $"{Account2} for the account, which answered with a failure; "
            + "the domain's own name, where Windows picks the domain controller, for the account, which had not answered yet.",
            report.Describe());
    }

    [Fact]
    public void TheReadsReport_KeepsTheFirstWordOnAnAsk()
    {
        // The read gives an attempt up and says its controller did not answer; the attempt's command returns later.
        var report = new MembershipReadReport();
        var ask = report.Asking(Dc1, MembershipAskPurpose.Account);

        report.Settle(ask, MembershipAskState.DidNotAnswer);
        report.Settle(ask, MembershipAskState.Answered);
        report.Settle(ask + 1, MembershipAskState.Answered);

        Assert.Equal(MembershipAskState.DidNotAnswer, Assert.Single(report.Asks).State);
    }

    // ------------------------------------------------------------------ the shared locator

    [Fact]
    public void TheLocator_AsksForAnAdwsControllerOfTheDomain_AndForcesDiscoveryOnlyWhenTold()
    {
        var ordinary = DomainControllerLocator.DiscoveryParameters("contoso.test", writable: false, rediscover: false);
        Assert.Equal(
            new[] { "Discover", "DomainName", "ErrorAction", "Service" },
            ordinary.Keys.Order(StringComparer.Ordinal));
        Assert.Equal(true, ordinary["Discover"]);
        Assert.Equal("ADWS", ordinary["Service"]);
        Assert.Equal("contoso.test", ordinary["DomainName"]);

        var again = DomainControllerLocator.DiscoveryParameters(null, writable: true, rediscover: true);
        Assert.Equal(
            new[] { "Discover", "ErrorAction", "ForceDiscover", "Service", "Writable" },
            again.Keys.Order(StringComparer.Ordinal));
        Assert.Equal(true, again["ForceDiscover"]);
        Assert.Equal(true, again["Writable"]);
    }

    [Theory]
    [InlineData("one string")]
    [InlineData("a collection")]
    [InlineData("an empty collection")]
    [InlineData("a blank")]
    [InlineData("no host name at all")]
    public void TheLocator_ReadsTheHostNameInEveryShape_AndNamesNoneRatherThanABlank(string shape)
    {
        var controller = shape switch
        {
            "one string" => Row(("HostName", " dc1.contoso.test ")),
            "a collection" => Row(("HostName", new ArrayList { "dc1.contoso.test", "other.contoso.test" })),
            "an empty collection" => Row(("HostName", new ArrayList())),
            "a blank" => Row(("HostName", "  ")),
            _ => Row(("Name", "DC1")),
        };

        var host = DomainControllerLocator.HostNameOf(controller);

        Assert.Equal(shape is "one string" or "a collection" ? "dc1.contoso.test" : null, host);
    }

    [Theory]
    [InlineData("one string", "contoso.test")]
    [InlineData("a collection", "contoso.test")]
    [InlineData("a blank", null)]
    [InlineData("not said", null)]
    public void TheLocator_SaysWhichDomainItsControllerIsOf_WhereTheAnswerSays(string shape, string? expected)
    {
        var commands = new ScriptedLocator(() => DirectoryCommandOutcome.Success(shape switch
        {
            "one string" => Row(("HostName", "dc1.contoso.test"), ("Domain", " contoso.test ")),
            "a collection" => Row(("HostName", "dc1.contoso.test"), ("Domain", new ArrayList { "contoso.test" })),
            "a blank" => Row(("HostName", "dc1.contoso.test"), ("Domain", " ")),
            _ => Row(("HostName", "dc1.contoso.test")),
        }));

        var located = DomainControllerLocator.Locate(commands, null, rediscover: false, Ct);

        Assert.Equal("dc1.contoso.test", located.Host);
        Assert.Equal(expected, located.Domain);
        Assert.Null(located.Error);
    }

    [Theory]
    [InlineData("an error record")]
    [InlineData("a throw")]
    [InlineData("no controller")]
    public void TheLocator_ThatCannotNameAController_SaysWhy_AndNeverHandsBackTheDomain(string shape)
    {
        var thrown = new InvalidOperationException("The server is not operational.");
        var commands = new ScriptedLocator(shape switch
        {
            "an error record" => () => DirectoryCommandOutcome.Failure("The server is not operational."),
            "a throw" => () => throw thrown,
            _ => () => DirectoryCommandOutcome.Success(),
        });

        var located = DomainControllerLocator.Locate(commands, "contoso.test", rediscover: false, Ct);

        Assert.Null(located.Host);
        Assert.Null(located.Domain);
        Assert.Equal(shape == "no controller" ? "the locator named no domain controller" : "The server is not operational.", located.Error);

        // What it ended with is handed on, for a caller that reads its structure.
        Assert.Same(shape == "a throw" ? thrown : null, located.Cause);
    }

    // ------------------------------------------------------------------ helpers

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static (StandInDomain Domain, StandInDomain.Controller Dc1, StandInDomain.Controller Dc2) TwoControllers()
    {
        var domain = new StandInDomain();
        var dc1 = domain.Add(Dc1);
        var dc2 = domain.Add(Dc2);
        domain.WithAccount(OperatorSid, OperatorDn, enabled: true, GroupA, DomainUsers);
        return (domain, dc1, dc2);
    }

    // A forest of two domains: the host's own, whose controllers are asked for the route, and the account's.
    private static (StandInDomain Domain, StandInDomain.Controller Route1, StandInDomain.Controller Route2,
        StandInDomain.Controller Account1, StandInDomain.Controller Account2) TwoDomains()
    {
        var domain = new StandInDomain();
        var r1 = domain.AddToHostDomain(Route1);
        var r2 = domain.AddToHostDomain(Route2);
        var a1 = domain.Add(Account1);
        var a2 = domain.Add(Account2);
        domain.WithAccount(OperatorSid, OperatorDn, enabled: true, GroupA, DomainUsers);
        return (domain, r1, r2, a1, a2);
    }

    private static OperatorMembershipDirectory Create(StandInDomain domain, RecordingLog? log = null, D7Clock? clock = null) =>
        new(domain.OpenSession, _ => null, log) { Clock = clock ?? (TimeProvider)TimeProvider.System };

    private static async Task WaitUntil(Func<bool> condition, string what)
    {
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(10);
        while (!condition())
        {
            Assert.True(DateTime.UtcNow < deadline, $"Timed out waiting until {what}.");
            await Task.Delay(10, Ct);
        }
    }

    private static DirectoryObject Row(params (string Name, object? Value)[] properties) =>
        new(properties.ToDictionary(p => p.Name, p => p.Value, StringComparer.OrdinalIgnoreCase));

    /// <summary>Runs each attempt's worker as the default scheduler does, and keeps the task for a test to await.</summary>
    private sealed class RecordingScheduler : TaskScheduler
    {
        private readonly List<Task> _tasks = [];

        public IReadOnlyList<Task> Tasks
        {
            get
            {
                lock (_tasks)
                    return _tasks.ToArray();
            }
        }

        protected override IEnumerable<Task> GetScheduledTasks() => Tasks;

        protected override void QueueTask(Task task)
        {
            lock (_tasks)
                _tasks.Add(task);
            ThreadPool.QueueUserWorkItem(_ => TryExecuteTask(task));
        }

        protected override bool TryExecuteTaskInline(Task task, bool taskWasPreviouslyQueued) => false;
    }

    /// <summary>A session whose one answer to a discovery is scripted.</summary>
    private sealed class ScriptedLocator(Func<DirectoryCommandOutcome> answer) : ISectionAccessDirectoryCommands
    {
        public DirectoryCommandOutcome Invoke(string command, IReadOnlyDictionary<string, object?> parameters) =>
            command == DomainControllerLocator.Command ? answer() : throw new InvalidOperationException($"Not scripted: '{command}'.");

        public string? TranslateSidToNTAccount(string sid) => null;

        public void Dispose()
        {
        }
    }
}
